using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

internal enum CliAction
{
    Gui,
    Tray,
    Admin,
    Status,
    On,
    Off,
    Toggle,
    Invalid
}

internal static class CliExit
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int InvalidArgs = 2;
    public const int Off = 3;
    public const int MeteredConsentRequired = 4;
    public const int BusyOrElevated = 5;
    public const int Failed = 6;
}

internal static class CliCommand
{
    const int MaxArgs = 32;
    const int DefaultMaxClients = 8;

    internal static CliAction Parse(string[] args)
    {
        if (args == null || args.Length == 0)
        {
            return CliAction.Gui;
        }
        if (args.Length > MaxArgs)
        {
            return CliAction.Invalid;
        }
        for (int i = 0; i < args.Length; i++)
        {
            if (string.IsNullOrEmpty(args[i]))
            {
                return CliAction.Invalid;
            }
        }
        if (string.Equals(args[0], "--admin", StringComparison.Ordinal))
        {
            return CliAction.Admin;
        }
        if (args.Length != 1)
        {
            return CliAction.Invalid;
        }

        string flag = args[0];
        if (string.Equals(flag, "--tray", StringComparison.OrdinalIgnoreCase)) { return CliAction.Tray; }
        if (string.Equals(flag, "--status", StringComparison.OrdinalIgnoreCase)) { return CliAction.Status; }
        if (string.Equals(flag, "--on", StringComparison.OrdinalIgnoreCase)) { return CliAction.On; }
        if (string.Equals(flag, "--off", StringComparison.OrdinalIgnoreCase)) { return CliAction.Off; }
        if (string.Equals(flag, "--toggle", StringComparison.OrdinalIgnoreCase)) { return CliAction.Toggle; }
        return CliAction.Invalid;
    }

    internal static string FormatStatus(HotspotStatus status, int clients, int maxClients)
    {
        string state;
        switch (status)
        {
            case HotspotStatus.On:
                state = "on";
                break;
            case HotspotStatus.Off:
                state = "off";
                break;
            case HotspotStatus.Starting:
                state = "starting";
                break;
            case HotspotStatus.Stopping:
                state = "stopping";
                break;
            case HotspotStatus.Error:
                state = "error";
                break;
            default:
                state = "unknown";
                break;
        }

        int safeClients = clients < 0 ? 0 : clients;
        int safeMax = maxClients <= 0 ? DefaultMaxClients : maxClients;
        return string.Format(
            CultureInfo.InvariantCulture,
            "state={0} clients={1} max={2}",
            state,
            safeClients,
            safeMax);
    }
}

internal static class CliConsole
{
    const int StdOutputHandle = -11;
    const int StdErrorHandle = -12;
    const uint FileTypeUnknown = 0;
    const uint AttachParentProcess = 0xFFFFFFFFu;

    static readonly object Gate = new object();
    static bool attachChecked;

