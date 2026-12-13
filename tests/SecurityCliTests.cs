using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public class SecurityCliTests
{
    const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
    const string Emoji = "\U0001F600";

    static string Scratch()
    {
        string dir = Path.Combine(Path.GetTempPath(), "HotspotSecCli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void Junction(string link, string target)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/c mklink /J \"" + link + "\" \"" + target + "\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var process = Process.Start(info))
        {
            Assert.True(process.WaitForExit(10000));
            Assert.Equal(0, process.ExitCode);
        }
    }

    // VerifiedExecutable and LocalPath

    [Theory]
    [InlineData(@"\\server\share\app.exe")]
    [InlineData(@"\\localhost\c$\Windows\notepad.exe")]
    [InlineData(@"\\?\C:\Windows\notepad.exe")]
    [InlineData(@"\\.\C:\Windows\notepad.exe")]
    public void VerifiedExecutableRejectsNonDrivePaths(string path)
    {
        Assert.Throws<IOException>(() => new VerifiedExecutable(path));
    }

    // VerifiedExecutable itself resolves a relative path against the working directory;
    // only LocalPath refuses one.
    [Theory]
    [InlineData(@"app.exe")]
    [InlineData(@"..\app.exe")]
    [InlineData(@"C:app.exe")]
    [InlineData(@"C:/app.exe")]
    [InlineData(@"\app.exe")]
    [InlineData(null)]
    public void LocalPathRejectsPathsWithoutADriveRoot(string path)
    {
        Assert.False(LocalPath.IsLocalRoot(path));
        Assert.Throws<IOException>(() => LocalPath.EnsureNoReparseAncestors(path));
    }

    [Theory]
    [InlineData(@"\\?\C:\a.exe", true)]
    [InlineData(@"\\?\UNC\server\share\a.exe", false)]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\a.exe", false)]
    [InlineData(@"C:\a.exe", false)]
    [InlineData(@"\\.\C:\a.exe", false)]
    [InlineData(null, false)]
    public void LocalFinalPathMustBeADriveLetterPath(string path, bool local)
    {
        Assert.Equal(local, LocalPath.IsLocalFinalPath(path));
    }

    [Fact]
    public void EnsureNoReparseAncestorsAllowsOnlyAMissingTail()
    {
        string scratch = Scratch();
        try
        {
            LocalPath.EnsureNoReparseAncestors(scratch + @"\");
            LocalPath.EnsureNoReparseAncestors(Path.Combine(scratch, @"missing\deeper\app.exe"));
            LocalPath.EnsureNoReparseAncestors(Path.GetPathRoot(scratch));
        }
        finally
        {
            Directory.Delete(scratch, true);
        }
    }

    [Fact]
    public void VerifiedExecutableRejectsJunctionAncestors()
    {
        string scratch = Scratch();
        string real = Path.Combine(scratch, "real");
        string link = Path.Combine(scratch, "link");
        string swapped = Path.Combine(scratch, "swapped");
        try
        {
            Directory.CreateDirectory(Path.Combine(real, "sub"));
            File.WriteAllText(Path.Combine(real, @"sub\app.exe"), "program");
            var verified = new VerifiedExecutable(Path.Combine(real, @"sub\app.exe"));

            Junction(link, real);
            Assert.True(LocalPath.HasReparsePoint(link));
            Assert.Throws<IOException>(
                () => new VerifiedExecutable(Path.Combine(link, @"sub\app.exe")));
            Assert.Throws<IOException>(
                () => LocalPath.EnsureNoReparseAncestors(Path.Combine(link, "missing")));

            // Swapping the folder for a junction after launch is refused, same bytes or not.
            Directory.Move(real, swapped);
            Junction(real, swapped);
            Assert.Throws<IOException>(() => verified.OpenVerified());
        }
        finally
        {
            foreach (string junction in new[] { link, real })
            {
                if (Directory.Exists(junction) && LocalPath.HasReparsePoint(junction))
                {
                    Directory.Delete(junction, false);
                }
            }
            Directory.Delete(scratch, true);
        }
    }

    [Fact]
    public void VerifiedExecutableOpensCleanCopyAndRejectsModifiedContents()
    {
        string scratch = Scratch();
        try
        {
            string copy = Path.Combine(scratch, "app.exe");
            File.Copy(typeof(VerifiedExecutable).Assembly.Location, copy);
            var verified = new VerifiedExecutable(copy);
            using (var file = verified.OpenVerified())
            {
                Assert.Equal(0, file.Position);
                Assert.StartsWith(@"\\?\", LocalPath.GetLocalFinalPath(file.SafeFileHandle));
                Assert.Throws<IOException>(() => File.WriteAllText(copy, "replaced"));
                Assert.Throws<IOException>(() => File.Delete(copy));
            }

            byte[] bytes = File.ReadAllBytes(copy);
            bytes[bytes.Length - 1] ^= 1;
            File.WriteAllBytes(copy, bytes);
            Assert.Throws<IOException>(() => verified.OpenVerified());
        }
        finally
        {
            Directory.Delete(scratch, true);
        }
    }

    // PasswordGenerator

    [Fact]
    public void GeneratedPasswordsAreWellFormedAndAccepted()
    {
        Assert.Equal(31, Alphabet.Distinct().Count());
        var seen = new HashSet<char>();
        var passwords = new HashSet<string>();
        for (int sample = 0; sample < 200; sample++)
        {
            string password = PasswordGenerator.Create();
            Assert.Equal(19, password.Length);
            for (int i = 0; i < password.Length; i++)
            {
                if (i == 4 || i == 9 || i == 14)
                {
                    Assert.Equal('-', password[i]);
                    continue;
                }
                Assert.Contains(password[i], Alphabet);
                seen.Add(password[i]);
            }
            Assert.Equal(0, NativeCore.Validate("TestHotspot", password));
            Assert.True(passwords.Add(password));
        }
        Assert.Equal(31, seen.Count);
    }

    [Fact]
    public void PasswordFromBytesIsDeterministicAndLeavesTheInputAlone()
    {
        byte[] bytes = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        byte[] original = (byte[])bytes.Clone();
        Assert.Equal("abcd-efgh-jkmn-pqrs", PasswordGenerator.Create(bytes));
        Assert.Equal("abcd-efgh-jkmn-pqrs", PasswordGenerator.Create(bytes));
        Assert.Equal(original, bytes);

        // Only the low five bits count, and 31 wraps to the first symbol.
        byte[] edges = { 30, 31, 0xE1, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        Assert.Equal("9aba-aaaa-aaaa-aaaa", PasswordGenerator.Create(edges));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(17)]
    public void PasswordFromWrongByteCountThrows(int length)
    {
        Assert.Throws<ArgumentException>(() => PasswordGenerator.Create(new byte[length]));
    }

    [Fact]
    public void PasswordFromNullThrows()
    {
        Assert.Throws<ArgumentNullException>(() => PasswordGenerator.Create(null));
    }

    // ClientSanitizer

    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff")]
    [InlineData("AA-BB-CC-DD-EE-FF")]
    [InlineData("aabb.ccdd.eeff")]
    [InlineData("aabbccddeeff")]
    [InlineData(" \taa:bb:cc:dd:ee:ff\r\n")]
    public void CanonicalMacAcceptsCommonForms(string mac)
    {
        Assert.Equal("AABBCCDDEEFF", ClientSanitizer.CanonicalMac(mac));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("aabbccddeef")]
    [InlineData("aabbccddeeff0")]
    [InlineData("aa:bb-cc:dd:ee:ff")]
    [InlineData("aa.bb.cc.dd.ee.ff")]
    [InlineData("aabb:ccdd:eeff")]
    [InlineData("aabb.ccdd-eeff")]
    [InlineData("aa bb cc dd ee ff")]
    [InlineData("gg:bb:cc:dd:ee:ff")]
    [InlineData("aa:bb:cc:dd:ee:f:")]
    [InlineData("aabbccddee\uFF26\uFF26")]
    public void CanonicalMacRejectsEverythingElse(string mac)
    {
        Assert.Null(ClientSanitizer.CanonicalMac(mac));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("  Living   room  ", "Living room")]
    [InlineData("a\u0000b\u0007c\u007Fd\u0085e", "abcde")]
    [InlineData("a\u202Eb\u200Bc\u2066d\uFEFFe", "abcde")]
    [InlineData("a\u2028b\u2029c", "abc")]
    [InlineData("a\u00A0\u3000b", "a b")]
    [InlineData("\u200B \u202E ", "")]
    public void DisplayNameIsStripped(string name, string expected)
    {
        Assert.Equal(expected, ClientSanitizer.SanitizeDisplayName(name));
    }

    // Not InlineData: attribute strings can't hold a lone surrogate.
    [Fact]
    public void DisplayNameDropsLoneSurrogates()
    {
        Assert.Equal("abc", ClientSanitizer.SanitizeDisplayName("a\uD800b\uDC00c"));
    }

    [Fact]
    public void DisplayNameIsClampedWithoutSplittingAPair()
    {
        Assert.Equal(new string('x', 64),
            ClientSanitizer.SanitizeDisplayName(new string('x', 200)));
        Assert.Equal(new string('x', 62) + Emoji,
            ClientSanitizer.SanitizeDisplayName(new string('x', 62) + Emoji + "z"));
        Assert.Equal(new string('x', 63),
            ClientSanitizer.SanitizeDisplayName(new string('x', 63) + Emoji));
        // The joining space counts too, and is not left trailing.
        Assert.Equal(new string('x', 63),
            ClientSanitizer.SanitizeDisplayName(new string('x', 63) + " y"));
    }

    // TrayTooltip

    static void AssertTooltip(string text)
    {
        Assert.InRange(text.Length, 1, 63);
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]));
                i++;
                continue;
            }
            Assert.False(char.IsLowSurrogate(text[i]));
        }
    }

    [Fact]
    public void TooltipNeverExceedsTheNotifyIconLimit()
    {
        var names = new List<string>
        {
            null, "", "5 GHz", new string('B', 500), "\u202E\u0000", string.Concat(
                Enumerable.Repeat(Emoji, 100))
        };
        // Slides a surrogate pair across every possible truncation point.
        for (int pad = 0; pad < 64; pad++)
        {
            names.Add(new string('b', pad) + Emoji + Emoji + new string('c', 40));
        }
        int[] counts = { int.MinValue, -1, 0, 8, 1000000, int.MaxValue };
        string[] times = { null, "", "14:30", new string('9', 500), Emoji };

        foreach (HotspotStatus status in Enum.GetValues(typeof(HotspotStatus)))
        {
            foreach (string name in names)
            {
                foreach (int count in counts)
                {
                    foreach (string time in times)
                    {
                        AssertTooltip(TrayTooltip.Format(status, name, "WPA3", count, count, time));
                        AssertTooltip(TrayTooltip.Format(status, "6 GHz", name, count, 8, time));
                    }
                }
            }
        }
    }

    [Fact]
    public void TooltipShowsOnlyStateBandSecurityCountAndTime()
    {
        Assert.Equal("Hotspot on · 5 GHz WPA2 · 2/8 · off 14:30",
            TrayTooltip.Format(HotspotStatus.On, "5 GHz", "WPA2", 2, 8, "14:30"));
        Assert.Equal("Hotspot on", TrayTooltip.Format(HotspotStatus.On, null, null, -1, 0));
        Assert.Equal("One Click Hotspot - Off",
            TrayTooltip.Format(HotspotStatus.Off, "MySsid", "secret-pass", 2, 8, "14:30"));
        Assert.Equal("One Click Hotspot - Problem",
            TrayTooltip.Format(HotspotStatus.Error, "MySsid", "secret-pass", 2, 8));
    }

    // BalloonLimiter

    [Fact]
    public void ErrorsAlwaysPassAndInfoRespectsSuppressionAndCooldown()
    {
        var clock = new FakeClock();
        bool accepts = false;
        var limiter = new NotificationGate.BalloonLimiter(clock, () => accepts);
        Assert.False(limiter.Allow(false));
        Assert.True(limiter.Allow(true));

        // A suppressed notification does not start the cooldown.
        accepts = true;
        Assert.True(limiter.Allow(false));
        clock.Ms = 9999;
        Assert.False(limiter.Allow(false));
        Assert.True(limiter.Allow(true));
        accepts = false;
        Assert.True(limiter.Allow(true));
        accepts = true;
        clock.Ms = 10000;
        Assert.True(limiter.Allow(false));
        Assert.False(limiter.Allow(false));
    }

    [Fact]
    public void BalloonLimiterNeedsAClock()
    {
        Assert.Throws<ArgumentNullException>(() => new NotificationGate.BalloonLimiter(null));
    }

    // CliCommand

    [Theory]
    [InlineData("Gui")]
    [InlineData("Tray", "--tray")]
    [InlineData("Tray", "--TRAY")]
    [InlineData("Status", "--Status")]
    [InlineData("On", "--ON")]
    [InlineData("Off", "--oFf")]
    [InlineData("Toggle", "--Toggle")]
    [InlineData("Admin", "--admin")]
    [InlineData("Admin", "--admin", "device", "x")]
    [InlineData("Invalid", "--Admin")]
    [InlineData("Invalid", "--ADMIN", "x")]
    [InlineData("Invalid", "--on", "--admin")]
    [InlineData("Invalid", "--on", "--off")]
    [InlineData("Invalid", "--tray", "--tray")]
    [InlineData("Invalid", "")]
    [InlineData("Invalid", "--admin", "")]
    [InlineData("Invalid", " --on")]
    [InlineData("Invalid", "/on")]
    [InlineData("Invalid", "--password", "hunter22")]
    [InlineData("Invalid", "--ssid=name")]
    public void ParseMapsArguments(string expected, params string[] args)
    {
        Assert.Equal(expected, CliCommand.Parse(args).ToString());
    }

    [Fact]
    public void ParseHandlesNullAndTooManyArguments()
    {
        Assert.Equal(CliAction.Gui, CliCommand.Parse(null));
        var args = Enumerable.Repeat("x", 32).ToArray();
        args[0] = "--admin";
        Assert.Equal(CliAction.Admin, CliCommand.Parse(args));
        Assert.Equal(CliAction.Invalid, CliCommand.Parse(args.Concat(new[] { "x" }).ToArray()));
        Assert.Equal(CliAction.Invalid, CliCommand.Parse(new string[] { null }));
    }

    [Theory]
    [InlineData(0, "off")]
    [InlineData(1, "starting")]
    [InlineData(2, "on")]
    [InlineData(3, "stopping")]
    [InlineData(4, "error")]
    [InlineData(5, "unknown")]
    [InlineData(99, "unknown")]
    public void StatusLineNamesEveryState(int status, string state)
    {
        Assert.Equal("state=" + state + " clients=3 max=10",
            CliCommand.FormatStatus((HotspotStatus)status, 3, 10));
        Assert.Equal("state=" + state + " clients=0 max=8",
            CliCommand.FormatStatus((HotspotStatus)status, -5, 0));
        Assert.Equal("state=" + state + " clients=2147483647 max=8",
            CliCommand.FormatStatus((HotspotStatus)status, int.MaxValue, int.MinValue));
    }

    // UserMutex

    [Fact]
    public void UserMutexGrantsOnlyTheCurrentUser()
    {
        string name = @"Local\OneClickHotspot.test." + Guid.NewGuid().ToString("N");
        using (var mutex = UserMutex.CreateCurrentUser(name, out bool created))
        using (UserMutex.CreateCurrentUser(name, out bool again))
        using (var identity = WindowsIdentity.GetCurrent())
        {
            Assert.True(created);
            Assert.False(again);
            var security = mutex.GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            var rule = Assert.Single(security
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<MutexAccessRule>());
            Assert.Equal(identity.User, rule.IdentityReference);
            mutex.ReleaseMutex();
        }
    }

    // LocalCommandPipe

    static string PipeName() => "OneClickHotspot.test." + Guid.NewGuid().ToString("N");

    static LocalCommandPipe Serve(string name, byte reply) =>
        LocalCommandPipe.Start(name, _ => Task.FromResult(reply));

    static NamedPipeClientStream RawClient(string name)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous);
        client.Connect(3000);
        return client;
    }

    [Theory]
    [InlineData(LocalCommandPipe.CmdOn, LocalCommandPipe.ReplyOk)]
    [InlineData(LocalCommandPipe.CmdOff, LocalCommandPipe.ReplyMetered)]
    [InlineData(LocalCommandPipe.CmdToggle, LocalCommandPipe.ReplyBusy)]
    public void CommandsRoundTripRepeatedly(byte command, byte reply)
    {
        string name = PipeName();
        var received = new List<byte>();
        using (LocalCommandPipe.Start(name, c =>
        {
            received.Add(c);
            return Task.FromResult(reply);
        }))
        {
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(reply, LocalCommandPipe.Send(name, command, 3000));
            }
        }
        Assert.Equal(Enumerable.Repeat(command, 5), received);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(255)]
    public void UnknownOpcodeFailsWithoutReachingTheHandler(byte command)
    {
        string name = PipeName();
        int calls = 0;
        using (LocalCommandPipe.Start(name, _ =>
        {
            calls++;
            return Task.FromResult(LocalCommandPipe.ReplyOk);
        }))
        {
            Assert.Equal(LocalCommandPipe.ReplyFailed,
                LocalCommandPipe.Send(name, command, 3000));
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public void HandlerFailuresReplyFailedAndTheServerCarriesOn()
    {
        string name = PipeName();
        int calls = 0;
        using (LocalCommandPipe.Start(name, _ =>
        {
            switch (++calls)
            {
                case 1: throw new InvalidOperationException();
                case 2: return Task.FromException<byte>(new IOException());
                case 3: return null;
                default: return Task.FromResult(LocalCommandPipe.ReplyOk);
            }
        }))
        {
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(LocalCommandPipe.ReplyFailed,
                    LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 3000));
            }
            Assert.Equal(LocalCommandPipe.ReplyOk,
                LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 3000));
        }
    }

    [Fact]
    public async Task StalledPipeWorkReleasesItsWaitOnTimeoutOrShutdown()
    {
        var pending = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(await LocalCommandPipe.Finished(pending.Task, 20, CancellationToken.None));
        using (var shutdown = new CancellationTokenSource())
        {
            var waiting = LocalCommandPipe.Finished(pending.Task, 30000, shutdown.Token);
            shutdown.Cancel();
            Assert.Same(waiting, await Task.WhenAny(waiting, Task.Delay(3000)));
            Assert.False(await waiting);
        }
        pending.SetException(new IOException("Late failure after disconnection"));
        Assert.True(await LocalCommandPipe.Finished(Task.CompletedTask, 1, CancellationToken.None));
    }

    [Fact]
    public void StalledHandlerTimesOutAsBusy()
    {
        string name = PipeName();
        var pending = new TaskCompletionSource<byte>();
        using (LocalCommandPipe.Start(name, _ => pending.Task))
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal(LocalCommandPipe.ReplyBusy,
                LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 500));
            Assert.InRange(watch.ElapsedMilliseconds, 400, 4000);
            pending.SetResult(LocalCommandPipe.ReplyOk);
        }
    }

    [Fact]
    public void SilentClientIsDroppedAndTheNextOneIsServed()
    {
        string name = PipeName();
        using (Serve(name, LocalCommandPipe.ReplyOk))
        using (RawClient(name))
        {
            Assert.Equal(LocalCommandPipe.ReplyOk,
                LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 8000));
        }
    }

    // DEFECT: WaitNamedPipe's ERROR_SEM_TIMEOUT surfaces from Connect as IOException,
    // so a server that is busy with someone else reports "failed", not "busy".
    [Fact]
    public void ServerBusyWithAnotherClientReportsBusy()
    {
        string name = PipeName();
        var pending = new TaskCompletionSource<byte>();
        using (LocalCommandPipe.Start(name, _ => pending.Task))
        using (var first = RawClient(name))
        {
            first.WriteByte(LocalCommandPipe.CmdOn);
            Assert.Equal(LocalCommandPipe.ReplyBusy,
                LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 500));
            pending.SetResult(LocalCommandPipe.ReplyOk);
        }
    }

    [Fact]
    public void MissingPipeReturnsBusyAfterASmallTimeout()
    {
        var watch = Stopwatch.StartNew();
        Assert.Equal(LocalCommandPipe.ReplyBusy,
            LocalCommandPipe.Send(PipeName(), LocalCommandPipe.CmdOn, 300));
        Assert.InRange(watch.ElapsedMilliseconds, 200, 3000);
        Assert.Equal(LocalCommandPipe.ReplyBusy,
            LocalCommandPipe.Send(PipeName(), LocalCommandPipe.CmdOn, -1));
    }

    // DEFECT: with no server at all (an elevated tray holds the mutex), Connect waits out
    // the whole timeout, 30 s as RunCommand in Hotspot.cs passes it. 8 s stands in for it here.
    [Fact]
    public void MissingPipeGivesUpLongBeforeTheReplyTimeout()
    {
        var watch = Stopwatch.StartNew();
        Assert.Equal(LocalCommandPipe.ReplyBusy,
            LocalCommandPipe.Send(PipeName(), LocalCommandPipe.CmdOn, 8000));
        Assert.InRange(watch.ElapsedMilliseconds, 0, 5000);
    }

    // The first accept is armed synchronously. Race the early disconnect against
    // the read without exhausting other tests' shared thread pool.
    [Fact]
    public void EarlyClientThatLeavesDoesNotWedgeTheServer()
    {
        string name = PipeName();
        using (Serve(name, LocalCommandPipe.ReplyOk))
        {
            for (int i = 0; i < 8; i++) { RawClient(name).Dispose(); }
            Assert.Equal(LocalCommandPipe.ReplyOk,
                LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 5000));
        }
    }

    [Fact]
    public void PipeIsOwnerOnlyAndHasASingleFirstInstance()
    {
        string name = PipeName();
        using (Serve(name, LocalCommandPipe.ReplyOk))
        {
            Assert.Throws<Win32Exception>(() => Serve(name, LocalCommandPipe.ReplyOk));
            using (var client = RawClient(name))
            {
                var security = client.GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);
                var rule = Assert.Single(security
                    .GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<PipeAccessRule>());
                Assert.Equal("S-1-3-4", rule.IdentityReference.Value);
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            }
        }
    }

    [Fact]
    public void DisposeIsIdempotentAndFreesTheName()
    {
        string name = PipeName();
        var server = Serve(name, LocalCommandPipe.ReplyOk);
        Parallel.For(0, 8, _ => server.Dispose());
        server.Dispose();
        using (Serve(name, LocalCommandPipe.ReplyFailed))
        {
            Assert.Equal(LocalCommandPipe.ReplyFailed,
                LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 3000));
        }
    }

    [Fact]
    public void DisposeDuringACommandReleasesTheClient()
    {
        string name = PipeName();
        var entered = new ManualResetEventSlim();
        var pending = new TaskCompletionSource<byte>();
        var server = LocalCommandPipe.Start(name, _ =>
        {
            entered.Set();
            return pending.Task;
        });
        var closer = new Thread(() =>
        {
            entered.Wait(3000);
            server.Dispose();
        });
        closer.Start();
        Assert.Equal(LocalCommandPipe.ReplyFailed,
            LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 5000));
        Assert.True(closer.Join(5000));
        Assert.True(SpinWait.SpinUntil(() => server.Completion.IsCompleted, 3000));
        pending.SetResult(LocalCommandPipe.ReplyOk);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"a\b")]
    [InlineData("a\0b")]
    [InlineData(null)]
    public void InvalidPipeNamesAreRefused(string name)
    {
        Assert.Equal(LocalCommandPipe.ReplyFailed,
            LocalCommandPipe.Send(name, LocalCommandPipe.CmdOn, 100));
        Assert.ThrowsAny<ArgumentException>(() => Serve(name, LocalCommandPipe.ReplyOk));
    }

    [Fact]
    public void StartNeedsAHandler()
    {
        Assert.Throws<ArgumentNullException>(() => LocalCommandPipe.Start(PipeName(), null));
    }
}
