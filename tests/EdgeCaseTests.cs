using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Xunit;
using static WinFormsCollection;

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
            Failure(-1, new[] { "service:icssvc" }, new string[0]));
        Assert.Equal("Windows didn't allow starting the Windows Mobile Hotspot service.",
            Failure(-1, new[] { "service:icssvc" }));
        Assert.Equal("Windows didn't allow starting the Windows Mobile Hotspot service.",
            Failure(1 << 1, new[] { "service:icssvc" }));
        Assert.Null(Failure(0, new[] { "service:icssvc" }));
        Assert.Equal("You declined the administrator prompt, so nothing was changed.",
            Failure(null, new[] { "service:icssvc" }));
    }

    [Fact]
    public void TheHelperRefusesMissingBlankOrTooManyOperations()
    {
        Assert.Equal(-1, Admin.Execute(os, null));
        Assert.Equal(-1, Admin.Execute(os, new string[0]));
        Assert.Equal(-1, Admin.Execute(os, new[] { "service:icssvc", "" }));
        Assert.Equal(-1, Admin.Execute(os, new[] { "  ", "service:icssvc" }));
        Assert.Equal(-1, Admin.Execute(os, Enumerable.Repeat("service:icssvc", 31).ToList()));
        Assert.Equal(-1, Admin.Execute(os, Enumerable.Repeat("service:icssvc", 2).ToList()));
        Assert.Equal(-1, Admin.Execute(os, Enumerable.Repeat("service:Spooler", 30).ToList()));
        Assert.Equal(-1, Admin.Execute(os, new[] { "service:icssvc", "service:Spooler" }));
        Assert.Equal(-1, Admin.Execute(os, new[] { "service:Spooler", "device-restart" }));
        Assert.Empty(os.Calls);
        Assert.Equal(0, Admin.Execute(os, new[] { "service:icssvc", "device-restart" }));
        Assert.Equal(new[] { "start-service icssvc", "restart-device" }, os.Calls);
    }

    // The helper finds the adapter itself. One Windows reports without a usable id is
    // refused rather than handed to Windows.
    [Theory]
    [InlineData("")]
    [InlineData("PCI\tVEN_10EC")]
    public void AnAdapterIdWindowsCantUseIsRefused(string id)
    {
        os.Adapter.InstanceId = id;
        Assert.Equal(0b10, Admin.Execute(os, new[] { "service:SharedAccess",
            "device-restart" }));
        Assert.Equal(new[] { "start-service SharedAccess" }, os.Calls);
    }

    [Fact]
    public async Task PartialFailuresNameOnlyTheStepsThatFailed()
    {
        os.ExecuteAdmin = true;
        os.Services["icssvc"].StartMode = "disabled";
        os.RefuseStart = "SharedAccess";
        var ops = new[] { "service:icssvc", "service:SharedAccess", "device-restart" };
        Assert.Equal("Windows didn't allow starting the Internet Connection Sharing service.",
            await Admin.Run(os, ops));
        Assert.Contains("start-mode icssvc demand", os.Calls);
        Assert.Contains("restart-device", os.Calls);
    }

    [Fact]
    public async Task ADeclinedPromptSkipsEveryFixInTheBatch()
    {
        os.ElevateResult = null;
        var first = new Check { Operations = new[] { "service:icssvc" } };
        var second = new Check { Operations = new[] { "service:wlansvc" } };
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
        Assert.Equal(local, LocalPath.IsLocalFinalPath(finalPath));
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
            () => LegacyWifiQr.Payload(ssid, "password123", "Wpa2"),
            () => LegacyWifiQr.Payload("Home", pass, "Wpa3"),
            () => WifiQr.Render(ssid, "password123", "Wpa2", 200).Dispose(),
            () => WifiQr.Render("Home", pass, "Wpa2", 200).Dispose(),
            () => LegacyWifiQr.Render("Home" + (char)0xDBFF, 200).Dispose()
        })
        {
            Assert.Equal(87, Assert.Throws<Win32Exception>(call).NativeErrorCode);
        }
        string pair = "Wifi " + (char)0xD83D + (char)0xDCF6;
        Assert.StartsWith("WIFI:T:WPA;S:" + pair + ";", LegacyWifiQr.Payload(pair, "password123",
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

// The Windows internals, security and performance changes of 1.3.4, below the window.
public class BackendTests
{
    readonly FakeWindows os = new FakeWindows();
    readonly FakeClock clock = new FakeClock();
    readonly HotspotController hotspot;

    public BackendTests()
    {
        hotspot = new HotspotController(os, clock);
    }

    int Starts => os.Calls.Count(c => c.StartsWith("start "));

    async Task Run(int seconds)
    {
        for (int i = 0; i < seconds / 3; i++)
        {
            clock.Ms += 3000;
            await hotspot.Poll();
        }
    }

    async Task<Check> Find(string name) =>
        (await Diagnostics.Run(os, hotspot)).Single(c => c.Name == name);

    const string WokeLine = "The PC woke from sleep or hibernation.";

    // The UAC helper's command line holds fixed words only: no encoded data, no ids.
    [Fact]
    public void TheHelperCommandLineHoldsOnlyAllowlistedWords()
    {
        Assert.Equal("--admin service:icssvc device-restart virtual-device-enable",
            WindowsPlatform.AdminArguments(new[] { "service:icssvc", "device-restart",
                "virtual-device-enable" }));
        foreach (var ops in new[]
        {
            null, new string[0], new[] { "device-restart PCI\\VEN_10EC" },
            new[] { "service:Spooler" }, new[] { "service:icssvc", "x y" }, new[] { (string)null },
            new[] { "device-restart", "device-restart" }, Enumerable.Repeat("service:icssvc", 31).ToArray()
        })
        {
            Assert.Throws<ArgumentException>(() => WindowsPlatform.AdminArguments(ops));
        }
    }

    [Fact]
    public void TheHelperFindsEachAdapterItself()
    {
        os.Adapter.Problem = 10;
        os.VirtualAdapter = new AdapterInfo
        {
            Name = "Microsoft Wi-Fi Direct Virtual Adapter", InstanceId = "SWD\\VWIFIFLT\\1",
            Problem = 22
        };
        Assert.Equal(0, Admin.Execute(os, new[] { "virtual-device-enable", "device-restart",
            "virtual-device-restart" }));
        Assert.Equal(new[] { "enable-virtual-device", "restart-device",
            "restart-virtual-device" }, os.Calls);
        Assert.Equal(0, os.VirtualAdapter.Problem);
        Assert.Equal(0, os.Adapter.Problem);
    }

    [Fact]
    public void AVirtualAdapterWindowsCantFindFailsOnlyItsStep()
    {
        Assert.Equal(0b01, Admin.Execute(os, new[] { "virtual-device-restart",
            "service:SharedAccess" }));
        os.VirtualAdapterFails = true;
        Assert.Equal(0b10, Admin.Execute(os, new[] { "service:icssvc", "virtual-device-enable" }));
        Assert.Equal(new[] { "start-service SharedAccess", "start-service icssvc" }, os.Calls);
    }

    // Windows' 3010: the change worked and needs a restart to finish.
    [Fact]
    public async Task ARestartWindowsNeedsIsntAFailure()
    {
        os.DeviceNeedsReboot = true;
        os.Adapter.Problem = 22;
        Assert.Equal(Admin.RebootFlag, Admin.Execute(os, new[] { "device-enable" }));
        Assert.Empty(os.LogLines);
        os.VirtualAdapterFails = true;
        Assert.Equal(Admin.RebootFlag | 0b10, Admin.Execute(os, new[] { "device-restart",
            "virtual-device-enable" }));
        Assert.Equal(new[] { "enable-device", "restart-device" }, os.Calls);
        os.Calls.Clear();
        Assert.Equal(-1, Admin.Execute(os, new[] { "device-restart", "service:Spooler" }));
        Assert.Empty(os.Calls);
        Assert.Empty(os.LogLines);
        os.ExecuteAdmin = true;
        Assert.Equal("Done. Windows needs a PC restart to finish changing the adapter.",
            await Admin.Run(os, new[] { "device-enable" }));
        os.ExecuteAdmin = false;
        os.ElevateResult = Admin.RebootFlag | 0b01;
        Assert.Equal("Windows didn't allow starting the Windows Mobile Hotspot service.",
            await Admin.Run(os, new[] { "service:icssvc", "device-restart" }));
        // A batch that worked is verified as usual.
        os.ElevateResult = Admin.RebootFlag;
        var fix = new Check { Operations = new[] { "device-enable" } };
        Assert.True(await Admin.Batch(os, new List<Check> { fix }, true));
        Assert.StartsWith("Done.", fix.Error);
    }

    [Fact]
    public async Task ABatchOrdersTheVirtualAdapterAfterTheRealOne()
    {
        var fixes = new List<Check>
        {
            new Check { Operations = new[] { "service:icssvc", "virtual-device-restart" } },
            new Check { Operations = new[] { "device-enable", "virtual-device-enable" } }
        };
        Assert.True(await Admin.Batch(os, fixes, false));
        Assert.Equal(new[] { "elevate device-enable; virtual-device-enable; " +
            "virtual-device-restart; service:icssvc" }, os.Calls);
    }

    // Going to sleep, Windows turns the hotspot off; that isn't a drop to fight.
    [Fact]
    public async Task AHotspotTurnedOffForSleepWaitsForTheWakeAndItsNetwork()
    {
        await hotspot.TurnOn();
        await Run(3);
        hotspot.Suspending();
        os.TetherNow.State = TetherState.Off;
        await Run(9);
        Assert.Equal(1, Starts);
        Assert.False(hotspot.StartFailed);
        Assert.True(hotspot.Wanted);
        hotspot.Resumed();
        clock.Ms += 1000;
        await hotspot.Poll();
        Assert.Equal(1, Starts);
        Assert.False(hotspot.Steady);
        clock.Ms += 2000;
        await hotspot.Poll();
        Assert.Equal(2, Starts);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task SuspendingDiscardsAnInFlightSourceSwitchAndPausesAutomaticChanges()
    {
        await hotspot.TurnOn();
        await Run(3);
        os.SourceList[0].Id = os.InternetId = "{other}";
        os.ReadGate = new TaskCompletionSource<bool>();
        var pending = hotspot.Poll();
        Assert.False(pending.IsCompleted);
        hotspot.Suspending();
        os.ReadGate.SetResult(true);
        await pending;
        await Run(60);
        Assert.DoesNotContain("stop", os.Calls);
        Assert.Equal(1, Starts);
        hotspot.Resumed();
        await Run(3);
        Assert.Equal(2, Starts);
    }

    [Fact]
    public async Task AWakeWaitsWhileTheNetworkChangesButNoLongerThanTenSeconds()
    {
        await hotspot.TurnOn();
        await Run(3);
        hotspot.Suspending();
        os.TetherNow.State = TetherState.Off;
        hotspot.Resumed();
        long woke = clock.Ms;
        for (int second = 1; second < 10; second++)
        {
            clock.Ms = woke + second * 1000;
            os.ChangeNetwork();
            await hotspot.Poll();
            Assert.Equal(1, Starts);
        }
        clock.Ms = woke + 10000;
        os.ChangeNetwork();
        await hotspot.Poll();
        Assert.Equal(2, Starts);
    }

    [Fact]
    public async Task ASettledNetworkAfterAWakeRestartsAfterThreeSeconds()
    {
        await hotspot.TurnOn();
        hotspot.Resumed();
        os.TetherNow.State = TetherState.Off;
        os.ChangeNetwork();
        clock.Ms += 2000;
        await hotspot.Poll();
        Assert.Equal(1, Starts);
        // The change pushed it to 4 s.
        clock.Ms += 1000;
        await hotspot.Poll();
        Assert.Equal(1, Starts);
        clock.Ms += 1000;
        await hotspot.Poll();
        Assert.Equal(2, Starts);
    }

    // Time asleep isn't time without devices.
    [Fact]
    public async Task SleepDoesntCountAsFiveMinutesWithoutDevices()
    {
        os.PowerSavingOn = true;
        clock.Ms = 600000;
        await hotspot.TurnOn();
        clock.Ms += 400000;
        hotspot.Resumed();
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.Equal(2, Starts);
        Assert.Equal("Windows turned the hotspot off, so One Click Hotspot turned it back on.",
            hotspot.Message);
    }

    // A wake nothing reported: the wall clock jumped ahead of the poll clock.
    [Fact]
    public async Task AWallClockJumpBetweenPollsIsTreatedAsAWake()
    {
        await hotspot.TurnOn();
        await Run(6);
        Assert.DoesNotContain(WokeLine, os.LogLines);
        clock.UtcAhead = 21000;
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.Contains(WokeLine, os.LogLines);
        Assert.Equal(1, Starts);
        await Run(3);
        Assert.Equal(2, Starts);
        // Once in step again, it's not repeated.
        await Run(9);
        Assert.Single(os.LogLines, WokeLine);
    }

    [Fact]
    public async Task AClockJumpWhileSuspendingOrUnderTwentySecondsIsntAWake()
    {
        await hotspot.TurnOn();
        await Run(3);
        clock.UtcAhead = 20000;
        await Run(3);
        hotspot.Suspending();
        clock.UtcAhead = 3600000;
        await Run(3);
        Assert.DoesNotContain(WokeLine, os.LogLines);
    }

    // An offline PC isn't kept waiting on a DNS lookup, and an upstream DNS error still
    // means this PC answers.
    [Theory]
    [InlineData(null, 0, 0, false)]
    [InlineData("{eth}", 0, 1, true)]
    [InlineData("{eth}", 2, 1, false)]
    [InlineData("{eth}", 1, 1, false)]
    public async Task TheHealthCheckAsksDnsOnlyWithInternet(string internet, int dns,
        int probes, bool warned)
    {
        await hotspot.TurnOn();
        os.InternetId = internet;
        os.DnsResult = (DnsProbeResult)dns;
        await Run(63);
        Assert.Equal(probes, os.DnsReads);
        Assert.Equal(warned, hotspot.Message.Contains("(DNS)"));
    }

    // Choosing what to share, and the settings, are read on a worker.
    [Fact]
    public async Task StartsAndSavesReadWindowsOffTheWindowsThread()
    {
        os.ReadGate = new TaskCompletionSource<bool>();
        var on = hotspot.TurnOn();
        Assert.False(on.IsCompleted);
        Assert.Empty(os.Calls);
        os.ReadGate.SetResult(true);
        await on;
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        os.ReadGate = new TaskCompletionSource<bool>();
        var save = hotspot.SaveNetwork("Cafe", "password456");
        Assert.False(save.IsCompleted);
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("write-ap"));
        os.ReadGate.SetResult(true);
        Assert.Null(await save);
        Assert.Contains("write-ap Cafe Auto Wpa2", os.Calls);
    }

    [Fact]
    public async Task OnlyDiagnoseAsksForTheSlowConnectionDetails()
    {
        await hotspot.TurnOn();
        await Run(60);
        Assert.Equal(0, os.DiagnosticSourcesReads);
        await Diagnostics.Run(os, hotspot);
        Assert.Equal(1, os.DiagnosticSourcesReads);
    }

    [Theory]
    [InlineData(22, "is turned off in Device Manager", "virtual-device-enable",
        "enable-virtual-device")]
    [InlineData(10, "Windows error code 10", "virtual-device-restart",
        "restart-virtual-device")]
    public async Task AFailedVirtualAdapterIsFixedThroughUac(int code, string text, string op,
        string call)
    {
        os.VirtualAdapter = new AdapterInfo
        {
            Name = "Microsoft Wi-Fi Direct Virtual Adapter", InstanceId = "SWD\\VWIFI\\1",
            Problem = code
        };
        var check = await Find("Wi-Fi adapter");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("is working. ", check.Text);
        Assert.Contains(text, check.Text);
        Assert.Equal(new[] { op }, check.Operations);
        os.ExecuteAdmin = true;
        Assert.Null(await check.Fix());
        Assert.Equal(new[] { "elevate " + op, call }, os.Calls);
    }

    [Fact]
    public async Task AVirtualAdapterWindowsDoesntListOrCantReadIsntAFault()
    {
        Assert.Equal(Verdict.Pass, (await Find("Wi-Fi adapter")).Verdict);
        os.VirtualAdapterFails = true;
        os.VirtualAdapter = new AdapterInfo { Name = "x", Problem = 22 };
        Assert.Equal(Verdict.Pass, (await Find("Wi-Fi adapter")).Verdict);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "0.0.0.0/1")]
    [InlineData(3, "0.0.0.0/1")]
    [InlineData(2, "overlap the hotspot's range")]
    public async Task AVpnRouteIsWarnedOfEvenWhenSharingHardware(int routes, string text)
    {
        os.Routes = routes;
        var check = await Find("Connection shared");
        Assert.Equal(text == null ? Verdict.Pass : Verdict.Warn, check.Verdict);
        if (text != null)
        {
            Assert.Contains(text, check.Text);
            Assert.Equal("ms-settings:network-vpn", check.Target);
        }
        os.RoutesFail = true;
        Assert.Equal(Verdict.Pass, (await Find("Connection shared")).Verdict);
    }

    [Theory]
    [InlineData(true, false, " a VPN, so")]
    [InlineData(false, true, " a Hyper-V or WSL virtual switch, so")]
    [InlineData(false, false, " a VPN or virtual adapter, so")]
    public async Task TheSharedAdapterIsNamedForWhatItIs(bool tunnel, bool virtualSwitch,
        string text)
    {
        os.SourceList[0].Hardware = false;
        os.SourceList[0].VpnTunnel = tunnel;
        os.SourceList[0].LocalVirtualSwitch = virtualSwitch;
        Assert.Contains(text, (await Find("Connection shared")).Text);
    }

    [Fact]
    public async Task AnUpstreamDnsErrorIsntBlamedOnTheFirewall()
    {
        os.TetherNow.State = TetherState.On;
        os.DnsResult = DnsProbeResult.UpstreamError;
        os.FirewallList.Add("Contoso Firewall");
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains("no firewall is blocking them", check.Text);
        Assert.Contains("127.0.0.1", check.Text);
        Assert.DoesNotContain("Contoso", check.Text);
        Assert.Equal(0, os.FirewallReads);
    }

    [Fact]
    public async Task SecuritySoftwareIsReadOnlyOnceSomethingIsBlocked()
    {
        os.TetherNow.State = TetherState.On;
        Assert.Equal(Verdict.Pass, (await Find("Addresses and name lookups")).Verdict);
        Assert.Equal(0, os.FirewallReads);
        os.Dns = false;
        os.BlockAllInbound = true;
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("Block all incoming connections", check.Text);
        Assert.Equal(2, os.FirewallReads);
        os.Dns = true;
        os.ClientList.Add(new ClientInfo { Mac = "AA", Address = "169.254.3.4" });
        os.TetherNow.Clients = 1;
        check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains("allow DHCP on ports 67 and 68", check.Text);
        Assert.EndsWith("Firewall & network protection.", check.Text);
    }

    [Fact]
    public async Task AWslOrHyperVSwitchInTheHotspotsRangeIsntBlamedOnARouter()
    {
        os.InterfaceList.Add(new SourceInfo
        {
            Id = "{wsl}", Name = "vEthernet (WSL)", Addresses = new[] { "192.168.128.1/20" },
            LocalVirtualSwitch = true
        });
        var check = await Find("Address range");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("Hyper-V or WSL virtual switch", check.Text);
        Assert.Contains("wsl --shutdown", check.Text);
        Assert.DoesNotContain("router", check.Text);
    }

    SourceInfo OnWifi(int khz, string band, bool denied = false)
    {
        var wifi = new SourceInfo
        {
            Id = "{wifi}", Name = "Home", IanaType = 71, Hardware = true, Internet = true,
            Cost = "Unrestricted", WifiFrequencyKhz = khz, WifiBand = band,
            WifiLocationDenied = denied
        };
        os.SourceList = new List<SourceInfo> { wifi };
        os.InternetId = "{wifi}";
        return wifi;
    }

    [Theory]
    [InlineData(5500000, "FiveGigahertz", false, true)]
    [InlineData(5250000, "FiveGigahertz", false, true)]
    [InlineData(5730000, "FiveGigahertz", false, true)]
    [InlineData(5745000, "FiveGigahertz", false, false)]
    [InlineData(5180000, "FiveGigahertz", false, false)]
    [InlineData(5500000, "Auto", true, true)]
    [InlineData(5500000, "Auto", false, false)]
    public async Task ADfsChannelUpstreamSuggestsTwoPointFour(int khz, string hotspotBand,
        bool startFailed, bool warned)
    {
        os.Ap.Band = hotspotBand;
        if (startFailed)
        {
            os.StartStatus = "Unknown";
            await hotspot.TurnOn();
            Assert.True(hotspot.StartFailed);
        }
        OnWifi(khz, "5 GHz");
        var check = await Find("Wi-Fi band");
        Assert.Equal(warned, check.Text.Contains("(DFS)"));
        if (warned)
        {
            Assert.Equal(Verdict.Warn, check.Verdict);
            Assert.Equal("Use 2.4 GHz", check.FixLabel);
            Assert.Equal("TwoPointFourGigahertz", check.BandTarget);
        }
    }

    [Theory]
    [InlineData(true, "location access is off")]
    [InlineData(false, "couldn't read which band")]
    public async Task LocationIsBlamedOnlyWhenWindowsSaysSo(bool denied, string text)
    {
        os.Ap.Band = "FiveGigahertz";
        OnWifi(0, null, denied);
        var check = await Find("Wi-Fi band");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.Contains(text, check.Text);
    }

    [Fact]
    public async Task DfsDoesNotOfferABandRepairWhenSupportIsUnknown()
    {
        os.Ap.Bands = Array.Empty<string>();
        os.Ap.Band = "FiveGigahertz";
        OnWifi(5500000, "5 GHz");
        var check = await Find("Wi-Fi band");
        Assert.Null(check.Fix);
    }

    [Theory]
    [InlineData("Auto", true)]
    [InlineData("FiveGigahertz", true)]
    public async Task SharingEthernetNotesAdaptersThatNeedWifiForFiveGigahertz(string band,
        bool noted)
    {
        os.Ap.Band = band;
        var check = await Find("Wi-Fi band");
        Assert.Equal(noted, check.Text.Contains("Intel and Realtek"));
        OnWifi(2412000, "2.4 GHz");
        os.Ap.Band = "Auto";
        Assert.DoesNotContain("Intel and Realtek", (await Find("Wi-Fi band")).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FastStartupIsNamedOnlyWhenItsOn(bool on)
    {
        os.FastStartupOn = on;
        os.Services["ipnat"].ExitCode = 31;
        os.UnloadFailed = true;
        var check = await Find("Internet sharing driver");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("A PC restart is needed.", check.Text);
        Assert.Equal(on, check.Text.Contains("Fast Startup"));
    }

    [Fact]
    public void HostsTextScalesWithTheFileAndHonorsTheByteLimit()
    {
        static string Read(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return WindowsPlatform.ReadHostsText(stream);
        }
        const int limit = 256 * 1024;
        Assert.Empty(Read(Array.Empty<byte>()));
        Assert.Equal(limit, Read(new byte[limit]).Length);
        Assert.Empty(Read(new byte[limit + 1]));
        const string text = "192.168.137.11  Caf\u00e9.mshome.net\r\n";
        foreach (var encoding in new[] { System.Text.Encoding.Unicode, System.Text.Encoding.UTF8 })
        {
            Assert.Equal(text, Read(encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray()));
            Assert.Empty(Read(encoding.GetPreamble().Concat(new byte[limit]).ToArray()));
        }
        var small = new byte[256];
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        string result = Read(small);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - bytes, 1L, 32768L);
        Assert.Equal(256, result.Length);
    }

    sealed class GrowingHosts : MemoryStream
    {
        public GrowingHosts() : base(new byte[512]) { }
        public override long Length => Position == 0 ? 256 : base.Length;
    }

    [Fact]
    public void HostsTextDropsAnInconsistentRead()
    {
        using var stream = new GrowingHosts();
        Assert.Empty(WindowsPlatform.ReadHostsText(stream));
    }

    [Fact]
    public void HostsIcsNamesDevicesInTheHotspotsRange()
    {
        string content = string.Join("\r\n", new[]
        {
            "# Copyright (c) 1993-2001 Microsoft Corp.",
            "192.168.137.1 HOST.mshome.net # 2026 12 12 1 0 0 0 0",
            "192.168.137.23 Phone.mshome.net # 2026 12 12",
            "192.168.137.24\tLaptop.MSHOME.NET",
            "192.168.137.25",
            "192.168.1.30 Router.mshome.net",
            "192.168.137.026 Padded.mshome.net",
            "not-an-address Name",
            "#192.168.137.27 Commented.mshome.net",
            "192.168.137.23 Phone2.mshome.net",
            "192.168.137.28 bad\u0007name",
            "192.168.137.29 .mshome.net"
        });
        var names = WindowsPlatform.ParseHostsIcs(content, "192.168.137.1");
        Assert.Equal(new Dictionary<string, string>
        {
            { "192.168.137.23", "Phone2" }, { "192.168.137.24", "Laptop" }
        }, names);
        Assert.Empty(WindowsPlatform.ParseHostsIcs(null, "192.168.137.1"));
    }

    [Fact]
    public void OnlyEnabledFirewallsAreNamedOnce()
    {
        var names = WindowsPlatform.EnabledFirewalls(new (string, object)[]
        {
            ("Microsoft Defender Firewall", 0x61100u), ("Old Firewall", 0x60100u),
            ("", 0x61100u), ("microsoft defender firewall ", 0x61100u), ("No State", null),
            ("Contoso", 266256)
        });
        Assert.Equal(new[] { "Microsoft Defender Firewall", "Contoso" }, names);
    }

    [Fact]
    public void EachAdapterKeepsItsBestConnectedProfile()
    {
        var wifi = Guid.NewGuid();
        var ethernet = Guid.NewGuid();
        var profiles = new[]
        {
            (Id: wifi, Name: "Stale cafe", Level: 1), (Id: ethernet, Name: "Office", Level: 3),
            (Id: wifi, Name: "Home", Level: 3), (Id: wifi, Name: "Other", Level: 2)
        };
        var best = WindowsPlatform.BestPerAdapter(profiles, p => p.Id, p => p.Level);
        Assert.Equal(new[] { "Home", "Office" }, best.Select(p => p.Name));
    }

    [Fact]
    public void ProfileScanReadsEachAdapterOnceAndKeepsTheFirstTiedProfile()
    {
        var id = Guid.NewGuid();
        int reads = 0;
        var pairs = WindowsPlatform.WithAdapters(new[] { "missing", "first", "second" },
            name => { reads++; return name == "missing" ? null : new { Id = id }; });
        var winner = Assert.Single(WindowsPlatform.BestPerAdapter(pairs, p => p.Adapter.Id, p => 3));
        Assert.Equal("first", winner.Profile);
        Assert.Equal(id, winner.Adapter.Id);
        Assert.Equal(3, reads);
        Assert.Throws<InvalidOperationException>(() => WindowsPlatform.WithAdapters<string, object>(
            new[] { "gone" }, p => throw new InvalidOperationException()).ToList());
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData(0, "allowed")]
    [InlineData(0x20, "allowed")]
    [InlineData(0x8, "set")]
    [InlineData(0x10, "set")]
    [InlineData(0x18, "set")]
    public void PnPCapabilitiesAcceptsEitherPowerBit(int? caps, string power)
    {
        Assert.Equal(power, WindowsPlatform.PowerFromCapabilities(caps));
    }

    [Fact]
    public void AdapterPowerWritesBothBits()
    {
        Assert.Equal(0x38, WindowsPlatform.WithPowerOff(0x20, false));
        Assert.Equal(0x20, WindowsPlatform.WithPowerOff(0x38, true));
        Assert.Equal(0x20, WindowsPlatform.WithPowerOff(0x28, true));
    }

    [Theory]
    [InlineData(true, @"C:\Program Files", @"C:\Local", @"C:\Program Files\OneClickHotspot")]
    [InlineData(false, @"C:\Program Files", @"C:\Local", @"C:\Local\OneClickHotspot")]
    [InlineData(true, @"\\server\share", @"C:\Local", null)]
    [InlineData(true, "", @"C:\Local", null)]
    [InlineData(false, @"C:\Program Files", @"\\server\share", null)]
    [InlineData(false, @"C:\Program Files", "", null)]
    public void AnElevatedCopyLogsWhereOnlyAdministratorsCanWrite(bool admin,
        string programFiles, string localAppData, string folder)
    {
        Assert.Equal(folder, WindowsPlatform.LogFolder(admin, programFiles, localAppData));
    }

    [Fact]
    public void OnlyTheExactAutoOffEventIsIncludedInSupportExports()
    {
        const string stamp = "2026-12-12 20:30:45  ";
        const string entry = stamp + "Auto-off: turned the hotspot off.";
        var log = string.Join("\r\n", stamp + "Old-network old-password", entry,
            entry + " MyHotspot", "invalid timestamp  Auto-off: turned the hotspot off.");
        Assert.Equal(entry + Environment.NewLine,
            Support.ExportEvents(System.Text.Encoding.UTF8.GetBytes(log), Array.Empty<Check>()));
    }

    [Fact]
    public void TheLogOpensInWindowsNotepadNotTheUsersLogApp()
    {
        var log = WindowsPlatform.OpenInfo(@"C:\Program Files\OneClickHotspot\OneClickHotspot.log");
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "notepad.exe"), log.FileName);
        Assert.Equal("\"C:\\Program Files\\OneClickHotspot\\OneClickHotspot.log\"", log.Arguments);
        Assert.False(log.UseShellExecute);
        var page = WindowsPlatform.OpenInfo("ms-settings:network-mobilehotspot");
        Assert.Equal("ms-settings:network-mobilehotspot", page.FileName);
        Assert.True(page.UseShellExecute);
    }

    [Theory]
    [InlineData(4551, true)]
    [InlineData(1260, true)]
    [InlineData(5, false)]
    public void SmartAppControlIsNamedWhenItBlockedTheLibrary(int code, bool named)
    {
        string text = HotspotForm.NativeLoadMessage(new Win32Exception(code));
        Assert.Equal(named, text.Contains("Smart App Control"));
        Assert.Equal(!named, text.Contains("Security software"));
        Assert.Contains(new Win32Exception(code).Message, text);
        Assert.Contains("Security software", HotspotForm.NativeLoadMessage(
            new InvalidDataException("The Rust core ABI is incompatible.")));
        Assert.Contains("couldn't load", HotspotForm.NativeLoadMessage(null));
    }

    [Fact]
    public void TheLogNamesTheProcessAndWindowsArchitectures()
    {
        Assert.Contains("(" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture +
            " on " + System.Runtime.InteropServices.RuntimeInformation.OSArchitecture + ")",
            Support.About(os));
    }
}

