using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MissionPlanner;
using MissionPlanner.Comms;
using MissionPlanner.GCSViews;
using MissionPlanner.Utilities;
using Timer = System.Windows.Forms.Timer;

// Windows UI check, run by CI after the build with a quadplane SITL listening on BRIECH_SITL_TCP.
// It starts the real app, connects it to the simulator, opens Fly screen tools the way a pilot does and
// reports what it finds (UICHECK lines), with screenshots in BRIECH_SCREENSHOT_DIR. It never fails the build:
// the lines and screenshots are the evidence for review.
static class UiCheck
{
    static Timer timer;
    static string shots;
    static int problems;

    static DateTime lastSay = DateTime.Now;

    static void Say(string text)
    {
        lastSay = DateTime.Now;
        Console.WriteLine("UICHECK " + text);
        Console.Out.Flush();
    }

    static void Problem(string text)
    {
        problems++;
        Say("PROBLEM " + text);
    }

    static void Pause(int ms)
    {
        var until = DateTime.Now.AddMilliseconds(ms);
        while (DateTime.Now < until)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
    }

    static void Shot(string name)
    {
        Pause(800);
        var form = MainV2.instance;
        using (var bmp = new Bitmap(Math.Max(1, form.Width), Math.Max(1, form.Height)))
        {
            // the form itself, not the screen: the build machine's desktop has other windows on top
            form.DrawToBitmap(bmp, new Rectangle(Point.Empty, form.Size));

            bmp.Save(Path.Combine(shots, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }

        Say("screenshot " + name);
    }

    /// <summary>Paint a control into a bitmap, as Windows would on screen, and report any exception.</summary>
    static bool PaintCheck(Control c, string what)
    {
        try
        {
            using (var bmp = new Bitmap(Math.Max(1, c.Width), Math.Max(1, c.Height)))
                c.DrawToBitmap(bmp, new Rectangle(Point.Empty, c.Size));
            // every visible control on its own: an exception in one control's paint can be hidden by its parent's
            foreach (var child in Descendants(c).Where(x => x.Visible && x.Width > 0 && x.Height > 0))
            {
                try
                {
                    using (var bmp = new Bitmap(child.Width, child.Height))
                    using (var g = Graphics.FromImage(bmp))
                    {
                        var paint = typeof(Control).GetMethod("OnPaint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        paint.Invoke(child, new object[] { new PaintEventArgs(g, new Rectangle(Point.Empty, child.Size)) });
                    }
                }
                catch (System.Reflection.TargetInvocationException ex)
                {
                    var inner = ex.InnerException ?? ex;
                    Problem($"{what}: {child.GetType().Name} '{child.Name}' failed to paint: {inner.GetType().Name}: {inner.Message}");
                    Say(inner.ToString().Replace("\r", "").Replace("\n", " | "));
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Problem($"{what} failed to paint: {ex.GetType().Name}: {ex.Message}");
            Say(ex.ToString().Replace("\r", "").Replace("\n", " | "));
            return false;
        }
    }

    static System.Collections.Generic.IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var g in Descendants(child))
                yield return g;
        }
    }

    static void OnUiException(object sender, ThreadExceptionEventArgs e)
    {
        Problem("unhandled UI exception: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
        Say(e.Exception.ToString().Replace("\r", "").Replace("\n", " | "));
        Console.Out.Flush();
        Environment.Exit(problems == 0 ? 1 : problems);
    }

    /// <summary>The app's own log: every ERROR / exception line it wrote during the check (first 60).</summary>
    static void DumpAppErrors()
    {
        try
        {
            var repo = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();
            foreach (var appender in repo.Root.Appenders.OfType<log4net.Appender.FileAppender>())
            {
                appender.Flush(2000);
                string[] lines;
                using (var fs = new FileStream(appender.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                    lines = sr.ReadToEnd().Split('\n');
                var bad = lines.Where(l => l.Contains(" ERROR ")).Take(40).ToList(); // first-chance DEBUG noise left out
                Say($"app log {appender.File}: {lines.Length} lines, {bad.Count} error lines shown");
                foreach (var l in bad)
                    Say("applog " + (l.Length > 400 ? l.Substring(0, 400) : l));
                // link-quality diagnosis: what the seq-number loss accounting saw
                var lost = lines.Where(l => l.Contains("pkts lost")).ToList();
                Say($"app log: {lost.Count} 'pkts lost' lines");
                foreach (var l in lost.Take(8).Concat(lost.Skip(Math.Max(8, lost.Count - 4))))
                    Say("applog-lost " + (l.Length > 300 ? l.Substring(0, 300) : l));
            }
        }
        catch (Exception ex)
        {
            Say("app log not readable: " + ex.Message);
        }
    }

    static void Run()
    {
        Application.ThreadException += OnUiException;
        Say("app started, connecting");
        var target = Environment.GetEnvironmentVariable("BRIECH_SITL_TCP") ?? "127.0.0.1:5760";
        var i = target.LastIndexOf(':');
        MainV2.instance.WindowState = FormWindowState.Normal;
        MainV2.instance.Bounds = new Rectangle(0, 0, 1280, 800);
        // be the active window, as the app is for a pilot (the build machine's console is otherwise in front)
        MainV2.instance.TopMost = true;
        SetForegroundWindow(MainV2.instance.Handle);
        MainV2.instance.Activate();

        // connect like a pilot picking TCP, without the host/port prompts
        var connected = false;
        for (int attempt = 0; attempt < 20 && !connected; attempt++)
        {
            var port = MainV2.comPort;
            Say("connect attempt " + (attempt + 1));
            try
            {
                port.BaseStream = new TcpSerial { Host = target.Substring(0, i), Port = target.Substring(i + 1) };
                var t = Task.Run(() => MainV2.instance.doConnect(port, "preset", "0", true, false));
                var until = DateTime.Now.AddSeconds(90);
                while (!t.IsCompleted && DateTime.Now < until)
                    Pause(200);
                connected = port.BaseStream.IsOpen && port.MAV.sysid != 0;
            }
            catch (Exception ex)
            {
                Say("waiting for SITL: " + ex.Message);
            }

            if (!connected)
                Pause(3000);
        }

        if (!connected)
        {
            Problem("could not connect to SITL at " + target);
            return;
        }

        Say($"link open, {MainV2.comPort.MAV.param.Count}/{MainV2.comPort.MAV.param.TotalReported} params so far");
        // a pilot often opens Parameters while the list is still downloading: open it now, check it once loaded
        MainV2.View.ShowScreen("FlyView");
        Pause(1500);
        var early = MainV2.instance.FlyView;
        early.ShowTools(true);
        early.Tools.OpenTool("params");
        Say($"Parameters opened early: {MainV2.comPort.MAV.param.Count}/{MainV2.comPort.MAV.param.TotalReported} loaded");

        // let parameters finish and telemetry settle
        var deadline = DateTime.Now.AddSeconds(120);
        while (DateTime.Now < deadline && (MainV2.comPort.MAV.param.TotalReported == 0 || MainV2.comPort.MAV.param.Count < MainV2.comPort.MAV.param.TotalReported))
            Pause(500);
        Pause(3000);
        Pause(2000);
        Say("Parameters opened early, after loading:");
        CheckParamsScroll(early.Tools);
        Shot("w-params-early");
        early.Tools.CloseTool();
        early.ShowTools(false);

        var cs = MainV2.comPort.MAV.cs;
        Say($"connected: sysid {MainV2.comPort.MAV.sysid}, {MainV2.comPort.MAV.param.Count}/{MainV2.comPort.MAV.param.TotalReported} params, mode {cs.mode}, " +
            $"airspeed {cs.airspeed:0.0}, alt {cs.alt:0.0}, climb {cs.climbrate:0.00}, yaw {cs.yaw:0}");

        // the new Fly screen
        MainV2.View.ShowScreen("FlyView");
        Pause(2000);
        var fly = MainV2.instance.FlyView;
        Shot("w-fly");

        // the Tools grid: every classic tool should be listed
        fly.ShowTools(true);
        Pause(1000);
        Shot("w-tools");
        var listed = FlightData.ModernTools.Select(t => t.Title).ToList();
        Say("tools listed: " + string.Join(", ", listed));
        var classicTabs = Descendants(MainV2.instance.FlightData).OfType<TabPage>().Select(p => p.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        Say("classic Fly tabs: " + string.Join(", ", classicTabs));
        if (!listed.Any(t => t.IndexOf("log", StringComparison.OrdinalIgnoreCase) >= 0))
            Problem("Tools has no Logs entry (Classic Fly has a Telemetry Logs tab)");

        // each tool: open it, let it run, paint it, screenshot it
        foreach (var tool in FlightData.ModernTools)
        {
            bool opened;
            try
            {
                opened = fly.Tools.OpenTool(tool.Key);
            }
            catch (Exception ex)
            {
                Problem($"{tool.Title} threw when opened: {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            if (!opened)
            {
                Problem(tool.Title + " did not open");
                continue;
            }

            Pause(2500);
            PaintCheck(fly.Tools, tool.Title);
            Shot("w-tool-" + tool.Key);

            if (tool.Key == "params")
                CheckParamsScroll(fly.Tools);
        }

        fly.Tools.CloseTool();
        fly.ShowTools(false);

        GaugesNearZero();
        ToolbarAtWidths();
        CpuByScreen();
        AnalyticsFlight();
    }

    // ---- in-flight analytics against a real SITL flight with injected faults

    static volatile int rcThrottle = 1000;
    static volatile bool rcRunning;

    static bool Background(Func<bool> work, int seconds = 30)
    {
        var t = Task.Run(work);
        var until = DateTime.Now.AddSeconds(seconds);
        while (!t.IsCompleted && DateTime.Now < until)
            Pause(100);
        return t.IsCompleted && !t.IsFaulted && t.Result;
    }

    static void StartRcOverride()
    {
        rcRunning = true;
        Task.Run(() =>
        {
            var port = MainV2.comPort;
            while (rcRunning)
            {
                try
                {
                    var rc = new MAVLink.mavlink_rc_channels_override_t
                    {
                        target_system = (byte)port.MAV.sysid,
                        target_component = (byte)port.MAV.compid,
                        chan1_raw = 1500, chan2_raw = 1500, chan3_raw = (ushort)rcThrottle, chan4_raw = 1500
                    };
                    port.sendPacket(rc, port.MAV.sysid, port.MAV.compid);
                }
                catch
                {
                }

                Thread.Sleep(100);
            }
        });
    }

    static string Findings() =>
        string.Join(" | ", FlightAnalyticsFeed.Findings.Select(f => $"{f.Severity} {f.Id} \"{f.Title}\""));

    static string MetricsLine()
    {
        var m = FlightAnalyticsFeed.Metrics;
        var c = MainV2.comPort.MAV.cs;
        return $"raw vibe {c.vibex:0.00}/{c.vibey:0.00}/{c.vibez:0.00} clips {c.vibeclip0}/{c.vibeclip1}/{c.vibeclip2}, " +
               $"out5-8 {c.ch5out:0}/{c.ch6out:0}/{c.ch7out:0}/{c.ch8out:0}, in air {c.timeInAir:0} s, link {FlightAnalyticsFeed.LinkPercent(MainV2.comPort.MAV):0}%; " +
               $"vibe {m.VibeMax:0.0} (trend {m.VibeTrendPerMin:0.0}/min, clips {m.ClipsLastMin:0}), ekf {m.EkfWorst:0.00}, motor spread {m.MotorSpreadUs:0} us, " +
               $"endurance {m.EnduranceMin:0.0} min, home+land {m.NeededHomeMin:0.0} min, link {m.LinkAvgPct:0}%";
    }

    static void LinkStats(string when)
    {
        var port = MainV2.comPort;
        var lines = MainV2.comPort.MAVlist.Select(m =>
            $"{m.sysid}/{m.compid}: notlost {m.packetsnotlost:0} lost {m.packetslost:0} synclost {m.synclost} link {m.cs.linkqualitygcs}% " +
            $"last packet {(DateTime.UtcNow - m.lastvalidpacket).TotalSeconds:0.0} s ago ({m.lastvalidpacket:HH:mm:ss.fff}, now {DateTime.UtcNow:HH:mm:ss.fff}), current MAV {ReferenceEquals(m, port.MAV)}");
        Say($"link stats {when}: current {port.sysidcurrent}/{port.compidcurrent}; {string.Join("; ", lines)}");
    }

    static bool SetSim(string name, double value)
    {
        var port = MainV2.comPort;
        var exists = port.MAV.param.ContainsKey(name);
        var ok = exists && Background(() => port.setParam(name, value), 20);
        var now = exists ? port.MAV.param[name].Value.ToString() : "missing";
        Say($"set {name} = {value}: {(ok ? "accepted" : "NOT accepted")}, value now {now}");
        return ok;
    }

    static bool WaitFor(string id, int seconds)
    {
        var until = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < until)
        {
            if (FlightAnalyticsFeed.Findings.Any(f => f.Id == id))
                return true;
            Pause(500);
        }

        return false;
    }

    /// <summary>
    /// Watch the time between packets the app processes for a while, from a dedicated thread (not the pool), and
    /// report the longest gap: SITL streams continuously, so a long gap means the app stopped reading.
    /// </summary>
    static void GapProbe(string what, int seconds)
    {
        var mav = MainV2.comPort.MAV;
        double maxGap = 0, sumGap = 0;
        int samples = 0;
        var done = false;
        var t = new Thread(() =>
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                var gap = (DateTime.UtcNow - mav.lastvalidpacket).TotalSeconds;
                maxGap = Math.Max(maxGap, gap);
                sumGap += gap;
                samples++;
                Thread.Sleep(50);
            }

            done = true;
        }) { IsBackground = true };
        t.Start();
        while (!done)
            Pause(200);
        ThreadPool.GetAvailableThreads(out var workers, out var io);
        ThreadPool.GetMinThreads(out var minWorkers, out var minIo);
        Say($"packet gaps {what}: longest {maxGap:0.0} s, average {sumGap / Math.Max(1, samples):0.00} s; pool free {workers} (min {minWorkers}), " +
            $"process threads {System.Diagnostics.Process.GetCurrentProcess().Threads.Count}");
    }

    static void AnalyticsFlight()
    {
        // standing diagnostic: SITL streams continuously, so long gaps mean the app's telemetry arrives in bursts
        GapProbe("on the ground", 30);

        var port = MainV2.comPort;
        var cs = port.MAV.cs;
        var fly = MainV2.instance.FlyView;
        MainV2.View.ShowScreen("FlyView");
        fly.OpenAnalytics();
        Pause(3000);

        Say($"analytics on the ground: flying={FlightAnalyticsFeed.Flying}, findings [{Findings()}]; {MetricsLine()}");
        LinkStats("on the ground");
        if (FlightAnalyticsFeed.Findings.Any(f => f.Area != MissionPlanner.ArduPilot.FlightAnalytics.Area.Link))
            Problem("analytics raised findings on the ground: " + Findings());

        // hover in QLOITER on RC override, as a pilot would
        StartRcOverride();
        Pause(1500);
        Background(() => { port.setMode("QLOITER"); return true; }, 15);
        Pause(2000);
        var since = DateTime.Now;
        for (int attempt = 1; attempt <= 3 && !cs.armed; attempt++)
        {
            var accepted = Background(() => port.doARM(true, true), 30);
            for (int w = 0; w < 10 && !cs.armed; w++)
                Pause(500);
            Say($"arm attempt {attempt}: armed {cs.armed} (command {(accepted ? "accepted" : "not accepted")}), mode {cs.mode}");
            if (cs.armed)
            {
                // still armed a moment later? (an autopilot can disarm itself straight away)
                rcThrottle = 1300;
                Pause(1500);
                if (!cs.armed)
                    Say("disarmed again straight after arming");
            }

            if (!cs.armed)
                Pause(4000);
        }

        lock (cs.messages)
            Say("autopilot messages since arming: " + string.Join(" | ", cs.messages.Where(x => x.time >= since.AddSeconds(-5)).Select(x => x.message)));
        if (!cs.armed)
        {
            Problem("could not arm the SITL quadplane for the analytics flight");
            rcRunning = false;
            return;
        }

        rcThrottle = 1850;
        var climb = DateTime.Now.AddSeconds(30);
        while (DateTime.Now < climb && cs.alt < 25)
            Pause(500);
        rcThrottle = 1500;
        Pause(25000);
        Say($"hovering: alt {cs.alt:0.0} m, mode {cs.mode}, flying={FlightAnalyticsFeed.Flying}; {MetricsLine()}; findings [{Findings()}]");
        if (!FlightAnalyticsFeed.Flying)
            Problem("analytics did not detect the flight");
        if (double.IsNaN(FlightAnalyticsFeed.Metrics.MotorSpreadUs))
            Problem("analytics has no motor balance while hovering");
        var quietHover = FlightAnalyticsFeed.Findings.Where(f => f.Area == MissionPlanner.ArduPilot.FlightAnalytics.Area.Airframe).ToList();
        if (quietHover.Count > 0)
            Problem("airframe findings in a healthy hover: " + Findings());
        Shot("w-analytics-hover");

        LinkStats("hovering");
        var wallStart = DateTime.UtcNow;
        var simStart = cs.datetime;

        // forward flight: SITL applies accelerometer noise only while the main motor runs, so the vibration test
        // flies as a plane. Centred sticks; airspeed against GPS and wind must agree.
        Background(() => { port.setMode("FBWA"); return true; }, 15);
        rcThrottle = 1800;
        Pause(40000);
        Say($"forward flight: mode {cs.mode}, airspeed {cs.airspeed:0.0}, groundspeed {cs.groundspeed:0.0}, airspeed error {FlightAnalyticsFeed.Metrics.AirspeedErrorMs:0.0} m/s; {MetricsLine()}; findings [{Findings()}]");
        LinkStats("forward flight");
        if (FlightAnalyticsFeed.Findings.Any(f => f.Area != MissionPlanner.ArduPilot.FlightAnalytics.Area.Link))
            Problem("findings in healthy forward flight: " + Findings());
        Shot("w-analytics-cruise");

        // how fast the simulator runs here: the vehicle's clock against ours
        var simSpeed = (cs.datetime - simStart).TotalSeconds / Math.Max(1, (DateTime.UtcNow - wallStart).TotalSeconds);
        var realTime = simSpeed > 0.5;
        Say($"SITL runs at {simSpeed * 100:0}% of real time" + (realTime ? "" : ": telemetry arrives in bursts, so time-based checks are reported, not judged"));

        var vibeBefore = Math.Max(cs.vibex, Math.Max(cs.vibey, cs.vibez));
        SetSim("SIM_ACC1_RND", 35);
        SetSim("SIM_ACC2_RND", 35);
        SetSim("SIM_ACC3_RND", 35);
        var vibe = WaitFor("airframe.vibe", 60);
        var vibeAfter = Math.Max(cs.vibex, Math.Max(cs.vibey, cs.vibez));
        Say($"vibration injected: {(vibe ? "raised" : "NOT raised")}, raw vibration {vibeBefore:0.00} -> {vibeAfter:0.00} m/s2; {MetricsLine()}; findings [{Findings()}]");
        // SITL's accelerometer noise lifts VIBE well under the 30 m/s2 caution level, so the finding itself can't be
        // provoked here (the unit tests cover the thresholds); what must hold is that the data reached the engine
        if (vibeAfter <= vibeBefore + 0.05)
            Problem("injected vibration never reached the telemetry");
        else if (!vibe)
            Say($"vibration reached the engine ({FlightAnalyticsFeed.Metrics.VibeMax:0.00} m/s2), below the {new MissionPlanner.ArduPilot.FlightAnalytics().Limit.VibeCaution:0} m/s2 caution level, so no finding: correct");
        Shot("w-analytics-vibe");
        fly.ShowTools(false);
        Pause(1500);
        Shot("w-analytics-fly-banner");
        fly.OpenAnalytics();

        SetSim("SIM_ACC1_RND", 0);
        SetSim("SIM_ACC2_RND", 0);
        SetSim("SIM_ACC3_RND", 0);
        var cleared = DateTime.Now.AddSeconds(70);
        while (DateTime.Now < cleared && FlightAnalyticsFeed.Findings.Any(f => f.Id == "airframe.vibe"))
            Pause(500);
        Say($"after removing the vibration: {MetricsLine()}; findings [{Findings()}]");
        if (FlightAnalyticsFeed.Findings.Any(f => f.Id == "airframe.vibe"))
            Problem("vibration finding did not clear once the vibration stopped");

        rcThrottle = 1500;
        Background(() => { port.setMode("QRTL"); return true; }, 15);
        Pause(3000);
        rcRunning = false;
    }

    /// <summary>
    /// Laptop widths from 1024 (small 14"/ high scaling) to 1920: the logo and Connect must always be on the bar,
    /// never pushed into the toolbar's hidden overflow.
    /// </summary>
    static void ToolbarAtWidths()
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var menu = (MenuStrip)typeof(MainV2).GetField("MainMenu", flags).GetValue(MainV2.instance);
        // Windows won't size a window beyond the screen, so test what this screen allows (1024 on the build machine)
        var screenW = Screen.PrimaryScreen.WorkingArea.Width;
        foreach (var w in new[] { 1920, 1600, 1366, 1280, 1152, 1024, 960, 900, 800 }.Where(x => x <= screenW))
        {
            MainV2.instance.Bounds = new Rectangle(0, 0, w, 760);
            Pause(1500);
            var level = typeof(MainV2).GetField("toolbarCompactLevel", flags)?.GetValue(MainV2.instance);
            var parts = menu.Items.Cast<ToolStripItem>().Where(i => i.Available)
                .Select(i => $"{i.Name}:{(i.Placement == ToolStripItemPlacement.Overflow ? "HIDDEN" : i.Bounds.X + "+" + i.Width)}");
            Say($"toolbar {w}px level {level}: {string.Join(" ", parts)}");
            // connected: the arm / mode strip should come back whenever there is room for it
            var strip = menu.Items.Cast<ToolStripItem>().FirstOrDefault(i => i.Name == "toolStripVehicleState");
            if (MainV2.comPort.BaseStream.IsOpen && w >= 1024 && (strip == null || !strip.Available))
                Problem($"toolbar at {w}px: the arm / mode strip is gone while connected");
            foreach (var name in new[] { "MenuArduPilot", "MenuConnect" })
            {
                var item = menu.Items.Cast<ToolStripItem>().FirstOrDefault(i => i.Name == name);
                if (item == null || !item.Available || item.Placement != ToolStripItemPlacement.Main)
                    Problem($"toolbar at {w}px: {name} is not on the bar");
            }

            // a hosted control (the vehicle strip) must not paint wider than the room its item was given
            foreach (var host in menu.Items.OfType<ToolStripControlHost>().Where(h => h.Available && h.Control != null && h.Control.Visible))
            {
                if (host.Control.Width > host.Width + 2)
                    Problem($"toolbar at {w}px: {host.Name} paints {host.Control.Width}px into a {host.Width}px slot (draws over its neighbours)");
            }

            using (var bmp = new Bitmap(menu.Width, menu.Height))
            {
                menu.DrawToBitmap(bmp, new Rectangle(Point.Empty, menu.Size));
                bmp.Save(Path.Combine(shots, $"toolbar-{w}.png"), System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        // and back to the widest: everything that gave way must come back
        MainV2.instance.Bounds = new Rectangle(0, 0, screenW, 760);
        Pause(1500);
        var back = menu.Items.Cast<ToolStripItem>().Where(i => i.Available).Select(i => $"{i.Name}:{i.Bounds.X}+{i.Width}");
        Say($"toolbar back at {screenW}px: {string.Join(" ", back)}");

        MainV2.instance.Bounds = new Rectangle(0, 0, 1280, 800);
        Pause(1000);
    }

    /// <summary>How hard each screen works the PC: process CPU over 20 s, connected to SITL, nothing else moving.</summary>
    static void CpuByScreen()
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var cores = Environment.ProcessorCount;
        var fly = MainV2.instance.FlyView;

        void Measure(string name, Action show)
        {
            show();
            Pause(3000);
            proc.Refresh();
            var cpu0 = proc.TotalProcessorTime;
            var t0 = DateTime.Now;
            var threads0 = proc.Threads.Cast<System.Diagnostics.ProcessThread>().ToDictionary(t => t.Id, t => SafeCpu(t));
            Pause(20000);
            proc.Refresh();
            var used = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            var wall = (DateTime.Now - t0).TotalMilliseconds;
            var busiest = proc.Threads.Cast<System.Diagnostics.ProcessThread>()
                .Select(t => new { t.Id, ms = SafeCpu(t) - (threads0.TryGetValue(t.Id, out var b) ? b : 0) })
                .OrderByDescending(x => x.ms).Take(4)
                .Select(x => $"{x.Id}:{x.ms * 100 / wall:0}%");
            Say($"CPU {name}: {used * 100 / wall:0}% of one core ({used * 100 / wall / cores:0.0}% of all {cores}), " +
                $"memory {proc.WorkingSet64 / 1048576} MB, busiest threads {string.Join(" ", busiest)}");
        }

        Measure("Fly map", () => { MainV2.View.ShowScreen("FlyView"); fly.SetCentreView(false, false); });
        Measure("Fly 3D", () => fly.SetCentreView(true, false));
        Measure("Fly Tools Status", () => { fly.SetCentreView(false, false); fly.ShowTools(true); fly.Tools.OpenTool("status"); });
        Measure("Fly Tools closed, map", () => { fly.Tools.CloseTool(); fly.ShowTools(false); });
        Measure("Classic Fly", () => MainV2.View.ShowScreen("FlightData"));
        Measure("Previous layout", () => MainV2.View.ShowScreen("ModernFlightData"));
        Measure("Plan", () => MainV2.View.ShowScreen("FlightPlanner"));
        Measure("Back to Fly", () => MainV2.View.ShowScreen("FlyView"));
    }

    static double SafeCpu(System.Diagnostics.ProcessThread t)
    {
        try
        {
            return t.TotalProcessorTime.TotalMilliseconds;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// On the ground the climb rate and airspeed hover around zero. Paint the Gauges page with tiny values
    /// (tiny arcs) the way the timer would, and report a paint exception (Windows shows a red X and stops drawing).
    /// </summary>
    static void GaugesNearZero()
    {
        using (var form = new Form { Width = 900, Height = 700, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(0, 0) })
        {
            var page = FlightDataToolPage("gauges");
            if (page == null)
            {
                Problem("Gauges: page could not be created");
                return;
            }

            page.Dock = DockStyle.Fill;
            form.Controls.Add(page);
            form.Show();
            Pause(300);
            var cs = new CurrentState();
            var values = new[] { 0.0, 1e-7, -1e-7, 1e-5, 0.0004, -0.0004, 0.004, 0.02, -0.02, 0.3 };
            var failures = 0;
            foreach (var v in values)
            {
                Say($"Gauges: value {v}");
                cs.climbrate = (float)v;
                cs.airspeed = (float)Math.Abs(v);
                cs.alt = (float)v;
                page.UpdateView(cs, true);
                if (!PaintCheck(page, $"Gauges at {v}"))
                    failures++;
            }

            Say($"Gauges near zero: {values.Length - failures}/{values.Length} values painted");
            form.Close();
        }
    }

    static FlyToolPage FlightDataToolPage(string key)
    {
        try
        {
            return FlyToolPage.Create(key);
        }
        catch (Exception ex)
        {
            Say("create " + key + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>The parameter grid must be scrollable straight away when it has more rows than fit.</summary>
    static void CheckParamsScroll(Control host)
    {
        var grid = Descendants(host).OfType<DataGridView>().FirstOrDefault(g => g.Name == "Params");
        if (grid == null)
        {
            Problem("Parameters: no parameter grid found");
            return;
        }

        var vbar = grid.Controls.OfType<VScrollBar>().FirstOrDefault();
        var visibleRows = grid.DisplayedRowCount(false);
        Say($"Parameters: {grid.Rows.Count} rows, {visibleRows} visible, grid {grid.Width}x{grid.Height}, grid enabled {grid.Enabled}, " +
            $"scroll bar visible {vbar?.Visible} enabled {vbar?.Enabled} max {vbar?.Maximum}, can focus {grid.CanFocus}");
        if (!grid.Enabled || (vbar != null && !vbar.Enabled))
            Problem("Parameters: the list or its scroll bar is disabled");
        if (grid.Rows.Count > visibleRows + 1 && (vbar == null || !vbar.Visible))
            Problem("Parameters: more rows than fit but no vertical scroll bar");

        // the mouse wheel must move the list too
        var before = grid.FirstDisplayedScrollingRowIndex;
        try
        {
            grid.Focus();
            // the wheel goes to the focused window (unless Windows' hover scrolling is on): send it there, as a pilot's
            // first scroll after opening the tool would be
            Pause(500);
            var focused = GetFocus();
            var focusedControl = Control.FromHandle(focused);
            Say($"Parameters: app is the active window {GetForegroundWindow() == MainV2.instance.Handle}");
            Say($"Parameters: focus is on {(focusedControl == null ? "nothing in the app" : focusedControl.GetType().Name + " '" + focusedControl.Name + "'")}, grid has focus {grid.ContainsFocus}");
            var centre = grid.PointToScreen(new Point(grid.Width / 2, grid.Height / 2));
            if (focused != IntPtr.Zero)
                SendMessage(focused, 0x020A, (IntPtr)((-360) << 16), (IntPtr)((centre.Y << 16) | (centre.X & 0xFFFF)));
            Pause(300);
        }
        catch (Exception ex)
        {
            Say("wheel: " + ex.Message);
        }

        var after = grid.FirstDisplayedScrollingRowIndex;
        Say($"Parameters: wheel scroll moved first row {before} -> {after}");
        if (grid.Rows.Count > visibleRows + 1 && after == before)
        {
            if (GetForegroundWindow() != MainV2.instance.Handle)
                Say("Parameters: wheel-to-focus not measurable here (the build machine won't make the app the active window); grid focus requested: " + grid.Focused);
            else
                Problem("Parameters: mouse wheel does not scroll the list");
        }

        // with Windows' hover scrolling (on by default) the wheel goes to the list under the mouse: that must work
        var hoverBefore = grid.FirstDisplayedScrollingRowIndex;
        var at = grid.PointToScreen(new Point(grid.Width / 2, grid.Height / 2));
        SendMessage(grid.Handle, 0x020A, (IntPtr)((-360) << 16), (IntPtr)((at.Y << 16) | (at.X & 0xFFFF)));
        Pause(300);
        Say($"Parameters: wheel over the list moved first row {hoverBefore} -> {grid.FirstDisplayedScrollingRowIndex}");
        if (grid.Rows.Count > visibleRows + 1 && grid.FirstDisplayedScrollingRowIndex == hoverBefore)
            Problem("Parameters: the list does not scroll with the wheel over it");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetFocus();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int max);

    /// <summary>
    /// If the UI thread stops making progress (a dialog nobody answers, a hang), say which of our windows are open
    /// and grab the whole screen, from a separate thread, so a hang is visible in the log rather than a silent timeout.
    /// </summary>
    static void StartWatchdog()
    {
        var t = new Thread(() =>
        {
            int n = 0;
            while (true)
            {
                Thread.Sleep(15000);
                if (DateTime.Now - lastSay < TimeSpan.FromSeconds(75))
                    continue;
                n++;
                var me = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                var titles = new System.Collections.Generic.List<string>();
                EnumWindows((h, l) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pid == me && IsWindowVisible(h))
                    {
                        var sb = new System.Text.StringBuilder(256);
                        GetWindowText(h, sb, 256);
                        titles.Add("'" + sb + "'");
                    }

                    return true;
                }, IntPtr.Zero);
                Console.WriteLine($"UICHECK STALLED {n}: no progress for {(DateTime.Now - lastSay).TotalSeconds:0} s; open windows: {string.Join(", ", titles)}");
                try
                {
                    var b = Screen.PrimaryScreen.Bounds;
                    using (var bmp = new Bitmap(b.Width, b.Height))
                    {
                        using (var g = Graphics.FromImage(bmp))
                            g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                        bmp.Save(Path.Combine(shots, "stalled-" + n + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("UICHECK stalled screenshot failed: " + ex.Message);
                }

                Console.Out.Flush();
                if (n >= 3)
                    return;
            }
        }) { IsBackground = true };
        t.Start();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [STAThread]
    static void Main()
    {
        shots = Environment.GetEnvironmentVariable("BRIECH_SCREENSHOT_DIR") ?? Path.Combine(Path.GetTempPath(), "briech-uicheck");
        Directory.CreateDirectory(shots);
        Settings.CustomUserDataDirectory = Path.Combine(Path.GetTempPath(), "briech-uicheck-" + Guid.NewGuid());
        Directory.CreateDirectory(Settings.GetUserDataDirectory());
        Settings.Instance["update_check"] = DateTime.Now.ToShortDateString();
        Settings.Instance["AutoConnect"] = "[]";
        Settings.Instance["AA_CheckEnableAltitudeAngel"] = "False"; // no first-run airspace prompt
        Settings.Instance["SHOWAGAIN_New_Mission_Overlay"] = "False"; // Plan's first-visit tip
        Settings.Instance.Save();

        // report UI-thread exceptions here (the app's own handler shows a dialog nobody can close). WinForms keeps
        // one handler per thread and the app sets its own at start-up, so ours is set again once the app runs.
        Application.ThreadException += OnUiException;


        Say("starting the app");
        StartWatchdog();
        timer = new Timer { Interval = 8000 };
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            try
            {
                Run();
            }
            catch (Exception ex)
            {
                Problem("check crashed: " + ex);
            }

            DumpAppErrors();
            Say(problems == 0 ? "RESULT no problems found" : $"RESULT {problems} problem(s)");
            Console.Out.Flush();
            Environment.Exit(0);
        };
        timer.Start();
        Program.Main(new string[0]);
    }
}
