using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using log4net;
using MissionPlanner.ArduPilot;

namespace MissionPlanner.Utilities
{
    /// <summary>
    /// Feeds the live link into <see cref="FlightAnalytics"/> twice a second, whichever screen is showing, and
    /// keeps a record of every finding raised or cleared in LogDir/analytics for the post-flight debrief.
    /// CurrentState holds display units; everything is converted back to SI here, so the engine stays pure.
    /// No WinForms here: it also runs in the Android / Mac build.
    /// </summary>
    public static class FlightAnalyticsFeed
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FlightAnalyticsFeed));

        /// <summary>GCS setting: usable fuel in the tank, cc (no autopilot parameter carries it).</summary>
        public const string FuelCapacityKey = "analytics_fuel_capacity_cc";
        /// <summary>GCS settings: engine cylinder head caution / warning, °C.</summary>
        public const string HeadTempCautionKey = "analytics_cht_caution", HeadTempWarningKey = "analytics_cht_warning";

        public static FlightAnalytics Engine { get; } = new FlightAnalytics();

        /// <summary>Raised on the feed's thread for every finding raised, escalated, eased or cleared.</summary>
        public static event Action<FlightAnalytics.FindingChange> Changed;

        /// <summary>Copy of the current findings, safe to read from any thread.</summary>
        public static IList<FlightAnalytics.Finding> Findings
        {
            get
            {
                lock (Engine)
                    return Engine.Findings;
            }
        }

        public static FlightAnalytics.Metrics Metrics
        {
            get
            {
                lock (Engine)
                    return Engine.Current;
            }
        }

        /// <summary>When the last sample was taken (UTC), for "analysing" vs "waiting" displays.</summary>
        public static DateTime LastSample { get; private set; }

        public static bool Flying { get; private set; }

        private static System.Threading.Timer timer;
        private static readonly DateTime start = DateTime.UtcNow;
        private static int busy;
        private static object lastMav;

        public static void Start()
        {
            if (timer != null)
                return;
            timer = new System.Threading.Timer(_ => Tick(), null, 1000, 500);
        }

        public static void Stop()
        {
            timer?.Dispose();
            timer = null;
        }

        private static void Tick()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1)
                return;
            try
            {
                var port = MainV2.comPort;
                var mav = port?.MAV;
                var cs = mav?.cs;
                if (port?.BaseStream == null || !port.BaseStream.IsOpen || cs == null)
                    return;

                if (!ReferenceEquals(mav, lastMav))
                {
                    lastMav = mav;
                    motorChannels = null;
                    lock (Engine)
                        Engine.Reset();
                }

                var s = Build(mav, cs, (DateTime.UtcNow - start).TotalSeconds);
                IList<FlightAnalytics.FindingChange> changes;
                lock (Engine)
                {
                    ApplyLimits();
                    changes = Engine.Update(s);
                }

                LastSample = DateTime.UtcNow;
                Flying = s.Flying;
                foreach (var c in changes)
                {
                    Record(c, cs);
                    try
                    {
                        Changed?.Invoke(c);
                    }
                    catch (Exception ex)
                    {
                        log.Debug(ex);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Debug(ex);
            }
            finally
            {
                busy = 0;
            }
        }

        private static void ApplyLimits()
        {
            var l = Engine.Limit;
            l.HeadTempCaution = Setting(HeadTempCautionKey, 200);
            l.HeadTempWarning = Setting(HeadTempWarningKey, 230);
        }

        public static double Setting(string key, double fallback)
        {
            try
            {
                var v = Settings.Instance[key];
                if (!string.IsNullOrWhiteSpace(v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    return d;
            }
            catch
            {
            }

            return fallback;
        }

        private static double Param(MAVState mav, string name)
        {
            try
            {
                if (mav.param.ContainsKey(name))
                    return mav.param[name].Value;
            }
            catch
            {
            }

            return double.NaN;
        }

        private static double Positive(double v) => double.IsNaN(v) || v <= 0 ? double.NaN : v;

        private static double Speed(float v) => CurrentState.multiplierspeed > 0 ? v / CurrentState.multiplierspeed : v;

        /// <summary>CurrentState into an SI sample. Public for tests and log replay.</summary>
        public static FlightAnalytics.Sample Build(MAVState mav, CurrentState cs, double time)
        {
            var family = FlightCommands.CurrentFamily();
            var s = new FlightAnalytics.Sample
            {
                Time = time,
                Family = family,
                Armed = cs.armed,
                Mode = cs.mode ?? "",
            };

            // in the air: the autopilot's landed state when it sends one, otherwise armed and moving or up
            var altM = CurrentState.multiplieralt > 0 ? cs.alt / CurrentState.multiplieralt : cs.alt;
            if (cs.landed_state >= 2 && cs.landed_state <= 4)
                s.Flying = cs.armed;
            else if (cs.landed_state == 1)
                s.Flying = false;
            else
                s.Flying = cs.armed && (altM > 2 || Speed(cs.groundspeed) > 3);

            // energy
            s.BatteryPct = cs.battery_remaining >= 0 && cs.battery_remaining <= 100 && cs.battery_voltage > 0 ? cs.battery_remaining : -1;
            s.BatteryVoltage = cs.battery_voltage > 0 ? cs.battery_voltage : double.NaN;
            s.CurrentA = cs.current >= 0 && cs.battery_voltage > 0 ? cs.current : double.NaN;
            s.UsedMah = cs.battery_usedmah > 0 ? cs.battery_usedmah : double.NaN;
            s.CapacityMah = Positive(Param(mav, "BATT_CAPACITY"));
            s.FcRemainingMin = cs.battery_remainmin > 0 ? cs.battery_remainmin : double.NaN;

            // navigation
            var home = cs.HomeLocation;
            if (home != null && (home.Lat != 0 || home.Lng != 0) && (cs.lat != 0 || cs.lng != 0))
            {
                var here = new PointLatLngAlt(cs.lat, cs.lng);
                s.DistHomeM = here.GetDistance(home);
                s.BearingToHomeDeg = here.GetBearing(home);
            }

            s.AltHomeM = altM;
            s.GroundspeedMs = Speed(cs.groundspeed);
            s.GroundCourseDeg = cs.groundcourse;
            s.AirspeedMs = Speed(cs.airspeed);
            s.HasAirspeedSensor = Param(mav, "ARSPD_TYPE") > 0;
            if (cs.wind_vel > 0 || cs.wind_dir != 0)
            {
                s.WindFromDeg = cs.wind_dir;
                s.WindMs = Speed(cs.wind_vel);
            }

            var cruise = Positive(Param(mav, "AIRSPEED_CRUISE"));
            if (double.IsNaN(cruise))
                cruise = Positive(Param(mav, "TRIM_ARSPD_CM")) / 100.0;
            s.CruiseAirspeedMs = cruise;
            var rtl = Positive(Param(mav, "RTL_SPEED"));
            if (double.IsNaN(rtl))
                rtl = Positive(Param(mav, "WPNAV_SPEED"));
            s.ReturnSpeedMs = rtl / 100.0;

            // airframe
            s.VibeX = cs.vibex;
            s.VibeY = cs.vibey;
            s.VibeZ = cs.vibez;
            if (cs.vibex == 0 && cs.vibey == 0 && cs.vibez == 0)
                s.VibeX = s.VibeY = s.VibeZ = double.NaN; // no VIBRATION messages
            else
                s.ClipTotal = (double)cs.vibeclip0 + cs.vibeclip1 + cs.vibeclip2;
            if (cs.ekfvelv > 0 || cs.ekfposhor > 0 || cs.ekfposvert > 0 || cs.ekfcompv > 0)
            {
                s.EkfVel = cs.ekfvelv;
                s.EkfPosH = cs.ekfposhor;
                s.EkfPosV = cs.ekfposvert;
                s.EkfCompass = cs.ekfcompv;
            }

            s.MotorPwm = MotorOutputs(mav, cs);

            // engine
            s.HasEfi = Param(mav, "EFI_TYPE") > 0 || cs.efi_rpm > 0 || cs.efi_headtemp > 0;
            if (s.HasEfi)
            {
                s.EngineRpm = cs.efi_rpm;
                s.HeadTempC = cs.efi_headtemp > 0 ? cs.efi_headtemp : double.NaN;
                s.FuelFlowCcMin = cs.efi_fuelflow;
                s.FuelUsedCc = cs.efi_fuelconsumed;
                s.FuelCapacityCc = Positive(Setting(FuelCapacityKey, double.NaN));
                s.EfiHealth = cs.efi_health;
            }

            // link
            s.LinkQualityPct = LinkPercent(mav);
            return s;
        }

        /// <summary>
        /// Share of packets arriving, from the MAVLink sequence numbers (received / (received + lost)), and 0 once
        /// nothing has arrived for 3 s. CurrentState.linkqualitygcs is not used: a separate once-a-second decay pulls
        /// it towards 0 whenever its timer and the packet stamps disagree, so it shows 0% on a lossless link.
        /// </summary>
        public static double LinkPercent(MAVState mav)
        {
            if (mav == null)
                return double.NaN;
            if ((DateTime.UtcNow - mav.lastvalidpacket).TotalSeconds > 3)
                return 0;
            var ok = mav.packetsnotlost;
            var lost = mav.packetslost;
            if (ok <= 0)
                return double.NaN;
            return Math.Max(0, Math.Min(100, ok / (ok + Math.Max(0, lost)) * 100.0));
        }

        // ---- motor outputs: the channels whose SERVOn_FUNCTION is Motor1..Motor8 (33..40), in motor order

        private static List<PropertyInfo> motorChannels;
        private static int motorParamCount;

        private static IList<double> MotorOutputs(MAVState mav, CurrentState cs)
        {
            try
            {
                if (motorChannels == null || motorParamCount != mav.param.Count)
                {
                    motorParamCount = mav.param.Count;
                    var map = new SortedDictionary<int, PropertyInfo>();
                    for (int ch = 1; ch <= 32; ch++)
                    {
                        var f = Param(mav, "SERVO" + ch + "_FUNCTION");
                        if (f >= 33 && f <= 40 && !map.ContainsKey((int)f))
                        {
                            var p = typeof(CurrentState).GetProperty("ch" + ch + "out");
                            if (p != null)
                                map[(int)f] = p;
                        }
                    }

                    motorChannels = map.Values.ToList();
                }

                if (motorChannels.Count == 0)
                    return null;
                return motorChannels.Select(p => Convert.ToDouble(p.GetValue(cs))).ToList();
            }
            catch
            {
                return null;
            }
        }

        // ---- the record for the debrief

        private static void Record(FlightAnalytics.FindingChange c, CurrentState cs)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{c.Change}\t{c.Finding.Severity}\t{c.Finding.Id}\t{c.Finding.Title}\t{c.Finding.Detail}\t" +
                       $"{cs.lat.ToString(CultureInfo.InvariantCulture)},{cs.lng.ToString(CultureInfo.InvariantCulture)}\t{cs.mode}";
            log.Info("Analytics " + line.Replace('\t', ' '));
            try
            {
                var dir = Path.Combine(Settings.Instance.LogDir, "analytics");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log"), line + Environment.NewLine);
            }
            catch (Exception ex)
            {
                log.Debug(ex);
            }
        }
    }
}
