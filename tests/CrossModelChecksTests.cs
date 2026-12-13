using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using Xunit;
using static WinFormsCollection;

// Independent checks of the Windows 10 1607+ hardening: what the JIT sees before each
// ApiInformation guard, the title-bar fallback, the embedded manifest and a missing band.
public class WinRtJitSafetyTests
{
    const string Operators = "Windows.Networking.NetworkOperators.";

    // Types and members missing before Windows 10 2004 or Windows 11 24H2. A method
    // that names one directly fails to JIT on those builds, before its guard can run.
    static readonly string[] LateTypes =
    {
        Operators + "TetheringWiFiBand", Operators + "TetheringWiFiAuthenticationKind"
    };

    static readonly string[] LateMembers =
    {
        "NetworkOperatorTetheringAccessPointConfiguration.get_Band",
        "NetworkOperatorTetheringAccessPointConfiguration.set_Band",
        "NetworkOperatorTetheringAccessPointConfiguration.IsBandSupported",
        "NetworkOperatorTetheringAccessPointConfiguration.get_AuthenticationKind",
        "NetworkOperatorTetheringAccessPointConfiguration.set_AuthenticationKind",
        "NetworkOperatorTetheringAccessPointConfiguration.IsAuthenticationKindSupported",
        "NetworkOperatorTetheringManager.IsNoConnectionsTimeoutEnabled",
        "NetworkOperatorTetheringManager.EnableNoConnectionsTimeoutAsync",
        "NetworkOperatorTetheringManager.DisableNoConnectionsTimeoutAsync"
    };

