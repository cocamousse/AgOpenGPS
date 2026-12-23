using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using AgLibrary.Logging;
using AgOpenGPS.Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenTK.Graphics.OpenGL;
using GlPixelFormat = OpenTK.Graphics.OpenGL.PixelFormat;

namespace AgOpenGPS.AgOpen
{
    /// <summary>
    /// Draws the satellite photos (AgOpenPhotos) on AgOpenGPS's map: over the field
    /// surface, under everything else (a field's own background picture, coverage,
    /// boundaries, lines). Called from the map's drawing every frame, with its camera set.
    ///
    /// Two layers: photos about as sharp as the screen round the middle of the view, and
    /// photos two levels less sharp over the whole view, which show wherever a sharp one
    /// isn't there yet. Photos go into textures a few a frame; the least used go when
    /// there are too many. At night they're dimmed.
    ///
    /// The switches (File menu, kept in AgOpenHub\photos.json): show the photos, and load
    /// photos as you drive (uses the internet away from home).
    /// </summary>
    internal sealed class AgOpenSatellite
    {
        private const int MostTextures = 100;
        private const int UploadsPerFrame = 4;
        private const int MostSharp = 48;    // sharp photos in view, the nearest the middle first
        private const int SharpReach = 8;    // looked for up to 8 squares from the middle
        private const int MostBackdrop = 36;
        private const double FarthestM = 4000; // how far out the view is filled
        private const double Height = -0.08;   // over the field surface (-0.10), under the field's picture (-0.05)
        private const string SettingsFileName = "photos.json";

        private readonly FormGPS mf;
        private readonly AgOpenPhotos photos;

        private class Texture
        {
            public int Id;
            public long Frame;
        }

        private readonly Dictionary<PhotoKey, Texture> textures = new Dictionary<PhotoKey, Texture>();
        private readonly Dictionary<PhotoKey, double[]> corners = new Dictionary<PhotoKey, double[]>();
        private LocalPlane cornersPlane;
        private long frame;
        private bool problemLogged;

        // The switches, read by the photo loaders on their own threads too.
        private volatile bool show = true;
        private volatile bool loadWhileDriving;

        public AgOpenSatellite(FormGPS mf, AgOpenPhotos photos)
        {
            this.mf = mf;
            this.photos = photos;
            LoadSettings();
        }

        /// <summary>Show the photos behind the map.</summary>
        public bool Show
        {
            get { return show; }
            set
            {
                show = value;
                SaveSettings();
                if (!value) photos.Want(new List<PhotoKey>());
            }
        }

        /// <summary>Load the photos of wherever the tractor goes, using the internet away from home.</summary>
        public bool LoadWhileDriving
        {
            get { return loadWhileDriving; }
            set
            {
                loadWhileDriving = value;
                SaveSettings();
            }
        }

        #region Settings

        private void LoadSettings()
        {
            try
            {
                string path = Path.Combine(HubSettings.Folder, SettingsFileName);
                if (!File.Exists(path)) return;
                JObject json = HubJson.ParseObject(File.ReadAllText(path));
                show = (bool?)json["show"] ?? true;
                loadWhileDriving = (bool?)json["load_while_driving"] ?? false;
            }
            catch (Exception ex)
            {
                Log.EventWriter("[AgOpen] Photo settings couldn't be read: " + ex.Message);
            }
        }