    internal static void WriteOut(string line)
    {
        EnsureAttached();
        try
        {
            Console.Out.WriteLine(line ?? string.Empty);
            Console.Out.Flush();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal static void WriteErr(string line)
    {
        EnsureAttached();
        try
        {
            Console.Error.WriteLine(line ?? string.Empty);
            Console.Error.Flush();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    static void EnsureAttached()
    {
        lock (Gate)
        {
            if (attachChecked)
            {
                return;
            }
            attachChecked = true;

            if (GetFileType(GetStdHandle(StdOutputHandle)) != FileTypeUnknown)
            {
                return;
            }

            bool errRedirected = GetFileType(GetStdHandle(StdErrorHandle)) != FileTypeUnknown;
            if (!AttachConsole(AttachParentProcess))
            {
                return;
            }

            try
            {
                Encoding encoding = GetConsoleEncoding();
                Stream outStream = Console.OpenStandardOutput();
                if (outStream != Stream.Null)
                {
                    Console.SetOut(new StreamWriter(outStream, encoding) { AutoFlush = true });
                }
                if (!errRedirected)
                {
                    Stream errStream = Console.OpenStandardError();
                    if (errStream != Stream.Null)
                    {
                        Console.SetError(new StreamWriter(errStream, encoding) { AutoFlush = true });
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    static Encoding GetConsoleEncoding()
    {
        try
        {
            Encoding current = Console.OutputEncoding;
            if (current != null && current.CodePage != Encoding.UTF8.CodePage)
            {
                return current;
            }
        }
        catch (IOException)
        {
        }
        return new UTF8Encoding(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AttachConsole(uint dwProcessId);
}

internal sealed class LocalCommandPipe : IDisposable
{
    public const byte CmdOn = 1;
    public const byte CmdOff = 2;
    public const byte CmdToggle = 3;

    public const byte ReplyOk = 0;
    public const byte ReplyMetered = 4;
    public const byte ReplyBusy = 5;
    public const byte ReplyFailed = 6;

    const uint PipeOpenMode = 0x40000003u | 0x00080000u;
    const uint PipeMode = 0x0000000Eu;
    const uint MaxInstances = 1u;
    const uint BufferSize = 16u;
    const uint DefaultTimeoutMs = 5000u;
    const uint SddlRevision1 = 1u;
    const string OwnerOnlySddl = "D:P(A;;GA;;;OW)";
    const int ReadTimeoutMs = 1000;
    const int ConnectTimeoutMaxMs = 3000;
    const int WriteTimeoutMs = 2000;
    const int DrainTimeoutMs = 500;

    readonly NamedPipeServerStream stream;
    readonly Func<byte, Task<byte>> handler;
    readonly CancellationTokenSource cts = new CancellationTokenSource();
    readonly object ctsGate = new object();
    readonly Task loopTask;
    bool ctsDisposed;
    int disposed;

    LocalCommandPipe(NamedPipeServerStream stream, Func<byte, Task<byte>> handler)
    {
        this.stream = stream;
        this.handler = handler;
        CancellationToken token = cts.Token;
        loopTask = Task.Run(() => RunLoopAsync(token));
        loopTask.ContinueWith(
            _ => DisposeCancellationSource(),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    internal static string DefaultPipeName()
    {
        using (Process current = Process.GetCurrentProcess())
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
        {
            return "OneClickHotspot.v1." +
                current.SessionId.ToString(CultureInfo.InvariantCulture) + "." +
                identity.User.Value;
        }
    }

    internal static LocalCommandPipe Start(string pipeName, Func<byte, Task<byte>> handler)
    {
        if (pipeName == null)
        {
            throw new ArgumentNullException(nameof(pipeName));
        }
        if (!IsValidPipeName(pipeName))
        {
            throw new ArgumentException("Pipe name must be a non-empty local pipe name.", nameof(pipeName));
        }
        if (handler == null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        SafePipeHandle handle = CreateServerPipeHandle(pipeName);
        NamedPipeServerStream server;
        try
        {
            server = new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        try
        {
            return new LocalCommandPipe(server, handler);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    internal static byte Send(string pipeName, byte command, int timeoutMs = 5000)
    {
        if (!IsValidPipeName(pipeName))
        {
            return ReplyFailed;
        }

        int effectiveTimeout = timeoutMs <= 0 ? 1 : timeoutMs;
        int connectTimeout = Math.Min(effectiveTimeout, ConnectTimeoutMaxMs);
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            using (var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification))
            {
                client.Connect(connectTimeout);
                if (!IsSameOwner(client))
                {
                    return ReplyFailed;
                }

                byte[] request = { command };
                Task writeTask = client.WriteAsync(request, 0, 1);
                if (!WaitWithCancel(writeTask, client, RemainingMs(sw, effectiveTimeout)))
                {
                    return ReplyBusy;
                }
                writeTask.GetAwaiter().GetResult();
                client.Flush();

                byte[] reply = new byte[1];
                Task<int> readTask = client.ReadAsync(reply, 0, 1);
                if (!WaitWithCancel(readTask, client, RemainingMs(sw, effectiveTimeout)))
                {
                    return ReplyBusy;
                }
                int bytesRead = readTask.GetAwaiter().GetResult();
                return bytesRead == 1 ? reply[0] : ReplyFailed;
            }
        }
        catch (TimeoutException)
        {
            return ReplyBusy;
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070079))
        {
            return ReplyBusy;
        }
        catch (UnauthorizedAccessException)
        {
            return ReplyFailed;
        }
        catch (IOException)
        {
            return ReplyFailed;
        }
        catch (ObjectDisposedException)
        {
            return ReplyFailed;
        }
        catch (OperationCanceledException)
        {
            return ReplyFailed;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lock (ctsGate)
        {
            if (!ctsDisposed)
            {
                cts.Cancel();
            }
        }

        CancelPendingIo(stream);
        try
        {
            stream.Dispose();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    async Task RunLoopAsync(CancellationToken token)
    {
        byte[] request = new byte[1];
        byte[] reply = new byte[1];

        while (!token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
        {
            bool connected = false;
            try
            {
                await Task.Factory.FromAsync(
                    stream.BeginWaitForConnection,
                    stream.EndWaitForConnection,
                    null).ConfigureAwait(false);
                connected = true;

                if (token.IsCancellationRequested || Volatile.Read(ref disposed) != 0)
                {
                    break;
                }

                int bytesRead = await ReadOneByteWithTimeoutAsync(stream, request, ReadTimeoutMs, token)
                    .ConfigureAwait(false);
                if (bytesRead == 1 && !token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
                {
                    byte replyByte = ReplyFailed;
                    if (IsValidCommand(request[0]))
                    {
                        try
                        {
                            Task<byte> handlerTask = handler(request[0]);
                            replyByte = handlerTask != null
                                ? await handlerTask.ConfigureAwait(false)
                                : ReplyFailed;
                        }
                        catch (Exception ex) when (!IsFatal(ex))
                        {
                            replyByte = ReplyFailed;
                        }
                    }

                    if (!token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
                    {
                        reply[0] = replyByte;
                        bool wrote = await WriteOneByteWithTimeoutAsync(stream, reply, WriteTimeoutMs, token)
                            .ConfigureAwait(false);
                        if (wrote)
                        {
                            stream.Flush();
                            await DrainWithTimeoutAsync(stream, DrainTimeoutMs, token).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                if (token.IsCancellationRequested || Volatile.Read(ref disposed) != 0)
                {
                    break;
                }
            }
            catch (IOException)
            {
                if (token.IsCancellationRequested || Volatile.Read(ref disposed) != 0 || IsHandleClosed(stream))
                {
                    break;
                }
                if (!connected)
                {
                    TryDisconnectRaw(stream);
                }
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                if (token.IsCancellationRequested || Volatile.Read(ref disposed) != 0 || IsHandleClosed(stream))
                {
                    break;
                }
                if (!connected)
                {
                    TryDisconnectRaw(stream);
                }
            }
            finally
            {
                if (connected)
                {
                    try
                    {
                        stream.Disconnect();
                    }
                    catch (IOException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
        }
    }

    void DisposeCancellationSource()
    {
        lock (ctsGate)
        {
            if (!ctsDisposed)
            {
                ctsDisposed = true;
                cts.Dispose();
            }
        }
    }

    static SafePipeHandle CreateServerPipeHandle(string pipeName)
    {
        IntPtr securityDescriptor = IntPtr.Zero;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            OwnerOnlySddl,
            SddlRevision1,
            out securityDescriptor,
            IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            var securityAttributes = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)),
                lpSecurityDescriptor = securityDescriptor,
                bInheritHandle = false
            };

            SafePipeHandle handle = CreateNamedPipeW(
                @"\\.\pipe\" + pipeName,
                PipeOpenMode,
                PipeMode,
                MaxInstances,
                BufferSize,
                BufferSize,
                DefaultTimeoutMs,
                ref securityAttributes);

            if (handle == null || handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                if (handle != null)
                {
                    handle.Dispose();
                }
                throw new Win32Exception(error);
            }

            return handle;
        }
        finally
        {
            if (securityDescriptor != IntPtr.Zero)
            {
                LocalFree(securityDescriptor);
            }
        }
    }

    static async Task<int> ReadOneByteWithTimeoutAsync(
        NamedPipeServerStream pipe,
        byte[] buffer,
        int timeoutMs,
        CancellationToken shutdownToken)
    {
        Task<int> readTask = pipe.ReadAsync(buffer, 0, 1);
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken))
        {
            Task delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
            Task winner = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
            if (winner == readTask)
            {
                timeoutCts.Cancel();
                return await readTask.ConfigureAwait(false);
            }

            CancelPendingIo(pipe);
            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            return -1;
        }
    }

    static async Task<bool> WriteOneByteWithTimeoutAsync(
        NamedPipeServerStream pipe,
        byte[] buffer,
        int timeoutMs,
        CancellationToken shutdownToken)
    {
        Task writeTask = pipe.WriteAsync(buffer, 0, 1);
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken))
        {
            Task delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
            Task winner = await Task.WhenAny(writeTask, delayTask).ConfigureAwait(false);
            if (winner == writeTask)
            {
                timeoutCts.Cancel();
                await writeTask.ConfigureAwait(false);
                return true;
            }

            CancelPendingIo(pipe);
            try
            {
                await writeTask.ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            return false;
        }
    }

    static async Task DrainWithTimeoutAsync(
        NamedPipeServerStream pipe,
        int timeoutMs,
        CancellationToken shutdownToken)
    {
        Task drainTask = Task.Run(() =>
        {
            try
            {
                pipe.WaitForPipeDrain();
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });

        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken))
        {
            Task delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
            Task winner = await Task.WhenAny(drainTask, delayTask).ConfigureAwait(false);
            if (winner == drainTask)
            {
                timeoutCts.Cancel();
                return;
            }

            CancelPendingIo(pipe);
            await Task.WhenAny(drainTask, Task.Delay(250)).ConfigureAwait(false);
        }
    }

    static bool WaitWithCancel(Task task, PipeStream pipe, int timeoutMs)
    {
        try
        {
            if (task.Wait(timeoutMs))
            {
                return true;
            }
        }
        catch (AggregateException)
        {
            return true;
        }

        CancelPendingIo(pipe);
        try
        {
            task.Wait(500);
        }
        catch (AggregateException)
        {
        }
        return false;
    }

    static int RemainingMs(Stopwatch sw, int totalTimeoutMs)
    {
        long remaining = totalTimeoutMs - sw.ElapsedMilliseconds;
        return remaining <= 0 ? 1 : (int)remaining;
    }

    static bool IsValidPipeName(string pipeName) =>
        !string.IsNullOrWhiteSpace(pipeName) &&
        pipeName.IndexOf('\\') < 0 &&
        pipeName.IndexOf('\0') < 0;

    static bool IsValidCommand(byte cmd) =>
        cmd == CmdOn || cmd == CmdOff || cmd == CmdToggle;

    static bool IsFatal(Exception ex) =>
        ex is OutOfMemoryException ||
        ex is StackOverflowException ||
        ex is ThreadAbortException ||
        ex is AccessViolationException;

    static bool IsHandleClosed(PipeStream pipe)
    {
        try
        {
            SafePipeHandle handle = pipe.SafePipeHandle;
            return handle == null || handle.IsClosed || handle.IsInvalid;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    static bool IsSameOwner(NamedPipeClientStream client)
    {
        IdentityReference owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
        {
            return owner != null &&
                (owner.Equals(identity.User) ||
                    identity.Owner != null && owner.Equals(identity.Owner));
        }
    }

    static void TryDisconnectRaw(PipeStream pipe)
    {
        try
        {
            SafePipeHandle handle = pipe.SafePipeHandle;
            if (handle != null && !handle.IsInvalid && !handle.IsClosed)
            {
                DisconnectNamedPipe(handle);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    static void CancelPendingIo(PipeStream pipe)
    {
        try
        {
            SafePipeHandle handle = pipe.SafePipeHandle;
            if (handle != null && !handle.IsInvalid && !handle.IsClosed)
            {
                CancelIoEx(handle, IntPtr.Zero);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafePipeHandle CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CancelIoEx(SafePipeHandle hFile, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DisconnectNamedPipe(SafePipeHandle hNamedPipe);
}
