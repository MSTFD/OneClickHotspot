using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

// The native library is embedded for each supported architecture. The user still
// copies one EXE; Windows loads the matching library from a verified local cache.
static class NativeCore
{
    static readonly IntPtr module = Load();
    static readonly ValidateFn validate = Function<ValidateFn>("oh_validate");
    static readonly PayloadFn payload = Function<PayloadFn>("oh_wifi_payload");
    static readonly QrFn render = Function<QrFn>("oh_qr_render");
    static readonly WifiQrFn renderWifiQr = Function<WifiQrFn>("oh_wifi_qr_render");
    static readonly PairFn overlaps = Function<PairFn>("oh_overlaps");
    static readonly PickFn pick = Function<PickFn>("oh_pick_source");
    static readonly BandFn band = Function<BandFn>("oh_band_of");
    static readonly FrequencyFn frequency = Function<FrequencyFn>("oh_wlan_frequency");
    static readonly HardwareFn hardware = Function<HardwareFn>("oh_hardware_guids");
    static readonly AdapterFn adapter = Function<AdapterFn>("oh_wifi_adapter");
    static readonly ServiceFn service = Function<ServiceFn>("oh_service");
    static readonly NeighborsFn neighbors = Function<NeighborsFn>("oh_neighbors");
    static readonly DnsFn dns = Function<DnsFn>("oh_dns_probe");
    static readonly DhcpFn dhcp = Function<DhcpFn>("oh_ics_dhcp");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint AbiFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ValidateFn(byte[] a, uint alen, byte[] b, uint blen);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int PayloadFn(byte[] a, uint alen, byte[] b, uint blen, uint sae, [Out] byte[] output,
        uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int QrFn(byte[] text, uint length, uint pixels, [Out] byte[] output, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int WifiQrFn(byte[] a, uint alen, byte[] b, uint blen, uint sae, uint pixels,
        [Out] byte[] output, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PairFn(byte[] a, uint alen, byte[] b, uint blen);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PickFn(uint[] flags, uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int BandFn(uint kilohertz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FrequencyFn(ref Guid id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int HardwareFn([Out] Guid[] rows, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int AdapterFn(out AdapterData value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    delegate int ServiceFn([MarshalAs(UnmanagedType.LPWStr)] string name, uint length, out ServiceData value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NeighborsFn(byte[] gateway, uint length, [Out] NeighborData[] rows, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DnsFn(byte[] gateway, uint length, uint timeoutMs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DhcpFn(uint gateway);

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

    // Do not resolve a drive-relative path against a launcher's working directory.
    // The OS supplies a full local path for both caches.
    internal static bool LocalRoot(string root) => root != null && root.Length >= 3 &&
        (root[0] >= 'A' && root[0] <= 'Z' || root[0] >= 'a' && root[0] <= 'z') &&
        root[1] == ':' && root[2] == '\\';

    internal static bool LocalFinalPath(string path) => path != null && path.Length >= 7 &&
        path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
        (path[4] >= 'A' && path[4] <= 'Z' || path[4] >= 'a' && path[4] <= 'z') &&
        path[5] == ':' && path[6] == '\\';

    static void CheckCacheEntry(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The native cache contains a redirected file or folder.");
        }
    }

    static IntPtr Load()
    {
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string resource = "native." + architecture + ".dll.gz";
        byte[] data;
        using (var stream = typeof(NativeCore).Assembly.GetManifestResourceStream(resource))
        using (var copy = new MemoryStream())
        {
            if (stream == null) { throw new PlatformNotSupportedException("No Rust core for " + architecture); }
            using (var unzip = new GZipStream(stream, CompressionMode.Decompress)) { unzip.CopyTo(copy); }
            data = copy.ToArray();
        }
        string digest;
        // Windows' own SHA-256: the managed one takes about 10 ms to warm up.
        using (var sha = new SHA256Cng())
        {
            digest = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }
        // Elevated repairs must not operate through the user's writable cache.
        var baseFolder = new WindowsPlatform().IsAdmin() ? Environment.SpecialFolder.ProgramFiles :
            Environment.SpecialFolder.LocalApplicationData;
        string root = Environment.GetFolderPath(baseFolder);
        if (!LocalRoot(root))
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
        string path = Path.Combine(folder, "hotspot_core.dll");
        // A damaged or replaced copy is written again, once.
        for (int attempt = 1; ; attempt++)
        {
            if (!File.Exists(path))
            {
                string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var file = new FileStream(temporary, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None))
                    {
                        file.Write(data, 0, data.Length);
                    }
                    try { File.Move(temporary, path); }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Another instance published it.
                    }
                }
                finally { if (File.Exists(temporary)) { File.Delete(temporary); } }
            }
            CheckCacheEntry(path);
            // Hold a read lock while checking and loading so the bytes cannot change in between.
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = new SHA256Cng())
            {
                if (file.Length == data.Length &&
                    BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") == digest)
                {
                    // Load the file this handle checked. Its final path has no junctions, and
                    // while the handle is open neither the file nor its folders can be replaced.
                    var final = new StringBuilder(32767);
                    uint length = GetFinalPathNameByHandle(file.SafeFileHandle, final,
                        (uint)final.Capacity, 0);
                    if (length == 0 || length >= final.Capacity)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    string finalPath = final.ToString();
                    if (!LocalFinalPath(finalPath))
                    {
                        throw new IOException("The native library cache is not on a local drive.");
                    }
                    // Restrict dependency lookup to Windows' system directory. The CRT is
                    // linked statically.
                    var loaded = LoadLibraryEx(finalPath, IntPtr.Zero, 0x800);
                    if (loaded == IntPtr.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    var abi = GetProcAddress(loaded, "oh_abi_version");
                    if (abi == IntPtr.Zero || ((AbiFn)Marshal.GetDelegateForFunctionPointer(abi,
                        typeof(AbiFn)))() != 3)
                    {
                        throw new InvalidDataException("The Rust core ABI is incompatible.");
                    }
                    return loaded;
                }
                if (attempt == 2)
                {
                    throw new InvalidDataException("The cached Rust core does not match this EXE.");
                }
            }
            File.Delete(path);
        }
    }

    static T Function<T>(string name) where T : Delegate
    {
        var address = GetProcAddress(module, name);
        if (address == IntPtr.Zero) { throw new EntryPointNotFoundException(name); }
        return (T)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
    }
    static int Checked(int result)
    {
        if (result < 0) { throw new Win32Exception(-result); }
        return result;
    }
    static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
    static byte[] Utf8(string value)
    {
        try { return StrictUtf8.GetBytes(value ?? ""); }
        catch (EncoderFallbackException) { throw new Win32Exception(87); }
    }
    static void Clear(byte[] buffer)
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
    public static string WifiPayload(string ssid, string passphrase, bool sae)
    {
        byte[] a = null, b = null, output = null;
        try
        {
            a = Utf8(ssid); b = Utf8(passphrase);
            output = new byte[4096 + 32];
            int count = Checked(payload(a, (uint)a.Length, b, (uint)b.Length, sae ? 1u : 0u, output,
                (uint)output.Length));
            return Encoding.UTF8.GetString(output, 0, count);
        }
        finally
        {
            Clear(a);
            Clear(b);
            Clear(output);
        }
    }
    static Bitmap BitmapFromBgra(byte[] data, int side)
    {
        var image = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        try
        {
            var bits = image.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);
            try { Marshal.Copy(data, 0, bits.Scan0, checked(side * side * 4)); }
            finally { image.UnlockBits(bits); }
            return image;
        }
        catch { image.Dispose(); throw; }
    }
    public static Bitmap RenderQr(string text, int pixels)
    {
        if (pixels < 1 || pixels > 4096) { throw new ArgumentOutOfRangeException(nameof(pixels)); }
        byte[] input = null, data = null;
        try
        {
            input = Utf8(text);
            int maximumSide = Math.Max(61, pixels);
            data = new byte[checked(maximumSide * maximumSide * 4)];
            int side = Checked(render(input, (uint)input.Length, (uint)pixels, data, (uint)data.Length));
            return BitmapFromBgra(data, side);
        }
        finally
        {
            Clear(input);
            Clear(data);
        }
    }
    public static Bitmap RenderWifiQr(string ssid, string passphrase, bool sae, int pixels)
    {
        if (pixels < 1 || pixels > 4096) { throw new ArgumentOutOfRangeException(nameof(pixels)); }
        byte[] a = null, b = null, data = null;
        try
        {
            a = Utf8(ssid);
            b = Utf8(passphrase);
            int maximumSide = Math.Max(61, pixels);
            data = new byte[checked(maximumSide * maximumSide * 4)];
            int side = Checked(renderWifiQr(a, (uint)a.Length, b, (uint)b.Length, sae ? 1u : 0u,
                (uint)pixels, data, (uint)data.Length));
            return BitmapFromBgra(data, side);
        }
        finally
        {
            Clear(a);
            Clear(b);
            Clear(data);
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
    public static string WifiBand(Guid id)
    {
        int khz = frequency(ref id);
        return khz <= 0 ? null : BandOf(khz);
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
    public static AdapterInfo WifiAdapter()
    {
        Checked(adapter(out var value));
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
    public static bool DnsAnswers(string gateway)
    {
        var input = Utf8(gateway);
        return Checked(dns(input, (uint)input.Length, 2000)) != 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path,
        uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);
}
