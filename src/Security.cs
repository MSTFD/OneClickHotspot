using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class LocalPath
{
    static bool HasDriveRoot(string path, int offset) => path != null && path.Length >= offset + 3 &&
        (path[offset] >= 'A' && path[offset] <= 'Z' || path[offset] >= 'a' && path[offset] <= 'z') &&
        path[offset + 1] == ':' && path[offset + 2] == '\\';

    internal static bool IsLocalRoot(string root) => HasDriveRoot(root, 0);

    internal static bool IsLocalFinalPath(string path) => HasDriveRoot(path, 4) &&
        path.StartsWith(@"\\?\", StringComparison.Ordinal);

    internal static bool HasReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static void EnsureNoReparseAncestors(string fullPath)
    {
        if (!IsLocalRoot(fullPath))
        {
            throw new IOException("The path must be on a local drive.");
        }

        fullPath = Path.GetFullPath(fullPath);
        // Check each parent before looking inside it. Only a missing tail is safe to skip.
        int length = 3;
        while (true)
        {
            try
            {
                if (HasReparsePoint(fullPath.Substring(0, length)))
                {
                    throw new IOException("The path contains a redirected folder or file.");
                }
            }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }

            if (length == fullPath.Length) { return; }
            int next = fullPath.IndexOf('\\', length + 1);
            length = next < 0 ? fullPath.Length : next;
        }
    }

    internal static string GetLocalFinalPath(SafeFileHandle handle)
    {
        var path = new StringBuilder(32767);
        uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
        if (length == 0) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
        if (length >= path.Capacity) { throw new Win32Exception(122); } // ERROR_INSUFFICIENT_BUFFER
        string finalPath = path.ToString();
        if (!IsLocalFinalPath(finalPath))
        {
            throw new IOException("The file is not on a local drive.");
        }
        return finalPath;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
        uint length, uint flags);
}

internal static class PasswordGenerator
{
    const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    internal static string Create()
    {
        var bytes = new byte[16];
        try
        {
            using (var rng = RandomNumberGenerator.Create())
            {
                // There are 31 unambiguous symbols. Reject the unused five-bit value
                // so every symbol has the same probability in generated passwords.
                do { rng.GetBytes(bytes); }
                while (Array.Exists(bytes, b => (b & 31) >= Alphabet.Length));
            }
            return Create(bytes);
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
        }
    }

    internal static string Create(byte[] random16)
    {
        if (random16 == null) { throw new ArgumentNullException(nameof(random16)); }
        if (random16.Length != 16)
        {
            throw new ArgumentException("Expected exactly 16 bytes.", nameof(random16));
        }
        var chars = new char[19];
        try
        {
            chars[4] = chars[9] = chars[14] = '-';
            for (int i = 0; i < random16.Length; i++)
            {
                // Caller-supplied bytes may include the value rejected by Create().
                int index = random16[i] & 31;
                chars[i + i / 4] = Alphabet[index % Alphabet.Length];
            }
            return new string(chars);
        }
        finally
        {
            Array.Clear(chars, 0, chars.Length);
        }
    }
}

internal static class ClientSanitizer
{
    internal static string CanonicalMac(string mac)
    {
        if (mac == null) { return null; }
        mac = mac.Trim();
        int groupSize;
        char separator;
        switch (mac.Length)
        {
            case 12:
                groupSize = 12;
                separator = '\0';
                break;
            case 14:
                groupSize = 4;
                separator = '.';
                break;
            case 17:
                groupSize = 2;
                separator = mac[2];
                if (separator != ':' && separator != '-') { return null; }
                break;
            default:
                return null;
        }
        var digits = new char[12];
        int pos = 0;
        for (int i = 0; i < digits.Length; i++)
        {
            if (i > 0 && i % groupSize == 0 && mac[pos++] != separator) { return null; }
            char digit = mac[pos++];
            if (!Uri.IsHexDigit(digit)) { return null; }
            digits[i] = char.ToUpperInvariant(digit);
        }
        return new string(digits);
    }

