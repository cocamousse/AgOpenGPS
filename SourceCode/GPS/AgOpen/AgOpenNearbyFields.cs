using System;
using System.Collections.Generic;
using System.IO;
using AgLibrary.Logging;
using AgOpenGPS.Core.Models;
using OpenTK.Graphics.OpenGL;

namespace AgOpenGPS.AgOpen
{
    /// <summary>
    /// The fields around the tractor on AgOpenGPS's map, whether a field is open or
    /// not: each one's outline, dashed, with its name in the middle. View only: a tap
    /// on them does nothing. The open field, and a job's own field, are left out
    /// (AgOpenGPS draws those itself). Works offline, on the field folders on the
    /// tablet (job folders are copies of their fields, so they're left out too).
    ///
    /// Every couple of seconds it picks the fields within NearbyM of the tractor and
    /// turns their outlines into the map's metres (once per field, until its files or
    /// the map's origin change); each frame only draws what it picked, and skips what
    /// is out of view.
    /// </summary>
    public class AgOpenNearbyFields
    {
        private const double NearbyM = 1000.0; // the user's choice: further out isn't much use
        private const int CheckEveryMs = 2000;
        private const int ReadFieldsEverySeconds = 30;

        private readonly FormGPS mf;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        private List<FieldOnTablet> fields = new List<FieldOnTablet>();
        private DateTime fieldsReadUtc = DateTime.MinValue;
        private readonly Dictionary<string, Outline> outlines = new Dictionary<string, Outline>(StringComparer.OrdinalIgnoreCase);
        private List<Outline> shown = new List<Outline>();
        private string openFolder;
        private string openMaster;
        private bool problemLogged;
        private bool drawProblemLogged;

        private class FieldOnTablet
        {
            public AgOpenFieldEntry Entry;
            public AgOpenFieldShape Shape;
        }

        // One field's outline in the map's metres, and where its name goes.
        private class Outline
        {
            public string Name = "";
            public AgOpenFieldShape Shape;
            public LocalPlane Plane;
            public readonly List<double[]> Rings = new List<double[]>(); // e0, n0, e1, n1, ...
            public double LabelE, LabelN;
            public double MinE = double.MaxValue, MinN = double.MaxValue, MaxE = double.MinValue, MaxN = double.MinValue;
        }

        public AgOpenNearbyFields(FormGPS mf)
        {
            this.mf = mf;
            timer.Interval = CheckEveryMs;
            timer.Tick += (s, e) => Check();
        }

        public void Start()
        {
            timer.Start();
        }

        public void Stop()
        {
            timer.Stop();
            shown = new List<Outline>();
        }

        /// <summary>Field folders changed (e.g. after a hub sync): read them again on the next check.</summary>
        public void FieldsChanged()
        {
            fieldsReadUtc = DateTime.MinValue;
        }

        private void Check()
        {
            try
            {
                CheckNow();
            }
            catch (Exception ex)
            {
                // A bad field file must never stop AgOpenGPS: note it once and carry on.
                if (!problemLogged)
                {
                    problemLogged = true;
                    Log.EventWriter("[AgOpen] Nearby fields problem: " + ex);
                }
            }
        }

        private void CheckNow()
        {
            if (mf.IsDisposed || mf.AgOpenShuttingDown) return;
            Wgs84? here = mf.AgOpenPosition();
            LocalPlane plane = mf.AppModel.LocalPlane;
            if (!here.HasValue || plane == null)
            {
                shown = new List<Outline>();
                return;
            }

            if ((DateTime.UtcNow - fieldsReadUtc).TotalSeconds >= ReadFieldsEverySeconds) ReadFields();
            NoteOpenField();

            var picked = new List<Outline>();
            foreach (FieldOnTablet field in fields)
            {
                if (string.Equals(field.Entry.Folder, openFolder, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(field.Entry.Folder, openMaster, StringComparison.OrdinalIgnoreCase)) continue;
                if (field.Shape.Fences.Count == 0 || !field.Shape.Origin.HasValue) continue;

                double? distance = AgOpenFields.DistanceFrom(field.Shape, here.Value);
                if (!distance.HasValue || distance.Value > NearbyM) continue;
                picked.Add(OutlineOf(field.Entry.Folder, field.Shape, plane));
            }
            shown = picked;
        }

        private void ReadFields()
        {
            fieldsReadUtc = DateTime.UtcNow;
            var list = new List<FieldOnTablet>();
            foreach (AgOpenFieldEntry entry in AgOpenFields.List(RegistrySettings.fieldsDirectory, null))
            {
                list.Add(new FieldOnTablet { Entry = entry, Shape = AgOpenFields.Shape(entry) });
            }
            fields = list;

            // Forget outlines of fields that are gone or have changed.
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FieldOnTablet field in list) keep.Add(field.Entry.Folder);
            var gone = new List<string>();
            foreach (string name in outlines.Keys)
            {
                if (!keep.Contains(name)) gone.Add(name);
            }
            foreach (string name in gone) outlines.Remove(name);
        }