// The window's power messages and its 3 s or 15 s pace.
[Collection("WinForms")]
public class PowerFormTests
{
    const string WokeLine = "The PC woke from sleep or hibernation.";
    static readonly Guid MonitorPowerOn = new Guid("02731015-4510-4526-99E6-E5A17EBD1AEA");
    static readonly Guid DisplayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");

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

    static void Broadcast(HotspotForm form, int change, IntPtr data = default(IntPtr))
    {
        Members.Call(form, "WndProc", Message.Create(form.Handle, 0x0218, (IntPtr)change, data));
        Application.DoEvents();
    }

    // POWERBROADCAST_SETTING: the setting, the data's length and a DWORD of data.
    static void Setting(HotspotForm form, Guid setting, int value, int length = 4)
    {
        IntPtr data = System.Runtime.InteropServices.Marshal.AllocHGlobal(24);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(setting, data, false);
            System.Runtime.InteropServices.Marshal.WriteInt32(data, 16, length);
            System.Runtime.InteropServices.Marshal.WriteInt32(data, 20, value);
            Broadcast(form, 0x8013, data);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(data);
        }
    }

    [Fact]
    public void PowerRegistrationsAreReleasedOnRecreationAndDispose()
    {
        OnUiThread(() =>
        {
            var form = new HotspotForm(new FakeWindows(), new FakeClock(), false);
            int destroyed = 0;
            using (form)
            {
                _ = form.Handle;
                var names = new[] { "suspendNotification", "displayNotification" };
                var registered = names.Where(n => Members.Get<IntPtr>(form, n) != IntPtr.Zero).ToArray();
                form.HandleDestroyed += (sender, args) =>
                {
                    destroyed++;
                    foreach (string name in names) { Assert.Equal(IntPtr.Zero, Members.Get<IntPtr>(form, name)); }
                };
                Members.Call(form, "RecreateHandle");
                Assert.Equal(1, destroyed);
                foreach (string name in registered) { Assert.NotEqual(IntPtr.Zero, Members.Get<IntPtr>(form, name)); }
            }
            Assert.Equal(2, destroyed);
        });
    }

    [Fact]
    public void OneWakeReportedThreeWaysIsHandledOnce()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                var hotspot = Members.Get<HotspotController>(form, "hotspot");
                Broadcast(form, 0x0004);
                Assert.True(Members.Get<bool>(hotspot, "suspending"));
                Broadcast(form, 0x0012);
                Broadcast(form, 0x0007);
                Members.Call(form, "Woke", null,
                    new PowerModeChangedEventArgs(PowerModes.Resume));
                Application.DoEvents();
                Assert.Single(os.LogLines, WokeLine);
                Assert.False(Members.Get<bool>(hotspot, "suspending"));
                // A distinct suspend followed by a quick resume is still a new wake.
                Broadcast(form, 0x0004);
                Broadcast(form, 0x0012);
                Assert.False(Members.Get<bool>(hotspot, "suspending"));
                Assert.Equal(2, os.LogLines.Count(line => line == WokeLine));
                // A wake later on is a new one.
                Members.Set(form, "resumedMs", -10000L);
                Broadcast(form, 0x0012);
                Assert.Equal(3, os.LogLines.Count(line => line == WokeLine));
            }
        });
    }

    [Fact]
    public void OnlyAMissedPollWithTheDisplayOffSuggestsModernStandby()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var clock = new FakeClock();
            using (var form = new HotspotForm(os, clock, false))
            {
                _ = form.Handle;
                // Windows' own report of the current state, as registering sends it.
                Application.DoEvents();
                var hotspot = Members.Get<HotspotController>(form, "hotspot");
                hotspot.DisplayOff = false;
                Setting(form, MonitorPowerOn, 1);
                Assert.False(Members.Get<bool>(hotspot, "suspending"));
                Broadcast(form, 0x8013);
                Setting(form, DisplayState, 0, 3);
                Setting(form, DisplayState, 0, 8);
                Assert.False(hotspot.DisplayOff);
                Pump(hotspot.Poll());
                Setting(form, DisplayState, 0);
                clock.Ms += 15000;
                Pump(hotspot.Poll());
                Assert.DoesNotContain(WokeLine, os.LogLines);
                Assert.False(Members.Get<bool>(hotspot, "suspending"));
                clock.Ms += 60000;
                Setting(form, DisplayState, 1);
                Pump(hotspot.Poll());
                Assert.Single(os.LogLines, WokeLine);
                Assert.False(Members.Get<bool>(hotspot, "suspending"));
            }
        });
    }

    [Fact]
    public void TheDisplayComingOnBringsTheNextTickCloser()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                var timer = Members.Get<System.Windows.Forms.Timer>(form, "timer");
                Pump((Task)Members.Call(form, "Initialize", false));
                // The display may really be off while the tests run.
                Members.Get<HotspotController>(form, "hotspot").DisplayOff = false;
                Assert.Equal(15000, timer.Interval);
                Setting(form, DisplayState, 1);
                Assert.Equal(15000, timer.Interval);
                Setting(form, DisplayState, 0);
                Setting(form, DisplayState, 2);
                Assert.Equal(15000, timer.Interval);
                Setting(form, DisplayState, 1);
                Assert.Equal(3000, timer.Interval);
                timer.Stop();
            }
        });
    }

    // Activation and startup together read the network and connections once.
    [Fact]
    public void RefreshesAskedWhileOneRunsJoinIt()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                os.ReadGate = new TaskCompletionSource<bool>();
                var activated = typeof(Form).GetMethod("OnActivated",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                activated.Invoke(form, new object[] { EventArgs.Empty });
                activated.Invoke(form, new object[] { EventArgs.Empty });
                var start = (Task)Members.Call(form, "Initialize", false);
                Assert.Equal(1, os.SourcesReads);
                os.ReadGate.SetResult(true);
                Pump(start);
                Assert.Equal(1, os.SourcesReads);
                Assert.Equal("MyHotspot", Members.Get<TextBox>(form, "ssid").Text);
                Members.Get<System.Windows.Forms.Timer>(form, "timer").Stop();
            }
        });
    }

    // Opening the list never waits for Windows: it shows what it has, then what's read.
    [Fact]
    public void OpeningTheConnectionListDoesntWaitForWindows()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                Pump((Task)Members.Call(form, "ReadSources"));
                var source = Members.Get<ComboBox>(form, "source");
                var first = source.Items[0];
                Assert.Equal(2, source.Items.Count);
                // Unchanged, the list isn't refilled.
                Pump((Task)Members.Call(form, "ReadSources"));
                Assert.Same(first, source.Items[0]);
                os.ReadGate = new TaskCompletionSource<bool>();
                os.SourceList.Add(new SourceInfo
                {
                    Id = "{wifi}", Name = "Home", IanaType = 71, Hardware = true
                });
                Members.Call(source, "OnDropDown", EventArgs.Empty);
                Assert.Equal(2, source.Items.Count);
                os.ReadGate.SetResult(true);
                for (int i = 0; i < 20 && source.Items.Count == 2; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                Assert.Equal(3, source.Items.Count);
            }
        });
    }
}

