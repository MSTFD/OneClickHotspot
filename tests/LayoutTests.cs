using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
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

// WinForms visual styles and the app theme are shared across UI threads.
[CollectionDefinition("WinForms", DisableParallelization = true)]
public class WinFormsCollection
{
    internal static void Pump(Task task)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (watch.ElapsedMilliseconds > 25000) { throw new TimeoutException("UI task stalled."); }
            Application.DoEvents();
            if (!task.IsCompleted) { Thread.Sleep(1); }
        }
        task.GetAwaiter().GetResult();
    }
}

// Exercise real WinForms measurement and rendering, without opening windows or
// changing the PC's display settings. Scaling here simulates startup DPI sizing.
[Collection("WinForms")]
public class LayoutTests
{
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, -1)]
    [InlineData(false, 1)]
    public void TitleBarFallsBackOnlyWhenTheModernAttributeFails(bool dark, int result)
    {
        var attributes = new List<int>();
        var handle = new IntPtr(42);
        Theme.ApplyTitleBarDarkMode(handle, dark, (window, attribute, value) =>
        {
            Assert.Equal(handle, window);
            Assert.Equal(dark ? 1 : 0, value);
            attributes.Add(attribute);
            return result;
        });
        Assert.Equal(result == 0 ? new[] { 20 } : new[] { 20, 19 }, attributes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CredentialsCanBeEditedAndSavedWithoutBandSupport(bool nullList)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Band = os.Ap.Security = null;
            os.Ap.Bands = nullList ? null : Array.Empty<string>();
            os.Ap.Securities = Array.Empty<string>();
            using var form = new HotspotForm(os, new FakeClock(), false);
            Pump(Run(form, "ReadNetwork"));
            var band = Field<ComboBox>(form, "band");
            var save = Field<Button>(form, "save");
            Assert.False(band.Enabled);
            Assert.Empty(band.Items);
            Assert.False(save.Enabled);
            Assert.Empty(Field<Control>(form, "posture").Text);
            Field<TextBox>(form, "ssid").Text = "New network";
            Assert.True(save.Enabled);
            Pump(Run(form, "SaveSettings"));
            Assert.Equal("New network", os.Ap.Ssid);
            Assert.False(save.Enabled);
            Field<TextBox>(form, "password").Text = "new password";
            Assert.True(save.Enabled);
            Pump(Run(form, "SaveSettings"));
            Assert.Equal("new password", os.Ap.Passphrase);
            Assert.Null(os.Ap.Band);
            Assert.False(band.Enabled);
            Assert.False(save.Enabled);
        });
    }

    static IEnumerable<Control> All(Control parent)
    {
        yield return parent;
        foreach (Control child in parent.Controls)
        {
            foreach (var item in All(child))
            {
                yield return item;
            }
        }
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Layout check timed out.");
        if (error != null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    static void Scale(Form form, float scale)
    {
        var fonts = All(form).Where(c => c.Parent == null || !c.Font.Equals(c.Parent.Font))
            .Select(c => new { Control = c, Font = c.Font }).ToArray();
        form.AutoScaleMode = AutoScaleMode.None;
        form.Scale(new SizeF(scale, scale));
        foreach (var entry in fonts)
        {
            entry.Control.Font = new Font(entry.Font.FontFamily, entry.Font.Size * scale,
                entry.Font.Style);
        }
    }

    // The control's own Visible setting; the property also says no in an unshown window.
    static bool Listed(Control control) => (bool)typeof(Control).GetMethod("GetState",
        BindingFlags.NonPublic | BindingFlags.Instance).Invoke(control, new object[] { 2 });

    static void Verify(Form form, string name)
    {
        form.PerformLayout();
        // Hidden parent windows do not print their children. Paint each control into
        // the client-area image at its actual layout bounds, clipping at scroll panes.
        foreach (var control in All(form))
        {
            var handle = control.Handle;
        }
        Theme.Apply(form);
        // Let deferred native list column sizing finish before capturing the result.
        Application.DoEvents();
        using (var bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height))
        {
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(form.BackColor);
                PaintChildren(form, graphics, Point.Empty);
            }
            string folder = Environment.GetEnvironmentVariable("ONECLICK_LAYOUT_ARTIFACTS");
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
                bitmap.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
            }
        }
        Assert.False(form.HorizontalScroll.Visible, "The window requires horizontal scrolling.");
        foreach (var parent in All(form))
        {
            var children = parent.Controls.Cast<Control>().Where(Listed).ToArray();
            for (int i = 0; i < children.Length; i++)
            {
                for (int j = i + 1; j < children.Length; j++)
                {
                    Assert.False(children[i].Bounds.IntersectsWith(children[j].Bounds),
                        "Overlapping " + children[i].GetType().Name + children[i].Bounds +
                        " / " + children[j].GetType().Name + children[j].Bounds +
                        " in " + parent.GetType().Name);
                }
            }
        }
        foreach (var label in All(form).OfType<Label>().Where(c => c.Text.Length > 0))
        {
            var needed = label.GetPreferredSize(new Size(label.Width, 0));
            Assert.True(label.Height >= needed.Height,
                "Clipped label: " + label.Text + " (" + label.Size + ", needs " + needed + ")");
        }
    }

    static void PaintChildren(Control parent, Graphics graphics, Point origin)
    {
        foreach (Control control in parent.Controls.Cast<Control>().Where(Listed))
        {
            var position = new Point(origin.X + control.Left, origin.Y + control.Top);
            var bounds = new Rectangle(position, control.Size);
            var state = graphics.Save();
            graphics.IntersectClip(bounds);
            if (control.Controls.Count > 0)
            {
                if (control is Card || control is EditFrame || control is ResultList)
                {
                    // Include the parent's own painted borders and row backgrounds.
                    using (var image = new Bitmap(control.Width, control.Height))
                    {
                        control.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                        graphics.DrawImageUnscaled(image, position);
                    }
                }
                else using (var brush = new SolidBrush(control.BackColor))
                {
                    graphics.FillRectangle(brush, bounds);
                }
                PaintChildren(control, graphics, position);
            }
            else if (control.Width > 0 && control.Height > 0)
            {
                using (var image = new Bitmap(control.Width, control.Height))
                {
                    control.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                    graphics.DrawImageUnscaled(image, position);
                }
            }
            graphics.Restore(state);
        }
    }

    static T Field<T>(object instance, string name) => (T)instance.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(instance);

    static object Call(object instance, string name) => instance.GetType()
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(instance, null);

    // Lets continuations posted to this thread run, as the message loop would.
    static void SetTheme(bool dark, bool highContrast)
    {
        typeof(Theme).GetProperty("Dark").SetValue(null, dark);
        typeof(Theme).GetProperty("HighContrast").SetValue(null, highContrast);
        typeof(Theme).GetProperty("Accent").SetValue(null, Color.FromArgb(0, 95, 184));
    }

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, int[] l);

    static ClientInfo Device(int n) => new ClientInfo
    {
        Name = "Phone " + n, Address = "192.168.137." + (20 + n), Mac = "02:00:00:00:00:2" + n
    };

    // NotifyIcon.ShowBalloonTip doesn't retain its arguments. Intercept just that call
    // in-process on .NET Framework, leaving the real (hidden) icon and menu in use.
    sealed class BalloonRecorder : RealProxy
    {
        readonly NotifyIcon icon;
        public readonly List<string> Messages = new List<string>();

        public BalloonRecorder(HotspotForm form) : base(typeof(NotifyIcon))
        {
            icon = Field<NotifyIcon>(form, "tray");
            Assert.False(icon.Visible);
            Set(form, "tray", GetTransparentProxy());
            form.AcceptsNotifications = () => true;
        }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            object result = null;
            if (call.MethodName == nameof(NotifyIcon.ShowBalloonTip))
            {
                Assert.Equal("One Click Hotspot", call.Args[1]);
                Messages.Add((string)call.Args[2]);
            }
            else { result = call.MethodBase.Invoke(icon, call.Args); }
            return new ReturnMessage(result, null, 0, call.LogicalCallContext, call);
        }
    }

    static FakeClipboard UseFakeClipboard(HotspotForm form)
    {
        var clipboard = new FakeClipboard();
        Set(form, "clipboard", new PrivateClipboard(clipboard));
        return clipboard;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenerateMasksBeforeReplacingThePasswordAndLeavesWpa3Unchanged(bool revealed)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Security = "Wpa3";
            os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
            os.Ap.Band = "FiveGigahertz";
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump(Run(form, "ReadNetwork"));
                var password = Field<SecretTextBox>(form, "password");
                var generate = Field<Button>(form, "generate");
                var qr = Field<PictureBox>(form, "qr");
                Assert.True(generate.Enabled);
                Assert.Equal("&Generate", generate.Text);
                if (revealed) { Raise(Field<Button>(form, "reveal"), "OnClick", EventArgs.Empty); }
                Assert.Equal(!revealed, password.UseSystemPasswordChar);
                Call(form, "ToggleQr");
                Assert.NotNull(qr.Image);
                bool exposed = false;
                password.TextChanged += (s, e) => exposed |= !password.UseSystemPasswordChar;
                Raise(generate, "OnClick", EventArgs.Empty);
                Assert.Matches(@"^[abcdefghjkmnpqrstuvwxyz23456789]{4}(-[abcdefghjkmnpqrstuvwxyz23456789]{4}){3}$",
                    password.Text);
                Assert.Null(HotspotController.NetworkProblem(os.Ap.Ssid, password.Text));
                Assert.Null(qr.Image);
                Assert.True(Field<Button>(form, "save").Enabled);
                Assert.Equal("Wpa3", ((Choice)Field<ComboBox>(form, "security").SelectedItem).Id);
                Assert.Equal("FiveGigahertz", ((Choice)Field<ComboBox>(form, "band").SelectedItem).Id);
                Assert.Equal("password123", os.Ap.Passphrase);
                Assert.Empty(os.Calls);
                Assert.True(password.UseSystemPasswordChar);
                Assert.False(exposed);
            }
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void SavingARotatedPasswordRequiresConsentAndClearsTheOldCopyOnlyOnSuccess(int count)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.TetherNow.Clients = count;
            os.ClientList.AddRange(Enumerable.Range(1, count).Select(Device));
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var clipboard = UseFakeClipboard(form);
                var hotspot = Field<HotspotController>(form, "hotspot");
                Pump(hotspot.TurnOn());
                Pump(hotspot.Poll());
                Pump(Run(form, "ReadNetwork"));
                Assert.Equal(count, hotspot.DeviceCount);
                Call(form, "CopyPassword");
                uint original = Field<uint>(form, "copied");
                Assert.NotEqual(0u, original);
                Raise(Field<Button>(form, "generate"), "OnClick", EventArgs.Empty);
                string next = Field<TextBox>(form, "password").Text;
                var prompts = new List<string>();
                hotspot.Ask = prompt =>
                {
                    prompts.Add(prompt);
                    return Task.FromResult(prompts.Count == 2);
                };
                Pump(Run(form, "SaveSettings"));
                Assert.Contains(count + (count == 1 ? " connected device will disconnect" :
                    " connected devices will disconnect"), Assert.Single(prompts));
                Assert.DoesNotContain(next, prompts[0]);
                Assert.Equal(new[] { "start {eth}" }, os.Calls);
                Assert.Equal(TetherState.On, os.TetherNow.State);
                Assert.Equal("password123", os.Ap.Passphrase);
                Assert.Equal(next, Field<TextBox>(form, "password").Text);
                Assert.Equal(original, Field<uint>(form, "copied"));
                Assert.Equal(os.Ap.Passphrase, clipboard.Text);
                Pump(Run(form, "SaveSettings"));
                Assert.Equal(2, prompts.Count);
                Assert.Equal(prompts[0], prompts[1]);
                Assert.Equal(new[] { "start {eth}", "stop", "write-ap MyHotspot Auto Wpa2",
                    "start {eth}" }, os.Calls);
                Assert.Equal(TetherState.On, os.TetherNow.State);
                Assert.Equal(next, os.Ap.Passphrase);
                Assert.Equal(next, Field<AccessPoint>(form, "saved").Passphrase);
                Assert.False(Field<Button>(form, "save").Enabled);
                Assert.Null(clipboard.Text);
                Assert.Equal(0u, Field<uint>(form, "copied"));
                Assert.False(Field<System.Windows.Forms.Timer>(form, "clipboardTimer").Enabled);
            }
        });
    }

    [Fact]
    public void VerifiedPasswordChangeClearsTheOldCopyEvenIfRestartFails()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var clipboard = UseFakeClipboard(form);
                var hotspot = Field<HotspotController>(form, "hotspot");
                Pump(hotspot.TurnOn());
                Pump(Run(form, "ReadNetwork"));
                Call(form, "CopyPassword");
                Assert.Equal(os.Ap.Passphrase, clipboard.Text);
                Field<TextBox>(form, "password").Text = "updated-password";
                os.StartStatus = "RadioRestriction";
                Pump(Run(form, "SaveSettings"));
                Assert.Equal("updated-password", os.Ap.Passphrase);
                Assert.Equal(HotspotStatus.Error, hotspot.Status);
                Assert.Null(clipboard.Text);
                Assert.Equal(0u, Field<uint>(form, "copied"));
            }
        });
    }

    [Fact]
    public void SuspendCancelsTrayCopyStillWaitingForWindows()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { ReadGate = new TaskCompletionSource<bool>() };
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var clipboard = UseFakeClipboard(form);
                clipboard.CopyElsewhere("unrelated");
                var copy = Run(form, "CopyPasswordFromTray");
                Assert.False(copy.IsCompleted);
                Call(form, "PowerSuspending");
                Call(form, "PowerResumed");
                os.ReadGate.SetResult(true);
                Pump(copy);
                Assert.Equal("unrelated", clipboard.Text);
                Assert.Equal(0u, Field<uint>(form, "copied"));
            }
        });
    }

    [Fact]
    public void ThePasswordEditHandlesCopyAndCutWithoutDispatchingToTheNativeEdit()
    {
        OnUiThread(() =>
        {
            using (var box = new SecretTextBox { Text = "private text" })
            {
                box.SelectAll();
                var windows = new FakeClipboard();
                var clipboard = new PrivateClipboard(windows);
                int copies = 0;
                box.OnCopy = () =>
                {
                    copies++;
                    clipboard.Copy(IntPtr.Zero, box.Text, secret: true);
                };
                void Send(int id)
                {
                    // No target HWND, even if a regression were to forward the message.
                    // DefWndProc would replace the sentinel result on a native dispatch.
                    var message = Message.Create(IntPtr.Zero, id, IntPtr.Zero, IntPtr.Zero);
                    message.Result = (IntPtr)123;
                    var args = new object[] { message };
                    Members.Call(box, "WndProc", args);
                    Assert.Equal((IntPtr)123, ((Message)args[0]).Result);
                }
                Send(0x0301);
                Assert.Equal(1, copies);
                Assert.Equal("private text", windows.Text);
                ClipboardTests.AssertSecretFormats(windows);
                windows.CopyElsewhere("unrelated");
                uint before = windows.Sequence;
                Send(0x0300);
                Assert.Equal("private text", box.Text);
                Assert.Equal("unrelated", windows.Text);
                Assert.Equal(before, windows.Sequence);
                Assert.Equal(1, copies);
            }
        });
    }

    [Fact]
    public void SuspendHidesBothSecretsAndClearsThePrivateClipboard()
    {
        OnUiThread(() =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                var clipboard = UseFakeClipboard(form);
                Pump(Run(form, "ReadNetwork"));
                var password = Field<SecretTextBox>(form, "password");
                Members.Call(form, "SetPasswordVisible", true);
                Call(form, "ToggleQr");
                password.OnCopy();
                Assert.False(password.UseSystemPasswordChar);
                Assert.NotNull(Field<PictureBox>(form, "qr").Image);
                Assert.Equal(password.Text, clipboard.Text);
                Assert.Equal(clipboard.Sequence, Field<uint>(form, "copied"));
                Call(form, "PowerSuspending");
                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(Field<PictureBox>(form, "qr").Image);
                Assert.Null(clipboard.Text);
                Assert.Empty(clipboard.Formats);
                Assert.Equal(0u, Field<uint>(form, "copied"));
                Assert.False(Field<System.Windows.Forms.Timer>(form, "secretTimer").Enabled);
                Assert.False(Field<System.Windows.Forms.Timer>(form, "clipboardTimer").Enabled);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedNetworkRefreshHidesSecretsAndPreservesOnlyUnsavedEdits(bool editing)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump(Run(form, "ReadNetwork"));
                var password = Field<TextBox>(form, "password");
                if (editing) { password.Text = "unsaved-password"; }
                Members.Call(form, "SetPasswordVisible", true);
                Call(form, "ToggleQr");
                Assert.NotNull(Field<PictureBox>(form, "qr").Image);
                os.ReadError = new TimeoutException();
                Pump(Run(form, "ReadNetwork"));
                Assert.True(password.UseSystemPasswordChar);
                Assert.Null(Field<PictureBox>(form, "qr").Image);
                Assert.Equal(editing, (bool)Call(form, "NetworkEdited"));
                Assert.Equal(editing, Field<Button>(form, "save").Enabled);
                if (!editing)
                {
                    Assert.Null(Field<AccessPoint>(form, "saved"));
                    Assert.False(Field<Button>(form, "qrToggle").Enabled);
                    Assert.False(Field<Button>(form, "copyPassword").Enabled);
                    Assert.False(password.Enabled);
                    Assert.Empty(password.Text);
                }
                else { Assert.Equal("unsaved-password", password.Text); }
                os.ReadError = null;
                os.Ap.Passphrase = "updated-password";
                Pump(Run(form, "ReadNetwork"));
                Assert.True(Field<Button>(form, "qrToggle").Enabled);
                Assert.True(Field<Button>(form, "copyPassword").Enabled);
                Assert.Equal(editing ? "unsaved-password" : os.Ap.Passphrase, password.Text);
            }
        });
    }

    [Fact]
    public void PasswordVisibilityResetsWhenWindowHides()
    {
        OnUiThread(() =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                form.Show();
                Pump(Run(form, "ReadNetwork"));
                var box = Field<TextBox>(form, "password");
                var button = All(form).OfType<Button>().Single(b => b.AccessibleName == "Show password");
                box.Text = "example-only";
                Assert.True(box.UseSystemPasswordChar);
                button.PerformClick();
                Assert.False(box.UseSystemPasswordChar);
                Assert.Equal("Hide", button.Text);
                typeof(Form).GetMethod("OnDeactivate", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[] { EventArgs.Empty });
                Assert.True(box.UseSystemPasswordChar);
                Assert.Equal("Show password", button.AccessibleName);
                button.PerformClick();
                button.PerformClick();
                Assert.True(box.UseSystemPasswordChar);
                button.PerformClick();
                form.Hide();
                Assert.True(box.UseSystemPasswordChar);
                Assert.Equal("Show", button.Text);
                Assert.Equal("example-only", box.Text);
            }
        });
    }

    [Fact]
    public void AnUnchangedPollNeitherLaysOutNorRepaintsTheMainWindow()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.TetherNow.State = TetherState.On;
            os.ClientList.Add(Device(1));
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                foreach (var control in All(form))
                {
                    var handle = control.Handle;
                }
                var hotspot = Field<HotspotController>(form, "hotspot");
                Pump(hotspot.Poll());
                int layouts = 0, paints = 0;
                foreach (var control in All(form))
                {
                    control.Layout += (s, e) => layouts++;
                    control.Invalidated += (s, e) => paints++;
                }
                Pump(hotspot.Poll());
                Assert.Equal(0, layouts);
                Assert.Equal(0, paints);
                // A device joining does change it.
                os.ClientList.Add(Device(2));
                Pump(hotspot.Poll());
                Assert.NotEqual(0, layouts);
                Assert.Equal("Connected devices: 2 of 8", Field<Label>(form, "count").Text);
            }
        });
    }

    [Fact]
    public void AnOlderReadOfTheSavedNetworkLosesToANewerOne()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var gate = os.ReadGate = new TaskCompletionSource<bool>();
                var older = (Task)Call(form, "ReadNetwork");
                os.ReadGate = null;
                os.Ap.Ssid = "Renamed";
                Pump((Task)Call(form, "ReadNetwork"));
                gate.SetResult(true);
                Pump(older);
                Assert.Equal("Renamed", Field<TextBox>(form, "ssid").Text);
            }
        });
    }

    // With one choice, or a setting Windows couldn't read, the user can't refresh them.
    [Fact]
    public void TheConnectionListAndKeepCheckboxFollowWindows()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var ethernet = os.SourceList[0];
            os.SourceList.Clear();
            os.PowerSavingOn = null;
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                // Out of sight, they're read once the window is shown.
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                form.Show();
                var source = Field<ComboBox>(form, "source");
                var keep = Field<CheckBox>(form, "keep");
                Pump((Task)form.GetType().GetMethod("ReadSources", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[0]));
                Call(form, "ReadKeep");
                Assert.False(source.Enabled);
                Assert.False(keep.Enabled);
                // A network comes, which Windows announces.
                os.SourceList.Add(ethernet);
                os.ChangeNetwork();
                typeof(System.Windows.Forms.Timer).GetMethod("OnTick", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(Field<System.Windows.Forms.Timer>(form, "timer"),
                    new object[] { EventArgs.Empty });
                Application.DoEvents();
                Assert.True(source.Enabled);
                // Windows can say again when the window is next activated.
                os.PowerSavingOn = false;
                typeof(Form).GetMethod("OnActivated", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Assert.True(keep.Enabled);
                Assert.True(keep.Checked);
            }
        });
    }

    // Out of sight, a steady hotspot is read every 15 s and its devices are only counted;
    // a network change brings back a tick every 3 s at once. Started in the tray, the
    // saved network is read once the window is shown, which ticks every 3 s again.
    [Fact]
    public void AWindowOutOfSightReadsLess()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Band = "FiveGigahertz";
            os.TetherNow.State = TetherState.On;
            os.TetherNow.Clients = 1;
            os.ClientList.Add(Device(1));
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                var timer = Field<System.Windows.Forms.Timer>(form, "timer");
                Assert.Equal(3000, timer.Interval);
                Pump((Task)form.GetType().GetMethod("Initialize", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[] { false }));
                Assert.True(timer.Enabled);
                Assert.Equal(15000, timer.Interval);
                timer.Stop();
                Action tick = () =>
                {
                    typeof(System.Windows.Forms.Timer).GetMethod("OnTick",
                        BindingFlags.NonPublic | BindingFlags.Instance).Invoke(timer,
                        new object[] { EventArgs.Empty });
                    Application.DoEvents();
                };
                // Each tick reads once; the interval keeps them apart.
                int reads = os.TetherReads;
                tick();
                tick();
                Assert.Equal(reads + 2, os.TetherReads);
                Assert.Equal(15000, timer.Interval);
                // Windows' change, raised on a worker, is queued to the window's thread.
                Task.Run(() => os.ChangeNetwork()).Wait();
                Application.DoEvents();
                Assert.Equal(3000, timer.Interval);
                Assert.False(timer.Enabled);
                // Once the change has been read and has settled, it's slow again.
                tick();
                Assert.Equal(reads + 3, os.TetherReads);
                Assert.Equal(15000, timer.Interval);
                var clients = Field<ListView>(form, "clients");
                Assert.Empty(clients.Items);
                Assert.Equal("Connected devices: 1 of 8", Field<Label>(form, "count").Text);
                Assert.Equal("Hotspot on · 1/8", Field<NotifyIcon>(form, "tray").Text);
                Assert.Equal("", Field<TextBox>(form, "ssid").Text);
                Assert.Null(Field<AccessPoint>(form, "saved"));
                typeof(Form).GetMethod("OnActivated", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Assert.Single(clients.Items);
                Assert.Equal("MyHotspot", Field<TextBox>(form, "ssid").Text);
                Assert.Equal("FiveGigahertz", Field<AccessPoint>(form, "saved").Band);
                Assert.Equal("Hotspot on · 5 GHz WPA2 · 1/8", Field<NotifyIcon>(form, "tray").Text);
                // Hidden, a change in progress, as from the tray, is watched closely.
                Assert.Equal(15000, timer.Interval);
                var hotspot = Field<HotspotController>(form, "hotspot");
                os.StopGate = new TaskCompletionSource<bool>();
                var off = hotspot.TurnOff();
                Assert.Equal(3000, timer.Interval);
                os.StopGate.SetResult(true);
                Pump(off);
                Assert.Equal(15000, timer.Interval);
            }
        });
    }

    [Fact]
    public void TheFieldsFillEvenWhenTheQrCodeCantBeDrawn()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            // Longer than a QR code holds.
            os.Ap.Passphrase = new string('x', 1100);
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump((Task)Call(form, "ReadNetwork"));
                Call(form, "ToggleQr");
                Assert.Null(Field<PictureBox>(form, "qr").Image);
                Assert.Contains("unavailable", Field<Label>(form, "scan").Text);
                var ssid = Field<TextBox>(form, "ssid");
                Assert.Equal("MyHotspot", ssid.Text);
                Assert.True(ssid.Enabled);
            }
        });
    }

    [Fact]
    public void AFailedSaveLeavesTheFieldsUsable()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { SettingsFail = true };
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump((Task)Call(form, "ReadNetwork"));
                Pump((Task)typeof(HotspotForm).GetMethod("ReadSources",
                    BindingFlags.NonPublic | BindingFlags.Instance).Invoke(form,
                    new object[0]));
                var source = Field<ComboBox>(form, "source");
                source.SelectedIndex = 1;
                Assert.Throws<UnauthorizedAccessException>(() =>
                    Pump((Task)Call(form, "SaveSettings")));
                Assert.True(Field<TextBox>(form, "ssid").Enabled);
                Assert.True(source.Enabled);
            }
        });
    }

    [Fact]
    public void TheMainWindowCanBeDisposedTwiceAsExitDoes()
    {
        OnUiThread(() =>
        {
            var form = new HotspotForm(new FakeWindows(), new FakeClock(), false);
            // Closing disposes it, then Main's using block disposes it again.
            form.Dispose();
            form.Dispose();
        });
    }

    [Fact]
    public void TheThemeColorsTheBannerAndToggleAndHighContrastKeepsSystemColors()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var header = Field<TableLayoutPanel>(form, "header");
                var toggle = Field<Button>(form, "toggle");
                var note = Field<Label>(form, "startupNote");
                try
                {
                    SetTheme(true, false);
                    Call(form, "Restyle");
                    Assert.Equal(Color.FromArgb(32, 32, 32), form.BackColor);
                    Assert.Equal(FlatStyle.Flat, toggle.FlatStyle);
                    Assert.Equal(Theme.Accent, toggle.BackColor);
                    Assert.Equal(Color.Black, toggle.ForeColor);
                    Assert.Equal(Theme.Secondary, note.ForeColor);
                    Assert.Equal(Theme.Tint(Verdict.Skipped), header.BackColor);
                    os.TetherNow.State = TetherState.On;
                    Pump(Field<HotspotController>(form, "hotspot").Poll());
                    Assert.Equal(Theme.Tint(Verdict.Pass), header.BackColor);

                    SetTheme(false, false);
                    Call(form, "Restyle");
                    Assert.Equal(SystemColors.Control, form.BackColor);
                    Assert.Equal(Color.White, toggle.ForeColor);
                    Assert.NotEqual(form.BackColor, header.BackColor);

                    SetTheme(false, true);
                    Call(form, "Restyle");
                    Assert.Equal(FlatStyle.System, toggle.FlatStyle);
                    Assert.Equal(SystemColors.Control, header.BackColor);
                    Assert.Equal(SystemColors.ControlText, note.ForeColor);
                }
                finally
                {
                    Theme.Read();
                }
            }
        });
    }

    [Fact]
    public void OptionalWinRtCallsStayOutOfLine()
    {
        foreach (var name in new[] { "ReadBand", "WriteBand", "ReadNoConnectionsTimeout",
            "StartNoConnectionsTimeoutChange" })
        {
            var method = typeof(WindowsPlatform).GetMethod(name,
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(method);
            Assert.True(method.GetMethodImplementationFlags().HasFlag(MethodImplAttributes.NoInlining), name);
        }
    }

    [Fact]
    public void ManifestDeclaresWindows10Compatibility()
    {
        var manifest = XDocument.Load(Path.Combine(ReleaseMetadataTests.RepositoryRoot(),
            "src", "app.manifest"));
        XNamespace ns = "urn:schemas-microsoft-com:compatibility.v1";
        var application = manifest.Root.Element(ns + "compatibility").Element(ns + "application");
        Assert.Contains(application.Elements(ns + "supportedOS"), element =>
            (string)element.Attribute("Id") == "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}");
    }

    [Fact]
    public void ManifestRequestsPerMonitorV2WithLegacyFallback()
    {
        var manifest = XDocument.Load(Path.Combine(ReleaseMetadataTests.RepositoryRoot(),
            "src", "app.manifest"));
        XNamespace assembly = "urn:schemas-microsoft-com:asm.v3";
        XNamespace legacy = "http://schemas.microsoft.com/SMI/2005/WindowsSettings";
        XNamespace modern = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
        var settings = manifest.Root.Element(assembly + "application").Element(assembly + "windowsSettings");
        Assert.Equal("true/pm", settings.Element(legacy + "dpiAware").Value.Trim());
        var modes = settings.Element(modern + "dpiAwareness").Value.Split(',');
        Assert.Equal("PerMonitorV2", modes[0].Trim());
    }

    static Font[] Typefaces(UiLayout.FontSet fonts) =>
        new[] { fonts.Body, fonts.Strong, fonts.Title, fonts.Subtitle, fonts.Caption };

    static void AssertLive(Font font)
    {
        Assert.True(font.Height > 0);
        Assert.False(string.IsNullOrEmpty(font.Name));
    }

    // GDI+ returns InvalidParameter when asked to measure a disposed Font.
    static void AssertReleased(Font font) => Assert.Throws<ArgumentException>(() => font.Height);

    static void MoveToDpi(DpiForm form, int dpi, string step)
    {
        var prior = form.Fonts;
        var bold = form is DiagnoseForm ? Field<Font>(form, "bold") : null;
        form.ApplyDpi(dpi, null);
        Verify(form, step + "-" + dpi);
        Assert.Equal(dpi, form.CurrentDpi);
        Assert.Equal(dpi, form.Fonts.Dpi);
        Assert.Same(form.Fonts.Body, form.Font);
        Assert.Equal(dpi != UiLayout.SystemDpi, form.Fonts.OwnsFonts);
        if (dpi == UiLayout.SystemDpi) { Assert.Same(UiLayout.FontSet.Shared, form.Fonts); }
        else { Assert.NotSame(UiLayout.FontSet.Shared, form.Fonts); }
        Assert.All(Typefaces(form.Fonts), AssertLive);
        Assert.All(All(form), control => AssertLive(control.Font));
        foreach (var heading in All(form).OfType<HeadingLabel>())
        {
            Assert.Equal(UiLayout.ScalePixels(28, dpi), heading.Padding.Left);
        }
        if (prior.Dpi == dpi) { Assert.Same(prior, form.Fonts); }
        else
        {
            if (prior.OwnsFonts) { Assert.All(Typefaces(prior), AssertReleased); }
            if (bold != null) { AssertReleased(bold); }
        }
        Assert.All(Typefaces(UiLayout.FontSet.Shared), AssertLive);
    }

    [Fact]
    public void InterruptedDpiChangeRestoresFontsBeforeDisposal()
    {
        OnUiThread(() =>
        {
            using var form = new HotspotForm(new FakeWindows(), new FakeClock(), false);
            _ = form.Handle;
            int dpi = form.CurrentDpi;
            int target = dpi == 192 || UiLayout.SystemDpi == 192 ? 144 : 192;
            var original = form.Fonts;
            var minimum = form.MinimumSize;
            void FailOnce(object sender, EventArgs args)
            {
                form.FontChanged -= FailOnce;
                throw new InvalidOperationException("Interrupted during font reassignment");
            }
            form.FontChanged += FailOnce;
            Assert.Throws<InvalidOperationException>(() => form.ApplyDpi(target, null));
            Assert.Same(original, form.Fonts);
            Assert.All(All(form), control => AssertLive(control.Font));
            Assert.Same(original.Body, form.Font);
            Assert.Equal(minimum, form.MinimumSize);
            form.ApplyDpi(target, null);
            Assert.All(All(form), control => AssertLive(control.Font));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LayoutResumesEvenWhenADpiListenerFails(bool diagnose)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using DpiForm form = diagnose
                ? new DiagnoseForm(os, new HotspotController(os, new FakeClock()))
                : new HotspotForm(os, new FakeClock(), false);
            _ = form.Handle;
            int dpi = form.CurrentDpi;
            var panels = diagnose ? new[] { form, Field<Control>(form, "list") }
                : new[] { form, Field<Control>(form, "content"), Field<Control>(form, "network") };
            form.Rescaled = value => throw new InvalidOperationException("Simulated listener error");
            Assert.Throws<InvalidOperationException>(() => form.ApplyDpi(dpi == 144 ? 96 : 144, null));
            form.Rescaled = null;
            foreach (var panel in panels)
            {
                bool ran = false;
                panel.Layout += (s, e) => ran = true;
                panel.PerformLayout();
                Assert.True(ran);
            }
            form.ApplyDpi(dpi, null);
            Assert.All(All(form), c => AssertLive(c.Font));
        });
    }

    [Theory]
    [InlineData(144, 192)]
    [InlineData(192, 120)]
    public void HotspotDpiRoundTripShrinksAndRedrawsTheVisibleQr(int first, int second)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                // Create the HWND first so the real monitor's initial DPI is already applied.
                _ = form.Handle;
                // Leave room for both dimensions to grow even on a 1024x768 runner.
                // Both starting dimensions must be below the 200% minimum.
                form.Size = new Size(UiLayout.ScalePixels(500, form.CurrentDpi),
                    UiLayout.ScalePixels(400, form.CurrentDpi));
                Pump(Run(form, "ReadNetwork"));
                Pump(Run(form, "ReadConnections"));
                Call(form, "ToggleQr");
                var qr = Field<PictureBox>(form, "qr");
                var content = Field<TableLayoutPanel>(form, "content");
                Size initial = Size.Empty, large = Size.Empty;
                int originalPixels = 0, index = 0;
                foreach (int dpi in new[] { 96, first, second, 96 })
                {
                    var previous = qr.Image;
                    MoveToDpi(form, dpi, "main-move-" + first + "-" + index++);
                    var requestedMin = new Size(UiLayout.ScalePixels(460, dpi),
                        UiLayout.ScalePixels(380, dpi));
                    Size expectedMin;
                    using (var probe = new Form())
                    {
                        probe.MinimumSize = requestedMin;
                        expectedMin = probe.MinimumSize;
                    }
                    Assert.Equal(expectedMin, form.MinimumSize);
                    Assert.Equal(new Size(0, form.ClientSize.Height), content.MinimumSize);
                    int side = UiLayout.ScalePixels(204, dpi);
                    Assert.Equal(new Size(side, side), qr.ClientSize);
                    Assert.NotNull(qr.Image);
                    Assert.Equal(qr.Image.Width, qr.Image.Height);
                    Assert.InRange(qr.Image.Width, 1, side);
                    if (initial.IsEmpty)
                    {
                        initial = form.Size;
                        originalPixels = qr.Image.Width;
                        continue;
                    }
                    Assert.NotSame(previous, qr.Image);
                    Assert.Throws<ArgumentException>(() => previous.Width);
                    if (dpi > 96) { Assert.True(qr.Image.Width > originalPixels); }
                    if (dpi == 192)
                    {
                        large = form.Size;
                        Assert.True(large.Width > initial.Width && large.Height > initial.Height);
                    }
                    if (dpi == 96)
                    {
                        Assert.Equal(originalPixels, qr.Image.Width);
                        Assert.True(form.Width < large.Width && form.Height < large.Height);
                        // A small desktop can cap the 200% size. Rounding may add one pixel.
                        Assert.InRange(form.Width, form.MinimumSize.Width, initial.Width + 1);
                        Assert.InRange(form.Height, form.MinimumSize.Height, initial.Height + 1);
                    }
                }
            }
        });
    }

    [Fact]
    public void PostureRefreshesWhenOnlyTheAdaptersSecuritySupportChanges()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var label = Field<Label>(form, "posture");
                Pump(Run(form, "ReadNetwork"));
                Assert.DoesNotContain("WPA3 available", label.Text);
                os.Ap.Securities = new[] { "Wpa2", "Wpa3TransitionMode" };
                Pump(Run(form, "ReadNetwork"));
                Assert.EndsWith(" · WPA3 available", label.Text);
                Assert.True(Field<ComboBox>(form, "security").Enabled);
            }
        });
    }

    [Fact]
    public void PostureUsesSavedSecurityAndTheSelectedAutoOffTimeWhileRunning()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var clock = new FakeClock { UtcAhead = new DateTime(2026, 12, 12, 15, 0, 0,
                DateTimeKind.Utc).Ticks / TimeSpan.TicksPerMillisecond };
            os.Ap.Band = "FiveGigahertz";
            os.Ap.Security = "Wpa3";
            os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
            using (var form = new HotspotForm(os, clock, false))
            {
                var label = Field<Label>(form, "posture");
                var box = Field<ComboBox>(form, "autoOff");
                var hotspot = Field<HotspotController>(form, "hotspot");
                Assert.False(Listed(label));
                Assert.Equal(0, box.SelectedIndex);
                Assert.Equal(new[] { "", "30", "60", "120", "240" },
                    box.Items.Cast<Choice>().Select(choice => choice.Id));
                box.SelectedIndex = 2;
                Assert.Equal(60, hotspot.AutoOffMinutes);
                Assert.Equal("60", os.Settings["autoOff"]);
                Assert.False(Listed(label));
                Pump(hotspot.TurnOn());
                string time = "Turns off at " + hotspot.AutoOffAt.Value.ToLocalTime().ToShortTimeString();
                Assert.True(Listed(label));
                Assert.Equal(time, label.Text);
                Pump(Run(form, "ReadNetwork"));
                Assert.Equal("WPA3 · 5 GHz · " + time, label.Text);
                os.Ap.Security = "Wpa2";
                Pump(Run(form, "ReadNetwork"));
                Assert.Equal("WPA2 · 5 GHz · WPA3 available · " + time, label.Text);
                Pump(hotspot.TurnOff());
                Assert.Equal("WPA2 · 5 GHz · WPA3 available", label.Text);
                box.SelectedIndex = 0;
                Assert.Equal(0, hotspot.AutoOffMinutes);
                Assert.Null(os.ReadSetting("autoOff"));
                os.ReadError = new TimeoutException();
                Pump(Run(form, "ReadNetwork"));
                Assert.False(Listed(label));
                Assert.Empty(label.Text);
            }
        });
    }

    static void AssertButtonMetrics(Button button, int dpi, int width, int height)
    {
        int Scale(int pixels) => UiLayout.ScalePixels(pixels, dpi);
        Assert.Equal(new Size(Scale(width), Scale(height)), button.MinimumSize);
        Assert.Equal(new Padding(Scale(10), Scale(1), Scale(10), Scale(1)), button.Padding);
    }

    [Fact]
    public void HotspotOptionsAndAllSevenButtonsFitAcrossSuccessiveDpiChanges()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Band = "FiveGigahertz";
            os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
            os.Settings["autoOff"] = "30";
            os.TetherNow.State = TetherState.On;
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                _ = form.Handle;
                Pump(Run(form, "ReadNetwork"));
                Pump(Run(form, "ReadConnections"));
                Pump(Field<HotspotController>(form, "hotspot").Poll());
                var autoOff = Field<ComboBox>(form, "autoOff");
                Assert.Equal("30 minutes", autoOff.Text);
                int step = 0;
                foreach (int dpi in new[] { 96, 120, 144, 192, 96 })
                {
                    MoveToDpi(form, dpi, "options-" + step++);
                    ButtonsFit(form);
                    foreach (var name in new[] { "generate", "autoOff", "notifyJoin", "posture" })
                    {
                        var control = Field<Control>(form, name);
                        Assert.True(Listed(control), name + " hidden at " + dpi);
                        Assert.True(control.Parent.ClientRectangle.Contains(control.Bounds),
                            name + " outside its panel at " + dpi + ": " + control.Bounds);
                    }
                    Assert.True(autoOff.Height >= autoOff.ItemHeight);
                    foreach (Choice item in autoOff.Items)
                    {
                        var width = TextRenderer.MeasureText(item.Text, autoOff.Font, Size.Empty,
                            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                        Assert.True(width <= autoOff.Width - 2 * autoOff.Font.Height,
                            "Clipped auto-off choice at " + dpi + ": " + item.Text);
                    }
                    AssertButtonMetrics(Field<Button>(form, "toggle"), dpi, 140, 40);
                    AssertButtonMetrics(Field<Button>(form, "diagnose"), dpi, 128, 40);
                    AssertButtonMetrics(Field<Button>(form, "save"), dpi, 150, 32);
                    AssertButtonMetrics(Field<Button>(form, "reveal"), dpi, 72, 32);
                    AssertButtonMetrics(Field<Button>(form, "copyPassword"), dpi, 64, 32);
                    AssertButtonMetrics(Field<Button>(form, "generate"), dpi, 88, 24);
                    AssertButtonMetrics(Field<Button>(form, "qrToggle"), dpi, 148, 32);
                }
            }
        });
    }

    [Fact]
    public void RepairDialogButtonsKeepExactPaddingAndMinimumSizeAcrossDpiChanges()
    {
        OnUiThread(() =>
        {
            using (var owner = WithAdminRepairs())
            using (var dialog = (DpiForm)owner.RepairDialog("Review repairs.", out _))
            {
                _ = dialog.Handle;
                var buttons = All(dialog).OfType<Button>().ToArray();
                Assert.Equal(new[] { "&Apply", "Cancel" }, buttons.Select(b => b.Text));
                int step = 0;
                foreach (int dpi in new[] { 96, 120, 144, 192, 96 })
                {
                    MoveToDpi(dialog, dpi, "repair-buttons-" + step++);
                    ButtonsFit(dialog);
                    Assert.All(buttons, button => AssertButtonMetrics(button, dpi, 112, 32));
                }
            }
        });
    }

    static DiagnoseForm WithAdminRepairs()
    {
        var os = new FakeWindows { PowerSavingOn = true };
        os.Services["icssvc"].StartMode = "disabled";
        return new DiagnoseForm(os, new HotspotController(os, new FakeClock()));
    }

    [Theory]
    [InlineData(144, 192)]
    [InlineData(192, 120)]
    public void DiagnoseDpiRoundTripKeepsResultsAndShieldSpacing(int first, int second)
    {
        OnUiThread(() =>
        {
            using (var form = WithAdminRepairs())
            {
                _ = form.Handle;
                Pump(form.Run(null));
                var list = Field<ResultList>(form, "list");
                var fixAll = Field<RepairButton>(form, "fixAll");
                int index = 0;
                foreach (int dpi in new[] { 96, first, second, 96 })
                {
                    MoveToDpi(form, dpi, "diagnose-move-" + first + "-" + index++);
                    Assert.False(list.HorizontalScroll.Visible);
                    var bold = Field<Font>(form, "bold");
                    Assert.Equal(form.Font.Size, bold.Size);
                    Assert.Contains(list.Controls.OfType<Label>(), label => label.Font == bold);
                    Assert.True(fixAll.ShowShield);
                    var buttonPadding = new Padding(UiLayout.ScalePixels(10, dpi),
                        UiLayout.ScalePixels(1, dpi), UiLayout.ScalePixels(10, dpi),
                        UiLayout.ScalePixels(1, dpi));
                    foreach (var (name, width) in new[] { ("export", 190), ("viewLog", 90),
                        ("fixAll", 100), ("again", 120), ("close", 90) })
                    {
                        var button = Field<Button>(form, name);
                        Assert.Equal(buttonPadding, button.Padding);
                        Assert.Equal(new Size(UiLayout.ScalePixels(width, dpi),
                            UiLayout.ScalePixels(32, dpi)), button.MinimumSize);
                    }
                    var repairs = list.Controls.OfType<RepairButton>().ToArray();
                    Assert.NotEmpty(repairs);
                    foreach (var repair in repairs)
                    {
                        Assert.True(repair.ShowShield);
                        Assert.Equal(new Padding(UiLayout.ScalePixels(26, dpi), 0, 0, 0), repair.Padding);
                    }
                    // Simulating ApplyDpi leaves each native handle on the real monitor.
                    if (Application.RenderWithVisualStyles)
                    {
                        foreach (var button in repairs.Append(fixAll))
                        {
                            var margin = new int[4];
                            SendMessage(button.Handle, 0x1605, IntPtr.Zero, margin);
                            Assert.Equal(UiLayout.ScalePixels(8, UiLayout.WindowDpi(button.Handle)), margin[0]);
                        }
                    }
                }
            }
        });
    }

    [Theory]
    [InlineData(144, 192)]
    [InlineData(192, 120)]
    public void RepairDialogDpiRoundTripKeepsDetailsAndActionsInView(int first, int second)
    {
        OnUiThread(() =>
        {
            using (var owner = WithAdminRepairs())
            using (var dialog = (DpiForm)owner.RepairDialog("Restart the internet sharing driver." +
                Environment.NewLine + "Devices may disconnect briefly.", out var restart))
            {
                _ = dialog.Handle;
                int index = 0;
                foreach (int dpi in new[] { 96, first, second, 96 })
                {
                    MoveToDpi(dialog, dpi, "confirm-move-" + first + "-" + index++);
                    Assert.True(restart.Parent.ClientRectangle.Contains(restart.Bounds));
                    Assert.True(All(dialog).OfType<TextBox>().Single().Height > 0);
                    Assert.Same(dialog.CancelButton, dialog.AcceptButton);
                    ButtonsFit(dialog);
                }
            }
        });
    }

    [Fact]
    public void DisposingAtSecondaryDpiReleasesOnlyWindowOwnedFonts()
    {
        OnUiThread(() =>
        {
            int secondary = UiLayout.SystemDpi == 144 ? 192 : 144;
            using (var main = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            using (var diagnose = WithAdminRepairs())
            using (var dialog = (DpiForm)diagnose.RepairDialog("Review repairs.", out _))
            {
                Pump(diagnose.Run(null));
                foreach (var form in new DpiForm[] { main, dialog, diagnose })
                {
                    _ = form.Handle;
                    MoveToDpi(form, UiLayout.SystemDpi, form.Text + "-system");
                    MoveToDpi(form, secondary, form.Text + "-secondary");
                    var owned = Typefaces(form.Fonts);
                    var bold = form == diagnose ? Field<Font>(diagnose, "bold") : null;
                    form.Dispose();
                    Assert.All(owned, AssertReleased);
                    if (bold != null) { AssertReleased(bold); }
                    Assert.All(Typefaces(UiLayout.FontSet.Shared), AssertLive);
                }
            }
        });
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    [InlineData(1.25f, 768)]
    [InlineData(1.25f, 728)]
    public void MainWindowReflowsWithoutClippingAtEachScale(float scale, int screenHeight = 0)
    {
        OnUiThread(() =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                if (screenHeight > 0) { form.MaximumSize = new Size(1024, screenHeight); }
                Scale(form, scale);
                if (screenHeight > 0) { form.MaximumSize = new Size(1024, screenHeight); }
                Call(form, "Restyle");
                Pump((Task)Call(form, "ReadNetwork"));
                Pump((Task)Call(form, "ReadConnections"));
                Call(form, "ReadStartup");
                Pump(Field<HotspotController>(form, "hotspot").Poll());
                Verify(form, "main-default-" + (int)(scale * 100) +
                    (screenHeight > 0 ? "-" + screenHeight : ""));
                var options = Field<TableLayoutPanel>(form, "options");
                Assert.True(options.Height >= options.GetPreferredSize(new Size(options.Width, 0)).Height);
                Assert.Null(Field<PictureBox>(form, "qr").Image);
                if (screenHeight > 0)
                {
                    Call(form, "ToggleQr");
                    Verify(form, "main-short-qr-" + screenHeight);
                    return;
                }
                if (scale == 1)
                {
                    try
                    {
                        SetTheme(false, false);
                        Call(form, "Restyle");
                        Verify(form, "main-light-100");
                    }
                    finally { Theme.Read(); Call(form, "Restyle"); }
                }
                // Windows shrinks a window taller than the screen, as on 1024x768 CI runners.
                if (form.Height < Screen.FromControl(form).WorkingArea.Height)
                {
                    Assert.False(form.VerticalScroll.Visible,
                        "The window opens with a scroll bar.");
                }
                Call(form, "ToggleQr");
                Assert.NotNull(Field<PictureBox>(form, "qr").Image);
                Field<Label>(form, "status").Text = "Waiting for internet: 120 s";
                Field<Label>(form, "message").Text = "Windows couldn't start the hotspot. " +
                    "Choose Diagnose to check the Wi-Fi adapter, services and internet connection.";
                var network = Field<TableLayoutPanel>(form, "network");
                foreach (int width in new[] { 720, 480, 900 })
                {
                    form.ClientSize = new Size((int)(width * scale), (int)(660 * scale));
                    Verify(form, "main-" + width + "-" + (int)(scale * 100));
                    Assert.Equal(width == 480 ? 1 : 2, network.ColumnCount);
                    var qr = Field<PictureBox>(form, "qr");
                    Assert.True(qr.Image.Width <= qr.ClientSize.Width);
                    Assert.True(qr.Image.Height <= qr.ClientSize.Height);
                    var devices = Field<DeviceList>(form, "clients");
                    // The columns are sized once the list has settled.
                    Application.DoEvents();
                    Assert.Equal(devices.ClientSize.Width,
                        devices.Columns.Cast<ColumnHeader>().Sum(c => c.Width));
                    // Windows draws a combo box taller than its default size.
                    foreach (var name in new[] { "band", "security", "source", "autoOff" })
                    {
                        var box = Field<ComboBox>(form, name);
                        Assert.True(box.Bottom + box.Margin.Bottom <= box.Parent.Height,
                            "No gap under the " + name + " box.");
                    }
                }
                // More devices than fit: the list's scroll bar takes width from the columns.
                var list = Field<DeviceList>(form, "clients");
                int wide = list.ClientSize.Width;
                for (int i = 0; i < 9; i++)
                {
                    list.Items.Add(new ListViewItem(new[] { "Phone", "192.168.137.20", "-" }));
                }
                Assert.True(list.ClientSize.Width < wide, "The device list shows no scroll bar.");
                Application.DoEvents();
                Assert.Equal(list.ClientSize.Width,
                    list.Columns.Cast<ColumnHeader>().Sum(c => c.Width));
                form.ClientSize = new Size((int)(480 * scale), (int)(400 * scale));
                Verify(form, "main-short-" + (int)(scale * 100));
                Assert.True(form.VerticalScroll.Visible, "Short windows must allow scrolling.");
                var diagnose = Field<Button>(form, "diagnose");
                form.ScrollControlIntoView(diagnose);
                var position = form.PointToClient(diagnose.PointToScreen(Point.Empty));
                Assert.True(form.ClientRectangle.Contains(new Rectangle(position, diagnose.Size)),
                    "The Diagnose button cannot be reached by scrolling.");
            }
        });
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void DiagnosticsRewrapsResultsAndKeepsActionsInView(float scale)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { PowerSavingOn = true };
            // A fix that asks for permission, with the UAC shield.
            os.Services["icssvc"].StartMode = "disabled";
            using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
            {
                using (var dialog = form.RepairDialog("Restart the internet sharing driver." +
                    Environment.NewLine + "Devices may disconnect briefly.", out var restart))
                {
                    Scale(dialog, scale);
                    Verify(dialog, "diagnose-confirm-" + (int)(scale * 100));
                    Assert.False(restart.Checked);
                    Assert.Same(dialog.CancelButton, dialog.AcceptButton);
                    // It opens on what will be done; Enter still cancels.
                    var details = All(dialog).OfType<TextBox>().Single();
                    Assert.Same(details, dialog.ActiveControl);
                    Assert.Equal(0, details.SelectionLength);
                    Assert.True(restart.Parent.ClientRectangle.Contains(restart.Bounds));
                    Assert.True(details.Height > 0);
                }
                Scale(form, scale);
                form.Run("The fix didn't work. Windows refused the change; check the " +
                    "explanation below and try again after resolving the problem.").GetAwaiter().GetResult();
                foreach (int width in new[] { 700, 480, 900 })
                {
                    form.ClientSize = new Size((int)(width * scale), (int)(460 * scale));
                    // Windows caps a window at the screen size, as on 1024x768 CI runners.
                    if (form.ClientSize.Width != (int)(width * scale))
                    {
                        continue;
                    }
                    Verify(form, "diagnose-" + width + "-" + (int)(scale * 100));
                    var results = All(form).OfType<ResultList>().Single();
                    Assert.False(results.HorizontalScroll.Visible);
                    Assert.All(results.Controls.OfType<Label>()
                        .Where(c => c.Font.Name.EndsWith("Semibold")),
                        c => Assert.Equal(results.Font.Size, c.Font.Size));
                    var actions = All(form).OfType<FlowLayoutPanel>().Single(c => c != results);
                    var fixAll = Field<Button>(form, "fixAll");
                    Assert.Equal("&Fix all", fixAll.Text);
                    Assert.True(fixAll.Enabled && fixAll.TabStop);
                    Assert.Contains(fixAll, actions.Controls.Cast<Control>());
                    // At 700 the row may wrap with other fonts, as on CI runners.
                    if (width != 700)
                    {
                        Assert.Equal(width == 480, fixAll.Top > actions.Controls[0].Top);
                    }
                    foreach (Control button in actions.Controls)
                    {
                        Assert.True(actions.ClientRectangle.Contains(button.Bounds),
                            "An action button is outside its panel: " + button.Text);
                    }
                    var close = Field<Button>(form, "close");
                    int side = close.Parent.Padding.Right;
                    int right = close.Width +
                        form.PointToClient(close.PointToScreen(Point.Empty)).X;
                    Assert.Equal(form.ClientSize.Width - side, right);
                    // As far from the bottom as from the sides.
                    int bottom = actions.Controls.Cast<Control>().Append(close).Max(c =>
                        form.PointToClient(c.PointToScreen(Point.Empty)).Y + c.Height);
                    Assert.Equal(form.ClientSize.Height - side, bottom);
                    var shield = results.Controls.OfType<RepairButton>().Single();
                    Assert.True(shield.ShowShield);
                    Assert.True(Assert.IsType<RepairButton>(fixAll).ShowShield);
                    // Text margins need visual styles, which CI runners turn off.
                    if (!Application.RenderWithVisualStyles)
                    {
                        continue;
                    }
                    // The native handle can change during theme or DPI transitions.
                    if (width == 480)
                    {
                        Call(shield, "RecreateHandle");
                        Call(fixAll, "RecreateHandle");
                        Theme.Apply(form);
                    }
                    var margin = new int[4];
                    // BCM_GETTEXTMARGIN
                    SendMessage(shield.Handle, 0x1605, IntPtr.Zero, margin);
                    Assert.True(margin[0] >= 8, "The UAC shield touches the text.");
                    SendMessage(fixAll.Handle, 0x1605, IntPtr.Zero, margin);
                    Assert.True(margin[0] >= 8, "The UAC shield touches Fix all.");
                }
                try
                {
                    form.ClientSize = new Size((int)(480 * scale), (int)(460 * scale));
                    foreach (bool dark in new[] { false, true })
                    {
                        SetTheme(dark, false);
                        form.Restyle();
                        Verify(form, "diagnose-" + (dark ? "dark-" : "light-") +
                            (int)(scale * 100));
                    }
                }
                finally { Theme.Read(); }
            }
        });
    }

    static T Show<T>(T form) where T : Form
    {
        form.ShowInTaskbar = false;
        form.Opacity = 0;
        form.Show();
        Application.DoEvents();
        return form;
    }

    static Task Run(Form form, string name) => (Task)Call(form, name);

    static Task ReadSources(HotspotForm form) => (Task)typeof(HotspotForm).GetMethod(
        "ReadSources", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(form,
        new object[0]);

    static void Set(object instance, string name, object value) => instance.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        .SetValue(instance, value);

    static void Raise(Control control, string name, EventArgs args) => typeof(Control)
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)
        .Invoke(control, new object[] { args });

    static void Tick(System.Windows.Forms.Timer timer) => typeof(System.Windows.Forms.Timer)
        .GetMethod("OnTick", BindingFlags.NonPublic | BindingFlags.Instance)
        .Invoke(timer, new object[] { EventArgs.Empty });

    [Fact]
    public void SavingKeepsFocusOffTheCheckboxes()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            // Exercise WinForms' logical focus without needing the foreground desktop.
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump(Run(form, "ReadNetwork"));
                Pump(Run(form, "ReadKeep"));
                var ssid = Field<TextBox>(form, "ssid");
                var save = Field<Button>(form, "save");
                var toggle = Field<Button>(form, "toggle");
                ssid.Text = "Renamed";
                form.ActiveControl = save;
                var gate = os.ReadGate = new TaskCompletionSource<bool>();
                var saving = Run(form, "SaveSettings");
                Assert.Same(toggle, form.ActiveControl);
                gate.SetResult(true);
                Pump(saving);
                Assert.Same(ssid, form.ActiveControl);
                // Undoing the edit disables Save while it has focus.
                ssid.Text = "Other";
                form.ActiveControl = save;
                ssid.Text = "Renamed";
                Assert.False(save.Enabled);
                Assert.Same(ssid, form.ActiveControl);
            }
        });
    }

    [Fact]
    public void ChangingKeepGivesItsFocusBackUnlessTheUserMoved()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump(Run(form, "ReadKeep"));
                var keep = Field<CheckBox>(form, "keep");
                var toggle = Field<Button>(form, "toggle");
                var diagnose = Field<Button>(form, "diagnose");
                foreach (bool moves in new[] { false, true })
                {
                    form.ActiveControl = keep;
                    var gate = os.ReadGate = new TaskCompletionSource<bool>();
                    var change = Run(form, "SetKeep");
                    Assert.False(keep.Enabled);
                    Assert.Same(toggle, form.ActiveControl);
                    if (moves) { form.ActiveControl = diagnose; }
                    gate.SetResult(true);
                    Pump(change);
                    os.ReadGate = null;
                    Assert.True(keep.Enabled);
                    Assert.Same(moves ? (Control)diagnose : keep, form.ActiveControl);
                }
            }
        });
    }

    [Fact]
    public void DiagnoseGivesTheResultsTheirFocusBack()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows { PowerSavingOn = true };
            using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
            {
                var list = Field<ResultList>(form, "list");
                var viewLog = Field<Button>(form, "viewLog");
                var close = Field<Button>(form, "close");
                typeof(Form).GetMethod("OnShown", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(form, new object[] { EventArgs.Empty });
                Assert.Same(list, form.ActiveControl);
                var gate = os.ReadGate = new TaskCompletionSource<bool>();
                var run = form.Run(null);
                Assert.Same(viewLog, form.ActiveControl);
                gate.SetResult(true);
                Pump(run);
                os.ReadGate = null;
                Assert.Same(list, form.ActiveControl);
                form.Confirm = (message, driver) => DialogResult.OK;
                Pump(form.Fix());
                Assert.Contains("power-saving False", os.Calls);
                Assert.Same(list, form.ActiveControl);
                // Focus elsewhere stays there.
                form.ActiveControl = close;
                Pump(form.Run(null));
                Assert.Same(close, form.ActiveControl);
            }
        });
    }

    [Fact]
    public void TheDiagnoseBannersTintFollowsWhatItSays()
    {
        OnUiThread(() =>
        {
            string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var os = new FakeWindows { LogDir = folder, PowerSavingOn = true };
                using (var form = new DiagnoseForm(os,
                    new HotspotController(os, new FakeClock())))
                {
                    SetTheme(false, false);
                    var summary = Field<Label>(form, "summary");
                    void Says(Verdict state)
                    {
                        Assert.Equal(state, Field<Verdict>(form, "summaryState"));
                        Assert.Equal(Theme.Tint(state), summary.BackColor);
                    }
                    Pump(form.Run(null));
                    Says(Verdict.Warn);
                    var gate = os.ReadGate = new TaskCompletionSource<bool>();
                    var export = form.ExportTo(Path.Combine(folder, "support.zip"));
                    Says(Verdict.Skipped);
                    gate.SetResult(true);
                    Pump(export);
                    os.ReadGate = null;
                    Says(Verdict.Pass);
                    Pump(form.ExportTo(Path.Combine(folder, "missing", "support.zip")));
                    Says(Verdict.Fail);
                    os.OpenError = new FileNotFoundException("Not found.");
                    Call(form, "ViewLog");
                    Says(Verdict.Warn);
                    // Any failure of the restart, here with no Windows to ask.
                    Set(form, "os", null);
                    Call(form, "RestartPc");
                    Assert.StartsWith("Windows couldn't restart.", summary.Text);
                    Says(Verdict.Fail);
                }
            }
            finally
            {
                Theme.Read();
                Directory.Delete(folder, true);
            }
        });
    }

    [Fact]
    public void SaveSaysWhenItRestartsAndRefusesWhatWindowsWould()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Bands = new[] { "Auto", "SixGigahertz" };
            os.Ap.Securities = new[] { "Wpa2", "Wpa3" };
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                foreach (var control in All(form))
                {
                    var handle = control.Handle;
                }
                var ssid = Field<TextBox>(form, "ssid");
                var password = Field<TextBox>(form, "password");
                var save = Field<Button>(form, "save");
                var note = Field<Label>(form, "validationNote");
                var tips = Field<ToolTip>(form, "tips");
                var hotspot = Field<HotspotController>(form, "hotspot");
                // Nothing to check before the saved network is read.
                Assert.Equal("", note.Text);
                Pump(Run(form, "ReadNetwork"));
                Assert.Equal("", note.Text);
                ssid.Text = "Renamed";
                Assert.True(save.Enabled);
                password.Text = "short";
                Assert.StartsWith("The password must be", note.Text);
                Assert.False(save.Enabled);
                ssid.Text = "";
                Assert.StartsWith("The network name must be", note.Text);
                // Checked again with nothing new, the window isn't laid out.
                Pump(ReadSources(form));
                int layouts = 0;
                foreach (var control in All(form))
                {
                    control.Layout += (s, e) => layouts++;
                }
                Pump(ReadSources(form));
                Assert.Equal(0, layouts);
                ssid.Text = "Renamed";
                password.Text = "password123";
                Assert.Equal("", note.Text);
                var band = Field<ComboBox>(form, "band");
                var security = Field<ComboBox>(form, "security");
                band.SelectedIndex = 1;
                Assert.StartsWith("The 6 GHz band needs WPA3", note.Text);
                Assert.False(save.Enabled);
                security.SelectedIndex = 1;
                Assert.Equal("", note.Text);
                Assert.True(save.Enabled);

                Assert.Equal("&Save settings", save.Text);
                Assert.Equal("", tips.GetToolTip(save));
                os.TetherNow.State = TetherState.On;
                Pump(hotspot.Poll());
                Assert.Equal("&Save and restart", save.Text);
                Assert.Contains("disconnects devices", tips.GetToolTip(save));
                Pump(hotspot.TurnOff());
                Assert.Equal("&Save settings", save.Text);
            }
        });
    }

    [Theory]
    [InlineData("short")]
    [InlineData(null)]
    public void AnInvalidSavedPasswordDoesNotBlockAConnectionOnlySave(string savedPassword)
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.Ap.Passphrase = savedPassword;
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Pump(Run(form, "ReadNetwork"));
                Pump(ReadSources(form));
                var save = Field<Button>(form, "save");
                var note = Field<Label>(form, "validationNote");
                var ssid = Field<TextBox>(form, "ssid");
                Assert.False(save.Enabled);
                Field<ComboBox>(form, "source").SelectedIndex = 1;
                Assert.True(save.Enabled);
                ssid.Text = "Renamed";
                Assert.False(save.Enabled);
                Assert.StartsWith("The password must be", note.Text);
                ssid.Text = os.Ap.Ssid;
                Assert.Equal("", note.Text);
                Assert.True(save.Enabled);
                Pump(Run(form, "SaveSettings"));
                Assert.Equal("{eth}", os.Settings["source"]);
                Assert.DoesNotContain(os.Calls, call => call.StartsWith("write-ap"));
                Assert.False(save.Enabled);
            }
        });
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [DllImport("user32.dll")]
    static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    [Fact]
    public void SecretsOnScreenAreLeftOutOfScreenCapture()
    {
        OnUiThread(() =>
        {
            uint expected;
            using (var probe = new Form())
            {
                // Without desktop composition, as on some servers, there's nothing to see.
                if (!SetWindowDisplayAffinity(probe.Handle, 0x11) &&
                    !SetWindowDisplayAffinity(probe.Handle, 1)) { return; }
                Assert.True(GetWindowDisplayAffinity(probe.Handle, out expected));
                Assert.True(expected == 0x11 || expected == 1);
            }
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                var show = typeof(HotspotForm).GetMethod("SetPasswordVisible",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                uint Affinity()
                {
                    Assert.True(GetWindowDisplayAffinity(form.Handle, out uint affinity));
                    return affinity;
                }
                Pump(Run(form, "ReadNetwork"));
                var scan = Field<Label>(form, "scan");
                // Shown before the window exists, it's excluded as the window is made.
                show.Invoke(form, new object[] { true });
                Assert.False(form.IsHandleCreated);
                Assert.Equal(expected, Affinity());
                Call(form, "RecreateHandle");
                Assert.Equal(expected, Affinity());
                Assert.Contains("Hidden from screen capture", scan.Text);
                Call(form, "HideSecrets");
                Assert.Equal(0u, Affinity());
                Assert.DoesNotContain("screen capture", scan.Text);
                show.Invoke(form, new object[] { true });
                Assert.Equal(expected, Affinity());
                Assert.Contains("Hidden from screen capture", scan.Text);
                Call(form, "ToggleQr");
                show.Invoke(form, new object[] { false });
                // The code alone is a secret too.
                Assert.Equal(expected, Affinity());
                Assert.Contains("Hidden from screen capture", scan.Text);
                Call(form, "ToggleQr");
                Assert.Equal(0u, Affinity());
            }
        });
    }

    [Fact]
    public void CopyPasswordTakesItBackAfterAMinuteOrOnExit()
    {
        OnUiThread(() =>
        {
            var windows = new FakeClipboard();
            using (var form = Show(new HotspotForm(new FakeWindows(), new FakeClock(), false)))
            {
                // Never the real clipboard.
                Set(form, "clipboard", new PrivateClipboard(windows));
                var copy = Field<Button>(form, "copyPassword");
                var timer = Field<System.Windows.Forms.Timer>(form, "clipboardTimer");
                Assert.Equal("Copy password", copy.AccessibleName);
                Pump(Run(form, "ReadNetwork"));
                Assert.True(copy.Enabled);
                copy.PerformClick();
                Assert.Equal("password123", windows.Text);
                Assert.True(timer.Enabled);
                Assert.Equal(60000, timer.Interval);
                Assert.StartsWith("Password copied", Field<Label>(form, "scan").Text);
                // Held by another program: tried again soon.
                windows.Busy = 100;
                Tick(timer);
                Assert.Equal("password123", windows.Text);
                Assert.Equal(1000, timer.Interval);
                windows.Busy = 0;
                Tick(timer);
                Assert.Null(windows.Text);
                Assert.False(timer.Enabled);

                copy.PerformClick();
                Assert.Equal(60000, timer.Interval);
                windows.CopyElsewhere("mine");
                Tick(timer);
                Assert.Equal("mine", windows.Text);
                Assert.False(timer.Enabled);

                copy.PerformClick();
                var closing = typeof(Form).GetMethod("OnFormClosing",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                // Closing to the tray isn't exiting.
                closing.Invoke(form, new object[]
                    { new FormClosingEventArgs(CloseReason.UserClosing, false) });
                Assert.Equal("password123", windows.Text);
                closing.Invoke(form, new object[]
                    { new FormClosingEventArgs(CloseReason.WindowsShutDown, false) });
                Assert.Null(windows.Text);

                form.Show();
                copy.PerformClick();
                Assert.Equal("password123", windows.Text);
            }
            // Disposed, as at exit.
            Assert.Null(windows.Text);
        });
    }

    [Fact]
    public void UpdatingADeviceKeepsTheRowFocusAndSelection()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.TetherNow.State = TetherState.On;
            os.ClientList.Add(Device(1));
            using var form = new HotspotForm(os, new FakeClock(), false);
            var clients = Field<DeviceList>(form, "clients");
            _ = clients.Handle;
            var hotspot = Field<HotspotController>(form, "hotspot");
            Pump(hotspot.Poll());
            var first = clients.Items[0];
            first.Selected = first.Focused = true;
            os.ClientList[0].Name = "Renamed phone";
            os.ClientList[0].Address = "192.168.137.101";
            Pump(hotspot.Poll());
            Application.DoEvents();
            Assert.Same(first, clients.Items[0]);
            Assert.Same(first, clients.FocusedItem);
            Assert.True(first.Selected);
            Assert.Equal("Renamed phone", first.Text);
            Assert.Equal("192.168.137.101", first.SubItems[1].Text);
            Assert.Equal(clients.ClientSize.Width, clients.Columns.Cast<ColumnHeader>().Sum(c => c.Width));
            os.ClientList.Clear();
            Pump(hotspot.Poll());
            Assert.Empty(clients.Items);
            Assert.Equal(DeviceList.Note, clients.AccessibleDescription);
        });
    }

    [Fact]
    public void TheDeviceListKeepsItsSelectionAndCopiesIt()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            os.TetherNow.State = TetherState.On;
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var windows = new FakeClipboard();
                Set(form, "clipboard", new PrivateClipboard(windows));
                foreach (var control in All(form))
                {
                    var handle = control.Handle;
                }
                var clients = Field<DeviceList>(form, "clients");
                var hotspot = Field<HotspotController>(form, "hotspot");
                Assert.Equal("No devices are connected.", clients.AccessibleDescription);
                os.ClientList.Add(Device(2));
                os.ClientList.Add(Device(3));
                Pump(hotspot.Poll());
                Assert.Equal("", clients.AccessibleDescription);
                clients.Items[1].Selected = clients.Items[1].Focused = true;
                // One that sorts first joins.
                os.ClientList.Add(Device(1));
                Pump(hotspot.Poll());
                var selected = Assert.Single(clients.SelectedItems.Cast<ListViewItem>());
                Assert.Equal(Device(3).Mac, selected.SubItems[2].Text);
                Assert.Same(selected, clients.FocusedItem);

                Raise(clients, "OnKeyDown", new KeyEventArgs(Keys.Control | Keys.C));
                Assert.Equal("Phone 3\t192.168.137.23\t02:00:00:00:00:23", windows.Text);
                // Not a secret: it may stay in clipboard history.
                Assert.Empty(windows.Formats);
                Assert.Equal("a b\tc  d" + Environment.NewLine + "e", DeviceList.CopyText(new[]
                {
                    new ListViewItem(new[] { "a\tb", "c\r\nd" }), new ListViewItem("e")
                }));
                var menu = clients.ContextMenuStrip.Items.Cast<ToolStripItem>().Single();
                Assert.Equal("&Copy", menu.Text);

                os.ClientList.Clear();
                Pump(hotspot.Poll());
                Assert.Equal("No devices are connected.", clients.AccessibleDescription);
            }
        });
    }

    [Fact]
    public void TrayCopyReadsJustOncePerClickAndNeverShowsOrCachesThePassword()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var clock = new FakeClock();
            using (var form = new HotspotForm(os, clock, false))
            {
                var clipboard = UseFakeClipboard(form);
                var tray = Field<NotifyIcon>(form, "tray");
                var copy = tray.ContextMenuStrip.Items.OfType<ToolStripMenuItem>()
                    .Single(item => item.Text == "Copy &password");
                var alerts = new BalloonRecorder(form).Messages;
                var password = Field<TextBox>(form, "password");
                bool shown = false;
                form.VisibleChanged += (s, e) => shown |= form.Visible;
                const string confirmation = "Password copied. It's cleared from the clipboard in 60 seconds.";
                copy.PerformClick();
                Assert.Equal(1, os.AccessPointReads);
                Assert.Equal(os.Ap.Passphrase, clipboard.Text);
                ClipboardTests.AssertSecretFormats(clipboard);
                Assert.Equal(clipboard.Sequence, Field<uint>(form, "copied"));
                Assert.Equal(confirmation, Assert.Single(alerts));
                os.Ap.Passphrase = "changed-while-hidden";
                copy.PerformClick();
                Assert.Equal(2, os.AccessPointReads);
                Assert.Equal(os.Ap.Passphrase, clipboard.Text);
                Assert.Single(alerts); // Cooldown.
                clock.Ms += 10_000;
                form.AcceptsNotifications = () => false;
                copy.PerformClick();
                Assert.Single(alerts);
                form.AcceptsNotifications = () => true;
                copy.PerformClick();
                Assert.Equal(new[] { confirmation, confirmation }, alerts);
                Assert.Equal(4, os.AccessPointReads);
                Assert.Null(Field<AccessPoint>(form, "saved"));
                Assert.Empty(password.Text);
                Assert.True(password.UseSystemPasswordChar);
                Assert.False(shown);
                Assert.False(form.Visible);

                Pump(Run(form, "ReadNetwork"));
                password.Text = "unsaved-edit";
                copy.PerformClick();
                Assert.Equal(5, os.AccessPointReads);
                Assert.Equal(os.Ap.Passphrase, clipboard.Text);
                Assert.False(shown);
            }
        });
    }

    [Fact]
    public void ATrayCopyThatCannotReadWindowsDoesNotUseOrDiscloseAnOldPassword()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var clipboard = UseFakeClipboard(form);
                var alerts = new BalloonRecorder(form).Messages;
                Pump(Run(form, "ReadNetwork"));
                os.ReadError = new IOException("Private Windows detail: " + os.Ap.Passphrase);
                Pump(Run(form, "ReadNetwork"));
                clipboard.CopyElsewhere("unrelated");
                Pump(Run(form, "CopyPasswordFromTray"));
                Assert.Equal("unrelated", clipboard.Text);
                Assert.Equal(0u, Field<uint>(form, "copied"));
                Assert.Equal("The password wasn't copied. Try again.", Assert.Single(alerts));
                Assert.False(form.Visible);
            }
        });
    }

    [Fact]
    public void JoinAlertsOptInPersistAndCountOnlyUnseenCanonicalMacs()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var clock = new FakeClock();
            using (var form = new HotspotForm(os, clock, false))
            {
                var option = Field<CheckBox>(form, "notifyJoin");
                var hotspot = Field<HotspotController>(form, "hotspot");
                Assert.False(option.Checked);
                Assert.False(hotspot.WatchClients);
                Assert.Null(os.ReadSetting("notifyJoin"));
                option.Checked = true;
                Assert.True(hotspot.WatchClients);
                Assert.Equal("yes", os.Settings["notifyJoin"]);
            }
            using (var form = new HotspotForm(os, clock, false))
            {
                var alerts = new BalloonRecorder(form).Messages;
                var option = Field<CheckBox>(form, "notifyJoin");
                var hotspot = Field<HotspotController>(form, "hotspot");
                var clients = Field<DeviceList>(form, "clients");
                string[] Names() => clients.Items.Cast<ListViewItem>().Select(item => item.Text)
                    .OrderBy(name => name).ToArray();
                Assert.True(option.Checked);
                Assert.True(hotspot.WatchClients);
                hotspot.ShowsClients = false;
                os.ClientList.AddRange(new[] { Device(1), Device(2) });
                os.ClientList[0].Mac = "aA:bb:cc:dd:ee:01";
                os.TetherNow.Clients = 2;
                Pump(hotspot.TurnOn());
                Pump(hotspot.Poll());
                Assert.True(hotspot.ClientsComplete);
                Assert.Equal(2, hotspot.DeviceCount);
                Assert.Empty(alerts);
                Assert.Equal(new[] { "Phone 1", "Phone 2" }, Names());

                clock.Ms += 10_000;
                os.ClientList[0].Mac = "AA-BB-CC-DD-EE-01";
                os.ClientList.AddRange(new[] { Device(3), Device(4) });
                os.TetherNow.Clients = 4;
                Pump(hotspot.Poll());
                Assert.Equal("2 new devices joined your hotspot.", Assert.Single(alerts));
                Assert.Equal(new[] { "Phone 1", "Phone 2", "Phone 3 (new)", "Phone 4 (new)" }, Names());
                Assert.DoesNotContain(os.LogLines, line => line.Contains("Phone") ||
                    os.ClientList.Any(c => line.Contains(c.Mac) || line.Contains(c.Address)));
                clock.Ms += 10_000;
                os.ClientList.RemoveAt(3);
                os.TetherNow.Clients = 3;
                Pump(hotspot.Poll());
                os.ClientList.Add(Device(4));
                os.TetherNow.Clients = 4;
                Pump(hotspot.Poll());
                Assert.Single(alerts);
                option.Checked = false;
                Assert.Null(os.ReadSetting("notifyJoin"));
                Assert.False(hotspot.WatchClients);
                Assert.DoesNotContain(Names(), name => name.EndsWith(" (new)"));
            }
        });
    }

    [Fact]
    public void OnlyCompleteListsSeedAlertsAndWakeReseedsWithoutNotifying()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            var clock = new FakeClock();
            using (var form = new HotspotForm(os, clock, false))
            {
                var alerts = new BalloonRecorder(form).Messages;
                var hotspot = Field<HotspotController>(form, "hotspot");
                Field<CheckBox>(form, "notifyJoin").Checked = true;
                os.TetherNow.State = TetherState.On;
                os.TetherNow.Clients = 2;
                os.ClientList.Add(Device(1));
                os.ClientsFail = true;
                Pump(hotspot.Poll());
                Assert.False(hotspot.ClientsComplete);
                Assert.Equal(2, hotspot.DeviceCount);
                os.ClientsFail = false;
                Pump(hotspot.Poll());
                Assert.False(hotspot.ClientsComplete);
                Assert.False(Field<bool>(form, "seenClientsSeeded"));
                os.ClientList.Add(Device(2));
                Pump(hotspot.Poll());
                Assert.True(hotspot.ClientsComplete);
                Assert.True(Field<bool>(form, "seenClientsSeeded"));
                Assert.Empty(alerts);
                os.ClientsFail = true;
                Pump(hotspot.Poll());
                Assert.Equal(2, hotspot.DeviceCount);
                Assert.False(hotspot.ClientsComplete);
                Assert.Empty(alerts);
                os.ClientsFail = false;
                os.ClientList.Add(Device(3));
                os.TetherNow.Clients++;
                Pump(hotspot.Poll());
                Assert.Equal("A new device joined your hotspot.", Assert.Single(alerts));
                Call(form, "PowerSuspending");
                clock.Ms += 15_000;
                Call(form, "PowerResumed");
                Assert.False(Field<bool>(form, "seenClientsSeeded"));
                Assert.Empty(Field<HashSet<string>>(form, "recentClientMacs"));
                os.ClientList.Add(Device(4));
                os.TetherNow.Clients++;
                Pump(hotspot.Poll());
                Assert.True(hotspot.ClientsComplete);
                Assert.Single(alerts);
                Assert.Empty(Field<HashSet<string>>(form, "recentClientMacs"));
                os.ClientList.Add(Device(5));
                os.TetherNow.Clients++;
                Pump(hotspot.Poll());
                Assert.Equal(2, alerts.Count);
                os.TetherNow.State = TetherState.Off;
                Pump(hotspot.Poll());
                Assert.Equal(HotspotStatus.Off, hotspot.Status);
                Assert.Empty(Field<HashSet<string>>(form, "seenClientMacs"));
                Assert.Empty(Field<HashSet<string>>(form, "recentClientMacs"));
                Assert.False(Field<bool>(form, "seenClientsSeeded"));
            }
        });
    }

    [Fact]
    public void AnIncompleteWindowsListCannotHideConnectedDevicesFromPasswordConfirmation()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var hotspot = Field<HotspotController>(form, "hotspot");
                // WindowsPlatform.Clients returns an empty list when enumeration fails.
                os.TetherNow.State = TetherState.On;
                os.TetherNow.Clients = 2;
                Pump(hotspot.Poll());
                Assert.False(hotspot.ClientsComplete);
                Pump(Run(form, "ReadNetwork"));
                Field<TextBox>(form, "password").Text = "changed-password";
                int prompts = 0;
                hotspot.Ask = _ => { prompts++; return Task.FromResult(false); };
                Pump(Run(form, "SaveSettings"));
                Assert.Equal(1, prompts);
                Assert.Equal(2, hotspot.DeviceCount);
                Assert.Empty(os.Calls);
            }
        });
    }

    [Fact]
    public void FailedStartClearsJoinHistoryAndTheExposureTimer()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var hotspot = Field<HotspotController>(form, "hotspot");
                Field<CheckBox>(form, "notifyJoin").Checked = true;
                hotspot.SetAutoOffMinutes(30);
                Pump(hotspot.TurnOn());
                Pump(hotspot.Poll());
                os.ClientList.Add(Device(1));
                os.TetherNow.Clients = 1;
                Pump(hotspot.Poll());
                Assert.Single(Field<HashSet<string>>(form, "recentClientMacs"));
                Assert.NotNull(hotspot.AutoOffAt);
                os.TetherNow.State = TetherState.Off;
                os.StartStatus = "RadioRestriction";
                Pump(hotspot.Poll());
                Assert.Equal(HotspotStatus.Error, hotspot.Status);
                Assert.False(hotspot.Wanted);
                Assert.Null(hotspot.AutoOffAt);
                Assert.Empty(Field<HashSet<string>>(form, "seenClientMacs"));
                Assert.Empty(Field<HashSet<string>>(form, "recentClientMacs"));
                Assert.False(Field<bool>(form, "seenClientsSeeded"));
            }
        });
    }

    [Fact]
    public void RestartNeverSeedsJoinAlertsFromThePreviousSessionsClients()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var alerts = new BalloonRecorder(form).Messages;
                var hotspot = Field<HotspotController>(form, "hotspot");
                Field<CheckBox>(form, "notifyJoin").Checked = true;
                os.TetherNow.Clients = 1;
                os.ClientList.Add(Device(1));
                Pump(hotspot.TurnOn());
                Pump(hotspot.Poll());
                Pump(hotspot.TurnOff());
                os.ClientList = new List<ClientInfo> { Device(2) };
                Pump(hotspot.TurnOn());
                Pump(hotspot.Poll());
                Assert.Empty(alerts);
                Assert.Empty(Field<HashSet<string>>(form, "recentClientMacs"));
            }
        });
    }

    [Fact]
    public void HiddenNetworkChangesNeverPutConnectionNamesInBalloons()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            const string network = "PrivateWiFi";
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                var alerts = new BalloonRecorder(form).Messages;
                var hotspot = Field<HotspotController>(form, "hotspot");
                Pump(hotspot.TurnOn());
                os.SourceList[0].Internet = false;
                os.InternetId = "{wifi}";
                os.SourceList.Add(new SourceInfo { Id = os.InternetId, Name = network,
                    IanaType = 71, Hardware = true, Internet = true, Cost = "Unrestricted" });
                Pump(hotspot.Poll());
                Assert.Contains("start {wifi}", os.Calls);
                Assert.DoesNotContain(alerts, text => text.Contains(network));
            }
        });
    }

    [Fact]
    public void TheTrayMenuHasOneAccessKeyPerItemAndShowsTheQrCodeOnceRead()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                var items = Field<NotifyIcon>(form, "tray").ContextMenuStrip.Items
                    .OfType<ToolStripMenuItem>().ToArray();
                Assert.Equal(new[] { "&Show", "&Turn on", "Show &QR code", "Copy &password",
                    "Start at sign-&in", "&Diagnose...", "E&xit" },
                    items.Select(i => i.Text));
                Assert.Equal(items.Length, items.Select(i =>
                    char.ToUpperInvariant(i.Text[i.Text.IndexOf('&') + 1])).Distinct().Count());
                var qr = Field<PictureBox>(form, "qr");
                var gate = os.ReadGate = new TaskCompletionSource<bool>();
                items[2].PerformClick();
                Assert.True(form.Visible);
                Assert.Null(qr.Image);
                gate.SetResult(true);
                Application.DoEvents();
                Assert.NotNull(qr.Image);
                // Read already, it's shown at once.
                form.Hide();
                Assert.Null(qr.Image);
                items[2].PerformClick();
                Assert.NotNull(qr.Image);
            }
            // Asked for, then hidden before the network was read: not shown later.
            os.ReadGate = new TaskCompletionSource<bool>();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                var showing = Run(form, "ShowQr");
                form.Hide();
                os.ReadGate.SetResult(true);
                Pump(showing);
                Application.DoEvents();
                Assert.Null(Field<PictureBox>(form, "qr").Image);
            }
        });
    }

    [Fact]
    public void MessagesSayWhatHappenedBeforeWhen()
    {
        OnUiThread(() =>
        {
            using (var form = new HotspotForm(new FakeWindows(), new FakeClock(), false))
            {
                var hotspot = Field<HotspotController>(form, "hotspot");
                Pump(hotspot.SaveNetwork("x", "short"));
                Assert.StartsWith(hotspot.Message + " (", Field<Label>(form, "message").Text);
                Assert.EndsWith(")", Field<Label>(form, "message").Text);
            }
        });
    }

    [Fact]
    public void TrayIconsAreMadeWhenFirstShownAndDifferInShape()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                Assert.Null(Field<Icon>(form, "green"));
                Assert.Null(Field<Icon>(form, "red"));
                os.TetherNow.State = TetherState.On;
                Pump(Field<HotspotController>(form, "hotspot").Poll());
                Assert.Same(Field<Icon>(form, "green"), Field<NotifyIcon>(form, "tray").Icon);
                Assert.Null(Field<Icon>(form, "red"));
            }
            // In one color, at the tray's 16 pixels.
            bool[] Shape(HotspotStatus state)
            {
                using (var image = new Bitmap(16, 16))
                using (var graphics = Graphics.FromImage(image))
                {
                    Artwork.Beacon(graphics, new Rectangle(0, 0, 16, 16), Color.Black,
                        Color.White, state);
                    return Enumerable.Range(0, 256)
                        .Select(i => image.GetPixel(i % 16, i / 16).R > 128).ToArray();
                }
            }
            var shapes = new[] { HotspotStatus.On, HotspotStatus.Off, HotspotStatus.Error }
                .Select(Shape).ToArray();
            for (int i = 0; i < 3; i++)
            {
                var other = shapes[(i + 1) % 3];
                Assert.True(shapes[i].Where((lit, p) => lit != other[p]).Count() > 15);
            }
        });
    }

    [Fact]
    public void HighContrastOutlinesCardsAndResults()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using (var form = new HotspotForm(os, new FakeClock(), false))
            using (var diagnose = new DiagnoseForm(os,
                new HotspotController(os, new FakeClock())))
            {
                try
                {
                    SetTheme(false, true);
                    Assert.Equal(SystemColors.Highlight, Theme.Outline(true));
                    Assert.Equal(SystemColors.WindowFrame, Theme.Outline(false));
                    Call(form, "Restyle");
                    Pump(diagnose.Run(null));
                    diagnose.Restyle();
                    foreach (var control in new Control[]
                    {
                        Field<TableLayoutPanel>(form, "options"),
                        Field<ResultList>(diagnose, "list")
                    })
                    {
                        _ = control.Handle;
                        control.PerformLayout();
                        using (var image = new Bitmap(control.Width, control.Height))
                        {
                            control.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                            Assert.Equal(SystemColors.WindowFrame.ToArgb(),
                                image.GetPixel(0, 2).ToArgb());
                        }
                    }
                }
                finally { Theme.Read(); }
            }
        });
    }

    // Settings' Text size changes the fonts but not the DPI.
    static void EnlargeText(Form form, float scale)
    {
        var fonts = All(form).Where(c => c.Parent == null || !c.Font.Equals(c.Parent.Font))
            .Select(c => new { Control = c, Font = c.Font }).ToArray();
        foreach (var entry in fonts)
        {
            entry.Control.Font = UiLayout.ScaledTypeface(entry.Font.Size,
                entry.Font.Name.EndsWith("Semibold"), scale / UiLayout.Scale);
        }
    }

    static void ButtonsFit(Form form)
    {
        foreach (var button in All(form).OfType<ButtonBase>())
        {
            // A scrolling panel's buttons may be further down.
            var room = button.Parent.ClientRectangle;
            if (button.Parent is ScrollableControl panel && panel.AutoScroll)
            {
                room.Height = int.MaxValue / 2;
            }
            Assert.True(room.Contains(button.Bounds), "Outside its panel: " + button.Text +
                button.Bounds + " in " + button.Parent.ClientRectangle);
            var needed = button.GetPreferredSize(new Size(button.Width, 0));
            Assert.True(button.Width >= needed.Width && button.Height >= needed.Height,
                "Clipped: " + button.Text + " " + button.Size + ", needs " + needed);
        }
    }

    [Fact]
    public void LargestTextSizeFitsWithoutClipping()
    {
        OnUiThread(() =>
        {
            Assert.InRange(UiLayout.Scale, 1f, 2.25f);
            using (var font = UiLayout.ScaledTypeface(10, false, 2.25f))
            {
                Assert.Equal(22.5f, font.SizeInPoints, 1);
            }
            var os = new FakeWindows { PowerSavingOn = true };
            os.TetherNow.State = TetherState.On;
            os.ClientList.Add(Device(1));
            using (var form = new HotspotForm(os, new FakeClock(), false))
            {
                EnlargeText(form, 2.25f);
                Call(form, "Restyle");
                Pump(Run(form, "ReadNetwork"));
                Pump(Run(form, "ReadConnections"));
                Call(form, "ReadStartup");
                Pump(Field<HotspotController>(form, "hotspot").Poll());
                Call(form, "ToggleQr");
                // With the longest button and a validation note.
                Field<TextBox>(form, "password").Text = "short";
                foreach (int width in new[] { 460, 808, 1400 })
                {
                    form.ClientSize = new Size(width, 700);
                    // Windows caps a window at the screen size.
                    if (form.ClientSize.Width != width) { continue; }
                    Application.DoEvents();
                    Verify(form, "main-text225-" + width);
                    ButtonsFit(form);
                }
            }
            using (var form = new DiagnoseForm(os, new HotspotController(os, new FakeClock())))
            {
                using (var dialog = form.RepairDialog("Restart the internet sharing driver.",
                    out var restart))
                {
                    EnlargeText(dialog, 2.25f);
                    // As the dialog sizes itself at this text size.
                    dialog.ClientSize = new Size(1000, 700);
                    Verify(dialog, "diagnose-confirm-text225");
                    ButtonsFit(dialog);
                    Assert.True(All(dialog).OfType<TextBox>().Single().Height > 40);
                }
                EnlargeText(form, 2.25f);
                Pump(form.Run(null));
                // Its narrowest at this text size, 460 * 2.25, is wider than these.
                foreach (int width in new[] { 640, 760 })
                {
                    form.ClientSize = new Size(width, 700);
                    Verify(form, "diagnose-text225-" + width);
                    ButtonsFit(form);
                }
            }
        });
    }

    [Fact]
    public void LayoutBatchTreeResumesAllNestedContainersInReverseEvenWhenCallbacksThrow()
    {
        OnUiThread(() =>
        {
            // Null root is a safe no-op.
            using (LayoutBatch.Tree(null)) { }

            using var root = new Panel();
            using var branchA = new Panel();
            using var branchB = new Panel();
            using var child = new Panel();
            using var leaf = new Label();
            using var leafB = new Label();
            child.Controls.Add(leaf);
            branchA.Controls.Add(child);
            branchB.Controls.Add(leafB);
            root.Controls.Add(branchA);
            root.Controls.Add(branchB);

            var resumed = new List<string>();
            root.Layout += (s, e) => resumed.Add("root");
            branchA.Layout += (s, e) => resumed.Add("branchA");
            branchB.Layout += (s, e) => resumed.Add("branchB");
            child.Layout += (s, e) => resumed.Add("child");
            leaf.Layout += (s, e) => resumed.Add("leaf");

            // Exception inside using block still resumes all suspended containers deepest-first,
            // while leaf controls (Controls.Count == 0) are not suspended.
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using (LayoutBatch.Tree(root))
                {
                    leaf.PerformLayout();
                    Assert.Equal(new[] { "leaf" }, resumed);
                    resumed.Clear();

                    child.PerformLayout();
                    branchA.PerformLayout();
                    branchB.PerformLayout();
                    root.PerformLayout();
                    Assert.Empty(resumed);
                    throw new InvalidOperationException("body failed");
                }
            }));
            Assert.Equal(new[] { "branchB", "child", "branchA", "root" }, resumed);

            // Exception inside child's Layout handler still resumes every sibling/ancestor and
            // propagates the first thrown exception.
            resumed.Clear();
            LayoutEventHandler failChild = (s, e) => throw new InvalidOperationException("first child layout error");
            LayoutEventHandler failBranchA = (s, e) => throw new ArgumentException("later parent layout error");
            child.Layout += failChild;
            branchA.Layout += failBranchA;
            try
            {
                var thrown = Assert.Throws<InvalidOperationException>(() =>
                {
                    using (LayoutBatch.Tree(root))
                    {
                        child.PerformLayout();
                        branchA.PerformLayout();
                        branchB.PerformLayout();
                        root.PerformLayout();
                        Assert.Empty(resumed);
                    }
                });
                Assert.Equal("first child layout error", thrown.Message);
                Assert.Equal(new[] { "branchB", "child", "branchA", "root" }, resumed);
            }
            finally
            {
                child.Layout -= failChild;
                branchA.Layout -= failBranchA;
            }

            // Confirm no container remained stuck in suspended layout state.
            resumed.Clear();
            branchB.PerformLayout();
            root.PerformLayout();
            Assert.Equal(new[] { "branchB", "root" }, resumed);
        });
    }

    [Fact]
    public void HotspotFormStartsUnstackedAndPreservesLayoutAcrossDpiRoundTrips()
    {
        OnUiThread(() =>
        {
            var os = new FakeWindows();
            using var form = new HotspotForm(os, new FakeClock(), false);
            var network = Field<TableLayoutPanel>(form, "network");
            Assert.Equal(2, network.ColumnCount);
            Assert.Equal(false, Field<bool?>(form, "stacked"));

            _ = form.Handle;
            Pump(Run(form, "ReadNetwork"));
            Pump(Run(form, "ReadConnections"));
            if (form.CurrentDpi == 96)
            {
                Assert.Equal(2, network.ColumnCount);
            }

            // Shrink starting size enough that 200% scaling stays within smaller test desktops.
            form.Size = new Size(UiLayout.ScalePixels(500, form.CurrentDpi),
                UiLayout.ScalePixels(400, form.CurrentDpi));
            var preserved = new[]
            {
                "fields", "join", "options", "signIn", "devices", "actions",
                "toggle", "diagnose", "save", "qrToggle", "autoOff", "keep",
                "startup", "notifyJoin", "clients"
            };
            var sequence = new[] { 96, 144, 96, 192, 120, 96 };
            for (int i = 0; i < sequence.Length; i++)
            {
                int dpi = sequence[i];
                MoveToDpi(form, dpi, "roundtrip-" + i);
                foreach (string name in preserved)
                {
                    Assert.True(Listed(Field<Control>(form, name)), name + " hidden at " + dpi);
                }
                ButtonsFit(form);
            }
            // At default 808x824 width at 96 DPI, network is two columns again.
            form.ClientSize = new Size(808, 824);
            Application.DoEvents();
            Assert.Equal(2, network.ColumnCount);
        });
    }

    [Fact]
    public void ArtworkGlyphMultiSizePaintAndThemeResetReuseAndRebuildSafely()
    {
        var fontField = typeof(Artwork).GetField("glyphFont",
            BindingFlags.NonPublic | BindingFlags.Static);
        var sizeField = typeof(Artwork).GetField("glyphSize",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(fontField);
        Assert.NotNull(sizeField);

        try
        {
            using (var bmp = new Bitmap(48, 48))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                Artwork.Glyph(g, Artwork.Settings, Color.Black, new Rectangle(0, 0, 16, 16));
                Assert.Equal(14, (int)sizeField.GetValue(null));
                AssertLive((Font)fontField.GetValue(null));

                Artwork.Glyph(g, Artwork.Devices, Color.Black, new Rectangle(0, 0, 24, 24));
                Assert.Equal(22, (int)sizeField.GetValue(null));
                AssertLive((Font)fontField.GetValue(null));

                Artwork.Glyph(g, Artwork.Power, Color.Black, new Rectangle(0, 0, 32, 32));
                var cached = (Font)fontField.GetValue(null);
                Assert.Equal(30, (int)sizeField.GetValue(null));
                AssertLive(cached);

                Theme.Reset();
                Assert.Null(fontField.GetValue(null));
                Assert.Equal(0, (int)sizeField.GetValue(null));
                AssertReleased(cached);

                // Repainting at the same and different sizes after Reset() succeeds cleanly.
                Artwork.Glyph(g, Artwork.Power, Color.Black, new Rectangle(0, 0, 32, 32));
                Artwork.Glyph(g, Artwork.Diagnose, Color.Black, new Rectangle(0, 0, 16, 16));
                Artwork.Glyph(g, Artwork.Refresh, Color.Black, new Rectangle(0, 0, 24, 24));
                Assert.Equal(22, (int)sizeField.GetValue(null));
                AssertLive((Font)fontField.GetValue(null));
            }
        }
        finally
        {
            Theme.Reset();
        }
    }

    [Fact]
    public void ChoiceBoxPaintsCleanlyAcrossMultipleRepaints()
    {
        OnUiThread(() =>
        {
            try
            {
                SetTheme(false, false);
                using var host = new Form { BackColor = Theme.Surface, Size = new Size(300, 120) };
                using var box = new ChoiceBox { Width = 200, Left = 10, Top = 10 };
                box.Items.AddRange(new object[] { "Auto", "2.4 GHz", "5 GHz" });
                box.SelectedIndex = 0;
                host.Controls.Add(box);
                _ = host.Handle;
                _ = box.Handle;

                using var bmp = new Bitmap(box.Width, box.Height);
                for (int i = 0; i < 6; i++)
                {
                    box.SelectedIndex = i % box.Items.Count;
                    box.Enabled = i % 2 == 0;
                    box.Restyle();
                    box.DrawToBitmap(bmp, new Rectangle(Point.Empty, box.Size));
                }
            }
            finally
            {
                Theme.Read();
            }
        });
    }
}
