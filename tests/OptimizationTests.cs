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

[Collection("WinForms")]
public class OptimizationTests
{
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

    static void Pump(Task task)
    {
        while (!task.IsCompleted)
        {
            Application.DoEvents();
        }
        task.GetAwaiter().GetResult();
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
}