// The clipboard as Windows keeps it: a number that changes with its contents.
sealed class FakeClipboard : IClipboard
{
    // How many more times another program has it open.
    public int Busy;
    public int Opens;
    public uint Sequence { get; private set; } = 5;
    public IntPtr Owner { get; private set; }
    public Action OnClose;
    public Action<byte[]> OnSetText;
    IntPtr opener;
    public string Text;
    public readonly Dictionary<string, byte[]> Formats = new Dictionary<string, byte[]>();
    public string Refuses;
    readonly List<string> names = new List<string>();
    bool open;

    public bool Open(IntPtr owner)
    {
        if (Busy > 0)
        {
            Busy--;
            return false;
        }
        Opens++;
        opener = owner;
        return open = true;
    }

    public void Close()
    {
        open = false;
        OnClose?.Invoke();
    }

    public bool Empty()
    {
        Assert.True(open);
        Owner = opener;
        Text = null;
        Formats.Clear();
        Sequence++;
        return true;
    }

    public uint Register(string name)
    {
        names.Add(name);
        return 0xC000u + (uint)names.Count - 1;
    }

    public bool Set(uint format, byte[] data)
    {
        Assert.True(open);
        if (format == 13)
        {
            OnSetText?.Invoke(data);
            Assert.Equal(0, data.Length % 2);
            string decoded = System.Text.Encoding.Unicode.GetString(data);
            Assert.EndsWith("\0", decoded, StringComparison.Ordinal);
            Text = decoded.Substring(0, decoded.Length - 1);
        }
        else
        {
            string name = names[(int)(format - 0xC000)];
            if (name == Refuses) { return false; }
            Formats[name] = data;
        }
        Sequence++;
        return true;
    }

