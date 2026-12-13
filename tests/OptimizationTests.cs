using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit;
using static WinFormsCollection;

[Collection("WinForms")]
public class OptimizationTests
{
    [Fact]
    public async Task AbandonedDiagnosisCannotAppendNamesAfterTimeout()
    {
        var os = SyntheticWindows();
        var controller = new HotspotController(os, new FakeClock());
        var names = new List<string> { "previous" };
        os.AbandonReads = true;
        await Assert.ThrowsAsync<System.TimeoutException>(() =>
            Diagnostics.Run(os, controller, false, names));
        await os.Abandoned;
        Assert.Equal(new[] { "previous" }, names);
    }

    [Fact]
    public async Task WindowsReadLimitSurvivesTimeoutAndReleasesWhenWorkerReturns()
    {
        var os = new WindowsPlatform();
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int extra = 0;
        var slow = os.ReadAsync(() =>
        {
            entered.SetResult(true);
            try { return gate.Wait(20000); }
            finally { returned.SetResult(true); }
        }, 1000);
        var pending = new List<Task<bool>>();
        try
        {
            await Assert.ThrowsAsync<System.TimeoutException>(() => slow);
            Assert.True(entered.Task.IsCompleted);
            // One stuck driver must leave room for independent work.
            Assert.Equal(42, await os.ReadAsync(() => 42));
            for (int i = 0; i < 7; i++)
                pending.Add(os.ReadAsync(() => gate.Wait(20000)));
            for (int i = 0; i < 16; i++)
            {
                var refused = os.ReadAsync(() => Interlocked.Increment(ref extra));
                Assert.True(refused.IsFaulted);
                await Assert.ThrowsAsync<System.TimeoutException>(() => refused);
            }
            Assert.Equal(0, extra);
        }
        finally
        {
            gate.Set();
            await Task.WhenAll(pending);
        }
        await returned.Task;
        for (int i = 0; i < 10; i++)
            await Assert.ThrowsAsync<IOException>(() => os.ReadAsync<int>(() => throw new IOException()));
        Assert.Equal(42, await os.ReadAsync(() => 42));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AQueuedToggleRequiresTheClientToStillBeWaiting(bool leave)
    {
        OnUiThread(() =>
        {
            var os = SyntheticWindows();
            using var form = new HotspotForm(os, new FakeClock(), false);
            _ = form.Handle;
            var name = "OneClickHotspot.test." + Guid.NewGuid().ToString("N");
            var queued = new TaskCompletionSource<Task<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var pipe = LocalCommandPipe.Start(name, cmd =>
            {
                var pending = (Task<byte>)Call(form, "HandlePipeCommandAsync", cmd);
                queued.SetResult(pending);
                return pending;
            });
            typeof(HotspotForm).GetField("commandPipe", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(form, pipe);
            using var caller = new System.IO.Pipes.NamedPipeClientStream(".", name,
                System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            caller.Connect(3000);
            caller.WriteByte(LocalCommandPipe.CmdToggle);
            // Hold UI dispatch until the command has been queued and the client
            // has either abandoned the request or remained connected.
            Assert.True(SpinWait.SpinUntil(() => queued.Task.IsCompleted, 5000));
            if (leave) { caller.Dispose(); }
            var result = queued.Task.GetAwaiter().GetResult();
            Pump(result);
            Assert.Equal(leave ? LocalCommandPipe.ReplyBusy : LocalCommandPipe.ReplyOk,
                result.GetAwaiter().GetResult());
            Assert.Equal(leave ? TetherState.Off : TetherState.On, os.TetherNow.State);
        });
    }

    [Fact]
    public void DiagnosticBandReadsPreserveEveryFactIncludingAnUnknownCurrentBand()
    {
        int[] choices = { 0, 2, 5, 6 };
        foreach (int current in choices.Concat(new[] { 99 }))
        for (int mask = 0; mask < 16; mask++)
        {
            var supported = choices.Where((band, index) => (mask & (1 << index)) != 0).ToArray();
            var reads = new HashSet<int>();
            var result = WindowsPlatform.DiagnosticBands(choices, current, 2, band =>
            {
                Assert.True(reads.Add(band));
                return supported.Contains(band);
            });
            Assert.Equal(supported.Length > 0, result.Length > 0);
            Assert.Equal(supported.Contains(current), result.Contains(current.ToString()));
            Assert.Equal(supported.Contains(2), result.Contains("2"));
            if (supported.Contains(current) || supported.Contains(2))
            {
                Assert.All(reads, band => Assert.True(band == current || band == 2));
            }
        }
    }

    [Fact]
    public void DiagnosticBandReadsSkipFailingUnrelatedProbesButReportRequiredFailures()
    {
        bool Check(int band) => band == 6 ? throw new IOException() : true;
        var choices = new[] { 0, 2, 5, 6 };
        Assert.Equal(new[] { "2", "5" }, WindowsPlatform.DiagnosticBands(choices, 5, 2, Check));
        Assert.Throws<IOException>(() => WindowsPlatform.DiagnosticBands(choices, 6, 2, Check));
    }

    [Fact]
    public async Task ShareDiagnoseExportAndStopRoundTrip()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            var clock = new FakeClock();
            var controller = new HotspotController(os, clock);
            Assert.Equal(LocalCommandPipe.ReplyOk, await controller.RunHeadlessCommand(LocalCommandPipe.CmdOn));
            os.SharedId = os.InternetId;
            os.TetherNow.Clients = 1;
            var phone = new ClientInfo { Name = "Phone", Address = "192.168.137.28", Mac = "00:11:22:33:44:55" };
            os.ClientList.Add(phone);
            clock.Ms += 3000;
            await controller.Poll();
            Assert.Equal("state=on clients=1 max=8",
                CliCommand.FormatStatus(controller.Status, controller.DeviceCount, controller.MaxClients));
            Assert.Equal(phone.Mac, Assert.Single(controller.Clients).Mac);
            var names = new List<string>();
            var checks = await Diagnostics.Run(os, controller, false, names);
            Assert.NotEmpty(checks);
            Assert.Equal(AccessPointRead.Diagnosis, os.LastAccessPointRead);
            File.WriteAllText(Path.Combine(dir, Support.LogName),
                "2026-01-01 09:00:00  Status: On\r\n2026-01-01 09:00:01  " + os.Ap.Passphrase + "\r\n");
            var path = Path.Combine(dir, "support.zip");
            Support.WriteBundle(path, os, checks, names);
            Assert.Equal(AccessPointRead.Credentials, os.LastAccessPointRead);
            using (var zip = new ZipArchive(File.OpenRead(path)))
            {
                foreach (string file in new[] { Support.LogName, "diagnostics.txt" })
                using (var reader = new StreamReader(zip.GetEntry(file).Open()))
                {
                    var text = reader.ReadToEnd();
                    Assert.NotEmpty(text);
                    if (file == Support.LogName) { Assert.Contains("Status: On", text); }
                    foreach (string value in new[] { os.Ap.Ssid, os.Ap.Passphrase, phone.Mac, phone.Address })
                    {
                        Assert.DoesNotContain(value, text);
                    }
                }
            }
            Assert.Equal(LocalCommandPipe.ReplyOk, await controller.RunHeadlessCommand(LocalCommandPipe.CmdOff));
            Assert.Equal(TetherState.Off, os.TetherNow.State);
            Assert.Equal(new[] { "start {eth}", "stop" }, os.Calls);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void StandaloneExeRejectsInvalidArgumentsWithoutOpeningAWindow()
    {
        var info = new System.Diagnostics.ProcessStartInfo(typeof(HotspotForm).Assembly.Location, "--invalid")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        using (var process = System.Diagnostics.Process.Start(info))
        {
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                throw new TimeoutException("The invalid command did not exit.");
            }
            Assert.Equal(CliExit.InvalidArgs, process.ExitCode);
            Assert.Contains("Usage:", process.StandardError.ReadToEnd());
        }
    }

    static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "HotspotOptTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static FakeWindows SyntheticWindows(string logDir = null)
    {
        var os = new FakeWindows { LogDir = logDir };
        os.Ap = new AccessPoint
        {
            Ssid = "SyntheticHotspot",
            Passphrase = "synthetic-pass-01",
            Band = "Auto",
            Security = "Wpa2",
            Bands = new[] { "Auto", "TwoPointFourGigahertz", "FiveGigahertz" },
            Securities = new[] { "Wpa2" }
        };
        return os;
    }

    static T Field<T>(object instance, string name)
    {
        var field = instance.GetType().GetField(name,
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(field);
        return (T)field.GetValue(instance);
    }

    static object Call(object instance, string name, params object[] args)
    {
        var method = instance.GetType().GetMethod(name,
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(method);
        return method.Invoke(instance, args);
    }

    static void Click(Button button)
    {
        Assert.True(button.Enabled, "Expected button to be enabled before click.");
        var onClick = typeof(Button).GetMethod("OnClick",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(onClick);
        onClick.Invoke(button, new object[] { EventArgs.Empty });
    }

    static void TriggerTimerTick(System.Windows.Forms.Timer timer)
    {
        var onTick = typeof(System.Windows.Forms.Timer).GetMethod("OnTick",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(onTick);
        onTick.Invoke(timer, new object[] { EventArgs.Empty });
    }

    static void TriggerDeactivate(Form form)
    {
        var onDeactivate = typeof(Form).GetMethod("OnDeactivate",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(onDeactivate);
        onDeactivate.Invoke(form, new object[] { EventArgs.Empty });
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
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "UI test timed out.");
        if (error != null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    // --- 1. VerifiedExecutable ---

    [Fact]
    public void VerifiedExecutableOpensReadOnlyReadSharedHandleWhenUnmodified()
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "synthetic-app.exe");
            byte[] content = Encoding.UTF8.GetBytes("synthetic-executable-payload-v1");
            File.WriteAllBytes(file, content);

            var verified = new VerifiedExecutable(file);
            using (FileStream handle = verified.OpenVerified())
            {
                Assert.NotNull(handle);
                Assert.True(handle.CanRead);
                Assert.False(handle.CanWrite);
                Assert.Equal(Path.GetFullPath(file), Path.GetFullPath(handle.Name));
                Assert.Equal(content.Length, handle.Length);

                // Read-shared: another reader can open the same file while the handle is held.
                using (var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Assert.Equal(content.Length, reader.Length);
                }

                // Write and delete are blocked while the verified handle is held.
                Assert.Throws<IOException>(() =>
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
                });
                Assert.ThrowsAny<IOException>(() => File.Delete(file));
            }

            // Can be opened again once the previous handle is disposed.
            using (FileStream second = verified.OpenVerified())
            {
                Assert.True(second.CanRead);
                Assert.False(second.CanWrite);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("synthetic-executable-payload-v2")] // same length, different bytes
    [InlineData("synthetic-executable-payload-v1-extended")] // different length
    public void VerifiedExecutableThrowsIOExceptionWhenContentChanges(string tampered)
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "synthetic-app.exe");
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes("synthetic-executable-payload-v1"));

            var verified = new VerifiedExecutable(file);
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes(tampered));

            Assert.Throws<IOException>(() =>
            {
                using (verified.OpenVerified()) { }
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void VerifiedExecutableThrowsIOExceptionWhenReplacedOrDeleted()
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "synthetic-app.exe");
            string swap = Path.Combine(dir, "replacement.exe");
            File.WriteAllBytes(file, Encoding.UTF8.GetBytes("original-binary-bytes"));

            var verified = new VerifiedExecutable(file);

            // Atomic-style replacement with a different file at the original path.
            File.WriteAllBytes(swap, Encoding.UTF8.GetBytes("replaced-binary-bytes"));
            File.Delete(file);
            File.Move(swap, file);
            Assert.Throws<IOException>(() =>
            {
                using (verified.OpenVerified()) { }
            });

            // Deleted file.
            File.Delete(file);
            Assert.ThrowsAny<IOException>(() =>
            {
                using (verified.OpenVerified()) { }
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void VerifiedExecutableThrowsWhenSnapshotFileIsMissing()
    {
        string dir = TempDir();
        try
        {
            string missing = Path.Combine(dir, "does-not-exist.exe");
            Assert.ThrowsAny<IOException>(() => new VerifiedExecutable(missing));
        }
        finally { Directory.Delete(dir, true); }
    }

    // --- 2. Support.WriteBundle allowlisted log export ---

    [Fact]
    public void ExportIncludesCompletedEventsWhileAnAppenderHoldsTheLog()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            string bundle = Path.Combine(dir, "snapshot.zip");
            Support.Append(dir, "Status: On");
            Support.Append(dir, "raw secret from an older network");
            File.AppendAllText(Path.Combine(dir, Support.LogName), "2026-12-01 13:12:11  Status: Off");
            using (new FileStream(Path.Combine(dir, Support.LogName), FileMode.Append,
                FileAccess.Write, FileShare.Read))
            {
                Support.WriteBundle(bundle, os, Array.Empty<Check>(), Array.Empty<string>());
            }
            using var zip = new ZipArchive(File.OpenRead(bundle));
            var entry = zip.GetEntry(Support.LogName);
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.Contains("  Status: On", text);
            Assert.DoesNotContain("secret", text);
            Assert.DoesNotContain("Status: Off", text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task CancelDuringCredentialReadSkipsSourceLookup()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            using var cancel = new CancellationTokenSource();
            using var entered = os.ApEntered = new ManualResetEventSlim();
            using var gate = os.ApGate = new ManualResetEventSlim();
            var write = Task.Run(() => Support.WriteBundle(Path.Combine(dir, "canceled.zip"),
                os, Array.Empty<Check>(), Array.Empty<string>(), null, cancel.Token));
            try
            {
                Assert.True(entered.Wait(5000));
                cancel.Cancel();
            }
            finally { gate.Set(); }
            await Assert.ThrowsAsync<OperationCanceledException>(() => write);
            Assert.Equal(0, os.SourcesReads);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CanceledExportDoesNotStartAnotherWindowsRead()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            int initial = os.SourcesReads;
            Assert.Throws<OperationCanceledException>(() =>
                Support.WriteBundle(Path.Combine(dir, "canceled.zip"), os, Array.Empty<Check>(),
                    Array.Empty<string>(), null, new CancellationToken(true)));
            Assert.Equal(initial, os.SourcesReads);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WriteBundleKeepsRecognizedLogLinesAndDropsArbitraryAndPriorNetworkText()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            string started = "Started " + Support.About(os) + ".";
            Support.Append(dir, started);
            Support.Append(dir, "Status: On");
            Support.Append(dir, "Status: Off");
            Support.Append(dir, "The PC woke from sleep or hibernation.");
            Support.Append(dir, "Diagnose: no problems.");
            Support.Append(dir, "Diagnose: Problem: Wi-Fi.");
            Support.Append(dir, "Fix for Wi-Fi: done.");

            // Arbitrary raw lines and text resembling a prior network must be dropped.
            Support.Append(dir, "The hotspot shares PriorCafeWifi (Intel Wi-Fi 6 AX201).");
            Support.Append(dir, "PriorHotspot old-secret-9999");
            Support.Append(dir, "Status: On; PriorCafeWifi old-secret-9999");
            Support.Append(dir, "Diagnose: Problem: PriorCafeWifi.");
            File.AppendAllText(Path.Combine(dir, Support.LogName),
                "Status: On" + Environment.NewLine +
                "unformatted raw secret-token-42" + Environment.NewLine);

            string zipPath = Path.Combine(dir, "bundle.zip");
            var checks = new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Pass, Text = "OK." } };
            Support.WriteBundle(zipPath, os, checks, Array.Empty<string>());

            using (var zip = new ZipArchive(File.OpenRead(zipPath)))
            {
                var logEntry = zip.GetEntry(Support.LogName);
                Assert.NotNull(logEntry);
                string exported;
                using (var reader = new StreamReader(logEntry.Open()))
                {
                    exported = reader.ReadToEnd();
                }

                Assert.Contains("  Application started.", exported);
                Assert.Contains("  Status: On", exported);
                Assert.Contains("  Status: Off", exported);
                Assert.Contains("  The PC woke from sleep or hibernation.", exported);
                Assert.Contains("  Diagnose: no problems.", exported);
                Assert.Contains("  Diagnose: Problem: Wi-Fi.", exported);
                Assert.Contains("  Fix for Wi-Fi: done.", exported);

                foreach (string forbidden in new[]
                {
                    "PriorCafeWifi",
                    "PriorHotspot",
                    "old-secret-9999",
                    "The hotspot shares",
                    "secret-token-42",
                    "unformatted raw"
                })
                {
                    Assert.DoesNotContain(forbidden, exported);
                }

                // Every exported log line must carry the standard timestamp prefix.
                var lines = exported.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                Assert.All(lines, line =>
                    Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}  ", line));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WriteBundleFiltersRotatedLogAndDropsUnrecognizedOnlyLogContent()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            // Rotated log has one recognized line mixed with prior-network raw text.
            File.WriteAllText(Path.Combine(dir, Support.OldLogName),
                "2026-12-10 07:53:12  Status: On" + Environment.NewLine +
                "2026-12-10 07:53:13  The hotspot shares PreviousGuestNet (Wi-Fi)." + Environment.NewLine +
                "2026-12-10 07:53:14  previous-passphrase-1234" + Environment.NewLine);

            // Current log has only unrecognized raw lines.
            File.WriteAllText(Path.Combine(dir, Support.LogName),
                "2026-12-11 08:00:00  The hotspot shares AnotherOldNet (Wi-Fi)." + Environment.NewLine +
                "raw-only-line-never-export" + Environment.NewLine);

            string zipPath = Path.Combine(dir, "bundle.zip");
            var checks = new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Pass, Text = "OK." } };
            Support.WriteBundle(zipPath, os, checks, Array.Empty<string>());

            using (var zip = new ZipArchive(File.OpenRead(zipPath)))
            {
                var oldEntry = zip.GetEntry(Support.OldLogName);
                Assert.NotNull(oldEntry);
                using (var reader = new StreamReader(oldEntry.Open()))
                {
                    string oldText = reader.ReadToEnd();
                    Assert.Contains("Status: On", oldText);
                    Assert.DoesNotContain("PreviousGuestNet", oldText);
                    Assert.DoesNotContain("previous-passphrase-1234", oldText);
                }

                var currentEntry = zip.GetEntry(Support.LogName);
                if (currentEntry != null)
                {
                    using (var reader = new StreamReader(currentEntry.Open()))
                    {
                        string currentText = reader.ReadToEnd();
                        Assert.DoesNotContain("AnotherOldNet", currentText);
                        Assert.DoesNotContain("raw-only-line-never-export", currentText);
                        Assert.Equal("", currentText.Trim());
                    }
                }
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // --- 3. Wait.Within ---

    [Fact]
    public async Task WaitWithinReturnsResultAndCompletesBeforeTimeout()
    {
        bool genericTokenCanceledDuringWork = true;
        int value = await Wait.Within(async token =>
        {
            await Task.Delay(10, token);
            genericTokenCanceledDuringWork = token.IsCancellationRequested;
            return 42;
        }, 5000, "Reading synthetic value");

        Assert.Equal(42, value);
        Assert.False(genericTokenCanceledDuringWork);

        bool voidRan = false;
        bool voidTokenCanceledDuringWork = true;
        await Wait.Within(async token =>
        {
            await Task.Delay(10, token);
            voidTokenCanceledDuringWork = token.IsCancellationRequested;
            voidRan = true;
        }, 5000, "Running synthetic action");

        Assert.True(voidRan);
        Assert.False(voidTokenCanceledDuringWork);
    }

    [Fact]
    public async Task WaitWithinTimesOutAndCancelsForHangingAndCooperativeWork()
    {
        var hangingGeneric = new TaskCompletionSource<int>();
        bool genericCanceled = false;
        var genericError = await Assert.ThrowsAsync<TimeoutException>(() => Wait.Within(token =>
        {
            token.Register(() => genericCanceled = true);
            return hangingGeneric.Task;
        }, 30, "Generic operation"));
        Assert.True(genericCanceled);
        Assert.StartsWith("Generic operation took longer than", genericError.Message);
        // A late fault on the abandoned task must stay observed.
        hangingGeneric.SetException(new InvalidOperationException("late synthetic error"));

        var hangingVoid = new TaskCompletionSource<bool>();
        bool voidCanceled = false;
        var voidError = await Assert.ThrowsAsync<TimeoutException>(() => Wait.Within(token =>
        {
            token.Register(() => voidCanceled = true);
            return (Task)hangingVoid.Task;
        }, 30, "Void operation"));
        Assert.True(voidCanceled);
        Assert.StartsWith("Void operation took longer than", voidError.Message);
        hangingVoid.SetException(new InvalidOperationException("late synthetic void error"));

        // Work that cooperatively observes the timeout token still reports TimeoutException.
        var cooperativeError = await Assert.ThrowsAsync<TimeoutException>(() =>
            Wait.Within(async token =>
            {
                await Task.Delay(5000, token);
                return 1;
            }, 30, "Cooperative wait"));
        Assert.StartsWith("Cooperative wait took longer than", cooperativeError.Message);
    }

    [Fact]
    public async Task WaitWithinPropagatesSynchronousAsyncExceptionsAndExternalCancellation()
    {
        var syncGeneric = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait.Within<int>(_ => throw new InvalidOperationException("sync generic"), 5000, "Sync"));
        Assert.Equal("sync generic", syncGeneric.Message);

        var syncVoid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait.Within(_ => throw new InvalidOperationException("sync void"), 5000, "Sync"));
        Assert.Equal("sync void", syncVoid.Message);

        var asyncGeneric = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait.Within<int>(async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("async generic");
            }, 5000, "Async"));
        Assert.Equal("async generic", asyncGeneric.Message);

        var asyncVoid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait.Within(async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("async void");
            }, 5000, "Async"));
        Assert.Equal("async void", asyncVoid.Message);

