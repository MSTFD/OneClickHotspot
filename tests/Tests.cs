using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit;
using Xunit.Abstractions;

// Scriptable stand-in for Windows. Fields hold what Windows would report; Calls
// records every operation that changes something, in order.
sealed class FakeWindows : IWindows
{
    public List<SourceInfo> SourceList = new List<SourceInfo>
    {
        new SourceInfo
        {
            Id = "{eth}", Name = "Ethernet", Description = "Realtek PCIe GbE",
            IanaType = 6, Hardware = true, Internet = true, Cost = "Unrestricted",
            NetworkId = "{home-lan}"
        }
    };
    // Every interface that's up, as Windows lists them, apart from the hotspot's own.
    public List<SourceInfo> InterfaceList = new List<SourceInfo>
    {
        new SourceInfo
        {
            Id = "{eth}", Name = "Ethernet", Description = "Realtek PCIe GbE",
            Addresses = new[] { "192.168.1.20/24" }
        }
    };

    public IReadOnlyList<SourceInfo> Interfaces(string gateway) => InterfaceList;
    public string DhcpBinding;
    public bool IcsDhcp(string gateway) => gateway == DhcpBinding;
    public string InternetId = "{eth}";
    // What Windows says about its internet connection read on its own; when null, the
    // matching entry of SourceList. With neither, Windows can't read it.
    public SourceInfo InternetProfile;
    public TetherInfo TetherNow = new TetherInfo { State = TetherState.Off, MaxClients = 8 };
    public string StartStatus = "Success", StopStatus = "Success";
    // When set, Start waits for it, as Windows takes a few seconds to start.
    public TaskCompletionSource<bool> StartGate;
    public AccessPoint Ap = new AccessPoint
    {
        Ssid = "MyHotspot", Passphrase = "password123", Band = "Auto", Security = "Wpa2",
        Bands = new[] { "Auto", "TwoPointFourGigahertz", "FiveGigahertz" },
        Securities = new[] { "Wpa2" }
    };
    public List<ClientInfo> ClientList = new List<ClientInfo>();
    public bool? PowerSavingOn = false;
    public RadioInfo Radio = new RadioInfo { Allowed = true, Present = true, On = true };
    public AdapterInfo Adapter = new AdapterInfo
    {
        Name = "Realtek 8851BE Wireless LAN WiFi 6 PCI-E NIC", InstanceId = @"PCI\VEN_10EC",
        DriverVersion = "6101.19.138.100"
    };
    public string PowerManagement = "blocked";
    public Dictionary<string, ServiceInfo> Services = new Dictionary<string, ServiceInfo>
    {
        { "icssvc", new ServiceInfo { Exists = true, StartMode = "demand" } },
        { "SharedAccess", new ServiceInfo { Exists = true, StartMode = "demand" } },
        { "wlansvc", new ServiceInfo { Exists = true, StartMode = "auto", Running = true } },
        { "ipnat", new ServiceInfo { Exists = true, StartMode = "demand" } }
    };
    // WMI timing out, as while a driver resets.
    public bool WmiFails;
    public PolicyInfo Policy = new PolicyInfo();
    public string Gateway = "192.168.137.1";
    public List<string> FirewallList = new List<string>();
    public bool Dns = true, Admin = false;
    public bool AdminFails, StartupFails, ExecuteAdmin, DriverStuck;
    public string RefuseStart;
    // Null: the user declined the UAC prompt.
    public int? ElevateResult = 0;
    public Dictionary<string, string> Settings = new Dictionary<string, string>();
    public bool Startup = true;
    public List<string> Calls = new List<string>();
    public List<string> LogLines = new List<string>();
    public string LogDir;
    public TaskCompletionSource<bool> ReadGate;
    // Thrown by reads on a worker, as when Windows doesn't answer in time.
    public Exception ReadError;
    public WindowsPlatform ReadScheduler;
    public bool ClientsFail;
    // Reads run on a worker the caller stops waiting for at once, as when Windows doesn't
    // answer in time; Abandoned is that worker.
    public bool AbandonReads;
    public Task Abandoned;
    // When set, ReadAccessPoint signals Entered, then waits for Gate.
    public System.Threading.ManualResetEventSlim ApEntered, ApGate;

    public async Task<T> ReadAsync<T>(Func<T> read, int milliseconds = 30000, bool forAutoOff = false)
    {
        if (ReadScheduler != null) { return await ReadScheduler.ReadAsync(read, milliseconds, forAutoOff); }
        if (ReadError != null)
        {
            throw ReadError;
        }
        if (AbandonReads)
        {
            Abandoned = Task.Run(read);
            ApEntered?.Wait(10000);
            throw new System.TimeoutException("Reading from Windows took longer than 30 s.");
        }
        var result = read();
        if (ReadGate != null) { await ReadGate.Task; }
        return result;
    }

    public int SourcesReads, DiagnosticSourcesReads, InternetIdReads;

    // Null: Windows can't list them, as while a driver resets. Copies, as each read of
    // Windows gives new objects.
    public IReadOnlyList<SourceInfo> Sources(bool diagnostic = false)
    {
        SourcesReads++;
        if (diagnostic) { DiagnosticSourcesReads++; }
        return SourceList?.Select(Copy).ToList() ??
            throw new InvalidOperationException("The query timed out.");
    }

    static SourceInfo Copy(SourceInfo s) => (SourceInfo)typeof(object).GetMethod(
        "MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(s, null);

    public string InternetSourceId()
    {
        InternetIdReads++;
        return InternetId;
    }

    public event Action NetworkChanged;

    // The connection Windows' internet sharing shares.
    public string SharedId;
    public bool SharingFails;

    public string SharedConnectionId()
    {
        return SharingFails ? throw new InvalidOperationException("Timed out") :
            SharedId;
    }

    public void ChangeNetwork() => NetworkChanged?.Invoke();

    public SourceInfo InternetSource()
    {
        if (InternetId == null)
        {
            return null;
        }
        return InternetProfile ?? SourceList?.FirstOrDefault(s => s.Id == InternetId) ??
            throw new InvalidOperationException("The query timed out.");
    }

    public int TetherReads;

    public TetherInfo Tether()
    {
        TetherReads++;
        return TetherNow;
    }

    public async Task<TetherResult> Start(string sourceId)
    {
        Calls.Add("start " + sourceId);
        if (StartGate != null)
        {
            await StartGate.Task;
        }
        if (StartStatus == "Success")
        {
            TetherNow.State = TetherState.On;
        }
        return new TetherResult { Status = StartStatus };
    }

    // When set, Stop and Elevate wait for it.
    public TaskCompletionSource<bool> StopGate, ElevateGate;

    public async Task<TetherResult> Stop()
    {
        Calls.Add("stop");
        if (StopGate != null)
        {
            await StopGate.Task;
        }
        if (StopStatus == "Success")
        {
            TetherNow.State = TetherState.Off;
        }
        return new TetherResult { Status = StopStatus };
    }

    public int AccessPointReads;
    public AccessPointRead LastAccessPointRead;

    public AccessPoint ReadAccessPoint(AccessPointRead read = AccessPointRead.Settings)
    {
        LastAccessPointRead = read;
        System.Threading.Interlocked.Increment(ref AccessPointReads);
        if (ApGate != null)
        {
            ApEntered?.Set();
            ApGate.Wait(10000);
        }
        return new AccessPoint
        {
            Ssid = Ap.Ssid, Passphrase = Ap.Passphrase, Band = Ap.Band, Security = Ap.Security,
            Bands = Ap.Bands, Securities = Ap.Securities
        };
    }

    // False: Windows takes the settings, but doesn't keep them.
    public bool KeepsAp = true;

    public Task WriteAccessPoint(AccessPoint ap)
    {
        Calls.Add("write-ap " + ap.Ssid + " " + ap.Band + " " + ap.Security);
        if (!KeepsAp)
        {
            return Task.FromResult(0);
        }
        Ap.Ssid = ap.Ssid;
        Ap.Passphrase = ap.Passphrase;
        Ap.Band = ap.Band;
        Ap.Security = ap.Security;
        return Task.FromResult(0);
    }

    public IReadOnlyList<ClientInfo> Clients()
    {
        return ClientsFail ? throw new InvalidOperationException("The device left.") :
            ClientList;
    }

    public bool? PowerSaving()
    {
        return PowerSavingOn;
    }

    public Task SetPowerSaving(bool enabled)
    {
        Calls.Add("power-saving " + enabled);
        PowerSavingOn = enabled;
        return Task.FromResult(0);
    }

    // Reads of the radio until Wi-Fi that Windows agreed to turn on is on; -1 for never.
    public int RadioLag;
    int radioReads;

    public Task<RadioInfo> WifiRadio()
    {
        if (radioReads > 0 && --radioReads == 0)
        {
            Radio.On = true;
        }
        return Task.FromResult(Radio);
    }

    public Task<bool> TurnOnWifiRadio()
    {
        Calls.Add("radio on");
        if (Radio.Allowed && RadioLag != 0)
        {
            radioReads = RadioLag;
        }
        else
        {
            Radio.On = Radio.Allowed;
        }
        return Task.FromResult(Radio.Allowed);
    }

    public AdapterInfo WifiAdapter()
    {
        return Adapter;
    }

    // Windows' virtual Wi-Fi adapter for the hotspot; none by default.
    public AdapterInfo VirtualAdapter = new AdapterInfo();
    public bool VirtualAdapterFails;

    public AdapterInfo VirtualWifiAdapter() => VirtualAdapterFails ?
        throw new System.ComponentModel.Win32Exception(1168) : VirtualAdapter;

    public string AdapterPowerManagement(string instanceId)
    {
        return PowerManagement;
    }

    public ServiceInfo Service(string name)
    {
        if (WmiFails)
        {
            throw new InvalidOperationException("The query timed out.");
        }
        ServiceInfo info;
        return Services.TryGetValue(name, out info) ? info : new ServiceInfo();
    }

    // Windows logged that the internet sharing driver failed to unload since it started.
    public bool UnloadFailed;
    public int UnloadReads;

    public bool NatUnloadFailed()
    {
        UnloadReads++;
        return UnloadFailed;
    }

    // A start Windows refuses, as when the sharing driver won't load.
    public async Task FailStart(HotspotController hotspot)
    {
        StartStatus = "Unknown";
        await hotspot.TurnOn();
        StartStatus = "Success";
        Calls.Clear();
    }

    public bool FastStartupOn = true;

    public bool FastStartup() => FastStartupOn;

    public PolicyInfo Policies()
    {
        return Policy;
    }

    public string IcsGateway()
    {
        return Gateway;
    }

    public bool FirewallsFail, BlockAllInbound;
    public int FirewallReads;

    public IReadOnlyList<string> Firewalls()
    {
        FirewallReads++;
        return FirewallsFail ? throw new InvalidOperationException("The query timed out.") :
            FirewallList;
    }

    public bool FirewallBlocksAllInbound()
    {
        FirewallReads++;
        return BlockAllInbound;
    }

    // When set, what the DNS probe finds; otherwise Dns says whether it answers.
    public DnsProbeResult? DnsResult;
    public int DnsReads;

    public DnsProbeResult DnsProbe(string gateway)
    {
        DnsReads++;
        return DnsResult ?? (Dns ? DnsProbeResult.Answered : DnsProbeResult.Blocked);
    }

    // A VPN's routes, as NativeCore.VpnRoutes reports them.
    public int Routes;
    public bool RoutesFail;

    public int VpnRoutes(string gateway) => RoutesFail ?
        throw new System.ComponentModel.Win32Exception(1168) : Routes;

    public bool IsAdmin()
    {
        return Admin;
    }

    public string ReadSetting(string name) =>
        Settings.TryGetValue(name, out var value) ? value : null;

    public bool SettingsFail;

    public void WriteSetting(string name, string value)
    {
        if (SettingsFail)
        {
            throw new UnauthorizedAccessException("Access to the registry key is denied.");
        }
        if (value == null)
        {
            Settings.Remove(name);
        }
        else
        {
            Settings[name] = value;
        }
    }

    public void Log(string text) => LogLines.Add(text);

    public string LogFolder() => LogDir;

    public bool OpenFails;
    public Exception OpenError;

    public void Open(string target)
    {
        if (OpenFails)
        {
            throw new System.ComponentModel.Win32Exception(2);
        }
        if (OpenError != null)
        {
            throw OpenError;
        }
        Calls.Add("open " + target);
    }

    public void RestartPc()
    {
        Calls.Add("restart-pc");
    }

    public bool StartsAtSignIn() => Startup;

    public void SetStartup(bool on)
    {
        if (StartupFails)
        {
            throw new UnauthorizedAccessException("Access to the registry key is denied.");
        }
        Calls.Add("startup " + on);
        Startup = on;
    }

    public async Task<int?> Elevate(IList<string> ops)
    {
        Calls.Add("elevate " + string.Join("; ", ops));
        if (ElevateGate != null)
        {
            await ElevateGate.Task;
        }
        return ExecuteAdmin ? global::Admin.Execute(this, ops) : ElevateResult;
    }

    void Privileged(string call)
    {
        if (AdminFails)
        {
            throw new InvalidOperationException("Access is denied.");
        }
        Calls.Add(call);
    }

    public void SetServiceStartMode(string name, string mode)
    {
        Privileged("start-mode " + name + " " + mode);
        Services[name].StartMode = mode;
    }

    public void StopService(string name)
    {
        Privileged("stop-service " + name);
        Services[name].Running = false;
        if (name == "icssvc") { TetherNow.State = TetherState.Off; }
    }

    public void StartService(string name)
    {
        Privileged("start-service " + name);
        if (name == RefuseStart) { throw new InvalidOperationException("Start failed."); }
        if (name == "ipnat" && DriverStuck) { return; }
        Services[name].ExitCode = 0;
        Services[name].Running = true;
    }

    public void SetAdapterPower(string instanceId, bool allowed)
    {
        Privileged("adapter-power " + allowed);
        PowerManagement = allowed ? "allowed" : "blocked";
    }

    // Windows needs a restart to finish a device change (3010).
    public bool DeviceNeedsReboot;

    public bool RestartDevice(string instanceId) => ChangeDevice("restart-", instanceId);

    public bool EnableDevice(string instanceId) => ChangeDevice("enable-", instanceId);

    bool ChangeDevice(string verb, string instanceId)
    {
        bool hosted = VirtualAdapter.InstanceId.Length > 0 &&
            instanceId == VirtualAdapter.InstanceId;
        Privileged(verb + (hosted ? "virtual-device" : "device"));
        (hosted ? VirtualAdapter : Adapter).Problem = 0;
        return DeviceNeedsReboot;
    }
}

sealed class FakeClock : IClock
{
    public long Ms { get; set; }
    // The wall clock runs with Ms, ahead by this much after a sleep nothing reported.
    public long UtcAhead;
    public long UtcMs => Ms + UtcAhead;
    // Runs after each delay, for what happens meanwhile.
    public Action Tick;

    public Task Delay(int milliseconds)
    {
        Ms += milliseconds;
        Tick?.Invoke();
        return Task.CompletedTask;
    }
}

public class ControllerTests
{
    readonly FakeWindows os = new FakeWindows();
    readonly FakeClock clock = new FakeClock();
    readonly HotspotController hotspot;

    public ControllerTests()
    {
        hotspot = new HotspotController(os, clock);
    }

    // Lets time pass, polling every 3 s like the app.
    async Task Run(int seconds)
    {
        for (int i = 0; i < seconds / 3; i++)
        {
            clock.Ms += 3000;
            await hotspot.Poll();
        }
    }

    int Starts => os.Calls.Count(c => c.StartsWith("start"));

    const long HalfHour = 30 * 60_000L;
    const string AutoOffEvent = "Auto-off: turned the hotspot off.";

    [Theory]
    [InlineData(0, null)]
    [InlineData(30, "30")]
    [InlineData(60, "60")]
    [InlineData(120, "120")]
    [InlineData(240, "240")]
    [InlineData(-30, null)]
    [InlineData(1, null)]
    [InlineData(90, null)]
    [InlineData(int.MaxValue, null)]
    public void AutoOffPersistsOnlySupportedDurations(int minutes, string stored)
    {
        Assert.Equal(0, hotspot.AutoOffMinutes);
        hotspot.SetAutoOffMinutes(60);
        hotspot.SetAutoOffMinutes(minutes);
        Assert.Equal(stored, os.ReadSetting("autoOff"));
        Assert.Equal(stored == null ? 0 : minutes, hotspot.AutoOffMinutes);
        Assert.Equal(hotspot.AutoOffMinutes, new HotspotController(os, clock).AutoOffMinutes);
        Assert.Null(hotspot.AutoOffAt);
        Assert.Empty(os.Calls);
    }

    [Fact]
    public async Task InvalidSavedDurationsAreIgnoredAndDeniedWritesApplyForThisSessionOnly()
    {
        foreach (string value in new[] { "030", "30 ", "+30", "60.0", "15", "99999999999" })
        {
            os.Settings["autoOff"] = value;
            Assert.Equal(0, new HotspotController(os, clock).AutoOffMinutes);
        }
        os.Settings.Clear();
        os.SettingsFail = true;
        await hotspot.TurnOn();
        hotspot.SetAutoOffMinutes(30);
        Assert.Equal(HalfHour, hotspot.AutoOffRemainingMs);
        Assert.Contains("until the app closes", hotspot.Message);
        Assert.Empty(os.Settings);
        hotspot.SetAutoOffMinutes(0);
        Assert.Null(hotspot.AutoOffAt);
        Assert.True(hotspot.Wanted);
    }

