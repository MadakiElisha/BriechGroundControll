using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MissionPlanner.ArduPilot
{
    /// <summary>
    /// In-flight analytics: watches the telemetry stream while the aircraft flies and turns it into findings the
    /// pilot can act on ("not enough battery to get home against this wind", "vibration has been climbing for two
    /// minutes", "engine running rough"), plus the derived figures behind them (endurance, time needed to get
    /// home, headwind on the way back, motor spread...).
    ///
    /// Design rules, because a monitor that cries wolf gets ignored:
    ///  - every check looks at a rolling window, never a single sample;
    ///  - a finding is raised only after its condition has held for a while and cleared only after it has been
    ///    gone for a while (hysteresis), so turns, mode changes and gusts don't flicker it;
    ///  - nothing here commands the aircraft. The autopilot's own failsafes stay in charge; this explains and
    ///    warns earlier.
    ///
    /// Pure logic: the caller feeds <see cref="Sample"/>s (SI units) at about 1-5 Hz and reads
    /// <see cref="Findings"/> and <see cref="Metrics"/>. Unit tested with synthetic flights.
    /// </summary>
    public class FlightAnalytics
    {
        public enum Severity
        {
            Info,
            Caution,
            Warning
        }

        public enum Area
        {
            Energy,
            Engine,
            Airframe,
            Navigation,
            Link
        }

        public class Finding
        {
            public string Id;
            public Area Area;
            public Severity Severity;
            public string Title;
            /// <summary>Why, with the numbers, and what to consider doing.</summary>
            public string Detail;
            /// <summary>Sample time (s) when this finding was raised at its current severity.</summary>
            public double Since;

            public override string ToString() => $"{Severity} {Id}: {Title} - {Detail}";
        }

        public enum Change
        {
            Raised,
            Escalated,
            Eased,
            Cleared
        }

        public class FindingChange
        {
            public Change Change;
            public Finding Finding;

            public override string ToString() => $"{Change}: {Finding}";
        }

        /// <summary>One telemetry snapshot, SI units. Unknown values are NaN (or -1 where noted).</summary>
        public class Sample
        {
            public double Time;  // seconds, any monotonic origin
            public FlightCommandProfile.Family Family;
            public bool Armed;
            public bool Flying;
            public string Mode = "";

            // energy
            public double BatteryPct = -1;          // -1 unknown
            public double BatteryVoltage = double.NaN;
            public double CurrentA = double.NaN;
            public double UsedMah = double.NaN;
            public double CapacityMah = double.NaN; // BATT_CAPACITY
            public double FcRemainingMin = double.NaN; // autopilot's own estimate, if it sends one

            // navigation
            public double DistHomeM = double.NaN;
            public double BearingToHomeDeg = double.NaN;
            public double AltHomeM = double.NaN;     // height above home
            public double GroundspeedMs = double.NaN;
            public double GroundCourseDeg = double.NaN;
            public double AirspeedMs = double.NaN;
            public bool HasAirspeedSensor;
            public double WindFromDeg = double.NaN;
            public double WindMs = double.NaN;
            public double CruiseAirspeedMs = double.NaN;  // planes: AIRSPEED_CRUISE / TRIM_ARSPD_CM
            public double ReturnSpeedMs = double.NaN;     // copters: RTL_SPEED / WPNAV_SPEED

            // airframe
            public double VibeX = double.NaN, VibeY = double.NaN, VibeZ = double.NaN;
            public double ClipTotal = double.NaN;    // sum of the three clipping counters
            public double EkfVel = double.NaN, EkfPosH = double.NaN, EkfPosV = double.NaN, EkfCompass = double.NaN;
            /// <summary>PWM (µs) of each VTOL / multirotor motor output, in motor order.</summary>
            public IList<double> MotorPwm;

            // engine (EFI)
            public bool HasEfi;
            public double EngineRpm = double.NaN;
            public double HeadTempC = double.NaN;
            public double FuelFlowCcMin = double.NaN;
            public double FuelUsedCc = double.NaN;
            public double FuelCapacityCc = double.NaN; // from the GCS settings; no autopilot parameter for it
            public int EfiHealth = -1;                 // 1 = healthy, 0 = not, -1 unknown

            // link
            public double LinkQualityPct = double.NaN;
        }

        /// <summary>Thresholds. Defaults follow ArduPilot's own guidance where it has some.</summary>
        public class Limits
        {
            // energy: margin = endurance / time needed to get home and land
            public double EnergyCautionRatio = 1.5, EnergyCautionExtraMin = 3;
            public double EnergyWarningRatio = 1.15, EnergyWarningExtraMin = 1;
            public double LandingDescentMs = 1.5;     // VTOL / copter landing, for the time needed
            public double MinReturnSpeedMs = 3;

            // vibration (m/s²): ArduPilot wiki: below 30 is normal, above 60 is a problem
            public double VibeCaution = 30, VibeWarning = 60;
            public double VibeRisePerMin = 6;         // slope that counts as "climbing"

            // EKF normalised variances: 0.5 / 0.8, as the EKF status display colours them
            public double EkfCaution = 0.5, EkfWarning = 0.8;

            // wind, as a fraction of cruise airspeed (planes) or absolute (copters)
            public double WindCautionFraction = 0.6, WindWarningFraction = 0.85;
            public double CopterWindCautionMs = 10, CopterWindWarningMs = 14;

            // airspeed sensor sanity (planes in forward flight)
            public double AirspeedStuckBelowMs = 3, AirspeedStuckGroundspeedMs = 12;
            public double AirspeedMismatchMs = 7;

            // link
            public double LinkCautionPct = 70, LinkWarningPct = 40;

            // motors (µs)
            public double MotorSpreadCaution = 200, MotorSpreadWarning = 320, MotorSaturatedPwm = 1950;

            // engine: DLE-style two-strokes; cylinder head limits from the operator's engine manual
            public double HeadTempCaution = 200, HeadTempWarning = 230;
            public double EngineRoughCv = 0.12;       // RPM coefficient of variation that counts as rough
            public double EngineRunningRpm = 1500, EngineStoppedRpm = 500;
        }

        /// <summary>The derived figures, for display. NaN when not known.</summary>
        public class Metrics
        {
            public double EnduranceMin = double.NaN;      // battery
            public double FuelEnduranceMin = double.NaN;  // engine fuel
            public double NeededHomeMin = double.NaN;     // fly home and land, with the wind
            public double ReturnGroundspeedMs = double.NaN;
            public double HeadwindHomeMs = double.NaN;    // + = against us on the way home
            public double AvgCurrentA = double.NaN;
            public double FuelBurnCcMin = double.NaN;
            public double VibeMax = double.NaN;
            public double VibeTrendPerMin = double.NaN;
            public double ClipsLastMin = double.NaN;
            public double EkfWorst = double.NaN;
            public double MotorSpreadUs = double.NaN;
            public double EngineRpmCv = double.NaN;
            public double LinkAvgPct = double.NaN;
            public double AirspeedErrorMs = double.NaN;   // measured minus expected from ground velocity and wind
        }

        public Limits Limit { get; } = new Limits();
        public Metrics Current { get; private set; } = new Metrics();

        private readonly Dictionary<string, Latch> latches = new Dictionary<string, Latch>();
        private readonly Dictionary<string, Series> series = new Dictionary<string, Series>();
        private List<Series> motorSeries = new List<Series>();
        private double lastTime = double.NaN;
        private double engineSeenRunningAt = double.NaN;

        /// <summary>Active findings, most severe first.</summary>
        public IList<Finding> Findings =>
            latches.Values.Where(l => l.Active != null).Select(l => l.Active)
                .OrderByDescending(f => f.Severity).ThenBy(f => f.Since).ToList();

        public Severity? Worst
        {
            get
            {
                var all = Findings;
                return all.Count == 0 ? (Severity?)null : all[0].Severity;
            }
        }

        public void Reset()
        {
            latches.Clear();
            series.Clear();
            motorSeries.Clear();
            Current = new Metrics();
            lastTime = double.NaN;
            engineSeenRunningAt = double.NaN;
        }

        /// <summary>Feed one sample; returns what changed (raised, escalated, eased, cleared).</summary>
        public IList<FindingChange> Update(Sample s)
        {
            var changes = new List<FindingChange>();
            if (s == null)
                return changes;
            // a jump back in time (log replay restarted, new connection) starts over
            if (!double.IsNaN(lastTime) && (s.Time < lastTime || s.Time - lastTime > 120))
                Reset();
            lastTime = s.Time;

            var m = new Metrics();
            var wanted = new Dictionary<string, Finding>();

            Record(s);
            Energy(s, m, wanted);
            Fuel(s, m, wanted);
            Engine(s, m, wanted);
            Vibration(s, m, wanted);
            Ekf(s, m, wanted);
            Wind(s, m, wanted);
            Airspeed(s, m, wanted);
            Motors(s, m, wanted);
            Link(s, m, wanted);

            Current = m;

            // feed every known latch (and the new ones) with what this sample wants
            foreach (var id in latches.Keys.Union(wanted.Keys).ToList())
            {
                if (!latches.TryGetValue(id, out var latch))
                    latches[id] = latch = new Latch();
                wanted.TryGetValue(id, out var want);
                var change = latch.Step(s.Time, want);
                if (change != null)
                    changes.Add(change);
            }

            return changes;
        }

        // ----------------------------------------------------------------------------------------------------
        // the checks

        private void Record(Sample s)
        {
            Add("current", s.Time, s.CurrentA, 90);
            Add("fuelflow", s.Time, s.FuelFlowCcMin, 90);
            Add("rpm", s.Time, s.EngineRpm, 15);
            Add("cht", s.Time, s.HeadTempC, 30);
            var vibe = Max3(s.VibeX, s.VibeY, s.VibeZ);
            Add("vibe", s.Time, vibe, 180);
            Add("clip", s.Time, s.ClipTotal, 70);
            Add("ekf", s.Time, Max(s.EkfVel, s.EkfPosH, s.EkfPosV, s.EkfCompass), 20);
            Add("link", s.Time, s.LinkQualityPct, 30);
            Add("wind", s.Time, s.WindMs, 30);
            Add("airspeed", s.Time, s.AirspeedMs, 15);
            Add("gs", s.Time, s.GroundspeedMs, 15);

            if (s.MotorPwm != null && s.MotorPwm.Count > 0)
            {
                if (motorSeries.Count != s.MotorPwm.Count)
                    motorSeries = s.MotorPwm.Select(_ => new Series(12)).ToList();
                for (int i = 0; i < s.MotorPwm.Count; i++)
                    if (!double.IsNaN(s.MotorPwm[i]) && s.MotorPwm[i] > 0)
                        motorSeries[i].Add(s.Time, s.MotorPwm[i]);
            }
        }

        private static bool IsPlane(FlightCommandProfile.Family f) =>
            f == FlightCommandProfile.Family.FixedWing || f == FlightCommandProfile.Family.QuadPlane;

        private static bool IsVtol(FlightCommandProfile.Family f) =>
            f == FlightCommandProfile.Family.Multirotor || f == FlightCommandProfile.Family.Helicopter ||
            f == FlightCommandProfile.Family.QuadPlane;

        /// <summary>
        /// Time to get home and land: distance over the groundspeed we'd make toward home (cruise or return speed
        /// minus the headwind on that bearing), plus the descent for VTOL landings.
        /// </summary>
        private void HomeNeed(Sample s, Metrics m)
        {
            if (!s.Flying || double.IsNaN(s.DistHomeM))
                return;

            double speed;
            if (IsPlane(s.Family))
                speed = !double.IsNaN(s.CruiseAirspeedMs) && s.CruiseAirspeedMs > 0
                    ? s.CruiseAirspeedMs
                    : Get("airspeed").Mean(s.Time, 15);
            else
                speed = !double.IsNaN(s.ReturnSpeedMs) && s.ReturnSpeedMs > 0 ? s.ReturnSpeedMs : 5;
            if (double.IsNaN(speed) || speed <= 0)
                return;

            double headwind = 0;
            var wind = Get("wind").Mean(s.Time, 30);
            if (!double.IsNaN(wind) && !double.IsNaN(s.WindFromDeg) && !double.IsNaN(s.BearingToHomeDeg))
            {
                // flying toward home on bearing B; wind blowing from W: headwind = w·cos(W - B)
                headwind = wind * Math.Cos(Rad(s.WindFromDeg - s.BearingToHomeDeg));
                m.HeadwindHomeMs = headwind;
            }

            var ground = Math.Max(Limit.MinReturnSpeedMs, speed - headwind);
            m.ReturnGroundspeedMs = ground;
            var landing = IsVtol(s.Family) && !double.IsNaN(s.AltHomeM) && s.AltHomeM > 0
                ? s.AltHomeM / Limit.LandingDescentMs
                : 30; // a plane's approach and flare, roughly
            m.NeededHomeMin = (s.DistHomeM / ground + landing) / 60.0;
        }

        private void Energy(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            HomeNeed(s, m);
            var avg = Get("current").Mean(s.Time, 60);
            m.AvgCurrentA = avg;
            if (!s.Flying)
                return;

            // remaining charge: from the capacity if we know it, otherwise extrapolate from what's been used
            double remainingMah = double.NaN;
            if (s.BatteryPct >= 0 && !double.IsNaN(s.CapacityMah) && s.CapacityMah > 0)
                remainingMah = s.CapacityMah * s.BatteryPct / 100.0;
            else if (s.BatteryPct > 0 && s.BatteryPct < 100 && !double.IsNaN(s.UsedMah) && s.UsedMah > 0)
                remainingMah = s.UsedMah * s.BatteryPct / (100.0 - s.BatteryPct);

            if (!double.IsNaN(remainingMah) && !double.IsNaN(avg) && avg > 0.5 && Get("current").Span(s.Time) >= 20)
                m.EnduranceMin = remainingMah / (avg * 1000.0 / 60.0);
            else if (!double.IsNaN(s.FcRemainingMin) && s.FcRemainingMin > 0)
                m.EnduranceMin = s.FcRemainingMin;

            Margin("energy.battery", "Battery", m.EnduranceMin, m, s, wanted);
        }

        private void Fuel(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            if (!s.HasEfi)
                return;
            var burn = Get("fuelflow").Mean(s.Time, 60);
            m.FuelBurnCcMin = burn;
            if (!s.Flying || double.IsNaN(s.FuelCapacityCc) || s.FuelCapacityCc <= 0 || double.IsNaN(s.FuelUsedCc))
                return;
            var left = Math.Max(0, s.FuelCapacityCc - s.FuelUsedCc);
            if (!double.IsNaN(burn) && burn > 0.1 && Get("fuelflow").Span(s.Time) >= 20)
                m.FuelEnduranceMin = left / burn;
            Margin("energy.fuel", "Fuel", m.FuelEnduranceMin, m, s, wanted);
        }

        private void Margin(string id, string what, double endurance, Metrics m, Sample s, Dictionary<string, Finding> wanted)
        {
            if (double.IsNaN(endurance) || double.IsNaN(m.NeededHomeMin))
                return;
            var need = m.NeededHomeMin;
            var wind = double.IsNaN(m.HeadwindHomeMs) || m.HeadwindHomeMs < 1
                ? ""
                : $" into a {m.HeadwindHomeMs:0} m/s headwind";
            var detail = $"About {endurance:0} min of {what.ToLowerInvariant()} left; getting home ({Km(s.DistHomeM)}){wind} and landing needs about {need:0.0} min.";
            if (endurance < need * Limit.EnergyWarningRatio + Limit.EnergyWarningExtraMin)
                wanted[id] = new Finding
                {
                    Id = id, Area = Area.Energy, Severity = Severity.Warning,
                    Title = $"{what}: not enough margin to get home",
                    Detail = detail + " Turn for home or land now."
                };
            else if (endurance < need * Limit.EnergyCautionRatio + Limit.EnergyCautionExtraMin)
                wanted[id] = new Finding
                {
                    Id = id, Area = Area.Energy, Severity = Severity.Caution,
                    Title = $"{what}: return margin getting thin",
                    Detail = detail + " Plan the return now."
                };
        }

        private void Engine(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            if (!s.HasEfi)
                return;
            var rpm = Get("rpm");
            var mean = rpm.Mean(s.Time, 10);
            var sd = rpm.StdDev(s.Time, 10);
            if (!double.IsNaN(mean) && mean > Limit.EngineRunningRpm)
            {
                engineSeenRunningAt = s.Time;
                if (rpm.Span(s.Time) >= 8)
                    m.EngineRpmCv = sd / mean;
            }

            var cht = Get("cht").Mean(s.Time, 10);
            if (!double.IsNaN(cht))
            {
                if (cht >= Limit.HeadTempWarning)
                    wanted["engine.cht"] = new Finding
                    {
                        Id = "engine.cht", Area = Area.Engine, Severity = Severity.Warning,
                        Title = "Engine head temperature high",
                        Detail = $"Cylinder head at {cht:0} °C (limit {Limit.HeadTempWarning:0} °C). Reduce throttle or climb power; consider landing."
                    };
                else if (cht >= Limit.HeadTempCaution)
                    wanted["engine.cht"] = new Finding
                    {
                        Id = "engine.cht", Area = Area.Engine, Severity = Severity.Caution,
                        Title = "Engine running hot",
                        Detail = $"Cylinder head at {cht:0} °C (caution from {Limit.HeadTempCaution:0} °C)."
                    };
            }

            if (!s.Flying)
                return;

            var now = s.EngineRpm;
            if (!double.IsNaN(now) && now < Limit.EngineStoppedRpm && !double.IsNaN(engineSeenRunningAt) &&
                s.Time - engineSeenRunningAt < 300)
                wanted["engine.stopped"] = new Finding
                {
                    Id = "engine.stopped", Area = Area.Engine, Severity = Severity.Warning,
                    Title = "Engine RPM dropped in flight",
                    Detail = $"Engine at {now:0} RPM after running normally. Check for a flame-out; VTOL motors or glide may be needed."
                };
            else if (!double.IsNaN(m.EngineRpmCv) && m.EngineRpmCv > Limit.EngineRoughCv)
                wanted["engine.rough"] = new Finding
                {
                    Id = "engine.rough", Area = Area.Engine, Severity = Severity.Caution,
                    Title = "Engine running rough",
                    Detail = $"RPM varying by ±{m.EngineRpmCv * 100:0}% around {mean:0}. Watch fuel, mixture and head temperature."
                };

            if (s.EfiHealth == 0)
                wanted["engine.health"] = new Finding
                {
                    Id = "engine.health", Area = Area.Engine, Severity = Severity.Caution,
                    Title = "Engine controller reports a fault",
                    Detail = "The EFI unit says it is not healthy. Check its status page."
                };
        }

        private void Vibration(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            var v = Get("vibe");
            var level = v.Mean(s.Time, 10);
            m.VibeMax = level;
            if (v.Span(s.Time) >= 90)
                m.VibeTrendPerMin = v.Slope(s.Time, 120) * 60;
            var clips = Get("clip");
            var clipNow = clips.Last;
            var clipThen = clips.ValueAtOrAfter(s.Time - 60);
            if (!double.IsNaN(clipNow) && !double.IsNaN(clipThen))
                m.ClipsLastMin = Math.Max(0, clipNow - clipThen);

            if (!s.Flying)
                return;

            if (!double.IsNaN(level) && level >= Limit.VibeWarning)
                wanted["airframe.vibe"] = new Finding
                {
                    Id = "airframe.vibe", Area = Area.Airframe, Severity = Severity.Warning,
                    Title = "Vibration high",
                    Detail = $"{level:0} m/s² (problem above {Limit.VibeWarning:0}). Position and altitude hold may degrade; land and check props, motors and mounts."
                };
            else if (!double.IsNaN(level) && level >= Limit.VibeCaution)
                wanted["airframe.vibe"] = new Finding
                {
                    Id = "airframe.vibe", Area = Area.Airframe, Severity = Severity.Caution,
                    Title = "Vibration elevated",
                    Detail = $"{level:0} m/s² (normal is below {Limit.VibeCaution:0})."
                };
            else if (!double.IsNaN(m.VibeTrendPerMin) && m.VibeTrendPerMin >= Limit.VibeRisePerMin && level >= Limit.VibeCaution * 0.6)
                wanted["airframe.vibe"] = new Finding
                {
                    Id = "airframe.vibe", Area = Area.Airframe, Severity = Severity.Caution,
                    Title = "Vibration climbing",
                    Detail = $"Up {m.VibeTrendPerMin:0} m/s² per minute for two minutes, now {level:0} m/s². Something may be loosening or a prop may be damaged."
                };

            if (!double.IsNaN(m.ClipsLastMin) && m.ClipsLastMin > 0)
                wanted["airframe.clip"] = new Finding
                {
                    Id = "airframe.clip", Area = Area.Airframe,
                    Severity = m.ClipsLastMin >= 20 ? Severity.Warning : Severity.Caution,
                    Title = "Accelerometer clipping",
                    Detail = $"{m.ClipsLastMin:0} clipping events in the last minute: vibration is beyond what the IMU can measure."
                };
        }

        private void Ekf(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            var e = Get("ekf");
            // the worst value held over 5 s: one bad sample isn't a trend
            var held = e.Min(s.Time, 5);
            m.EkfWorst = e.Last;
            if (!s.Flying || double.IsNaN(held) || e.Span(s.Time) < 4)
                return;
            var which = WorstName(("velocity", s.EkfVel), ("horizontal position", s.EkfPosH), ("vertical position", s.EkfPosV), ("compass", s.EkfCompass));
            if (held >= Limit.EkfWarning)
                wanted["nav.ekf"] = new Finding
                {
                    Id = "nav.ekf", Area = Area.Navigation, Severity = Severity.Warning,
                    Title = "Navigation estimate unreliable",
                    Detail = $"EKF {which} variance {held:0.00} (limit {Limit.EkfWarning:0.0}). Expect an EKF failsafe; be ready to fly in a non-GPS mode."
                };
            else if (held >= Limit.EkfCaution)
                wanted["nav.ekf"] = new Finding
                {
                    Id = "nav.ekf", Area = Area.Navigation, Severity = Severity.Caution,
                    Title = "Navigation estimate degrading",
                    Detail = $"EKF {which} variance {held:0.00} (caution from {Limit.EkfCaution:0.0})."
                };
        }

        private void Wind(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            if (!s.Flying)
                return;
            var w = Get("wind").Mean(s.Time, 30);
            if (double.IsNaN(w) || Get("wind").Span(s.Time) < 20)
                return;
            if (IsPlane(s.Family) && !double.IsNaN(s.CruiseAirspeedMs) && s.CruiseAirspeedMs > 0)
            {
                var f = w / s.CruiseAirspeedMs;
                if (f >= Limit.WindCautionFraction)
                    wanted["nav.wind"] = new Finding
                    {
                        Id = "nav.wind", Area = Area.Navigation,
                        Severity = f >= Limit.WindWarningFraction ? Severity.Warning : Severity.Caution,
                        Title = f >= Limit.WindWarningFraction ? "Wind close to cruise airspeed" : "Strong wind for this airframe",
                        Detail = $"Wind {w:0} m/s is {f * 100:0}% of the {s.CruiseAirspeedMs:0} m/s cruise airspeed. Progress upwind will be slow; keep the return upwind leg short."
                    };
            }
            else if (!IsPlane(s.Family) && w >= Limit.CopterWindCautionMs)
                wanted["nav.wind"] = new Finding
                {
                    Id = "nav.wind", Area = Area.Navigation,
                    Severity = w >= Limit.CopterWindWarningMs ? Severity.Warning : Severity.Caution,
                    Title = "Strong wind",
                    Detail = $"Wind {w:0} m/s. Higher power draw and slower progress upwind."
                };
        }

        private void Airspeed(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            if (!IsPlane(s.Family) || !s.HasAirspeedSensor || !s.Flying)
                return;
            var a = Get("airspeed");
            var g = Get("gs");
            var air = a.Mean(s.Time, 8);
            var ground = g.Mean(s.Time, 8);
            if (double.IsNaN(air) || double.IsNaN(ground) || a.Span(s.Time) < 6)
                return;

            // expected airspeed: ground velocity minus the wind vector (wind blows FROM WindFromDeg)
            if (!double.IsNaN(s.GroundCourseDeg) && !double.IsNaN(s.WindFromDeg) && !double.IsNaN(s.WindMs))
            {
                var gx = ground * Math.Sin(Rad(s.GroundCourseDeg));
                var gy = ground * Math.Cos(Rad(s.GroundCourseDeg));
                var to = Rad(s.WindFromDeg + 180);
                var wx = s.WindMs * Math.Sin(to);
                var wy = s.WindMs * Math.Cos(to);
                var expected = Math.Sqrt(Math.Pow(gx - wx, 2) + Math.Pow(gy - wy, 2));
                m.AirspeedErrorMs = air - expected;
            }

            if (air < Limit.AirspeedStuckBelowMs && ground > Limit.AirspeedStuckGroundspeedMs)
                wanted["nav.airspeed"] = new Finding
                {
                    Id = "nav.airspeed", Area = Area.Navigation, Severity = Severity.Warning,
                    Title = "Airspeed reading near zero while moving",
                    Detail = $"Airspeed {air:0} m/s at {ground:0} m/s over the ground. Pitot may be blocked; consider disabling the airspeed sensor (ARSPD_USE 0)."
                };
            else if (!double.IsNaN(m.AirspeedErrorMs) && Math.Abs(m.AirspeedErrorMs) > Limit.AirspeedMismatchMs)
                wanted["nav.airspeed"] = new Finding
                {
                    Id = "nav.airspeed", Area = Area.Navigation, Severity = Severity.Caution,
                    Title = "Airspeed disagrees with GPS and wind",
                    Detail = $"Measured {air:0} m/s, expected about {air - m.AirspeedErrorMs:0} m/s from groundspeed and wind. Check the pitot and its calibration (ARSPD_RATIO)."
                };
        }

        private void Motors(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            if (motorSeries.Count < 3 || !s.Flying)
                return;
            var means = motorSeries.Select(x => x.Mean(s.Time, 10)).ToList();
            if (means.Any(double.IsNaN) || motorSeries.Any(x => x.Span(s.Time) < 8))
                return;
            var avg = means.Average();
            // only meaningful while the motors are carrying the aircraft (a quadplane's lift motors idle in cruise)
            if (avg < 1150 || avg > 1900)
                return;
            m.MotorSpreadUs = means.Max() - means.Min();
            var high = means.IndexOf(means.Max()) + 1;
            var low = means.IndexOf(means.Min()) + 1;

            var saturated = motorSeries.Select((x, i) => (i: i, min: x.Min(s.Time, 3))).Where(t => t.min >= Limit.MotorSaturatedPwm).ToList();
            if (saturated.Count > 0)
                wanted["airframe.motors"] = new Finding
                {
                    Id = "airframe.motors", Area = Area.Airframe, Severity = Severity.Warning,
                    Title = $"Motor {saturated[0].i + 1} at full output",
                    Detail = "A motor has been at maximum for several seconds: the aircraft is at the limit of its control. A motor, ESC or prop may be failing, or it is overweight."
                };
            else if (m.MotorSpreadUs >= Limit.MotorSpreadCaution)
                wanted["airframe.motors"] = new Finding
                {
                    Id = "airframe.motors", Area = Area.Airframe,
                    Severity = m.MotorSpreadUs >= Limit.MotorSpreadWarning ? Severity.Warning : Severity.Caution,
                    Title = "Motors working unevenly",
                    Detail = $"Motor {high} is averaging {m.MotorSpreadUs:0} µs more than motor {low}. Check the centre of gravity, a twisted arm or motor mount, or a weak motor or ESC."
                };
        }

        private void Link(Sample s, Metrics m, Dictionary<string, Finding> wanted)
        {
            var l = Get("link");
            var avg = l.Mean(s.Time, 20);
            m.LinkAvgPct = avg;
            if (!s.Armed || double.IsNaN(avg) || l.Span(s.Time) < 15)
                return;
            if (avg < Limit.LinkCautionPct)
                wanted["link.quality"] = new Finding
                {
                    Id = "link.quality", Area = Area.Link,
                    Severity = avg < Limit.LinkWarningPct ? Severity.Warning : Severity.Caution,
                    Title = avg < Limit.LinkWarningPct ? "Telemetry link poor" : "Telemetry link weakening",
                    Detail = $"Link quality {avg:0}% over the last 20 s (lost packets and dropouts)" +
                             (double.IsNaN(s.DistHomeM) ? "." : $", {Km(s.DistHomeM)} out.") +
                             " Check the GCS antenna orientation; the aircraft will follow its GCS failsafe if the link is lost."
                };
        }

        // ----------------------------------------------------------------------------------------------------
        // helpers

        private Series Get(string key)
        {
            if (!series.TryGetValue(key, out var s))
                series[key] = s = new Series(180);
            return s;
        }

        private void Add(string key, double t, double v, double window)
        {
            if (double.IsNaN(v) || double.IsInfinity(v))
                return;
            if (!series.TryGetValue(key, out var s))
                series[key] = s = new Series(window);
            s.Add(t, v);
        }

        private static double Max3(double a, double b, double c) => Max(a, b, c);

        private static double Max(params double[] v)
        {
            var known = v.Where(x => !double.IsNaN(x)).ToList();
            return known.Count == 0 ? double.NaN : known.Max();
        }

        private static string WorstName(params (string name, double value)[] items)
        {
            var known = items.Where(i => !double.IsNaN(i.value)).ToList();
            return known.Count == 0 ? "" : known.OrderByDescending(i => i.value).First().name;
        }

        private static double Rad(double deg) => deg * Math.PI / 180.0;

        private static string Km(double m) =>
            double.IsNaN(m) ? "?" : m >= 1000 ? (m / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " km" : m.ToString("0", CultureInfo.InvariantCulture) + " m";

        /// <summary>
        /// Raise after a condition has held, ease or clear after it has been gone (seconds). A warning needs the
        /// warning-level condition held for <see cref="RaiseWarningAfter"/>; anything held for
        /// <see cref="RaiseCautionAfter"/> raises at least a caution, so a condition flickering between the two
        /// levels still gets reported.
        /// </summary>
        private class Latch
        {
            public Finding Active;
            private double anySince = double.NaN, warnSince = double.NaN, belowSince = double.NaN, goneSince = double.NaN;

            public const double RaiseWarningAfter = 4, RaiseCautionAfter = 10, ClearAfter = 15;

            private static Finding Make(Finding want, Severity severity, double since) => new Finding
            {
                Id = want.Id, Area = want.Area, Severity = severity, Title = want.Title, Detail = want.Detail, Since = since
            };

            public FindingChange Step(double t, Finding want)
            {
                if (want == null)
                {
                    anySince = warnSince = belowSince = double.NaN;
                    if (Active == null)
                        return null;
                    if (double.IsNaN(goneSince))
                        goneSince = t;
                    if (t - goneSince < ClearAfter)
                        return null;
                    var cleared = Active;
                    Active = null;
                    goneSince = double.NaN;
                    return new FindingChange { Change = Change.Cleared, Finding = cleared };
                }

                goneSince = double.NaN;
                if (double.IsNaN(anySince))
                    anySince = t;
                if (want.Severity == Severity.Warning)
                {
                    if (double.IsNaN(warnSince))
                        warnSince = t;
                }
                else
                {
                    warnSince = double.NaN;
                }

                // the level the evidence supports so far
                Severity? level = null;
                if (!double.IsNaN(warnSince) && t - warnSince >= RaiseWarningAfter)
                    level = Severity.Warning;
                else if (t - anySince >= RaiseCautionAfter)
                    level = want.Severity == Severity.Warning ? Severity.Caution : want.Severity;

                if (Active == null)
                {
                    if (level == null)
                        return null;
                    Active = Make(want, level.Value, t);
                    return new FindingChange { Change = Change.Raised, Finding = Active };
                }

                if (level != null && level.Value > Active.Severity)
                {
                    Active = Make(want, level.Value, t);
                    belowSince = double.NaN;
                    return new FindingChange { Change = Change.Escalated, Finding = Active };
                }

                if (want.Severity < Active.Severity)
                {
                    if (double.IsNaN(belowSince))
                        belowSince = t;
                    if (t - belowSince < ClearAfter)
                        return null;
                    Active = Make(want, want.Severity, t);
                    belowSince = double.NaN;
                    return new FindingChange { Change = Change.Eased, Finding = Active };
                }

                // same level: keep the numbers fresh
                belowSince = double.NaN;
                Active = Make(want, Active.Severity, Active.Since);
                return null;
            }
        }

        /// <summary>A time series trimmed to a window, with the statistics the checks need.</summary>
        private class Series
        {
            private readonly double window;
            private readonly LinkedList<(double t, double v)> points = new LinkedList<(double t, double v)>();

            public Series(double windowSeconds)
            {
                window = windowSeconds;
            }

            public void Add(double t, double v)
            {
                points.AddLast((t, v));
                while (points.Count > 0 && t - points.First.Value.t > window)
                    points.RemoveFirst();
            }

            public double Last => points.Count == 0 ? double.NaN : points.Last.Value.v;

            /// <summary>Seconds covered by the samples still held, up to now.</summary>
            public double Span(double now) => points.Count == 0 ? 0 : now - points.First.Value.t;

            private IEnumerable<(double t, double v)> Since(double now, double seconds) => points.Where(p => now - p.t <= seconds);

            public double Mean(double now, double seconds)
            {
                var p = Since(now, seconds).ToList();
                return p.Count == 0 ? double.NaN : p.Average(x => x.v);
            }

            public double Min(double now, double seconds)
            {
                var p = Since(now, seconds).ToList();
                return p.Count == 0 ? double.NaN : p.Min(x => x.v);
            }

            public double StdDev(double now, double seconds)
            {
                var p = Since(now, seconds).Select(x => x.v).ToList();
                if (p.Count < 3)
                    return double.NaN;
                var mean = p.Average();
                return Math.Sqrt(p.Sum(x => (x - mean) * (x - mean)) / (p.Count - 1));
            }

            /// <summary>Least-squares slope, units per second.</summary>
            public double Slope(double now, double seconds)
            {
                var p = Since(now, seconds).ToList();
                if (p.Count < 5)
                    return double.NaN;
                var mt = p.Average(x => x.t);
                var mv = p.Average(x => x.v);
                var num = p.Sum(x => (x.t - mt) * (x.v - mv));
                var den = p.Sum(x => (x.t - mt) * (x.t - mt));
                return den <= 0 ? double.NaN : num / den;
            }

            public double ValueAtOrAfter(double t)
            {
                foreach (var p in points)
                    if (p.t >= t)
                        return p.v;
                return double.NaN;
            }
        }
    }
}
