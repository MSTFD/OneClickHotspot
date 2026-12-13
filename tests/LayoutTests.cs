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
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit;

// WinForms visual styles and the app theme are shared across UI threads.
[CollectionDefinition("WinForms", DisableParallelization = true)]
public class WinFormsCollection { }

// Exercise real WinForms measurement and rendering, without opening windows or
// changing the PC's display settings. Scaling here simulates startup DPI sizing.
[Collection("WinForms")]
public class LayoutTests
{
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
    static void Pump(Task task)
    {
        while (!task.IsCompleted)
        {
            Application.DoEvents();
        }
        task.GetAwaiter().GetResult();
    }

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
                Assert.Equal("Hotspot is on, 1 device", Field<NotifyIcon>(form, "tray").Text);
                Assert.Equal("", Field<TextBox>(form, "ssid").Text);
                typeof(Form).GetMethod("OnActivated", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[] { EventArgs.Empty });
                Application.DoEvents();
                Assert.Single(clients.Items);
                Assert.Equal("MyHotspot", Field<TextBox>(form, "ssid").Text);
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
                if (form.Height < Screen.PrimaryScreen.WorkingArea.Height)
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
                    foreach (var name in new[] { "band", "security", "source" })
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
                Assert.Equal(new[] { "&Show", "&Turn on", "Show &QR code",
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
}
