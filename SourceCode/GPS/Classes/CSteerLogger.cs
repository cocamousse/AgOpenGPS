// Steer tuning logger for AgOpenGPS.
//
// Turn it ON by creating the folder  Documents\AgOpenGPS\SteerLogs
// Turn it OFF by deleting or renaming that folder.
//
// While on, every time autosteer engages a new CSV file is started
// (one file per pass) and closed when autosteer disengages.
// Rows are written at the GPS fix rate (normally 10 Hz) and flushed
// to disk about once a second, so a pass can be read while it runs.
// The file header lists every steering setting in use, and a
// "# settings changed" block is written if any of them change mid-pass.

using AgLibrary.Logging;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace AgOpenGPS
{
    public class CSteerLogger
    {
        private readonly FormGPS mf;
        private StreamWriter writer;
        private DateTime passStart;
        private bool wasEngaged;
        private int rowCount;
        private string lastSettings = "";

        private const int FlushEveryRows = 10; // ~1 s at 10 Hz
        private const int SettingsCheckEveryRows = 50; // ~5 s at 10 Hz

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Setting names that matter for steering. Anything containing one of
        // these is written to the log header.
        private static readonly string[] SettingKeys =
        {
            "setAS_", "stanley", "purePursuit", "goalPoint", "maxSteer",
            "maxAngularVelocity", "wheelbase", "isStanleyUsed", "deadZone"
        };

        public CSteerLogger(FormGPS f)
        {
            mf = f;
        }

        public static string Folder => Path.Combine(RegistrySettings.baseDirectory, "SteerLogs");

        /// <summary>Call once per GPS fix, after the steer PGN is sent.</summary>
        public void Update()
        {
            try
            {
                bool engaged = mf.isBtnAutoSteerOn && mf.p_254.pgn[mf.p_254.status] == 1;

                if (engaged && !wasEngaged) Start();
                else if (!engaged && wasEngaged) Stop();
                wasEngaged = engaged;

                if (writer == null) return;

                WriteRow();
                rowCount++;

                if (rowCount % SettingsCheckEveryRows == 0)
                {
                    string now = SettingsSnapshot();
                    if (now != lastSettings)
                    {
                        writer.WriteLine("# settings changed at t=" + Seconds().ToString("F1", Inv));
                        WriteSettingsBlock(now);
                        lastSettings = now;
                    }
                }

                if (rowCount % FlushEveryRows == 0) writer.Flush();
            }
            catch (Exception ex)
            {
                Log.EventWriter("SteerLogger error: " + ex.Message);
                Stop();
            }
        }

        private void Start()
        {
            if (!Directory.Exists(Folder)) return; // logging is off

            passStart = DateTime.Now;
            rowCount = 0;
            string file = Path.Combine(Folder, "steer_" + passStart.ToString("yyyyMMdd_HHmmss", Inv) + ".csv");
            writer = new StreamWriter(file, false, Encoding.UTF8);

            writer.WriteLine("# AgOpenGPS steer log");
            writer.WriteLine("# start=" + passStart.ToString("yyyy-MM-dd HH:mm:ss", Inv));
            writer.WriteLine("# vehicle=" + RegistrySettings.vehicleProfileName);
            writer.WriteLine("# mode=" + (mf.isStanleyUsed ? "Stanley" : "PurePursuit"));
            lastSettings = SettingsSnapshot();
            WriteSettingsBlock(lastSettings);
            writer.WriteLine("t_s,speed_kmh,xte_cm,set_deg,actual_deg,err_deg,pwm,heading_deg,roll_deg,easting,northing,deadzone,reverse");
            writer.Flush();
        }

        private void Stop()
        {
            if (writer == null) return;
            try
            {
                writer.WriteLine("# end=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv)
                    + " rows=" + rowCount.ToString(Inv));
                writer.Flush();
                writer.Dispose();
            }
            catch { }
            writer = null;
        }

        private double Seconds() => (DateTime.Now - passStart).TotalSeconds;

        private void WriteRow()
        {
            short xteMm = mf.guidanceLineDistanceOff; // 32000 = no line
            double set = mf.guidanceLineSteerAngle * 0.01;
            double act = mf.mc.actualSteerAngleDegrees;
            double roll = mf.ahrs.imuRoll;
            string rollTxt = (Math.Abs(roll) > 9000) ? "" : roll.ToString("F2", Inv); // 88888 = no IMU

            var sb = new StringBuilder(128);
            sb.Append(Seconds().ToString("F2", Inv)).Append(',');
            sb.Append(mf.avgSpeed.ToString("F2", Inv)).Append(',');
            sb.Append(xteMm >= 29000 ? "" : (xteMm * 0.1).ToString("F1", Inv)).Append(',');
            sb.Append(set.ToString("F2", Inv)).Append(',');
            sb.Append(act.ToString("F2", Inv)).Append(',');
            sb.Append((set - act).ToString("F2", Inv)).Append(',');
            sb.Append(mf.mc.pwmDisplay.ToString(Inv)).Append(',');
            sb.Append((mf.fixHeading * 180.0 / Math.PI).ToString("F2", Inv)).Append(',');
            sb.Append(rollTxt).Append(',');
            sb.Append(mf.pivotAxlePos.easting.ToString("F3", Inv)).Append(',');
            sb.Append(mf.pivotAxlePos.northing.ToString("F3", Inv)).Append(',');
            sb.Append(mf.vehicle.isInDeadZone ? '1' : '0').Append(',');
            sb.Append(mf.isReverse ? '1' : '0');
            writer.WriteLine(sb.ToString());
        }

        private void WriteSettingsBlock(string snapshot)
        {
            foreach (string line in snapshot.Split('\n'))
                if (line.Length > 0) writer.WriteLine("# setting " + line);
        }

        // Reads every steering-related field from the settings objects by name,
        // so it keeps working if settings move between files in the fork.
        private static string SettingsSnapshot()
        {
            var sb = new StringBuilder();
            AddFields(sb, "Vehicle", Properties.VehicleSettings.Default);
            AddFields(sb, "Tool", Properties.ToolSettings.Default);
            return sb.ToString();
        }

        private static void AddFields(StringBuilder sb, string prefix, object settings)
        {
            if (settings == null) return;
            var members = settings.GetType()
                .GetMembers(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m is FieldInfo || (m is PropertyInfo p && p.CanRead && p.GetIndexParameters().Length == 0))
                .Where(m => SettingKeys.Any(k => m.Name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(m => m.Name, StringComparer.Ordinal);

            foreach (var m in members)
            {
                object v = m is FieldInfo f ? f.GetValue(settings) : ((PropertyInfo)m).GetValue(settings);
                string txt = v is IFormattable fm ? fm.ToString(null, Inv) : (v?.ToString() ?? "");
                sb.Append(prefix).Append('.').Append(m.Name).Append('=').Append(txt).Append('\n');
            }
        }
    }
}
