using System;
using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

public class NativeCoreTests
{
    readonly ITestOutputHelper output;
    public NativeCoreTests(ITestOutputHelper output) { this.output = output; }

    [Fact]
    public void ManifestSelectsAnExactArchitectureAndNormalizesHex()
    {
        string hash = new string('a', 64);
        string text = "x86=" + new string('0', 64) + ":256\r\nx64=" + hash + ":512\n";
        Assert.True(NativeCore.TryParseManifest(text, "x64", out var digest, out var length));
        Assert.Equal(hash.ToUpperInvariant(), digest);
        Assert.Equal(512, length);
        Assert.False(NativeCore.TryParseManifest(text, "arm64", out _, out _));
        Assert.False(NativeCore.TryParseManifest(text, "x", out _, out _));
        Assert.False(NativeCore.TryParseManifest(text, null, out _, out _));
    }

    [Fact]
    public void ManifestRejectsInvalidCacheKeysSizesAndDuplicateEntries()
    {
        string hash = new string('A', 64);
        string prefix = "x64=" + hash;
        foreach (string text in new[] { null, "", "x64=:3", "x64=..\\file:30",
            "x64=" + new string('f', 63) + ":123", prefix + "0:123",
            "x64=" + new string('G', 64) + ":123", prefix, prefix + ":",
            prefix + ":0", prefix + ":-1", prefix + ":+1", prefix + ":2147483647", prefix + ":2147483648",
            prefix + ":1x", prefix + ":1\0", prefix + ":2:3", prefix + ":1\n" + prefix + ":2" })
        {
            Assert.False(NativeCore.TryParseManifest(text, "x64", out var digest, out var length));
            Assert.Null(digest);
            Assert.Equal(0, length);
        }
    }

    [Fact]
    public void ManifestMatchesAllThreeEmbeddedCores()
    {
        var assembly = typeof(NativeCore).Assembly;
        string manifest;
        using (var stream = assembly.GetManifestResourceStream("native.manifest"))
        using (var reader = new StreamReader(stream, Encoding.ASCII, false))
        {
            manifest = reader.ReadToEnd();
        }
        foreach (string arch in new[] { "x64", "x86", "arm64" })
        {
            Assert.True(NativeCore.TryParseManifest(manifest, arch, out var hash, out int length));
            using (var resource = assembly.GetManifestResourceStream("native." + arch + ".dll.gz"))
            using (var unzip = new GZipStream(resource, CompressionMode.Decompress))
            using (var raw = new MemoryStream())
            using (var sha = SHA256.Create())
            {
                unzip.CopyTo(raw);
                Assert.Equal(length, raw.Length);
                raw.Position = 0;
                Assert.Equal(hash, BitConverter.ToString(sha.ComputeHash(raw)).Replace("-", ""));
                Assert.Contains(arch + "=" + hash + ":" + length.ToString(CultureInfo.InvariantCulture), manifest);
            }
        }
    }