    public void CopyElsewhere(string text)
    {
        Owner = (IntPtr)42;
        Text = text;
        Formats.Clear();
        Sequence++;
    }
}

public class ClipboardTests
{
    readonly FakeClipboard windows = new FakeClipboard();
    PrivateClipboard Clipboard => new PrivateClipboard(windows);

    [Theory]
    [InlineData("pa ss")]
    [InlineData("p\u00e4ss \u6771\U0001f511")]
    public void ASecretIsKeptOutOfHistoryTheCloudAndMonitors(string secret)
    {
        byte[] buffer = null;
        windows.OnSetText = bytes =>
        {
            // At the instant CF_UNICODETEXT is published, all exclusions must be present.
            AssertSecretFormats(windows);
            Assert.Equal(System.Text.Encoding.Unicode.GetBytes(secret + "\0"), bytes);
            buffer = bytes;
        };
        uint sequence = Clipboard.Copy(IntPtr.Zero, secret, secret: true);
        Assert.Equal(windows.Sequence, sequence);
        Assert.Equal(secret, windows.Text);
        Assert.NotNull(buffer);
        Assert.Equal(new byte[buffer.Length], buffer);
        AssertSecretFormats(windows);
    }

    internal static void AssertSecretFormats(FakeClipboard windows)
    {
        Assert.Equal(new[]
        {
            "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard",
            "ExcludeClipboardContentFromMonitorProcessing"
        }, windows.Formats.Keys.OrderBy(k => k));
        // A DWORD of 0: no.
        Assert.All(windows.Formats.Values, value => Assert.Equal(new byte[4], value));
    }