    [Fact]
    public async Task AutoOffStartsWhenAnExistingHotspotIsFoundAndClearsOnExternalStop()
    {
        hotspot.SetAutoOffMinutes(30);
        clock.Ms = 42_000;
        os.TetherNow.State = TetherState.On;
        await hotspot.Poll();
        Assert.Equal(HalfHour, hotspot.AutoOffRemainingMs);
        Assert.False(hotspot.Wanted);
        clock.Ms += 1_000;
        os.TetherNow.State = TetherState.Off;
        await hotspot.Poll();
        Assert.Null(hotspot.AutoOffAt);
        Assert.Equal(0, hotspot.AutoOffRemainingMs);
        Assert.Empty(os.Calls);
        await hotspot.TurnOn();
        Assert.Equal(HalfHour, hotspot.AutoOffRemainingMs);
        await hotspot.TurnOff();
        Assert.Null(hotspot.AutoOffAt);
        Assert.Equal("30", os.Settings["autoOff"]);
    }

    [Fact]
    public async Task EachAutoOffStepCountsTheLargerForwardClockDelta()
    {
        var origin = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc);
        clock.UtcAhead = origin.Ticks / TimeSpan.TicksPerMillisecond;
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        Assert.Equal(origin.AddMinutes(30), hotspot.AutoOffAt);
        await hotspot.Poll();
        hotspot.Suspending();
        clock.Ms += 2_000;
        clock.UtcAhead += 598_000;
        hotspot.Resumed();
        Assert.Equal(1_200_000, hotspot.AutoOffRemainingMs);
        Assert.Equal(origin.AddMinutes(30), hotspot.AutoOffAt);
        clock.Ms += 60_000;
        clock.UtcAhead -= 180_000;
        await hotspot.Poll();
        Assert.Equal(1_140_000, hotspot.AutoOffRemainingMs);
        Assert.Equal(origin.AddMinutes(27), hotspot.AutoOffAt);
        clock.Ms += 1_000;
        clock.UtcAhead += 2_000;
        await hotspot.Poll();
        Assert.Equal(1_137_000, hotspot.AutoOffRemainingMs);
        Assert.Equal(origin.AddMinutes(27), hotspot.AutoOffAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SleepingThroughExpiryCancelsRecoveryBeforeTheFirstWakePoll(bool stillOn)
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        await hotspot.Poll();
        hotspot.Suspending();
        if (!stillOn) { os.TetherNow.State = TetherState.Off; }
        clock.UtcAhead += HalfHour + 1;
        hotspot.Resumed();
        Assert.False(hotspot.Wanted);
        Assert.Null(hotspot.AutoOffAt);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        await hotspot.Poll();
        Assert.Equal(TetherState.Off, os.TetherNow.State);
        os.ChangeNetwork();
        await Run(66);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.Equal(stillOn ? new[] { "start {eth}", "stop" } : new[] { "start {eth}" }, os.Calls);
        Assert.Single(os.LogLines, line => line == AutoOffEvent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiryAtThePollBoundaryBeatsIdleRecoveryAndSwitchesToFastPolling(bool idle)
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        await hotspot.Poll();
        clock.Ms = HalfHour - 20_001;
        await hotspot.Poll();
        Assert.True(hotspot.Steady);
        clock.Ms++;
        Assert.False(hotspot.Steady);
        clock.Ms = HalfHour - 1;
        await hotspot.Poll();
        Assert.False(hotspot.Steady);
        Assert.True(hotspot.Wanted);
        if (idle)
        {
            os.PowerSavingOn = true;
            os.TetherNow.State = TetherState.Off;
        }
        clock.Ms++;
        await hotspot.Poll();
        Assert.False(hotspot.Wanted);
        Assert.Null(hotspot.AutoOffAt);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        await Run(66);
        Assert.Equal(idle ? new[] { "start {eth}" } : new[] { "start {eth}", "stop" }, os.Calls);
        Assert.Single(os.LogLines, line => line == AutoOffEvent);
    }

    [Fact]
    public async Task SourceChangesAndNetworkSavesKeepTheDeadlineAndWarnOnlyOnce()
    {
        AddWifi();
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        var deadline = hotspot.AutoOffAt;
        clock.Ms = 60_000;
        Assert.Null(await hotspot.ChooseSource("{wifi}")); // Cycle
        Assert.Equal(deadline, hotspot.AutoOffAt);
        clock.Ms += 60_000;
        os.SourceList[1].Internet = false;
        await hotspot.Poll(); // Follow the fallback to Ethernet.
        Assert.Equal(deadline, hotspot.AutoOffAt);
        Assert.Equal(new[] { "start {eth}", "stop", "start {wifi}", "stop", "start {eth}" },
            os.Calls);
        const string warning = "Auto-off will turn the hotspot off in 5 minutes.";
        clock.Ms = HalfHour - 300_001;
        await hotspot.Poll();
        Assert.NotEqual(warning, hotspot.Message);
        clock.Ms++;
        await hotspot.Poll();
        Assert.Equal(warning, hotspot.Message);
        clock.Ms++;
        Assert.Null(await hotspot.SaveNetwork("Changed", "new-password"));
        Assert.Equal(3, os.Calls.Count(c => c == "stop"));
        Assert.Equal(4, Starts);
        Assert.Equal(deadline, hotspot.AutoOffAt);
        Assert.Equal(299_999, hotspot.AutoOffRemainingMs);
        Assert.Equal("Saved the hotspot settings.", hotspot.Message);
        await Run(30);
        Assert.Equal("Saved the hotspot settings.", hotspot.Message);
        Assert.Equal(deadline, hotspot.AutoOffAt);
    }

    [Fact]
    public async Task ExpiryWhileStoppingForACyclePreventsTheRestart()
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        os.StopGate = new TaskCompletionSource<bool>();
        var changing = hotspot.ChooseSource("{eth}");
        Assert.False(changing.IsCompleted);
        clock.Ms = HalfHour;
        os.StopGate.SetResult(true);
        await changing;
        await hotspot.Poll();
        Assert.False(hotspot.Wanted);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls);
        Assert.Single(os.LogLines, line => line == AutoOffEvent);
    }

