using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Family = MissionPlanner.ArduPilot.FlightCommandProfile.Family;
using Sev = MissionPlanner.ArduPilot.FlightAnalytics.Severity;

namespace MissionPlanner.ArduPilot.Tests
{
    /// <summary>
    /// Synthetic flights through the in-flight analytics engine: each check must fire when it should, and a
    /// normal flight with turns, gusts and single bad samples must stay quiet.
    /// </summary>
    [TestClass()]
    public class FlightAnalyticsTests
    {
        private const double Dt = 0.5; // 2 Hz, like the Fly view feeds it

        /// <summary>A healthy quadplane in cruise: 20 m/s airspeed, wind 5 m/s from the east, flying circles 2 km out.</summary>
        private static FlightAnalytics.Sample Cruise(double t)
        {
            var heading = (t * 3) % 360; // a slow continuous turn: the airspeed check must cope with it
            var wind = Wind(heading, 20, 90, 5);
            return new FlightAnalytics.Sample
            {
                Time = t,
                Family = Family.QuadPlane,
                Armed = true,
                Flying = true,
                Mode = "AUTO",
                BatteryPct = 80 - t / 60.0,
                CapacityMah = 16000,
                CurrentA = 20 + 3 * Math.Sin(t),
                UsedMah = 3200,
                DistHomeM = 2000,
                BearingToHomeDeg = 200,
                AltHomeM = 120,
                AirspeedMs = 20 + 0.8 * Math.Sin(t * 1.7),
                HasAirspeedSensor = true,
                GroundspeedMs = wind.gs,
                GroundCourseDeg = wind.course,
                WindFromDeg = 90,
                WindMs = 5,
                CruiseAirspeedMs = 20,
                VibeX = 8 + 3 * Math.Sin(t), VibeY = 9, VibeZ = 14 + 4 * Math.Sin(t * 0.7),
                ClipTotal = 0,
                EkfVel = 0.1, EkfPosH = 0.15, EkfPosV = 0.08, EkfCompass = 0.1,
                MotorPwm = new double[] { 1000, 1000, 1000, 1000 },
                LinkQualityPct = 96,
            };
        }

        /// <summary>Ground velocity from air velocity plus wind (wind blowing FROM windFrom).</summary>
        private static (double gs, double course) Wind(double heading, double air, double windFrom, double wind)
        {
            var x = air * Math.Sin(Rad(heading)) + wind * Math.Sin(Rad(windFrom + 180));
            var y = air * Math.Cos(Rad(heading)) + wind * Math.Cos(Rad(windFrom + 180));
            return (Math.Sqrt(x * x + y * y), (Math.Atan2(x, y) * 180 / Math.PI + 360) % 360);
        }

        private static double Rad(double d) => d * Math.PI / 180;

        /// <summary>Fly from..to seconds; returns every change seen.</summary>
        private static List<FlightAnalytics.FindingChange> Fly(FlightAnalytics a, double from, double to, Func<double, FlightAnalytics.Sample> sample)
        {
            var changes = new List<FlightAnalytics.FindingChange>();
            for (var t = from; t < to; t += Dt)
                changes.AddRange(a.Update(sample(t)));
            return changes;
        }

        private static FlightAnalytics.Finding Find(FlightAnalytics a, string id) => a.Findings.FirstOrDefault(f => f.Id == id);

        private static string All(FlightAnalytics a) => string.Join(" | ", a.Findings.Select(f => f.ToString()));

        [TestMethod()]
        public void NormalCruiseWithTurnsStaysQuiet()
        {
            var a = new FlightAnalytics();
            var changes = Fly(a, 0, 900, Cruise);
            Assert.AreEqual(0, changes.Count, string.Join(" | ", changes));
            Assert.IsTrue(a.Current.EnduranceMin > 30, "endurance " + a.Current.EnduranceMin);
            Assert.IsTrue(a.Current.NeededHomeMin > 1 && a.Current.NeededHomeMin < 5, "need " + a.Current.NeededHomeMin);
            Assert.IsTrue(Math.Abs(a.Current.AirspeedErrorMs) < 2, "airspeed error " + a.Current.AirspeedErrorMs);
        }

        [TestMethod()]
        public void BatteryWarnsWhenHomeIsOutOfReach()
        {
            var a = new FlightAnalytics();
            var changes = Fly(a, 0, 60, t =>
            {
                var s = Cruise(t);
                s.BatteryPct = 25;         // 2500 mAh of 10000
                s.CapacityMah = 10000;
                s.CurrentA = 40;           // 3.75 min left
                s.DistHomeM = 8000;        // > 6 min to get home
                return s;
            });
            var f = Find(a, "energy.battery");
            Assert.IsNotNull(f, All(a));
            Assert.AreEqual(Sev.Warning, f.Severity);
            // not before 20 s of current history plus the 4 s it must hold
            Assert.IsTrue(changes.First(c => c.Finding.Id == "energy.battery").Finding.Since >= 23, "raised too early");
        }