    [Theory]
    [InlineData("CanUploadToCloudClipboard")]
    [InlineData("CanIncludeInClipboardHistory")]
    [InlineData("ExcludeClipboardContentFromMonitorProcessing")]
    public void ASecretThatCantBeExcludedIsntCopied(string format)
    {
        windows.Refuses = format;
        windows.OnSetText = _ => throw new InvalidOperationException("Published before exclusion");
        Assert.Equal(0u, Clipboard.Copy(IntPtr.Zero, "password", secret: true));
        Assert.Null(windows.Text);
        Assert.Empty(windows.Formats);
    }

    [Fact]
    public void ItIsClearedOnlyWhileNothingElseWasCopied()
    {
        uint sequence = Clipboard.Copy(IntPtr.Zero, "password", secret: true);
        windows.CopyElsewhere("someone else's");
        int opens = windows.Opens;
        Assert.True(Clipboard.Clear(sequence));
        Assert.Equal(opens, windows.Opens);
        Assert.Equal("someone else's", windows.Text);

        sequence = Clipboard.Copy(IntPtr.Zero, "password", secret: true);
        Assert.True(Clipboard.Clear(sequence));
        Assert.Null(windows.Text);
    }

    [Fact]
    public void AnotherOwnerCopyingDuringCloseIsNeverScheduledForClearing()
    {
        windows.OnClose = () => windows.CopyElsewhere("the next copy");
        uint sequence = Clipboard.Copy((IntPtr)1, "secret", secret: true);
        Assert.Equal(0u, sequence);
        Assert.True(Clipboard.Clear(sequence));
        Assert.Equal("the next copy", windows.Text);
    }