    [Fact]
    public async Task RecoveryWaitingForInternetDoesNotRestartAfterTheDeadline()
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        await hotspot.Poll();
        clock.Ms = HalfHour - 1_000;
        os.TetherNow.State = TetherState.Off;
        os.SourceList[0].Internet = false;
        clock.Tick = () => os.SourceList[0].Internet = true;
        await hotspot.Poll();
        Assert.True(clock.Ms >= HalfHour);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        Assert.False(hotspot.Wanted);
        Assert.Equal(TetherState.Off, os.TetherNow.State);
    }

    [Fact]
    public async Task ExpiredAutoOffHasAReadSlotEvenWhenBackgroundWorkHasStalled()
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        hotspot.Suspending();
        clock.UtcAhead += HalfHour + 1;
        hotspot.Resumed();
        var scheduler = os.ReadScheduler = new WindowsPlatform();
        using var release = new System.Threading.ManualResetEventSlim();
        var work = Enumerable.Range(0, 8).Select(_ =>
            scheduler.ReadAsync(() => release.Wait(20000))).ToArray();
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => scheduler.ReadAsync(() => 1));
            await hotspot.Poll();
            Assert.Equal(TetherState.Off, os.TetherNow.State);
            Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls);
            Assert.Single(os.LogLines, line => line == AutoOffEvent);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(work);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownAfterAutoOffCanNeverBePresentedAsConfirmedOff(bool resume)
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        if (resume) { hotspot.Suspending(); }
        clock.Ms += HalfHour + 1;
        if (resume) { hotspot.Resumed(); }
        os.ReadError = new TimeoutException();
        await Run(90);
        Assert.Equal(TetherState.On, os.TetherNow.State);
        Assert.Equal(HotspotStatus.Checking, hotspot.Status);
        Assert.False(hotspot.Steady);
        Assert.DoesNotContain(AutoOffEvent, os.LogLines);
        os.ReadError = null;
        await hotspot.Poll();
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.Equal(TetherState.Off, os.TetherNow.State);
        Assert.Single(os.LogLines, line => line == AutoOffEvent);
    }

    [Fact]
    public async Task AFailedAutoOffDoesNotLogSuccessOrGiveTheRadioAnotherHalfHour()
    {
        hotspot.SetAutoOffMinutes(30);
        await hotspot.TurnOn();
        clock.Ms = HalfHour;
        os.StopStatus = "OperationInProgress";
        await hotspot.Poll();
        Assert.False(hotspot.Wanted);
        Assert.Equal(TetherState.On, os.TetherNow.State);
        bool loggedSuccess = os.LogLines.Contains(AutoOffEvent);
        os.StopStatus = "Success";
        await hotspot.Poll();
        Assert.False(loggedSuccess, "Logged a successful auto-off while the radio was still on.");
        Assert.Equal(TetherState.Off, os.TetherNow.State);
        Assert.Single(os.LogLines, line => line == AutoOffEvent);
    }

    [Fact]
    public async Task HeadlessOnOffAndToggleActOnTheActualHotspot()
    {
        async Task Command(byte command, bool on)
        {
            Assert.Equal(LocalCommandPipe.ReplyOk, await hotspot.RunHeadlessCommand(command));
            Assert.Equal(on, hotspot.Wanted);
            Assert.Equal(on ? HotspotStatus.On : HotspotStatus.Off, hotspot.Status);
            Assert.Equal(on ? TetherState.On : TetherState.Off, os.TetherNow.State);
        }
        await Command(LocalCommandPipe.CmdOn, true);
        await Command(LocalCommandPipe.CmdOff, false);
        await Command(LocalCommandPipe.CmdToggle, true);
        await Command(LocalCommandPipe.CmdToggle, false);
        os.TetherNow.State = TetherState.On; // Started elsewhere, before the next poll.
        await Command(LocalCommandPipe.CmdToggle, false);
        Assert.Equal(new[] { "start {eth}", "stop", "start {eth}", "stop", "stop" }, os.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeadlessStartsNeverPromptOrWaitForInternet(bool interactive)
    {
        int prompts = 0;
        var ask = hotspot.Ask = _ => { prompts++; return Task.FromResult(true); };
        hotspot.Interactive = interactive;
        os.SourceList[0].Cost = "Fixed";
        Assert.Equal(LocalCommandPipe.ReplyMetered,
            await hotspot.RunHeadlessCommand(LocalCommandPipe.CmdOn));
        Assert.True(hotspot.MeteredBlocked);
        Assert.False(hotspot.Wanted);
        Assert.Empty(os.Settings);
        os.SourceList.Clear();
        os.InternetId = null;
        Assert.Equal(LocalCommandPipe.ReplyFailed,
            await hotspot.RunHeadlessCommand(LocalCommandPipe.CmdToggle));
        Assert.False(hotspot.MeteredBlocked);
        Assert.False(hotspot.Wanted);
        Assert.Empty(os.Calls);
        Assert.Equal(0, clock.Ms);
        Assert.Equal(0, prompts);
        Assert.Same(ask, hotspot.Ask);
        Assert.Equal(interactive, hotspot.Interactive);
    }

    [Fact]
    public async Task AHeadlessCommandCannotQueueBehindABusyStart()
    {
        Assert.Equal(LocalCommandPipe.ReplyFailed, await hotspot.RunHeadlessCommand(0xff));
        Assert.Empty(os.Calls);
        os.StartGate = new TaskCompletionSource<bool>();
        var start = hotspot.TurnOn();
        Assert.True(hotspot.Busy);
        Assert.Equal(LocalCommandPipe.ReplyBusy,
            await hotspot.RunHeadlessCommand(LocalCommandPipe.CmdOff));
        os.StartGate.SetResult(true);
        await start;
        Assert.True(hotspot.Wanted);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    [Fact]
    public async Task TurnOnStartsTheHotspot()
    {
        await hotspot.TurnOn();
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task AWindowsCallThatTakesTooLongIsCanceled()
    {
        var never = new TaskCompletionSource<int>();
        bool canceled = false;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => Wait.Within(token =>
        {
            token.Register(() => canceled = true);
            return never.Task;
        }, 10, "Starting the hotspot"));
        Assert.True(canceled);
        Assert.StartsWith("Starting the hotspot took longer than", error.Message);
        Assert.Equal(5, await Wait.Within(token => Task.FromResult(5), 1000, "Reading"));
    }

    // Windows timed out starting the hotspot, then turned it on anyway.
    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(true, 0, false)]
    [InlineData(true, 180, true)]
    public async Task AStartThatComesThroughLateIsKeptOnlyIfStillWanted(bool turnedOff,
        int seconds, bool on)
    {
        os.StartStatus = "Timeout";
        await hotspot.TurnOn();
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        if (turnedOff)
        {
            await hotspot.TurnOff();
        }
        clock.Ms += seconds * 1000;
        os.TetherNow.State = TetherState.On;
        await Run(3);
        Assert.Equal(on, os.TetherNow.State == TetherState.On);
        Assert.Equal(on && !turnedOff, hotspot.Wanted);
        Assert.Equal(on ? HotspotStatus.On : HotspotStatus.Off, hotspot.Status);
    }

    // While networks come back at sign-in or after sleep, each retry picks again.
    [Fact]
    public async Task RetryChecksForMeteredDataEvenOnTheSameAdapter()
    {
        os.StartStatus = "NetworkLimitedConnectivity";
        clock.Tick = () =>
        {
            os.SourceList[0].Cost = "Variable";
            os.SourceList[0].NetworkId = "{mobile}";
            os.StartStatus = "Success";
        };
        hotspot.Ask = _ => Task.FromResult(false);
        await hotspot.TurnOn();
        Assert.Equal(1, Starts);
        Assert.False(hotspot.Wanted);
    }

    [Fact]
    public async Task ChangedNetworkDuringConsentCannotStart()
    {
        os.SourceList[0].Cost = "Fixed";
        hotspot.Ask = _ =>
        {
            os.SourceList[0].NetworkId = "{another}";
            return Task.FromResult(true);
        };
        await hotspot.TurnOn();
        Assert.Equal(0, Starts);
        Assert.False(hotspot.Wanted);
    }

    [Fact]
    public async Task ARetriedStartSharesTheConnectionThatHasInternetNow()
    {
        AddWifi();
        os.StartStatus = "NetworkLimitedConnectivity";
        clock.Tick = () =>
        {
            os.StartStatus = "Success";
            os.SourceList[0].Internet = false;
            os.InternetId = "{wifi}";
        };
        await hotspot.TurnOn();
        Assert.Equal(new[] { "start {eth}", "start {wifi}" }, os.Calls);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    // No internet came within 2 minutes. At sign-in, the hotspot still turns on when it
    // comes; after the user's own click, or once they turned it off, it doesn't.
    [Theory]
    [InlineData("sign-in", true)]
    [InlineData("click", false)]
    [InlineData("sign-in, then off", false)]
    public async Task AtSignInAConnectionThatComesLateStillTurnsTheHotspotOn(string how,
        bool on)
    {
        os.SourceList[0].Internet = false;
        os.InternetId = null;
        await (how == "click" ? hotspot.TurnOn() : hotspot.TurnOnAtSignIn());
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        Assert.Equal(how != "click", hotspot.Message.Contains("turns on when"));
        if (how.EndsWith("off"))
        {
            await hotspot.TurnOff();
        }
        clock.Tick = null;
        await Run(60);
        os.SourceList[0].Internet = true;
        os.InternetId = "{eth}";
        os.ChangeNetwork();
        await Run(6);
        Assert.Equal(on, os.Calls.Contains("start {eth}"));
        Assert.Equal(on ? HotspotStatus.On : how == "click" ? HotspotStatus.Error :
            HotspotStatus.Off, hotspot.Status);
    }

    // Windows turned it off and the internet was gone for over 2 minutes.
    [Fact]
    public async Task AHotspotWindowsTurnedOffComesBackWithTheInternet()
    {
        await hotspot.TurnOn();
        os.SourceList[0].Internet = false;
        os.InternetId = null;
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.False(hotspot.Wanted);
        os.SourceList[0].Internet = true;
        os.InternetId = "{eth}";
        await Run(33);
        Assert.Equal(new[] { "start {eth}", "start {eth}" }, os.Calls);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task TurnOnSwitchesWifiOnFirst()
    {
        os.Radio.On = false;
        await hotspot.TurnOn();
        Assert.Equal(new[] { "radio on", "start {eth}" }, os.Calls);
    }

    [Fact]
    public async Task TurnOnWaitsForWifiToComeOnBeforeStarting()
    {
        os.Radio.On = false;
        os.RadioLag = 3;
        os.StartGate = new TaskCompletionSource<bool>();
        var turningOn = hotspot.TurnOn();
        Assert.True(os.Radio.On);
        Assert.InRange(clock.Ms, 1, 5000);
        os.StartGate.SetResult(true);
        await turningOn;
        Assert.Equal(new[] { "radio on", "start {eth}" }, os.Calls);
    }

    [Fact]
    public async Task TurnOffDuringAStartStopsRightAfterIt()
    {
        os.StartGate = new TaskCompletionSource<bool>();
        var turningOn = hotspot.TurnOn();
        Assert.Equal(HotspotStatus.Starting, hotspot.Status);
        await hotspot.TurnOff();
        Assert.Equal(HotspotStatus.Stopping, hotspot.Status);
        os.StartGate.SetResult(true);
        await turningOn;
        Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
    }

    [Fact]
    public async Task AFailedStartStopsRetryingAndSaysWhy()
    {
        os.StartStatus = "WiFiDeviceOff";
        await hotspot.TurnOn();
        await Run(60);
        Assert.Equal(4, Starts);
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        Assert.Contains("Wi-Fi is off", hotspot.Message);
        Assert.False(hotspot.Wanted);
    }

    void Disconnect()
    {
        os.InternetId = null;
        os.SourceList[0].Internet = false;
    }

    [Fact]
    public async Task ConnectionWaitHasASecondBoundIfTheClockStops()
    {
        Disconnect();
        int delays = 0;
        clock.Tick = () =>
        {
            clock.Ms = 0;
            Assert.True(++delays <= 60);
        };
        await hotspot.TurnOn();
        Assert.Equal(60, delays);
        Assert.Equal(0, Starts);
        Assert.Equal(0, hotspot.WaitSeconds);
        Assert.False(hotspot.Wanted);
    }

    [Fact]
    public async Task TurningOnWaitsForAnInternetConnection()
    {
        Disconnect();
        // What the window and tray would show.
        var shown = new List<string>();
        hotspot.Changed += () => shown.Add(hotspot.Status + " " + hotspot.WaitSeconds);
        clock.Tick = () =>
        {
            if (clock.Ms == 30000)
            {
                os.InternetId = "{eth}";
                os.SourceList[0].Internet = true;
            }
        };
        await hotspot.TurnOn();
        Assert.Equal(Enumerable.Range(0, 15).Select(i => "Starting " + (120 - 2 * i)),
            shown.Where(s => !s.EndsWith(" 0")));
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        Assert.Equal(0, hotspot.WaitSeconds);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Theory]
    [InlineData(true, "Ethernet (Realtek PCIe GbE) is connected but has no internet")]
    // A virtual adapter, always connected, isn't named.
    [InlineData(false, "This PC isn't connected to the internet")]
    public async Task AfterTwoMinutesWithoutInternetItSaysWhy(bool hardware, string text)
    {
        Disconnect();
        os.SourceList[0].Hardware = hardware;
        await hotspot.TurnOn();
        Assert.Equal(120000, clock.Ms);
        Assert.Equal(0, Starts);
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        Assert.Contains(text, hotspot.Message);
        Assert.False(hotspot.Wanted);
    }

    [Fact]
    public async Task TurningOffEndsTheWait()
    {
        Disconnect();
        Task turningOff = null;
        clock.Tick = () =>
        {
            if (clock.Ms == 10000)
            {
                turningOff = hotspot.TurnOff();
            }
        };
        await hotspot.TurnOn();
        await turningOff;
        Assert.Equal(10000, clock.Ms);
        Assert.Equal(0, Starts);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.Equal("", hotspot.Message);
    }

    [Theory]
    // Windows' internet connection, when it's a physical adapter.
    [InlineData("{eth}", null, "", "{eth}")]
    // A physical adapter rather than the VPN Windows uses for internet.
    [InlineData("{vpn}", null, "", "{wifi}")]
    // The user's choice, even a VPN.
    [InlineData("{eth}", "{vpn}", "", "{vpn}")]
    // Not a choice without internet.
    [InlineData("{eth}", "{lan}", "", "{eth}")]
    // The VPN when nothing else has internet.
    [InlineData("{vpn}", null, "{wifi} {eth}", "{vpn}")]
    [InlineData(null, null, "{wifi} {eth} {vpn}", null)]
    public void TheConnectionSharedIsPhysicalUnlessChosen(string internet, string chosen,
        string offline, string shared)
    {
        var sources = new[] { "{wifi}", "{eth}", "{vpn}", "{lan}" }.Select(id => new SourceInfo
        {
            Id = id,
            Hardware = id != "{vpn}",
            Internet = id != "{lan}" && !offline.Contains(id)
        });
        Assert.Equal(shared, HotspotController.Pick(sources.ToList(), internet, chosen)?.Id);
    }

    void AddWifi()
    {
        os.SourceList.Add(new SourceInfo
        {
            Id = "{wifi}", Name = "Home", IanaType = 71, Hardware = true, Internet = true,
            Cost = "Unrestricted", NetworkId = "{home-wifi}"
        });
    }

    [Fact]
    public async Task TheChosenConnectionIsShared()
    {
        AddWifi();
        os.Settings["source"] = "{wifi}";
        await hotspot.TurnOn();
        Assert.Equal(new[] { "start {wifi}" }, os.Calls);
    }

    [Fact]
    public async Task WhenWindowsCantListConnectionsItsInternetOneIsShared()
    {
        os.InternetProfile = os.SourceList[0];
        os.SourceList = null;
        await hotspot.TurnOn();
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    // Read on its own, the internet connection's cost still needs the user's yes.
    [Fact]
    public async Task WhenWindowsCantListConnectionsAMeteredInternetOneStillNeedsAYes()
    {
        os.InternetProfile = os.SourceList[0];
        os.InternetProfile.Cost = "Fixed";
        os.SourceList = null;
        var asked = new List<string>();
        hotspot.Ask = question => { asked.Add(question); return Task.FromResult(false); };
        await hotspot.TurnOn();
        Assert.Contains("set as metered", Assert.Single(asked));
        Assert.Equal(0, Starts);
    }

    // Neither the list nor the internet connection alone can be read: wait and retry.
    [Fact]
    public async Task WhenWindowsCantSayWhatItWouldShareItRetriesInsteadOfStarting()
    {
        os.SourceList = null;
        clock.Tick = () =>
        {
            if (clock.Ms == 20000)
            {
                os.SourceList = new FakeWindows().SourceList;
            }
        };
        await hotspot.TurnOn();
        Assert.Equal(20000, clock.Ms);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    [Fact]
    public async Task ACostWindowsDoesntKnowNeedsAYes()
    {
        os.SourceList[0].Cost = "Unknown";
        string question = null;
        hotspot.Ask = q => { question = q; return Task.FromResult(true); };
        await hotspot.TurnOn();
        Assert.StartsWith("Windows doesn't say whether Ethernet (Realtek PCIe GbE) is metered",
            question);
        Assert.Equal(1, Starts);
    }

    // Wi-Fi networks share their adapter's id, so a yes is for the network only.
    [Fact]
    public async Task AYesForOneMeteredNetworkDoesntCoverAnotherOnTheSameAdapter()
    {
        os.SourceList[0].Cost = "Fixed";
        int asked = 0;
        hotspot.Ask = _ => { asked++; return Task.FromResult(true); };
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        os.SourceList[0].NetworkId = "{cafe}";
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        await hotspot.TurnOn();
        Assert.Equal(2, asked);
        Assert.Equal(3, Starts);
        Assert.Equal(new[] { "metered-ok {cafe}", "metered-ok {home-lan}" },
            os.Settings.Keys.OrderBy(k => k));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    // A network Windows can't identify.
    [InlineData(false, false)]
    public async Task AYesIsAskedAgainEachTimeWhenRoamingOverTheLimitOrUnidentified(
        bool roaming, bool overLimit)
    {
        os.SourceList[0].Cost = "Variable";
        os.SourceList[0].Roaming = roaming;
        os.SourceList[0].OverDataLimit = overLimit;
        if (!roaming && !overLimit)
        {
            os.SourceList[0].NetworkId = "";
        }
        int asked = 0;
        hotspot.Ask = _ => { asked++; return Task.FromResult(true); };
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        await hotspot.TurnOn();
        Assert.Equal(2, asked);
        Assert.Empty(os.Settings);
    }

    [Fact]
    public async Task AnEarlierYesDoesntCoverGoingOverTheLimit()
    {
        os.SourceList[0].Cost = "Fixed";
        int asked = 0;
        hotspot.Ask = _ => { asked++; return Task.FromResult(true); };
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        os.SourceList[0].OverDataLimit = true;
        await hotspot.TurnOn();
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task ChoosingAConnectionMovesARunningHotspotOntoIt()
    {
        AddWifi();
        await hotspot.TurnOn();
        Assert.Null(await hotspot.ChooseSource("{wifi}"));
        Assert.Equal(new[] { "start {eth}", "stop", "start {wifi}" }, os.Calls);
        Assert.Equal("{wifi}", os.Settings["source"]);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task ChoosingWhileOffOnlyRemembers()
    {
        await hotspot.ChooseSource("{wifi}");
        Assert.Equal("{wifi}", os.Settings["source"]);
        await hotspot.ChooseSource(null);
        Assert.Empty(os.Settings);
        Assert.Empty(os.Calls);
    }

    [Fact]
    public async Task ChoosingWhileTurningOnAsksToWait()
    {
        os.StartGate = new TaskCompletionSource<bool>();
        var turningOn = hotspot.TurnOn();
        Assert.StartsWith("Wait until", await hotspot.ChooseSource("{wifi}"));
        os.StartGate.SetResult(true);
        await turningOn;
        Assert.Empty(os.Settings);
    }

    // Turned off while a switch to another connection is stopping it.
    [Fact]
    public async Task TurningOffDuringASwitchKeepsTheHotspotOff()
    {
        AddWifi();
        await hotspot.TurnOn();
        os.StopGate = new TaskCompletionSource<bool>();
        var choosing = hotspot.ChooseSource("{wifi}");
        await hotspot.TurnOff();
        os.StopGate.SetResult(true);
        Assert.Null(await choosing);
        Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls.Distinct());
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.False(hotspot.Wanted);
    }

    [Fact]
    public async Task TurningOffWhileSavingKeepsTheHotspotOff()
    {
        await hotspot.TurnOn();
        os.StopGate = new TaskCompletionSource<bool>();
        var saving = hotspot.SaveNetwork("Cafe", "new password");
        await hotspot.TurnOff();
        os.StopGate.SetResult(true);
        Assert.Null(await saving);
        Assert.Equal("start {eth}", Assert.Single(os.Calls, c => c.StartsWith("start ")));
        Assert.Contains("write-ap Cafe Auto Wpa2", os.Calls);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
    }

    [Theory]
    [InlineData("OperationInProgress", "Success", "Windows didn't confirm")]
    [InlineData("Success", "WiFiDeviceOff", "The hotspot didn't turn on")]
    public async Task ASwitchThatFailsSaysWhy(string stop, string start, string text)
    {
        await hotspot.TurnOn();
        os.StopStatus = stop;
        os.StartStatus = start;
        Assert.StartsWith(text, await hotspot.ChooseSource("{eth}"));
    }

    [Fact]
    public async Task SharingMeteredDataNeedsAYesOnceAndAgainWhenRoaming()
    {
        os.SourceList[0].Cellular = true;
        var asked = new List<string>();
        hotspot.Ask = question =>
        {
            asked.Add(question);
            return Task.FromResult(true);
        };
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        os.SourceList[0].Roaming = true;
        await hotspot.TurnOn();
        Assert.Equal(3, Starts);
        Assert.Equal(2, asked.Count);
        Assert.Equal("Ethernet (Realtek PCIe GbE) is a cellular connection, so devices on " +
            "the hotspot use your data allowance. Turn on the hotspot anyway?", asked[0]);
        Assert.Contains("You're roaming", asked[1]);
    }

    [Theory]
    [InlineData(true)]
    // Nothing set up to ask the user.
    [InlineData(false)]
    public async Task WithoutAYesMeteredDataIsntShared(bool canAsk)
    {
        os.SourceList[0].Cost = "Fixed";
        if (canAsk)
        {
            hotspot.Ask = question => Task.FromResult(false);
        }
        await hotspot.TurnOn();
        Assert.Equal(0, Starts);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.Contains("stayed off", hotspot.Message);
        Assert.Empty(os.Settings);
    }

    [Fact]
    public async Task ADropIsTurnedBackOn()
    {
        await hotspot.TurnOn();
        await Run(6);
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.Equal(2, Starts);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
        Assert.Contains("turned it back on", hotspot.Message);
    }

    [Fact]
    public async Task ThreeDropsInAMinuteStopTrying()
    {
        await hotspot.TurnOn();
        for (int i = 0; i < 3; i++)
        {
            await Run(6);
            os.TetherNow.State = TetherState.Off;
        }
        await Run(30);
        Assert.Equal(3, Starts);
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        Assert.Contains("3 times in a minute", hotspot.Message);
    }

    [Fact]
    public async Task TurningOffAndOnForgivesEarlierDrops()
    {
        await hotspot.TurnOn();
        for (int i = 0; i < 2; i++)
        {
            await Run(6);
            os.TetherNow.State = TetherState.Off;
        }
        await Run(6);
        await hotspot.TurnOff();
        await hotspot.TurnOn();
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.Equal(5, Starts);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task DropsMinutesApartKeepBeingTurnedBackOn()
    {
        await hotspot.TurnOn();
        for (int i = 0; i < 5; i++)
        {
            await Run(90);
            os.TetherNow.State = TetherState.Off;
        }
        await Run(3);
        Assert.Equal(6, Starts);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task StuckSwitchingStopsTrying()
    {
        await hotspot.TurnOn();
        os.TetherNow.State = TetherState.Transition;
        await Run(60);
        Assert.Equal("stop", os.Calls.Last());
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        Assert.Contains("stuck", hotspot.Message);
    }

    [Fact]
    public async Task DropsJustAfterWakingDontCount()
    {
        await hotspot.TurnOn();
        await Run(6);
        hotspot.Resumed();
        for (int i = 0; i < 3; i++)
        {
            os.TetherNow.State = TetherState.Off;
            await Run(6);
        }
        Assert.Equal(4, Starts);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
        // A minute on, they count again.
        await Run(42);
        for (int i = 0; i < 3; i++)
        {
            os.TetherNow.State = TetherState.Off;
            await Run(6);
        }
        Assert.Contains("3 times in a minute", hotspot.Message);
    }

    [Fact]
    public async Task WakingGivesAStuckSwitchMoreTime()
    {
        await hotspot.TurnOn();
        os.TetherNow.State = TetherState.Transition;
        await Run(30);
        hotspot.Resumed();
        await Run(30);
        Assert.Equal(HotspotStatus.Starting, hotspot.Status);
        await Run(30);
        Assert.Contains("stuck", hotspot.Message);
    }

    [Theory]
    // Power saving on, and no devices in the 5 minutes since it came on.
    [InlineData(true, 0, 300, "after 5 minutes with no devices")]
    // On for only 3 minutes.
    [InlineData(true, 0, 180, "Windows turned the hotspot off, so")]
    // A device left only a minute before.
    [InlineData(true, 240, 60, "Windows turned the hotspot off, so")]
    [InlineData(false, 0, 300, "Windows turned the hotspot off, so")]
    public async Task ADropAfterFiveIdleMinutesIsPutDownToPowerSaving(bool powerSaving,
        int deviceSeconds, int idleSeconds, string text)
    {
        os.PowerSavingOn = powerSaving;
        // The app has been running a while.
        clock.Ms = 600000;
        await hotspot.TurnOn();
        os.ClientList.Add(new ClientInfo { Mac = "aa-bb", Address = "192.168.137.5" });
        await Run(deviceSeconds);
        os.ClientList.Clear();
        await Run(idleSeconds);
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.Contains(text, hotspot.Message);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task WhenTheInternetMovesTheHotspotFollows()
    {
        AddWifi();
        await hotspot.TurnOn();
        os.SourceList[0].Internet = false;
        os.InternetId = "{wifi}";
        // A minute on, the health check leaves the message alone.
        await Run(63);
        Assert.Equal(new[] { "start {eth}", "stop", "start {wifi}" }, os.Calls);
        Assert.Equal("The internet connection changed, so the hotspot now shares Home.",
            hotspot.Message);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    // A read that takes too long doesn't stop the polls.
    [Fact]
    public async Task APollWindowsDoesntAnswerIsCheckedAgain()
    {
        await hotspot.TurnOn();
        os.ReadError = new TimeoutException("Reading from Windows took longer than 30 s.");
        await Run(3);
        Assert.Equal(HotspotStatus.Checking, hotspot.Status);
        os.ReadError = null;
        await Run(3);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    // Windows briefly reports the hotspot in transition while it stays on.
    [Fact]
    public async Task AShortTransitionWhileOnIsntADrop()
    {
        await hotspot.TurnOn();
        for (int i = 0; i < 3; i++)
        {
            os.TetherNow.State = TetherState.Transition;
            await Run(3);
            os.TetherNow.State = TetherState.On;
            await Run(3);
        }
        Assert.False(hotspot.StartFailed);
        Assert.True(hotspot.Wanted);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    // Windows stops saying whether the hotspot is on.
    [Theory]
    [InlineData("off", "Off", 0)]
    [InlineData("answers after a start", "On", 2)]
    [InlineData("never answers", "Error", 2)]
    public async Task WhileWindowsDoesntSayTheHotspotIsBeingChecked(string windows,
        string after, int starts)
    {
        if (windows != "off")
        {
            await hotspot.TurnOn();
        }
        os.TetherNow.State = TetherState.Unknown;
        os.StartStatus = windows == "never answers" ? "AlreadyOn" : "Success";
        await Run(3);
        Assert.Equal(HotspotStatus.Checking, hotspot.Status);
        await Run(48);
        Assert.Equal(starts, Starts);
        await Run(48);
        Assert.Equal(after, hotspot.Status.ToString());
        Assert.Equal(windows == "answers after a start", hotspot.Wanted);
        Assert.Equal(windows == "never answers", hotspot.Message.Contains("stopped trying"));
    }

    // The shared Wi-Fi joins a metered network: the adapter's id stays the same.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewNetworkOnTheSharedConnectionIsAskedAboutAgain(bool yes)
    {
        await hotspot.TurnOn();
        int asked = 0;
        hotspot.Ask = _ => { asked++; return Task.FromResult(yes); };
        os.SourceList[0].NetworkId = "{cafe}";
        os.SourceList[0].Cost = "Fixed";
        os.ChangeNetwork();
        await Run(6);
        Assert.Equal(1, asked);
        Assert.Equal(yes, hotspot.Wanted);
        Assert.Equal(yes ? HotspotStatus.On : HotspotStatus.Off, hotspot.Status);
        Assert.Equal(yes ? new[] { "start {eth}" } : new[] { "start {eth}", "stop" }, os.Calls);
        await Run(60);
        Assert.Equal(1, asked);
    }

    // Windows still names the same internet connection, but it lost its internet.
    [Fact]
    public async Task ASharedConnectionThatLosesInternetIsLeftWithinHalfAMinute()
    {
        AddWifi();
        await hotspot.TurnOn();
        os.SourceList[0].Internet = false;
        await Run(33);
        Assert.Equal(new[] { "start {eth}", "stop", "start {wifi}" }, os.Calls);
    }

    // The connections couldn't be listed when the internet moved; they're read again.
    [Fact]
    public async Task AMoveSeenBeforeItsConnectionsCanBeReadIsFollowedLater()
    {
        AddWifi();
        await hotspot.TurnOn();
        var list = os.SourceList;
        os.SourceList = null;
        list[0].Internet = false;
        os.InternetId = "{wifi}";
        await Run(3);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        os.SourceList = list;
        await Run(33);
        Assert.Equal(new[] { "start {eth}", "stop", "start {wifi}" }, os.Calls);
    }

    [Fact]
    public async Task AMoveThatFailsSaysWhy()
    {
        AddWifi();
        await hotspot.TurnOn();
        os.StartStatus = "WiFiDeviceOff";
        os.SourceList[0].Internet = false;
        os.InternetId = "{wifi}";
        await Run(3);
        Assert.StartsWith("The hotspot didn't turn on", hotspot.Message);
    }

    [Fact]
    public async Task AVpnConnectingLeavesTheHotspotWhereItIs()
    {
        await hotspot.TurnOn();
        os.SourceList.Add(new SourceInfo { Id = "{vpn}", Internet = true });
        os.InternetId = "{vpn}";
        os.Dns = false;
        await Run(60);
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
        // And it's still looked after.
        Assert.Contains("can't look up websites", hotspot.Message);
    }

    [Fact]
    public async Task DropsWhileTheNetworkSettlesDontCount()
    {
        await hotspot.TurnOn();
        os.SourceList.Add(new SourceInfo { Id = "{vpn}", Internet = true });
        os.InternetId = "{vpn}";
        for (int i = 0; i < 3; i++)
        {
            await Run(6);
            os.TetherNow.State = TetherState.Off;
        }
        await Run(3);
        Assert.DoesNotContain("stop", os.Calls);
        Assert.Equal(4, Starts);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task AHotspotTurnedOnElsewhereIsntMoved()
    {
        AddWifi();
        await hotspot.TurnOn();
        await hotspot.TurnOff();
        os.TetherNow.State = TetherState.On;
        await hotspot.TurnOn();
        os.SourceList[0].Internet = false;
        os.InternetId = "{wifi}";
        await Run(3);
        Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls);
    }

    [Theory]
    [InlineData(31, true, true, "internet sharing driver is stuck")]
    [InlineData(0, false, false, "can't look up websites")]
    public async Task AHotspotThatPassesNoTrafficIsReported(int natExit, bool unloadFailed,
        bool dns, string text)
    {
        clock.Ms = 600000;
        await hotspot.TurnOn();
        os.Services["ipnat"].ExitCode = natExit;
        os.UnloadFailed = unloadFailed;
        os.Dns = dns;
        await Run(57);
        Assert.Equal("", hotspot.Message);
        await Run(3);
        Assert.Contains(text, hotspot.Message);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    // As after a Wi-Fi driver reset: ipnat stopped with error 31, but it didn't fail to unload.
    [Fact]
    public async Task AStaleDriverErrorLeavesTheHotspotAlone()
    {
        clock.Ms = 600000;
        await hotspot.TurnOn();
        os.Services["ipnat"].ExitCode = 31;
        await Run(180);
        Assert.Equal("", hotspot.Message);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
        // While the driver runs, the event log isn't read.
        os.Services["ipnat"].Running = true;
        os.Services["ipnat"].ExitCode = 0;
        int reads = os.UnloadReads;
        await Run(180);
        Assert.Equal(reads, os.UnloadReads);
    }

    [Fact]
    public async Task AStuckDriverStopsTheHotspotComingBackUntilARestart()
    {
        await hotspot.TurnOn();
        await Run(6);
        os.Services["ipnat"].ExitCode = 31;
        os.UnloadFailed = true;
        os.TetherNow.State = TetherState.Off;
        await Run(120);
        Assert.Equal(1, Starts);
        Assert.Equal(HotspotStatus.Error, hotspot.Status);
        Assert.False(hotspot.Wanted);
        Assert.Contains("A PC restart is needed", hotspot.Message);
        // A start Windows refuses says the same.
        os.StartStatus = "Unknown";
        await hotspot.TurnOn();
        Assert.Contains("A PC restart is needed", hotspot.Message);
    }

    [Fact]
    public async Task FailedLookupsArentBlamedOnTheHotspotWhileThePcIsOffline()
    {
        await hotspot.TurnOn();
        os.Dns = false;
        Disconnect();
        await Run(60);
        Assert.Equal("", hotspot.Message);
        // With nothing better to share, it stays where it is.
        Assert.Equal(new[] { "start {eth}" }, os.Calls);
    }

    [Fact]
    public async Task AHealthCheckWindowsDoesntAnswerIsSkipped()
    {
        await hotspot.TurnOn();
        os.WmiFails = true;
        await Run(60);
        Assert.Equal("", hotspot.Message);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task AStopWindowsWontConfirmSaysWhereElseToTurnItOff()
    {
        await hotspot.TurnOn();
        os.StopStatus = "OperationInProgress";
        await hotspot.TurnOff();
        Assert.Equal(3, os.Calls.Count(c => c == "stop"));
        Assert.Contains("Settings > Network & internet > Mobile hotspot", hotspot.Message);
    }

    [Fact]
    public async Task ClientsAndTheLimitAreReported()
    {
        os.ClientList.Add(new ClientInfo { Mac = "aa-bb-cc-dd-ee-ff", Name = "phone" });
        await hotspot.TurnOn();
        await hotspot.Poll();
        Assert.Single(hotspot.Clients);
        Assert.Equal(8, hotspot.MaxClients);
    }

    [Theory]
    [InlineData("", "password123")]
    [InlineData("123456789012345678901234567890123", "password123")]
    // 9 emoji: 18 characters but 36 bytes.
    [InlineData("\U0001F4F6\U0001F4F6\U0001F4F6\U0001F4F6\U0001F4F6\U0001F4F6\U0001F4F6" +
        "\U0001F4F6\U0001F4F6", "password123")]
    [InlineData("Home", "1234567")]
    [InlineData("Home", "0123456789012345678901234567890123456789012345678901234567890123")]
    [InlineData("Home", "p\u00E4ssword123")]
    public async Task AnInvalidNetworkIsRefusedBeforeWindowsSeesIt(string ssid, string passphrase)
    {
        await hotspot.SaveNetwork(ssid, passphrase);
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("write-ap"));
        Assert.Contains("must be", hotspot.Message);
    }

    [Fact]
    public async Task SavingWhileOnRestartsTheHotspot()
    {
        string name = new string('n', 32);
        await hotspot.TurnOn();
        await hotspot.SaveNetwork(name, "new password");
        Assert.Equal(new[]
        {
            "start {eth}", "stop", "write-ap " + name + " Auto Wpa2", "start {eth}"
        }, os.Calls);
        Assert.Equal("new password", os.Ap.Passphrase);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task SavingRestartsAHotspotTurnedOnElsewhere()
    {
        os.TetherNow.State = TetherState.On;
        await hotspot.SaveNetwork("Cafe", "new password");
        Assert.Equal(new[] { "stop", "write-ap Cafe Auto Wpa2", "start {eth}" }, os.Calls);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
    }

    [Fact]
    public async Task ASecurityTypeTheAdapterLacksFallsBackToWpa2()
    {
        Assert.Null(await hotspot.SaveNetwork("MyHotspot", "password123", null, "Wpa3"));
        Assert.Equal(new[] { "write-ap MyHotspot Auto Wpa2" }, os.Calls);
        Assert.Equal("Saved the hotspot settings with WPA2 security, because this Wi-Fi " +
            "adapter doesn't support WPA3.", hotspot.Message);
    }

    [Fact]
    public async Task ASupportedSecurityTypeIsKept()
    {
        os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
        await hotspot.SaveNetwork("MyHotspot", "password123", null, "Wpa3");
        Assert.Equal(new[] { "write-ap MyHotspot Auto Wpa3" }, os.Calls);
        Assert.Equal("Saved the hotspot settings.", hotspot.Message);
    }

    // Wi-Fi 6E's 6 GHz band allows WPA3 only.
    [Theory]
    [InlineData("Wpa2", false)]
    [InlineData("Wpa3TransitionMode", false)]
    [InlineData("Wpa3", true)]
    public async Task SixGigahertzIsSavedOnlyWithWpa3(string security, bool saved)
    {
        os.Ap.Bands = new[] { "Auto", "TwoPointFourGigahertz", "SixGigahertz" };
        os.Ap.Securities = new[] { "Wpa2", "Wpa3TransitionMode", "Wpa3" };
        string error = await hotspot.SaveNetwork("MyHotspot", "password123", "SixGigahertz",
            security);
        Assert.Equal(saved, error == null);
        Assert.Equal(saved, os.Calls.Contains("write-ap MyHotspot SixGigahertz " + security));
        if (!saved)
        {
            Assert.Equal("The 6 GHz band needs WPA3 security. Choose WPA3, or another band.",
                error);
        }
    }

    // Windows applies the settings only at the next start.
    [Fact]
    public async Task SettingsArentWrittenWhileTheHotspotWontTurnOff()
    {
        await hotspot.TurnOn();
        os.StopStatus = "OperationInProgress";
        string error = await hotspot.SaveNetwork("Cafe", "new password");
        Assert.StartsWith("The hotspot settings weren't changed, because the hotspot didn't " +
            "turn off", error);
        Assert.Equal(error, hotspot.Message);
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("write-ap "));
        Assert.Equal("MyHotspot", os.Ap.Ssid);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
        Assert.True(hotspot.Wanted);
    }

    [Fact]
    public async Task SettingsWindowsDidntKeepAreReported()
    {
        os.KeepsAp = false;
        Assert.Equal("Windows didn't keep the new hotspot settings.",
            await hotspot.SaveNetwork("Cafe", "new password"));
    }

    [Fact]
    public async Task ARestartThatFailsAfterSavingIsReported()
    {
        await hotspot.TurnOn();
        os.StartStatus = "WiFiDeviceOff";
        Assert.StartsWith("The hotspot didn't turn on",
            await hotspot.SaveNetwork("Cafe", "new password"));
        Assert.Equal("Cafe", os.Ap.Ssid);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void StartAtSignInIsTurnedOnAndOff(bool before, bool on)
    {
        os.Startup = before;
        Assert.Null(hotspot.SetStartup(on));
        Assert.Equal(on, os.Startup);
        Assert.Equal(new[] { "startup " + on }, os.Calls);
        Assert.Equal("", hotspot.Message);
    }

    [Fact]
    public void StartAtSignInWindowsRefusesSaysWhy()
    {
        os.StartupFails = true;
        string changed = null;
        hotspot.Changed += () => changed = hotspot.Message;
        Assert.Equal("Start at sign-in wasn't changed: Access to the registry key is denied.",
            hotspot.SetStartup(true));
        Assert.Equal(hotspot.Message, changed);
    }

    [Fact]
    public async Task TheLogGetsEachChangeOnceButNotTheNetworkNameOrPassword()
    {
        await hotspot.TurnOn();
        await Run(9);
        await hotspot.SaveNetwork("Cafe Hotspot", "new password");
        await hotspot.TurnOff();
        hotspot.Resumed();
        Assert.Equal(new[]
        {
            "Status: Starting", "Status: On", "Status: Starting",
            "Status: On", "Status: Stopping", "Status: Off",
            "The PC woke from sleep or hibernation."
        }, os.LogLines);
    }

    // Out of sight, polls are far apart only while nothing needs a quick look.
    [Fact]
    public async Task TheHotspotIsSteadyOnlyWhileNothingNeedsWatching()
    {
        Assert.False(hotspot.Steady);
        await Run(3);
        Assert.True(hotspot.Steady);
        await hotspot.TurnOn();
        Assert.False(hotspot.Steady);
        await Run(3);
        Assert.True(hotspot.Steady);
        // A network change is watched until what to share was checked, then as it settles.
        os.ChangeNetwork();
        Assert.False(hotspot.Steady);
        await Run(6);
        Assert.False(hotspot.Steady);
        await Run(60);
        Assert.True(hotspot.Steady);
        // Windows turned it off: it's back on, and watched for another drop.
        os.TetherNow.State = TetherState.Off;
        await Run(3);
        Assert.Equal(new[] { "start {eth}", "start {eth}" }, os.Calls);
        Assert.False(hotspot.Steady);
        await Run(63);
        Assert.True(hotspot.Steady);
        os.TetherNow.State = TetherState.Transition;
        await Run(30);
        Assert.False(hotspot.Steady);
        os.TetherNow.State = TetherState.On;
        await Run(3);
        Assert.True(hotspot.Steady);
        hotspot.Resumed();
        Assert.False(hotspot.Steady);
    }

    [Fact]
    public async Task OnlyAnIdleUnknownStateCanSettleIntoSlowPolling()
    {
        os.TetherNow.State = TetherState.Unknown;
        hotspot.ShowsClients = false;
        await Run(48);
        Assert.False(hotspot.Steady);
        await Run(3);
        Assert.True(hotspot.Steady);
        hotspot.WatchClients = true;
        Assert.False(hotspot.Steady);
        hotspot.WatchClients = false;
        hotspot.SetAutoOffMinutes(30);
        Assert.False(hotspot.Steady);
        hotspot.SetAutoOffMinutes(0);
        Assert.True(hotspot.Steady);
        os.ChangeNetwork();
        Assert.False(hotspot.Steady);
        await hotspot.Poll();
        Assert.True(hotspot.Steady);
        hotspot.Resumed();
        Assert.False(hotspot.Steady);
    }

    [Fact]
    public async Task UnknownFollowingExternalSharingStillNeedsFastPolls()
    {
        os.TetherNow.State = TetherState.On;
        await hotspot.Poll();
        os.TetherNow.State = TetherState.Unknown;
        await Run(90);
        Assert.False(hotspot.Steady);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        // Once Windows confirms Off, a later prolonged Unknown can settle to slow polls.
        os.TetherNow.State = TetherState.Off;
        await hotspot.Poll();
        os.TetherNow.State = TetherState.Unknown;
        await Run(51);
        Assert.True(hotspot.Steady);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
    }

    // Out of sight, the devices aren't listed; Windows' count still shows in the tray.
    [Fact]
    public async Task UnlistedDevicesAreStillCounted()
    {
        await hotspot.TurnOn();
        os.ClientList.Add(new ClientInfo { Name = "Phone", Address = "192.168.137.20" });
        os.TetherNow.Clients = 1;
        // Listing them would fail the poll.
        os.ClientsFail = true;
        hotspot.ShowsClients = false;
        await Run(3);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
        Assert.Empty(hotspot.Clients);
        Assert.Equal(1, hotspot.DeviceCount);
        os.ClientsFail = false;
        hotspot.ShowsClients = true;
        await Run(3);
        Assert.Single(hotspot.Clients);
        Assert.Equal(1, hotspot.DeviceCount);
    }
}

public class AdminTests
{
    readonly FakeWindows os = new FakeWindows();

    [Fact]
    public void ADisabledServiceGetsItsWindowsStartTypeBackAndStarts()
    {
        os.Services["icssvc"].StartMode = "disabled";
        Assert.Equal(0, Admin.Execute(os, new[] { "service:icssvc" }));
        Assert.Equal(new[] { "start-mode icssvc demand", "start-service icssvc" }, os.Calls);
    }

    [Fact]
    public void AStoppedServiceIsOnlyStarted()
    {
        Assert.Equal(0, Admin.Execute(os, new[] { "service:SharedAccess" }));
        Assert.Equal(new[] { "start-service SharedAccess" }, os.Calls);
    }

    [Fact]
    public void AdapterPowerSavingIsTurnedOff()
    {
        os.PowerManagement = "allowed";
        Assert.Equal(0, Admin.Execute(os, new[] { "adapter-power" }));
        Assert.Equal(new[] { "adapter-power False" }, os.Calls);
    }

    [Fact]
    public void ADisabledAdapterIsTurnedOn()
    {
        os.Adapter.Problem = 22;
        Assert.Equal(0, Admin.Execute(os, new[] { "device-enable" }));
        Assert.Equal(new[] { "enable-device" }, os.Calls);
    }

    [Fact]
    public void OnlyTheWifiAdapterAndHotspotServicesCanBeTouched()
    {
        int failed = Admin.Execute(os, new[] { @"device-restart USB\OTHER", "service:Spooler",
            "device-restart" });
        Assert.Equal(-1, failed);
        Assert.Equal(-1, Admin.Execute(os, new[] { "device-restart", "service:icssvc",
            "device-restart" }));
        Assert.Empty(os.Calls);
    }

    [Fact]
    public void TheDriverOperationHasNoOtherTargetsOrArbitraryServiceStops()
    {
        var ops = new[] { "driver-restart:Spooler", "driver-restart:wlansvc",
            "driver-restart:icssvc", "driver-restart:SharedAccess", "driver-restart:ipnat x",
            "driver-restart:ipnat\0", "service:ipnat", "service-stop:icssvc",
            "service-stop:ipnat", "service-stop:SharedAccess", "device-restart ",
            "driver-restart ipnat", "service icssvc", "Service:icssvc", "service:icssvc ",
            "device-restart " + os.Adapter.InstanceId };
        Assert.Equal(-1, Admin.Execute(os, ops));
        // Check every spelling independently, including after a valid first operation.
        foreach (var verb in ops)
        {
            Assert.Equal(-1, Admin.Execute(os, new[] { "driver-restart:ipnat", verb }));
        }
        Assert.Equal(-1, Admin.Execute(os, new[] { "driver-restart:ipnat", "driver-restart:ipnat" }));
        Assert.Empty(os.Calls);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("ipnat", 1)]
    [InlineData("SharedAccess", 1)]
    public void DriverRestartAlwaysTriesToRestoreBothSharingServices(string fail, int result)
    {
        os.RefuseStart = fail;
        Assert.Equal(result, Admin.Execute(os, new[] { "driver-restart:ipnat" }));
        Assert.Equal(new[]
        {
            "stop-service icssvc", "stop-service SharedAccess", "stop-service ipnat",
            "start-service ipnat", "start-service SharedAccess", "start-service icssvc"
        }, os.Calls);
    }

    [Fact]
    public void AChangeWindowsRefusedIsReported()
    {
        os.Services["icssvc"].StartMode = "disabled";
        os.AdminFails = true;
        Assert.Equal(1, Admin.Execute(os, new[] { "service:icssvc" }));
    }

    [Fact]
    public async Task ADeclinedPromptSaysNothingChanged()
    {
        os.ElevateResult = null;
        Assert.Equal("You declined the administrator prompt, so nothing was changed.",
            await Admin.Run(os, new[] { "service:icssvc" }));
    }

    [Fact]
    public async Task AHelperThatCrashedNamesEveryStep()
    {
        os.ElevateResult = unchecked((int)0xE0434352);
        Assert.Equal("Windows didn't allow starting the Windows Mobile Hotspot service, " +
            "or restarting the Wi-Fi adapter.",
            await Admin.Run(os, new[] { "service:icssvc", "device-restart" }));
    }

    [Fact]
    public async Task FailedStepsAreNamed()
    {
        os.ElevateResult = 0b10;
        Assert.Equal("Windows didn't allow restarting the Wi-Fi adapter.",
            await Admin.Run(os, new[] { "service:icssvc", "device-restart" }));
    }
}

public class QrTests
{
    [Fact]
    public void JoinPayloadEscapesSpecialCharacters()
    {
        Assert.Equal(@"WIFI:T:WPA;S:a\;b;P:p\:w\\;;", LegacyWifiQr.Payload("a;b", @"p:w\", "Wpa2"));
    }

    // A WPA3-only network is SAE, which a phone can't join as WPA.
    [Theory]
    [InlineData("Wpa2", "WPA")]
    [InlineData("Wpa3TransitionMode", "WPA")]
    [InlineData(null, "WPA")]
    [InlineData("Wpa3", "SAE")]
    public void TheJoinCodeNamesWpa3OnlyAsSae(string security, string type)
    {
        Assert.StartsWith("WIFI:T:" + type + ";S:Home;", LegacyWifiQr.Payload("Home", "password123",
            security));
    }
}

// One or more tests per failure mode: the verdict, the cause in plain words, the fix
// offered, and what the fix does, with UAC only where Windows requires it.
public class DiagnosticsTests
{
    readonly FakeWindows os = new FakeWindows();
    readonly HotspotController hotspot;

    public DiagnosticsTests()
    {
        hotspot = new HotspotController(os, new FakeClock());
    }

    async Task<Check> Find(string name)
    {
        return (await Diagnostics.Run(os, hotspot)).Single(c => c.Name == name);
    }

    [Fact]
    public async Task AHealthyPcPassesEveryCheck()
    {
        os.TetherNow.State = TetherState.On;
        var checks = await Diagnostics.Run(os, hotspot);
        Assert.Equal(Enumerable.Range(1, 17), checks.Select(c => c.Mode).Distinct());
        Assert.All(checks.Where(c => c.Mode != 16), c => Assert.Equal(Verdict.Pass, c.Verdict));
    }

    [Theory]
    [InlineData(true, "Pass", "turns on once you sign in")]
    [InlineData(false, "Warn", "because start at sign-in is off")]
    public async Task WhetherTheHotspotComesBackAfterARestartIsChecked(bool on,
        string verdict, string text)
    {
        os.Startup = on;
        var check = await Find("After a restart");
        Assert.Equal(verdict, check.Verdict.ToString());
        Assert.Contains(text, check.Text);
        Assert.Equal(!on, check.Fix != null);
        await (check.Fix?.Invoke() ?? Task.FromResult<string>(null));
        Assert.Equal(on ? new string[0] : new[] { "startup True" }, os.Calls);
    }

    [Fact]
    public async Task ARestartIsntBlamedForWhatSignInCantDo()
    {
        // Windows can't start a user's hotspot before sign-in; the check says so.
        Assert.Contains("doesn't allow it before sign-in", (await Find("After a restart")).Text);
    }

    [Fact]
    public async Task AQuestionWindowsDoesntAnswerIsReportedNotGuessed()
    {
        // Windows failing to list the connections. The address range reads the interfaces.
        os.SourceList = null;
        var checks = await Diagnostics.Run(os, hotspot);
        Assert.Equal(Verdict.Pass, checks.Single(c => c.Mode == 11).Verdict);
        Assert.All(checks.Where(c => new[] { 4, 5, 8, 10, 14 }.Contains(c.Mode)), c =>
        {
            Assert.Equal(Verdict.CantCheck, c.Verdict);
            Assert.StartsWith("Windows didn't answer", c.Text);
        });
    }

    [Fact]
    public async Task AMissingAdapterOpensDeviceManager()
    {
        os.Adapter = new AdapterInfo();
        var check = await Find("Wi-Fi adapter");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("can't find a Wi-Fi adapter", check.Text);
        await check.Fix();
        Assert.EndsWith("devmgmt.msc", Assert.Single(os.Calls));
    }

    [Theory]
    [InlineData(22, "turned off in Device Manager", "device-enable")]
    [InlineData(10, "update its driver", "device-restart")]
    [InlineData(43, "update its driver", "device-restart")]
    public async Task AFaultyAdapterIsFixedThroughUac(int code, string text, string op)
    {
        os.Adapter.Problem = code;
        var check = await Find("Wi-Fi adapter");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains(text, check.Text);
        Assert.True(check.FixNeedsAdmin);
        Assert.Null(await check.Fix());
        Assert.Equal(new[] { "elevate " + op }, os.Calls);
    }

    // Every radio off is airplane mode, or a PC whose only radio is Wi-Fi.
    [Theory]
    [InlineData(false, "Wi-Fi is off.")]
    [InlineData(true, "Wi-Fi is off. Airplane mode may be on.")]
    public async Task WifiOffIsTurnedOnWithoutUac(bool airplane, string text)
    {
        os.Radio.On = false;
        os.Radio.AllOff = airplane;
        var check = await Find("Wi-Fi");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Equal(text, check.Text);
        Assert.False(check.FixNeedsAdmin);
        Assert.Null(await check.Fix());
        Assert.Equal(new[] { "radio on" }, os.Calls);
    }

    [Fact]
    public async Task WifiWindowsWontTurnOnSaysWhereToDoIt()
    {
        os.Radio.On = false;
        var check = await Find("Wi-Fi");
        os.Radio.Allowed = false;
        Assert.StartsWith("Windows didn't turn on Wi-Fi", await check.Fix());
    }

    // As a hardware switch or airplane mode can leave it.
    [Fact]
    public async Task WifiWindowsAgreesToTurnOnButLeavesOffIsReported()
    {
        os.Radio.On = false;
        os.RadioLag = -1;
        var check = await Find("Wi-Fi");
        Assert.StartsWith("Windows didn't turn on Wi-Fi", await check.Fix());
    }

    [Fact]
    public async Task WithoutRadioAccessTheRadiosPageIsOffered()
    {
        os.Radio.Allowed = false;
        var check = await Find("Wi-Fi");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        await check.Fix();
        Assert.Equal(new[] { "open ms-settings:privacy-radios" }, os.Calls);
    }

    [Theory]
    [InlineData("icssvc", "Mobile Hotspot service")]
    [InlineData("SharedAccess", "Internet Connection Sharing service")]
    [InlineData("wlansvc", "WLAN AutoConfig service")]
    public async Task ADisabledServiceIsTurnedBackOnThroughUac(string service, string name)
    {
        os.Services[service].StartMode = "disabled";
        var check = await Find(name);
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("is disabled", check.Text);
        Assert.True(check.FixNeedsAdmin);
        Assert.Null(await check.Fix());
        Assert.Equal(new[] { "elevate service:" + service }, os.Calls);
    }

    [Fact]
    public async Task OnlyWlanAutoConfigMustBeRunning()
    {
        os.Services["wlansvc"].Running = false;
        var checks = await Diagnostics.Run(os, hotspot);
        Assert.Equal(Verdict.Fail, checks.Single(c => c.Name == "WLAN AutoConfig service").Verdict);
        Assert.Equal(Verdict.Pass, checks.Single(c => c.Name == "Mobile Hotspot service").Verdict);
    }

    [Fact]
    public async Task ADriverStoppedByAnEarlierErrorIsNotAProblem()
    {
        os.Services["ipnat"].ExitCode = 31;
        var check = await Find("Internet sharing driver");
        Assert.Equal(Verdict.Pass, check.Verdict);
        Assert.Contains("start with the hotspot", check.Text);
        Assert.Null(check.Fix);
    }

    [Fact]
    public async Task AStuckNatDriverIsRestartedAndTestedBeforeOfferingAReboot()
    {
        os.ExecuteAdmin = true;
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        var check = await Find("Internet sharing driver");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("Fast Startup", check.Text);
        Assert.True(check.FixNeedsAdmin);
        Assert.Contains("disconnect", check.Confirm);
        Assert.Equal("Restart the internet sharing driver", check.FixLabel);
        Assert.Null(await check.Fix());
        Assert.Equal("elevate driver-restart:ipnat", os.Calls.First());
        Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls.Skip(7));
        Assert.Equal(TetherState.Off, os.TetherNow.State);
        Assert.False(check.NeedsRestart);
    }

    [Theory]
    [InlineData(true, 31, "Success")]
    [InlineData(false, 31, "Success")]
    [InlineData(false, 0, "Success")]
    [InlineData(true, 0, "Unknown")]
    [InlineData(true, 0, "AlreadyOn")]
    public async Task AHelperExitOfZeroDoesNotProveStartup(bool running, int code, string start)
    {
        var driver = os.Services["ipnat"];
        driver.ExitCode = 31;
        await os.FailStart(hotspot);
        var check = await Find("Internet sharing driver");
        driver.Running = running;
        driver.ExitCode = code;
        os.StartStatus = start;
        string error = await check.Fix();
        Assert.Contains("A PC restart is needed", error);
        Assert.Contains("Fast Startup", error);
        Assert.True(check.NeedsRestart);
        Assert.DoesNotContain("restart-pc", os.Calls);
    }

    [Fact]
    public async Task TestingTheDriverRestoresAnActiveHotspot()
    {
        os.ExecuteAdmin = true;
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        os.TetherNow.State = TetherState.On;
        var check = await Find("Internet sharing driver");
        Assert.Null(await check.Fix());
        Assert.Equal("start {eth}", os.Calls.Last());
        Assert.Equal(TetherState.On, os.TetherNow.State);
    }

    // The user turns the hotspot off while the administrator prompt is up.
    [Fact]
    public async Task TurningOffDuringARepairIsntUndoneByItsStartupTest()
    {
        os.ExecuteAdmin = true;
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        os.TetherNow.State = TetherState.On;
        var check = await Find("Internet sharing driver");
        os.ElevateGate = new TaskCompletionSource<bool>();
        var fixing = hotspot.Repair(new[] { check }, _ => { });
        await hotspot.TurnOff();
        os.ElevateGate.SetResult(true);
        await fixing;
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("start "));
        Assert.Equal(TetherState.Off, os.TetherNow.State);
        Assert.Equal(HotspotStatus.Off, hotspot.Status);
        Assert.Contains("startup test was skipped", check.Error);
    }

    [Fact]
    public async Task TurningOnDuringARepairIsntUndoneByRestoringTheHotspotOff()
    {
        os.ExecuteAdmin = true;
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        var check = await Find("Internet sharing driver");
        os.ElevateGate = new TaskCompletionSource<bool>();
        var fixing = hotspot.Repair(new[] { check }, _ => { });
        var turningOn = hotspot.TurnOn();
        Assert.Equal(HotspotStatus.Starting, hotspot.Status);
        os.ElevateGate.SetResult(true);
        await fixing;
        await turningOn;
        Assert.Equal(TetherState.On, os.TetherNow.State);
        Assert.Equal(HotspotStatus.On, hotspot.Status);
        Assert.True(hotspot.Wanted);
    }

    // One change at a time: settings wait until the repair is done.
    [Fact]
    public async Task SettingsCantChangeWhileARepairRuns()
    {
        os.Services["icssvc"].StartMode = "disabled";
        var check = await Find("Mobile Hotspot service");
        os.ElevateGate = new TaskCompletionSource<bool>();
        var fixing = hotspot.Repair(new[] { check }, _ => { });
        Assert.StartsWith("Wait until", await hotspot.SaveNetwork("Cafe", "new password"));
        Assert.StartsWith("Wait until", await hotspot.ChooseSource("{eth}"));
        Assert.StartsWith("Wait until", await hotspot.SetPowerSaving(true));
        os.ElevateGate.SetResult(true);
        await fixing;
        Assert.Equal(new[] { "elevate service:icssvc" }, os.Calls);
        Assert.Empty(os.Settings);
        Assert.Null(await hotspot.SaveNetwork("Cafe", "new password"));
    }

    [Fact]
    public async Task NoInternetIsExplainedAndItsDependentsSkipped()
    {
        os.SourceList.Clear();
        os.InternetId = null;
        var checks = await Diagnostics.Run(os, hotspot);
        var internet = checks.Single(c => c.Mode == 4);
        Assert.Equal(Verdict.Fail, internet.Verdict);
        Assert.Contains("isn't connected to the internet", internet.Text);
        await internet.Fix();
        Assert.Equal("open ms-settings:network-status", Assert.Single(os.Calls));
        Assert.Equal(Verdict.Skipped, checks.Single(c => c.Mode == 5).Verdict);
        Assert.Equal(Verdict.Skipped, checks.Single(c => c.Mode == 14).Verdict);
    }

    void AddVpn()
    {
        os.SourceList.Add(new SourceInfo
        {
            Id = "{vpn}", Name = "Surfshark", Description = "Surfshark WireGuard",
            IanaType = 53, Internet = true
        });
        os.InternetId = "{vpn}";
    }

    [Theory]
    [InlineData(true, "This PC's internet goes through Surfshark (Surfshark WireGuard), a VPN")]
    // Nothing else has internet, so the hotspot shares the VPN.
    [InlineData(false, "shares Surfshark (Surfshark WireGuard). It's a VPN")]
    public async Task AVpnInTheWayIsExplained(bool physicalOnline, string text)
    {
        AddVpn();
        os.SourceList[0].Internet = physicalOnline;
        var check = await Find("Connection shared");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains(text, check.Text);
        Assert.Contains("disconnect the VPN", check.Text);
        await check.Fix();
        Assert.Equal("open ms-settings:network-vpn", Assert.Single(os.Calls));
    }

    [Fact]
    public async Task TheConnectionSharedIsTheOneChecked()
    {
        AddVpn();
        os.SourceList[0].Cellular = true;
        os.SourceList[0].Capability = "DisabledByOperator";
        var checks = await Diagnostics.Run(os, hotspot);
        Assert.Contains("carrier", checks.Single(c => c.Name == "Sharing allowed").Text);
        Assert.Contains("Ethernet (Realtek PCIe GbE) is a cellular connection",
            checks.Single(c => c.Name == "Data costs").Text);
    }

    // A hotspot turned on elsewhere shares the VPN; turned on now, it would share Ethernet.
    [Theory]
    [InlineData("on", "The hotspot shares Surfshark (Surfshark WireGuard).")]
    [InlineData("on, unread", "Windows didn't say which connection the hotspot shares. " +
        "Turned on now, it would share Ethernet (Realtek PCIe GbE).")]
    [InlineData("off", "Turned on, the hotspot shares Ethernet (Realtek PCIe GbE).")]
    public async Task TheConnectionShownIsTheOneTheRunningHotspotShares(string now, string text)
    {
        AddVpn();
        os.SourceList[1].Cost = "Fixed";
        os.InternetId = "{eth}";
        os.TetherNow.State = now == "off" ? TetherState.Off : TetherState.On;
        os.SharedId = "{vpn}";
        os.SharingFails = now == "on, unread";
        var checks = await Diagnostics.Run(os, hotspot);
        Assert.StartsWith(text, checks.Single(c => c.Name == "Connection shared").Text);
        Assert.Equal(now == "on",
            checks.Single(c => c.Name == "Data costs").Text.StartsWith("Surfshark"));
    }

    [Fact]
    public async Task AChosenVpnCanBeSwappedForThePhysicalAdapter()
    {
        AddVpn();
        os.Settings["source"] = "{vpn}";
        var check = await Find("Connection shared");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Equal("Share Ethernet (Realtek PCIe GbE) instead", check.FixLabel);
        Assert.Null(await check.Fix());
        Assert.Empty(os.Settings);
    }

    [Fact]
    public async Task HotspotPowerSavingIsTurnedOff()
    {
        os.PowerSavingOn = true;
        var check = await Find("Hotspot power saving");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.False(check.FixNeedsAdmin);
        Assert.Null(await check.Fix());
        Assert.Equal(new[] { "power-saving False" }, os.Calls);
    }

    [Theory]
    [InlineData("allowed", "Warn")]
    [InlineData("unknown", "CantCheck")]
    public async Task AdapterPowerSavingIsStoppedThroughUac(string power, string verdict)
    {
        os.PowerManagement = power;
        var check = await Find("Wi-Fi adapter power saving");
        Assert.Equal(verdict, check.Verdict.ToString());
        Assert.True(check.FixNeedsAdmin);
        await check.Fix();
        Assert.Equal(new[] { "elevate adapter-power; device-restart" }, os.Calls);
    }

    // Only the registry is set ("set"), or the driver has no such setting.
    [Theory]
    [InlineData("set", "driver didn't confirm")]
    [InlineData("unsupported", "doesn't offer")]
    public async Task AnAdapterPowerSettingWindowsCantConfirmOffersNoFix(string power,
        string text)
    {
        os.PowerManagement = power;
        var check = await Find("Wi-Fi adapter power saving");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.Contains(text, check.Text);
        Assert.Null(check.Fix);
    }

    [Fact]
    public async Task MissingBandApiOffersNoRepair()
    {
        os.Ap.Band = null;
        os.Ap.Bands = null;
        var check = await Find("Wi-Fi band");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.Contains("didn't report", check.Text);
        Assert.Null(check.Fix);
    }

    [Fact]
    public async Task SixGigahertzWithoutWpa3FallsBackToAnyBand()
    {
        os.Ap.Bands = new[] { "Auto", "TwoPointFourGigahertz", "SixGigahertz" };
        os.Ap.Band = "SixGigahertz";
        var check = await Find("Wi-Fi band");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("6 GHz needs WPA3", check.Text);
        Assert.Null(await check.Fix());
        Assert.Equal("Auto", os.Ap.Band);
        Assert.Equal("Wpa2", os.Ap.Security);
    }

    // WPA2 isn't allowed on 6 GHz, so the fix for an unsupported WPA3 changes the band too.
    [Fact]
    public async Task UsingWpa2On6GigahertzAlsoUsesAnyBand()
    {
        os.Ap.Bands = new[] { "Auto", "TwoPointFourGigahertz", "SixGigahertz" };
        os.Ap.Band = "SixGigahertz";
        os.Ap.Security = "Wpa3";
        var check = await Find("Network name and password");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Null(await check.Fix());
        Assert.Equal("Auto", os.Ap.Band);
        Assert.Equal("Wpa2", os.Ap.Security);
    }

    [Fact]
    public async Task AnUnsupportedBandFallsBackToAny()
    {
        os.Ap.Band = "SixGigahertz";
        var check = await Find("Wi-Fi band");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("6 GHz", check.Text);
        Assert.Null(await check.Fix());
        Assert.Equal("Auto", os.Ap.Band);
    }

    [Fact]
    public async Task ABandClashingWithTheWifiNetworkIsFlagged()
    {
        // On Wi-Fi as well as the Ethernet being shared.
        os.SourceList.Add(new SourceInfo
        {
            Id = "{wifi}", Name = "Home", IanaType = 71, Hardware = true, WifiBand = "2.4 GHz"
        });
        os.Ap.Band = "FiveGigahertz";
        var check = await Find("Wi-Fi band");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Equal("Use any band", check.FixLabel);
    }

    [Fact]
    public async Task TheHotspotsOwnAdapterIsntTakenForAWifiNetwork()
    {
        os.SourceList.Add(new SourceInfo { Id = "{ap}", IanaType = 71 });
        os.Ap.Band = "FiveGigahertz";
        Assert.Equal(Verdict.Pass, (await Find("Wi-Fi band")).Verdict);
    }

    [Fact]
    public async Task WithoutLocationAccessABandClashCantBeChecked()
    {
        os.SourceList[0].IanaType = 71;
        os.Ap.Band = "FiveGigahertz";
        Assert.Equal(Verdict.CantCheck, (await Find("Wi-Fi band")).Verdict);
    }

    [Fact]
    public async Task RunningHotspotOffersAnOptionalVisibilityRepair()
    {
        os.TetherNow.State = TetherState.On;
        os.SourceList.Add(new SourceInfo { IanaType = 71, Hardware = true });
        os.Ap.Security = "Wpa3";
        os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
        var check = await Find("Wi-Fi band");
        Assert.False(check.Problem);
        Assert.Equal("Use 2.4 GHz", check.FixLabel);
        Assert.NotNull(check.Confirm);
        os.Ap.Ssid = "Updated";
        os.Ap.Passphrase = "fixture-before-fix";
        Assert.Null(await check.Fix());
        Assert.Equal(new[] { "stop", "write-ap Updated TwoPointFourGigahertz Wpa3", "start {eth}" }, os.Calls);
        Assert.Equal("fixture-before-fix", os.Ap.Passphrase);
        var after = await Find("Wi-Fi band");
        Assert.Equal(Verdict.Pass, after.Verdict);
        Assert.Null(after.Fix);
    }

    [Fact]
    public async Task VisibilityRepairRechecksBandSupportBeforeDisconnecting()
    {
        os.TetherNow.State = TetherState.On;
        var check = await Find("Wi-Fi band");
        os.Ap.Bands = new[] { "Auto", "FiveGigahertz" };
        Assert.NotNull(await check.Fix());
        Assert.Empty(os.Calls);
        Assert.Null((await Find("Wi-Fi band")).Fix);
    }

    [Fact]
    public async Task DeviceSupportFor5GhzIsNotGuessed()
    {
        os.Ap.Band = "FiveGigahertz";
        var check = await Find("Wi-Fi band");
        Assert.Equal(Verdict.Pass, check.Verdict);
        Assert.Contains("can't be checked", check.Text);
    }

    [Fact]
    public async Task AStoredPasswordWindowsWouldRejectIsExplained()
    {
        os.Ap.Passphrase = "short";
        var check = await Find("Network name and password");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("8 to 63 characters", check.Text);
        await check.Fix();
        Assert.Equal("open ms-settings:network-mobilehotspot", Assert.Single(os.Calls));
    }

    [Fact]
    public async Task UnsupportedWpa3FallsBackToWpa2()
    {
        os.Ap.Security = "Wpa3";
        var check = await Find("Network name and password");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("WPA3 security", check.Text);
        Assert.Null(await check.Fix());
        Assert.Equal("Wpa2", os.Ap.Security);
    }

    [Fact]
    public async Task DeviceSupportForWpa3IsNotGuessed()
    {
        os.Ap.Security = "Wpa3";
        os.Ap.Securities = new[] { "Wpa2", "Wpa3TransitionMode", "Wpa3" };
        var check = await Find("Network name and password");
        Assert.Equal(Verdict.Pass, check.Verdict);
        Assert.Contains("can't be checked", check.Text);
    }

    [Theory]
    [InlineData(0, null, "Enabled", "device management", "workplace")]
    [InlineData(null, 0, "Enabled", "Group Policy", "workplace")]
    [InlineData(null, null, "DisabledByGroupPolicy", "Group Policy", "workplace")]
    [InlineData(null, null, "DisabledByOperator", "carrier", "network-cellular")]
    [InlineData(null, null, "DisabledByRequiredAppNotInstalled", "app", "network-cellular")]
    [InlineData(null, null, "DisabledBySku", "edition of Windows", "about")]
    [InlineData(null, null, "DisabledByHardwareLimitation", "driver",
        "windowsupdate-optionalupdates")]
    [InlineData(null, null, "OtherRestriction", "Try another network", "network-status")]
    public async Task BlockedSharingIsExplainedWithoutAWorkaround(int? mdm, int? policy,
        string capability, string text, string page)
    {
        os.Policy = new PolicyInfo { MdmInternetSharing = mdm, ShowSharedAccessUi = policy };
        os.SourceList[0].Capability = capability;
        var check = await Find("Sharing allowed");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains(text, check.Text);
        await check.Fix();
        Assert.Equal("open ms-settings:" + page, Assert.Single(os.Calls));
    }

    [Theory]
    [InlineData("192.168.137.20/24", true)]
    [InlineData("192.168.5.10/16", true)]
    [InlineData("192.168.137.1/24", true)]
    [InlineData("192.168.138.4/24", false)]
    [InlineData("10.0.0.5/8", false)]
    public async Task AnUpstreamNetworkInTheHotspotRangeIsExplained(string address, bool clash)
    {
        os.InterfaceList[0].Addresses = new[] { address };
        var check = await Find("Address range");
        Assert.Equal(clash ? Verdict.Fail : Verdict.Pass, check.Verdict);
        if (!clash) { Assert.Null(check.Fix); return; }
        await check.Fix();
        Assert.Equal("open ms-settings:network-status", Assert.Single(os.Calls));
    }

    [Theory]
    [InlineData("192.168.137.1")]
    [InlineData("10.7.8.1")]
    public async Task RunningIcsGatewayWithAnOrdinaryWifiNameDoesNotClash(string gateway)
    {
        os.TetherNow.State = TetherState.On;
        os.DhcpBinding = os.Gateway = gateway;
        os.InterfaceList[0].Addresses = new[] { "192.168.4.20/22" };
        os.InterfaceList.Add(new SourceInfo { Name = "Wi-Fi 2", LocalWifiGateway = true,
            Description = "Wireless LAN adapter #2", Addresses = new[] { gateway + "/24" } });
        var check = await Find("Address range");
        Assert.Equal(Verdict.Pass, check.Verdict);
        Assert.Null(check.Fix);
        Assert.Contains("own gateway", check.Text);
        os.InterfaceList.Add(new SourceInfo { Name = "VPN", Addresses = new[] { gateway + "/16" } });
        var clash = await Find("Address range");
        Assert.Equal(Verdict.Fail, clash.Verdict);
        Assert.StartsWith("VPN", clash.Text);
    }

    [Theory]
    [InlineData(false, true, "192.168.137.1", "192.168.137.1/24")]
    [InlineData(true, false, "192.168.137.1", "192.168.137.1/24")]
    [InlineData(true, true, "192.168.9.1", "192.168.137.1/24")]
    [InlineData(true, true, null, "192.168.137.1/24")]
    [InlineData(true, true, "192.168.137.1", "192.168.137.1/16")]
    public async Task SameAddressAloneNeverProvesHotspotOwnership(bool on, bool local,
        string dhcp, string address)
    {
        os.TetherNow.State = on ? TetherState.On : TetherState.Off;
        os.DhcpBinding = dhcp;
        os.InterfaceList.Add(new SourceInfo { Name = "Wi-Fi 2", LocalWifiGateway = local,
            Addresses = new[] { address } });
        Assert.Equal(Verdict.Fail, (await Find("Address range")).Verdict);
    }

    [Fact]
    public async Task AnotherOverlappingBindingOnTheSameAdapterStillClashes()
    {
        os.TetherNow.State = TetherState.On;
        os.DhcpBinding = os.Gateway;
        os.InterfaceList.Add(new SourceInfo { Name = "Wi-Fi 2", LocalWifiGateway = true,
            Addresses = new[] { os.Gateway + "/24", "192.168.137.10/24" } });
        Assert.Equal(Verdict.Fail, (await Find("Address range")).Verdict);
    }

    // A virtual switch has no connection profile, but its addresses still clash.
    [Fact]
    public async Task AnInterfaceWithoutAConnectionInTheHotspotRangeIsExplained()
    {
        os.InterfaceList.Add(new SourceInfo
        {
            Id = "{hyper-v}", Name = "vEthernet (Default Switch)",
            Description = "Hyper-V Virtual Ethernet Adapter",
            Addresses = new[] { "192.168.137.5/24" }
        });
        var check = await Find("Address range");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.StartsWith("vEthernet (Default Switch)", check.Text);
    }

    [Fact]
    public async Task UnansweredLookupsNameTheSecuritySoftware()
    {
        os.TetherNow.State = TetherState.On;
        os.Dns = false;
        os.FirewallList.Add("Contoso Firewall");
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("(found: Contoso Firewall)", check.Text);
        await check.Fix();
        Assert.Equal("open windowsdefender://network/", Assert.Single(os.Calls));
    }

    [Fact]
    public async Task ADeviceWithoutAnAddressSuggestsBlockedDhcp()
    {
        os.TetherNow.State = TetherState.On;
        os.ClientList.Add(new ClientInfo { Mac = "aa-bb", Name = "phone" });
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains("allow DHCP", check.Text);
        await check.Fix();
        Assert.Equal("open windowsdefender://network/", Assert.Single(os.Calls));
    }

    // A self-assigned address, or one from another network, isn't one the hotspot gave.
    [Theory]
    [InlineData("169.254.10.5")]
    [InlineData("10.0.0.5")]
    public async Task ADeviceWithAnAddressTheHotspotDidntGiveSuggestsBlockedDhcp(string address)
    {
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = 1;
        os.ClientList.Add(new ClientInfo { Mac = "aa-bb", Name = "phone", Address = address });
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains("allow DHCP", check.Text);
    }

    [Fact]
    public async Task DevicesWindowsCountsButDoesntListArentCalledFine()
    {
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = 2;
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.Contains("2 devices", check.Text);
    }

    [Fact]
    public async Task LookupsAreCheckedEvenWhenSecuritySoftwareCantBeListed()
    {
        os.TetherNow.State = TetherState.On;
        os.Dns = false;
        os.FirewallsFail = true;
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("(DNS)", check.Text);
    }

    // DNS is asked from this PC, and DHCP only seen from the devices' addresses.
    [Theory]
    [InlineData(0, "this PC answers name lookups (DNS) on the hotspot network")]
    [InlineData(1, "Devices get addresses from the hotspot, and this PC answers")]
    public async Task WorkingLookupsSayWhatWasChecked(int devices, string text)
    {
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = devices;
        if (devices > 0)
        {
            os.ClientList.Add(new ClientInfo { Mac = "aa-bb", Address = "192.168.137.20" });
        }
        var check = await Find("Addresses and name lookups");
        Assert.Equal(Verdict.Pass, check.Verdict);
        Assert.Contains(text, check.Text);
    }

    [Fact]
    public async Task LookupsAreOnlyCheckedWhileTheHotspotIsOn()
    {
        os.Dns = false;
        Assert.Equal(Verdict.Skipped, (await Find("Addresses and name lookups")).Verdict);
    }

    [Fact]
    public async Task AFullHotspotShowsTheLimit()
    {
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = 8;
        var check = await Find("Connected devices");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains("8 of 8 devices", check.Text);
        await check.Fix();
        Assert.Equal("open ms-settings:network-mobilehotspot", Assert.Single(os.Calls));
    }

    [Fact]
    public async Task DevicesWindowsCantListAffectOnlyTheCheckThatNeedsThem()
    {
        os.TetherNow.State = TetherState.On;
        os.ClientsFail = true;
        var checks = await Diagnostics.Run(os, hotspot);
        var traffic = checks.Single(c => c.Name == "Addresses and name lookups");
        Assert.Equal(Verdict.CantCheck, traffic.Verdict);
        Assert.Contains("The device left.", traffic.Text);
        os.ClientsFail = false;
        var working = await Diagnostics.Run(os, hotspot);
        Assert.Equal(new[] { traffic.Name }, checks.Zip(working, (a, b) => a.Verdict == b.Verdict &&
            a.Text == b.Text ? null : a.Name).Where(n => n != null));
    }

    // Windows read the hotspot as on, but not how many devices are on it.
    [Fact]
    public async Task ADeviceCountWindowsCantReadIsntShownAsANumber()
    {
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = -1;
        var check = await Find("Connected devices");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.DoesNotContain("-1", check.Text);
    }

    [Theory]
    [InlineData("Variable", false, false, "is set as metered")]
    [InlineData("Unrestricted", true, true, "You're roaming")]
    [InlineData("Unknown", false, false, "Windows doesn't say whether")]
    public async Task AMeteredConnectionWarnsAboutData(string cost, bool cellular, bool roaming,
        string text)
    {
        os.SourceList[0].Cost = cost;
        os.SourceList[0].Cellular = cellular;
        os.SourceList[0].Roaming = roaming;
        var check = await Find("Data costs");
        Assert.Equal(Verdict.Warn, check.Verdict);
        Assert.Contains(text, check.Text);
        await check.Fix();
        Assert.Equal("open ms-settings:network-" + (cellular ? "cellular" : "status"),
            Assert.Single(os.Calls));
    }

    [Fact]
    public async Task TheSettingsPageCanBeOpenedButNotChecked()
    {
        var check = await Find("Mobile hotspot settings page");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        await check.Fix();
        Assert.Equal(new[] { "open ms-settings:network-mobilehotspot" }, os.Calls);
    }

    [Fact]
    public async Task TheSettingsPageNeedsTheAdapterAndServices()
    {
        os.Services["icssvc"].StartMode = "disabled";
        var check = await Find("Mobile hotspot settings page");
        Assert.Equal(Verdict.Fail, check.Verdict);
        await check.Fix();
        Assert.Equal("open ms-settings:network-mobilehotspot", Assert.Single(os.Calls));
    }

    [Fact]
    public async Task MissingRadioAndServicesHaveActionsAndNeverTryToStartAbsentServices()
    {
        os.Radio.Present = false;
        os.Services.Clear();
        var problems = (await Diagnostics.Run(os, hotspot)).Where(c => c.Problem).ToList();
        Assert.Equal(6, problems.Count);
        foreach (var check in problems) { await check.Fix(); }
        Assert.EndsWith("devmgmt.msc", os.Calls.First());
        Assert.Equal(4, os.Calls.Count(c => c == "open ms-settings:recovery"));
        Assert.Equal("open ms-settings:network-mobilehotspot", os.Calls.Last());
    }

    [Fact]
    public async Task ADeclinedUacPromptSaysNothingChanged()
    {
        os.Services["icssvc"].StartMode = "disabled";
        os.ElevateResult = null;
        var check = await Find("Mobile Hotspot service");
        Assert.Equal("You declined the administrator prompt, so nothing was changed.",
            await check.Fix());
    }

    [Fact]
    public async Task AStandardUserIsToldFixesAskFirst()
    {
        Assert.Contains("ask Windows for permission", (await Find("Permissions")).Text);
    }
}

// What the main window's drop-down lists offer.
public class ChoiceTests
{
    static string[] Texts(IEnumerable<Choice> choices) => choices.Select(c => c.Text).ToArray();

    readonly List<SourceInfo> sources = new FakeWindows().SourceList;

    public ChoiceTests()
    {
        sources.Add(new SourceInfo
        {
            Id = "{vpn}", Name = "Surfshark", Description = "Surfshark WireGuard",
            Internet = true
        });
        sources.Add(new SourceInfo { Id = "{wsl}", Name = "vEthernet (WSL)" });
    }

    [Fact]
    public void ConnectionsStartWithAutomaticAndSayWhatMakesOnePoor()
    {
        var choices = HotspotForm.SourceChoices(sources, "{vpn}", null);
        Assert.Equal(new[]
        {
            "Automatic: Ethernet (Realtek PCIe GbE)",
            "Ethernet (Realtek PCIe GbE)",
            "Surfshark (Surfshark WireGuard), a VPN or virtual adapter",
            "vEthernet (WSL), a VPN or virtual adapter, no internet"
        }, Texts(choices));
        Assert.Equal(new[] { null, "{eth}", "{vpn}", "{wsl}" }, choices.Select(c => c.Id));
    }

    [Fact]
    public void ARememberedConnectionThatIsntConnectedStaysListed()
    {
        var choices = HotspotForm.SourceChoices(sources, "{eth}", "{gone}");
        Assert.Equal("{gone}", choices.Last().Id);
        Assert.Equal("Your earlier choice, not connected now", choices.Last().Text);
        Assert.Equal(4, HotspotForm.SourceChoices(sources, "{eth}", "{vpn}").Count);
    }

    [Fact]
    public void WithNothingToShareAutomaticNamesNothing()
    {
        Assert.Equal("Automatic",
            HotspotForm.SourceChoices(sources.Skip(2).ToList(), null, null)[0].Text);
    }

    [Theory]
    [InlineData("Auto", "Any band|2.4 GHz|5 GHz")]
    [InlineData("SixGigahertz", "Any band|2.4 GHz|5 GHz|6 GHz (not supported)")]
    public void BandsAreTheSupportedOnesAndTheOneSet(string band, string texts)
    {
        var ap = new FakeWindows().Ap;
        ap.Band = band;
        Assert.Equal(texts.Split('|'), Texts(HotspotForm.BandChoices(ap)));
    }

    [Fact]
    public void WhenWindowsCantListBandsTheUsualOnesAreOffered()
    {
        var ap = new AccessPoint { Band = "FiveGigahertz" };
        var choices = HotspotForm.BandChoices(ap);
        Assert.Equal(new[] { "Any band", "2.4 GHz", "5 GHz" }, Texts(choices));
        Assert.Equal(new[] { "Auto", "TwoPointFourGigahertz", "FiveGigahertz" },
            choices.Select(c => c.Id));
    }

    [Theory]
    [InlineData("Wpa2|Wpa3TransitionMode|Wpa3", "Wpa2", "WPA2|WPA3/WPA2|WPA3")]
    [InlineData("Wpa2", "Wpa3", "WPA2|WPA3 (not supported)")]
    public void SecurityTypesAreTheSupportedOnesAndTheOneSet(string supported, string set,
        string texts)
    {
        var ap = new AccessPoint { Securities = supported.Split('|'), Security = set };
        Assert.Equal(texts.Split('|'), Texts(HotspotForm.SecurityChoices(ap)));
    }

    [Fact]
    public void BeforeWindows11NoSecurityTypeIsOffered()
    {
        Assert.Empty(HotspotForm.SecurityChoices(new AccessPoint()));
    }
}

// The Diagnose window, read through its controls as a user would see them.
[Collection("WinForms")]
public class DiagnoseFormTests
{
    readonly FakeWindows os = new FakeWindows();
    readonly HotspotController hotspot;

    public DiagnoseFormTests()
    {
        hotspot = new HotspotController(os, new FakeClock());
    }

    static List<Control> Rows(Form form) =>
        form.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<ResultList>()
            .Single().Controls.Cast<Control>().ToList();

    static string Summary(Form form) => form.Controls.OfType<TableLayoutPanel>().Single()
        .Controls.OfType<Label>().Single().Text;

    static Button FixAll(Form form) => form.Controls.OfType<TableLayoutPanel>().Single()
        .Controls.OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.OfType<Button>())
        .Single(b => b.Text == "&Fix all");

    [Fact]
    public async Task AFailedReadLeavesDiagnoseUsable()
    {
        os.ReadError = new TimeoutException("Reading from Windows took longer than 120 s.");
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Assert.Contains("took longer than 120 s", Summary(form));
            Assert.True(form.Controls.OfType<TableLayoutPanel>().Single().Controls
                .OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.OfType<Button>())
                .Single(b => b.Text == "&Check again").Enabled);
            os.ReadError = null;
            await form.Run(null);
            Assert.Equal("No problems found.", Summary(form));
        }
    }

    [Fact]
    public async Task PhoneVisibilityRepairRunsOnlyWhenSelectedAndConfirmed()
    {
        os.TetherNow.State = TetherState.On;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Assert.Contains(Rows(form), c => c.Text == "Use 2.4 GHz");
            await form.Fix();
            var check = (await Diagnostics.Run(os, hotspot)).Single(c => c.Mode == 8);
            form.Confirm = (message, driver) => DialogResult.Cancel;
            await form.Fix(check);
            Assert.Empty(os.Calls);
            form.Confirm = (message, driver) => DialogResult.OK;
            await form.Fix(check);
            Assert.Equal("TwoPointFourGigahertz", os.Ap.Band);
            Assert.Equal(TetherState.On, os.TetherNow.State);
            Assert.Contains(Rows(form), c => c.Text.Contains("Refresh Wi-Fi on your phone"));
        }
    }

    [Fact]
    public async Task FixAllIgnoresUncertainChecksAndIsDisabledWithoutProblems()
    {
        os.PowerManagement = "unknown";
        os.Radio.Allowed = false;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Assert.False(FixAll(form).Enabled);
            await form.Fix();
            Assert.Empty(os.Calls);
        }
    }

    [Fact]
    public async Task OneSummaryCanCancelEveryChangeBeforeElevation()
    {
        os.PowerManagement = "allowed";
        os.Ap.Band = "SixGigahertz";
        os.Startup = false;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            int prompts = 0;
            form.Confirm = (text, driver) =>
            {
                prompts++;
                Assert.False(driver);
                Assert.Contains("Stop Windows turning it off", text);
                Assert.Contains("Use any band", text);
                Assert.Contains("Start at sign-in", text);
                Assert.Contains("disconnect", text);
                return DialogResult.Cancel;
            };
            await form.Fix();
            Assert.Equal(1, prompts);
            Assert.Empty(os.Calls);
            Assert.True(FixAll(form).Enabled);
        }
    }

    [Fact]
    public async Task FixAllOrdersAndBatchesOperationsAndRechecksEveryResult()
    {
        os.ExecuteAdmin = true;
        await os.FailStart(hotspot);
        os.Adapter.Problem = 43;
        os.PowerManagement = "allowed";
        os.Radio.On = false;
        foreach (string name in new[] { "SharedAccess", "wlansvc", "icssvc" })
        {
            os.Services[name].StartMode = "disabled";
        }
        os.Services["ipnat"].ExitCode = 31;
        os.Ap.Band = "SixGigahertz";
        os.Ap.Security = "Wpa3";
        os.PowerSavingOn = true;
        os.Startup = false;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            int prompts = 0;
            form.Confirm = (text, driver) =>
            {
                prompts++;
                Assert.True(driver);
                Assert.Contains("Restart the internet sharing driver", text);
                Assert.Contains("Use WPA2", text);
                Assert.Contains("Open the page", text);
                return DialogResult.Yes;
            };
            var gate = os.StartGate = new TaskCompletionSource<bool>();
            var run = form.Fix();
            Assert.False(FixAll(form).Enabled);
            Assert.Contains("testing hotspot startup", Summary(form));
            await form.Fix();
            await hotspot.Poll();
            gate.SetResult(true);
            await run;
            Assert.Equal(1, prompts);
            Assert.Equal("elevate adapter-power; device-restart; service:wlansvc; " +
                "service:SharedAccess; service:icssvc; driver-restart:ipnat",
                Assert.Single(os.Calls, c => c.StartsWith("elevate ")));
            Assert.Single(os.Calls, c => c == "restart-device");
            Assert.True(os.Calls.IndexOf("start-service ipnat") < os.Calls.IndexOf("radio on"));
            Assert.True(os.Calls.IndexOf("radio on") < os.Calls.IndexOf("power-saving False"));
            Assert.Single(os.Calls, c => c.StartsWith("write-ap "));
            Assert.Equal("Auto", os.Ap.Band);
            Assert.Equal("Wpa2", os.Ap.Security);
            Assert.Equal(new[] { "startup True", "start {eth}", "stop",
                "open ms-settings:network-mobilehotspot" }, os.Calls.Skip(os.Calls.Count - 4));
            Assert.DoesNotContain("restart-pc", os.Calls);
            Assert.False(FixAll(form).Enabled);
            Assert.Equal("No problems found.", Summary(form));
            Assert.Contains(Rows(form), c => c.Text.Contains("Turn on Wi-Fi - Fixed."));
            Assert.Contains(Rows(form), c => c.Text.Contains("Opened for review"));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyAnApprovedAndStillNecessaryRestartRunsLast(bool approve, bool decline)
    {
        os.ExecuteAdmin = !decline;
        os.ElevateResult = null;
        os.DriverStuck = true;
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        os.Startup = false;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            int prompts = 0;
            form.Confirm = (text, driver) =>
            {
                prompts++;
                Assert.True(driver);
                return approve ? DialogResult.Yes : DialogResult.OK;
            };
            await form.Fix();
            Assert.Equal(1, prompts);
            Assert.True(os.Startup);
            Assert.Equal(approve && !decline, os.Calls.Contains("restart-pc"));
            if (approve && !decline) { Assert.Equal("restart-pc", os.Calls.Last()); }
            if (decline)
            {
                Assert.Contains(Rows(form), c => c.Text.Contains("permission declined"));
                Assert.DoesNotContain(Rows(form), c => c.Text == "Restart the PC");
                return;
            }
            Assert.Contains("A PC restart is needed", Summary(form));
            Assert.Contains("Fast Startup", Summary(form));
            Assert.Contains(Rows(form), c => c.Text == "Restart the PC");
            Assert.Contains(Rows(form), c => c.Text == "Problem: Internet sharing driver");
        }
    }

    [Fact]
    public async Task IndividualDriverFixRequiresConsentAndOffersAnExplicitRestartOnFailure()
    {
        os.ExecuteAdmin = true;
        os.RefuseStart = "ipnat";
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            int prompts = 0;
            form.Confirm = (text, driver) =>
            {
                prompts++;
                Assert.True(driver);
                Assert.Contains("disconnect", text);
                return DialogResult.OK;
            };
            Click(form, "Restart the internet sharing driver");
            Assert.Equal(1, prompts);
            Assert.DoesNotContain("restart-pc", os.Calls);
            Assert.Contains("A PC restart is needed", Summary(form));
            form.Confirm = (_, driver) => DialogResult.Cancel;
            Click(form, "Restart the PC");
            Assert.DoesNotContain("restart-pc", os.Calls);
            form.Confirm = (_, driver) => DialogResult.OK;
            Click(form, "Restart the PC");
            Assert.Equal("restart-pc", os.Calls.Last());
        }
    }

    [Fact]
    public async Task RestartRequiresAFreshSuccessfulFinalCheck()
    {
        os.Services["ipnat"].ExitCode = 31;
        os.UnloadFailed = true;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            form.Confirm = (_, driver) =>
            {
                os.ReadError = new TimeoutException();
                return DialogResult.OK;
            };
            await form.Fix();
            Assert.DoesNotContain("restart-pc", os.Calls);
            Assert.Contains("Restart canceled", Summary(form));
        }
    }

    // Windows logged that ipnat failed to unload since it started.
    [Fact]
    public async Task ADriverThatFailedToUnloadIsOfferedOnlyARestartLast()
    {
        os.Services["ipnat"].ExitCode = 31;
        os.UnloadFailed = true;
        os.Startup = false;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Assert.Contains(Rows(form), c => c.Text == "Problem: Internet sharing driver");
            Assert.Contains(Rows(form), c => c.Text.Contains("Fast Startup"));
            Assert.Contains(Rows(form), c => c.Text == "Restart the PC");
            Assert.DoesNotContain(Rows(form), c => c.Text == "Restart the internet sharing driver");
            form.Confirm = (text, driver) =>
            {
                Assert.False(driver);
                Assert.Contains("Internet sharing driver - Restart the PC", text);
                Assert.Contains("Save your work", text);
                return DialogResult.OK;
            };
            await form.Fix();
            Assert.DoesNotContain(os.Calls, c => c.StartsWith("elevate "));
            Assert.Equal("startup True", os.Calls.First());
            Assert.Equal("restart-pc", os.Calls.Last());
        }
    }

    // A page opened just before the PC restarts would close with it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoSettingsPageOpensJustBeforeThePcRestarts(bool afterDriverRepair)
    {
        os.ExecuteAdmin = true;
        os.Services["ipnat"].ExitCode = 31;
        if (afterDriverRepair)
        {
            os.DriverStuck = true;
            await os.FailStart(hotspot);
        }
        else
        {
            os.UnloadFailed = true;
        }
        os.Services["icssvc"].StartMode = "disabled";
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            form.Confirm = (text, driver) => driver ? DialogResult.Yes : DialogResult.OK;
            await form.Fix();
            Assert.DoesNotContain(os.Calls, c => c.StartsWith("open "));
            Assert.Equal("restart-pc", os.Calls.Last());
            Assert.Contains(Rows(form), c => c.Text.Contains("Open the page - Not opened"));
        }
    }

    [Fact]
    public async Task ADriverThatWontStartAfterAFailedHotspotStartNeedsARestart()
    {
        os.ExecuteAdmin = true;
        os.DriverStuck = true;
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            form.Confirm = (text, driver) => DialogResult.OK;
            Click(form, "Restart the internet sharing driver");
            Assert.Contains("elevate driver-restart:ipnat", os.Calls);
            Assert.Contains("A PC restart is needed", Summary(form));
            // Checked again later, it's still stuck, and restarting the driver can't help.
            await form.Run(null);
            Assert.Contains(Rows(form), c => c.Text == "Restart the PC");
            Assert.DoesNotContain(Rows(form), c => c.Text == "Restart the internet sharing driver");
            form.Confirm = (text, driver) =>
            {
                Assert.False(driver);
                return DialogResult.Cancel;
            };
            await form.Fix();
            Assert.DoesNotContain("restart-pc", os.Calls);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("adapter")]
    // The same Wi-Fi adapter joined another metered network.
    [InlineData("network")]
    [InlineData("over the limit")]
    public async Task MeteredTestConsentIsLimitedToTheConnectionInTheSummary(string change)
    {
        os.ExecuteAdmin = true;
        await os.FailStart(hotspot);
        os.SourceList[0].Cost = "Fixed";
        os.Services["ipnat"].ExitCode = 31;
        int questions = 0;
        hotspot.Ask = _ => { questions++; return Task.FromResult(false); };
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            form.Confirm = (message, driver) =>
            {
                questions++;
                Assert.Contains("use your data allowance", message);
                if (change == "adapter")
                {
                    os.SourceList[0] = new SourceInfo
                    {
                        Id = "{mobile}", Internet = true, Cellular = true, Hardware = true
                    };
                    os.InternetId = "{mobile}";
                }
                os.SourceList[0].NetworkId = change == "network" ? "{cafe}" :
                    os.SourceList[0].NetworkId;
                os.SourceList[0].OverDataLimit = change == "over the limit";
                return DialogResult.Yes;
            };
            await form.Fix();
            Assert.Equal(1, questions);
            Assert.Equal(change == "", os.Calls.Contains("start {eth}"));
            Assert.DoesNotContain("start {mobile}", os.Calls);
            Assert.DoesNotContain("restart-pc", os.Calls);
            Assert.Empty(os.Settings);
        }
    }

    [Fact]
    public async Task FixAllOpensSharedManualDestinationsOnlyOnceAfterRepairs()
    {
        os.Radio.On = false;
        os.Ap.Passphrase = "short";
        os.Services["icssvc"].StartMode = "disabled";
        os.TetherNow.State = TetherState.On;
        os.TetherNow.Clients = 8;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            form.Confirm = (_, driver) => DialogResult.OK;
            await form.Fix();
            Assert.Equal(new[] { "radio on", "elevate service:icssvc",
                "open ms-settings:network-mobilehotspot" }, os.Calls);
            Assert.True(FixAll(form).Enabled);
        }
    }

    [Fact]
    public async Task ARecoveredDriverAndHotspotCancelThePendingRestartAtRecheck()
    {
        os.Services["ipnat"].ExitCode = 31;
        await os.FailStart(hotspot);
        var fixes = (await Diagnostics.Run(os, hotspot)).Where(c => c.Driver).ToList();
        await hotspot.Repair(fixes, _ => { });
        var driver = Assert.Single(fixes);
        Assert.True(driver.NeedsRestart);
        // Windows finally finishes starting both after the initial failure.
        os.Services["ipnat"].Running = true;
        os.Services["ipnat"].ExitCode = 0;
        os.TetherNow.State = TetherState.On;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(driver.Error, fixes);
            Assert.False(driver.NeedsRestart);
            Assert.Equal("No problems found.", Summary(form));
            Assert.DoesNotContain(Rows(form), c => c.Text == "Restart the PC");
        }
    }

    [Fact]
    public async Task AFailedOperationIsReportedOnlyForTheAffectedRowsAndDoesNotStopTheRest()
    {
        os.Services["icssvc"].StartMode = "disabled";
        os.Services["SharedAccess"].StartMode = "disabled";
        os.RefuseStart = "icssvc";
        os.ExecuteAdmin = true;
        os.PowerSavingOn = true;
        os.OpenFails = true;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            form.Confirm = (_, driver) => DialogResult.OK;
            await form.Fix();
            Assert.Single(Rows(form), c => c.Text.Contains("Windows didn't allow"));
            Assert.Contains(Rows(form), c => c.Text.Contains("Turn the service back on - Fixed."));
            Assert.Contains(Rows(form), c => c.Text.Contains("The fix didn't work"));
            Assert.False(os.PowerSavingOn);
        }
    }

    // A click without showing the window, which would take the user's focus.
    static void Click(Form form, string text)
    {
        var button = Rows(form).OfType<Button>().Single(b => b.Text == text);
        typeof(Button).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(button, new object[] { EventArgs.Empty });
    }

    [Fact]
    public async Task EveryCheckIsListedWithAFixButtonUnderEachProblemItCanFix()
    {
        os.Radio.On = false;
        os.Services["icssvc"].StartMode = "disabled";
        os.PowerSavingOn = true;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            var checks = await Diagnostics.Run(os, hotspot);
            var headings = Rows(form).Where(r => r.Font.Name.EndsWith("Semibold"))
                .Select(r => r.Text).ToList();
            Assert.Equal(checks.Count, headings.Count);
            // Problems first, then warnings, then the rest in check order.
            Assert.Equal(new[]
            {
                "Problem: Wi-Fi", "Problem: Mobile Hotspot service",
                "Problem: Mobile hotspot settings page", "Warning: Hotspot power saving",
                "OK: Wi-Fi adapter"
            }, headings.Take(5));
            var rows = Rows(form).Select(r => r.Text).ToList();
            Assert.Equal(new[] { "Problem: Wi-Fi", "Wi-Fi is off.", "Turn on Wi-Fi" },
                rows.Take(3));
            Assert.Equal(checks.Where(c => c.Fix != null).Select(c => c.FixLabel).OrderBy(t => t),
                Rows(form).OfType<Button>().Select(b => b.Text).OrderBy(t => t));
            Assert.Equal("Found 3 problems and 1 warning.", Summary(form));
        }
    }

    [Fact]
    public async Task AFixRunsThenEveryCheckRunsAgain()
    {
        os.Radio.On = false;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Click(form, "Turn on Wi-Fi");
            Assert.Equal(new[] { "radio on" }, os.Calls);
            Assert.Contains("OK: Wi-Fi", Rows(form).Select(r => r.Text));
            Assert.Equal("No problems found.", Summary(form));
            Assert.Equal(new[]
            {
                "Diagnose: Problem: Wi-Fi.", "Fix for Wi-Fi: done.",
                "Diagnose: no problems."
            }, os.LogLines);
        }
    }

    [Fact]
    public async Task ADeclinedPermissionPromptIsSaid()
    {
        os.Services["icssvc"].StartMode = "disabled";
        os.ElevateResult = null;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Click(form, "Turn the service back on");
            Assert.Equal("You declined the administrator prompt, so nothing was changed.",
                Summary(form));
            Assert.Contains("Problem: Mobile Hotspot service", Rows(form).Select(r => r.Text));
        }
    }

    [Fact]
    public async Task AFixThatFailsIsSaid()
    {
        os.OpenFails = true;
        using (var form = new DiagnoseForm(os, hotspot))
        {
            await form.Run(null);
            Click(form, "Open the page");
            Assert.Equal("The fix didn't work: The system cannot find the file specified",
                Summary(form));
        }
    }
}