    internal static string SanitizeDisplayName(string name)
    {
        const int limit = 64;
        if (string.IsNullOrEmpty(name)) { return ""; }
        var text = new StringBuilder(Math.Min(name.Length, limit));
        bool space = false;
        for (int i = 0; i < name.Length && text.Length < limit; i++)
        {
            char c = name[i];
            var category = char.GetUnicodeCategory(name, i);
            if (char.IsControl(c) || category == UnicodeCategory.Format ||
                category == UnicodeCategory.Surrogate || c == '\u2028' || c == '\u2029')
            {
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                space = text.Length != 0;
                continue;
            }
            int width = char.IsSurrogatePair(name, i) ? 2 : 1;
            if (text.Length + (space ? 1 : 0) + width > limit) { break; }
            if (space) { text.Append(' '); }
            text.Append(name, i, width);
            i += width - 1;
            space = false;
        }
        return text.ToString();
    }
}

internal static class NotificationGate
{
    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHQueryUserNotificationState(out int state);

    internal static bool AcceptsNotifications()
    {
        const int QUNS_ACCEPTS_NOTIFICATIONS = 5;
        try
        {
            return SHQueryUserNotificationState(out int state) != 0 || state == QUNS_ACCEPTS_NOTIFICATIONS;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
        {
            return true;
        }
    }

    internal sealed class BalloonLimiter
    {
        readonly IClock clock;
        readonly Func<bool> accepts;
        readonly long cooldownMs;
        long lastMs = -1;

        internal BalloonLimiter(IClock clock, Func<bool> accepts = null, long cooldownMs = 10000)
        {
            this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
            this.accepts = accepts ?? AcceptsNotifications;
            this.cooldownMs = cooldownMs;
        }

        internal bool Allow(bool isError)
        {
            if (isError) { return true; }
            if (!accepts()) { return false; }
            long now = clock.Ms;
            if (lastMs >= 0 && now - lastMs < cooldownMs) { return false; }
            lastMs = now;
            return true;
        }
    }
}

internal static class TrayTooltip
{
    internal const int MaxLength = 63;

    internal static string Format(HotspotStatus status, string band, string security,
        int clients, int maxClients, string autoOffAt = null)
    {
        switch (status)
        {
            case HotspotStatus.Starting: return "One Click Hotspot - Turning on...";
            case HotspotStatus.Stopping: return "One Click Hotspot - Turning off...";
            case HotspotStatus.Checking: return "One Click Hotspot - Checking...";
            case HotspotStatus.Error: return "One Click Hotspot - Problem";
            case HotspotStatus.On: break;
            default: return "One Click Hotspot - Off";
        }

        const string separator = " · ";
        string text = "Hotspot on";
        string count = clients >= 0 && maxClients > 0 ? separator + clients + "/" + maxClients : "";
        string details = (ClientSanitizer.SanitizeDisplayName(band) + " " +
            ClientSanitizer.SanitizeDisplayName(security)).Trim();
        if (details.Length > 0)
        {
            int available = MaxLength - text.Length - separator.Length - count.Length;
            if (details.Length > available)
            {
                int cut = available - 3;
                if (char.IsHighSurrogate(details[cut - 1])) { cut--; }
                details = details.Substring(0, cut).TrimEnd() + "...";
            }
            text += separator + details;
        }
        text += count;
        string time = ClientSanitizer.SanitizeDisplayName(autoOffAt);
        if (time.Length > 0)
        {
            string suffix = separator + "off " + time;
            if (text.Length + suffix.Length <= MaxLength) { text += suffix; }
        }
        return text;
    }
}

internal static class UserMutex
{
    internal static Mutex CreateCurrentUser(string name, out bool createdNew)
    {
        var security = new MutexSecurity();
        security.SetAccessRuleProtection(true, false);
        using (var identity = WindowsIdentity.GetCurrent())
        {
            security.AddAccessRule(new MutexAccessRule(identity.User, MutexRights.FullControl,
                AccessControlType.Allow));
        }
        return new Mutex(true, name, out createdNew, security);
    }
}