    [Fact]
    public void AShortManifestCannotInflateAnEntireLibrary()
    {
        string folder = NewPruneScratch();
        try
        {
            string hash = new string('0', 64);
            void BadLength() => NativeCore.WithVerifiedCore(folder, "x64", hash, 32, file => file.Length);
            Assert.Throws<InvalidDataException>(BadLength);
            long start = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<InvalidDataException>(BadLength);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 1L, 192 * 1024L);
            Assert.Empty(Directory.GetFiles(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task ConcurrentRepairCanOutlastAReaderOfTheDamagedFile()
    {
        using var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest");
        using var reader = new StreamReader(stream);
        Assert.True(NativeCore.TryParseManifest(reader.ReadToEnd(), "x64", out var hash, out var size));
        string folder = NewPruneScratch();
        string path = Path.Combine(folder, "hotspot_core.dll");
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            using var wrote = new ManualResetEventSlim();
            using var watcher = new FileSystemWatcher(folder, "*.tmp");
            watcher.Created += (_, e) => wrote.Set();
            watcher.EnableRaisingEvents = true;
            Task<long> Repair() => Task.Factory.StartNew(
                () => NativeCore.WithVerifiedCore(folder, "x64", hash, size, file => file.Length),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<long>[] repairs;
            using (var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                repairs = new[] { Repair(), Repair() };
                Assert.True(wrote.Wait(5000));
                Thread.Sleep(45);
            }
            var completed = Task.WhenAll(repairs);
            Assert.Same(completed, await Task.WhenAny(completed, Task.Delay(5000)));
            Assert.All(await completed, length => Assert.Equal(size, length));
            Assert.Single(Directory.GetFiles(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void CacheHitsSkipTheGzipAndDamagedFilesAreVerifiedAgain()
    {
        string manifest;
        using (var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest"))
        using (var reader = new StreamReader(stream))
        {
            manifest = reader.ReadToEnd();
        }
        Assert.True(NativeCore.TryParseManifest(manifest, "x64", out string hash, out int size));
        string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cache-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "hotspot_core.dll");
        Directory.CreateDirectory(folder);
        try
        {
            long Read(string arch) => NativeCore.WithVerifiedCore(folder, arch, hash, size, file =>
            {
                Assert.Throws<IOException>(() => File.OpenWrite(path));
                return file.Length;
            });
            Assert.Equal(size, Read("x64"));
            // No resource exists under this name. Only a verified cache hit can succeed.
            Assert.Equal(size, Read("missing"));
            File.WriteAllBytes(path, new byte[size]);
            Assert.Equal(size, Read("x64"));
            File.WriteAllBytes(path, new byte[1]);
            Assert.Throws<InvalidDataException>(() =>
                NativeCore.WithVerifiedCore(folder, "x64", hash, size + 1, file => file.Length));
            Assert.Equal(new byte[1], File.ReadAllBytes(path));
            Assert.Single(Directory.GetFiles(folder));
            Assert.Equal(size, Read("x64"));
            File.Delete(path);
            Assert.Throws<InvalidDataException>(() =>
                NativeCore.WithVerifiedCore(folder, "x64", new string('0', 64), size, file => file.Length));
            Assert.Throws<InvalidDataException>(() =>
                NativeCore.WithVerifiedCore(folder, "x64", hash, size + 1, file => file.Length));
            Assert.Throws<InvalidDataException>(() =>
                NativeCore.WithVerifiedCore(folder, "x64", hash, int.MaxValue, file => file.Length));
            Assert.Empty(Directory.GetFiles(folder));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(folder);
        }
    }

    static string NewPruneScratch()
    {
        string scratch = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        return scratch;
    }

    static string CacheFolder(string root, string name, params string[] files)
    {
        string folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        foreach (string file in files)
        {
            File.WriteAllText(Path.Combine(folder, file), file);
        }
        return folder;
    }

    static void CreateJunction(string junction, string target)
    {
        var start = new ProcessStartInfo("cmd.exe",
            "/c mklink /J \"" + junction + "\" \"" + target + "\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var process = Process.Start(start))
        {
            Assert.True(process.WaitForExit(30000), "mklink timed out.");
            Assert.Equal(0, process.ExitCode);
        }
        Assert.True((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0);
    }

    [Fact]
    public void PruneRemovesStaleDigestFoldersAndKeepsTheCurrentOne()
    {
        string root = NewPruneScratch();
        try
        {
            string digest = string.Concat(Enumerable.Repeat("abcdef01", 8));
            string current = CacheFolder(root, digest, "hotspot_core.dll", "left.tmp");
            string stale = CacheFolder(root, new string('1', 64), "hotspot_core.dll",
                "0123.tmp", "OTHER.TMP");
            string upper = CacheFolder(root, new string('F', 64), "HOTSPOT_CORE.DLL");
            string empty = CacheFolder(root, new string('2', 64));

            NativeCore.PruneOldCaches(root, digest.ToUpperInvariant());

            Assert.False(Directory.Exists(stale));
            Assert.False(Directory.Exists(upper));
            Assert.False(Directory.Exists(empty));
            Assert.Equal("hotspot_core.dll",
                File.ReadAllText(Path.Combine(current, "hotspot_core.dll")));
            Assert.True(File.Exists(Path.Combine(current, "left.tmp")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PruneIgnoresFoldersNotNamedByADigest()
    {
        string root = NewPruneScratch();
        try
        {
            var kept = new[] { "abc", new string('a', 63), new string('a', 65), new string('g', 64),
                    new string('a', 63) + "-" }
                .Select(name => CacheFolder(root, name, "hotspot_core.dll", "left.tmp"))
                .ToArray();
            string control = CacheFolder(root, new string('1', 64), "hotspot_core.dll");

            NativeCore.PruneOldCaches(root, new string('0', 64));

            Assert.False(Directory.Exists(control));
            foreach (string folder in kept)
            {
                Assert.True(File.Exists(Path.Combine(folder, "hotspot_core.dll")), folder);
                Assert.True(File.Exists(Path.Combine(folder, "left.tmp")), folder);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PruneNeverRemovesUnknownFilesOrSubfolders()
    {
        string root = NewPruneScratch();
        try
        {
            string extra = CacheFolder(root, new string('1', 64), "hotspot_core.dll",
                "notes.txt", "hotspot_core.dll.bak");
            string nested = CacheFolder(root, new string('2', 64), "hotspot_core.dll");
            string inner = CacheFolder(nested, "user", "hotspot_core.dll", "left.tmp");

            NativeCore.PruneOldCaches(root, new string('0', 64));

            Assert.False(File.Exists(Path.Combine(extra, "hotspot_core.dll")));
            Assert.Equal("notes.txt", File.ReadAllText(Path.Combine(extra, "notes.txt")));
            Assert.True(File.Exists(Path.Combine(extra, "hotspot_core.dll.bak")));
            Assert.True(File.Exists(Path.Combine(nested, "hotspot_core.dll")));
            Assert.True(File.Exists(Path.Combine(inner, "hotspot_core.dll")));
            Assert.True(File.Exists(Path.Combine(inner, "left.tmp")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PruneNeverFollowsAJunctionNamedByADigest()
    {
        string scratch = NewPruneScratch();
        string root = Path.Combine(scratch, "native");
        string junction = Path.Combine(root, new string('1', 64));
        try
        {
            Directory.CreateDirectory(root);
            string canary = CacheFolder(scratch, "canary", "hotspot_core.dll", "sentinel.tmp");
            string control = CacheFolder(root, new string('2', 64), "hotspot_core.dll");
            CreateJunction(junction, canary);

            NativeCore.PruneOldCaches(root, new string('0', 64));

            Assert.False(Directory.Exists(control));
            Assert.True(Directory.Exists(junction));
            Assert.Equal("hotspot_core.dll",
                File.ReadAllText(Path.Combine(canary, "hotspot_core.dll")));
            Assert.Equal("sentinel.tmp",
                File.ReadAllText(Path.Combine(canary, "sentinel.tmp")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction, false);
            }
            Directory.Delete(scratch, true);
        }
    }

    [Fact]
    public void PruneSkipsALockedCacheAndContinuesWithTheNext()
    {
        string root = NewPruneScratch();
        try
        {
            // NTFS lists names in order, so the locked folder is visited first.
            string locked = CacheFolder(root, new string('1', 64), "hotspot_core.dll");
            string free = CacheFolder(root, new string('2', 64), "hotspot_core.dll");
            string path = Path.Combine(locked, "hotspot_core.dll");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                NativeCore.PruneOldCaches(root, new string('0', 64));
            }
            Assert.Equal("hotspot_core.dll", File.ReadAllText(path));
            Assert.False(Directory.Exists(free));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PruneIgnoresUnusableOrRedirectedRoots()
    {
        string scratch = NewPruneScratch();
        string junction = Path.Combine(scratch, "redirect");
        try
        {
            string root = Path.Combine(scratch, "native");
            Directory.CreateDirectory(root);
            string stale = CacheFolder(root, new string('1', 64), "hotspot_core.dll");
            string file = Path.Combine(scratch, "file");
            File.WriteAllText(file, "file");
            CreateJunction(junction, root);

            // The root-relative and \\?\ forms name the real folder but must be refused.
            foreach (string input in new[] { null, "", "native", "C:native", root.Substring(2),
                @"\\?\" + root, @"\\localhost\share\native", file,
                Path.Combine(scratch, "missing"), "C:\\bad|<>name", junction })
            {
                NativeCore.PruneOldCaches(input, new string('0', 64));
                Assert.True(File.Exists(Path.Combine(stale, "hotspot_core.dll")), input);
            }
            Assert.False(Directory.Exists(Path.Combine(scratch, "missing")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction, false);
            }
            Directory.Delete(scratch, true);
        }
    }

    [Fact]
    public void AdapterAndRouteQueriesAreReadOnlyAndUseConsistentFlags()
    {
        var adapters = NativeCore.AdapterKinds();
        Assert.NotEmpty(adapters);
        var hardware = NativeCore.HardwareIds();
        foreach (var row in adapters)
        {
            Assert.True(Guid.TryParseExact(row.Key, "B", out var id));
            var a = row.Value;
            var kind = (AdapterKindCode)a.Kind;
            Assert.InRange(a.Kind, 0, 6);
            Assert.InRange(a.Flags, 0, 8);
            Assert.Equal(kind == AdapterKindCode.Physical || kind == AdapterKindCode.Tethered ||
                kind == AdapterKindCode.HyperVExternalSwitch, a.Hardware);
            Assert.Equal(kind == AdapterKindCode.WifiDirectVirtual, a.WifiDirectVirtual);
            Assert.Equal(kind == AdapterKindCode.LocalVirtualSwitch, a.LocalVirtualSwitch);
            Assert.Equal(kind == AdapterKindCode.VpnTunnel, a.VpnTunnel);
            Assert.Equal(hardware.Contains(row.Key), a.Hardware);
            var frequency = NativeCore.WifiFrequency(id);
            Assert.True(frequency.Kilohertz >= 0);
            if (frequency.LocationDenied) { Assert.Equal(0, frequency.Kilohertz); }
        }
        var direct = NativeCore.VirtualWifiAdapter();
        Assert.NotNull(direct);
        Assert.NotNull(direct.InstanceId);
        Assert.InRange(direct.Problem, 0, int.MaxValue);
        Assert.InRange(NativeCore.VpnRoutes("192.168.137.1"), 0, 3);
        var error = Assert.Throws<System.ComponentModel.Win32Exception>(() => NativeCore.VpnRoutes("::1"));
        Assert.Equal(87, error.NativeErrorCode);
        Assert.NotNull(NativeCore.Neighbors("192.168.137.1"));
        output.WriteLine("Read-only ABI v4 queries ran in a " + (IntPtr.Size * 8) + "-bit process.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-ip")]
    [InlineData("::1")]
    [InlineData("192.168.137.256")]
    [InlineData("192.168.137.1/24")]
    public void InvalidDnsGatewayIsBlockedWithoutSendingQueries(string gateway)
    {
        Assert.Equal(DnsProbeResult.Blocked, NativeCore.DnsProbe(gateway));
        Assert.False(NativeCore.DnsAnswers(gateway));
    }

    [Fact]
    public void ServiceChangesRejectBadArgumentsBeforeCallingWindows()
    {
        foreach (string name in new[] { null, "", "invalid\0name", new string('x', 257) })
        {
            Assert.Throws<ArgumentException>(() => NativeCore.StopService(name));
            Assert.Throws<ArgumentException>(() => NativeCore.SetServiceStartMode(name, "auto"));
            Assert.Throws<ArgumentException>(() => NativeCore.SetServiceStartMode(name, "demand"));
        }
        foreach (string mode in new[] { null, "", "disabled", "delayed-auto", "2", "AUTO" })
        {
            Assert.Throws<ArgumentException>(() =>
                NativeCore.SetServiceStartMode("OneClickHotspot_NoSuchService_Test", mode));
        }
    }

    [Fact]
    public void DeviceChangesRejectBadArgumentsBeforeCallingWindows()
    {
        foreach (string id in new[] { null, "", " \t", "invalid\0device", new string('x', 513) })
        {
            Assert.Throws<ArgumentException>(() => NativeCore.EnableDevice(id));
            Assert.Throws<ArgumentException>(() => NativeCore.RestartDevice(id));
        }
    }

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
        string payload = LegacyWifiQr.Payload(ssid, password, "Wpa2");
        using (var bitmap = LegacyWifiQr.Render(payload, pixels))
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
            () => os.Clients(), () => os.ReadAccessPoint(), () => os.WifiAdapter() };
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

    [Theory]
    [InlineData(null)]
    [InlineData("extract.tmp")]
    [InlineData("hotspot_core.dll")]
    public void PruneGraceProtectsTheWholeFolderUntilItsLastWriteAgesOut(string recentFile)
    {
        string root = NewPruneScratch();
        try
        {
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var minAge = TimeSpan.FromMinutes(10);
            var old = now - minAge - TimeSpan.FromMinutes(1);
            var recent = now - minAge + TimeSpan.FromMinutes(1);
            string current = new string('0', 64);
            string[] files = { "hotspot_core.dll", "extract.tmp" };
            string active = CacheFolder(root, new string('1', 64), files);
            string stale = CacheFolder(root, new string('2', 64), files);
            foreach (string directory in new[] { active, stale })
            {
                foreach (string file in files)
                {
                    File.SetLastWriteTimeUtc(Path.Combine(directory, file),
                        directory == active && file == recentFile ? recent : old);
                }
                // Set this last so a fresh directory cannot hide a missing file-age check.
                Directory.SetLastWriteTimeUtc(directory,
                    directory == active && recentFile == null ? recent : old);
            }

            NativeCore.PruneOldCaches(root, current, minAge, now);
            Assert.False(Directory.Exists(stale));
            foreach (string file in files)
            {
                Assert.Equal(file, File.ReadAllText(Path.Combine(active, file)));
            }

            NativeCore.PruneOldCaches(root, current, minAge, now.AddMinutes(2));
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RepairSurvivesSixHundredMillisecondHoldOnDamagedLibrary()
    {
        using var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest");
        using var reader = new StreamReader(stream);
        Assert.True(NativeCore.TryParseManifest(reader.ReadToEnd(), "x64", out var hash, out var size));
        string folder = NewPruneScratch();
        string path = Path.Combine(folder, "hotspot_core.dll");
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            using var wrote = new ManualResetEventSlim();
            using var watcher = new FileSystemWatcher(folder, "*.tmp");
            watcher.Created += (_, e) => wrote.Set();
            watcher.EnableRaisingEvents = true;
            Task<long> repair;
            using (var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                repair = Task.Factory.StartNew(
                    () => NativeCore.WithVerifiedCore(folder, "x64", hash, size, file => file.Length),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(wrote.Wait(5000));
                Thread.Sleep(600);
            }
            Assert.Same(repair, await Task.WhenAny(repair, Task.Delay(5000)));
            Assert.Equal(size, await repair);
            Assert.Equal(new[] { path }, Directory.GetFiles(folder));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task RepairThrowsIoExceptionAndLeavesDamagedBytesIntactWhenHeldPastBackoff()
    {
        using var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest");
        using var reader = new StreamReader(stream);
        Assert.True(NativeCore.TryParseManifest(reader.ReadToEnd(), "x64", out var hash, out var size));
        string folder = NewPruneScratch();
        string path = Path.Combine(folder, "hotspot_core.dll");
        byte[] damaged = { 1, 2, 3, 4, 5 };
        try
        {
            File.WriteAllBytes(path, damaged);
            using var wrote = new ManualResetEventSlim();
            using var watcher = new FileSystemWatcher(folder, "*.tmp");
            watcher.Created += (_, e) => wrote.Set();
            watcher.EnableRaisingEvents = true;
            Task<long> repair;
            using (var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                repair = Task.Factory.StartNew(
                    () => NativeCore.WithVerifiedCore(folder, "x64", hash, size, file => file.Length),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(wrote.Wait(5000));
                Thread.Sleep(1600);
                Assert.Same(repair, await Task.WhenAny(repair, Task.Delay(5000)));
            }
            await Assert.ThrowsAsync<IOException>(() => repair);
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
            Assert.Equal(damaged, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task RepairRecoversWhenDamagedTargetVanishesMidRepair()
    {
        using var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest");
        using var reader = new StreamReader(stream);
        Assert.True(NativeCore.TryParseManifest(reader.ReadToEnd(), "x64", out var hash, out var size));
        string folder = NewPruneScratch();
        string path = Path.Combine(folder, "hotspot_core.dll");
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            using var wrote = new ManualResetEventSlim();
            using var watcher = new FileSystemWatcher(folder, "*.tmp");
            watcher.Created += (_, e) => wrote.Set();
            watcher.EnableRaisingEvents = true;
            Task<long> repair;
            using (var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                repair = Task.Factory.StartNew(
                    () => NativeCore.WithVerifiedCore(folder, "x64", hash, size, file => file.Length),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(wrote.Wait(5000));
                Thread.Sleep(750);
            }
            File.Delete(path);
            Assert.False(File.Exists(path));
            Assert.False(repair.IsCompleted);
            Assert.Same(repair, await Task.WhenAny(repair, Task.Delay(5000)));
            Assert.Equal(size, await repair);
            Assert.Equal(new[] { path }, Directory.GetFiles(folder));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(0, 64)]
    [InlineData(-1, 64)]
    [InlineData(int.MinValue, 64)]
    [InlineData(65, 64)]
    public void BitmapFromBgraRejectsOutOfRangeSides(int side, int maximumSide)
    {
        Assert.Throws<InvalidDataException>(() => NativeCore.BitmapFromBgra(IntPtr.Zero, side, maximumSide));
    }
}

// Legacy two-step QR wrappers retained for ABI v4 parity tests without loading unused
// delegates in production startup.
internal static class LegacyWifiQr
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int PayloadFn(byte[] a, uint alen, byte[] b, uint blen, uint sae, [Out] byte[] output,
        uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int QrFn(byte[] text, uint length, uint pixels, IntPtr output, uint capacity);

    static readonly PayloadFn payload = NativeCore.Function<PayloadFn>("oh_wifi_payload");
    static readonly QrFn render = NativeCore.Function<QrFn>("oh_qr_render");

    public static string Payload(string ssid, string passphrase, string security)
    {
        byte[] a = null, b = null, output = null;
        try
        {
            a = NativeCore.Utf8(ssid);
            b = NativeCore.Utf8(passphrase);
            output = new byte[4096 + 32];
            int count = NativeCore.Checked(payload(a, (uint)a.Length, b, (uint)b.Length,
                security == "Wpa3" ? 1u : 0u, output, (uint)output.Length));
            return Encoding.UTF8.GetString(output, 0, count);
        }
        finally
        {
            NativeCore.Clear(a);
            NativeCore.Clear(b);
            NativeCore.Clear(output);
        }
    }

    public static Bitmap Render(string text, int pixels)
    {
        if (pixels < 1 || pixels > 4096) { throw new ArgumentOutOfRangeException(nameof(pixels)); }
        byte[] input = null;
        IntPtr data = IntPtr.Zero;
        int capacity = 0;
        try
        {
            input = NativeCore.Utf8(text);
            int maximumSide = Math.Max(61, pixels);
            capacity = checked(maximumSide * maximumSide * 4);
            data = Marshal.AllocHGlobal(capacity);
            int side = NativeCore.Checked(render(input, (uint)input.Length, (uint)pixels, data,
                (uint)capacity));
            return NativeCore.BitmapFromBgra(data, side, maximumSide);
        }
        finally
        {
            NativeCore.Clear(input);
            NativeCore.ScrubAndFree(data, capacity);
        }
    }
}