// The log file and the support bundle, in a folder of their own.
public class SupportTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "OneClickHotspot.Tests." +
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, true);
        }
        else if (File.Exists(dir))
        {
            File.Delete(dir);
        }
    }

    [Fact]
    public void RedactHidesTheNetworkNamePasswordAndAddresses()
    {
        string text = "MyHotspot password123 aa:bb:cc:00:11:22 AA-BB-CC-00-11-22 aabbcc001122 " +
            "192.168.137.23 fe80::1c2b:3d4e:5f60:7182%12 2001:db8:85a3:0:0:8a2e:370:7334 ::1";
        Assert.Equal("[network name] [password] [MAC address] [MAC address] [MAC address] " +
            "[IPv4 address] [IPv6 address] [IPv6 address] [IPv6 address]",
            Support.Redact(text, new[] { "MyHotspot" }, "password123"));
    }

    [Fact]
    public void RedactKeepsTimesVersionsIdsAndWordsContainingTheName()
    {
        string text = "2026-12-10 07:53:12  Status: On; driver version 23.40.0.4; adapter " +
            "{4d36e972-e325-11ce-bfc1-08002be10318}; Home";
        Assert.Equal(text, Support.Redact(text, new[] { "Hom" }, null));
    }

    [Fact]
    public void AFullLogMovesToTheOldFileSoTwoFilesAtMostAreKept()
    {
        string log = Path.Combine(dir, Support.LogName);
        string old = Path.Combine(dir, Support.OldLogName);
        string line = new string('x', 1000);
        foreach (string last in new[] { "next", "last" })
        {
            for (int i = 0; !File.Exists(log) || new FileInfo(log).Length < Support.LogLimit; i++)
            {
                Assert.True(i <= Support.LogLimit / line.Length, "Log stopped growing.");
                Support.Append(dir, line);
            }
            Support.Append(dir, last);
            Assert.EndsWith("  " + last, File.ReadAllLines(log).Single());
            Assert.True(new FileInfo(old).Length >= Support.LogLimit);
        }
        Assert.EndsWith("  next", File.ReadAllLines(old)[0]);
        Assert.Equal(2, Directory.GetFiles(dir).Length);
    }

    [Fact]
    public void ALogThatCantBeWrittenDoesntStopTheApp()
    {
        // A file where the folder should be.
        File.WriteAllText(dir, "");
        Support.Append(dir, "Status: On");
    }

    [Fact]
    public async Task TheBundleHoldsTheChecksAndLogWithTheSecretsHidden()
    {
        var os = new FakeWindows { LogDir = dir };
        os.Radio.On = false;
        // Windows names a Wi-Fi connection after its network.
        os.SourceList.Add(new SourceInfo
        {
            Id = "{wifi}", Name = "HomeNet", Description = "Intel Wi-Fi 6 AX201", IanaType = 71,
            Hardware = true, Internet = true, Cost = "Unrestricted"
        });
        Support.Append(dir, "The hotspot shares HomeNet (Intel Wi-Fi 6 AX201).");
        Support.Append(dir, "MyHotspot password123 aa:bb:cc:00:11:22 192.168.137.23");
        Support.Append(dir, "Status: On");
        Support.Append(dir, "Diagnose: Problem: Wi-Fi; Warning: Wi-Fi band.");
        Support.Append(dir, "Fix for Wi-Fi: done.");
        Support.Append(dir, "Status: On with former-credential");
        Support.Append(dir, "Diagnose: Problem: Wi-Fi; Warning: former-network.");
        var checks = await Diagnostics.Run(os, new HotspotController(os, new FakeClock()));
        string path = Path.Combine(dir, "bundle.zip");
        Support.WriteBundle(path, os, checks, new string[0]);
        Dictionary<string, string> files;
        using (var zip = new ZipArchive(File.OpenRead(path)))
        {
            files = zip.Entries.ToDictionary(e => e.FullName,
                e => new StreamReader(e.Open()).ReadToEnd());
        }
        Assert.Equal(new[] { "about.txt", "diagnostics.txt", Support.LogName, "THIRD-PARTY-NOTICES.txt" },
            files.Keys.OrderBy(k => k));
        Assert.Contains("Project Nayuki", files["THIRD-PARTY-NOTICES.txt"]);
        Assert.StartsWith("One Click Hotspot version ", files["about.txt"]);
        Assert.Contains("Problem: Wi-Fi" + Environment.NewLine + "Wi-Fi is off." +
            Environment.NewLine + "Fix offered: Turn on Wi-Fi", files["diagnostics.txt"]);
        Assert.Contains("OK: Wi-Fi adapter", files["diagnostics.txt"]);
        string log = files[Support.LogName];
        Assert.Contains("Status: On" + Environment.NewLine, log);
        Assert.Contains("Diagnose: Problem: Wi-Fi; Warning: Wi-Fi band.", log);
        Assert.EndsWith("Fix for Wi-Fi: done." + Environment.NewLine, log);
        Assert.DoesNotContain("former-", log);
        Assert.DoesNotContain("The hotspot shares", log);
        // The hotspot's range, 192.168.137.x, is the same on every PC and stays.
        string all = string.Join(Environment.NewLine, files.Values);
        foreach (string secret in new[]
        {
            "MyHotspot", "password123", "aa:bb", "192.168.137.23", "192.168.1.20", "HomeNet"
        })
        {
            Assert.DoesNotContain(secret, all);
        }
    }

    [Fact]
    public async Task TheBundleHidesTheNetworksNamedWhenDiagnoseRanThoughTheyreGoneNow()
    {
        var os = new FakeWindows { LogDir = dir, InternetId = "{wifi}" };
        os.SourceList.Add(new SourceInfo
        {
            Id = "{wifi}", Name = "HomeNet", Description = "Intel Wi-Fi 6 AX201", IanaType = 71,
            Hardware = true, Internet = true, Cost = "Unrestricted"
        });
        var names = new List<string>();
        var checks = await Diagnostics.Run(os, new HotspotController(os, new FakeClock()),
            false, names);
        Assert.Contains(checks, c => c.Text.Contains("HomeNet"));
        // The PC moves to another network before the bundle is saved.
        os.SourceList.RemoveAt(os.SourceList.Count - 1);
        os.InternetId = "{eth}";
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "bundle.zip");
        Support.WriteBundle(path, os, checks, names);
        using (var zip = new ZipArchive(File.OpenRead(path)))
        {
            string text = new StreamReader(zip.GetEntry("diagnostics.txt").Open()).ReadToEnd();
            Assert.DoesNotContain("HomeNet", text);
            Assert.Contains("[network name]", text);
        }
    }
}