    [Fact]
    public void ABusyClipboardIsRetriedBriefly()
    {
        windows.Busy = 4;
        uint sequence = Clipboard.Copy(IntPtr.Zero, "password", secret: false);
        Assert.NotEqual(0u, sequence);
        windows.Busy = 5;
        Assert.False(Clipboard.Clear(sequence));
        Assert.Equal("password", windows.Text);
        windows.Busy = 5;
        Assert.Equal(0u, Clipboard.Copy(IntPtr.Zero, "other", secret: false));
        Assert.Equal("password", windows.Text);
    }

    [Fact]
    public void ReleaseVersionMetadataStaysInSync()
    {
        string root = ReleaseMetadataTests.RepositoryRoot();

        string csproj = File.ReadAllText(Path.Combine(root, "src", "OneClickHotspot.csproj"));
        var csprojMatch = System.Text.RegularExpressions.Regex.Match(csproj, @"<Version>(\d+\.\d+\.\d+)</Version>");
        Assert.True(csprojMatch.Success);
        string expected = csprojMatch.Groups[1].Value;
        Assert.Equal(expected + ".0", typeof(HotspotForm).Assembly.GetName().Version.ToString());

        string manifest = File.ReadAllText(Path.Combine(root, "src", "app.manifest"));
        var manifestMatch = System.Text.RegularExpressions.Regex.Match(manifest, @"version=""(\d+\.\d+\.\d+)\.0""");
        Assert.True(manifestMatch.Success);
        Assert.Equal(expected, manifestMatch.Groups[1].Value);

        string cargoToml = File.ReadAllText(Path.Combine(root, "native", "Cargo.toml"));
        var cargoMatch = System.Text.RegularExpressions.Regex.Match(cargoToml, @"(?m)^version = ""(\d+\.\d+\.\d+)""");
        Assert.True(cargoMatch.Success);
        Assert.Equal(expected, cargoMatch.Groups[1].Value);

        string cargoLock = File.ReadAllText(Path.Combine(root, "native", "Cargo.lock"));
        var lockMatch = System.Text.RegularExpressions.Regex.Match(cargoLock, @"name = ""hotspot-core""\r?\nversion = ""(\d+\.\d+\.\d+)""");
        Assert.True(lockMatch.Success);
        Assert.Equal(expected, lockMatch.Groups[1].Value);

        string noticesFirstLine = File.ReadLines(Path.Combine(root, "docs", "THIRD-PARTY-NOTICES.txt")).First();
        Assert.StartsWith("One Click Hotspot " + expected + " ", noticesFirstLine, StringComparison.Ordinal);
    }
}

