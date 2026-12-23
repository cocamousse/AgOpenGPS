using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using AgLibrary.Logging;
using AgOpenGPS.Core.Models;
using AgOpenGPS.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AgOpenGPS.AgOpen
{
    /// <summary>
    /// Every job on every tablet. At each sync, each job on the hub gets its own
    /// job folder here, named as on the tablet that started it, with all its
    /// coverage from every tablet; a folder already here is kept up to date. So any
    /// tablet can look at any job, and continue it: AgOpenGPS's section control
    /// then knows what the others covered, and this tablet's coverage goes to the
    /// same job under its own numbering (the hub keeps each tablet's apart).
    ///
    /// A job folder's coverage is only rewritten when the hub has coverage it
    /// doesn't (another tablet's work, or "Delete applied area" on another tablet),
    /// never while the job is open or holds work not yet at the hub, and never
    /// when that would drop coverage of this tablet's own the hub hasn't got (unless
    /// it was cleared on purpose). The rewrite is noted in agopen-job-copy.json
    /// before Sections.txt is replaced, so a power cut half way can never be taken
    /// for "Delete applied area" (AgOpenWork asks FinishRewrite first). A
    /// Sections.txt written from the hub starts with a "#hub-copy" line, which
    /// AgOpenGPS skips.
    ///
    /// Newest jobs come first, and a sync spends at most SecondsPerSync on them (less
    /// if someone is waiting to open a field); the rest follow at the next sync. A
    /// job is only made here once its field is on this tablet. A job folder deleted
    /// on this tablet stays deleted here (job-folders.json remembers every job folder
    /// this tablet has had); the job is still on the hub and the other tablets.
    ///
    /// Each job folder also gets agopen-job-hub.json: the hub's record of the job
    /// (sessions, acres, the tablet that started it, auto steer use), for the job
    /// prompt's Continue and for a job viewer.
    /// </summary>
    internal static class HubJobSync
    {
        /// <summary>The hub's record of a job (GET /jobs), kept up to date at each sync.</summary>
        public const string HubRecordFileName = "agopen-job-hub.json";

        /// <summary>What a job folder holds from the hub, and a coverage rewrite under way.</summary>
        public const string CopyFileName = "agopen-job-copy.json";

        private const string NewSectionsName = "Sections.hub.tmp";
        private const string KnownFileName = "job-folders.json"; // in HubSettings.Folder
        private const int SecondsPerSync = 40;
        private const int HeadLength = 64; // as AgOpenWork

        // The colour AgOpenGPS gives a patch whose colour is missing (SectionsFiles.Load).
        private static readonly vec3 PatchColour = new vec3(27, 151, 160);

        // Rewriting a job folder's coverage and taking a rewrite on never happen at once.
        private static readonly object RewriteLock = new object();

        /// <summary>Someone is waiting to open a field: leave the rest of the jobs for the next sync.</summary>
        public static volatile bool Hurry;

        /// <summary>How many coverage batches a tablet has sent for a job, and the last one's number.</summary>
        private class BatchCount
        {
            [JsonProperty("batches")]
            public int Batches;

            [JsonProperty("last_seq")]
            public int LastSeq = -1;
        }

        // agopen-job-copy.json
        private class CopyState
        {
            [JsonProperty("job_id")]
            public string JobId = "";

            /// <summary>The hub's coverage per tablet when Sections.txt was last written from it.</summary>
            [JsonProperty("coverage")]
            public Dictionary<string, BatchCount> Coverage = new Dictionary<string, BatchCount>(StringComparer.Ordinal);

            /// <summary>This tablet's next batch number then: later batches of its own are in the folder too.</summary>
            [JsonProperty("next_seq")]
            public int NextSeq;

            [JsonProperty("written_at")]
            public string WrittenAt;

            /// <summary>A rewrite of Sections.txt under way (null when none).</summary>
            [JsonProperty("pending")]
            public Rewrite Pending;
        }

        private class Rewrite
        {
            [JsonProperty("offset")]
            public long Offset;

            [JsonProperty("head")]
            public string Head = "";

            [JsonProperty("coverage")]
            public Dictionary<string, BatchCount> Coverage = new Dictionary<string, BatchCount>(StringComparer.Ordinal);

            [JsonProperty("next_seq")]
            public int NextSeq;

            [JsonProperty("any_coverage")]
            public bool AnyCoverage;

            [JsonProperty("last_coverage_at")]
            public string LastCoverageAt;
        }

        /// <summary>Bring every job on the hub down to this tablet (after the fields).</summary>
        public static void Run(HubConnection hub, HubSettings settings, string key, string tabletId, HubSyncContext context, HubSyncResult result)
        {
            if (string.IsNullOrEmpty(context.FieldsDirectory) || !Directory.Exists(context.FieldsDirectory)) return;
            if (string.IsNullOrEmpty(tabletId))
            {
                result.Notes.Add("Jobs: the hub didn't say which tablet this is, so jobs weren't brought down.");
                return;
            }

            HubResponse response = HubClient.Send(settings.ServerUrl, key, HttpMethod.Get, "/jobs", null, 120);
            JObject json = response.Ok ? response.Json() as JObject : null;
            JArray jobs = json != null ? json["jobs"] as JArray : null;
            if (jobs == null)
            {
                if (response.Reached && (response.Status == 404 || response.Status == 405))
                {
                    result.Notes.Add("The hub is older than this AgOpenGPS: update it to bring every job to every tablet.");
                }
                else
                {
                    result.Problems.Add("Jobs: " + (response.Ok ? "the hub's answer couldn't be read." : response.Error));
                }
                return;
            }
            result.JobsOnHub = jobs.Count;

            Dictionary<string, string> here = JobFolders(context.FieldsDirectory);
            Dictionary<string, string> masters = MasterFolders(context.FieldsDirectory);
            Dictionary<string, string> known = LoadKnown();
            int knownBefore = known.Count;
            foreach (KeyValuePair<string, string> pair in here) known[pair.Key] = Path.GetFileName(pair.Value);
            HashSet<string> queued = JobsWithQueuedRequests(hub);
            string tempRoot = Path.Combine(HubSettings.Folder, "Temp");
            Directory.CreateDirectory(tempRoot);

            DateTime until = DateTime.UtcNow.AddSeconds(SecondsPerSync);
            int later = 0, noField = 0, deletedHere = 0;
            IEnumerable<JObject> newestFirst = jobs.OfType<JObject>()
                .OrderByDescending(j => (string)j["started_at"] ?? "", StringComparer.Ordinal);
            foreach (JObject entry in newestFirst)
            {
                string id = (string)entry["id"] ?? "";
                if (id.Length == 0) continue;
                string label = (string)entry["folder_name"] ?? id;
                try
                {
                    string folder;
                    if (here.TryGetValue(id, out folder))
                    {
                        WriteHubRecord(folder, entry);
                        FinishRewrite(folder);
                        CopyState copy = LoadCopy(folder);
                        JObject work = LoadWork(folder);
                        if (!NeedsCoverage(entry, copy, work, tabletId))
                        {
                            result.JobsUnchanged++;
                            continue;
                        }
                        string why = WhyNotNow(folder, id, context, queued, work);
                        if (why == null && LosesOwnCoverage(entry, copy, work, tabletId)) why = "has coverage the hub hasn't got";
                        if (why != null)
                        {
                            result.JobsSkipped++;
                            result.Notes.Add("Job '" + Path.GetFileName(folder) + "' " + why + ", so its coverage isn't updated from the hub.");
                            continue;
                        }
                        if (Hurry || DateTime.UtcNow > until)
                        {
                            later++;
                            continue;
                        }
                        if (RefreshCoverage(settings, key, folder, id, tabletId, context)) result.JobsUpdated++;
                        else result.JobsSkipped++;
                    }
                    else if (known.ContainsKey(id))
                    {
                        deletedHere++; // its folder was deleted on this tablet
                    }
                    else
                    {
                        JObject field = entry["field"] as JObject;
                        string fieldId = field != null ? (string)field["id"] ?? "" : "";
                        string master;
                        if (fieldId.Length == 0 || !masters.TryGetValue(fieldId, out master))
                        {
                            noField++;
                            continue;
                        }
                        if (Hurry || DateTime.UtcNow > until)
                        {
                            later++;
                            continue;
                        }
                        string made = MakeJobFolder(settings, key, entry, tabletId, master, context.FieldsDirectory, tempRoot);
                        here[id] = made;
                        known[id] = Path.GetFileName(made);
                        result.JobsWritten++;
                        Log.EventWriter("[AgOpen] Job brought down from the hub: " + Path.GetFileName(made));
                    }
                }
                catch (Exception ex)
                {
                    result.JobsSkipped++;
                    result.Problems.Add("Job '" + label + "': " + ex.Message);
                    Log.EventWriter("[AgOpen] Bringing job '" + label + "' down failed: " + ex);
                }
            }
            if (known.Count != knownBefore || result.JobsWritten > 0) SaveKnown(known);
            if (deletedHere > 0)
            {
                result.Notes.Add(deletedHere.ToString(CultureInfo.InvariantCulture)
                    + (deletedHere == 1 ? " job was" : " jobs were") + " deleted on this tablet, so not brought down again.");
            }
            if (later > 0)
            {
                result.JobsLeft = later;
                result.Notes.Add(later.ToString(CultureInfo.InvariantCulture) + (later == 1 ? " job comes" : " jobs come") + " down at the next sync.");
            }
            if (noField > 0)
            {
                result.Notes.Add(noField.ToString(CultureInfo.InvariantCulture) + (noField == 1 ? " job has no field" : " jobs have no field")
                    + " on this tablet, so " + (noField == 1 ? "it isn't" : "they aren't") + " brought down.");
            }
        }

        /// <summary>
        /// What a job folder holds, for "Delete applied area": the last batch number
        /// from each tablet whose coverage came down into it, and "me" for this
        /// tablet's own (nextSeq is its next batch number). The hub clears just that,
        /// and keeps what another tablet sent since.
        /// </summary>
        public static JObject ClearUpTo(string folder, int nextSeq)
        {
            var upto = new JObject();
            CopyState copy = LoadCopy(folder);
            if (copy != null)
            {
                foreach (KeyValuePair<string, BatchCount> pair in copy.Coverage)
                {
                    if (pair.Value.LastSeq >= 0) upto[pair.Key] = pair.Value.LastSeq;
                }
            }
            if (nextSeq > 0) upto["me"] = nextSeq - 1;
            return upto;
        }

        #region Which folders

        // Every job folder this tablet has had: job id, folder name.
        private static Dictionary<string, string> LoadKnown()
        {
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            string path = Path.Combine(HubSettings.Folder, KnownFileName);
            try
            {
                JObject json = File.Exists(path) ? HubJson.ParseObject(File.ReadAllText(path)) : null;
                JObject jobs = json != null ? json["jobs"] as JObject : null;
                if (jobs != null)
                {
                    foreach (JProperty job in jobs.Properties()) known[job.Name] = (string)job.Value ?? "";
                }
            }
            catch (Exception ex)
            {
                Log.EventWriter("[AgOpen] Unreadable " + path + ": " + ex.Message);
            }
            return known;
        }

        private static void SaveKnown(Dictionary<string, string> known)
        {
            var jobs = new JObject();
            foreach (KeyValuePair<string, string> pair in known.OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase)) jobs[pair.Key] = pair.Value;
            HubFiles.WriteAllTextSafely(Path.Combine(HubSettings.Folder, KnownFileName),
                new JObject { ["about"] = "Every job folder this tablet has had. One deleted here isn't brought down from the hub again.", ["jobs"] = jobs }
                    .ToString(Formatting.Indented));
        }

        // Job folders here, by job id (the first folder found for a job).
        private static Dictionary<string, string> JobFolders(string fieldsDirectory)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string dir in Directory.GetDirectories(fieldsDirectory))
            {
                if (!File.Exists(Path.Combine(dir, AgOpenJob.FileName))) continue;
                AgOpenJob job = AgOpenJobs.Read(dir);
                if (job != null && !string.IsNullOrEmpty(job.JobId) && !found.ContainsKey(job.JobId)) found[job.JobId] = dir;
            }
            return found;
        }

        // Fields here (not job folders), by hub field id.
        private static Dictionary<string, string> MasterFolders(string fieldsDirectory)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string dir in Directory.GetDirectories(fieldsDirectory))
            {
                if (AgOpenJobs.IsJobFolder(dir) || !File.Exists(Path.Combine(dir, "Field.txt"))) continue;
                HubFieldState state = HubFieldState.Load(dir);
                if (state != null && state.FieldId.Length > 0 && !found.ContainsKey(state.FieldId)) found[state.FieldId] = dir;
            }
            return found;
        }

        // Jobs with requests still waiting in the outbox (coverage, sessions, finish...).
        private static HashSet<string> JobsWithQueuedRequests(HubConnection hub)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in hub.Outbox.Pending())
            {
                HubOutboxItem item = hub.Outbox.Read(file);
                string path = item != null ? item.Path ?? "" : "";
                if (!path.StartsWith("/jobs/", StringComparison.Ordinal)) continue;
                string rest = path.Substring("/jobs/".Length);
                int slash = rest.IndexOf('/');
                ids.Add(Uri.UnescapeDataString(slash < 0 ? rest : rest.Substring(0, slash)));
            }
            return ids;
        }

        // Why a job folder's coverage can't be rewritten right now, or null.
        private static string WhyNotNow(string folder, string id, HubSyncContext context, HashSet<string> queued, JObject work)
        {
            string name = Path.GetFileName(folder);
            if (context.FieldOpen && string.Equals(name, context.OpenFieldFolder, StringComparison.OrdinalIgnoreCase)) return "is open";
            if (IsOpenNow(folder, context)) return "is open";
            if (queued.Contains(id)) return "has work waiting to go to the hub";

            string sections = Path.Combine(folder, "Sections.txt");
            long sent = (long?)work["sections_offset"] ?? 0;
            if (File.Exists(sections) && new FileInfo(sections).Length > sent) return "has coverage not yet sent";
            return null;
        }

        // Open in AgOpenGPS now, or left open last time (AgOpenWork closes it at the next start).
        private static bool IsOpenNow(string folder, HubSyncContext context)
        {
            string name = Path.GetFileName(folder);
            string open = context.OpenFolderNow != null ? context.OpenFolderNow() : null;
            if (!string.IsNullOrEmpty(open) && string.Equals(open, name, StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(AgOpenWork.LeftOpenFolder(), name, StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Coverage

        // Does the hub have coverage this folder doesn't (or not have some it does)?
        private static bool NeedsCoverage(JObject entry, CopyState copy, JObject work, string tabletId)
        {
            Dictionary<string, BatchCount> onHub = Counts(entry["coverage"] as JObject);
            Dictionary<string, BatchCount> have = Have(copy, work, tabletId);
            if (onHub.Count != have.Count) return true;
            foreach (KeyValuePair<string, BatchCount> pair in onHub)
            {
                BatchCount mine;
                if (!have.TryGetValue(pair.Key, out mine) || mine.Batches != pair.Value.Batches || mine.LastSeq != pair.Value.LastSeq) return true;
            }
            return false;
        }

        // Would rewriting the folder from the hub drop coverage of this tablet's own
        // that the hub hasn't got (a batch it refused, a hub put back from a backup)?
        // Not if the job was cleared ("Delete applied area") since the folder last
        // matched the hub: then that coverage was meant to go.
        private static bool LosesOwnCoverage(JObject entry, CopyState copy, JObject work, string tabletId)
        {
            BatchCount haveMine, hubMine;
            if (!Have(copy, work, tabletId).TryGetValue(tabletId, out haveMine) || haveMine.Batches == 0) return false;
            Counts(entry["coverage"] as JObject).TryGetValue(tabletId, out hubMine);
            if (hubMine != null && hubMine.Batches >= haveMine.Batches && hubMine.LastSeq >= haveMine.LastSeq) return false;

            DateTime cleared, matched;
            if (!TryTime((string)entry["coverage_cleared_at"], out cleared)) return true;
            if (copy == null || !TryTime(copy.WrittenAt, out matched)) return false;
            return cleared <= matched;
        }

        // What a folder holds: the hub's coverage when it was last written from it,
        // plus this tablet's own batches sent since (all of them, for a job made here).
        private static Dictionary<string, BatchCount> Have(CopyState copy, JObject work, string tabletId)
        {
            var have = new Dictionary<string, BatchCount>(StringComparer.Ordinal);
            if (copy != null)
            {
                foreach (KeyValuePair<string, BatchCount> pair in copy.Coverage)
                {
                    have[pair.Key] = new BatchCount { Batches = pair.Value.Batches, LastSeq = pair.Value.LastSeq };
                }
            }
            int next = (int?)work["next_seq"] ?? 0;
            int since = copy != null ? copy.NextSeq : 0;
            if (next > since)
            {
                BatchCount mine;
                have.TryGetValue(tabletId, out mine);
                have[tabletId] = new BatchCount { Batches = (mine != null ? mine.Batches : 0) + (next - since), LastSeq = next - 1 };
            }
            return have;
        }

        private static Dictionary<string, BatchCount> Counts(JObject coverage)
        {
            var counts = new Dictionary<string, BatchCount>(StringComparer.Ordinal);
            if (coverage == null) return counts;
            foreach (JProperty tablet in coverage.Properties())
            {
                counts[tablet.Name] = new BatchCount
                {
                    Batches = (int?)tablet.Value["batches"] ?? 0,
                    LastSeq = (int?)tablet.Value["last_seq"] ?? -1
                };
            }
            return counts;
        }

        private static JArray DownloadCoverage(HubSettings settings, string key, string id)
        {
            HubResponse response = HubClient.Send(settings.ServerUrl, key, HttpMethod.Get,
                "/jobs/" + Uri.EscapeDataString(id) + "/coverage", null, 300);
            JObject json = response.Ok ? response.Json() as JObject : null;
            JArray batches = json != null ? json["batches"] as JArray : null;
            if (batches == null) throw new InvalidOperationException(response.Ok ? "its coverage couldn't be read from the hub" : response.Error);
            return batches;
        }

        // What a rewrite from these batches will hold, and this tablet's numbering after it.
        private static Rewrite Describe(JArray batches, string tabletId, JObject work)
        {
            var rewrite = new Rewrite();
            foreach (JObject batch in batches.OfType<JObject>())
            {
                string tablet = (string)batch["tablet_id"] ?? "";
                int seq = (int?)batch["seq"] ?? 0;
                BatchCount count;
                if (!rewrite.Coverage.TryGetValue(tablet, out count)) rewrite.Coverage[tablet] = count = new BatchCount();
                count.Batches++;
                count.LastSeq = Math.Max(count.LastSeq, seq);
                string at = (string)batch["recorded_at"];
                if (!string.IsNullOrEmpty(at) && Later(at, rewrite.LastCoverageAt)) rewrite.LastCoverageAt = at;
            }
            rewrite.AnyCoverage = batches.Count > 0;
            int next = work != null ? (int?)work["next_seq"] ?? 0 : 0;
            BatchCount own;
            if (rewrite.Coverage.TryGetValue(tabletId, out own)) next = Math.Max(next, own.LastSeq + 1);
            rewrite.NextSeq = next;
            return rewrite;
        }

        /// <summary>
        /// Write coverage from the hub as AgOpenGPS's Sections.txt: a "#hub-copy"
        /// line (AgOpenGPS skips it; it marks this copy), then each strip as a patch:
        /// its line count, its colour, then its points in the field's metres.
        /// </summary>
        private static void WriteSections(string path, JArray batches, LocalPlane plane)
        {
            using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                writer.WriteLine("#hub-copy " + Guid.NewGuid().ToString("N"));
                foreach (JObject batch in batches.OfType<JObject>())
                {
                    JArray strips = batch["strips"] as JArray;
                    if (strips == null) continue;
                    foreach (JArray strip in strips.OfType<JArray>())
                    {
                        var points = new List<vec3>(strip.Count);
                        foreach (JArray point in strip.OfType<JArray>())
                        {
                            if (point.Count < 2) continue;
                            GeoCoord local = plane.ConvertWgs84ToGeoCoord(new Wgs84((double)point[1], (double)point[0]));
                            if (double.IsNaN(local.Easting) || double.IsNaN(local.Northing)) continue;
                            points.Add(new vec3(local.Easting, local.Northing, 0));
                        }
                        // Pairs of left and right edge points: a whole number of pairs.
                        if (points.Count % 2 == 1) points.RemoveAt(points.Count - 1);
                        if (points.Count < 4) continue;
                        writer.WriteLine((points.Count + 1).ToString(CultureInfo.InvariantCulture));
                        writer.WriteLine(Line(PatchColour));
                        foreach (vec3 p in points) writer.WriteLine(Line(p));
                    }
                }
            }
        }

        private static string Line(vec3 p)
        {
            return FileIoUtils.FormatDouble(p.easting, 3) + "," + FileIoUtils.FormatDouble(p.northing, 3) + "," + FileIoUtils.FormatDouble(p.heading, 5);
        }

        // A job folder here gets the hub's coverage: written beside Sections.txt,
        // noted as under way, put in place, then taken on. False if the job was
        // opened meanwhile (it's done at the next sync).
        private static bool RefreshCoverage(HubSettings settings, string key, string folder, string id, string tabletId, HubSyncContext context)
        {
            JArray batches = DownloadCoverage(settings, key, id);
            var plane = new LocalPlane(FieldPlaneFiles.LoadOrigin(folder), new SharedFieldProperties());
            string fresh = Path.Combine(folder, NewSectionsName);
            WriteSections(fresh, batches, plane);

            lock (RewriteLock)
            {
                if (IsOpenNow(folder, context))
                {
                    File.Delete(fresh);
                    return false;
                }
                Rewrite rewrite = Describe(batches, tabletId, LoadWork(folder));
                rewrite.Offset = new FileInfo(fresh).Length;
                rewrite.Head = ReadHead(fresh);
                CopyState copy = LoadCopy(folder) ?? new CopyState { JobId = id };
                copy.Pending = rewrite;
                SaveCopy(folder, copy);

                string sections = Path.Combine(folder, "Sections.txt");
                if (File.Exists(sections)) File.Replace(fresh, sections, null);
                else File.Move(fresh, sections);
                FinishRewrite(folder);
            }
            Log.EventWriter("[AgOpen] Job " + Path.GetFileName(folder) + ": coverage brought up to date from the hub ("
                + batches.Count.ToString(CultureInfo.InvariantCulture) + " batches)");
            return true;
        }

        /// <summary>
        /// A coverage rewrite from the hub noted in this job folder: if the new
        /// Sections.txt is in place, the job's work state takes it on (nothing in it
        /// is sent again); if not (a power cut before it was), the note is dropped
        /// and the next sync does it again. Returns true if a rewrite was taken on.
        /// </summary>
        public static bool FinishRewrite(string folder)
        {
            lock (RewriteLock)
            {
                CopyState copy = LoadCopy(folder);
                if (copy == null || copy.Pending == null) return false;
                Rewrite pending = copy.Pending;
                string sections = Path.Combine(folder, "Sections.txt");
                bool inPlace = pending.Head.Length > 0 && File.Exists(sections)
                    && new FileInfo(sections).Length >= pending.Offset
                    && ReadHead(sections).StartsWith(pending.Head, StringComparison.Ordinal);
                if (inPlace)
                {
                    // Only what the new Sections.txt changes: sessions and "finished" are this tablet's own.
                    JObject work = LoadWork(folder);
                    work["sections_offset"] = pending.Offset;
                    work["sections_head"] = pending.Head;
                    work["next_seq"] = Math.Max((int?)work["next_seq"] ?? 0, pending.NextSeq);
                    work["job_sent"] = true; // the hub has the job: this tablet never sends it again
                    work["any_coverage"] = pending.AnyCoverage;
                    if (pending.LastCoverageAt != null && Later(pending.LastCoverageAt, (string)work["last_coverage_at"]))
                    {
                        work["last_coverage_at"] = pending.LastCoverageAt;
                    }
                    SaveWork(folder, work);

                    copy.Coverage = pending.Coverage;
                    copy.NextSeq = (int)work["next_seq"];
                    copy.WrittenAt = AgOpenJobs.HubTime(DateTime.UtcNow);
                }
                copy.Pending = null;
                SaveCopy(folder, copy);
                string fresh = Path.Combine(folder, NewSectionsName);
                if (File.Exists(fresh)) File.Delete(fresh);
                return inPlace;
            }
        }

        private static string ReadHead(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var bytes = new byte[Math.Min(HeadLength, stream.Length)];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = stream.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                return Encoding.UTF8.GetString(bytes, 0, read);
            }
        }

        #endregion

        #region New job folders

        // A job not on this tablet yet: made in a temporary folder from its field's
        // folder, with all its coverage, then moved into place in one step.
        private static string MakeJobFolder(HubSettings settings, string key, JObject entry, string tabletId, string masterDir,
            string fieldsDirectory, string tempRoot)
        {
            string id = (string)entry["id"];
            JArray batches = DownloadCoverage(settings, key, id);

            string temp = Path.Combine(tempRoot, "job-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                AgOpenJobs.CopyFromMaster(masterDir, temp);
                var plane = new LocalPlane(FieldPlaneFiles.LoadOrigin(temp), new SharedFieldProperties());
                string sections = Path.Combine(temp, "Sections.txt");
                WriteSections(sections, batches, plane);

                Rewrite written = Describe(batches, tabletId, null);
                var work = new JObject
                {
                    ["sections_offset"] = new FileInfo(sections).Length,
                    ["sections_head"] = ReadHead(sections),
                    ["next_seq"] = written.NextSeq,
                    ["job_sent"] = true,
                    ["any_coverage"] = written.AnyCoverage,
                    ["last_coverage_at"] = written.LastCoverageAt,
                    // Opening the copy to look at it must never finish the job at the hub:
                    // only coverage added here clears this (AgOpenWork), as for a job made here.
                    ["finished_at"] = (string)entry["finished_at"] ?? written.LastCoverageAt
                        ?? (string)entry["started_at"] ?? AgOpenJobs.HubTime(DateTime.UtcNow)
                };
                SaveWork(temp, work);
                SaveCopy(temp, new CopyState
                {
                    JobId = id,
                    Coverage = written.Coverage,
                    NextSeq = written.NextSeq,
                    WrittenAt = AgOpenJobs.HubTime(DateTime.UtcNow)
                });
                WriteHubRecord(temp, entry);

                string name = UniqueFolder(fieldsDirectory, FolderName(entry));
                string master = Path.GetFileName(masterDir);
                JArray review = entry["needs_review"] as JArray;
                AgOpenJobs.Save(temp, new AgOpenJob
                {
                    JobId = id,
                    FieldId = entry["field"] is JObject ? (string)entry["field"]["id"] : null,
                    FieldName = master,
                    MasterFolder = master,
                    Folder = name,
                    Operation = (string)entry["operation"],
                    Crop = (string)entry["crop"],
                    ImplementType = (string)entry["implement_type"],
                    Vehicle = (string)entry["vehicle"],
                    Tool = (string)entry["tool"],
                    FixLater = review != null && review.Any(r => (string)r == "fix_later"),
                    StartedAt = (string)entry["started_at"] ?? ""
                });
                // Edits made in the job folder (new lines...) count from here.
                FieldEdits.SetBase(temp);

                string folder = Path.Combine(fieldsDirectory, name);
                Directory.Move(temp, folder);
                return folder;
            }
            catch
            {
                try
                {
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
                catch (Exception cleanup)
                {
                    Log.EventWriter("[AgOpen] Couldn't remove " + temp + ": " + cleanup.Message);
                }
                throw;
            }
        }

        // The name the job's folder has on the tablet that started it.
        private static string FolderName(JObject entry)
        {
            string name = (string)entry["folder_name"] ?? "";
            foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad.ToString(), "");
            name = string.Join(" ", name.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
            if (name.Length > 100) name = name.Substring(0, 100).TrimEnd();
            if (name.Length > 0) return name;
            string started = (string)entry["started_at"] ?? "";
            string id = (string)entry["id"] ?? "";
            return ("JOB " + (started.Length >= 10 ? started.Substring(0, 10) : id.Substring(0, Math.Min(8, id.Length)))).ToUpperInvariant();
        }

        private static string UniqueFolder(string fieldsDirectory, string name)
        {
            if (!Directory.Exists(Path.Combine(fieldsDirectory, name))) return name;
            for (int n = 2; n < 1000; n++)
            {
                string numbered = name + " " + n.ToString(CultureInfo.InvariantCulture);
                if (!Directory.Exists(Path.Combine(fieldsDirectory, numbered))) return numbered;
            }
            return name + " " + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        #endregion

        #region Files

        // The hub's record of the job, rewritten only when it changes.
        private static void WriteHubRecord(string folder, JObject entry)
        {
            string path = Path.Combine(folder, HubRecordFileName);
            string text = entry.ToString(Formatting.Indented);
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            HubFiles.WriteAllTextSafely(path, text);
        }

        private static JObject LoadWork(string folder)
        {
            string path = Path.Combine(folder, AgOpenWork.FileName);
            try
            {
                return File.Exists(path) ? HubJson.ParseObject(File.ReadAllText(path)) : new JObject();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("its " + AgOpenWork.FileName + " couldn't be read: " + ex.Message, ex);
            }
        }

        private static void SaveWork(string folder, JObject work)
        {
            HubFiles.WriteAllTextSafely(Path.Combine(folder, AgOpenWork.FileName), work.ToString(Formatting.Indented));
        }

        private static CopyState LoadCopy(string folder)
        {
            string path = Path.Combine(folder, CopyFileName);
            if (!File.Exists(path)) return null;
            try
            {
                return JsonConvert.DeserializeObject<CopyState>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                Log.EventWriter("[AgOpen] Unreadable " + path + ": " + ex.Message);
                return null;
            }
        }

        private static void SaveCopy(string folder, CopyState copy)
        {
            HubFiles.WriteAllTextSafely(Path.Combine(folder, CopyFileName), JsonConvert.SerializeObject(copy, Formatting.Indented));
        }

        private static bool TryTime(string text, out DateTime utc)
        {
            utc = DateTime.MinValue;
            return !string.IsNullOrEmpty(text) && DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc);
        }

        // Is time a later than time b (b missing or unreadable: yes)?
        private static bool Later(string a, string b)
        {
            DateTime ta, tb;
            if (!TryTime(a, out ta)) return false;
            return !TryTime(b, out tb) || ta > tb;
        }

        #endregion
    }
}