public class TroubleshootingTests
{
    [Fact]
    public async Task TheGuideHasASectionForEachCheckNamedAndOrderedAsDiagnoseListsThem()
    {
        var os = new FakeWindows();
        var checks = await Diagnostics.Run(os, new HotspotController(os, new FakeClock()));
        var sections = File.ReadLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            "TROUBLESHOOTING.md")).Where(line => line.StartsWith("### "))
            .Select(line => line.Substring(4));
        Assert.Equal(checks.Select(c => c.Name), sections);
    }
}

// Smoke tests of the real Windows layer on this PC. Opt in with ONECLICK_HARDWARE=1.
// They leave the PC as they found it.
public class HardwareTests
{
    readonly ITestOutputHelper output;

    public HardwareTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task ReadsThisPc()
    {
        if (Environment.GetEnvironmentVariable("ONECLICK_HARDWARE") != "1")
        {
            return;
        }
        var os = new WindowsPlatform();
        foreach (var s in os.Sources(true))
        {
            output.WriteLine("source " + s.Name + " | " + s.Description + " iana=" + s.IanaType +
                " hw=" + s.Hardware + " internet=" + s.Internet + " cost=" + s.Cost +
                " cap=" + s.Capability + " band=" + s.WifiBand + " ip=" +
                string.Join(",", s.Addresses));
        }
        output.WriteLine("internet source " + os.InternetSourceId());
        var t = os.Tether();
        output.WriteLine("tether " + t.State + " " + t.Clients + "/" + t.MaxClients);
        var ap = os.ReadAccessPoint();
        output.WriteLine("ap band=" + ap.Band + " bands=" + string.Join(",", ap.Bands) +
            " security=" + ap.Security + " securities=" + string.Join(",", ap.Securities));
        output.WriteLine("clients " + os.Clients().Count);
        output.WriteLine("power saving " + os.PowerSaving());
        var radio = await os.WifiRadio();
        output.WriteLine("radio allowed=" + radio.Allowed + " present=" + radio.Present +
            " on=" + radio.On + " allOff=" + radio.AllOff);
        var adapter = os.WifiAdapter();
        output.WriteLine("adapter " + adapter.Name + " problem=" + adapter.Problem + " driver=" +
            adapter.DriverVersion + " " + adapter.DriverDate);
        output.WriteLine("power mgmt " + os.AdapterPowerManagement(adapter.InstanceId));
        foreach (var name in new[] { "icssvc", "SharedAccess", "wlansvc", "ipnat" })
        {
            var s = os.Service(name);
            output.WriteLine("service " + name + " " + s.Exists + " " + s.StartMode + " running=" +
                s.Running + " exit=" + s.ExitCode);
        }
        output.WriteLine("ipnat failed to unload since boot " + os.NatUnloadFailed());
        var p = os.Policies();
        output.WriteLine("policy mdm=" + p.MdmInternetSharing + " gp=" + p.ShowSharedAccessUi);
        output.WriteLine("gateway " + os.IcsGateway() + " dns=" + os.DnsProbe(os.IcsGateway()));
        output.WriteLine("firewalls " + string.Join(", ", os.Firewalls()));
        output.WriteLine("admin " + os.IsAdmin());
        Assert.NotEqual(TetherState.Unknown, t.State);
    }