        private static FlightAnalytics.Sample Far(double t, double wind)
        {
            var s = Cruise(t);
            s.BatteryPct = 50;      // 5000 mAh
            s.CapacityMah = 10000;
            s.CurrentA = 20;        // 15 min
            s.DistHomeM = 6000;
            s.AltHomeM = 100;
            s.BearingToHomeDeg = 0; // home is due north
            s.WindFromDeg = 0;      // wind from the north: straight on the nose going home
            s.WindMs = wind;
            s.HasAirspeedSensor = false;
            return s;
        }

        [TestMethod()]
        public void HeadwindOnTheWayHomeCountsAgainstTheMargin()
        {
            var calm = new FlightAnalytics();
            Fly(calm, 0, 120, t => Far(t, 0));
            Assert.IsNull(Find(calm, "energy.battery"), All(calm));

            var windy = new FlightAnalytics();
            Fly(windy, 0, 120, t => Far(t, 10));
            var f = Find(windy, "energy.battery");
            Assert.IsNotNull(f, All(windy));
            Assert.AreEqual(Sev.Caution, f.Severity, f.ToString());
            Assert.AreEqual(10, windy.Current.HeadwindHomeMs, 0.01);
            StringAssert.Contains(f.Detail, "headwind");
        }

        [TestMethod()]
        public void ShortVibrationSpikeIsIgnoredSustainedVibrationIsRaisedThenCleared()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 60, Cruise);
            // a 3 s spike (a gust, a bump)
            Fly(a, 60, 63, t => { var s = Cruise(t); s.VibeZ = 80; return s; });
            Fly(a, 63, 90, Cruise);
            Assert.IsNull(Find(a, "airframe.vibe"), All(a));

            Fly(a, 90, 130, t => { var s = Cruise(t); s.VibeZ = 45; return s; });
            Assert.AreEqual(Sev.Caution, Find(a, "airframe.vibe")?.Severity, All(a));

            var up = Fly(a, 130, 160, t => { var s = Cruise(t); s.VibeZ = 75; return s; });
            Assert.AreEqual(Sev.Warning, Find(a, "airframe.vibe")?.Severity, All(a));
            Assert.IsTrue(up.Any(c => c.Change == FlightAnalytics.Change.Escalated));