    static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null))
        .ToDictionary(o => o.Value);

    struct Instruction
    {
        public int Offset;
        public OpCode Op;
        public object Operand;
    }

    static List<Instruction> Decode(MethodBase method)
    {
        var il = method.GetMethodBody().GetILAsByteArray();
        var typeArgs = method.DeclaringType.IsGenericType ?
            method.DeclaringType.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var list = new List<Instruction>();
        int i = 0;
        while (i < il.Length)
        {
            int start = i;
            short value = il[i++];
            if (value == 0xFE)
            {
                value = unchecked((short)(0xFE00 | il[i++]));
            }
            var op = OpCodesByValue[value];
            object operand = null;
            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    i += 1;
                    break;
                case OperandType.InlineVar:
                    i += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    i += 8;
                    break;
                case OperandType.InlineSwitch:
                    i += 4 + 4 * BitConverter.ToInt32(il, i);
                    break;
                case OperandType.InlineString:
                    operand = method.Module.ResolveString(BitConverter.ToInt32(il, i));
                    i += 4;
                    break;
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                    // Resolving loads the metadata, as the JIT would; on this PC every
                    // contract exists, so resolution itself must succeed.
                    operand = method.Module.ResolveMember(BitConverter.ToInt32(il, i),
                        typeArgs, methodArgs);
                    i += 4;
                    break;
                default:
                    i += 4;
                    break;
            }
            list.Add(new Instruction { Offset = start, Op = op, Operand = operand });
        }
        return list;
    }

    static IEnumerable<Type> Expand(Type type)
    {
        if (type == null) { yield break; }
        while (type.HasElementType) { type = type.GetElementType(); }
        yield return type;
        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments().SelectMany(Expand))
            {
                yield return arg;
            }
        }
    }

    // Every type and member the JIT must resolve to compile the method: tokens, their
    // signatures, locals, and the fields of closures it allocates.
    static (HashSet<string> Types, HashSet<string> Members) JitView(MethodBase method)
    {
        var types = new HashSet<string>();
        var members = new HashSet<string>();
        void AddType(Type t)
        {
            foreach (var x in Expand(t)) { types.Add(x.FullName ?? x.Name); }
        }
        foreach (var local in method.GetMethodBody().LocalVariables)
        {
            AddType(local.LocalType);
        }
        foreach (var ins in Decode(method))
        {
            switch (ins.Operand)
            {
                case Type t:
                    AddType(t);
                    break;
                case FieldInfo f:
                    AddType(f.DeclaringType);
                    AddType(f.FieldType);
                    members.Add(f.DeclaringType.Name + "." + f.Name);
                    break;
                case MethodBase m:
                    AddType(m.DeclaringType);
                    members.Add(m.DeclaringType.Name + "." + m.Name);
                    foreach (var p in m.GetParameters()) { AddType(p.ParameterType); }
                    if (m is MethodInfo mi) { AddType(mi.ReturnType); }
                    if (m.IsGenericMethod)
                    {
                        foreach (var g in m.GetGenericArguments()) { AddType(g); }
                    }
                    if (ins.Op == OpCodes.Newobj &&
                        m.DeclaringType.IsDefined(typeof(CompilerGeneratedAttribute), false))
                    {
                        foreach (var field in m.DeclaringType.GetFields(BindingFlags.Instance |
                            BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            AddType(field.FieldType);
                        }
                    }
                    break;
            }
        }
        return (types, members);
    }

    static MethodInfo Platform(string name) => typeof(WindowsPlatform).GetMethod(name,
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
        BindingFlags.Static);

    // An async method's body runs in its state machine's MoveNext.
    static MethodBase Body(MethodInfo method)
    {
        var machine = method.GetCustomAttribute<AsyncStateMachineAttribute>();
        return machine == null ? method : machine.StateMachineType.GetMethod("MoveNext",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    }

    [Theory]
    [InlineData("ReadAccessPoint")]
    [InlineData("WriteAccessPoint")]
    [InlineData("PowerSaving")]
    [InlineData("SetPowerSaving")]
    public void GuardedMethodsNeverNameLateWinRtTypesOrMembers(string name)
    {
        var method = Platform(name);
        Assert.NotNull(method);
        var body = Body(method);
        var (types, members) = JitView(body);
        // The decoder must actually see the WinRT calls that are allowed here.
        Assert.Contains(types, t => t.StartsWith("Windows.", StringComparison.Ordinal));
        foreach (var late in LateTypes)
        {
            Assert.DoesNotContain(late, types);
        }
        foreach (var late in LateMembers)
        {
            Assert.DoesNotContain(late, members);
        }
        if (body != method)
        {
            // A state machine's fields are loaded with it, before MoveNext runs.
            var fields = body.DeclaringType.GetFields(BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic);
            Assert.DoesNotContain(fields.SelectMany(f => Expand(f.FieldType)),
                t => LateTypes.Contains(t.FullName));
        }
    }

    // The helpers do name the late APIs; if they lost NoInlining the JIT could pull them
    // into the guarded callers on older builds.
    [Theory]
    [InlineData("ReadBand", "TetheringWiFiBand")]
    [InlineData("WriteBand", "TetheringWiFiBand")]
    [InlineData("ReadSecurity", "TetheringWiFiAuthenticationKind")]
    [InlineData("WriteSecurity", "TetheringWiFiAuthenticationKind")]
    [InlineData("ReadNoConnectionsTimeout", null)]
    [InlineData("StartNoConnectionsTimeoutChange", null)]
    public void LateApiHelpersAreOutOfLineAndOwnTheLateReferences(string name, string lateType)
    {
        var method = Platform(name);
        Assert.NotNull(method);
        Assert.True(method.IsStatic, name);
        Assert.True(method.GetMethodImplementationFlags()
            .HasFlag(MethodImplAttributes.NoInlining), name);
        Assert.False(method.GetMethodImplementationFlags()
            .HasFlag(MethodImplAttributes.AggressiveInlining), name);
        var (types, members) = JitView(method);
        if (lateType != null)
        {
            Assert.Contains(Operators + lateType, types);
        }
        else
        {
            Assert.Contains(members, m => LateMembers.Contains(m));
        }
        // No late type may leak into a helper's signature, or a caller would load it.
        Assert.DoesNotContain(method.GetParameters().SelectMany(p => Expand(p.ParameterType))
            .Concat(Expand(method.ReturnType)), t => LateTypes.Contains(t.FullName));
    }

    static int FirstCall(List<Instruction> code, string declaringType, string name) =>
        code.Where(i => (i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt) &&
                i.Operand is MethodBase m && m.Name == name &&
                m.DeclaringType.Name == declaringType)
            .Select(i => i.Offset).DefaultIfEmpty(-1).First();

    [Theory]
    [InlineData("ReadAccessPoint", "IsPropertyPresent", "ReadBand")]
    [InlineData("ReadAccessPoint", "IsPropertyPresent", "ReadSecurity")]
    [InlineData("WriteAccessPoint", "IsPropertyPresent", "WriteBand")]
    [InlineData("WriteAccessPoint", "IsPropertyPresent", "WriteSecurity")]
    [InlineData("PowerSaving", "IsMethodPresent", "ReadNoConnectionsTimeout")]
    [InlineData("SetPowerSaving", "IsMethodPresent", "StartNoConnectionsTimeoutChange")]
    public void EveryLateHelperIsCalledOnlyAfterItsApiInformationCheck(string name,
        string check, string helper)
    {
        var code = Decode(Body(Platform(name)));
        int guard = FirstCall(code, "ApiInformation", check);
        int call = FirstCall(code, "WindowsPlatform", helper);
        Assert.True(guard >= 0, name + " has no ApiInformation." + check);
        Assert.True(call >= 0, name + " never calls " + helper);
        Assert.True(guard < call, name + " calls " + helper + " before " + check);
    }

    [Fact]
    public void PowerSavingReadsInsideACatchAllSoAFaultReadsAsUnknown()
    {
        var method = Platform("PowerSaving");
        Assert.Equal(typeof(bool?), method.ReturnType);
        int call = FirstCall(Decode(method), "WindowsPlatform", "ReadNoConnectionsTimeout");
        Assert.Contains(method.GetMethodBody().ExceptionHandlingClauses, clause =>
            clause.Flags == ExceptionHandlingClauseOptions.Clause &&
            clause.CatchType == typeof(Exception) &&
            clause.TryOffset <= call && call < clause.TryOffset + clause.TryLength);
        // The early return before Windows 10 2004 is a null, not false.
        Assert.Contains(Decode(method), i => i.Op == OpCodes.Initobj &&
            (Type)i.Operand == typeof(bool?));
    }

    [Fact]
    public void SetPowerSavingFaultsItsTaskInsteadOfThrowingBefore2004()
    {
        var code = Decode(Platform("SetPowerSaving"));
        int fault = code.FindIndex(i => i.Op == OpCodes.Newobj && i.Operand is ConstructorInfo c &&
            c.DeclaringType == typeof(NotSupportedException));
        Assert.True(fault >= 0);
        Assert.Contains(code.Skip(fault), i => i.Op == OpCodes.Call &&
            i.Operand is MethodInfo m && m.DeclaringType == typeof(Task) &&
            m.Name == "FromException");
        Assert.Contains(code, i => i.Operand is string s && s.Contains("2004"));
        Assert.DoesNotContain(code, i => i.Op == OpCodes.Throw);
        // Both directions are checked, as each async method exists on its own.
        Assert.Contains(code, i => i.Operand as string == "EnableNoConnectionsTimeoutAsync");
        Assert.Contains(code, i => i.Operand as string == "DisableNoConnectionsTimeoutAsync");
    }

    // Stands in for Windows 10 1607-1909, where WindowsPlatform.SetPowerSaving returns a
    // task faulted with NotSupportedException, over an otherwise ordinary fake.
    sealed class Pre2004Windows : RealProxy
    {
        readonly FakeWindows inner;

        public Pre2004Windows(FakeWindows inner) : base(typeof(IWindows)) { this.inner = inner; }

        public IWindows Proxy => (IWindows)GetTransparentProxy();

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            object result;
            if (call.MethodName == nameof(IWindows.SetPowerSaving))
            {
                inner.Calls.Add("power-saving refused");
                result = Task.FromException(new NotSupportedException(
                    "Windows 10 2004 or newer is required for idle power saving."));
            }
            else
            {
                try
                {
                    result = call.MethodBase.Invoke(inner, call.Args);
                }
                catch (TargetInvocationException ex)
                {
                    return new ReturnMessage(ex.InnerException, call);
                }
            }
            return new ReturnMessage(result, null, 0, call.LogicalCallContext, call);
        }
    }

    [Fact]
    public async Task APre2004PowerSavingRefusalIsReportedNotThrown()
    {
        var fake = new FakeWindows { PowerSavingOn = true };
        var hotspot = new HotspotController(new Pre2004Windows(fake).Proxy, new FakeClock());
        string problem = await hotspot.SetPowerSaving(false);
        Assert.Equal("Power saving wasn't changed: Windows 10 2004 or newer is required " +
            "for idle power saving.", problem);
        Assert.Contains("power-saving refused", fake.Calls);
        Assert.True(fake.PowerSavingOn);
    }

    [Fact]
    public async Task UnknownPowerSavingNeverReachesTheUnsupportedSetter()
    {
        var fake = new FakeWindows { PowerSavingOn = null };
        var hotspot = new HotspotController(new Pre2004Windows(fake).Proxy, new FakeClock());
        Assert.Null(await hotspot.SetPowerSaving(false));
        Assert.Null(await hotspot.SetPowerSaving(true));
        Assert.DoesNotContain("power-saving refused", fake.Calls);
    }

    [Theory]
    [InlineData(true, 0, new[] { 20 })]
    [InlineData(false, 0, new[] { 20 })]
    [InlineData(false, -2147024809, new[] { 20, 19 })] // E_INVALIDARG on 1809-1909
    [InlineData(true, -2147024809, new[] { 20, 19 })]
    [InlineData(true, 1, new[] { 20, 19 })]
    public void TitleBarTriesTheLegacyAttributeOnceWithTheSameValue(bool dark, int first,
        int[] expected)
    {
        var calls = new List<(int Attribute, int Value)>();
        Theme.ApplyTitleBarDarkMode(new IntPtr(7), dark, (window, attribute, value) =>
        {
            Assert.Equal(new IntPtr(7), window);
            calls.Add((attribute, value));
            // The legacy attribute failing too ends the attempt, without a third call.
            return attribute == 20 ? first : -1;
        });
        Assert.Equal(expected, calls.Select(c => c.Attribute));
        Assert.All(calls, c => Assert.Equal(dark ? 1 : 0, c.Value));
    }

    [Fact]
    public void TitleBarHelperToleratesAZeroHandleWithoutAnException()
    {
        int calls = 0;
        Theme.ApplyTitleBarDarkMode(IntPtr.Zero, true, (w, a, v) => { calls++; return -1; });
        Assert.Equal(2, calls);
        // The real DWM call on a zero handle returns an error HRESULT rather than throwing.
        Theme.ApplyTitleBarDarkMode(IntPtr.Zero, false);
    }
}

