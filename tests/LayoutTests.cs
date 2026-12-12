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
            var children = parent.Controls.Cast<Control>().ToArray();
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
        foreach (Control control in parent.Controls)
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
                    BindingFlags.Instance).Invoke(form, new object[] { false }));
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

    // Out of sight, a steady hotspot is read at every fifth tick and its devices are only
    // counted; a network change is read at the next tick. Started in the tray, the saved
    // network is read once the window is shown.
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
                var timer = Field<System.Windows.Forms.Timer>(form, "timer");
                Pump((Task)form.GetType().GetMethod("Initialize", BindingFlags.NonPublic |
                    BindingFlags.Instance).Invoke(form, new object[] { false }));
                timer.Stop();
                Action tick = () =>
                {
                    typeof(System.Windows.Forms.Timer).GetMethod("OnTick",
                        BindingFlags.NonPublic | BindingFlags.Instance).Invoke(timer,
                        new object[] { EventArgs.Empty });
                    Application.DoEvents();
                };
                int reads = os.TetherReads;
                for (int i = 0; i < 10; i++)
                {
                    tick();
                }
                Assert.Equal(reads + 2, os.TetherReads);
                os.ChangeNetwork();
                tick();
                Assert.Equal(reads + 3, os.TetherReads);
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
                    new object[] { false }));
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
                    Assert.Same(dialog.CancelButton, dialog.ActiveControl);
                    Assert.True(restart.Parent.ClientRectangle.Contains(restart.Bounds));
                    Assert.True(All(dialog).OfType<TextBox>().Single().Height > 0);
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
}