        // The open field (AgOpenGPS draws it), and for a job folder, the field it's a copy of.
        private void NoteOpenField()
        {
            string open = mf.isJobStarted ? mf.currentFieldDirectory : null;
            if (string.IsNullOrEmpty(open))
            {
                openFolder = null;
                openMaster = null;
                return;
            }
            if (string.Equals(open, openFolder, StringComparison.OrdinalIgnoreCase)) return;
            openFolder = open;
            AgOpenJob job = AgOpenJobs.Read(Path.Combine(RegistrySettings.fieldsDirectory, open));
            openMaster = job != null ? job.MasterFolder : null;
        }

        // The field's outline in the map's metres: from the field's own metres through
        // lat/lon, as both may be measured from different points.
        private Outline OutlineOf(string name, AgOpenFieldShape shape, LocalPlane plane)
        {
            Outline cached;
            if (outlines.TryGetValue(name, out cached) && cached.Shape == shape && cached.Plane == plane) return cached;

            var outline = new Outline { Name = name, Shape = shape, Plane = plane };
            var fieldPlane = new LocalPlane(shape.Origin.Value, new SharedFieldProperties());
            foreach (List<vec3> fence in shape.Fences)
            {
                var ring = new double[fence.Count * 2];
                for (int i = 0; i < fence.Count; i++)
                {
                    Wgs84 point = fieldPlane.ConvertGeoCoordToWgs84(new GeoCoord(fence[i].northing, fence[i].easting));
                    GeoCoord onMap = plane.ConvertWgs84ToGeoCoord(point);
                    ring[2 * i] = onMap.Easting;
                    ring[2 * i + 1] = onMap.Northing;
                    outline.MinE = Math.Min(outline.MinE, onMap.Easting);
                    outline.MaxE = Math.Max(outline.MaxE, onMap.Easting);
                    outline.MinN = Math.Min(outline.MinN, onMap.Northing);
                    outline.MaxN = Math.Max(outline.MaxN, onMap.Northing);
                }
                outline.Rings.Add(ring);
            }
            PlaceName(outline);
            outlines[name] = outline;
            return outline;
        }

        // The middle of the outer boundary (its centroid). A bent field (an L, a
        // horseshoe) can have its centroid outside, and a field with a pond can have
        // it in the pond: then the middle of the widest stretch across the field at
        // that height.
        private static void PlaceName(Outline outline)
        {
            double[] ring = outline.Rings[0];
            int n = ring.Length / 2;
            double e0 = ring[0], n0 = ring[1]; // measured from the first point, for precision
            double twiceArea = 0, ce = 0, cn = 0;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                double xi = ring[2 * i] - e0, yi = ring[2 * i + 1] - n0;
                double xj = ring[2 * j] - e0, yj = ring[2 * j + 1] - n0;
                double cross = xj * yi - xi * yj;
                twiceArea += cross;
                ce += (xj + xi) * cross;
                cn += (yj + yi) * cross;
            }
            double labelE, labelN;
            if (Math.Abs(twiceArea) > 1e-6)
            {
                labelE = e0 + ce / (3 * twiceArea);
                labelN = n0 + cn / (3 * twiceArea);
            }
            else
            {
                labelE = (outline.MinE + outline.MaxE) / 2;
                labelN = (outline.MinN + outline.MaxN) / 2;
            }

            if (!InField(outline.Rings, labelE, labelN))
            {
                // Where the line across the field at that height crosses its boundaries
                // (the outer one and any around ponds): inside are every other stretch.
                var crossings = new List<double>();
                foreach (double[] r in outline.Rings)
                {
                    int count = r.Length / 2;
                    for (int i = 0, j = count - 1; i < count; j = i++)
                    {
                        double yi = r[2 * i + 1], yj = r[2 * j + 1];
                        if ((yi > labelN) == (yj > labelN)) continue;
                        double xi = r[2 * i], xj = r[2 * j];
                        crossings.Add(xi + (labelN - yi) / (yj - yi) * (xj - xi));
                    }
                }
                crossings.Sort();
                double widest = -1;
                for (int k = 0; k + 1 < crossings.Count; k += 2)
                {
                    double width = crossings[k + 1] - crossings[k];
                    if (width > widest)
                    {
                        widest = width;
                        labelE = (crossings[k] + crossings[k + 1]) / 2;
                    }
                }
            }
            outline.LabelE = labelE;
            outline.LabelN = labelN;
        }