public class EmbeddedManifestTests
{
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryEx(string path, IntPtr file, int flags);

    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);

    [DllImport("kernel32", SetLastError = true)]
    static extern int SizeofResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr LoadResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32")]
    static extern IntPtr LockResource(IntPtr data);

    [DllImport("kernel32")]
    static extern bool FreeLibrary(IntPtr module);

    // The manifest Windows reads is the RT_MANIFEST resource in the exe, not the source.
    static XDocument EmbeddedManifest()
    {
        string exe = typeof(HotspotForm).Assembly.Location;
        // LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE: nothing runs.
        var module = LoadLibraryEx(exe, IntPtr.Zero, 0x2 | 0x20);
        Assert.NotEqual(IntPtr.Zero, module);
        try
        {
            var info = FindResource(module, new IntPtr(1), new IntPtr(24));
            Assert.NotEqual(IntPtr.Zero, info);
            int size = SizeofResource(module, info);
            var bytes = new byte[size];
            Marshal.Copy(LockResource(LoadResource(module, info)), bytes, 0, size);
            string text = new System.Text.UTF8Encoding(false).GetString(bytes).TrimStart((char)0xFEFF);
            return XDocument.Parse(text);
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    [Fact]
    public void TheBuiltExeCarriesTheWindows10CompatibilityAndDpiDeclarations()
    {
        var manifest = EmbeddedManifest();
        XNamespace compat = "urn:schemas-microsoft-com:compatibility.v1";
        XNamespace v3 = "urn:schemas-microsoft-com:asm.v3";
        XNamespace ws2005 = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
        XNamespace ws2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
        var ids = manifest.Descendants(compat + "supportedOS")
            .Select(e => (string)e.Attribute("Id")).ToList();
        Assert.Equal(new[] { "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}" }, ids);
        Assert.Single(manifest.Root.Elements(compat + "compatibility"));
        var settings = manifest.Root.Element(v3 + "application").Element(v3 + "windowsSettings");
        Assert.Equal("true/pm", settings.Element(ws2005 + "dpiAware").Value.Trim());
        Assert.Equal("PerMonitorV2, PerMonitor, System",
            settings.Element(ws2016 + "dpiAwareness").Value.Trim());
        var level = manifest.Descendants(v3 + "requestedExecutionLevel").Single();
        Assert.Equal("asInvoker", (string)level.Attribute("level"));
        Assert.Equal("false", (string)level.Attribute("uiAccess"));
    }

    [Fact]
    public void SourceManifestDeclaresEachCompatibilityGuidOnceAndNoUnknownOs()
    {
        var source = XDocument.Load(System.IO.Path.Combine(
            ReleaseMetadataTests.RepositoryRoot(), "src", "app.manifest"));
        XNamespace compat = "urn:schemas-microsoft-com:compatibility.v1";
        var ids = source.Descendants(compat + "supportedOS")
            .Select(e => (string)e.Attribute("Id")).ToList();
        Assert.Equal(ids.Distinct(StringComparer.OrdinalIgnoreCase).Count(), ids.Count);
        Assert.All(ids, id => Assert.Matches("^\\{[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\\}$", id));
        // The version the manifest claims matches the build.
        XNamespace v1 = "urn:schemas-microsoft-com:asm.v1";
        string version = (string)source.Root.Element(v1 + "assemblyIdentity").Attribute("version");
        Assert.Equal(typeof(HotspotForm).Assembly.GetName().Version.ToString(), version);
    }
}

// A missing band API (before Windows 10 2004) or an adapter that reports no bands.
public class MissingBandControllerTests
{
    readonly FakeWindows os = new FakeWindows();
    readonly HotspotController hotspot;

    public MissingBandControllerTests()
    {
        hotspot = new HotspotController(os, new FakeClock());
        os.Ap.Band = null;
        os.Ap.Bands = null;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(null, new[] { "Auto", "FiveGigahertz" })]
    [InlineData("", new string[0])]
    public async Task TheBandCheckSkipsWithoutAFixWhateverTheList(string band, string[] bands)
    {
        os.Ap.Band = band;
        os.Ap.Bands = bands;
        os.TetherNow.State = TetherState.Off;
        var checks = await Diagnostics.Run(os, hotspot);
        var check = checks.Single(c => c.Name == "Wi-Fi band");
        Assert.Equal(Verdict.CantCheck, check.Verdict);
        Assert.Null(check.Fix);
        Assert.Null(check.FixLabel);
        Assert.DoesNotContain("null", check.Text, StringComparison.OrdinalIgnoreCase);
        // Nothing else trips over the missing band either.
        Assert.Equal(Verdict.Pass, checks.Single(c => c.Name == "Network name and password").Verdict);
    }

    [Fact]
    public async Task WpaThreeTextNeedsNoBand()
    {
        os.Ap.Security = "Wpa3";
        os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
        var check = (await Diagnostics.Run(os, hotspot)).Single(c =>
            c.Name == "Network name and password");
        Assert.Equal(Verdict.Pass, check.Verdict);
        Assert.EndsWith("use WPA2.", check.Text);
    }

    [Fact]
    public async Task ASwitchToTwoPointFourIsRefusedWithoutWriting()
    {
        Assert.Equal("This adapter can't use 2.4 GHz with the current security settings.",
            await hotspot.FixNetwork("TwoPointFourGigahertz", false));
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("write-ap", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASecurityRepairKeepsTheBandUnsetAndVerifies()
    {
        os.Ap.Security = "Wpa3";
        os.Ap.Securities = new[] { "Wpa2" };
        Assert.Null(await hotspot.FixNetwork(null, true));
        Assert.Contains("write-ap MyHotspot  Wpa2", os.Calls);
        Assert.Null(os.Ap.Band);
        Assert.True(hotspot.LastNetworkWriteVerified);
    }

    [Fact]
    public async Task SavingCredentialsWritesANullBandAndVerifies()
    {
        Assert.Null(await hotspot.SaveNetwork("Edge net", "a long passphrase", null, null));
        Assert.Contains("write-ap Edge net  Wpa2", os.Calls);
        Assert.Null(os.Ap.Band);
        Assert.Equal("a long passphrase", os.Ap.Passphrase);
        Assert.True(hotspot.LastNetworkWriteVerified);
    }

    [Fact]
    public void TheTrayTooltipOmitsAMissingBand()
    {
        string tip = TrayTooltip.Format(HotspotStatus.On, Diagnostics.BandName(null), "WPA2", 1, 8);
        Assert.DoesNotContain("  ", tip);
        Assert.Contains("WPA2", tip);
        Assert.True(tip.Length <= TrayTooltip.MaxLength);
        Assert.Null(Diagnostics.BandName(null));
        Assert.Equal("", Diagnostics.BandName(""));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoBandMeansNoChoicesEvenWithASupportList(string band)
    {
        var ap = new AccessPoint { Band = band, Bands = new[] { "Auto", "FiveGigahertz" } };
        Assert.Empty(HotspotForm.BandChoices(ap));
    }

    [Fact]
    public void ABandWithANullListOffersTheUsualThreePlusTheCurrentOne()
    {
        var choices = HotspotForm.BandChoices(new AccessPoint { Band = "SixGigahertz", Bands = null });
        Assert.Equal(new[] { "Auto", "TwoPointFourGigahertz", "FiveGigahertz", "SixGigahertz" },
            choices.Select(c => c.Id));
        Assert.DoesNotContain(choices, c => c.Text.Contains("not supported"));
    }
}

[Collection("WinForms")]
public class MissingBandFormTests
{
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
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Form check timed out.");
        if (error != null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    static T Field<T>(object instance, string name) => (T)instance.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(instance);

    static Task Run(Form form, string name) => (Task)form.GetType()
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(form, null);

    [Fact]
    public void ABandListWithoutACurrentBandStaysDisabledAndSavesNoBand()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Band = null;
            os.Ap.Bands = new[] { "Auto", "TwoPointFourGigahertz", "FiveGigahertz" };
            using var form = new HotspotForm(os, new FakeClock(), false);
            Pump(Run(form, "ReadNetwork"));
            var band = Field<ComboBox>(form, "band");
            Assert.False(band.Enabled);
            Assert.Empty(band.Items);
            Assert.Equal("WPA2", Field<Control>(form, "posture").Text);
            Field<TextBox>(form, "password").Text = "another passphrase";
            Assert.True(Field<Button>(form, "save").Enabled);
            Pump(Run(form, "SaveSettings"));
            Assert.Contains("write-ap MyHotspot  Wpa2", os.Calls);
            Assert.Null(os.Ap.Band);
        });
    }

    [Fact]
    public void ASingleSupportedBandIsShownButCantBeChanged()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Band = "Auto";
            os.Ap.Bands = new[] { "Auto" };
            using var form = new HotspotForm(os, new FakeClock(), false);
            Pump(Run(form, "ReadNetwork"));
            var band = Field<ComboBox>(form, "band");
            Assert.Single(band.Items);
            Assert.False(band.Enabled);
            Field<TextBox>(form, "ssid").Text = "Renamed";
            Pump(Run(form, "SaveSettings"));
            Assert.Contains("write-ap Renamed Auto Wpa2", os.Calls);
        });
    }

    [Fact]
    public void ABandThatDisappearsOnARereadClearsAndDisablesThePicker()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using var form = new HotspotForm(os, new FakeClock(), false);
            Pump(Run(form, "ReadNetwork"));
            var band = Field<ComboBox>(form, "band");
            Assert.True(band.Enabled);
            Assert.Equal(3, band.Items.Count);
            // As after a driver change that drops the band API's support list.
            os.Ap.Band = null;
            os.Ap.Bands = null;
            Pump(Run(form, "ReadNetwork"));
            Assert.Empty(band.Items);
            Assert.False(band.Enabled);
            Assert.False(Field<Button>(form, "save").Enabled);
            Assert.Equal("WPA2", Field<Control>(form, "posture").Text);
        });
    }

    [Fact]
    public void ABandLostWhileEditingIsNotWrittenBack()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using var form = new HotspotForm(os, new FakeClock(), false);
            Pump(Run(form, "ReadNetwork"));
            Field<ComboBox>(form, "band").SelectedIndex = 2;
            Field<TextBox>(form, "ssid").Text = "Typing";
            os.Ap.Band = null;
            os.Ap.Bands = null;
            Pump(Run(form, "ReadNetwork"));
            // The typing survives, and the stale band choice isn't sent to Windows.
            Assert.Equal("Typing", Field<TextBox>(form, "ssid").Text);
            Assert.True(Field<Button>(form, "save").Enabled);
            Pump(Run(form, "SaveSettings"));
            Assert.Contains("write-ap Typing  Wpa2", os.Calls);
            Assert.Null(os.Ap.Band);
        });
    }
}