        private void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(HubSettings.Folder);
                HubFiles.WriteAllTextSafely(Path.Combine(HubSettings.Folder, SettingsFileName),
                    new JObject { ["show"] = show, ["load_while_driving"] = loadWhileDriving }.ToString(Formatting.Indented));
            }
            catch (Exception ex)
            {
                Log.EventWriter("[AgOpen] Photo settings couldn't be saved: " + ex.Message);
            }
        }

        #endregion

        #region Fields

        /// <summary>
        /// Each field's outline as a box in degrees: the fields with a boundary (jobs are
        /// copies of their fields), and the open folder if given. Reads the field folders:
        /// not for the drawing thread.
        /// </summary>
        public static List<DegreeBox> FieldBoxes(string fieldsDirectory, string openFolder)
        {
            var boxes = new List<DegreeBox>();
            List<AgOpenFieldEntry> entries = AgOpenFields.List(fieldsDirectory, null);
            if (openFolder != null && !entries.Exists(e => string.Equals(e.FieldDirectory, openFolder, StringComparison.OrdinalIgnoreCase)))
            {
                entries.Add(new AgOpenFieldEntry { Folder = Path.GetFileName(openFolder), FieldDirectory = openFolder });
            }
            foreach (AgOpenFieldEntry entry in entries)
            {
                AgOpenFieldShape shape = AgOpenFields.Shape(entry);
                if (shape.Fences.Count == 0 || !shape.Origin.HasValue) continue;
                double minE = double.MaxValue, minN = double.MaxValue, maxE = double.MinValue, maxN = double.MinValue;
                foreach (vec3 point in shape.Fences[0])
                {
                    minE = Math.Min(minE, point.easting);
                    maxE = Math.Max(maxE, point.easting);
                    minN = Math.Min(minN, point.northing);
                    maxN = Math.Max(maxN, point.northing);
                }
                var plane = new LocalPlane(shape.Origin.Value, new SharedFieldProperties());
                Wgs84 a = plane.ConvertGeoCoordToWgs84(new GeoCoord(minN, minE));
                Wgs84 b = plane.ConvertGeoCoordToWgs84(new GeoCoord(maxN, maxE));
                Wgs84 c = plane.ConvertGeoCoordToWgs84(new GeoCoord(minN, maxE));
                Wgs84 d = plane.ConvertGeoCoordToWgs84(new GeoCoord(maxN, minE));
                var box = new DegreeBox
                {
                    MinLat = Math.Min(Math.Min(a.Latitude, b.Latitude), Math.Min(c.Latitude, d.Latitude)),
                    MaxLat = Math.Max(Math.Max(a.Latitude, b.Latitude), Math.Max(c.Latitude, d.Latitude)),
                    MinLon = Math.Min(Math.Min(a.Longitude, b.Longitude), Math.Min(c.Longitude, d.Longitude)),
                    MaxLon = Math.Max(Math.Max(a.Longitude, b.Longitude), Math.Max(c.Longitude, d.Longitude))
                };
                // A job open in its field's own outline adds nothing.
                if (!boxes.Exists(o => o.MinLat == box.MinLat && o.MaxLat == box.MaxLat && o.MinLon == box.MinLon && o.MaxLon == box.MaxLon))
                {
                    boxes.Add(box);
                }
            }
            return boxes;
        }

        #endregion

        #region Drawing (every frame, with the map's camera set)

        public void Draw()
        {
            if (!show)
            {
                if (textures.Count > 0) ForgetTextures();
                return;
            }
            try
            {
                DrawNow();
            }
            catch (Exception ex)
            {
                if (!problemLogged)
                {
                    problemLogged = true;
                    Log.EventWriter("[AgOpen] Drawing the satellite photos failed: " + ex);
                }
            }
            finally
            {
                GL.Disable(EnableCap.Texture2D);
                GL.BindTexture(TextureTarget.Texture2D, 0);
                GL.Disable(EnableCap.Blend); // as the map had it before the field surface
            }
        }

        private void DrawNow()
        {
            LocalPlane plane = mf.AppModel.LocalPlane;
            if (plane == null || (plane.Origin.Latitude == 0 && plane.Origin.Longitude == 0)) return;
            if (plane != cornersPlane || corners.Count > 4000)
            {
                corners.Clear();
                cornersPlane = plane;
            }
            frame++;

            // What the view covers on the ground, and how sharp the photos should be.
            var modelview = new float[16];
            var projection = new float[16];
            var viewport = new int[4];
            GL.GetFloat(GetPName.ModelviewMatrix, modelview);
            GL.GetFloat(GetPName.ProjectionMatrix, projection);
            GL.GetInteger(GetPName.Viewport, viewport);
            GroundView view = GroundView.Of(Array.ConvertAll(modelview, v => (double)v),
                Array.ConvertAll(projection, v => (double)v), viewport, FarthestM);
            if (view == null) return;

            Wgs84 middle = plane.ConvertGeoCoordToWgs84(new GeoCoord(view.CentreN, view.CentreE));
            int sharpLevel = AgOpenPhotos.LevelFor(view.PixelsPerMetre, middle.Latitude);

            // The view's box, in the map projection's metres.
            double left = double.MaxValue, right = double.MinValue, bottom = double.MaxValue, top = double.MinValue;
            foreach (double[] point in view.Footprint)
            {
                Wgs84 w = plane.ConvertGeoCoordToWgs84(new GeoCoord(point[1], point[0]));
                double x, y;
                Mercator.FromLatLon(w.Latitude, w.Longitude, out x, out y);
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                bottom = Math.Min(bottom, y);
                top = Math.Max(top, y);
            }
            double midX, midY;
            Mercator.FromLatLon(middle.Latitude, middle.Longitude, out midX, out midY);

            // Less sharp photos over the whole view: as many as needed, not too many.
            int backdropLevel = Math.Max(AgOpenPhotos.LowestLevel, sharpLevel - 2);
            while (backdropLevel > AgOpenPhotos.LowestLevel
                && AgOpenPhotos.CountCovering(left, bottom, right, top, backdropLevel) > MostBackdrop) backdropLevel--;

            // Sharp photos round the middle of the view (the tractor, unless the map is panned).
            double reach = Mercator.SquareSize(AgOpenPhotos.GridLevel(sharpLevel)) * SharpReach;
            double sLeft = Math.Max(left, midX - reach), sRight = Math.Min(right, midX + reach);
            double sBottom = Math.Max(bottom, midY - reach), sTop = Math.Min(top, midY + reach);

            float bright = mf.isDay ? 1f : 0.6f;
            GL.Enable(EnableCap.Blend);
            GL.Enable(EnableCap.Texture2D);
            GL.Color4(bright, bright, bright, 1f);

            var lacking = new List<PhotoKey>();
            int uploads = 0;
            if (AgOpenPhotos.CountCovering(left, bottom, right, top, backdropLevel) <= MostBackdrop * 2)
            {
                DrawLayer(AgOpenPhotos.Covering(left, bottom, right, top, backdropLevel, midX, midY), MostBackdrop * 2, plane, lacking, ref uploads);
            }
            if (sharpLevel > backdropLevel && sLeft < sRight && sBottom < sTop)
            {
                DrawLayer(AgOpenPhotos.Covering(sLeft, sBottom, sRight, sTop, sharpLevel, midX, midY), MostSharp, plane, lacking, ref uploads);
            }
            photos.Want(lacking);

            if (textures.Count > MostTextures) ForgetOldest();
        }

        // The photos of one level that are in view, at most so many, the first ones first.
        private void DrawLayer(List<PhotoKey> keys, int most, LocalPlane plane, List<PhotoKey> lacking, ref int uploads)
        {
            double[] frustum = mf.frustum;
            int inView = 0;
            foreach (PhotoKey key in keys)
            {
                double[] c = CornersOf(key, plane);
                if (!InView(c, frustum)) continue;
                if (++inView > most) break;

                Texture texture;
                if (!textures.TryGetValue(key, out texture))
                {
                    if (photos.IsNothingHere(key)) continue;
                    Bitmap picture = uploads < UploadsPerFrame ? photos.TakeReady(key) : null;
                    if (picture == null)
                    {
                        lacking.Add(key);
                        continue;
                    }
                    texture = new Texture { Id = Upload(picture) };
                    textures[key] = texture;
                    uploads++;
                }
                texture.Frame = frame;

                // The photo's top row is its north edge.
                GL.BindTexture(TextureTarget.Texture2D, texture.Id);
                GL.Begin(PrimitiveType.Quads);
                GL.TexCoord2(0, 0); GL.Vertex3(c[0], c[1], Height); // north-west
                GL.TexCoord2(1, 0); GL.Vertex3(c[2], c[3], Height); // north-east
                GL.TexCoord2(1, 1); GL.Vertex3(c[4], c[5], Height); // south-east
                GL.TexCoord2(0, 1); GL.Vertex3(c[6], c[7], Height); // south-west
                GL.End();
            }
        }

        // The photo's corners in the map's metres: north-west, north-east, south-east, south-west.
        private double[] CornersOf(PhotoKey key, LocalPlane plane)
        {
            double[] c;
            if (corners.TryGetValue(key, out c)) return c;
            double left, top, size;
            AgOpenPhotos.Edges(key, out left, out top, out size);
            double[] xs = { left, left + size, left + size, left };
            double[] ys = { top, top, top - size, top - size };
            c = new double[8];
            for (int i = 0; i < 4; i++)
            {
                double lat, lon;
                Mercator.ToLatLon(xs[i], ys[i], out lat, out lon);
                GeoCoord local = plane.ConvertWgs84ToGeoCoord(new Wgs84(lat, lon));
                c[2 * i] = local.Easting;
                c[2 * i + 1] = local.Northing;
            }
            corners[key] = c;
            return c;
        }

        // Some of it inside AgOpenGPS's view (its frustum, on the ground)?
        private static bool InView(double[] c, double[] f)
        {
            if (f == null || f.Length < 24) return true;
            foreach (int p in new[] { 0, 4, 16, 20, 8, 12 })
            {
                double a = f[p], b = f[p + 1], d = f[p + 3];
                bool allOut = true;
                for (int i = 0; i < 8; i += 2)
                {
                    if (a * c[i] + b * c[i + 1] + d > 0)
                    {
                        allOut = false;
                        break;
                    }
                }
                if (allOut) return false;
            }
            return true;
        }

        private static int Upload(Bitmap picture)
        {
            int id = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, id);
            BitmapData data = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height),
                ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, data.Width, data.Height, 0,
                    GlPixelFormat.Bgra, PixelType.UnsignedByte, data.Scan0);
            }
            finally
            {
                picture.UnlockBits(data);
                picture.Dispose();
            }
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            // No seams: the edge pixels aren't blended with the far side of the photo.
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            return id;
        }

        private void ForgetOldest()
        {
            var old = new List<KeyValuePair<PhotoKey, Texture>>();
            foreach (KeyValuePair<PhotoKey, Texture> pair in textures)
            {
                if (pair.Value.Frame != frame) old.Add(pair);
            }
            old.Sort((a, b) => a.Value.Frame.CompareTo(b.Value.Frame));
            for (int i = 0; i < old.Count && textures.Count > MostTextures * 3 / 4; i++)
            {
                GL.DeleteTexture(old[i].Value.Id);
                textures.Remove(old[i].Key);
            }
        }

        private void ForgetTextures()
        {
            foreach (Texture texture in textures.Values) GL.DeleteTexture(texture.Id);
            textures.Clear();
        }

        #endregion

        /// <summary>
        /// Where the camera looks on the ground (the map's metres): the corners of the view
        /// and its middle, cut off FarthestM out, and how many screen pixels a metre is in
        /// the middle.
        /// </summary>
        internal sealed class GroundView
        {
            public readonly List<double[]> Footprint = new List<double[]>();
            public double CentreE, CentreN;
            public double PixelsPerMetre;

            public static GroundView Of(double[] modelview, double[] projection, int[] viewport, double farthest)
            {
                double[] both = Multiply(projection, modelview);
                double[] inverse;
                if (!Invert(both, out inverse) || viewport[2] <= 0 || viewport[3] <= 0) return null;

                var view = new GroundView();
                double[] centre;
                if (!Ground(inverse, 0, 0, out centre)) return null;
                view.CentreE = centre[0];
                view.CentreN = centre[1];

                foreach (double[] corner in new[] { new[] { -1.0, -1.0 }, new[] { 1.0, -1.0 }, new[] { 1.0, 1.0 }, new[] { -1.0, 1.0 } })
                {
                    double[] point;
                    Ground(inverse, corner[0], corner[1], out point);
                    double de = point[0] - centre[0], dn = point[1] - centre[1];
                    double distance = Math.Sqrt(de * de + dn * dn);
                    if (distance > farthest)
                    {
                        point[0] = centre[0] + de * farthest / distance;
                        point[1] = centre[1] + dn * farthest / distance;
                    }
                    view.Footprint.Add(point);
                }
                view.Footprint.Add(centre);

                // A metre east and a metre north of the middle, on the screen.
                double[] here = Screen(both, viewport, centre[0], centre[1]);
                double[] east = Screen(both, viewport, centre[0] + 1, centre[1]);
                double[] north = Screen(both, viewport, centre[0], centre[1] + 1);
                if (here == null || east == null || north == null) return null;
                view.PixelsPerMetre = Math.Max(Distance(here, east), Distance(here, north));
                if (double.IsNaN(view.PixelsPerMetre) || view.PixelsPerMetre <= 0) return null;
                return view;
            }

            // Where the line of sight through this point of the screen (-1 to 1 across and up)
            // meets the ground. False when it doesn't within the view: then the far end, flat.
            private static bool Ground(double[] inverse, double sx, double sy, out double[] point)
            {
                double[] near = Unproject(inverse, sx, sy, -1);
                double[] far = Unproject(inverse, sx, sy, 1);
                if (near == null || far == null)
                {
                    point = new[] { 0.0, 0.0 };
                    return false;
                }
                if ((near[2] > 0) != (far[2] > 0))
                {
                    double t = near[2] / (near[2] - far[2]);
                    point = new[] { near[0] + t * (far[0] - near[0]), near[1] + t * (far[1] - near[1]) };
                    return true;
                }
                point = new[] { far[0], far[1] };
                return false;
            }

            private static double[] Unproject(double[] inverse, double x, double y, double z)
            {
                double[] r = Transform(inverse, x, y, z, 1);
                if (Math.Abs(r[3]) < 1e-12) return null;
                return new[] { r[0] / r[3], r[1] / r[3], r[2] / r[3] };
            }

            private static double[] Screen(double[] both, int[] viewport, double e, double n)
            {
                double[] r = Transform(both, e, n, 0, 1);
                if (r[3] <= 1e-12) return null; // behind the camera
                return new[] { (r[0] / r[3] + 1) / 2 * viewport[2], (r[1] / r[3] + 1) / 2 * viewport[3] };
            }

            private static double Distance(double[] a, double[] b)
            {
                double dx = a[0] - b[0], dy = a[1] - b[1];
                return Math.Sqrt(dx * dx + dy * dy);
            }

            // OpenGL's matrices are stored a column at a time.
            private static double[] Transform(double[] m, double x, double y, double z, double w)
            {
                return new[]
                {
                    m[0] * x + m[4] * y + m[8] * z + m[12] * w,
                    m[1] * x + m[5] * y + m[9] * z + m[13] * w,
                    m[2] * x + m[6] * y + m[10] * z + m[14] * w,
                    m[3] * x + m[7] * y + m[11] * z + m[15] * w
                };
            }

            private static double[] Multiply(double[] a, double[] b)
            {
                var r = new double[16];
                for (int col = 0; col < 4; col++)
                {
                    for (int row = 0; row < 4; row++)
                    {
                        double sum = 0;
                        for (int k = 0; k < 4; k++) sum += a[k * 4 + row] * b[col * 4 + k];
                        r[col * 4 + row] = sum;
                    }
                }
                return r;
            }

            private static bool Invert(double[] m, out double[] inverse)
            {
                var inv = new double[16];
                inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15] + m[9] * m[7] * m[14] + m[13] * m[6] * m[11] - m[13] * m[7] * m[10];
                inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15] - m[8] * m[7] * m[14] - m[12] * m[6] * m[11] + m[12] * m[7] * m[10];
                inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15] + m[8] * m[7] * m[13] + m[12] * m[5] * m[11] - m[12] * m[7] * m[9];
                inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14] - m[8] * m[6] * m[13] - m[12] * m[5] * m[10] + m[12] * m[6] * m[9];
                inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15] - m[9] * m[3] * m[14] - m[13] * m[2] * m[11] + m[13] * m[3] * m[10];
                inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15] + m[8] * m[3] * m[14] + m[12] * m[2] * m[11] - m[12] * m[3] * m[10];
                inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15] - m[8] * m[3] * m[13] - m[12] * m[1] * m[11] + m[12] * m[3] * m[9];
                inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14] + m[8] * m[2] * m[13] + m[12] * m[1] * m[10] - m[12] * m[2] * m[9];
                inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15] + m[5] * m[3] * m[14] + m[13] * m[2] * m[7] - m[13] * m[3] * m[6];
                inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15] - m[4] * m[3] * m[14] - m[12] * m[2] * m[7] + m[12] * m[3] * m[6];
                inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15] + m[4] * m[3] * m[13] + m[12] * m[1] * m[7] - m[12] * m[3] * m[5];
                inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14] - m[4] * m[2] * m[13] - m[12] * m[1] * m[6] + m[12] * m[2] * m[5];
                inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11] - m[5] * m[3] * m[10] - m[9] * m[2] * m[7] + m[9] * m[3] * m[6];
                inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11] + m[4] * m[3] * m[10] + m[8] * m[2] * m[7] - m[8] * m[3] * m[6];
                inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11] - m[4] * m[3] * m[9] - m[8] * m[1] * m[7] + m[8] * m[3] * m[5];
                inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10] + m[4] * m[2] * m[9] + m[8] * m[1] * m[6] - m[8] * m[2] * m[5];
                double det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
                inverse = inv;
                if (Math.Abs(det) < 1e-30) return false;
                for (int i = 0; i < 16; i++) inv[i] /= det;
                return true;
            }
        }
    }
}