        using (var external = new CancellationTokenSource())
        {
            external.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Wait.Within<int>(_ => Task.FromCanceled<int>(external.Token), 5000, "External cancel"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Wait.Within(_ => Task.FromCanceled(external.Token), 5000, "External cancel"));
        }
    }

    // --- 4. HotspotForm secret visibility & QR hiding ---

    [Fact]
    public void QrAndPasswordAreHiddenByDefaultAndCanBeToggled()
    {
        OnUiThread(() =>
        {
            var os = SyntheticWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var qr = Field<PictureBox>(form, "qr");
                var qrToggle = Field<Button>(form, "qrToggle");
                var reveal = Field<Button>(form, "reveal");
                var password = Field<TextBox>(form, "password");
                var secretTimer = Field<System.Windows.Forms.Timer>(form, "secretTimer");

                Assert.Equal(30000, secretTimer.Interval);
                Assert.False(secretTimer.Enabled);
                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(qr.Image);

                Pump((Task)Call(form, "ReadNetwork"));

                // Even after loading credentials, password and QR stay hidden by default.
                Assert.Equal("synthetic-pass-01", password.Text);
                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(qr.Image);
                Assert.False(secretTimer.Enabled);
                Assert.True(qrToggle.Enabled);
                Assert.True(reveal.Enabled);

                // Toggling QR reveals it and arms the auto-hide timer.
                Call(form, "ToggleQr");
                Assert.NotNull(qr.Image);
                Assert.True(secretTimer.Enabled);

                // Toggling QR again hides it and stops the timer when no secret is visible.
                Call(form, "ToggleQr");
                Assert.Null(qr.Image);
                Assert.False(secretTimer.Enabled);

                // Clicking qrToggle also toggles QR visibility.
                Click(qrToggle);
                Assert.NotNull(qr.Image);
                Assert.True(secretTimer.Enabled);

                Call(form, "HideSecrets");
                Assert.Null(qr.Image);
                Assert.True(password.UseSystemPasswordChar);
                Assert.False(secretTimer.Enabled);
            }
        });
    }

    [Fact]
    public void SecretTimeoutHidesBothPasswordAndQr()
    {
        OnUiThread(() =>
        {
            var os = SyntheticWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var qr = Field<PictureBox>(form, "qr");
                var reveal = Field<Button>(form, "reveal");
                var password = Field<TextBox>(form, "password");
                var secretTimer = Field<System.Windows.Forms.Timer>(form, "secretTimer");

                Pump((Task)Call(form, "ReadNetwork"));

                Click(reveal);
                Call(form, "ToggleQr");
                Assert.False(password.UseSystemPasswordChar);
                Assert.NotNull(qr.Image);
                Assert.Equal(30000, secretTimer.Interval);
                Assert.True(secretTimer.Enabled);

                TriggerTimerTick(secretTimer);

                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(qr.Image);
                Assert.False(secretTimer.Enabled);
            }
        });
    }

    [Fact]
    public void WindowDeactivationHidesBothPasswordAndQr()
    {
        OnUiThread(() =>
        {
            var os = SyntheticWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var qr = Field<PictureBox>(form, "qr");
                var reveal = Field<Button>(form, "reveal");
                var password = Field<TextBox>(form, "password");
                var secretTimer = Field<System.Windows.Forms.Timer>(form, "secretTimer");

                Pump((Task)Call(form, "ReadNetwork"));

                Click(reveal);
                Call(form, "ToggleQr");
                Assert.False(password.UseSystemPasswordChar);
                Assert.NotNull(qr.Image);
                Assert.True(secretTimer.Enabled);

                TriggerDeactivate(form);

                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(qr.Image);
                Assert.False(secretTimer.Enabled);
            }
        });
    }

    [Theory]
    [InlineData("SyntheticHotspot", "synthetic-pass-02")]
    [InlineData("SyntheticHotspot-Renamed", "synthetic-pass-01")]
    public void CredentialChangeHidesBothPasswordAndQr(string newSsid, string newPassphrase)
    {
        OnUiThread(() =>
        {
            var os = SyntheticWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var qr = Field<PictureBox>(form, "qr");
                var reveal = Field<Button>(form, "reveal");
                var password = Field<TextBox>(form, "password");
                var secretTimer = Field<System.Windows.Forms.Timer>(form, "secretTimer");

                Pump((Task)Call(form, "ReadNetwork"));

                Click(reveal);
                Call(form, "ToggleQr");
                Assert.False(password.UseSystemPasswordChar);
                Assert.NotNull(qr.Image);
                Assert.True(secretTimer.Enabled);

                os.Ap.Ssid = newSsid;
                os.Ap.Passphrase = newPassphrase;
                Pump((Task)Call(form, "ReadNetwork"));

                Assert.Equal(newPassphrase, password.Text);
                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(qr.Image);
                Assert.False(secretTimer.Enabled);
            }
        });
    }

    // --- 6. Verify EXE before enabling startup ---

    [Fact]
    public void ChangeStartupVerifiesExecutableAndPreservesPercentSequences()
    {
        string dir = Path.Combine(TempDir(), "folder%20name");
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "OneClickHotspot.exe");
            File.WriteAllBytes(exe, Encoding.UTF8.GetBytes("verified-startup-binary"));
            var verified = new VerifiedExecutable(exe);

            var events = new List<string>();
            string written = null;
            WindowsPlatform.ChangeStartup(verified, true,
                cmd => { written = cmd; events.Add("update"); },
                () => events.Add("clear-approval"));

            Assert.Equal("\"" + Path.GetFullPath(exe) + "\" --tray", written);
            Assert.Equal(new[] { "update", "clear-approval" }, events);
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir), true); }
    }

    [Fact]
    public void ChangeStartupRejectsMissingOrModifiedExecutableWithoutTouchingRegistry()
    {
        string dir = TempDir();
        try
        {
            string exe = Path.Combine(dir, "OneClickHotspot.exe");
            File.WriteAllBytes(exe, Encoding.UTF8.GetBytes("original-binary"));
            var verified = new VerifiedExecutable(exe);

            // Tamper with the file after launch.
            File.WriteAllBytes(exe, Encoding.UTF8.GetBytes("tampered-binary"));
            bool touched = false;
            Assert.Throws<IOException>(() => WindowsPlatform.ChangeStartup(verified, true,
                _ => touched = true, () => touched = true));
            Assert.False(touched);

            // Missing verification baseline.
            Assert.Throws<IOException>(() => WindowsPlatform.ChangeStartup(null, true,
                _ => touched = true, () => touched = true));
            Assert.False(touched);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ChangeStartupDoesNotClearApprovalWhenWriteFails()
    {
        string dir = TempDir();
        try
        {
            string exe = Path.Combine(dir, "OneClickHotspot.exe");
            File.WriteAllBytes(exe, Encoding.UTF8.GetBytes("verified-startup-binary"));
            var verified = new VerifiedExecutable(exe);

            bool cleared = false;
            Assert.Throws<UnauthorizedAccessException>(() => WindowsPlatform.ChangeStartup(verified, true,
                _ => throw new UnauthorizedAccessException("Registry is read-only."),
                () => cleared = true));
            Assert.False(cleared);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ChangeStartupAllowsDisablingWithoutVerifiedExecutable()
    {
        var events = new List<string>();
        string written = "initial";
        WindowsPlatform.ChangeStartup(null, false,
            cmd => { written = cmd; events.Add("update"); },
            () => events.Add("clear-approval"));

        Assert.Null(written);
        Assert.Equal(new[] { "update", "clear-approval" }, events);
    }

    // --- 7. Reject malformed network names ---

    [Theory]
    [InlineData("   ")]
    [InlineData("Hot\0spot")]
    [InlineData("Hot\r\nspot")]
    [InlineData("Hot\tspot")]
    [InlineData("Hot\x7fspot")]
    [InlineData("Hot\u0085spot")]
    [InlineData("Hot\u2028spot")]
    [InlineData("Hot\u202Espot")]
    [InlineData("Hot\uFEFFspot")]
    public async Task MalformedNetworkNamesAreRejectedBeforeWindowsSeesThem(string badSsid)
    {
        var os = SyntheticWindows();
        var hotspot = new HotspotController(os, new FakeClock());

        string error = await hotspot.SaveNetwork(badSsid, "valid-pass-123");

        Assert.NotNull(error);
        Assert.Contains("must be", error);
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("write-ap"));
    }

    [Fact]
    public async Task UnpairedSurrogateNetworkNameIsRejectedBeforeWindowsSeesIt()
    {
        var os = SyntheticWindows();
        var hotspot = new HotspotController(os, new FakeClock());
        string badSsid = "Hot" + '\uD800' + "spot";

        string error = await hotspot.SaveNetwork(badSsid, "valid-pass-123");

        Assert.NotNull(error);
        Assert.Contains("must be", error);
        Assert.DoesNotContain(os.Calls, c => c.StartsWith("write-ap"));
    }

    [Fact]
    public async Task DiagnosticsFlagsMalformedNetworkName()
    {
        var os = SyntheticWindows();
        os.Ap.Ssid = "Bad\nName";
        var hotspot = new HotspotController(os, new FakeClock());

        var checks = await Diagnostics.Run(os, hotspot);
        var check = Assert.Single(checks, c => c.Name == "Network name and password");

        Assert.Equal(Verdict.Fail, check.Verdict);
        Assert.Contains("control characters", check.Text);
    }

    // --- 8. Direct Wi-Fi QR rendering ---

    [Theory]
    [InlineData("My Hotspot", "password123", "Wpa2")]
    [InlineData("Caf\u00E9;,", "a:b\\c\"d123", "Wpa3")]
    [InlineData("\u65E5\u672C\u8A9E", "pass-with-space 99", "Wpa3TransitionMode")]
    public void DirectWifiQrRenderMatchesTwoStepRenderPixelForPixel(string ssid, string pass,
        string security)
    {
        string payload = LegacyWifiQr.Payload(ssid, pass, security);
        using (var expected = LegacyWifiQr.Render(payload, 200))
        using (var actual = WifiQr.Render(ssid, pass, security, 200))
        {
            Assert.Equal(expected.Width, actual.Width);
            Assert.Equal(expected.Height, actual.Height);
            for (int y = 0; y < expected.Height; y++)
            {
                for (int x = 0; x < expected.Width; x++)
                {
                    Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
                }
            }
        }
    }

    // --- 9. Atomic support ZIP write and non-blocking async DiagnoseForm export ---

    [Fact]
    public void WriteBundlePreservesExistingFileAndCleansTempOnWriteFailure()
    {
        string dir = TempDir();
        try
        {
            string logDir = Path.Combine(dir, "logs");
            var os = SyntheticWindows(logDir);
            string zipPath = Path.Combine(dir, "support.zip");
            byte[] original = Encoding.UTF8.GetBytes("existing-good-archive-bytes");
            File.WriteAllBytes(zipPath, original);

            Assert.Throws<IOException>(() => Support.WriteBundle(zipPath, os,
                new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Pass, Text = "OK." } },
                Array.Empty<string>(),
                _ => throw new IOException("Simulated disk full.")));

            Assert.Equal(original, File.ReadAllBytes(zipPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WriteBundleLeavesNoPartialZipWhenNewFileFails()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(Path.Combine(dir, "logs"));
            string zipPath = Path.Combine(dir, "new-support.zip");

            Assert.Throws<IOException>(() => Support.WriteBundle(zipPath, os,
                new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Pass, Text = "OK." } },
                Array.Empty<string>(),
                _ => throw new IOException("Simulated write interruption.")));

            Assert.False(File.Exists(zipPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WriteBundleReplacesExistingFileAtomicallyOnSuccess()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(Path.Combine(dir, "logs"));
            string zipPath = Path.Combine(dir, "support.zip");
            File.WriteAllBytes(zipPath, Encoding.UTF8.GetBytes("old-content"));

            Support.WriteBundle(zipPath, os,
                new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Pass, Text = "OK." } },
                Array.Empty<string>());

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                Assert.NotNull(zip.GetEntry("about.txt"));
                Assert.NotNull(zip.GetEntry("diagnostics.txt"));
                Assert.NotNull(zip.GetEntry("THIRD-PARTY-NOTICES.txt"));
            }
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WriteBundlePreservesLockedTargetAndCleansTemp()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(Path.Combine(dir, "logs"));
            string zipPath = Path.Combine(dir, "locked.zip");
            byte[] original = Encoding.UTF8.GetBytes("locked-good-archive");
            File.WriteAllBytes(zipPath, original);

            using (new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.ThrowsAny<Exception>(() => Support.WriteBundle(zipPath, os,
                    new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Pass, Text = "OK." } },
                    Array.Empty<string>()));
            }

            Assert.Equal(original, File.ReadAllBytes(zipPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DiagnoseFormExportRunsAsyncWithoutBlockingAndRestoresControls()
    {
        string dir = TempDir();
        try
        {
            OnUiThread(() =>
            {
                var os = SyntheticWindows(Path.Combine(dir, "logs"));
                var hotspot = new HotspotController(os, new FakeClock());
                using (var form = new DiagnoseForm(os, hotspot))
                {
                    Pump(form.Run(null));
                    var export = Field<Button>(form, "export");
                    var again = Field<Button>(form, "again");
                    var summary = Field<Label>(form, "summary");
                    var gate = new TaskCompletionSource<bool>();
                    os.ReadGate = gate;

                    string zipPath = Path.Combine(dir, "async-support.zip");
                    var task = form.ExportTo(zipPath);

                    Assert.False(task.IsCompleted);
                    Assert.False(export.Enabled);
                    Assert.False(again.Enabled);
                    Assert.Contains("Saving", summary.Text);

                    gate.SetResult(true);
                    Pump(task);

                    Assert.True(export.Enabled);
                    Assert.True(again.Enabled);
                    Assert.Contains("Saved the support bundle", summary.Text);
                    Assert.True(File.Exists(zipPath));
                }
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DiagnoseFormExportHandlesDisposalAndTimeoutsGracefully()
    {
        string dir = TempDir();
        try
        {
            OnUiThread(() =>
            {
                var os = SyntheticWindows(Path.Combine(dir, "logs"));
                var hotspot = new HotspotController(os, new FakeClock());
                using (var form = new DiagnoseForm(os, hotspot))
                {
                    Pump(form.Run(null));
                    os.ReadError = new TimeoutException("Reading from Windows timed out.");
                    Pump(form.ExportTo(Path.Combine(dir, "timeout.zip")));
                    Assert.Contains("wasn't saved", Field<Label>(form, "summary").Text);
                    Assert.True(Field<Button>(form, "export").Enabled);
                }

                os.ReadError = null;
                var gate = new TaskCompletionSource<bool>();
                os.ReadGate = gate;
                Task inFlight;
                using (var form = new DiagnoseForm(os, hotspot))
                {
                    inFlight = form.ExportTo(Path.Combine(dir, "disposed.zip"));
                    Assert.False(inFlight.IsCompleted);
                }
                gate.SetResult(true);
                Pump(inFlight);
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    // --- 10. Remove duplicate Windows connection queries ---

    [Fact]
    public async Task DiagnosticsRunQueriesInternetSourceIdOnlyOnce()
    {
        var os = SyntheticWindows();
        var hotspot = new HotspotController(os, new FakeClock());
        os.InternetIdReads = 0;

        await Diagnostics.Run(os, hotspot);

        Assert.Equal(1, os.InternetIdReads);
    }

    [Fact]
    public async Task PollReusesInternetSourceIdForHealthCheckAndSkipsWhenOff()
    {
        var os = SyntheticWindows();
        var clock = new FakeClock();
        var hotspot = new HotspotController(os, clock);
        await hotspot.TurnOn();

        // While On and due for health check with failing DNS, Poll should query
        // InternetSourceId only once and reuse it in Unhealthy().
        os.Dns = false;
        os.TetherNow.State = TetherState.On;
        clock.Ms += 61_000;
        os.InternetIdReads = 0;

        await hotspot.Poll();

        Assert.Equal(1, os.InternetIdReads);
        Assert.Contains("DNS", hotspot.Message);

        // When hotspot turns Off (follow is true, retry is false), Poll should not query
        // InternetSourceId at all.
        os.TetherNow.State = TetherState.Off;
        os.StartStatus = "UnknownError";
        os.InternetIdReads = 0;
        await hotspot.Poll();
        // Poll snapshot itself did 0 reads (and Start's single-source PickSource also does 0).
        Assert.Equal(0, os.InternetIdReads);
    }

    [Fact]
    public async Task TurnOnSkipsRedundantInternetSourceIdWhenSingleConnectionIsOnline()
    {
        var os = SyntheticWindows();
        var hotspot = new HotspotController(os, new FakeClock());
        Assert.Single(os.SourceList);
        os.InternetIdReads = 0;

        await hotspot.TurnOn();

        // Only read once after Start succeeds (to record followedInternet), not during Source().
        Assert.Equal(1, os.InternetIdReads);
    }

    [Fact]
    public void HotspotFormReadSourcesSkipsInternetSourceIdWithSingleOnlineConnection()
    {
        OnUiThread(() =>
        {
            var os = SyntheticWindows();
            Assert.Single(os.SourceList);
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                os.InternetIdReads = 0;
                Pump((Task)Call(form, "ReadSources"));
                Assert.Equal(0, os.InternetIdReads);

                // With two online connections, InternetSourceId is queried to break ties.
                os.SourceList.Add(new SourceInfo { Id = "{wifi}", Name = "Home", Internet = true, Hardware = true });
                os.InternetIdReads = 0;
                Pump((Task)Call(form, "ReadSources"));
                Assert.Equal(1, os.InternetIdReads);
            }
        });
    }

    sealed class AdapterReads
    {
        public readonly FakeClock Clock = new FakeClock();
        public long Epoch;
        public int KindReads, DescriptionReads;
        readonly AdapterMetadataCache cache;

        public AdapterReads() { cache = new AdapterMetadataCache(Clock); }

        public void Clear() => cache.Clear();

        public (Dictionary<string, NativeAdapterKind> Kinds, Dictionary<string, string> Descriptions)
            Read(bool forceRefresh = false, bool kindsOnly = false, Action duringKinds = null)
        {
            Dictionary<string, NativeAdapterKind> ReadKinds()
            {
                var kind = new NativeAdapterKind { Kind = ++KindReads };
                duringKinds?.Invoke();
                return new Dictionary<string, NativeAdapterKind> { ["nic"] = kind };
            }
            Dictionary<string, string> ReadDescriptions() =>
                new Dictionary<string, string> { ["nic"] = "Adapter " + ++DescriptionReads };

            return cache.Get(Epoch, () => Epoch, forceRefresh, ReadKinds,
                readDescriptions: kindsOnly ? null : ReadDescriptions);
        }
    }

    [Fact]
    public void AdapterMetadataIsReusedUntilTheExactTtlBoundary()
    {
        var reads = new AdapterReads();
        var initial = reads.Read();
        reads.Clock.Ms += 59999;
        var hit = reads.Read();
        Assert.Same(initial.Kinds, hit.Kinds);
        Assert.Same(initial.Descriptions, hit.Descriptions);
        Assert.Equal((1, 1), (reads.KindReads, reads.DescriptionReads));

        reads.Clock.Ms++;
        var expired = reads.Read();
        Assert.Equal(2, expired.Kinds["nic"].Kind);
        Assert.Equal("Adapter 2", expired.Descriptions["nic"]);
        Assert.Equal((2, 2), (reads.KindReads, reads.DescriptionReads));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdapterMetadataRefreshesImmediatelyOnEpochChangeOrDiagnosis(bool forceRefresh)
    {
        var reads = new AdapterReads();
        reads.Read();
        if (!forceRefresh) { reads.Epoch++; }

        var updated = reads.Read(forceRefresh: forceRefresh);
        Assert.Equal(2, updated.Kinds["nic"].Kind);
        Assert.Equal("Adapter 2", updated.Descriptions["nic"]);
        var hit = reads.Read();
        Assert.Same(updated.Kinds, hit.Kinds);
        Assert.Same(updated.Descriptions, hit.Descriptions);
        Assert.Equal((2, 2), (reads.KindReads, reads.DescriptionReads));
    }

    [Fact]
    public void AdapterMetadataReadAcrossAnEpochChangeIsReturnedButNotCached()
    {
        var reads = new AdapterReads();
        var interrupted = reads.Read(duringKinds: () => reads.Epoch++);
        Assert.Equal(1, interrupted.Kinds["nic"].Kind);
        Assert.Equal("Adapter 1", interrupted.Descriptions["nic"]);

        var fresh = reads.Read();
        Assert.Equal(2, fresh.Kinds["nic"].Kind);
        Assert.Equal("Adapter 2", fresh.Descriptions["nic"]);
        Assert.Equal((2, 2), (reads.KindReads, reads.DescriptionReads));
    }

    [Fact]
    public void LateKindsReadCannotEvictAFinishedRefreshFromANewerEpoch()
    {
        var reads = new AdapterReads();
        var slow = reads.Read(kindsOnly: true, duringKinds: () =>
        {
            // Finish the new epoch's read before the old one reaches the cache lock.
            reads.Epoch++;
            reads.Read(forceRefresh: true);
        });
        Assert.Equal(1, slow.Kinds["nic"].Kind);
        var hit = reads.Read();
        Assert.Equal(2, hit.Kinds["nic"].Kind);
        Assert.Equal("Adapter 1", hit.Descriptions["nic"]);
        Assert.Equal((2, 1), (reads.KindReads, reads.DescriptionReads));
    }

    [Fact]
    public async Task LaterAdapterReadWinsEvenWhenTheFirstFullSnapshotFinishesLast()
    {
        // Same epoch, same clock tick, no invalidation. Only start order distinguishes them.
        var cache = new AdapterMetadataCache(new FakeClock());
        var aKinds = new Dictionary<string, NativeAdapterKind> { ["nic"] = new NativeAdapterKind { Kind = 1 } };
        var bKinds = new Dictionary<string, NativeAdapterKind> { ["nic"] = new NativeAdapterKind { Kind = 2 } };
        var aNames = new Dictionary<string, string> { ["nic"] = "A" };
        var bNames = new Dictionary<string, string> { ["nic"] = "B" };
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var release = new ManualResetEventSlim())
        {
            var first = Task.Run(() => cache.Get(0, () => 0, false, () => aKinds, () =>
            {
                entered.SetResult(true);
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "Read B did not finish.");
                return aNames;
            }));
            try
            {
                Assert.Same(entered.Task, await Task.WhenAny(entered.Task, first, Task.Delay(10000)));
                var second = cache.Get(0, () => 0, false, () => bKinds, () => bNames);
                Assert.Same(bKinds, second.Kinds);
                Assert.Same(bNames, second.Descriptions);
                Assert.False(first.IsCompleted);
            }
            finally { release.Set(); }
            var late = await first;
            Assert.Same(aKinds, late.Kinds);
            Assert.Same(aNames, late.Descriptions);
            var hit = cache.Get(0, () => 0, false,
                () => throw new InvalidOperationException("Kinds were evicted."),
                () => throw new InvalidOperationException("Descriptions were evicted."));
            Assert.Same(bKinds, hit.Kinds);
            Assert.Same(bNames, hit.Descriptions);
        }
    }

    [Fact]
    public void LateKindsReadCannotOverwriteARefreshFromTheSameEpoch()
    {
        var reads = new AdapterReads();
        Dictionary<string, NativeAdapterKind> refreshedKinds = null;
        Dictionary<string, string> refreshedDescriptions = null;
        var slow = reads.Read(kindsOnly: true, duringKinds: () =>
        {
            var refreshed = reads.Read(forceRefresh: true);
            refreshedKinds = refreshed.Kinds;
            refreshedDescriptions = refreshed.Descriptions;
        });
        Assert.Equal(1, slow.Kinds["nic"].Kind);
        Assert.Null(slow.Descriptions);

        var hit = reads.Read();
        Assert.Same(refreshedKinds, hit.Kinds);
        Assert.Same(refreshedDescriptions, hit.Descriptions);
        Assert.Equal((2, 1), (reads.KindReads, reads.DescriptionReads));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdapterMetadataReadInterruptedByClearIsReturnedButNotCached(bool forceRefresh)
    {
        var reads = new AdapterReads();
        var interrupted = reads.Read(forceRefresh: forceRefresh, duringKinds: reads.Clear);
        Assert.Equal(1, interrupted.Kinds["nic"].Kind);
        Assert.Equal("Adapter 1", interrupted.Descriptions["nic"]);

        var fresh = reads.Read();
        Assert.Equal(2, fresh.Kinds["nic"].Kind);
        Assert.Equal("Adapter 2", fresh.Descriptions["nic"]);
        Assert.Equal((2, 2), (reads.KindReads, reads.DescriptionReads));
    }

    [Fact]
    public void AdapterKindsOnlyReadsNeitherFetchNorDiscardDescriptions()
    {
        var reads = new AdapterReads();
        var internet = reads.Read(kindsOnly: true);
        Assert.Null(internet.Descriptions);
        Assert.Equal((1, 0), (reads.KindReads, reads.DescriptionReads));
        var sources = reads.Read();
        Assert.Same(internet.Kinds, sources.Kinds);
        Assert.Equal("Adapter 1", sources.Descriptions["nic"]);

        Assert.Null(reads.Read(kindsOnly: true).Descriptions);
        var updated = reads.Read(forceRefresh: true, kindsOnly: true);
        Assert.Null(updated.Descriptions);
        var next = reads.Read();
        Assert.Same(updated.Kinds, next.Kinds);
        Assert.Same(sources.Descriptions, next.Descriptions);
        Assert.Equal((2, 1), (reads.KindReads, reads.DescriptionReads));
    }

    // --- 11. Adversarial regression tests for log export, redaction, bundle, and cache reuse ---

    [Fact]
    public void ExportEventsHandlesBomsLineEndingsCalendarValidationUnicodeAndBoundaries()
    {
        const string nonAsciiName = "Wi\u2011Fi \u00E9";
        var checks = new[]
        {
            new Check { Name = "X", Verdict = Verdict.Fail, Text = "Problem." },
            new Check { Name = nonAsciiName, Verdict = Verdict.Warn, Text = "Warn." }
        };

        string validLines = string.Concat(
            "2024-02-29 23:59:59  Status: On\r\n",
            "2026-01-01 00:00:00  Status: Off\n",
            "2026-01-01 00:00:01  Started One Click Hotspot version 1.3.7-\u00E9\r",
            "2026-01-01 00:00:02  Fix for " + nonAsciiName + ": done.\n",
            "2026-01-01 00:00:03  Fix for " + nonAsciiName + ": see the window for details.\r\n",
            "2026-01-01 00:00:04  Diagnose: Problem: " + nonAsciiName + "; Warning: " + nonAsciiName + ".\n",
            "2026-01-01 00:00:05  Diagnose: Problem: X.\n");

        string invalidLines = string.Concat(
            "2023-02-29 12:00:00  Status: On\n",
            "2026-04-31 12:00:00  Status: On\n",
            "2026-13-01 12:00:00  Status: On\n",
            "2026-01-01 24:00:00  Status: On\n",
            "0000-01-01 00:00:00  Status: On\n",
            "\u0662\u0660\u0662\u0666-01-01 00:00:00  Status: On\n",
            "2026-01-01 0\u0660:00:00  Status: On\n",
            "2026-01-01 00:00:00  Diagnose: .\n",
            "2026-01-01 00:00:00  Diagnose: Problem: X; .\n",
            "2026-01-01 00:00:00  Diagnose: Problem: X;.\n",
            "2026-01-01 00:00:00  Status: On"); // incomplete trailing line without \n

        string expected = string.Join(Environment.NewLine,
            "2024-02-29 23:59:59  Status: On",
            "2026-01-01 00:00:00  Status: Off",
            "2026-01-01 00:00:01  Application started.",
            "2026-01-01 00:00:02  Fix for " + nonAsciiName + ": done.",
            "2026-01-01 00:00:03  Fix for " + nonAsciiName + ": see the window for details.",
            "2026-01-01 00:00:04  Diagnose: Problem: " + nonAsciiName + "; Warning: " + nonAsciiName + ".",
            "2026-01-01 00:00:05  Diagnose: Problem: X.") + Environment.NewLine;

        string payload = validLines + invalidLines;
        var encodings = new Encoding[]
        {
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            new UTF32Encoding(bigEndian: true, byteOrderMark: true)
        };
        foreach (var encoding in encodings)
        {
            byte[] preamble = encoding.GetPreamble();
            byte[] body = encoding.GetBytes(payload);
            byte[] bytes = new byte[preamble.Length + body.Length];
            Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
            Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
            Assert.Equal(expected, Support.ExportEvents(bytes, checks));
        }

        // Multi-byte UTF-8 line length checks are in UTF-16 code units (<= 2048 accepted, 2049 rejected).
        // "2026-01-01 00:00:00  " (21) + "Fix for " (8) + name + ": done." (7) = 36 + name.Length.
        string exactName = new string('\u00E9', 2012);
        string overName = new string('\u00E9', 2013);
        string surrogateName = new string('\u00E9', 2010) + "\U0001F4F6"; // +2 UTF-16 code units = 2012
        var boundaryChecks = new[]
        {
            new Check { Name = exactName, Verdict = Verdict.Pass, Text = "OK." },
            new Check { Name = overName, Verdict = Verdict.Pass, Text = "OK." },
            new Check { Name = surrogateName, Verdict = Verdict.Pass, Text = "OK." }
        };
        string boundaryLog =
            "2026-01-01 00:00:00  Fix for " + exactName + ": done.\n" +
            "2026-01-01 00:00:01  Fix for " + overName + ": done.\n" +
            "2026-01-01 00:00:02  Fix for " + surrogateName + ": done.\n";
        string boundaryExport = Support.ExportEvents(Encoding.UTF8.GetBytes(boundaryLog), boundaryChecks);
        Assert.Contains("Fix for " + exactName + ": done.", boundaryExport);
        Assert.DoesNotContain(overName, boundaryExport);
        Assert.Contains("Fix for " + surrogateName + ": done.", boundaryExport);
    }

    [Fact]
    public void ExportEventsAllocatesUnderBoundForHalfMegabyteLog()
    {
        var checks = new[] { new Check { Name = "Wi-Fi", Verdict = Verdict.Fail, Text = "Fail." } };
        var sample = string.Concat(
            "2026-01-01 12:00:00  Started One Click Hotspot version 1.3.7\r\n",
            "2026-01-01 12:00:01  Status: On\r\n",
            "2026-01-01 12:00:02  Diagnose: Problem: Wi-Fi.\r\n",
            "2026-01-01 12:00:03  Unrecognized raw line with secret SSID and passphrase\r\n");
        var builder = new StringBuilder(520 * 1024);
        while (builder.Length < 512 * 1024)
        {
            builder.Append(sample);
        }
        byte[] log = Encoding.UTF8.GetBytes(builder.ToString());
        Assert.True(log.Length >= 512 * 1024);

        // Warm up static helpers and hash sets before measuring allocations.
        string warm = Support.ExportEvents(Encoding.UTF8.GetBytes(sample), checks);
        Assert.NotEmpty(warm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        string exported = Support.ExportEvents(log, checks);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("Application started.", exported);
        Assert.Contains("Status: On", exported);
        Assert.Contains("Diagnose: Problem: Wi-Fi.", exported);
        Assert.DoesNotContain("Unrecognized raw line", exported);
        Assert.InRange(allocated, 1L, 2_500_000L);
    }

    [Fact]
    public void RedactDeduplicatesNamesHandlesOverlapsAndResistsRegexCacheEviction()
    {
        // Duplicate "network" must not double-redact into "[[network name] name]".
        Assert.Equal("Joined [network name] today.",
            Support.Redact("Joined network today.", new[] { "network", "network", "AbsentNet" }, null));

        // Substring overlap: longest matches first without leaving suffixes or breaking whole words.
        Assert.Equal("[network name] [network name] MyCorpGuest CorpCorp",
            Support.Redact("CorpGuest Corp MyCorpGuest CorpCorp", new[] { "Corp", "CorpGuest" }, null));

        // Punctuation-edged names and absent names.
        Assert.Equal("at [network name]x and [network name].",
            Support.Redact("at (Lab)!x and !Edge!.", new[] { "(Lab)!", "!Edge!", "MissingName" }, null));

        // Unicode digits in IPv4 are masked just like ASCII octets (1-2 digit Unicode octets
        // and trailing Unicode digits after ASCII 1/2).
        Assert.Equal("addr [IPv4 address] and [IPv4 address]",
            Support.Redact("addr \u0661\u0660.\u0662\u0660.\u0663\u0660.\u0664\u0660 and 1\u0669\u0662.1\u0666\u0668.\u0661.\u0661",
                Array.Empty<string>(), null));

        // More than 25 distinct matched network names must not evict static MAC/IPv4/IPv6 regexes.
        var manyNames = Enumerable.Range(1, 30).Select(i => "GuestNet" + i).ToArray();
        string text = string.Join(" ", manyNames) +
            " mac=aa:bb:cc:dd:ee:ff ip4=192.168.137.42 ip6=fe80::1234:5678%5 time=12:34:56 version 1.3.7.0";
        string redacted = Support.Redact(text, manyNames, null);
        foreach (string name in manyNames)
        {
            Assert.DoesNotContain(name, redacted);
        }
        Assert.Contains("[MAC address]", redacted);
        Assert.Contains("[IPv4 address]", redacted);
        Assert.Contains("[IPv6 address]", redacted);
        Assert.Contains("12:34:56", redacted);
        Assert.Contains("version 1.3.7.0", redacted);
        Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", redacted);
        Assert.DoesNotContain("192.168.137.42", redacted);
        Assert.DoesNotContain("fe80::1234:5678%5", redacted);
    }

    [Fact]
    public void WriteBundleMatchesThirdPartyNoticesByteForByteAndRedactsAllTextEntries()
    {
        string dir = TempDir();
        try
        {
            var os = SyntheticWindows(dir);
            os.SourceList.Add(new SourceInfo
            {
                Id = "{wifi-src}",
                Name = "SourceCafe",
                Description = "Wi-Fi",
                IanaType = 71,
                Hardware = true,
                Internet = true
            });
            File.WriteAllText(Path.Combine(dir, Support.OldLogName),
                "2026-01-01 08:00:00  Status: On\r\n" +
                "2026-01-01 08:00:01  Old raw " + os.Ap.Passphrase + " SourceCafe\r\n");
            File.WriteAllText(Path.Combine(dir, Support.LogName),
                "2026-01-01 09:00:00  Diagnose: Problem: " + os.Ap.Ssid + ".\r\n" +
                "2026-01-01 09:00:01  Status: Off\r\n");

            var checks = new[]
            {
                new Check
                {
                    Name = os.Ap.Ssid,
                    Verdict = Verdict.Fail,
                    Text = "Seen " + os.Ap.Ssid + " pass " + os.Ap.Passphrase +
                        " via SourceCafe at 192.168.137.55 aa:bb:cc:dd:ee:ff fe80::1%2."
                }
            };
            string zipPath = Path.Combine(dir, "bundle.zip");
            Support.WriteBundle(zipPath, os, checks, new[] { "SeenGuest", "SeenGuest" });

            byte[] expectedNotices = File.ReadAllBytes(
                Path.Combine(ReleaseMetadataTests.RepositoryRoot(), "docs", "THIRD-PARTY-NOTICES.txt"));
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var notices = zip.GetEntry("THIRD-PARTY-NOTICES.txt");
                Assert.NotNull(notices);
                using (var raw = new MemoryStream())
                using (var stream = notices.Open())
                {
                    stream.CopyTo(raw);
                    Assert.Equal(expectedNotices, raw.ToArray());
                }

                foreach (string name in new[] { "about.txt", "diagnostics.txt", Support.OldLogName, Support.LogName })
                {
                    var entry = zip.GetEntry(name);
                    Assert.NotNull(entry);
                    using (var reader = new StreamReader(entry.Open()))
                    {
                        string content = reader.ReadToEnd();
                        Assert.DoesNotContain(os.Ap.Ssid, content);
                        Assert.DoesNotContain(os.Ap.Passphrase, content);
                        Assert.DoesNotContain("SourceCafe", content);
                        Assert.DoesNotContain("192.168.137.55", content);
                        Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", content);
                        Assert.DoesNotContain("fe80::1%2", content);
                    }
                }
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AdapterMetadataCacheReusesWarmKindsForInterfacesAndRefreshesAfterClearOrEpoch()
    {
        var reads = new AdapterReads();
        // Interfaces path: kindsOnly = true (readDescriptions == null).
        var first = reads.Read(kindsOnly: true);
        Assert.Null(first.Descriptions);
        Assert.Equal((1, 0), (reads.KindReads, reads.DescriptionReads));

        // Second Interfaces call on the same epoch reuses cached Kinds without calling readKinds again.
        var second = reads.Read(kindsOnly: true);
        Assert.Same(first.Kinds, second.Kinds);
        Assert.Null(second.Descriptions);
        Assert.Equal((1, 0), (reads.KindReads, reads.DescriptionReads));

        // Sources path populates Descriptions while still reusing the warm Kinds entry.
        var sources = reads.Read(kindsOnly: false);
        Assert.Same(first.Kinds, sources.Kinds);
        Assert.Equal((1, 1), (reads.KindReads, reads.DescriptionReads));

        // Clear() invalidates cached Kinds and forces a refresh on next Interfaces call.
        reads.Clear();
        var afterClear = reads.Read(kindsOnly: true);
        Assert.NotSame(first.Kinds, afterClear.Kinds);
        Assert.Equal((2, 1), (reads.KindReads, reads.DescriptionReads));

        // Epoch increment also invalidates cached Kinds and forces a refresh.
        reads.Epoch++;
        var afterEpoch = reads.Read(kindsOnly: true);
        Assert.NotSame(afterClear.Kinds, afterEpoch.Kinds);
        Assert.Equal((3, 1), (reads.KindReads, reads.DescriptionReads));

        // Verify WindowsPlatform wires AdapterMetadataCache for Interfaces without mutating live OS.
        var os = new WindowsPlatform();
        var cache = Field<AdapterMetadataCache>(os, "adapterCache");
        var epochMethod = typeof(WindowsPlatform).GetMethod("Epoch",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var forgetMethod = typeof(WindowsPlatform).GetMethod("Forget",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var kindsField = typeof(AdapterMetadataCache).GetField("kinds",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var descriptionsField = typeof(AdapterMetadataCache).GetField("descriptions",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(epochMethod);
        Assert.NotNull(forgetMethod);
        Assert.NotNull(kindsField);
        Assert.NotNull(descriptionsField);

        var initialList = os.Interfaces("192.168.137.1");
        Assert.NotNull(initialList);
        long epochBefore = (long)epochMethod.Invoke(os, null);
        object cachedKinds = kindsField.GetValue(cache);
        Assert.Null(descriptionsField.GetValue(cache));

        var secondList = os.Interfaces("192.168.137.1");
        Assert.NotNull(secondList);
        long epochAfter = (long)epochMethod.Invoke(os, null);
        if (epochAfter == epochBefore && cachedKinds != null)
        {
            Assert.Same(cachedKinds, kindsField.GetValue(cache));
        }

        forgetMethod.Invoke(os, null);
        Assert.Equal(epochAfter + 1, (long)epochMethod.Invoke(os, null));
        Assert.Null(kindsField.GetValue(cache));
    }
}
