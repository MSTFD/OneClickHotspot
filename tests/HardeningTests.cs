using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

public class HardeningTests
{
    [Fact]
    public async Task RepeatingHeadlessOnCannotDisableMeteredNetworkMonitoring()
    {
        var os = new FakeWindows();
        var clock = new FakeClock();
        var controller = new HotspotController(os, clock);
        await controller.TurnOn();
        await controller.Poll();
        Assert.Equal(LocalCommandPipe.ReplyOk,
            await controller.RunHeadlessCommand(LocalCommandPipe.CmdOn));
        int prompts = 0;
        controller.Ask = _ => { prompts++; return Task.FromResult(false); };
        os.SourceList[0].Cost = "Fixed";
        os.SourceList[0].NetworkId = "{new-metered-network}";
        os.ChangeNetwork();
        clock.Ms += 3000;
        await controller.Poll();
        clock.Ms += 30000;
        await controller.Poll();
        Assert.Equal(1, prompts);
        Assert.False(controller.Wanted);
        Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls);
    }

    [Fact]
    public async Task ARejectedPasswordChangeCannotRestartWithThePreviousPassword()
    {
        var os = new FakeWindows { KeepsAp = false };
        var controller = new HotspotController(os, new FakeClock());
        await controller.TurnOn();
        os.Calls.Clear();
        Assert.NotNull(await controller.SaveNetwork("New name", "replacement-fixture"));
        await controller.Poll();
        Assert.Equal(TetherState.Off, os.TetherNow.State);
        Assert.False(controller.Wanted);
        Assert.DoesNotContain(os.Calls, call => call.StartsWith("start "));
    }

    [Theory]
    [InlineData("Transition")]
    [InlineData("Unknown")]
    public async Task SavingRequiresAKnownHotspotState(string state)
    {
        var os = new FakeWindows();
        os.TetherNow.State = (TetherState)Enum.Parse(typeof(TetherState), state);
        var controller = new HotspotController(os, new FakeClock());
        Assert.NotNull(await controller.SaveNetwork("New name", "replacement-fixture"));
        Assert.Empty(os.Calls);
    }

    [Fact]
    public async Task AVisibilityRepairDoesNotOverwriteACredentialChangedDuringStop()
    {
        var os = new FakeWindows { StopGate = new TaskCompletionSource<bool>() };
        os.TetherNow.State = TetherState.On;
        var controller = new HotspotController(os, new FakeClock());
        var repair = controller.FixNetwork("TwoPointFourGigahertz", false);
        os.Ap.Passphrase = "externally-changed-fixture";
        os.StopGate.SetResult(true);
        Assert.NotNull(await repair);
        Assert.Equal("externally-changed-fixture", os.Ap.Passphrase);
        Assert.Equal(new[] { "stop" }, os.Calls);
    }

    [Fact]
    public async Task ARepeatedVisibilityRepairDoesNotInterruptAWorkingConnection()
    {
        var os = new FakeWindows();
        os.TetherNow.State = TetherState.On;
        os.Ap.Band = "TwoPointFourGigahertz";
        var controller = new HotspotController(os, new FakeClock());
        Assert.Null(await controller.FixNetwork("TwoPointFourGigahertz", false));
        Assert.Empty(os.Calls);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("C:relative", false)]
    [InlineData(@"\rooted", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData(@"D:\App Data", true)]
    public void NativeLibraryNeedsAFullLocalCacheRoot(string root, bool expected)
    {
        Assert.Equal(expected, LocalPath.IsLocalRoot(root));
    }

    [Fact]
    public async Task AReadOnlyRegistryDoesNotPreventAnApprovedOneTimeStart()
    {
        var os = new FakeWindows { SettingsFail = true };
        os.SourceList[0].Cost = "Fixed";
        var controller = new HotspotController(os, new FakeClock());
        int prompts = 0;
        controller.Ask = _ => Task.FromResult(++prompts == 1);
        await controller.TurnOn();
        Assert.Equal(TetherState.On, os.TetherNow.State);
        await controller.TurnOff();
        await controller.TurnOn();
        Assert.Equal(2, prompts);
        Assert.Equal(TetherState.Off, os.TetherNow.State);
    }

    [Fact]
    public async Task ProfileChangeWithoutANetworkGuidInvalidatesThePrompt()
    {
        var os = new FakeWindows();
        os.SourceList[0].NetworkId = "";
        os.SourceList[0].Cost = "Variable";
        var controller = new HotspotController(os, new FakeClock());
        controller.Ask = _ =>
        {
            os.SourceList[0].Name = "Other connection";
            return Task.FromResult(true);
        };
        await controller.TurnOn();
        Assert.Empty(os.Calls);
        Assert.Empty(os.Settings);
    }

    [Fact]
    public async Task QueuedRestartRequiresAFreshConfirmation()
    {
        var os = new FakeWindows();
        os.SourceList[0].Cost = "Variable";
        var controller = new HotspotController(os, new FakeClock());
        int prompts = 0;
        controller.Ask = async _ =>
        {
            if (++prompts == 1)
            {
                await controller.TurnOff();
                await controller.TurnOn();
            }
            return true;
        };
        await controller.TurnOn();
        Assert.Equal(2, prompts);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no")]
    [InlineData("yes ")]
    public async Task OnlyExplicitConsentCanBeReused(string stored)
    {
        var os = new FakeWindows();
        os.SourceList[0].Cost = "Fixed";
        os.Settings["metered-ok {home-lan}"] = stored;
        var controller = new HotspotController(os, new FakeClock());
        await controller.TurnOn();
        Assert.False(controller.Wanted);
        Assert.Empty(os.Calls);
    }

    [Fact]
    public async Task AnEmptyWindowsNetworkGuidIsNotAnIdentity()
    {
        var os = new FakeWindows();
        os.SourceList[0].Cost = "Variable";
        os.SourceList[0].NetworkId = Guid.Empty.ToString("B");
        int prompts = 0;
        var controller = new HotspotController(os, new FakeClock());
        controller.Ask = _ => Task.FromResult(++prompts == 1);
        await controller.TurnOn();
        await controller.TurnOff();
        await controller.TurnOn();
        Assert.Equal(2, prompts);
        Assert.Empty(os.Settings);
        Assert.False(controller.Wanted);
    }

    [Fact]
    public async Task AStaleConfirmationCannotLeaveASavedApproval()
    {
        var os = new FakeWindows();
        os.SourceList[0].Cost = "Fixed";
        var controller = new HotspotController(os, new FakeClock());
        controller.Ask = _ =>
        {
            os.SourceList[0].NetworkId = "{different}";
            return Task.FromResult(true);
        };
        await controller.TurnOn();
        Assert.Empty(os.Calls);
        Assert.Empty(os.Settings);
    }

    [Fact]
    public async Task AUserStopDuringApprovalCancelsTheSave()
    {
        var os = new FakeWindows();
        os.SourceList[0].Cost = "Fixed";
        var controller = new HotspotController(os, new FakeClock());
        controller.Ask = async _ => { await controller.TurnOff(); return true; };
        await controller.TurnOn();
        Assert.Empty(os.Settings);
        Assert.False(controller.Wanted);
        Assert.DoesNotContain(os.Calls, line => line.StartsWith("start "));
    }

    // No device id reaches the command line; one Windows reports with control
    // characters isn't passed on to it either.
    [Theory]
    [InlineData("USB\\Control\tID")]
    [InlineData("PCI\\Device\rID")]
    public void DeviceIdentifiersMustBeSafeForWindows(string id)
    {
        var os = new FakeWindows();
        os.Adapter.InstanceId = id;
        Assert.Equal(1, Admin.Execute(os, new[] { "device-restart" }));
        Assert.Equal(-1, Admin.Execute(os, new[] { "device-restart " + id }));
        Assert.Empty(os.Calls);
    }

    [Theory]
    [InlineData("aa-bB:cc-DD:eE-FF", "[MAC address]")]
    [InlineData("aabbccddeeff", "[MAC address]")]
    [InlineData("abcd.abcd.abcd", "[MAC address]")]
    [InlineData("1.1.1.1", "[IPv4 address]")]
    [InlineData("\u0661.\u0662.\u0663.\u0664", "[IPv4 address]")]
    [InlineData("::", "[IPv6 address]")]
    [InlineData("a::b%scope", "[IPv6 address]")]
    [InlineData("a:b:c:d", "[IPv6 address]")]
    public void OneAddressAtTheEndOfAnOtherwiseOrdinaryLogIsMasked(string value, string replacement)
    {
        string events = string.Concat(Enumerable.Repeat("2026-12-01 19:08:00  Status: On\r\n", 2048));
        Assert.Equal(events + replacement, Support.Redact(events + value, Array.Empty<string>(), null));
    }

    [Fact]
    public void CredentialMaskingStillAppliesToAddressFreeEvents()
    {
        string text = "2026-01-01 09:00:00  Status: Starting\r\nStatus: On\r\n(Caf\u00e9)+ (Cafe) Testing";
        string[] names = { "Test", "Status", "Status: On", "(Caf\u00e9)+", null, "" };
        Assert.Equal("2026-01-01 [password]  [network name]: Starting\r\n[network name]\r\n" +
            "[network name] (Cafe) Testing", Support.Redact(text, names, "09:00:00"));
    }

    [Theory]
    [InlineData("aaBB.ccDD.eeFF")]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData("192.168.137.12")]
    [InlineData("fe80::1234:5678%3")]
    public void SupportReportMasksCommonAddressFormats(string address)
    {
        string clean = Support.Redact("device " + address, Array.Empty<string>(), null);
        Assert.DoesNotContain(address, clean);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnIncompleteCredentialReadCannotExportLogContents(bool missingPassword)
    {
        var os = new FakeWindows();
        if (missingPassword) { os.Ap.Passphrase = ""; }
        else { os.Ap.Ssid = null; }
        CheckBundle(os, "fixture-data", zip => Assert.Null(zip.GetEntry(Support.LogName)));
    }

    [Fact]
    public void OversizedLogIsOmittedWithoutLosingDiagnostics()
    {
        CheckBundle(new FakeWindows(), new string('x', Support.LogLimit * 3), zip =>
        {
            Assert.Null(zip.GetEntry(Support.LogName));
            Assert.NotNull(zip.GetEntry("diagnostics.txt"));
        });
    }

    [Fact]
    public void UnreadableCredentialsDoNotLeakThroughDiagnosticText()
    {
        var os = new FakeWindows { Ap = null };
        CheckBundle(os, "fixture-data", zip =>
        {
            Assert.Null(zip.GetEntry(Support.LogName));
            using (var reader = new StreamReader(zip.GetEntry("diagnostics.txt").Open()))
            {
                Assert.DoesNotContain("fixture-data", reader.ReadToEnd());
            }
        });
    }

    static void CheckBundle(FakeWindows os, string text, Action<ZipArchive> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "HotspotTest-" + Guid.NewGuid().ToString("N"));
        os.LogDir = folder;
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, Support.LogName), text);
            var report = new Check { Name = "Address range", Text = "fixture-data" };
            string path = Path.Combine(folder, "export.zip");
            Support.WriteBundle(path, os, new[] { report }, Array.Empty<string>());
            using (var zip = new ZipArchive(File.OpenRead(path))) { check(zip); }
        }
        finally { Directory.Delete(folder, true); }
    }
}