    // Every check against this PC. Checks only read, and no fix is run.
    [Fact]
    public async Task DiagnosesThisPc()
    {
        if (Environment.GetEnvironmentVariable("ONECLICK_HARDWARE") != "1")
        {
            return;
        }
        var os = new WindowsPlatform();
        var checks = await Diagnostics.Run(os, new HotspotController(os, new SystemClock()));
        foreach (var c in checks)
        {
            output.WriteLine(c.Mode + " " + c.Name + ": " + c.Verdict + ". " + c.Text +
                (c.Fix == null ? "" : " [" + c.FixLabel + (c.FixNeedsAdmin ? ", UAC]" : "]")));
        }
        Assert.DoesNotContain(checks, c => c.Text.StartsWith("Windows didn't answer"));
    }

    // Start at sign-in through the Run key, and Task Manager turning it off. While on, the
    // entry starts this test host, so it's removed even when the test fails.
    [Fact]
    public void StartAtSignInFollowsTheRunKeyAndTaskManager()
    {
        if (Environment.GetEnvironmentVariable("ONECLICK_HARDWARE") != "1")
        {
            return;
        }
        var user = Microsoft.Win32.Registry.CurrentUser;
        // So the app's own entry can't be overwritten.
        using (var run = user.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        using (var approved = user.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"))
        {
            Assert.Null(run?.GetValue("OneClickHotspot"));
            Assert.Null(approved?.GetValue("OneClickHotspot"));
        }
        var os = WindowsPlatform.ForApp();
        try
        {
            os.SetStartup(true);
            Assert.True(os.StartsAtSignIn());
            using (var approved = user.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"))
            {
                approved.SetValue("OneClickHotspot", new byte[0],
                    Microsoft.Win32.RegistryValueKind.Binary);
                Assert.True(os.StartsAtSignIn());
                approved.SetValue("OneClickHotspot", new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
                Assert.True(os.StartsAtSignIn());
                approved.SetValue("OneClickHotspot", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
            }
            Assert.False(os.StartsAtSignIn());
            os.SetStartup(true);
            Assert.True(os.StartsAtSignIn());
            using (var run = user.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                Assert.Equal("\"" + Application.ExecutablePath + "\" --tray",
                    run.GetValue("OneClickHotspot"));
                run.SetValue("OneClickHotspot", "\"C:\\moved\\OneClickHotspot.exe\" --tray");
            }
            Assert.False(os.StartsAtSignIn());
            os.SetStartup(false);
            Assert.False(os.StartsAtSignIn());
        }
        finally
        {
            os.SetStartup(false);
        }
    }
}
