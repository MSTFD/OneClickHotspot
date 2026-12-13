using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

// Compiled by Measure.ps1 only. The same source runs against both builds.
public sealed class Workloads
{
    readonly ITestOutputHelper output;
    readonly string[] cases = Environment.GetEnvironmentVariable("OCH_CASES").Split(',');
    readonly int samples = int.Parse(Environment.GetEnvironmentVariable("OCH_SAMPLES"));
    int measured;

    public Workloads(ITestOutputHelper output) { this.output = output; }

    bool Selected(string name) => cases.Contains("*") || cases.Contains(name);

    void Time(string name, int batch, Action run)
    {
        if (!Selected(name)) { return; }
        run();
        run();
        var times = new double[samples];
        long allocated = 0;
        for (int i = 0; i < samples; i++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int j = 0; j < batch; j++) { run(); }
            times[i] = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency / batch;
            allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
        }
        Array.Sort(times);
        output.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "PERF {0} median_ms={1:F6} p95_ms={2:F6} samples={3} batch={4} caller_bytes={5}",
            name, (times[(samples - 1) / 2] + times[samples / 2]) / 2,
            times[(int)Math.Ceiling(samples * .95) - 1], samples, batch, allocated / samples / batch));
        measured++;
    }

    [Fact]
    public void Measure()
    {
        output.WriteLine("Release {0}  OS {1}  {2}-bit process",
            FileVersionInfo.GetVersionInfo(typeof(HotspotForm).Assembly.Location).ProductVersion,
            Environment.OSVersion.Version, IntPtr.Size * 8);
        // Keep real reads separate from the scripted machine. Never run a repair.
        if (Environment.GetEnvironmentVariable("OCH_WINDOWS") == "1")
        {
            var windows = new WindowsPlatform();
            var controller = new HotspotController(windows, new SystemClock());
            Time("windows-diagnose", 1, () =>
                Diagnostics.Run(windows, controller).GetAwaiter().GetResult());
            Time("windows-sources", 1, () => windows.Sources(true));
            Time("windows-status", 3, () => windows.Tether());
            Time("windows-internet", 1, () => windows.InternetSourceId());
            Time("windows-network", 1, () => windows.ReadAccessPoint());
            Time("windows-process", 1, () =>
            {
                var start = new ProcessStartInfo(typeof(HotspotForm).Assembly.Location, "--status")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var process = Process.Start(start))
                {
                    if (!process.WaitForExit(15000))
                    {
                        process.Kill();
                        throw new TimeoutException("Status did not exit.");
                    }
                    Assert.Contains(process.ExitCode, new[] { CliExit.Ok, CliExit.Off });
                    Assert.StartsWith("state=", process.StandardOutput.ReadToEnd());
                }
            });
        }
        else
        {
            RunScripted();
        }
        Assert.True(measured > 0, "No matching benchmark cases.");
    }

    void RunScripted()
    {
        var os = new FakeWindows();
        var clock = new FakeClock();
        var hotspot = new HotspotController(os, clock);
        Time("poll", 1000, () => { clock.Ms += 3000; hotspot.Poll().GetAwaiter().GetResult(); });
        if (Selected("idle-hour"))
        {
            int reads = 0;
            Time("idle-hour", 10, () =>
            {
                var idle = new FakeWindows();
                idle.TetherNow.State = TetherState.Unknown;
                var time = new FakeClock();
                var hidden = new HotspotController(idle, time) { ShowsClients = false };
                while (time.Ms < 3600000)
                {
                    time.Ms += hidden.Steady ? HotspotForm.SlowPollMs : HotspotForm.FastPollMs;
                    if (time.Ms <= 3600000) { hidden.Poll().GetAwaiter().GetResult(); }
                }
                reads = idle.TetherReads;
            });
            output.WriteLine("Simulated idle hour, persistent unknown state, tether reads = " + reads);
        }
        Time("checks", 100, () => Diagnostics.Run(os, hotspot).GetAwaiter().GetResult());
        var hosts = new byte[256];
        Time("hosts", 20, () =>
        {
            using (var stream = new MemoryStream(hosts, false))
                Assert.Equal(hosts.Length, WindowsPlatform.ReadHostsText(stream).Length);
        });
        if (Selected("fresh-cache") || Selected("cache"))
        {
            string manifest;
            using (var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest"))
            using (var reader = new StreamReader(stream)) { manifest = reader.ReadToEnd(); }
            Assert.True(NativeCore.TryParseManifest(manifest, "x64", out var hash, out var size));
            string dir = Path.Combine(Path.GetTempPath(), "hotspot-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                void Read() => Assert.Equal(size, NativeCore.WithVerifiedCore(dir, "x64", hash, size, f => f.Length));
                Time("fresh-cache", 1, () => { File.Delete(Path.Combine(dir, "hotspot_core.dll")); Read(); });
                Time("cache", 5, Read);
            }
            finally { Directory.Delete(dir, true); }
        }
        Time("qr", 20, () =>
        {
            using (var code = NativeCore.RenderWifiQr("Caf\u00e9;office", "1234-5678-9012-3456", false, 204))
            {
                if (code.Width < 1) { throw new InvalidDataException(); }
            }
        });
        if (Selected("export") || Selected("export-full") || Selected("export-empty") ||
            Selected("redact") || Selected("events"))
        {
            Exports(os, hotspot);
        }
        if (new[] { "window", "diagnose-ui", "refresh", "dpi", "diagnose-dpi", "session", "rows" }.Any(Selected))
        {
            Exception error = null;
            var ui = new Thread(() =>
            {
                try { Desktop(); }
                catch (Exception ex) { error = ex; }
            });
            ui.IsBackground = true;
            ui.SetApartmentState(ApartmentState.STA);
            ui.Start();
            if (!ui.Join(TimeSpan.FromMinutes(15))) { throw new TimeoutException("Desktop benchmark stalled."); }
            if (error != null) { ExceptionDispatchInfo.Capture(error).Throw(); }
        }
    }

    void Exports(FakeWindows os, HotspotController hotspot)
    {
        string dir = Path.Combine(Path.GetTempPath(), "hotspot-perf-" + Guid.NewGuid().ToString("N"));
        os.LogDir = Directory.CreateDirectory(dir).FullName;
        try
        {
            string zip = Path.Combine(dir, "support.zip");
            string path = Path.Combine(dir, Support.LogName);
            var names = new System.Collections.Generic.List<string>();
            var checks = Diagnostics.Run(os, hotspot, false, names).GetAwaiter().GetResult();
            Action export = () => Support.WriteBundle(zip, os, checks, names);
            Time("export-empty", 1, export);
            string[] messages = { "Status: On", "Status: Off", "Diagnose: no problems.",
                "The PC woke from sleep or hibernation.", "Status: Starting", "Status: Stopping" };
            var log = new StringBuilder();
            for (int i = 0; log.Length < Support.LogLimit - 128; i++)
            {
                log.Append(new DateTime(2026, 1, 1).AddMinutes(i).ToString(
                    "yyyy-MM-dd HH:mm:ss  ", CultureInfo.InvariantCulture))
                    .AppendLine(messages[i % messages.Length]);
                if (i == 255)
                {
                    File.WriteAllText(path, log.ToString());
                    Time("export", 1, export);
                }
            }
            string text = log.ToString();
            File.WriteAllText(path, text);
            File.WriteAllText(Path.Combine(dir, Support.OldLogName), text);
            Time("export-full", 1, export);
            Time("redact", 1, () => Support.Redact(text, names, os.Ap.Passphrase));
            if (Selected("events"))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                Time("events", 1, () => Support.ExportEvents(bytes, checks));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // Create handles for the same controls as the UI tests, without showing any windows.
    static void Realize(Control parent)
    {
        _ = parent.Handle;
        foreach (Control c in parent.Controls) { Realize(c); }
    }

    static void Await(Task task)
    {
        WinFormsCollection.Pump(task);
        Application.DoEvents();
    }

    void Desktop()
    {
        Application.EnableVisualStyles();
        var refresh = typeof(HotspotForm).GetMethod("RefreshVisible", BindingFlags.NonPublic | BindingFlags.Instance);
        void Refresh(HotspotForm form) => Await((Task)refresh.Invoke(form, new object[] { null }));
        void ChangeDpi(DpiForm form)
        {
            form.ApplyDpi(form.CurrentDpi == 144 ? 96 : 144, null);
            Application.DoEvents();
        }
        // Paired with the same scripted controller and network, regardless of host topology.
        Time("session", 1, () =>
        {
            var platform = new FakeWindows();
            using (var form = new HotspotForm(platform, new FakeClock(), false))
            {
                Realize(form);
                Refresh(form);
                var controller = (HotspotController)typeof(HotspotForm)
                    .GetField("hotspot", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(form);
                Await(controller.TurnOn());
                Await(controller.Poll());
                using (var diag = new DiagnoseForm(platform, controller))
                {
                    Realize(diag);
                    Await(diag.Run(null));
                    Realize(diag);
                }
                Await(controller.TurnOff());
                Assert.Equal(TetherState.Off, platform.TetherNow.State);
            }
        });
        Time("window", 1, () =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                Realize(form);
                Refresh(form);
            }
        });
        var os = new FakeWindows();
        using (var form = new HotspotForm(os, new FakeClock(), false))
        {
            Realize(form);
            Refresh(form);
            Time("refresh", 5, () => Refresh(form));
            if (Selected("rows"))
            {
                os.TetherNow.State = TetherState.On;
                os.TetherNow.Clients = 8;
                for (int i = 0; i < 8; i++)
                {
                    os.ClientList.Add(new ClientInfo { Name = "Phone " + i, Mac = "02:00:00:00:00:0" + i });
                }
                int n = 0;
                Time("rows", 10, () => { os.ClientList[0].Name = "Phone " + n++; Refresh(form); });
            }
            os.ClientList.Clear();
            os.TetherNow.State = TetherState.Off;
            os.TetherNow.Clients = 0;
            Refresh(form);
            Time("dpi", 2, () => ChangeDpi(form));
        }
        using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
        {
            Realize(form);
            Time("diagnose-ui", 1, () => { Await(form.Run(null)); Realize(form); });
            if (Selected("diagnose-dpi"))
            {
                Await(form.Run(null));
                Realize(form);
                Time("diagnose-dpi", 2, () => ChangeDpi(form));
            }
        }
    }
}
