using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Xunit;

// Private members of the app, reached by name.
static class Members
{
    const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static;

    public static T Get<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, All);
        Assert.NotNull(field);
        return (T)field.GetValue(target);
    }

    public static void Set(object target, string name, object value)
    {
        var field = target.GetType().GetField(name, All);
        Assert.NotNull(field);
        field.SetValue(target, value);
    }

    public static object Call(object target, string name, params object[] args) =>
        Invoke(target.GetType(), target, name, args);

    public static object CallStatic(Type type, string name, params object[] args) =>
        Invoke(type, null, name, args);

    static object Invoke(Type type, object target, string name, object[] args)
    {
        var method = type.GetMethod(name, All);
        Assert.NotNull(method);
        try
        {
            return method.Invoke(target, args);
        }
        catch (TargetInvocationException ex)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    // True once the source behind the token is disposed.
    public static bool Disposed(CancellationToken token)
    {
        try
        {
            _ = token.WaitHandle;
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }
}

public class EdgeCaseTests : IDisposable
{
    readonly FakeWindows os = new FakeWindows();
    readonly FakeClock clock = new FakeClock();
    readonly HotspotController hotspot;
    readonly string dir = Path.Combine(Path.GetTempPath(),
        "HotspotEdgeTest-" + Guid.NewGuid().ToString("N"));

    public EdgeCaseTests()
    {
        hotspot = new HotspotController(os, clock);
        Directory.CreateDirectory(dir);
    }

    public void Dispose()
    {
        Directory.Delete(dir, true);
    }

    int Starts => os.Calls.Count(c => c.StartsWith("start "));

    async Task<Check> Find(string name) =>
        (await Diagnostics.Run(os, hotspot)).Single(c => c.Name == name);

    [Theory]
    [InlineData("10.0.50.1", "10.0.50.1")]
    [InlineData("  10.0.50.1\t", "10.0.50.1")]
    [InlineData("192.168.137.1", "192.168.137.1")]
    [InlineData("192.168.1", "192.168.137.1")]
    [InlineData("3232270593", "192.168.137.1")]
    [InlineData("192.168.01.1", "192.168.137.1")]
    [InlineData("256.1.1.1", "192.168.137.1")]
    [InlineData("1.2.3.4.5", "192.168.137.1")]
    [InlineData("fe80::1", "192.168.137.1")]
    [InlineData("::ffff:10.0.50.1", "192.168.137.1")]
    [InlineData("not an address", "192.168.137.1")]
    [InlineData("", "192.168.137.1")]
    [InlineData("   ", "192.168.137.1")]
    [InlineData(null, "192.168.137.1")]
    public void TheIcsGatewayIsADottedIpv4AddressOrTheDefault(string stored, string gateway)
    {
        Assert.Equal(gateway, WindowsPlatform.NormalizeGateway(stored));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("gateway")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.137.1")]
    [InlineData("192.168.137")]
    [InlineData("3232270593")]
    [InlineData("192.168.137.01")]
    public void AGatewayThatIsntADottedIpv4AddressServesNoDhcp(string gateway)
    {
        Assert.False(NativeCore.IcsDhcp(gateway));
    }

    [Fact]
    public async Task NoOperationsMeansNoPromptAndNoClaimOfSuccess()
    {
        Assert.Equal("Windows didn't run the administrator repair.", await Admin.Run(os, null));
        Assert.Equal("Windows didn't run the administrator repair.",
            await Admin.Run(os, new string[0]));
        var fix = new Check { Name = "Empty", Operations = new string[0] };
        Assert.False(await Admin.Batch(os, new List<Check> { fix }, true));
        Assert.Equal("Windows didn't run the administrator repair.", fix.Error);
        Assert.Empty(os.Calls);
    }

    static string Failure(int? code, IList<string> ops, IList<string> selected = null) =>
        (string)Members.CallStatic(typeof(Admin), "Failure", code, ops, selected);

    [Fact]
    public void AHelperErrorIsNeverReportedAsSuccess()
    {
        Assert.Equal("Windows didn't run the administrator repair.",
            Failure(-1, new string[0]));
        Assert.Equal("Windows didn't run the administrator repair.",
            Failure(-1, new[] { "service icssvc" }, new string[0]));
        Assert.Equal("Windows didn't allow starting the Windows Mobile Hotspot service.",
            Failure(-1, new[] { "service icssvc" }));
        Assert.Equal("Windows didn't allow starting the Windows Mobile Hotspot service.",
            Failure(1 << 1, new[] { "service icssvc" }));
        Assert.Null(Failure(0, new[] { "service icssvc" }));
        Assert.Equal("You declined the administrator prompt, so nothing was changed.",
            Failure(null, new[] { "service icssvc" }));
    }

    [Fact]
    public void TheHelperRefusesMissingBlankOrTooManyOperations()
    {
        Assert.Equal(-1, Admin.Execute(os, null));
        Assert.Equal(-1, Admin.Execute(os, new string[0]));
        Assert.Equal(-1, Admin.Execute(os, new[] { "service icssvc", "" }));
        Assert.Equal(-1, Admin.Execute(os, new[] { "  ", "service icssvc" }));
        Assert.Equal(-1, Admin.Execute(os, Enumerable.Repeat("service icssvc", 31).ToList()));
        Assert.Empty(os.Calls);
        // Thirty is the most, each reported in its own bit.
        Assert.Equal((1 << 30) - 1,
            Admin.Execute(os, Enumerable.Repeat("service Spooler", 30).ToList()));
    }

    // A quote, a control character or a trailing backslash could break out of the
    // helper's command line, even when Windows reports the adapter with that id.
    [Theory]
    [InlineData(@"PCI\VEN_10EC""x")]
    [InlineData(@"PCI\VEN_10EC\")]
    [InlineData("PCI\tVEN_10EC")]
    public void ADeviceIdThatCouldEscapeTheCommandLineIsRefused(string id)
    {
        os.Adapter.InstanceId = id;
        Assert.Equal(0b10, Admin.Execute(os, new[] { "service SharedAccess",
            "device-restart " + id }));
        Assert.Equal(new[] { "start-service SharedAccess" }, os.Calls);
    }

    [Fact]
    public async Task PartialFailuresNameOnlyTheStepsThatFailed()
    {
        os.ExecuteAdmin = true;
        os.Services["icssvc"].StartMode = "disabled";
        os.RefuseStart = "SharedAccess";
        var ops = new[] { "service icssvc", "service SharedAccess",
            "device-restart " + os.Adapter.InstanceId };
        Assert.Equal("Windows didn't allow starting the Internet Connection Sharing service.",
            await Admin.Run(os, ops));
        Assert.Contains("start-mode icssvc demand", os.Calls);
        Assert.Contains("restart-device", os.Calls);
    }

    [Fact]
    public async Task ADeclinedPromptSkipsEveryFixInTheBatch()
    {
        os.ElevateResult = null;
        var first = new Check { Operations = new[] { "service icssvc" } };
        var second = new Check { Operations = new[] { "service wlansvc" } };
        Assert.False(await Admin.Batch(os, new List<Check> { first, second }, false));
        Assert.All(new[] { first, second }, c =>
            Assert.Equal("Administrator permission declined. This fix was skipped.", c.Error));
    }

    [Theory]
    [InlineData("met at room1@Cafe today", "@Cafe", "met at room1[network name] today")]
    [InlineData("joined Wifi!x again", "Wifi!", "joined [network name]x again")]
    [InlineData("left (Home)lan", "(Home)", "left [network name]lan")]
    [InlineData("left x(Home) now", "(Home)", "left x[network name] now")]
    [InlineData("shared Home.", "Home", "shared [network name].")]
    [InlineData("Homework at Homes and myHome", "Home", "Homework at Homes and myHome")]
    public void NamesEdgedWithSymbolsAreHiddenNextToLetters(string text, string name,
        string redacted)
    {
        Assert.Equal(redacted, Support.Redact(text, new[] { name }, null));
    }

    [Theory]
    [InlineData(@"\\?\C:\Users\me\AppData\Local\core.dll", true)]
    [InlineData(@"\\?\z:\core.dll", true)]
    [InlineData(@"\\?\UNC\server\share\core.dll", false)]
    [InlineData(@"\\?\Volume{0b1c2d3e}\core.dll", false)]
    [InlineData(@"\\?\C:", false)]
    [InlineData(@"\\?\1:\core.dll", false)]
    [InlineData(@"C:\core.dll", false)]
    [InlineData(@"\\server\share\core.dll", false)]
    [InlineData("core.dll", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheNativeLibraryLoadsOnlyFromALocalDrive(string finalPath, bool local)
    {
        Assert.Equal(local, NativeCore.LocalFinalPath(finalPath));
    }

    [Fact]
    public void AServiceNeedsAName()
    {
        Assert.Throws<ArgumentException>(() => NativeCore.Service(null));
        Assert.Throws<ArgumentException>(() => NativeCore.Service(""));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    [InlineData(int.MinValue, null)]
    [InlineData(2_399_999, null)]
    [InlineData(7_200_001, null)]
    [InlineData(2_450_000, "2.4 GHz")]
    [InlineData(5_180_000, "5 GHz")]
    [InlineData(5_955_000, "6 GHz")]
    public void OnlyWifiFrequenciesHaveABand(int kilohertz, string band)
    {
        Assert.Equal(band, NativeCore.BandOf(kilohertz));
    }

    // Built here: an unpaired surrogate can't be an attribute argument.
    [Fact]
    public void AnUnpairedSurrogateIsRefusedNotReplaced()
    {
        string ssid = "Bad" + (char)0xD800 + "Name";
        string pass = "pass" + (char)0xDC00 + "word123";
        foreach (var call in new Action[]
        {
            () => WifiQr.Payload(ssid, "password123", "Wpa2"),
            () => WifiQr.Payload("Home", pass, "Wpa3"),
            () => WifiQr.Render(ssid, "password123", "Wpa2", 200).Dispose(),
            () => WifiQr.Render("Home", pass, "Wpa2", 200).Dispose(),
            () => WifiQr.Render("Home" + (char)0xDBFF, 200).Dispose()
        })
        {
            Assert.Equal(87, Assert.Throws<Win32Exception>(call).NativeErrorCode);
        }
        string pair = "Wifi " + (char)0xD83D + (char)0xDCF6;
        Assert.StartsWith("WIFI:T:WPA;S:" + pair + ";", WifiQr.Payload(pair, "password123",
            "Wpa2"));
    }

    [Fact]
    public async Task AnAbandonedCallKeepsItsTokenUntilItEnds()
    {
        var never = new TaskCompletionSource<int>();
        CancellationToken seen = default;
        await Assert.ThrowsAsync<System.TimeoutException>(() => Wait.Within(token =>
        {
            seen = token;
            return never.Task;
        }, 10, "Starting the hotspot"));
        Assert.True(seen.IsCancellationRequested);
        Assert.False(Members.Disposed(seen));
        never.SetResult(1);
        Assert.True(SpinWait.SpinUntil(() => Members.Disposed(seen), 5000));
    }

    [Fact]
    public async Task AFaultFromAnAbandonedCallIsObserved()
    {
        const string marker = "abandoned-fault-fixture";
        int unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> seenUnobserved = (s, e) =>
        {
            if (e.Exception.Flatten().InnerExceptions.Any(x => x.Message == marker))
            {
                Interlocked.Increment(ref unobserved);
            }
        };
        TaskScheduler.UnobservedTaskException += seenUnobserved;
        try
        {
            var failing = new TaskCompletionSource<int>();
            CancellationToken seen = default;
            await Assert.ThrowsAsync<System.TimeoutException>(() => Wait.Within(token =>
            {
                seen = token;
                return failing.Task;
            }, 10, "Reading"));
            failing.SetException(new InvalidOperationException(marker));
            Assert.True(SpinWait.SpinUntil(() => Members.Disposed(seen), 5000));
            failing = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(0, unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= seenUnobserved;
        }
    }

    [Fact]
    public async Task ACallThatFailsAtOnceReleasesItsToken()
    {
        CancellationToken seen = default;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Wait.Within(token =>
        {
            seen = token;
            return Task.FromException(new InvalidOperationException("refused"));
        }, 1000, "Reading"));
        Assert.True(Members.Disposed(seen));
    }

    void AssertUntouched(string path, byte[] before)
    {
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    [Fact]
    public void ACanceledBundleNeverStartsWriting()
    {
        os.LogDir = dir;
        string path = Path.Combine(dir, "support.zip");
        var before = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(path, before);
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            Assert.Throws<OperationCanceledException>(() => Support.WriteBundle(path, os,
                new List<Check>(), new string[0], null, cancel.Token));
        }
        AssertUntouched(path, before);
    }

    [Fact]
    public void ABundleCanceledWhileWritingIsNotCommitted()
    {
        os.LogDir = dir;
        string path = Path.Combine(dir, "support.zip");
        var before = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(path, before);
        using (var cancel = new CancellationTokenSource())
        {
            Assert.Throws<OperationCanceledException>(() => Support.WriteBundle(path, os,
                new List<Check>(), new string[0], zip => cancel.Cancel(), cancel.Token));
        }
        AssertUntouched(path, before);
    }

    [Fact]
    public async Task PowerSavingWindowsCantReadIsLeftAloneAndExplained()
    {
        os.PowerSavingOn = null;
        Assert.Null(await hotspot.SetPowerSaving(false));
        Assert.Null(await hotspot.SetPowerSaving(true));
        Assert.Empty(os.Calls);
        var check = await Find("Hotspot power saving");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.False(check.FixNeedsAdmin);
        await check.Fix();
        Assert.Equal("open ms-settings:network-mobilehotspot", Assert.Single(os.Calls));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task PowerSavingIsChangedOnlyWhenItDiffers(bool on, bool wanted, bool changed)
    {
        os.PowerSavingOn = on;
        Assert.Null(await hotspot.SetPowerSaving(wanted));
        Assert.Equal(changed, os.Calls.Contains("power-saving " + wanted));
        Assert.Equal(wanted, os.PowerSavingOn);
    }

    // Unknown isn't on: the drop isn't blamed on power saving.
    [Fact]
    public async Task AnIdleDropWithPowerSavingUnknownIsntBlamedOnIt()
    {
        os.PowerSavingOn = null;
        clock.Ms = 600000;
        await hotspot.TurnOn();
        for (int i = 0; i < 100; i++)
        {
            clock.Ms += 3000;
            await hotspot.Poll();
        }
        os.TetherNow.State = TetherState.Off;
        clock.Ms += 3000;
        await hotspot.Poll();
        Assert.Equal("Windows turned the hotspot off, so One Click Hotspot turned it back on.",
            hotspot.Message);
        Assert.Equal(2, Starts);
    }

    [Fact]
    public async Task ADisconnectWhileAskingAboutDataDoesntStartTheHotspot()
    {
        os.SourceList[0].Cost = "Fixed";
        hotspot.Ask = _ =>
        {
            os.SourceList[0].Internet = false;
            os.InternetId = null;
            return Task.FromResult(true);
        };
        await hotspot.TurnOn();
        Assert.Equal(0, Starts);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task ADeclinedDataWarningIsntRemembered(bool roaming, bool overLimit,
        bool cellular)
    {
        os.SourceList[0].Cost = "Variable";
        os.SourceList[0].Roaming = roaming;
        os.SourceList[0].OverDataLimit = overLimit;
        os.SourceList[0].Cellular = cellular;
        int asked = 0;
        hotspot.Ask = _ => { asked++; return Task.FromResult(false); };
        await hotspot.TurnOn();
        await hotspot.TurnOn();
        Assert.Equal(2, asked);
        Assert.Equal(0, Starts);
        Assert.Empty(os.Settings);
        Assert.False(hotspot.Wanted);
    }

    [Theory]
    [InlineData("Wpa3")]
    [InlineData("Wpa3TransitionMode")]
    public async Task AnUnsupportedWpa3ModeFallsBackToWpa2(string security)
    {
        os.Ap.Securities = new[] { "Wpa2" };
        Assert.Null(await hotspot.SaveNetwork("MyHotspot", "password123", null, security));
        Assert.Equal(new[] { "write-ap MyHotspot Auto Wpa2" }, os.Calls);
        Assert.StartsWith("Saved the hotspot settings with WPA2 security", hotspot.Message);
    }

    // Before Windows 11 the adapter's security types aren't listed: the choice is kept.
    [Fact]
    public async Task WithSecurityTypesUnknownTheChoiceIsKept()
    {
        os.Ap.Securities = new string[0];
        Assert.Null(await hotspot.SaveNetwork("MyHotspot", "password123", null, "Wpa3"));
        Assert.Equal(new[] { "write-ap MyHotspot Auto Wpa3" }, os.Calls);
    }

    // The WPA2 fallback would put 6 GHz on WPA2, which Windows refuses.
    [Fact]
    public async Task SixGigahertzOnAnAdapterWithoutWpa3IsRefusedBeforeWriting()
    {
        os.Ap.Bands = new[] { "Auto", "TwoPointFourGigahertz", "SixGigahertz" };
        os.Ap.Securities = new[] { "Wpa2" };
        Assert.Equal("The 6 GHz band needs WPA3 security. Choose WPA3, or another band.",
            await hotspot.SaveNetwork("MyHotspot", "password123", "SixGigahertz", "Wpa3"));
        Assert.Empty(os.Calls);
    }

    void AddWifi(bool internet)
    {
        os.SourceList.Add(new SourceInfo
        {
            Id = "{wifi}", Name = "Home", IanaType = 71, Hardware = true, Internet = internet,
            Cost = "Unrestricted", NetworkId = "{home-wifi}"
        });
    }

    [Fact]
    public async Task AChosenConnectionThatIsOfflineIsKeptForWhenItReturns()
    {
        AddWifi(false);
        os.Settings["source"] = "{wifi}";
        await hotspot.TurnOn();
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        Assert.Equal("{wifi}", os.Settings["source"]);
        await hotspot.TurnOff();
        os.SourceList[1].Internet = true;
        await hotspot.TurnOn();
        Assert.Equal("start {wifi}", os.Calls.Last());
    }

    [Fact]
    public async Task AChosenConnectionThatIsGoneFallsBackToAutomatic()
    {
        os.Settings["source"] = "{removed-usb-modem}";
        await hotspot.TurnOn();
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    [Fact]
    public void BetweenPhysicalAdaptersWindowsInternetOneIsShared()
    {
        var sources = new[] { "{eth}", "{wifi}" }.Select(id => new SourceInfo
        {
            Id = id, Hardware = true, Internet = true
        }).ToList();
        Assert.Equal("{wifi}", HotspotController.Pick(sources, "{wifi}", null).Id);
        Assert.Equal("{eth}", HotspotController.Pick(sources, "{eth}", null).Id);
    }

    // The hotspot's range is a /24, so any /25 inside it overlaps.
    [Theory]
    [InlineData("10.0.50.20/24", true)]
    [InlineData("10.0.51.20/23", true)]
    [InlineData("10.0.50.200/25", true)]
    [InlineData("10.0.50.100/25", true)]
    [InlineData("10.0.51.20/24", false)]
    [InlineData("192.168.137.20/24", false)]
    public async Task ACustomGatewayIsCheckedForOverlaps(string address, bool clash)
    {
        os.Gateway = "10.0.50.1";
        os.InterfaceList[0].Addresses = new[] { address };
        var check = await Find("Address range");
        Assert.Equal(clash ? Verdict.Fail : Verdict.Pass, check.Verdict);
    }

    [Theory]
    [InlineData(7, "Pass", "7 of 8 devices connected.")]
    [InlineData(8, "Warn", "The hotspot is full: 8 of 8 devices")]
    [InlineData(9, "Warn", "The hotspot is full: 9 of 8 devices")]
    public async Task TheHotspotIsFullAtEightDevices(int devices, string verdict, string text)
    {
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = devices;
        var check = await Find("Connected devices");
        Assert.Equal(verdict, check.Verdict.ToString());
        Assert.StartsWith(text, check.Text);
    }

    [Fact]
    public async Task ADnsFailureWithSecuritySoftwareUnlistedStillOffersTheFirewall()
    {
        os.TetherNow.State = TetherState.On;
        os.Dns = false;
        os.FirewallsFail = true;
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.DoesNotContain("(found:", check.Text);
        await check.Fix();
        Assert.Equal("open windowsdefender://network/", Assert.Single(os.Calls));
    }
}

[Collection("WinForms")]
public class EdgeCaseFormTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(),
        "HotspotEdgeFormTest-" + Guid.NewGuid().ToString("N"));

    public EdgeCaseFormTests()
    {
        Directory.CreateDirectory(dir);
    }

    public void Dispose()
    {
        Directory.Delete(dir, true);
    }

    static void OnUiThread(Action action)
    {
        Exception error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "UI test timed out.");
        if (error != null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    static void Pump(Task task)
    {
        while (!task.IsCompleted)
        {
            Application.DoEvents();
        }
        task.GetAwaiter().GetResult();
    }

    static void PumpUntil(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "The window didn't handle the message.");
            Application.DoEvents();
            Thread.Sleep(1);
        }
    }

    static readonly PowerModeChangedEventArgs Resume =
        new PowerModeChangedEventArgs(PowerModes.Resume);
    static readonly UserPreferenceChangedEventArgs Colors =
        new UserPreferenceChangedEventArgs(UserPreferenceCategory.General);
    const string WokeLine = "The PC woke from sleep or hibernation.";

    [Fact]
    public void WakeAndThemeChangesWaitForTheWindow()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Assert.False(form.IsHandleCreated);
                Members.Call(form, "Woke", null, Resume);
                Members.Call(form, "Rethemed", null, Colors);
                Assert.Equal(0, Members.Get<int>(form, "retheming"));
                Assert.DoesNotContain(WokeLine, os.LogLines);
            }
        });
    }

    [Fact]
    public void AWakeFromAnotherThreadReachesTheHotspotOnTheWindowsThread()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                Task.Run(() =>
                {
                    Members.Call(form, "Woke", null,
                        new PowerModeChangedEventArgs(PowerModes.Suspend));
                    Members.Call(form, "Woke", null, Resume);
                }).Wait();
                PumpUntil(() => os.LogLines.Contains(WokeLine));
                Assert.Single(os.LogLines, WokeLine);
            }
        });
    }

    [Fact]
    public void ABurstOfThemeChangesFromOtherThreadsRestylesOnce()
    {
        OnUiThread(() =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                _ = form.Handle;
                Task.WaitAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                {
                    for (int i = 0; i < 25; i++)
                    {
                        Members.Call(form, "Rethemed", null, Colors);
                    }
                })).ToArray());
                Assert.Equal(1, Members.Get<int>(form, "retheming"));
                PumpUntil(() => Members.Get<int>(form, "retheming") == 0);
                // The next change is handled too.
                Members.Call(form, "Rethemed", null, Colors);
                Assert.Equal(1, Members.Get<int>(form, "retheming"));
                PumpUntil(() => Members.Get<int>(form, "retheming") == 0);
            }
        });
    }

    [Fact]
    public void AClosedWindowIgnoresWakeThemeAndErrors()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var form = new HotspotForm(os, new FakeClock(), false);
            _ = form.Handle;
            form.Dispose();
            Members.Call(form, "Woke", null, Resume);
            Members.Call(form, "Rethemed", null, Colors);
            Members.Call(form, "Crashed", new InvalidOperationException("late"));
            Assert.Contains("Unexpected error: InvalidOperationException", os.LogLines);
            Assert.DoesNotContain(WokeLine, os.LogLines);
        });
    }

    [Fact]
    public void ClosingTheMainWindowClosesItsDiagnoseWindow()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var form = new HotspotForm(os, new FakeClock(), false);
            var diagnose = new DiagnoseForm(os,
                Members.Get<HotspotController>(form, "hotspot"));
            Members.Set(form, "diagnoseForm", diagnose);
            form.Dispose();
            Assert.True(diagnose.IsDisposed);
            Assert.Null(Members.Get<DiagnoseForm>(form, "diagnoseForm"));
        });
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("no handler")]
    [InlineData("bad path")]
    [InlineData("no folder")]
    public void ALogThatWontOpenIsSaid(string why)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { LogDir = why == "no folder" ? null : @"C:\logs" };
            os.OpenError = why == "missing" ? new FileNotFoundException("Not found.") :
                why == "no handler" ? new InvalidOperationException("No program.") :
                why == "bad path" ? (Exception)new ArgumentException("Bad path.") : null;
            using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
            {
                Members.Call(form, "ViewLog");
                Assert.StartsWith("The log didn't open: ",
                    Members.Get<Label>(form, "summary").Text);
            }
        });
    }

    [Fact]
    public void TheQrCodeNeedsCredentialsRoomAndAtMost4096Pixels()
    {
        OnUiThread(() =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                var qr = Members.Get<PictureBox>(form, "qr");
                var scan = Members.Get<Label>(form, "scan");
                qr.Parent.SuspendLayout();
                try
                {
                    void Render(string ssid, string pass, int width, int height)
                    {
                        Members.Set(form, "saved", new AccessPoint
                        {
                            Ssid = ssid, Passphrase = pass, Security = "Wpa2"
                        });
                        qr.ClientSize = new Size(width, height);
                        Members.Call(form, "RenderQr");
                    }
                    Render("", "password123", 200, 200);
                    Assert.Null(qr.Image);
                    Render("Home", "", 200, 200);
                    Assert.Null(qr.Image);
                    Render(null, null, 200, 200);
                    Assert.Null(qr.Image);
                    Render("Home", "password123", 0, 200);
                    Assert.Null(qr.Image);
                    Render("Home", "password123", 200, 0);
                    Assert.Null(qr.Image);
                    Render("Home", "password123", 5000, 5000);
                    Assert.NotNull(qr.Image);
                    Assert.InRange(qr.Image.Width, 21, 4096);
                    Render("Bad" + (char)0xD800, "password123", 200, 200);
                    Assert.Null(qr.Image);
                    Assert.Equal("QR code unavailable. Use the password to join.", scan.Text);
                }
                finally
                {
                    qr.Parent.ResumeLayout(false);
                }
            }
        });
    }

    [Fact]
    public void ATimedOutExportIsCanceledBeforeItCanReplaceTheFile()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { LogDir = dir };
            using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
            using (var entered = new ManualResetEventSlim())
            using (var gate = new ManualResetEventSlim())
            {
                Pump(form.Run(null));
                string path = Path.Combine(dir, "support.zip");
                var before = new byte[] { 7, 8, 9 };
                File.WriteAllBytes(path, before);
                bool canFix = Members.Get<Button>(form, "fixAll").Enabled;
                // The bundle's read is under way, held inside Windows, when the wait ends.
                os.ApEntered = entered;
                os.ApGate = gate;
                os.AbandonReads = true;
                Pump(form.ExportTo(path));
                Assert.StartsWith("The support bundle wasn't saved: Reading from Windows took",
                    Members.Get<Label>(form, "summary").Text);
                Assert.True(Members.Get<Button>(form, "export").Enabled);
                Assert.True(Members.Get<Button>(form, "again").Enabled);
                Assert.Equal(canFix, Members.Get<Button>(form, "fixAll").Enabled);
                // Windows answers after all; the bundle must not land now.
                os.ApGate.Set();
                var late = Record.Exception(() => os.Abandoned.GetAwaiter().GetResult());
                Assert.IsAssignableFrom<OperationCanceledException>(late);
                Assert.Equal(before, File.ReadAllBytes(path));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            }
        });
    }

    [Fact]
    public void RepairsWaitForAnExportInProgress()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { LogDir = dir, PowerSavingOn = true };
            using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
            {
                Pump(form.Run(null));
                form.Confirm = (message, driver) => DialogResult.OK;
                os.ReadGate = new TaskCompletionSource<bool>();
                var exporting = form.ExportTo(Path.Combine(dir, "support.zip"));
                Pump(form.Fix());
                Assert.DoesNotContain("power-saving False", os.Calls);
                os.ReadGate.SetResult(true);
                Pump(exporting);
                os.ReadGate = null;
                Pump(form.Fix());
                Assert.Contains("power-saving False", os.Calls);
            }
        });
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void KeepHotspotOnFollowsPowerSaving(bool? powerSaving, bool enabled, bool on)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { PowerSavingOn = powerSaving };
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Members.Call(form, "ReadKeep");
                var keep = Members.Get<CheckBox>(form, "keep");
                Assert.Equal(enabled, keep.Enabled);
                Assert.Equal(on, keep.Checked);
            }
        });
    }

    // Started by the Run entry's --tray: it stays hidden and turns the hotspot on.
    [Fact]
    public void StartingAtSignInTurnsTheHotspotOnFromTheTray()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                Pump((Task)Members.Call(form, "Initialize", true));
                Assert.False(form.Visible);
                Assert.Contains("start {eth}", os.Calls);
                Assert.Contains(os.LogLines, line => line.EndsWith(", at sign-in."));
            }
        });
    }

    [Fact]
    public void LightDarkAndHighContrastRestyleBothWindows()
    {
        OnUiThread(() =>
        {
            var dark = typeof(Theme).GetProperty("Dark");
            var contrast = typeof(Theme).GetProperty("HighContrast");
            var os = new FakeWindows();
            try
            {
                using (var form = new HotspotForm(os, new FakeClock(), false))
                using (var diagnose = new DiagnoseForm(os,
                    Members.Get<HotspotController>(form, "hotspot")))
                {
                    _ = form.Handle;
                    _ = diagnose.Handle;
                    Pump(diagnose.Run(null));
                    var content = Members.Get<Control>(form, "content");
                    var clients = Members.Get<Control>(form, "clients");
                    foreach (var (isDark, isContrast) in new[]
                    {
                        (false, false), (true, false), (false, true), (true, false),
                        (false, false)
                    })
                    {
                        dark.SetValue(null, isDark);
                        contrast.SetValue(null, isContrast);
                        Members.Call(form, "Restyle");
                        diagnose.Restyle();
                        using (var image = new Bitmap(diagnose.Width, diagnose.Height))
                        {
                            diagnose.DrawToBitmap(image, new Rectangle(Point.Empty,
                                image.Size));
                        }
                        Assert.Equal(Theme.Page, content.BackColor);
                        Assert.Equal(isContrast ? SystemColors.Control :
                            isDark ? Color.FromArgb(22, 26, 33) : Color.FromArgb(241, 245, 250),
                            content.BackColor);
                        Assert.Equal(isContrast ? BorderStyle.FixedSingle : BorderStyle.None,
                            (BorderStyle)clients.GetType().GetProperty("BorderStyle",
                                typeof(BorderStyle)).GetValue(clients));
                    }
                }
            }
            finally
            {
                Theme.Read();
            }
        });
    }
}
