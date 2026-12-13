using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal enum AdapterKindCode
{
    Unknown = 0,
    Physical = 1,
    Tethered = 2,
    HyperVExternalSwitch = 3,
    LocalVirtualSwitch = 4,
    VpnTunnel = 5,
    WifiDirectVirtual = 6
}

internal sealed class NativeAdapterKind
{
    public int Kind;
    public int Flags;
    public bool Hardware => (Flags & 1) != 0;
    public bool WifiDirectVirtual => (Flags & 2) != 0;
    public bool LocalVirtualSwitch => (Flags & 4) != 0;
    public bool VpnTunnel => (Flags & 8) != 0;
}

internal enum DnsProbeResult { Blocked = 0, Answered = 1, UpstreamError = 2 }

// The native library is embedded for each supported architecture. The user still
// copies one EXE; Windows loads the matching library from a verified local cache.
static class NativeCore
{
    static string loadedNativeRoot, loadedDigest;
    static readonly IntPtr module = Load();
    static readonly ValidateFn validate = Function<ValidateFn>("oh_validate");
    static readonly WifiQrFn renderWifiQr = Function<WifiQrFn>("oh_wifi_qr_render");
    static readonly PairFn overlaps = Function<PairFn>("oh_overlaps");
    static readonly PickFn pick = Function<PickFn>("oh_pick_source");
    static readonly BandFn band = Function<BandFn>("oh_band_of");
    static readonly FrequencyFn frequency = Function<FrequencyFn>("oh_wlan_frequency");
    static readonly HardwareFn hardware = Function<HardwareFn>("oh_hardware_guids");
    static readonly KindsFn kinds = Function<KindsFn>("oh_adapter_kinds");
    static readonly RoutesFn routes = Function<RoutesFn>("oh_vpn_routes");
    static readonly AdapterFn adapter = Function<AdapterFn>("oh_wifi_adapter");
    static readonly AdapterFn virtualAdapter = Function<AdapterFn>("oh_virtual_wifi_adapter");
    static readonly ServiceFn service = Function<ServiceFn>("oh_service");
    static readonly ChangeFn setStart = Function<ChangeFn>("oh_service_set_start");
    static readonly StopFn stop = Function<StopFn>("oh_service_stop");
    static readonly ChangeFn deviceChange = Function<ChangeFn>("oh_device_change");
    static readonly NeighborsFn neighbors = Function<NeighborsFn>("oh_neighbors");
    static readonly DnsFn dns = Function<DnsFn>("oh_dns_probe");
    static readonly DhcpFn dhcp = Function<DhcpFn>("oh_ics_dhcp");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint AbiFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ValidateFn(byte[] a, uint alen, byte[] b, uint blen);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int WifiQrFn(byte[] a, uint alen, byte[] b, uint blen, uint sae, uint pixels,
        IntPtr output, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PairFn(byte[] a, uint alen, byte[] b, uint blen);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PickFn(uint[] flags, uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int BandFn(uint kilohertz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FrequencyFn(ref Guid id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int HardwareFn([Out] Guid[] rows, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int KindsFn([Out] KindData[] rows, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int RoutesFn(byte[] gateway, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int AdapterFn(out AdapterData value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    delegate int ServiceFn([MarshalAs(UnmanagedType.LPWStr)] string name, uint length, out ServiceData value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    delegate int ChangeFn([MarshalAs(UnmanagedType.LPWStr)] string name, uint length, uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    delegate int StopFn([MarshalAs(UnmanagedType.LPWStr)] string name, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NeighborsFn(byte[] gateway, uint length, [Out] NeighborData[] rows, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DnsFn(byte[] gateway, uint length, uint timeoutMs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DhcpFn(uint gateway);

    [StructLayout(LayoutKind.Sequential)]
    struct KindData { public Guid Id; public int Kind, Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct ServiceData { public uint Exists, Running, ExitCode, StartMode, Delayed; }
    [StructLayout(LayoutKind.Sequential)]
    struct NeighborData { public ulong Mac; public uint Address, Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct AdapterData
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)] public string InstanceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Date;
        public uint Problem;
    }

    const int MaxCoreBytes = 16 * 1024 * 1024;

    static void CheckCacheEntry(string path)
    {
        if (LocalPath.HasReparsePoint(path))
        {
            throw new IOException("The native cache contains a redirected file or folder.");
        }
    }

    static bool IsHexDigest(string value) => value != null && value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static bool TryParseManifest(string text, string architecture, out string digest, out int length)
    {
        digest = null;
        length = 0;
        if (string.IsNullOrEmpty(text) ||
            (architecture != "x64" && architecture != "x86" && architecture != "arm64"))
        {
            return false;
        }
        string prefix = architecture + "=";
        string hash = null;
        int size = 0;
        using (var reader = new StringReader(text))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
                int separator = prefix.Length + 64;
                if (hash != null || line.Length <= separator || line[separator] != ':' || line.IndexOf('\0') >= 0 ||
                    !int.TryParse(line.Substring(separator + 1), NumberStyles.None,
                        CultureInfo.InvariantCulture, out size) || size <= 0 || size > MaxCoreBytes)
                {
                    return false;
                }
                hash = line.Substring(prefix.Length, 64);
                if (!IsHexDigest(hash)) { return false; }
            }
        }
        if (hash == null) { return false; }
        digest = hash.ToUpperInvariant();
        length = size;
        return true;
    }

    static bool Matches(byte[] hash, string digest) =>
        BitConverter.ToString(hash).Replace("-", "") == digest;

    static bool Matches(Stream stream, int expectedLength, string digest)
    {
        if (stream.Length != expectedLength) { return false; }
        stream.Position = 0;
        using (var sha = new SHA256Cng())
        {
            return Matches(sha.ComputeHash(stream), digest);
        }
    }

    static void ExtractCore(string architecture, string path, int expectedLength, string digest,
        bool repair)
    {
        if (expectedLength <= 0 || expectedLength > MaxCoreBytes)
            throw new InvalidDataException("Invalid Rust core length.");
        string resource = "native." + architecture + ".dll.gz";
        using (var stream = typeof(NativeCore).Assembly.GetManifestResourceStream(resource))
        {
            if (stream == null) { throw new PlatformNotSupportedException("No Rust core for " + architecture); }
            string temporary = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
            var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (file)
                using (var unzip = new GZipStream(stream, CompressionMode.Decompress))
                using (var sha = new SHA256Cng())
                {
                    // Hash the bounded output as it is written. The published
                    // file is independently rechecked under the load lock.
                    var buffer = new byte[Math.Min(expectedLength, 32768)];
                    int remaining = expectedLength;
                    while (remaining > 0)
                    {
                        int read = unzip.Read(buffer, 0, Math.Min(remaining, buffer.Length));
                        if (read == 0) { break; }
                        sha.TransformBlock(buffer, 0, read, buffer, 0);
                        file.Write(buffer, 0, read);
                        remaining -= read;
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    if (remaining != 0 || unzip.ReadByte() != -1 || !Matches(sha.Hash, digest))
                        throw new InvalidDataException("The embedded Rust core does not match its manifest.");
                }
                for (int delay = 10; ; delay *= 2)
                {
                    try
                    {
                        if (repair && File.Exists(path))
                        {
                            CheckCacheEntry(path);
                            File.Replace(temporary, path, null);
                        }
                        else { File.Move(temporary, path); }
                        return;
                    }
                    catch (FileNotFoundException) when (repair)
                    {
                        // The damaged entry vanished after the existence check; move into
                        // the now free name on the next attempt.
                        if (delay > 640) { throw; }
                        System.Threading.Thread.Sleep(delay);
                        continue;
                    }
                    catch (IOException) when (repair || File.Exists(path))
                    {
                        // Another reader or scanner may still hold the damaged entry. Retry
                        // with up to 1.27 s of backoff if the entry is still bad.
                        if (!repair) { return; }
                        try { CheckCacheEntry(path); }
                        catch (FileNotFoundException)
                        {
                            if (delay > 640) { throw; }
                            System.Threading.Thread.Sleep(delay);
                            continue;
                        }
                        try
                        {
                            using (var winner = new FileStream(path, FileMode.Open, FileAccess.Read,
                                FileShare.ReadWrite))
                            {
                                if (Matches(winner, expectedLength, digest)) { return; }
                            }
                        }
                        catch (IOException) { }
                        if (delay > 640) { throw; }
                        System.Threading.Thread.Sleep(delay);
                    }
                }
            }
            finally
            {
                // A scanner may briefly lock the leftover; it must not mask the result.
                try
                {
                    if (File.Exists(temporary)) { File.Delete(temporary); }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }
    }

    static IntPtr Load()
    {
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string digest;
        int expectedLength;
        using (var stream = typeof(NativeCore).Assembly.GetManifestResourceStream("native.manifest"))
        {
            if (stream == null) { throw new InvalidDataException("Missing Rust core manifest."); }
            using (var reader = new StreamReader(stream, Encoding.ASCII))
            {
                if (!TryParseManifest(reader.ReadToEnd(), architecture, out digest, out expectedLength))
                {
                    throw new InvalidDataException("Missing or invalid Rust core manifest entry for " + architecture);
                }
            }
        }
        // Elevated repairs must not operate through the user's writable cache.
        var baseFolder = new WindowsPlatform().IsAdmin() ? Environment.SpecialFolder.ProgramFiles :
            Environment.SpecialFolder.LocalApplicationData;
        string root = Environment.GetFolderPath(baseFolder);
        if (!LocalPath.IsLocalRoot(root))
        {
            throw new IOException("Windows could not locate the native library cache.");
        }
        string folder = root;
        foreach (string part in new[] { "OneClickHotspot", "native", digest })
        {
            folder = Path.Combine(folder, part);
            Directory.CreateDirectory(folder);
            CheckCacheEntry(folder);
        }
        var loaded = WithVerifiedCore(folder, architecture, digest, expectedLength, LoadVerifiedCore);
        loadedNativeRoot = Path.Combine(root, "OneClickHotspot", "native");
        loadedDigest = digest;
        return loaded;
    }

    internal static void PruneUnusedCaches()
    {
        if (module == IntPtr.Zero) { return; }
        PruneOldCaches(loadedNativeRoot, loadedDigest, TimeSpan.FromMinutes(10));
    }

    internal static void PruneOldCaches(string nativeRoot, string currentDigest) =>
        PruneOldCaches(nativeRoot, currentDigest, TimeSpan.Zero, null);

    internal static void PruneOldCaches(string nativeRoot, string currentDigest, TimeSpan minAge,
        DateTime? utcNow = null)
    {
        string[] folders;
        try
        {
            if (!LocalPath.IsLocalRoot(nativeRoot) || !Directory.Exists(nativeRoot) ||
                LocalPath.HasReparsePoint(nativeRoot))
            {
                return;
            }
            folders = Directory.GetDirectories(nativeRoot);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return; }

        DateTime cutoff = minAge > TimeSpan.Zero ? (utcNow ?? DateTime.UtcNow) - minAge : DateTime.MaxValue;
        foreach (string sub in folders)
        {
            try
            {
                string name = Path.GetFileName(sub);
                if (string.Equals(name, currentDigest, StringComparison.OrdinalIgnoreCase) || !IsHexDigest(name) ||
                    LocalPath.HasReparsePoint(sub) || Directory.EnumerateDirectories(sub).Any())
                {
                    continue;
                }
                string[] files = Directory.GetFiles(sub);
                if (minAge > TimeSpan.Zero && (Directory.GetLastWriteTimeUtc(sub) > cutoff ||
                    files.Any(file => File.GetLastWriteTimeUtc(file) > cutoff)))
                {
                    continue;
                }
                foreach (string file in files)
                {
                    string fileName = Path.GetFileName(file);
                    if ((fileName.Equals("hotspot_core.dll", StringComparison.OrdinalIgnoreCase) ||
                         fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) &&
                        !LocalPath.HasReparsePoint(file))
                    {
                        File.Delete(file);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub, recursive: false);
                }
            }
            // An older instance may still be using this cache. Retry on a later launch.
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }

    internal static T WithVerifiedCore<T>(string folder, string architecture, string digest,
        int expectedLength, Func<FileStream, T> useCore)
    {
        string path = Path.Combine(folder, "hotspot_core.dll");
        if (TryLoad(out T loaded)) { return loaded; }
        // Cache hits never wait. Serialize extraction and repair per embedded
        // digest, then check again in case another launch finished first.
        using var gate = UserMutex.CreateCurrentUser(@"Local\OneClickHotspot.Core." + digest, out bool first);
        if (!first)
        {
            try
            {
                if (!gate.WaitOne(5000)) { throw new IOException("Another app is repairing the native cache."); }
            }
            catch (System.Threading.AbandonedMutexException) { /* Recheck the previous owner's file. */ }
        }
        try
        {
            if (TryLoad(out loaded)) { return loaded; }
            ExtractCore(architecture, path, expectedLength, digest, repair: File.Exists(path));
            if (TryLoad(out loaded)) { return loaded; }
            throw new InvalidDataException("The cached Rust core does not match this EXE.");
        }
        finally { gate.ReleaseMutex(); }

        bool TryLoad(out T result)
        {
            result = default;
            if (!File.Exists(path)) { return false; }
            CheckCacheEntry(path);
            // Hold a read lock while checking and loading so the bytes cannot change in between.
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!Matches(file, expectedLength, digest)) { return false; }
                result = useCore(file);
                return true;
            }
        }
    }

    static IntPtr LoadVerifiedCore(FileStream file)
    {
        // Load the final path of the exact file whose bytes we checked under the read lock.
        string finalPath = LocalPath.GetLocalFinalPath(file.SafeFileHandle);
        // Restrict dependency lookup to Windows' system directory. The CRT is linked statically.
        var loaded = LoadLibraryEx(finalPath, IntPtr.Zero, 0x800);
        if (loaded == IntPtr.Zero) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        var abi = GetProcAddress(loaded, "oh_abi_version");
        if (abi == IntPtr.Zero || ((AbiFn)Marshal.GetDelegateForFunctionPointer(abi, typeof(AbiFn)))() != 4)
        {
            FreeLibrary(loaded);
            throw new InvalidDataException("The Rust core ABI is incompatible.");
        }
        return loaded;
    }

    internal static T Function<T>(string name) where T : Delegate
    {
        var address = GetProcAddress(module, name);
        if (address == IntPtr.Zero) { throw new EntryPointNotFoundException(name); }
        return (T)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
    }
    internal static int Checked(int result)
    {
        if (result < 0) { throw new Win32Exception(-result); }
        return result;
    }
    static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
    internal static byte[] Utf8(string value)
    {
        try { return StrictUtf8.GetBytes(value ?? ""); }
        catch (EncoderFallbackException) { throw new Win32Exception(87); }
    }
    internal static void Clear(byte[] buffer)
    {
        if (buffer != null) { Array.Clear(buffer, 0, buffer.Length); }
    }

    public static int Validate(string ssid, string passphrase)
    {
        byte[] a = null, b = null;
        try
        {
            try { a = StrictUtf8.GetBytes(ssid ?? ""); }
            catch (EncoderFallbackException) { return 1; }
            try { b = StrictUtf8.GetBytes(passphrase ?? ""); }
            catch (EncoderFallbackException) { return 2; }
            return Checked(validate(a, (uint)a.Length, b, (uint)b.Length));
        }
        finally
        {
            Clear(a);
            Clear(b);
        }
    }
    internal static Bitmap BitmapFromBgra(IntPtr data, int side, int maximumSide)
    {
        if (side <= 0 || side > maximumSide)
        {
            throw new InvalidDataException("Invalid QR dimensions.");
        }
        var image = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        try
        {
            var bits = image.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = checked(side * 4);
                if (bits.Stride == rowBytes)
                {
                    RtlMoveMemory(bits.Scan0, data, (UIntPtr)checked(rowBytes * side));
                }
                else
                {
                    for (int y = 0; y < side; y++)
                    {
                        RtlMoveMemory(IntPtr.Add(bits.Scan0, y * bits.Stride),
                            IntPtr.Add(data, y * rowBytes), (UIntPtr)rowBytes);
                    }
                }
            }
            finally { image.UnlockBits(bits); }
            return image;
        }
        catch { image.Dispose(); throw; }
    }
    internal static void ScrubAndFree(IntPtr data, int capacity)
    {
        if (data != IntPtr.Zero)
        {
            RtlZeroMemory(data, (UIntPtr)capacity);
            Marshal.FreeHGlobal(data);
        }
    }
    public static Bitmap RenderWifiQr(string ssid, string passphrase, bool sae, int pixels)
    {
        if (pixels < 1 || pixels > 4096) { throw new ArgumentOutOfRangeException(nameof(pixels)); }
        byte[] a = null, b = null;
        IntPtr data = IntPtr.Zero;
        int capacity = 0;
        try
        {
            a = Utf8(ssid);
            b = Utf8(passphrase);
            int maximumSide = Math.Max(61, pixels);
            capacity = checked(maximumSide * maximumSide * 4);
            data = Marshal.AllocHGlobal(capacity);
            int side = Checked(renderWifiQr(a, (uint)a.Length, b, (uint)b.Length, sae ? 1u : 0u,
                (uint)pixels, data, (uint)capacity));
            return BitmapFromBgra(data, side, maximumSide);
        }
        finally
        {
            Clear(a);
            Clear(b);
            ScrubAndFree(data, capacity);
        }
    }
    public static bool Overlaps(string cidr, string gateway)
    {
        var a = Utf8(cidr); var b = Utf8(gateway);
        return Checked(overlaps(a, (uint)a.Length, b, (uint)b.Length)) != 0;
    }
    public static SourceInfo Pick(IEnumerable<SourceInfo> sources, string internetId, string chosen)
    {
        var list = sources as IList<SourceInfo> ?? sources.ToList();
        var flags = new uint[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            flags[i] = (s.Internet ? 1u : 0) | (s.Hardware ? 2u : 0) |
                (s.Id == internetId ? 4u : 0) | (s.Id == chosen ? 8u : 0);
        }
        int index = pick(flags, (uint)flags.Length);
        return index == -1 ? null : list[Checked(index)];
    }
    public static string BandOf(int kilohertz) =>
        kilohertz <= 0 ? null : BandName(band((uint)kilohertz));
    static string BandName(int value) => value == 24 ? "2.4 GHz" : value == 5 ? "5 GHz" :
        value == 6 ? "6 GHz" : null;
    public static (int Kilohertz, bool LocationDenied) WifiFrequency(Guid id)
    {
        int khz = frequency(ref id);
        return (Math.Max(0, khz), khz == -5);
    }
    public static Dictionary<string, NativeAdapterKind> AdapterKinds()
    {
        var rows = new KindData[64];
        int count = kinds(rows, (uint)rows.Length);
        if (count == -122) { rows = new KindData[4096]; count = kinds(rows, (uint)rows.Length); }
        Checked(count);
        var result = new Dictionary<string, NativeAdapterKind>(count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            result[rows[i].Id.ToString("B")] = new NativeAdapterKind
                { Kind = rows[i].Kind, Flags = rows[i].Flags };
        }
        return result;
    }
    public static int VpnRoutes(string gateway)
    {
        var input = Utf8(gateway);
        return Checked(routes(input, (uint)input.Length));
    }
    public static HashSet<string> HardwareIds()
    {
        var rows = new Guid[64];
        int count = hardware(rows, (uint)rows.Length);
        if (count == -122) { rows = new Guid[4096]; count = hardware(rows, (uint)rows.Length); }
        Checked(count);
        return new HashSet<string>(rows.Take(count).Select(id => id.ToString("B")),
            StringComparer.OrdinalIgnoreCase);
    }
    public static AdapterInfo WifiAdapter() => ReadAdapter(adapter);
    public static AdapterInfo VirtualWifiAdapter() => ReadAdapter(virtualAdapter);
    static AdapterInfo ReadAdapter(AdapterFn read)
    {
        Checked(read(out var value));
        return new AdapterInfo { Name = value.Name, InstanceId = value.InstanceId,
            DriverVersion = value.Version, DriverDate = value.Date,
            Problem = (int)value.Problem };
    }
    public static ServiceInfo Service(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("Service name is required.", nameof(name));
        }
        Checked(service(name, (uint)name.Length, out var value));
        var modes = new[] { "boot", "system", "auto", "demand", "disabled" };
        return new ServiceInfo { Exists = value.Exists != 0, Running = value.Running != 0,
            ExitCode = (int)value.ExitCode, StartMode = value.Exists == 0 ? "" :
                value.StartMode == 2 && value.Delayed != 0 ? "delayed-auto" :
                value.StartMode < modes.Length ? modes[value.StartMode] : "unknown" };
    }
    static void ValidateServiceName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 || name.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Invalid service name.", nameof(name));
        }
    }
    public static void SetServiceStartMode(string name, string mode)
    {
        ValidateServiceName(name);
        uint start = mode == "auto" ? 2u : mode == "demand" ? 3u :
            throw new ArgumentException("Use auto or demand.", nameof(mode));
        Checked(setStart(name, (uint)name.Length, start));
    }
    public static void StopService(string name)
    {
        ValidateServiceName(name);
        Checked(stop(name, (uint)name.Length));
    }
    public static bool EnableDevice(string instanceId) => ChangeDevice(instanceId, restart: 0);
    public static bool RestartDevice(string instanceId) => ChangeDevice(instanceId, restart: 1);
    static bool ChangeDevice(string instanceId, uint restart)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || instanceId.Length > 512 || instanceId.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Invalid device instance ID.", nameof(instanceId));
        }
        return Checked(deviceChange(instanceId, (uint)instanceId.Length, restart)) == 3010;
    }
    public static Dictionary<string, string> Neighbors(string gateway)
    {
        var input = Utf8(gateway);
        var rows = new NeighborData[64];
        int count = neighbors(input, (uint)input.Length, rows, (uint)rows.Length);
        if (count == -122)
        {
            rows = new NeighborData[4096];
            count = neighbors(input, (uint)input.Length, rows, (uint)rows.Length);
        }
        Checked(count);
        var result = new Dictionary<string, string>(count);
        for (int i = 0; i < count; i++)
        {
            string mac = BitConverter.ToString(BitConverter.GetBytes(rows[i].Mac), 0, 6).Replace("-", "");
            result[mac] = new IPAddress(BitConverter.GetBytes(rows[i].Address)).ToString();
        }
        return result;
    }
    public static bool IcsDhcp(string gateway)
    {
        if (string.IsNullOrWhiteSpace(gateway)) { return false; }
        var trimmed = gateway.Trim();
        if (trimmed.Count(c => c == '.') != 3 || !IPAddress.TryParse(trimmed, out var ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            ip.ToString() != trimmed)
        {
            return false;
        }
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4 && Checked(dhcp(BitConverter.ToUInt32(bytes, 0))) != 0;
    }
    public static DnsProbeResult DnsProbe(string gateway)
    {
        if (string.IsNullOrEmpty(gateway) || gateway.Length > 15 || gateway.Any(c => c > 127))
        {
            return DnsProbeResult.Blocked;
        }
        var input = Utf8(gateway);
        return (DnsProbeResult)Checked(dns(input, (uint)input.Length, 2000));
    }
    public static bool DnsAnswers(string gateway) => DnsProbe(gateway) == DnsProbeResult.Answered;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll")]
    static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void RtlMoveMemory(IntPtr destination, IntPtr source, UIntPtr length);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void RtlZeroMemory(IntPtr destination, UIntPtr length);
}
