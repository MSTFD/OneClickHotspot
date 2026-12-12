using System;
using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

public class NativeCoreTests
{
    readonly ITestOutputHelper output;
    public NativeCoreTests(ITestOutputHelper output) { this.output = output; }

    [Theory]
    [InlineData("192.168.137.2/24", "192.168.137.1", true)]
    [InlineData("192.168.136.5/23", "192.168.137.1", true)]
    [InlineData("192.168.138.2/24", "192.168.137.1", false)]
    [InlineData("192.168.137.1/24", "192.168.137.1", true)]
    [InlineData("10.0.0.1/0", "192.168.137.1", true)]
    public void NativeSubnetChecksCoverBoundaries(string network, string gateway, bool overlap)
    {
        Assert.Equal(overlap, NativeCore.Overlaps(network, gateway));
    }

    [Theory]
    [InlineData("My hotspot", "password123", 200)]
    [InlineData("Caf\u00e9 \u65e5\u672c", "a:b;c,d\\e\"f", 400)]
    [InlineData("12345678901234567890123456789012", "123456789012345678901234567890123456789012345678901234567890123", 232)]
    public void NativeQrHasOpaquePixelsAndAWhiteQuietZone(string ssid, string password, int pixels)
    {
        string payload = WifiQr.Payload(ssid, password, "Wpa2");
        using (var bitmap = WifiQr.Render(payload, pixels))
        {
            string folder = Environment.GetEnvironmentVariable("ONECLICK_NATIVE_ARTIFACTS");
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
                string stem = Path.Combine(folder, "qr-" + pixels + "-" + (IntPtr.Size * 8));
                bitmap.Save(stem + ".png", System.Drawing.Imaging.ImageFormat.Png);
                File.WriteAllText(stem + ".txt", payload);
            }
            Assert.Equal(bitmap.Width, bitmap.Height);
            Assert.InRange(bitmap.Width, 21, pixels);
            int black = 0;
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    var color = bitmap.GetPixel(x, y);
                    Assert.Equal(255, color.A);
                    Assert.True(color.R == 0 || color.R == 255);
                    Assert.Equal(color.R, color.G);
                    Assert.Equal(color.R, color.B);
                    if (x < 4 || y < 4 || x >= bitmap.Width - 4 || y >= bitmap.Height - 4)
                    {
                        Assert.Equal(255, color.R);
                    }
                    if (color.R == 0) { black++; }
                }
            }
            Assert.InRange(black, bitmap.Width, bitmap.Width * bitmap.Height / 2);
        }
    }

    [Fact]
    public void NativeQueriesReadThisPcAndRecordTimings()
    {
        string folder = Environment.GetEnvironmentVariable("ONECLICK_NATIVE_ARTIFACTS");
        if (string.IsNullOrEmpty(folder)) { return; }
        Directory.CreateDirectory(folder);
        var os = new WindowsPlatform();
        Assert.False(os.Service("OneClickHotspot_NoSuchService_Test").Exists);
        Assert.NotEmpty(NativeCore.HardwareIds());
        Assert.NotNull(NativeCore.Neighbors(os.IcsGateway()));
        RecordTimings(folder);
        // Match the application's UI apartment and the earlier PowerShell baseline,
        // as WinRT marshaling costs differ between STA and worker threads.
        Exception error = null;
        var ui = new Thread(() =>
        {
            try { RecordTimings(folder); }
            catch (Exception ex) { error = ex; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.IsBackground = true;
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(30)), "Native query measurement timed out.");
        if (error != null) { ExceptionDispatchInfo.Capture(error).Throw(); }
        output.WriteLine("Native ABI verified in " + (IntPtr.Size * 8) + "-bit process.");
    }

    void RecordTimings(string folder)
    {
        var os = new WindowsPlatform();
        var names = new[] { "Sources", "Service", "Clients", "ReadAccessPoint", "WifiAdapter" };
        var actions = new Action[] { () => os.Sources(), () => os.Service("ipnat"),
            () => os.Clients(null), () => os.ReadAccessPoint(null), () => os.WifiAdapter() };
        var rows = names.Select((name, index) =>
        {
            actions[index](); // Warm up JIT, WinRT and native loading.
            var times = new double[6];
            for (int i = 0; i < times.Length; i++)
            {
                var watch = Stopwatch.StartNew();
                actions[index]();
                times[i] = watch.Elapsed.TotalMilliseconds;
            }
            string row = "{" + string.Format(CultureInfo.InvariantCulture,
                "\"Operation\":\"{0}\",\"MeanMs\":{1:F3},\"MinMs\":{2:F3},\"MaxMs\":{3:F3}",
                name, times.Average(), times.Min(), times.Max()) + "}";
            output.WriteLine(row);
            return row;
        }).ToArray();
        string apartment = Thread.CurrentThread.GetApartmentState().ToString().ToLowerInvariant();
        File.WriteAllText(Path.Combine(folder, "performance-" + (IntPtr.Size * 8) + "-" + apartment + ".json"),
            "[" + string.Join(",", rows) + "]");
    }

    [Fact]
    public async Task AUserTurnOffWinsOverAnOlderBackgroundSnapshot()
    {
        var os = new FakeWindows();
        var hotspot = new HotspotController(os, new FakeClock());
        await hotspot.TurnOn();
        os.ReadGate = new TaskCompletionSource<bool>();
        var pending = hotspot.Poll();
        Assert.False(pending.IsCompleted);
        // The background snapshot still says On; the user's newer operation sees Off.
        os.TetherNow = new TetherInfo { State = TetherState.Off };
        await hotspot.TurnOff();
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        os.ReadGate.SetResult(true);
        await pending;
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.False(hotspot.Wanted);
    }

    [Fact]
    public async Task ASlowPollDoesNotStartOverlappingReads()
    {
        var os = new FakeWindows { ReadGate = new TaskCompletionSource<bool>() };
        var hotspot = new HotspotController(os, new FakeClock());
        var pending = hotspot.Poll();
        Assert.False(pending.IsCompleted);
        Assert.True(hotspot.Poll().IsCompleted);
        os.ReadGate.SetResult(true);
        await pending;
    }

    [Fact]
    public async Task DiagnosticsCanWaitWithoutBlockingTheCaller()
    {
        var os = new FakeWindows { ReadGate = new TaskCompletionSource<bool>() };
        var checks = Diagnostics.Run(os, new HotspotController(os, new FakeClock()));
        Assert.False(checks.IsCompleted);
        os.ReadGate.SetResult(true);
        Assert.Equal(20, (await checks).Count);
    }
}
