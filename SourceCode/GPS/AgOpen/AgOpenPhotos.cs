using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using AgLibrary.Logging;

namespace AgOpenGPS.AgOpen
{
    /// <summary>
    /// One square photo of the world map. Level says how sharp it is: each level is
    /// twice as sharp as the one before (level 18 is about 45 cm a pixel at 40 degrees
    /// north). X and Y are its square of the world map, counted from the top left.
    /// </summary>
    internal struct PhotoKey : IEquatable<PhotoKey>
    {
        public readonly int Level;
        public readonly int X;
        public readonly int Y;

        public PhotoKey(int level, int x, int y)
        {
            Level = level;
            X = x;
            Y = y;
        }

        public bool Equals(PhotoKey other)
        {
            return Level == other.Level && X == other.X && Y == other.Y;
        }

        public override bool Equals(object obj)
        {
            return obj is PhotoKey && Equals((PhotoKey)obj);
        }

        public override int GetHashCode()
        {
            return unchecked((Level * 397 ^ X) * 397 ^ Y);
        }

        public override string ToString()
        {
            return Level.ToString(CultureInfo.InvariantCulture) + "/" + X.ToString(CultureInfo.InvariantCulture)
                + "/" + Y.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>A box in degrees.</summary>
    internal struct DegreeBox
    {
        public double MinLat, MaxLat, MinLon, MaxLon;

        /// <summary>The box made bigger by so many metres on every side.</summary>
        public DegreeBox Around(double metres)
        {
            double middle = (MinLat + MaxLat) / 2.0;
            double lat = metres / 111000.0, lon = lat / Math.Max(0.1, Math.Cos(middle * Math.PI / 180.0));
            return new DegreeBox { MinLat = MinLat - lat, MaxLat = MaxLat + lat, MinLon = MinLon - lon, MaxLon = MaxLon + lon };
        }
    }

    /// <summary>The web map projection (spherical Mercator), in its own metres.</summary>
    internal static class Mercator
    {
        /// <summary>Half the width of the world map.</summary>
        public const double Half = 20037508.342789244;

        public static void FromLatLon(double lat, double lon, out double x, out double y)
        {
            x = lon * Half / 180.0;
            double rad = Math.Max(-85.0, Math.Min(85.0, lat)) * Math.PI / 180.0;
            y = Math.Log(Math.Tan(Math.PI / 4.0 + rad / 2.0)) * Half / Math.PI;
        }

        public static void ToLatLon(double x, double y, out double lat, out double lon)
        {
            lat = (2.0 * Math.Atan(Math.Exp(y * Math.PI / Half)) - Math.PI / 2.0) * 180.0 / Math.PI;
            lon = x * 180.0 / Half;
        }

        /// <summary>The width of one square of the world map at this level (level 0 is the whole world).</summary>
        public static double SquareSize(int level)
        {
            return 2.0 * Half / (1L << level);
        }
    }

    /// <summary>How the photos of every field are going, for the menu.</summary>
    internal struct FieldPhotoStatus
    {
        /// <summary>Working out which photos are missing.</summary>
        public bool Checking;

        /// <summary>The fields have been checked at least once.</summary>
        public bool Checked;

        /// <summary>Photos still to download.</summary>
        public int Left;

        /// <summary>Photos that couldn't be got (tried three times).</summary>
        public int Failed;

        /// <summary>Waiting to be at home (or for the switch, or the menu).</summary>
        public bool WaitingForHome;

        /// <summary>Allowed, but the photo services can't be reached.</summary>
        public bool WaitingForInternet;

        /// <summary>Asked for in the menu (so the internet is used anywhere).</summary>
        public bool Asked;

        /// <summary>Stopped from the menu with so many still to get.</summary>
        public int Stopped;

        /// <summary>One short line for the menu.</summary>
        public string Text
        {
            get
            {
                string left = Left.ToString("N0", CultureInfo.CurrentCulture);
                if (Left > 0)
                {
                    if (WaitingForHome) return "Fields: " + left + " photos wait for home";
                    if (WaitingForInternet) return "Fields: " + left + " photos wait for internet";
                    return "Fields: downloading, " + left + " left";
                }
                if (Checking) return "Fields: checking...";
                if (Stopped > 0) return "Fields: stopped, " + Stopped.ToString("N0", CultureInfo.CurrentCulture) + " not saved";
                if (Failed > 0) return "Fields: " + Failed.ToString("N0", CultureInfo.CurrentCulture) + " photos couldn't be got";
                return Checked ? "Fields: all photos saved" : "Fields: not checked yet";
            }
        }
    }

    /// <summary>
    /// The satellite view behind AgOpenGPS's map: aerial photos of the US Department of
    /// Agriculture (NAIP) and the US Geological Survey. They're public domain, so they may
    /// be kept on the tablet: a photo is downloaded once and then works without internet.
    /// They cover the United States only.
    ///
    /// The same sources and the same store as the AgOpen Field Viewer (AOG-hub,
    /// viewer/src/Imagery.cs), so a photo either program downloads, the other uses:
    /// %LOCALAPPDATA%\AgOpenFieldViewer\Pictures\{level}\{x}\{y}.img holds the bytes as
    /// downloaded (JPEG or PNG), or "none" where the services have no photo. Up to level 16
    /// the photos come ready-made from The National Map, 256 pixels wide. Closer in they're
    /// made to order, 512 pixels wide over one square of the level before, by one of two
    /// government services with the same photos: when one doesn't answer, the other is asked.
    ///
    /// It only uses the internet when MayLoadForMap / MayLoadFields say so (asked before
    /// each download), or for the fields' photos when they were asked for in the menu.
    /// Otherwise it only reads what's on the tablet.
    /// </summary>
    internal sealed class AgOpenPhotos
    {
        public const string Credit = "USGS, USDA";
        public const int LowestLevel = 12;
        public const int HighestLevel = 18;
        public const int LastReadyMadeLevel = 16;
        private const int FirstMadeToOrderLevel = 13;

        // A field's photos, kept on the tablet: from the whole neighbourhood to the sharpest useful level.
        public const int SaveFromLevel = 14;
        public const int SaveToLevel = 18;

        /// <summary>The ground kept round each field, in metres.</summary>
        public const double SaveAroundM = 250;

        private const int Loaders = 2;
        private const int MostReady = 32;
        private const int RetrySeconds = 12;
        private const int MostSaveTries = 3;
        private const int NothingHereStaleDays = 14;
        private const int RecheckFieldsHours = 6;

        /// <summary>Somewhere photos come from.</summary>
        private sealed class Source
        {
            public string Address;
            public bool ReadyMade;
            public int Seconds;
            public DateTime RestUntil;
            public bool Unreachable;
        }

        private readonly Source readyMade = new Source
        {
            Address = "https://basemap.nationalmap.gov/arcgis/rest/services/USGSImageryOnly/MapServer",
            ReadyMade = true,
            Seconds = 15
        };

        // The first usually answers within a second; the second can take a minute at busy times.
        private readonly Source[] madeToOrder =
        {
            new Source { Address = "https://imagery.geoplatform.gov/iipp/rest/services/NAIP/NAIP_plus/ImageServer", Seconds = 8 },
            new Source { Address = "https://imagery.nationalmap.gov/arcgis/rest/services/USGSNAIPPlus/ImageServer", Seconds = 30 }
        };

        private static readonly byte[] NothingHere = { (byte)'n', (byte)'o', (byte)'n', (byte)'e' };
        private static readonly string ProcessId = Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);

        // A decoded photo, waiting for the map to put it in a texture.
        private sealed class Waiting
        {
            public Bitmap Picture;
            public long Order;
        }

        private readonly object sync = new object();
        private readonly Dictionary<PhotoKey, Waiting> ready = new Dictionary<PhotoKey, Waiting>();
        private long readyCount;
        private readonly HashSet<PhotoKey> nothingHere = new HashSet<PhotoKey>();
        private readonly Dictionary<PhotoKey, DateTime> retryAfter = new Dictionary<PhotoKey, DateTime>();
        private readonly HashSet<PhotoKey> busy = new HashSet<PhotoKey>();
        private List<PhotoKey> wanted = new List<PhotoKey>();
        private readonly Queue<PhotoKey> toSave = new Queue<PhotoKey>();
        private readonly Dictionary<PhotoKey, int> saveTries = new Dictionary<PhotoKey, int>();
        private bool saveAsked;
        private int saveTotal, saveDone, saveFailed, saveStopped;
        private int checks;
        private bool checkedOnce;
        private long fieldsStamp;
        private DateTime lastCheckUtc = DateTime.MinValue;
        private bool started;
        private bool stopping;

        /// <summary>May photos the map shows come from the internet now? Asked on the loaders' threads.</summary>
        public Func<bool> MayLoadForMap = () => false;

        /// <summary>May the fields' photos come from the internet now (without being asked)? Asked on the loaders' threads.</summary>
        public Func<bool> MayLoadFields = () => false;

        public AgOpenPhotos()
        {
            // For testing only: somewhere else to get the photos from.
            string test = Environment.GetEnvironmentVariable("AGOPEN_PHOTOS_TEST");
            if (test == null) return;
            readyMade.Address = test + "/ready";
            madeToOrder[0].Address = test + "/first";
            madeToOrder[1].Address = test + "/second";
        }

        /// <summary>Where the photos are kept (shared with the AgOpen Field Viewer).</summary>
        public static string Folder
        {
            get
            {
                string viewer = Environment.GetEnvironmentVariable("AGOPEN_VIEWER_DATA")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgOpenFieldViewer");
                return Path.Combine(viewer, "Pictures");
            }
        }

        #region Which photos

        // Made-to-order photos are 512 pixels wide, so one square of level 17 gives level 18
        // sharpness. Ready-made ones are 256.
        public static int GridLevel(int level)
        {
            return level > LastReadyMadeLevel ? level - 1 : level;
        }

        /// <summary>The level about as sharp as the screen, at so many pixels a metre.</summary>
        public static int LevelFor(double pixelsPerMetre, double latitude)
        {
            double worldPixels = 2.0 * Mercator.Half * Math.Cos(latitude * Math.PI / 180.0) / 256.0 * pixelsPerMetre;
            int level = (int)Math.Ceiling(Math.Log(Math.Max(1.0, worldPixels), 2.0) - 0.45);
            return Math.Max(LowestLevel, Math.Min(HighestLevel, level));
        }

        /// <summary>The photos that cover a box in the map projection's metres, the middle ones first.</summary>
        public static List<PhotoKey> Covering(double left, double bottom, double right, double top, int level)
        {
            return Covering(left, bottom, right, top, level, (left + right) / 2.0, (bottom + top) / 2.0);
        }

        /// <summary>The photos that cover a box, the nearest to a point (midX, midY) first.</summary>
        public static List<PhotoKey> Covering(double left, double bottom, double right, double top, int level, double midX, double midY)
        {
            int x1, x2, y1, y2;
            Squares(left, bottom, right, top, level, out x1, out x2, out y1, out y2);
            var keys = new List<PhotoKey>(Math.Max(0, (x2 - x1 + 1) * (y2 - y1 + 1)));
            for (int y = y1; y <= y2; y++)
            {
                for (int x = x1; x <= x2; x++) keys.Add(new PhotoKey(level, x, y));
            }
            // In squares, from the top left, to the middle of each square.
            double size = Mercator.SquareSize(GridLevel(level));
            double mx = (midX + Mercator.Half) / size - 0.5, my = (Mercator.Half - midY) / size - 0.5;
            keys.Sort((a, b) => ((a.X - mx) * (a.X - mx) + (a.Y - my) * (a.Y - my))
                .CompareTo((b.X - mx) * (b.X - mx) + (b.Y - my) * (b.Y - my)));
            return keys;
        }

        /// <summary>How many photos cover a box, without listing them.</summary>
        public static long CountCovering(double left, double bottom, double right, double top, int level)
        {
            int x1, x2, y1, y2;
            Squares(left, bottom, right, top, level, out x1, out x2, out y1, out y2);
            return Math.Max(0L, x2 - x1 + 1L) * Math.Max(0L, y2 - y1 + 1L);
        }

        private static void Squares(double left, double bottom, double right, double top, int level,
            out int x1, out int x2, out int y1, out int y2)
        {
            double size = Mercator.SquareSize(GridLevel(level));
            int last = (1 << GridLevel(level)) - 1;
            x1 = Clamp(Math.Floor((left + Mercator.Half) / size), last);
            x2 = Clamp(Math.Floor((right + Mercator.Half) / size), last);
            y1 = Clamp(Math.Floor((Mercator.Half - top) / size), last);
            y2 = Clamp(Math.Floor((Mercator.Half - bottom) / size), last);
        }

        private static int Clamp(double value, int last)
        {
            if (double.IsNaN(value)) return 0;
            return (int)Math.Max(0, Math.Min(last, value));
        }

        /// <summary>Where a photo goes, in the map projection's metres: its left and top edges, and its size.</summary>
        public static void Edges(PhotoKey key, out double left, out double top, out double size)
        {
            size = Mercator.SquareSize(GridLevel(key.Level));
            left = key.X * size - Mercator.Half;
            top = Mercator.Half - key.Y * size;
        }

        private static string Address(Source source, PhotoKey key)
        {
            if (source.ReadyMade)
            {
                return source.Address + "/tile/" + key.Level.ToString(CultureInfo.InvariantCulture)
                    + "/" + key.Y.ToString(CultureInfo.InvariantCulture) + "/" + key.X.ToString(CultureInfo.InvariantCulture);
            }
            double left, top, size;
            Edges(key, out left, out top, out size);
            return source.Address + string.Format(CultureInfo.InvariantCulture,
                "/exportImage?bbox={0:F3},{1:F3},{2:F3},{3:F3}&bboxSR=3857&imageSR=3857&size={4},{4}&format=jpgpng&f=image",
                left, top - size, left + size, top, key.Level > LastReadyMadeLevel ? 512 : 256);
        }

        // Where a photo can come from, the best place first.
        private IEnumerable<Source> SourcesOf(PhotoKey key)
        {
            if (key.Level <= LastReadyMadeLevel) yield return readyMade;
            if (key.Level < FirstMadeToOrderLevel) yield break;
            foreach (Source source in madeToOrder) yield return source;
        }

        // Is there a place to ask for this photo now? Needs the lock.
        private bool CanAsk(PhotoKey key)
        {
            DateTime now = DateTime.UtcNow;
            return SourcesOf(key).Any(s => now >= s.RestUntil);
        }

        public static string FileOf(PhotoKey key)
        {
            return Path.Combine(Folder, key.Level.ToString(CultureInfo.InvariantCulture), key.X.ToString(CultureInfo.InvariantCulture),
                key.Y.ToString(CultureInfo.InvariantCulture) + ".img");
        }

        // On the tablet already? When the internet may be used, a "nothing here" note two
        // weeks old doesn't count: the services may have photos there by now.
        private static bool Saved(PhotoKey key, bool mayAsk)
        {
            var info = new FileInfo(FileOf(key));
            if (!info.Exists) return false;
            return !mayAsk || info.Length != NothingHere.Length
                || (DateTime.UtcNow - info.LastWriteTimeUtc).TotalDays < NothingHereStaleDays;
        }

        #endregion

        #region For the map (called from its drawing)

        /// <summary>
        /// The photo for this square, decoded and ready to go into a texture, or null. The
        /// caller owns it (and disposes of it) from then on.
        /// </summary>
        public Bitmap TakeReady(PhotoKey key)
        {
            lock (sync)
            {
                Waiting waiting;
                if (!ready.TryGetValue(key, out waiting)) return null;
                ready.Remove(key);
                return waiting.Picture;
            }
        }

        /// <summary>The services have no photo here (outside the United States).</summary>
        public bool IsNothingHere(PhotoKey key)
        {
            lock (sync) return nothingHere.Contains(key);
        }

        /// <summary>The photos the map lacks now, most important first. Replaces what it asked for before.</summary>
        public void Want(List<PhotoKey> keys)
        {
            lock (sync)
            {
                wanted = keys;
                if (retryAfter.Count > 2000)
                {
                    DateTime now = DateTime.UtcNow;
                    foreach (PhotoKey old in retryAfter.Where(r => r.Value < now).Select(r => r.Key).ToList()) retryAfter.Remove(old);
                }
                if (keys.Count == 0) return;
                Start();
                Monitor.PulseAll(sync);
            }
        }

        #endregion

        #region Every field's photos

        public FieldPhotoStatus FieldStatus
        {
            get
            {
                lock (sync)
                {
                    var status = new FieldPhotoStatus
                    {
                        Checking = checks > 0,
                        Checked = checkedOnce,
                        Left = saveTotal > 0 ? saveTotal - saveDone : 0,
                        Failed = saveFailed,
                        Asked = saveAsked,
                        Stopped = saveStopped
                    };
                    if (status.Left > 0 && busy.Count == 0)
                    {
                        if (!MaySave()) status.WaitingForHome = true;
                        else if (toSave.SelectMany(SourcesOf).Distinct().All(s => s.Unreachable)) status.WaitingForInternet = true;
                    }
                    return status;
                }
            }
        }

        /// <summary>
        /// Keep the photos of these fields, with the ground round them, on the tablet: the
        /// ones not there yet are downloaded in the background, after what the map needs.
        /// fields: the fields' boxes (worked out on a background thread). asked: from the
        /// menu, so the internet may be used anywhere. Otherwise they're only looked at
        /// again when they've changed, every few hours, or when again is set (just home).
        /// </summary>
        public void SaveFields(Func<List<DegreeBox>> fields, bool asked, bool again = false)
        {
            lock (sync)
            {
                // Asked for in the menu goes ahead even while it's checking by itself.
                if (stopping || (checks > 0 && !asked)) return;
                checks++;
            }
            var thread = new Thread(() =>
            {
                try
                {
                    List<DegreeBox> boxes = fields();
                    long stamp = StampOf(boxes);
                    lock (sync)
                    {
                        bool fresh = stamp == fieldsStamp && DateTime.UtcNow - lastCheckUtc < TimeSpan.FromHours(RecheckFieldsHours);
                        if (!asked && saveTotal > 0) return; // still at it
                        if (!asked && !again && fresh) return; // nothing new
                    }
                    List<PhotoKey> missing = MissingFor(boxes);
                    lock (sync)
                    {
                        // Asked for in the menu stays asked for until it's done.
                        bool keepAsked = asked || (saveAsked && saveTotal > 0);
                        toSave.Clear();
                        saveTries.Clear();
                        foreach (PhotoKey key in missing) toSave.Enqueue(key);
                        saveTotal = toSave.Count;
                        saveDone = 0;
                        saveFailed = 0;
                        saveStopped = 0;
                        saveAsked = keepAsked && saveTotal > 0;
                        fieldsStamp = stamp;
                        lastCheckUtc = DateTime.UtcNow;
                        checkedOnce = true;
                        if (saveTotal > 0) Start();
                        Monitor.PulseAll(sync);
                    }
                    Log.EventWriter("[AgOpen] Field photos: " + boxes.Count + " fields, "
                        + (missing.Count > 0 ? missing.Count + " photos to get" : "all saved") + (asked ? " (asked for)" : ""));
                }
                catch (Exception ex)
                {
                    Log.EventWriter("[AgOpen] Couldn't work out the field photos: " + ex.Message);
                }
                finally
                {
                    lock (sync) checks--;
                }
            }) { IsBackground = true, Name = "AgOpen field photos", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        /// <summary>Stop downloading the fields' photos (looked at again at home, when the fields change, or in a few hours).</summary>
        public void StopSaving()
        {
            lock (sync)
            {
                saveStopped = saveTotal > 0 ? saveTotal - saveDone : 0;
                toSave.Clear();
                saveTotal = 0;
                saveDone = 0;
                saveAsked = false;
                lastCheckUtc = DateTime.UtcNow;
            }
        }

        /// <summary>The photos not on the tablet yet for these fields.</summary>
        public static List<PhotoKey> MissingFor(List<DegreeBox> fields)
        {
            var keys = new HashSet<PhotoKey>();
            var missing = new List<PhotoKey>();
            foreach (DegreeBox field in fields)
            {
                DegreeBox area = field.Around(SaveAroundM);
                double left, bottom, right, top;
                Mercator.FromLatLon(area.MinLat, area.MinLon, out left, out bottom);
                Mercator.FromLatLon(area.MaxLat, area.MaxLon, out right, out top);
                for (int level = SaveFromLevel; level <= SaveToLevel; level++)
                {
                    // A box gone wrong (bad field files) mustn't ask for half the county.
                    if (CountCovering(left, bottom, right, top, level) > 2500) continue;
                    foreach (PhotoKey key in Covering(left, bottom, right, top, level))
                    {
                        if (keys.Add(key) && !Saved(key, true)) missing.Add(key);
                    }
                }
            }
            return missing;
        }

        // Changes when a field is added, removed or reshaped.
        private static long StampOf(List<DegreeBox> boxes)
        {
            long stamp = boxes.Count;
            foreach (DegreeBox box in boxes)
            {
                stamp = unchecked(stamp * 31 + box.MinLat.GetHashCode());
                stamp = unchecked(stamp * 31 + box.MaxLat.GetHashCode());
                stamp = unchecked(stamp * 31 + box.MinLon.GetHashCode());
                stamp = unchecked(stamp * 31 + box.MaxLon.GetHashCode());
            }
            return stamp;
        }

        // May the fields' photos be fetched now? Needs the lock.
        private bool MaySave()
        {
            return saveAsked || SafeAsk(MayLoadFields);
        }

        #endregion

        #region Loading

        private void Start()
        {
            if (started || stopping) return;
            started = true;
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, Loaders + 2);
            for (int i = 0; i < Loaders; i++)
            {
                new Thread(LoadPhotos) { IsBackground = true, Name = "AgOpen photos " + i, Priority = ThreadPriority.BelowNormal }.Start();
            }
        }

        public void Stop()
        {
            lock (sync)
            {
                stopping = true;
                Monitor.PulseAll(sync);
            }
        }

        private void LoadPhotos()
        {
            while (true)
            {
                PhotoKey key;
                bool forMap, mayAsk;
                lock (sync)
                {
                    while (true)
                    {
                        if (stopping) return;
                        if (Next(out key, out forMap, out mayAsk)) break;
                        Monitor.Wait(sync, 1000);
                    }
                    busy.Add(key);
                }

                Bitmap picture = null;
                bool got = false, none = false;
                try
                {
                    if (forMap) got = Load(key, mayAsk, out picture, out none);
                    else got = Saved(key, true) || Download(key) != null;
                }
                catch (Exception ex)
                {
                    // Never let one odd photo stop the rest.
                    Log.EventWriter("[AgOpen] Photo " + key + ": " + ex.Message);
                }

                lock (sync)
                {
                    busy.Remove(key);
                    if (forMap)
                    {
                        if (none) nothingHere.Add(key);
                        else if (got && picture != null) Keep(key, picture);
                        else retryAfter[key] = DateTime.UtcNow.AddSeconds(RetrySeconds);
                    }
                    else if (saveTotal > 0)
                    {
                        SavedOne(key, got);
                    }
                }
            }
        }

        // Kept until the map takes it. When too many wait, the oldest the map doesn't want now go. Needs the lock.
        private void Keep(PhotoKey key, Bitmap picture)
        {
            Waiting old;
            if (ready.TryGetValue(key, out old)) old.Picture.Dispose();
            ready[key] = new Waiting { Picture = picture, Order = ++readyCount };
            if (ready.Count <= MostReady) return;
            var stillWanted = new HashSet<PhotoKey>(wanted);
            foreach (PhotoKey gone in ready.Where(r => !stillWanted.Contains(r.Key)).OrderBy(r => r.Value.Order)
                .Take(ready.Count - MostReady).Select(r => r.Key).ToList())
            {
                ready[gone].Picture.Dispose();
                ready.Remove(gone);
            }
        }

        // A field's photo was saved, or not: then it's tried again later. Needs the lock.
        private void SavedOne(PhotoKey key, bool got)
        {
            if (!got)
            {
                // Without internet it just waits: that isn't a failed try.
                bool offline = SourcesOf(key).All(s => s.Unreachable);
                int tries;
                saveTries.TryGetValue(key, out tries);
                if (!offline) saveTries[key] = ++tries;
                if (tries < MostSaveTries)
                {
                    toSave.Enqueue(key);
                    return;
                }
                saveFailed++;
            }
            saveDone++;
            if (toSave.Count == 0 && saveDone >= saveTotal)
            {
                Log.EventWriter("[AgOpen] Field photos done: " + saveDone + (saveFailed > 0 ? ", " + saveFailed + " couldn't be got" : ""));
                saveTotal = 0;
                saveDone = 0;
                saveAsked = false;
            }
        }

        // The next photo to get: what the map needs, then the fields' photos. Needs the lock.
        private bool Next(out PhotoKey key, out bool forMap, out bool mayAsk)
        {
            DateTime now = DateTime.UtcNow;
            forMap = true;
            mayAsk = false;
            bool asked = false;
            foreach (PhotoKey candidate in wanted)
            {
                DateTime retry;
                if (ready.ContainsKey(candidate) || busy.Contains(candidate) || nothingHere.Contains(candidate)
                    || (retryAfter.TryGetValue(candidate, out retry) && now < retry)) continue;
                if (!asked)
                {
                    mayAsk = SafeAsk(MayLoadForMap);
                    asked = true;
                }
                key = candidate;
                return true;
            }

            forMap = false;
            mayAsk = true;
            if (toSave.Count > 0 && MaySave())
            {
                for (int i = toSave.Count; i > 0; i--)
                {
                    key = toSave.Dequeue();
                    if (CanAsk(key)) return true;
                    toSave.Enqueue(key);
                }
            }
            key = new PhotoKey();
            return false;
        }

        private static bool SafeAsk(Func<bool> ask)
        {
            try
            {
                return ask();
            }
            catch (Exception)
            {
                return false;
            }
        }

        // From the tablet, or else from the internet when that's allowed now.
        private bool Load(PhotoKey key, bool mayAsk, out Bitmap picture, out bool none)
        {
            picture = null;
            none = false;
            byte[] bytes = null;
            string file = FileOf(key);
            if (Saved(key, mayAsk))
            {
                try
                {
                    bytes = File.ReadAllBytes(file);
                }
                catch (IOException)
                {
                    bytes = null; // being replaced by the viewer right now: next time
                }
            }
            if (bytes == null && mayAsk) bytes = Download(key);
            if (bytes == null) return false;
            if (bytes.Length == NothingHere.Length)
            {
                none = true;
                return true;
            }
            try
            {
                picture = Decode(bytes);
                return true;
            }
            catch (ArgumentException)
            {
                // A damaged file (e.g. a power cut while saving): get it again another time.
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
                return false;
            }
        }

        /// <summary>Get a photo from the internet and save it. Null if that didn't work.</summary>
        private byte[] Download(PhotoKey key)
        {
            byte[] nothing = null;
            foreach (Source source in SourcesOf(key))
            {
                lock (sync)
                {
                    if (DateTime.UtcNow < source.RestUntil) continue;
                }
                byte[] bytes = Ask(source, key);
                if (bytes == null) continue;
                if (bytes != NothingHere) return Write(key, bytes);
                nothing = bytes; // perhaps the next one has it
            }
            return nothing != null ? Write(key, nothing) : null;
        }

        // One photo from one place: the photo, NothingHere, or null when it didn't work.
        private byte[] Ask(Source source, PhotoKey key)
        {
            bool reached = true, slow = false;
            string problem;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(Address(source, key));
                request.UserAgent = "AgOpenGPS-AgOpen (farm field maps)";
                request.Timeout = source.Seconds * 1000;
                request.ReadWriteTimeout = source.Seconds * 1000;
                byte[] bytes;
                using (var response = (HttpWebResponse)request.GetResponse())
                using (Stream stream = response.GetResponseStream())
                using (var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    bytes = buffer.ToArray();
                }
                if (IsPhoto(bytes))
                {
                    bool blank = IsBlank(bytes);
                    lock (sync)
                    {
                        source.RestUntil = DateTime.MinValue;
                        source.Unreachable = false;
                    }
                    return blank ? NothingHere : bytes;
                }
                problem = "it answered with something that isn't a photo"; // how it reports a problem
            }
            catch (WebException ex)
            {
                var response = ex.Response as HttpWebResponse;
                if (source.ReadyMade && response != null && response.StatusCode == HttpStatusCode.NotFound) return NothingHere;
                slow = ex.Status == WebExceptionStatus.Timeout;
                reached = ex.Status != WebExceptionStatus.NameResolutionFailure && ex.Status != WebExceptionStatus.ConnectFailure
                    && ex.Status != WebExceptionStatus.ProxyNameResolutionFailure;
                problem = ex.Message;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException)
            {
                problem = ex.Message; // cut off half way, or damaged
            }
            bool tell;
            lock (sync)
            {
                tell = reached && source.RestUntil == DateTime.MinValue;
                source.RestUntil = DateTime.UtcNow.AddSeconds(slow ? RetrySeconds * 5 : RetrySeconds);
                source.Unreachable = !reached;
            }
            if (tell) Log.EventWriter("[AgOpen] Photos from " + new Uri(source.Address).Host + ": " + problem);
            return null;
        }

        private static bool IsPhoto(byte[] bytes)
        {
            return bytes.Length > 100 && (bytes[0] == 0xFF && bytes[1] == 0xD8 || bytes[0] == 0x89 && bytes[1] == 0x50);
        }

        // Saved as a new file, then put in place, so a power cut never leaves half a photo
        // (and the Field Viewer, which shares the folder, never reads one).
        private static byte[] Write(PhotoKey key, byte[] bytes)
        {
            string file = FileOf(key);
            string fresh = file + "." + ProcessId + "-" + Thread.CurrentThread.ManagedThreadId.ToString(CultureInfo.InvariantCulture) + ".new";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllBytes(fresh, bytes);
                if (File.Exists(file)) File.Delete(file);
                File.Move(fresh, file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The viewer saved it at the same moment, or the disk is full: it's still shown.
                try
                {
                    if (File.Exists(fresh)) File.Delete(fresh);
                }
                catch (Exception)
                {
                }
            }
            return bytes;
        }

        // The photo, ready to go into a texture (32 bits a pixel, top row first).
        private static Bitmap Decode(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            using (var original = new Bitmap(stream))
            {
                var picture = new Bitmap(original.Width, original.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(picture))
                {
                    g.DrawImage(original, new Rectangle(0, 0, original.Width, original.Height),
                        0, 0, original.Width, original.Height, GraphicsUnit.Pixel);
                }
                return picture;
            }
        }

        // Where there are no photos, the services answer with a see-through picture or one in a single colour.
        private static bool IsBlank(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            using (var picture = new Bitmap(stream))
            {
                const int Steps = 12;
                Color first = picture.GetPixel(0, 0);
                for (int y = 0; y < Steps; y++)
                {
                    for (int x = 0; x < Steps; x++)
                    {
                        Color here = picture.GetPixel((picture.Width - 1) * x / (Steps - 1), (picture.Height - 1) * y / (Steps - 1));
                        if (here.ToArgb() != first.ToArgb() && (here.A > 0 || first.A > 0)) return false;
                    }
                }
                return true;
            }
        }

        #endregion
    }
}