        // Inside the outer boundary and outside every inner one.
        private static bool InField(List<double[]> rings, double e, double n)
        {
            if (!Inside(rings[0], e, n)) return false;
            for (int i = 1; i < rings.Count; i++)
            {
                if (Inside(rings[i], e, n)) return false;
            }
            return true;
        }

        private static bool Inside(double[] ring, double e, double n)
        {
            bool inside = false;
            int count = ring.Length / 2;
            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                double xi = ring[2 * i], yi = ring[2 * i + 1], xj = ring[2 * j], yj = ring[2 * j + 1];
                if ((yi > n) != (yj > n) && e < (xj - xi) * (n - yi) / (yj - yi) + xi) inside = !inside;
            }
            return inside;
        }

        #region Drawing (each frame, from the map's drawing)

        /// <summary>Draw the nearby fields: called from AgOpenGPS's map drawing, every frame.</summary>
        public void Draw()
        {
            List<Outline> list = shown;
            if (list.Count == 0) return;
            try
            {
                DrawNow(list);
            }
            catch (Exception ex)
            {
                if (!drawProblemLogged)
                {
                    drawProblemLogged = true;
                    Log.EventWriter("[AgOpen] Drawing nearby fields failed: " + ex);
                }
            }
            finally
            {
                GL.Disable(EnableCap.LineStipple);
            }
        }

        private void DrawNow(List<Outline> list)
        {
            double[] frustum = mf.frustum;
            var inView = new List<Outline>(list.Count);
            foreach (Outline outline in list)
            {
                if (!OutOfView(outline, frustum)) inView.Add(outline);
            }
            if (inView.Count == 0) return;

            // Dashed light lines: not to be taken for the open field's own boundary.
            GL.Enable(EnableCap.Blend);
            GL.Enable(EnableCap.LineStipple);
            GL.LineStipple(2, 0x00FF);
            GL.LineWidth(2.5f);
            GL.Color4(0.92f, 0.92f, 0.92f, 0.85f);
            foreach (Outline outline in inView)
            {
                foreach (double[] ring in outline.Rings)
                {
                    GL.Begin(PrimitiveType.LineLoop);
                    for (int i = 0; i < ring.Length; i += 2) GL.Vertex3(ring[i], ring[i + 1], 0);
                    GL.End();
                }
            }
            GL.Disable(EnableCap.LineStipple);

            foreach (Outline outline in inView) DrawName(outline);
        }

        // The name in the middle of the field, centred, the way up the map is drawn,
        // with a dark shadow so it reads over coverage and the background.
        private void DrawName(Outline outline)
        {
            if (string.IsNullOrEmpty(outline.Name)) return;
            Camera camera = mf.camera;

            // As AgOpenGPS's own map lettering (Font.DrawText3D) sizes and turns it.
            bool upright = camera.PitchInDegrees < -45;
            double size = upright
                ? Math.Pow(-camera.camSetDistance, 0.8) / 800
                : Math.Pow(-camera.camSetDistance, 0.85) / 1000;
            if (double.IsNaN(size) || size <= 0) return;
            double turn = camera.FollowDirectionHint ? -mf.camHeading * Math.PI / 180 : 0;
            double cos = Math.Cos(turn), sin = Math.Sin(turn);

            double width = outline.Name.Length * Core.DrawLib.Font.CharXSpacing * size;
            double height = Core.DrawLib.Font.GlyphHeight * size;
            double e = outline.LabelE - cos * width / 2;
            double n = outline.LabelN - sin * width / 2;
            if (!upright)
            {
                // Lying flat: half a letter down, so the words sit on the middle.
                e += sin * height / 2;
                n -= cos * height / 2;
            }

            double shadow = 1.5 * size;
            GL.Color4(0f, 0f, 0f, 0.75f);
            mf.font.DrawText3D(e + shadow * (cos + (upright ? 0 : sin)), n + shadow * (sin - (upright ? 0 : cos)), outline.Name, mf.camHeading);
            GL.Color4(1f, 1f, 1f, 0.95f);
            mf.font.DrawText3D(e, n, outline.Name, mf.camHeading);
        }

        // Entirely on the far side of one of the view's edges (AgOpenGPS's frustum)?
        private static bool OutOfView(Outline outline, double[] f)
        {
            if (f == null || f.Length < 24) return false;
            foreach (int p in new[] { 0, 4, 16, 20, 8, 12 })
            {
                double a = f[p], b = f[p + 1], d = f[p + 3];
                if (a * outline.MinE + b * outline.MinN + d <= 0 && a * outline.MaxE + b * outline.MinN + d <= 0
                    && a * outline.MinE + b * outline.MaxN + d <= 0 && a * outline.MaxE + b * outline.MaxN + d <= 0) return true;
            }
            return false;
        }

        #endregion
    }
}