            var down = Fly(a, 160, 220, Cruise);
            Assert.IsNull(Find(a, "airframe.vibe"), All(a));
            Assert.IsTrue(down.Any(c => c.Change == FlightAnalytics.Change.Cleared || c.Change == FlightAnalytics.Change.Eased));
        }

        [TestMethod()]
        public void SlowlyClimbingVibrationIsCaughtBeforeItIsHigh()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 240, t =>
            {
                var s = Cruise(t);
                s.VibeX = s.VibeY = 5;
                s.VibeZ = 6 + Math.Max(0, t - 60) * (22.0 / 180); // 6 -> 28 over three minutes, still under 30
                return s;
            });
            var f = Find(a, "airframe.vibe");
            Assert.IsNotNull(f, All(a));
            StringAssert.Contains(f.Title, "climbing");
            Assert.IsTrue(a.Current.VibeTrendPerMin > 6, "trend " + a.Current.VibeTrendPerMin);
        }

        [TestMethod()]
        public void ClippingIsReported()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 80, t => { var s = Cruise(t); s.ClipTotal = Math.Floor(Math.Max(0, t - 20) / 2); return s; });
            var f = Find(a, "airframe.clip");
            Assert.IsNotNull(f, All(a));
            Assert.AreEqual(Sev.Warning, f.Severity, f.ToString());
        }

        [TestMethod()]
        public void EkfFlickerIsIgnoredSustainedVarianceIsNot()
        {
            var a = new FlightAnalytics();
            int i = 0;
            Fly(a, 0, 120, t => { var s = Cruise(t); if (i++ % 5 == 0) s.EkfPosH = 0.95; return s; });
            Assert.IsNull(Find(a, "nav.ekf"), All(a));

            Fly(a, 120, 140, t => { var s = Cruise(t); s.EkfCompass = 0.9; return s; });
            var f = Find(a, "nav.ekf");
            Assert.AreEqual(Sev.Warning, f?.Severity, All(a));
            StringAssert.Contains(f.Detail, "compass");
        }

        private static FlightAnalytics.Sample Hover(double t, params double[] pwm)
        {
            var s = Cruise(t);
            s.Family = Family.Multirotor;
            s.Mode = "LOITER";
            s.HasAirspeedSensor = false;
            s.MotorPwm = pwm.Select(p => p + 10 * Math.Sin(t * 3)).ToArray();
            return s;
        }

        [TestMethod()]
        public void MotorImbalanceOnlyCountsWhileTheMotorsCarryTheAircraft()
        {
            var even = new FlightAnalytics();
            Fly(even, 0, 60, t => Hover(t, 1500, 1520, 1490, 1510));
            Assert.IsNull(Find(even, "airframe.motors"), All(even));
            Assert.IsTrue(even.Current.MotorSpreadUs < 50);

            var uneven = new FlightAnalytics();
            Fly(uneven, 0, 60, t => Hover(t, 1650, 1400, 1520, 1530));
            var f = Find(uneven, "airframe.motors");
            Assert.AreEqual(Sev.Caution, f?.Severity, All(uneven));
            StringAssert.Contains(f.Detail, "Motor 1");

            var saturated = new FlightAnalytics();
            Fly(saturated, 0, 60, t => Hover(t, 1980, 1450, 1500, 1500));
            Assert.AreEqual(Sev.Warning, Find(saturated, "airframe.motors")?.Severity, All(saturated));

            // a quadplane's lift motors idle in cruise: nothing to judge
            var cruise = new FlightAnalytics();
            Fly(cruise, 0, 60, t => { var s = Cruise(t); s.MotorPwm = new double[] { 1000, 1100, 1000, 1000 }; return s; });
            Assert.IsNull(Find(cruise, "airframe.motors"), All(cruise));
        }

        private static FlightAnalytics.Sample Engine(double t, double rpm, double cht = 150)
        {
            var s = Cruise(t);
            s.HasEfi = true;
            s.EngineRpm = rpm;
            s.HeadTempC = cht;
            s.FuelFlowCcMin = 25;
            s.FuelUsedCc = 600;
            s.FuelCapacityCc = 3000;
            s.EfiHealth = 1;
            return s;
        }

        [TestMethod()]
        public void EngineHealthyRoughAndStopped()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 120, t => Engine(t, 6000 + 60 * Math.Sin(t * 2)));
            Assert.AreEqual(0, a.Findings.Count, All(a));
            Assert.IsTrue(a.Current.FuelEnduranceMin > 90, "fuel " + a.Current.FuelEnduranceMin);

            int i = 0;
            Fly(a, 120, 160, t => Engine(t, i++ % 2 == 0 ? 5000 : 7000));
            Assert.AreEqual(Sev.Caution, Find(a, "engine.rough")?.Severity, All(a));

            Fly(a, 160, 175, t => Engine(t, 0));
            Assert.AreEqual(Sev.Warning, Find(a, "engine.stopped")?.Severity, All(a));
        }

        [TestMethod()]
        public void EngineHeadTemperature()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 40, t => Engine(t, 6000, 215));
            Assert.AreEqual(Sev.Caution, Find(a, "engine.cht")?.Severity, All(a));
            Fly(a, 40, 70, t => Engine(t, 6000, 240));
            Assert.AreEqual(Sev.Warning, Find(a, "engine.cht")?.Severity, All(a));
        }

        [TestMethod()]
        public void FuelMarginAgainstDistanceHome()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 60, t =>
            {
                var s = Engine(t, 6000);
                s.FuelUsedCc = 2700;   // 300 cc left at 30 cc/min = 10 min
                s.FuelFlowCcMin = 30;
                s.DistHomeM = 10000;   // ~8.3 min at 20 m/s
                s.WindMs = 0;
                s.HasAirspeedSensor = false;
                return s;
            });
            Assert.AreEqual(10, a.Current.FuelEnduranceMin, 0.01);
            Assert.AreEqual(Sev.Warning, Find(a, "energy.fuel")?.Severity, All(a));
        }

        [TestMethod()]
        public void BlockedPitotIsCaught()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 40, t => { var s = Cruise(t); s.AirspeedMs = 1; return s; });
            Assert.AreEqual(Sev.Warning, Find(a, "nav.airspeed")?.Severity, All(a));
        }

        [TestMethod()]
        public void WindNearCruiseAirspeed()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 60, t => { var s = Cruise(t); s.WindMs = 18; s.HasAirspeedSensor = false; return s; });
            Assert.AreEqual(Sev.Warning, Find(a, "nav.wind")?.Severity, All(a));
        }

        [TestMethod()]
        public void WeakLink()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 60, t => { var s = Cruise(t); s.LinkQualityPct = 55 + 5 * Math.Sin(t); return s; });
            Assert.AreEqual(Sev.Caution, Find(a, "link.quality")?.Severity, All(a));
        }

        [TestMethod()]
        public void NothingAboutEnergyOrAirframeOnTheGround()
        {
            var a = new FlightAnalytics();
            Fly(a, 0, 120, t =>
            {
                var s = Cruise(t);
                s.Armed = false;
                s.Flying = false;
                s.BatteryPct = 5;
                s.VibeZ = 90;
                s.AirspeedMs = 0;
                return s;
            });
            Assert.AreEqual(0, a.Findings.Count, All(a));
        }

        [TestMethod()]
        public void TimeGoingBackwardsStartsOver()
        {
            var a = new FlightAnalytics();
            Fly(a, 100, 160, t => { var s = Cruise(t); s.VibeZ = 75; return s; });
            Assert.IsNotNull(Find(a, "airframe.vibe"));
            a.Update(Cruise(5));
            Assert.AreEqual(0, a.Findings.Count, All(a));
        }
    }
}