public class ReleaseMetadataTests
{
    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.ps1")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir.FullName;
    }

    [Fact]
    public void ReleasePinsArtifactDownloadsAndLocksBuildInputs()
    {
        string root = RepositoryRoot();
        string workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "release.yml"));
        const string pin = "9000827ccba6bdab643e8b6fd33ac0654aef8333";
        var downloads = Regex.Matches(workflow,
            @"(?m)^[ \t]*(?:-[ \t]+)?uses:[ \t]+actions/download-artifact@([^\s#]+)");
        Assert.Equal(new[] { pin, pin }, downloads.Cast<Match>().Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("634f93cb2916e3fdff6788551b99b062d0335ce0", workflow);
        Assert.Matches(@"(?m)^[ \t]*- name: Verify deterministic build[ \t]*\r?$", workflow);

        string global = Path.Combine(root, "global.json");
        Assert.True(File.Exists(global), global);
        using (var reader = JsonReaderWriterFactory.CreateJsonReader(File.ReadAllBytes(global),
            XmlDictionaryReaderQuotas.Max))
        {
            var sdk = XDocument.Load(reader).Root.Element("sdk");
            Assert.NotNull(sdk);
            Assert.True(Version.TryParse((string)sdk.Element("version"), out _));
        }
        foreach (string project in new[] { "src", "tests" })
        {
            string path = Path.Combine(root, project, "packages.lock.json");
            Assert.True(File.Exists(path), path);
        }
    }

    static string[] WorkflowLines() => File.ReadAllLines(
        Path.Combine(RepositoryRoot(), ".github", "workflows", "release.yml"));

    [Fact]
    public void ReleaseRunsTheNativeBuildOnlyUnderWindowsPowerShell()
    {
        var calls = WorkflowLines()
            .Where(line => Regex.IsMatch(line, @"native[\\/]build\.ps1"))
            .ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, line => Assert.Matches(@"^[ \t]*(run:[ \t]+)?powershell -NoProfile " +
            @"-ExecutionPolicy Bypass -File \./native/build\.ps1( |$)", line));
    }

    // A child process that fails doesn't stop a pwsh step; only its exit code says so.
    [Fact]
    public void ReleaseStopsWhenTheNativeBuildFails()
    {
        var lines = WorkflowLines();
        for (int i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"-File \./native/build\.ps1"))
            {
                Assert.Matches(@"\$LASTEXITCODE -ne 0.*\bthrow\b", lines[i + 1]);
            }
        }
    }
}
