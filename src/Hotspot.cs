using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using Windows.Devices.Radios;
using Windows.Foundation.Metadata;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;
using NetworkInformation = Windows.Networking.Connectivity.NetworkInformation;

sealed class HotspotForm : DpiForm
{
    readonly Label status = new Label(), message = new Label(), posture = new Label();
    readonly Label count = UiLayout.Heading("Connected devices", Artwork.Devices);
    readonly Label startupNote = new Label(), keepNote = new Label(), scan = new Label();
    readonly Label notifyJoinNote = new Label();
    readonly Button toggle = new ActionButton(Artwork.Power, true);
    readonly Button save = new ActionButton(Artwork.Save), diagnose = new ActionButton(Artwork.Diagnose);
    readonly Button reveal = new ActionButton(), copyPassword = new ActionButton();
    readonly Button generate = new ActionButton();
    readonly Label validationNote = new Label(), removeNote = new Label();
    readonly Timer clipboardTimer = new Timer { Interval = ClipboardMs };
    PrivateClipboard clipboard = new PrivateClipboard(new WindowsClipboard());
    // The clipboard's number while it holds the copied password, otherwise 0.
    uint copied;
    // Screen capture is leaving the window out.
    bool captureBlocked;
    // The code was asked for from the tray before the saved network was read.
    bool pendingQr;
    // The keep checkbox had focus when it was disabled to be changed.
    bool keepHadFocus;
    // The fields are being filled from Windows, so they aren't checked yet.
    bool filling;
    readonly TextBox ssid = new TextBox();
    readonly SecretTextBox password = new SecretTextBox();
    readonly ComboBox band = new ChoiceBox(), security = new ChoiceBox(), source = new ChoiceBox();
    readonly ChoiceBox autoOff = new ChoiceBox();
    readonly CheckBox keep = new CheckBox(), startup = new CheckBox(), notifyJoin = new CheckBox();
    // This session's devices, by MAC address, while the hotspot is on: every one seen and
    // those that joined since the alert started watching. Never logged or shown in alerts.
    readonly HashSet<string> seenClientMacs = new HashSet<string>(StringComparer.Ordinal);
    readonly HashSet<string> recentClientMacs = new HashSet<string>(StringComparer.Ordinal);
    bool seenClientsSeeded;
    // Notifications only while Windows would show them, and not more than one each 10 s.
    readonly NotificationGate.BalloonLimiter balloons;
    // Tests replace whether Windows accepts notifications now.
    internal Func<bool> AcceptsNotifications;
    // Commands from another copy, as from the command line; null when not listening.
    LocalCommandPipe commandPipe;
    readonly PictureBox qr = new PictureBox();
    readonly Button qrToggle = new ActionButton();
    readonly Timer secretTimer = new Timer { Interval = 30000 };
    readonly DeviceList clients = new DeviceList();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ToolStripMenuItem trayToggle = new ToolStripMenuItem();
    readonly ToolStripMenuItem trayStartup = new ToolStripMenuItem("Start at sign-&in");
    readonly Timer timer = new Timer { Interval = 3000 };
    Icon grey = DrawIcon(HotspotStatus.Off, UiLayout.SmallIconSize(UiLayout.SystemDpi));
    Icon green, red;
    readonly IWindows os;
    readonly TableLayoutPanel content = UiLayout.Column();
    readonly TableLayoutPanel header = UiLayout.Column(true), network = UiLayout.Column();
    readonly TableLayoutPanel fields = UiLayout.Column(true), join = UiLayout.Column(true);
    readonly TableLayoutPanel options = UiLayout.Column(true), devices = UiLayout.Column(true);
    readonly TableLayoutPanel heading = UiLayout.Column();
    readonly FlowLayoutPanel actions = new FlowLayoutPanel();
    readonly TableLayoutPanel signIn = UiLayout.Column();
    readonly PictureBox beacon = new PictureBox();
    readonly ToolTip tips = new ToolTip();
    readonly HotspotController hotspot;
    static readonly uint showMessage = RegisterWindowMessage("OneClickHotspot.Show.1");
    DiagnoseForm diagnoseForm;

    // Polls 3 s apart while watched or settling, 15 s apart when hidden and steady.
    internal const int FastPollMs = 3000, SlowPollMs = 15000;
    // How long a copied password stays on the clipboard.
    const int ClipboardMs = 60000;
    const int WM_POWERBROADCAST = 0x0218, PBT_APMSUSPEND = 0x0004,
        PBT_APMRESUMESUSPEND = 0x0007, PBT_APMRESUMEAUTOMATIC = 0x0012,
        PBT_POWERSETTINGCHANGE = 0x8013;
    static Guid displayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");

    bool exiting, saving, errorShown, refreshing, settingKeep;
    int configurationTicks, retheming, paceQueued;
    // The controller's count of connection changes when the connections were last read.
    long connectionChanges;
    // The hotspot settings Windows has, or null until they're read.
    AccessPoint saved;
    string shownMessage = "";
    // The state screen readers were last told.
    string announced;
    bool sizingQueued;
    bool? stacked;
    // The state the banner shows.
    Verdict shown = Verdict.Skipped;
    // The latest reads of the saved network, the connections and power saving; older
    // ones lose.
    int networkReads, sourceReads, keepReads, trayCopyGeneration;
    // The poll and reads shown when the window comes into sight, which later asks join.
    Task visibleRefresh;
    // Suspend, resume and power setting registrations for this window's handle.
    IntPtr suspendNotification, displayNotification;
    // Windows can report one wake several ways; those within 2 s are one.
    readonly Stopwatch powerWatch = Stopwatch.StartNew();
    long resumedMs = -10000;

    internal HotspotForm(IWindows platform = null, IClock clock = null, bool showTray = true)
    {
        SuspendLayout();
        // Building the nested, autosized tables otherwise remeasures all prior rows
        // every time another field is attached.
        var panels = new[] { content, network, header, heading, fields, join, options, signIn, devices };
        foreach (var panel in panels) { panel.SuspendLayout(); }
        os = platform ?? new WindowsPlatform();
        clock = clock ?? new SystemClock();
        hotspot = new HotspotController(os, clock);
        balloons = new NotificationGate.BalloonLimiter(clock,
            () => (AcceptsNotifications ?? NotificationGate.AcceptsNotifications)());
        Text = "One Click Hotspot";
        Font = UiLayout.Body;
        // Laid out at 96 DPI, then scaled to the display's.
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(808, 824);
        MinimumSize = new Size(460, 380);
        LogicalMinimumSize = MinimumSize;
        AutoScroll = true;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.CenterScreen;
        content.Padding = new Padding(18, 10, 18, 10);
        content.RowCount = 4;
        Controls.Add(content);

        header.ColumnCount = 2;
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Padding = new Padding(16, 10, 16, 10);
        header.Margin = new Padding(0, 0, 0, 8);
        heading.ColumnCount = 2;
        heading.ColumnStyles[0].SizeType = SizeType.AutoSize;
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        beacon.Size = new Size(56, 56);
        beacon.Margin = new Padding(0, 0, 12, 0);
        beacon.Anchor = AnchorStyles.Left;
        beacon.Paint += (s, e) => Theme.HotspotMark(e.Graphics, shown, beacon);
        status.Font = UiLayout.Title;
        UiLayout.Text(status, "Checking hotspot...");
        status.TextAlign = ContentAlignment.BottomLeft;
        UiLayout.Text(message, "Reading your Wi-Fi settings.");
        message.TextAlign = ContentAlignment.TopLeft;
        // Messages may name a page such as Network & internet.
        message.UseMnemonic = false;
        message.LiveSetting = AutomationLiveSetting.Polite;
        // The saved security and band, and when auto-off is due: no network name.
        UiLayout.Text(posture, "");
        posture.Font = UiLayout.Caption;
        posture.UseMnemonic = false;
        posture.Visible = false;
        heading.Controls.Add(beacon, 0, 0);
        heading.SetRowSpan(beacon, 3);
        heading.Controls.Add(status, 1, 0);
        heading.Controls.Add(message, 1, 1);
        heading.Controls.Add(posture, 1, 2);
        UiLayout.Button(toggle, "&Turn on", 140);
        UiLayout.Button(diagnose, "&Diagnose...", 128);
        toggle.Font = UiLayout.Strong;
        toggle.MinimumSize = new Size(140, 40);
        diagnose.MinimumSize = new Size(128, 40);
        toggle.Margin = new Padding(10, 2, 0, 2);
        diagnose.Margin = new Padding(0, 2, 0, 2);
        // Tab to the primary action first, then to Diagnose; right to left puts it
        // rightmost. Stacked under the status, they wrap when large text leaves no room
        // for both.
        actions.FlowDirection = FlowDirection.RightToLeft;
        actions.AutoSize = true;
        actions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        actions.Anchor = AnchorStyles.Right;
        actions.Margin = Padding.Empty;
        actions.WrapContents = false;
        actions.Controls.Add(toggle);
        actions.Controls.Add(diagnose);
        header.Controls.Add(heading, 0, 0);
        header.Controls.Add(actions, 1, 0);
        content.Controls.Add(header, 0, 0);

        fields.Padding = new Padding(16, 10, 16, 12);
        fields.Controls.Add(UiLayout.Heading("Network settings", Artwork.Settings));
        Fill(autoOff, new List<Choice>
        {
            new Choice { Id = "", Text = "Never" },
            new Choice { Id = "30", Text = "30 minutes" },
            new Choice { Id = "60", Text = "1 hour" },
            new Choice { Id = "120", Text = "2 hours" },
            new Choice { Id = "240", Text = "4 hours" }
        }, hotspot.AutoOffMinutes > 0 ?
            hotspot.AutoOffMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        foreach (var box in new ComboBox[] { band, security, source, autoOff })
        {
            box.FormattingEnabled = true;
            box.DropDownStyle = ComboBoxStyle.DropDownList;
            box.SelectedIndexChanged += (s, e) => Buttons();
            box.SelectedIndexChanged += (s, e) => tips.SetToolTip(box, box.Text);
            box.DropDown += (s, e) =>
            {
                // Sized for what's listed now; a newer list fills in without blocking.
                if (box == source) { _ = ReadSources(); }
                int width = box.Items.Cast<Choice>().Select(c =>
                    TextRenderer.MeasureText(c.Text, box.Font).Width).DefaultIfEmpty(0).Max();
                box.DropDownWidth = Math.Min(Screen.FromControl(this).WorkingArea.Width,
                    Math.Max(box.Width, width + SystemInformation.VerticalScrollBarWidth + 16));
            };
        }
        fields.Controls.Add(UiLayout.Field("&Network name (SSID)", ssid));
        var passwordField = UiLayout.Field("&Password", password);
        passwordField.ColumnCount = 3;
        passwordField.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        passwordField.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        passwordField.SetColumnSpan(passwordField.Controls[0], 2);
        passwordField.SetCellPosition(passwordField.Controls[1],
            new TableLayoutPanelCellPosition(0, 1));
        UiLayout.Button(generate, "&Generate", 88);
        generate.MinimumSize = new Size(88, 24);
        generate.Margin = new Padding(6, 0, 0, 4);
        generate.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        generate.AccessibleName = "Generate a new password";
        generate.Click += (s, e) => GeneratePassword();
        passwordField.Controls.Add(generate, 2, 0);
        password.UseSystemPasswordChar = true;
        password.OnCopy = CopyPassword;
        UiLayout.Button(reveal, "Show", 72);
        reveal.AccessibleName = "Show password";
        reveal.Margin = new Padding(8, 0, 0, 6);
        reveal.Dock = DockStyle.Fill;
        reveal.Click += (s, e) => SetPasswordVisible(password.UseSystemPasswordChar);
        UiLayout.Button(copyPassword, "Copy", 64);
        copyPassword.AccessibleName = "Copy password";
        copyPassword.Margin = new Padding(6, 0, 0, 6);
        copyPassword.Dock = DockStyle.Fill;
        copyPassword.Click += (s, e) => CopyPassword();
        tips.SetToolTip(copyPassword, "Copy password");
        clipboardTimer.Tick += (s, e) => ClearCopiedPassword();
        VisibleChanged += (s, e) =>
        {
            if (!Visible)
            {
                pendingQr = false;
                HideSecrets();
            }
            Pace();
        };
        Deactivate += (s, e) =>
        {
            pendingQr = false;
            HideSecrets();
        };
        secretTimer.Tick += (s, e) => HideSecrets();
        passwordField.Controls.Add(reveal, 1, 1);
        passwordField.Controls.Add(copyPassword, 2, 1);
        fields.Controls.Add(passwordField);
        var radioOptions = UiLayout.Column();
        radioOptions.ColumnCount = 2;
        radioOptions.ColumnStyles[0].Width = 50;
        radioOptions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var bandField = UiLayout.Field("&Band", band);
        bandField.Margin = new Padding(0, 0, 6, 0);
        var securityField = UiLayout.Field("Se&curity", security);
        securityField.Margin = new Padding(6, 0, 0, 0);
        radioOptions.Controls.Add(bandField, 0, 0);
        radioOptions.Controls.Add(securityField, 1, 0);
        fields.Controls.Add(radioOptions);
        fields.Controls.Add(UiLayout.Field("Connection to s&hare", source));
        UiLayout.Text(validationNote, "");
        validationNote.Font = UiLayout.Caption;
        validationNote.Margin = new Padding(0, 2, 0, 2);
        validationNote.LiveSetting = AutomationLiveSetting.Polite;
        validationNote.Visible = false;
        fields.Controls.Add(validationNote);
        UiLayout.Button(save, "&Save settings", 150);
        save.Margin = new Padding(0, 4, 0, 0);
        fields.Controls.Add(save);

        join.Padding = new Padding(16, 10, 16, 12);
        join.Dock = DockStyle.Fill;
        join.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        join.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        join.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        join.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var title = new Label { Font = UiLayout.Subtitle, TextAlign = ContentAlignment.MiddleCenter };
        UiLayout.Text(title, "Scan to join");
        join.Controls.Add(title);
        qr.Size = new Size(204, 204);
        qr.Anchor = AnchorStyles.None;
        qr.Margin = new Padding(0, 3, 0, 3);
        qr.SizeMode = PictureBoxSizeMode.CenterImage;
        qr.AccessibleName = "Wi-Fi QR code hidden";
        qr.Paint += (s, e) =>
        {
            if (qr.Image == null) { Artwork.PrivateCode(e.Graphics, qr.ClientRectangle); }
        };
        qr.SizeChanged += (s, e) => { if (qr.Image != null) { RenderQr(); } };
        UiLayout.Button(qrToggle, "Show &QR code", 148);
        qrToggle.Anchor = AnchorStyles.None;
        qrToggle.Margin = new Padding(0, 0, 0, 6);
        qrToggle.Enabled = false;
        qrToggle.Click += (s, e) => ToggleQr();
        UiLayout.Text(scan, "Waiting for network settings.");
        scan.TextAlign = ContentAlignment.MiddleCenter;
        scan.Font = UiLayout.Caption;
        join.Controls.Add(qr);
        join.Controls.Add(qrToggle);
        join.Controls.Add(scan);
        network.Controls.Add(fields, 0, 0);
        network.Controls.Add(join, 0, 1);
        network.Margin = new Padding(0, 0, 0, 8);
        content.Controls.Add(network, 0, 1);

        options.Padding = new Padding(16, 8, 16, 8);
        options.Margin = new Padding(0, 0, 0, 8);
        var idle = UiLayout.Column();
        keep.Text = "&Keep hotspot on with no devices";
        startup.Text = "Start at sign-&in and turn the hotspot on";
        notifyJoin.Text = "&Alert when a new device joins";
        foreach (var option in new[] { keep, startup, notifyJoin })
        {
            option.Font = UiLayout.Strong;
            option.AutoSize = true;
            option.Dock = DockStyle.Fill;
            option.Margin = new Padding(0, option == notifyJoin ? 6 : 0, 0, 2);
        }
        UiLayout.Text(keepNote, "Prevent Windows from turning it off when idle.");
        UiLayout.Text(startupNote, "Requires signing in to Windows.");
        UiLayout.Text(notifyJoinNote, "Shows a notification when an unseen device connects.");
        startupNote.Font = keepNote.Font = notifyJoinNote.Font = UiLayout.Caption;
        startupNote.Margin = keepNote.Margin = notifyJoinNote.Margin = new Padding(20, 0, 0, 0);
        var autoOffField = UiLayout.Field("Turn &off automatically", autoOff);
        autoOffField.Margin = new Padding(0, 6, 0, 0);
        autoOff.Margin = Padding.Empty;
        idle.Controls.Add(keep);
        idle.Controls.Add(keepNote);
        idle.Controls.Add(autoOffField);
        signIn.Controls.Add(startup);
        signIn.Controls.Add(startupNote);
        signIn.Controls.Add(notifyJoin);
        signIn.Controls.Add(notifyJoinNote);
        options.Controls.Add(idle, 0, 0);
        options.Controls.Add(signIn, 0, 1);
        content.Controls.Add(options, 0, 2);

        devices.Padding = new Padding(16, 8, 16, 10);
        devices.Controls.Add(count);
        clients.View = View.Details;
        clients.FullRowSelect = true;
        clients.AccessibleName = "Connected devices";
        clients.Columns.Add("Host name");
        clients.Columns.Add("IP address");
        clients.Columns.Add("MAC address");
        clients.Dock = DockStyle.Fill;
        clients.Height = (int)(74 * UiLayout.Scale);
        clients.MinimumSize = new Size(0, clients.Height);
        clients.Margin = Padding.Empty;
        clients.AccessibleDescription = DeviceList.Note;
        clients.KeyDown += (s, e) =>
        {
            if (e.KeyData == (Keys.Control | Keys.C))
            {
                CopyDevices();
                e.Handled = e.SuppressKeyPress = true;
            }
        };
        var deviceMenu = new ContextMenuStrip { Renderer = new MenuRenderer() };
        deviceMenu.Items.Add(new ToolStripMenuItem("&Copy", null, (s, e) => CopyDevices())
        {
            ShortcutKeyDisplayString = "Ctrl+C"
        });
        deviceMenu.Opening += (s, e) => e.Cancel = clients.SelectedItems.Count == 0;
        deviceMenu.HandleCreated += (s, e) => Theme.Apply(deviceMenu);
        clients.ContextMenuStrip = deviceMenu;
        // The scrollbar may change several times during a resize. Measure the final width.
        clients.HandleDestroyed += (s, e) => sizingQueued = false;
        clients.ClientSizeChanged += (s, e) =>
        {
            // AfterDpiScale sizes them once scaling ends.
            if (IsScalingDpi) { return; }
            if (!clients.IsHandleCreated) { SizeColumns(); return; }
            if (sizingQueued) { return; }
            sizingQueued = true;
            clients.BeginInvoke(new Action(() =>
            {
                try { SizeColumns(); }
                finally { sizingQueued = false; }
            }));
        };
        devices.Controls.Add(clients);
        UiLayout.Text(removeNote, "To remove every device, generate a new password and save.");
        removeNote.Font = UiLayout.Caption;
        removeNote.Margin = new Padding(0, 4, 0, 0);
        devices.Controls.Add(removeNote);
        devices.Dock = DockStyle.Fill;
        devices.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        devices.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        devices.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.Controls.Add(devices, 0, 3);
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        // Reserve the measured options row before allocating spare space to devices.
        // On short screens WinForms can otherwise collapse this row during DPI scaling.
        var optionRow = new RowStyle(SizeType.Absolute);
        content.RowStyles.Add(optionRow);
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.Layout += (s, e) =>
        {
            int width = content.ClientSize.Width - content.Padding.Horizontal;
            if (width <= 0) { return; }
            int height = options.GetPreferredSize(new Size(width, 0)).Height + options.Margin.Vertical;
            if (optionRow.Height != height) { optionRow.Height = height; }
        };
        network.SizeChanged += (s, e) =>
        {
            if (!IsScalingDpi) { ArrangeNetwork(); }
        };
        ArrangeNetwork();

        var menu = new ContextMenuStrip();
        menu.Items.Add("&Show", null, (s, e) => ShowWindow());
        trayToggle.Text = toggle.Text;
        menu.Items.Add(trayToggle);
        menu.Items.Add("Show &QR code", null, async (s, e) => await ShowQr());
        menu.Items.Add("Copy &password", null, async (s, e) => await CopyPasswordFromTray());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(trayStartup);
        menu.Items.Add("&Diagnose...", null, (s, e) => ShowDiagnose());
        // It may have been changed in Task Manager or Settings meanwhile.
        menu.Opening += (s, e) => ReadStartup();
        Activated += (s, e) => ReadStartup();
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("E&xit", null, (s, e) => { exiting = true; Close(); });
        // Drawn in the theme's colors rather than the Office-style gradients.
        menu.Renderer = new MenuRenderer();
        // Rounded once Windows has made it.
        menu.HandleCreated += (s, e) => Theme.Apply(menu);
        Theme.Read();
        Theme.Apply(menu);
        tray.ContextMenuStrip = menu;
        tray.Icon = grey;
        tray.Text = Text;
        tray.Visible = showTray;
        tray.MouseClick += async (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                await hotspot.Toggle();
            }
        };
        toggle.Click += async (s, e) => await hotspot.Toggle();
        trayToggle.Click += async (s, e) => await hotspot.Toggle();
        save.Click += async (s, e) => await SaveSettings();
        diagnose.Click += (s, e) => ShowDiagnose();
        ssid.TextChanged += (s, e) => Buttons();
        password.TextChanged += (s, e) => Buttons();
        keep.Click += async (s, e) => await SetKeep();
        startup.Click += (s, e) => SetStartup(startup.Checked);
        autoOff.SelectedIndexChanged += (s, e) =>
        {
            int.TryParse(Selected(autoOff), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int minutes);
            if (minutes != hotspot.AutoOffMinutes) { hotspot.SetAutoOffMinutes(minutes); }
        };
        notifyJoin.Checked = os.ReadSetting("notifyJoin") == "yes";
        hotspot.WatchClients = notifyJoin.Checked;
        notifyJoin.CheckedChanged += (s, e) => SetNotifyJoin(notifyJoin.Checked);
        trayStartup.Click += (s, e) => SetStartup(!trayStartup.Checked);
        timer.Tick += async (s, e) =>
        {
            // Out of sight, a steady hotspot is read every 15 seconds. A network change, or
            // anything else to watch, brings back a read every 3 seconds.
            if (refreshing) { return; }
            refreshing = true;
            try
            {
                hotspot.ShowsClients = Watched;
                await hotspot.Poll();
                if (IsDisposed) { return; }
                // The saved network rarely changes. Refresh immediately on activation
                // and after saves; otherwise read it at most every 30 seconds, when visible.
                // The connections are read again as soon as Windows says they changed.
                // Started in the tray, both wait until the window is shown.
                bool readConnections = hotspot.NetworkChanges != connectionChanges &&
                    !saving && Watched;
                bool readNetwork = Watched && (++configurationTicks >= 10 || networkReads == 0);
                if (readNetwork) { configurationTicks = 0; }
                await Task.WhenAll(readNetwork ? ReadNetwork() : Task.CompletedTask,
                    readConnections || readNetwork ? ReadConnections() : Task.CompletedTask);
            }
            finally
            {
                refreshing = false;
                Pace();
            }
        };
        Activated += async (s, e) =>
        {
            Pace();
            if (!saving)
            {
                await RefreshVisible();
            }
        };
        // Raised on a worker; one queued pace check covers a burst of changes.
        os.NetworkChanged += NetworkMoved;
        hotspot.Changed += Render;
        hotspot.Ask = text =>
        {
            ShowWindow();
            return Task.FromResult(MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) == DialogResult.Yes);
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += Woke;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += Rethemed;
        Buttons();
        // Only the app's own tray copy listens, never tests or an elevated copy: a command
        // from an unelevated process must not drive an administrator's instance.
        if (showTray && !os.IsAdmin())
        {
            try
            {
                commandPipe = LocalCommandPipe.Start(LocalCommandPipe.DefaultPipeName(),
                    HandlePipeCommandAsync);
            }
            catch (Exception ex) when (ex is Win32Exception || ex is IOException)
            {
                // Another copy may own the name; the window works without it.
            }
        }
        for (int i = panels.Length - 1; i >= 0; i--) { panels[i].ResumeLayout(true); }
        ResumeLayout(true);
    }

    // On the pipe's thread: the command runs on the window's, and the reply waits for it.
    Task<byte> HandlePipeCommandAsync(byte cmd)
    {
        if (!IsHandleCreated || IsDisposed) { return Task.FromResult(LocalCommandPipe.ReplyBusy); }
        var age = Stopwatch.StartNew();
        var done = new TaskCompletionSource<byte>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke((Action)(async () =>
            {
                try
                {
                    done.TrySetResult(IsDisposed || exiting || saving || hotspot.Busy ||
                        age.ElapsedMilliseconds >= LocalCommandPipe.CommandTimeoutMs ||
                        commandPipe?.CallerWaiting() != true ?
                        LocalCommandPipe.ReplyBusy : await hotspot.RunHeadlessCommand(cmd));
                }
                catch (Exception)
                {
                    // The caller is told it failed rather than left waiting.
                    done.TrySetResult(LocalCommandPipe.ReplyFailed);
                }
            }));
        }
        catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
        {
            return Task.FromResult(LocalCommandPipe.ReplyBusy);
        }
        return done.Task;
    }

    // The fallback for the window's own power messages, raised on another thread.
    void Woke(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        bool resume = e.Mode == Microsoft.Win32.PowerModes.Resume;
        if (!resume && e.Mode != Microsoft.Win32.PowerModes.Suspend || !IsHandleCreated ||
            IsDisposed)
        {
            return;
        }
        try
        {
            BeginInvoke((Action)(() =>
            {
                if (IsDisposed) { return; }
                if (resume) { PowerResumed(); }
                else { PowerSuspending(); }
            }));
        }
        catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
        {
        }
    }

    void PowerSuspending()
    {
        // Even a short second sleep needs its own resume.
        resumedMs = -10000;
        trayCopyGeneration++;
        // Nothing secret stays on screen or on the clipboard through the lock screen.
        HideSecrets();
        ClearCopiedPassword();
        hotspot.Suspending();
    }

    // On the window's thread. Windows reports one wake as resume-automatic, then
    // resume-suspend, then through SystemEvents; within 2 s they're one.
    void PowerResumed()
    {
        long now = powerWatch.ElapsedMilliseconds;
        if (now - resumedMs < 2000) { return; }
        resumedMs = now;
        // Devices rejoin after a wake; the next complete list is the new baseline.
        seenClientsSeeded = false;
        recentClientMacs.Clear();
        hotspot.Resumed();
        Pace();
    }

    // POWERBROADCAST_SETTING has the same GUID, DWORD length and data offsets on
    // x86, x64 and ARM64. Display state is a DWORD, not a pointer-sized value.
    void PowerSettingChanged(IntPtr setting)
    {
        var id = (Guid)Marshal.PtrToStructure(setting, typeof(Guid));
        if (id != displayState || Marshal.ReadInt32(setting, 16) != sizeof(int)) { return; }
        int value = Marshal.ReadInt32(setting, 20);
        // A monitor turning off alone isn't a suspend. Modern Standby can pause
        // desktop apps without a suspend message, so also watch for missed polls.
        if (value == 0) { hotspot.DisplayOff = true; }
        else if (value == 1 && hotspot.DisplayOff)
        {
            hotspot.DisplayOff = false;
            if (timer.Interval != FastPollMs) { timer.Interval = FastPollMs; }
        }
    }

    void NetworkMoved()
    {
        if (!IsHandleCreated || IsDisposed ||
            System.Threading.Interlocked.Exchange(ref paceQueued, 1) != 0)
        {
            return;
        }
        try
        {
            BeginInvoke((Action)(() =>
            {
                System.Threading.Interlocked.Exchange(ref paceQueued, 0);
                if (!IsDisposed) { Pace(); }
            }));
        }
        catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
        {
            System.Threading.Interlocked.Exchange(ref paceQueued, 0);
        }
    }

    // A tick every 3 s while the window is watched or the hotspot needs a quick look,
    // otherwise every 15 s. Changing the interval restarts a running timer, so a slow
    // timer that's needed sooner ticks 3 s from now.
    void Pace()
    {
        int interval = !Watched && hotspot.Steady ? SlowPollMs : FastPollMs;
        if (timer.Interval != interval) { timer.Interval = interval; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Disposing || IsDisposed || !IsHandleCreated) { return; }
        ApplyDisplayAffinity();
        if (!password.UseSystemPasswordChar || qr.Image != null) { ScanNote(); }
        // DEVICE_NOTIFY_WINDOW_HANDLE. Without these, Windows may say nothing of
        // Modern Standby, and the PowerModeChanged fallback stays.
        try
        {
            suspendNotification = RegisterSuspendResumeNotification(Handle, 0);
            displayNotification = RegisterPowerSettingNotification(Handle, ref displayState, 0);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        captureBlocked = false;
        UnregisterPower();
        base.OnHandleDestroyed(e);
    }

    void UnregisterPower()
    {
        if (suspendNotification != IntPtr.Zero)
        {
            UnregisterSuspendResumeNotification(suspendNotification);
            suspendNotification = IntPtr.Zero;
        }
        if (displayNotification != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(displayNotification);
            displayNotification = IntPtr.Zero;
        }
    }

    // Settings switched between light, dark and high contrast, or the accent color.
    void Rethemed(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (!IsHandleCreated || IsDisposed ||
            System.Threading.Interlocked.Exchange(ref retheming, 1) != 0)
        {
            return;
        }
        try
        {
            BeginInvoke((Action)(() =>
            {
                System.Threading.Interlocked.Exchange(ref retheming, 0);
                if (IsDisposed || !Theme.Read())
                {
                    return;
                }
                Restyle();
                if (diagnoseForm != null && !diagnoseForm.IsDisposed)
                {
                    diagnoseForm.Restyle();
                }
            }));
        }
        catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException)
        {
            System.Threading.Interlocked.Exchange(ref retheming, 0);
        }
    }

    // The theme as last read: the window's colors, the accent toggle, the banner's tint
    // and secondary text.
    void Restyle()
    {
        using var layout = LayoutBatch.Tree(this);
        Theme.Apply(this);
        Theme.Apply(tray.ContextMenuStrip);
        Theme.Apply(clients.ContextMenuStrip);
        content.BackColor = Theme.Page;
        fields.BackColor = join.BackColor = devices.BackColor = options.BackColor = Theme.Surface;
        clients.BorderStyle = Theme.HighContrast ? BorderStyle.FixedSingle : BorderStyle.None;
        header.BackColor = Theme.Tint(shown);
        foreach (var note in new[] { message, posture, scan, startupNote, keepNote, removeNote,
            notifyJoinNote })
        {
            note.ForeColor = Theme.Secondary;
        }
        validationNote.ForeColor = Theme.Signal(Verdict.Warn);
        beacon.Invalidate();
    }

    // An error nothing else caught. The app keeps running, as .NET's own error dialog
    // would let it. The first one is shown.
    void Crashed(Exception ex)
    {
        os.Log("Unexpected error: " + ex.GetType().Name);
        if (errorShown || IsDisposed)
        {
            return;
        }
        errorShown = true;
        ShowBalloon(true, "Something went wrong inside One Click Hotspot. " +
            "It's still running; Diagnose, then View log, shows what happened.",
            ToolTipIcon.Error);
    }

    // Every notification goes through here. They never name a network, device or address,
    // as Windows can show them on the lock screen.
    void ShowBalloon(bool isError, string text, ToolTipIcon icon)
    {
        if (exiting || string.IsNullOrEmpty(text) || !balloons.Allow(isError)) { return; }
        try
        {
            tray.ShowBalloonTip(isError ? 10000 : 5000, Text, text, icon);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        Restyle();
        base.OnLoad(e);
        UiLayout.FitToScreen(this);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        // Calculate from the final client height, including after WinForms scales
        // child minimum sizes during startup.
        if (content != null && content.MinimumSize.Height != ClientSize.Height)
        {
            content.MinimumSize = new Size(0, ClientSize.Height);
        }
        base.OnLayout(e);
    }

    protected override void BeforeDpiScale(int newDpi)
    {
        // OnLayout sets it again from the scaled client height.
        content.MinimumSize = Size.Empty;
    }

    // Sizes from their 96 DPI values, so moving between monitors doesn't add up rounding.
    protected override void AfterDpiScale(int newDpi)
    {
        Size At(int width, int height) => new Size(UiLayout.ScalePixels(width, newDpi),
            UiLayout.ScalePixels(height, newDpi));
        beacon.Size = At(56, 56);
        int list = UiLayout.ScalePixels((int)(74 * UiLayout.Scale), newDpi);
        clients.Height = list;
        clients.MinimumSize = new Size(0, list);
        toggle.MinimumSize = At(140, 40);
        diagnose.MinimumSize = At(128, 40);
        save.MinimumSize = At(150, 32);
        reveal.MinimumSize = At(72, 32);
        copyPassword.MinimumSize = At(64, 32);
        generate.MinimumSize = At(88, 24);
        qrToggle.MinimumSize = At(148, 32);
        var buttonPadding = new Padding(UiLayout.ScalePixels(10, newDpi),
            UiLayout.ScalePixels(1, newDpi), UiLayout.ScalePixels(10, newDpi),
            UiLayout.ScalePixels(1, newDpi));
        foreach (var button in new[] { toggle, diagnose, save, reveal, copyPassword, generate,
            qrToggle })
        {
            button.Padding = buttonPadding;
        }
        startupNote.Margin = keepNote.Margin = notifyJoinNote.Margin =
            new Padding(UiLayout.ScalePixels(20, newDpi), 0, 0, 0);
        // A shown code is drawn again at the new size, sharp at this DPI.
        var code = At(204, 204);
        if (qr.Size != code) { qr.Size = code; }
        else if (qr.Image != null) { RenderQr(); }
        stacked = null;
        ArrangeNetwork();
        SizeColumns();
        RedrawIcons(UiLayout.SmallIconSize(newDpi));
    }

    // The tray and window icons at a new size; the old ones go once nothing shows them.
    void RedrawIcons(int size)
    {
        if (grey.Width == size) { return; }
        Icon oldGrey = grey, oldGreen = green, oldRed = red;
        var state = tray.Icon == oldGreen ? HotspotStatus.On :
            tray.Icon == oldRed ? HotspotStatus.Error : HotspotStatus.Off;
        bool windowIcon = Icon == tray.Icon;
        grey = DrawIcon(HotspotStatus.Off, size);
        green = red = null;
        tray.Icon = StateIcon(state);
        if (windowIcon) { Icon = tray.Icon; }
        oldGrey.Dispose();
        oldGreen?.Dispose();
        oldRed?.Dispose();
    }

    // As it's shown, each panel lays out the whole window again; held, it's laid out once.
    protected override void SetVisibleCore(bool value)
    {
        using var layout = new LayoutBatch(content);
        base.SetVisibleCore(value);
    }

    void ArrangeNetwork()
    {
        int gap = Math.Max(8, Font.Height * 2 / 3);
        // Large text can make the button wider than the code.
        int tile = Math.Max(qr.Width, qrToggle.PreferredSize.Width) + join.Padding.Horizontal +
            gap;
        bool narrow = network.ClientSize.Width < tile + Font.Height * 20;
        if (stacked == narrow && (narrow || network.ColumnStyles[1].Width == tile))
        {
            return;
        }
        stacked = narrow;
        // Move each pair together, so a narrow window keeps the main action,
        // the whole QR code and both checkbox labels in reach.
        void Pair(TableLayoutPanel panel, Control second, ColumnStyle style)
        {
            panel.SuspendLayout();
            panel.ColumnCount = narrow ? 1 : 2;
            panel.RowCount = narrow ? 2 : 1;
            panel.ColumnStyles.Clear();
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,
                !narrow && style.SizeType == SizeType.Percent ? 50 : 100));
            if (!narrow) { panel.ColumnStyles.Add(style); }
            panel.SetCellPosition(second, new TableLayoutPanelCellPosition(narrow ? 0 : 1,
                narrow ? 1 : 0));
            second.Margin = narrow ? new Padding(0, gap, 0, 0) : new Padding(gap, 0, 0, 0);
            panel.ResumeLayout(true);
        }
        Pair(network, join, new ColumnStyle(SizeType.Absolute, tile));
        Pair(options, signIn, new ColumnStyle(SizeType.Percent, 50));
        header.SuspendLayout();
        header.SetCellPosition(actions, new TableLayoutPanelCellPosition(narrow ? 0 : 1,
            narrow ? 1 : 0));
        header.SetColumnSpan(heading, narrow ? 2 : 1);
        header.SetColumnSpan(actions, narrow ? 2 : 1);
        actions.Margin = narrow ? new Padding(0, gap, 0, 0) : new Padding(gap, 0, 0, 0);
        actions.Anchor = narrow ? AnchorStyles.None : AnchorStyles.Right;
        actions.WrapContents = narrow;
        header.ResumeLayout(true);
    }

    void SizeColumns()
    {
        if (clients.IsDisposed || clients.Columns.Count != 3) { return; }
        // Exactly the list's width, so the headings show no empty column after them.
        int width = Math.Max(3, clients.ClientSize.Width);
        int padding = clients.Font.Height;
        // The addresses fit their text, and the name takes what's left.
        int Fit(int column) => clients.Items.Cast<ListViewItem>()
            .Select(item => item.SubItems[column].Text)
            .Concat(new[] { clients.Columns[column].Text })
            .Max(text => TextRenderer.MeasureText(text, clients.Font).Width) + padding;
        int address = Fit(1), mac = Fit(2);
        int name = Math.Max(width - address - mac,
            Math.Min(width / 3, clients.Font.Height * 8));
        if (address + mac > width - name)
        {
            // Too narrow for both: they share what's left in proportion.
            address = (width - name) * address / (address + mac);
        }
        void SetWidth(int column, int value)
        {
            if (clients.Columns[column].Width != value) { clients.Columns[column].Width = value; }
        }
        SetWidth(0, name);
        SetWidth(1, address);
        SetWidth(2, width - name - address);
    }

    void SetPasswordVisible(bool show)
    {
        if (password.UseSystemPasswordChar == !show) { return; }
        if (show) { ProtectDisplay(); }
        password.UseSystemPasswordChar = !show;
        reveal.Text = show ? "Hide" : "Show";
        reveal.AccessibleName = reveal.Text + " password";
        if (show) { secretTimer.Start(); }
        else if (qr.Image == null) { secretTimer.Stop(); }
        if (!show) { ApplyDisplayAffinity(); }
        ScanNote();
    }

    void ProtectDisplay()
    {
        if (!IsHandleCreated) { return; }
        // WDA_EXCLUDEFROMCAPTURE, or WDA_MONITOR on older systems.
        captureBlocked = SetWindowDisplayAffinity(Handle, 0x11) ||
            SetWindowDisplayAffinity(Handle, 0x1);
    }

    // Screenshots, recordings and screen sharing leave the window out while it shows the
    // password or the QR code. Windows before 10 version 2004 can only blacken it.
    void ApplyDisplayAffinity()
    {
        if (!IsHandleCreated) { return; }
        if (password.UseSystemPasswordChar && qr.Image == null)
        {
            // Painted over first, so the last frame with a secret isn't what's captured.
            password.Update();
            qr.Update();
            SetWindowDisplayAffinity(Handle, 0);
            captureBlocked = false;
        }
        else { ProtectDisplay(); }
    }

    // The QR code contains the same password as the text box. Do not
    // generate it during background refreshes or keep its bitmap when hidden.
    void HideSecrets()
    {
        secretTimer.Stop();
        SetPasswordVisible(false);
        HideQr();
        ApplyDisplayAffinity();
    }

    void HideQr(bool redrawing = false)
    {
        var old = qr.Image;
        if (old == null) { return; }
        qr.Image = null;
        old.Dispose();
        qr.AccessibleName = "Wi-Fi QR code hidden";
        qrToggle.Text = "Show &QR code";
        if (!redrawing)
        {
            if (password.UseSystemPasswordChar) { secretTimer.Stop(); }
            ApplyDisplayAffinity();
        }
        ScanNote();
    }

    void ToggleQr()
    {
        if (qr.Image != null) { HideQr(); }
        else if (qrToggle.Enabled) { RenderQr(); }
    }

    void RenderQr()
    {
        if (saved == null || string.IsNullOrEmpty(saved.Ssid) ||
            string.IsNullOrEmpty(saved.Passphrase) ||
            qr.ClientSize.Width <= 0 || qr.ClientSize.Height <= 0)
        {
            HideQr();
            return;
        }
        HideQr(redrawing: true);
        try
        {
            int pixels = Math.Min(4096, Math.Min(qr.ClientSize.Width, qr.ClientSize.Height));
            var image = WifiQr.Render(saved.Ssid, saved.Passphrase, saved.Security, pixels);
            ProtectDisplay();
            qr.Image = image;
        }
        catch (Win32Exception)
        {
            scan.Text = "QR code unavailable. Use the password to join.";
            // A code redrawn before may have been showing.
            ApplyDisplayAffinity();
            return;
        }
        qrToggle.Text = "Hide &QR code";
        qr.AccessibleName = "Scan to join the saved Wi-Fi network";
        secretTimer.Start();
        ScanNote();
    }

    void ScanNote()
    {
        string hidden = captureBlocked ? " Hidden from screen capture." : "";
        if (qr.Image != null)
        {
            scan.Text = (NetworkEdited() ? "The code still uses your saved settings." :
                "Point your phone’s camera at the code to join this network.") + hidden;
        }
        else if (saved != null)
        {
            scan.Text = "Hides after 30 seconds." + hidden;
        }
    }

    // Kept out of clipboard history and the cloud clipboard, and taken back after a minute.
    void CopyPassword()
    {
        if (CopySecret(password.Text))
        {
            scan.Text = "Password copied. It's cleared from the clipboard in 60 seconds.";
        }
        else
        {
            scan.Text = "The password wasn't copied: the clipboard is busy. Try again.";
        }
        copyPassword.AccessibilityObject.RaiseAutomationNotification(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent, scan.Text);
    }

    bool CopySecret(string secret)
    {
        uint sequence = clipboard.Copy(Handle, secret, secret: true);
        if (sequence == 0) { return false; }
        copied = sequence;
        clipboardTimer.Stop();
        clipboardTimer.Interval = ClipboardMs;
        clipboardTimer.Start();
        return true;
    }

    // From the tray, without showing the window or the password: the saved one, or one
    // read for this copy only.
    async Task CopyPasswordFromTray()
    {
        int generation = ++trayCopyGeneration;
        string secret = saved?.Passphrase;
        if (string.IsNullOrEmpty(secret))
        {
            try
            {
                secret = (await os.ReadAsync(() => os.ReadAccessPoint(AccessPointRead.Credentials))).Passphrase;
            }
            catch (Exception)
            {
                // Windows didn't answer; said below.
                secret = null;
            }
        }
        if (IsDisposed || generation != trayCopyGeneration) { return; }
        if (!string.IsNullOrEmpty(secret) && CopySecret(secret))
        {
            ShowBalloon(false, "Password copied. It's cleared from the clipboard in 60 seconds.",
                ToolTipIcon.Info);
        }
        else
        {
            ShowBalloon(true, "The password wasn't copied. Try again.", ToolTipIcon.Warning);
        }
    }

    // A new random password in the box, not saved, shown or used by the code until saved.
    void GeneratePassword()
    {
        HideSecrets();
        password.Text = PasswordGenerator.Create();
        password.ClearUndo();
        generate.AccessibilityObject.RaiseAutomationNotification(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent, "New password generated. Not saved yet.");
    }

    // Unless something else was copied since. While another program holds the clipboard,
    // it's tried again each second.
    void ClearCopiedPassword()
    {
        if (copied == 0) { return; }
        if (clipboard.Clear(copied))
        {
            copied = 0;
            clipboardTimer.Stop();
        }
        else
        {
            clipboardTimer.Interval = 1000;
        }
    }

    void CopyDevices()
    {
        if (clients.SelectedItems.Count > 0)
        {
            clipboard.Copy(Handle, DeviceList.CopyText(
                clients.SelectedItems.Cast<ListViewItem>()), secret: false);
        }
    }

    // From the tray: the window, with the code as soon as the saved network is read.
    async Task ShowQr()
    {
        ShowWindow();
        pendingQr = saved == null;
        if (!pendingQr) { RevealQr(); }
        // Windows can show the window without activating it. In that case no
        // activation handler started the first read.
        else if (!saving && (visibleRefresh == null || visibleRefresh.IsCompleted))
        {
            await ReadNetwork();
        }
    }

    void RevealQr()
    {
        if (qr.Image == null) { RenderQr(); }
        ScrollControlIntoView(qr);
    }

    // On screen: not in the tray or minimized.
    bool Watched => Visible && WindowState != FormWindowState.Minimized;

    async Task Initialize(bool atLogin)
    {
        os.Log("Started " + Support.About(os) + (atLogin ? ", at sign-in." : "."));
        ReadStartup();
        timer.Start();
        // Together, on workers: the window paints and responds meanwhile. Activation has
        // started reading the saved network and connections, which this joins, unless
        // Windows didn't activate the window; in the tray they wait until it's shown.
        var start = atLogin ? hotspot.TurnOnAtSignIn() : hotspot.Poll();
        await (visibleRefresh != null && !visibleRefresh.IsCompleted ?
            Task.WhenAll(start, visibleRefresh) :
            Visible && networkReads == 0 ? RefreshVisible(start) : start);
        Pace();
    }

    // Polls, and reads the saved network and connections at the same time. Asked again
    // while it runs, as by activation and startup together, it's joined, not repeated.
    Task RefreshVisible(Task poll = null)
    {
        if (visibleRefresh != null && !visibleRefresh.IsCompleted)
        {
            return visibleRefresh;
        }
        configurationTicks = 0;
        // Out of sight, the devices weren't listed.
        hotspot.ShowsClients = true;
        visibleRefresh = Task.WhenAll(poll ?? hotspot.Poll(), ReadNetwork(), ReadConnections());
        return visibleRefresh;
    }

    void ReadStartup()
    {
        try
        {
            startup.Checked = trayStartup.Checked = os.StartsAtSignIn();
            startup.Enabled = trayStartup.Enabled = true;
            startupNote.Text = startup.Checked ? "Starts in the tray after you sign in." :
                "Share automatically after signing in to Windows.";
        }
        catch (Exception)
        {
            startup.Enabled = trayStartup.Enabled = false;
            startupNote.Text = "Windows didn't let the app read your startup setting.";
        }
    }

    void SetStartup(bool on)
    {
        hotspot.SetStartup(on);
        ReadStartup();
    }

    // On a worker; a change the user is making meanwhile wins.
    async Task ReadKeep()
    {
        int read = ++keepReads;
        bool? powerSaving;
        try
        {
            powerSaving = await os.ReadAsync(() => os.PowerSaving());
        }
        catch (Exception)
        {
            // The hotspot service can't say right now.
            powerSaving = null;
        }
        if (read != keepReads || IsDisposed || settingKeep)
        {
            return;
        }
        keep.Enabled = powerSaving.HasValue;
        keep.Checked = powerSaving == false;
        // Back to the checkbox focus was moved off, unless the user has moved since.
        if (keepHadFocus)
        {
            keepHadFocus = false;
            if (keep.Enabled && ActiveControl == toggle) { ActiveControl = keep; }
        }
    }

    async Task SetKeep()
    {
        // Disabling a focused control hands focus to the next one, so it waits on the
        // main button meanwhile.
        keepHadFocus = ActiveControl == keep;
        if (keepHadFocus) { ActiveControl = toggle; }
        keep.Enabled = false;
        settingKeep = true;
        try { await hotspot.SetPowerSaving(!keep.Checked); }
        finally { settingKeep = false; }
        await ReadKeep();
    }

    // Both can change without the window hearing of it, and a list with one choice, or a
    // checkbox Windows couldn't read, is disabled, so the user can't refresh them. A
    // choice not saved yet stays selected.
    Task ReadConnections()
    {
        connectionChanges = hotspot.NetworkChanges;
        return Task.WhenAll(settingKeep ? Task.CompletedTask : ReadKeep(), ReadSources());
    }

    // On a worker, as Windows takes a moment to answer.
    async Task ReadNetwork()
    {
        int read = ++networkReads;
        AccessPoint ap;
        try
        {
            ap = await os.ReadAsync(() => os.ReadAccessPoint());
        }
        catch (Exception)
        {
            // No connection to read it through yet; the next tick tries again. The code
            // and copy, from settings that may be stale, wait for it; edits stay.
            if (read == networkReads && !IsDisposed)
            {
                HideSecrets();
                if (!NetworkEdited())
                {
                    saved = null;
                    filling = true;
                    password.Text = "";
                    password.ClearUndo();
                    filling = false;
                    Buttons();
                }
            }
            return;
        }
        // A newer read, such as the one after a save, wins.
        if (read != networkReads || IsDisposed)
        {
            return;
        }
        if (saved != null && ap.Ssid == saved.Ssid && ap.Passphrase == saved.Passphrase &&
            ap.Band == saved.Band && ap.Security == saved.Security &&
            (ap.Bands ?? Array.Empty<string>()).SequenceEqual(saved.Bands ?? Array.Empty<string>()) &&
            (ap.Securities ?? Array.Empty<string>()).SequenceEqual(saved.Securities ?? Array.Empty<string>()))
        {
            return;
        }
        // What the user is typing stays until it's saved.
        bool editing = NetworkEdited();
        HideSecrets();
        saved = ap;
        if (!editing)
        {
            // Half filled in, the fields could look wrong.
            filling = true;
            ssid.Text = ap.Ssid;
            password.Text = ap.Passphrase;
            Fill(band, BandChoices(ap), ap.Band);
            Fill(security, SecurityChoices(ap), ap.Security);
            filling = false;
        }
        Buttons();
        if (pendingQr)
        {
            pendingQr = false;
            RevealQr();
        }
    }

    // On a worker, also as the list opens: it shows what it has, then what's read.
    async Task ReadSources()
    {
        int read = ++sourceReads;
        (IReadOnlyList<SourceInfo> List, string Internet) sources;
        try
        {
            sources = await os.ReadAsync(() =>
            {
                var list = os.Sources();
                return (list, list.Count(s => s.Internet) > 1 ? os.InternetSourceId() : null);
            });
        }
        catch (Exception)
        {
            // Windows can't list them while a driver resets; the list stays as it was.
            return;
        }
        if (read != sourceReads || IsDisposed)
        {
            return;
        }
        string chosen = hotspot.ChosenSource;
        var choices = SourceChoices(sources.List, sources.Internet, chosen);
        // An unchanged list isn't refilled, so an open list and its selection stay put.
        if (choices.Count != source.Items.Count || choices.Where((c, i) =>
            !(source.Items[i] is Choice item) || item.Id != c.Id || item.Text != c.Text).Any())
        {
            Fill(source, choices, source.Items.Count > 0 ? Selected(source) : chosen);
        }
        Buttons();
    }

    async Task SaveSettings()
    {
        bool saveNetwork = NetworkEdited();
        bool passwordChanged = saveNetwork && password.Text != (saved.Passphrase ?? "");
        int devices = hotspot.DeviceCount;
        if (passwordChanged && hotspot.Status == HotspotStatus.On && devices > 0 &&
            hotspot.Ask != null && !await hotspot.Ask("Save the new password? " + devices +
                (devices == 1 ? " connected device" : " connected devices") +
                " will disconnect and must rejoin with the new password."))
        {
            return;
        }
        // Disabling the fields would hand focus to whatever is next, so it waits on the
        // main button and comes back to the name.
        bool typing = fields.Contains(ActiveControl);
        if (typing) { ActiveControl = toggle; }
        try
        {
            saving = true;
            Buttons();
            string problem = null;
            try
            {
                if (SourceEdited())
                {
                    problem = await hotspot.ChooseSource(Selected(source));
                }
                if (saveNetwork)
                {
                    problem = await hotspot.SaveNetwork(ssid.Text, password.Text,
                        SelectedBand(), Selected(security)) ?? problem;
                }
            }
            finally
            {
                saving = false;
                Buttons();
            }
            if (problem == null || saveNetwork && hotspot.LastNetworkWriteVerified)
            {
                // Shows what Windows has now, such as WPA2 where WPA3 wasn't supported.
                saved = null;
                // A copied old password no longer joins.
                if (passwordChanged) { ClearCopiedPassword(); }
            }
            await ReadNetwork();
            await ReadSources();
            Buttons();
        }
        finally
        {
            if (typing && ActiveControl == toggle && ssid.Enabled) { ActiveControl = ssid; }
        }
    }

    string SelectedBand() => string.IsNullOrEmpty(saved?.Band) ? null : Selected(band);

    bool NetworkEdited() => saved != null && (ssid.Text != (saved.Ssid ?? "") ||
        password.Text != (saved.Passphrase ?? "") ||
        (!string.IsNullOrEmpty(saved.Band) && SelectedBand() != saved.Band) ||
        Selected(security) != saved.Security);

    bool SourceEdited() => source.Items.Count > 0 && Selected(source) != hotspot.ChosenSource;

    void Buttons()
    {
        ssid.Enabled = password.Enabled = saved != null && !saving;
        band.Enabled = ssid.Enabled && !string.IsNullOrEmpty(saved.Band) && band.Items.Count > 1;
        reveal.Enabled = copyPassword.Enabled = qrToggle.Enabled = generate.Enabled =
            password.Enabled;
        Posture();
        if (saving) { HideSecrets(); }
        security.Enabled = ssid.Enabled && security.Items.Count > 1;
        source.Enabled = !saving && source.Items.Count > 1;
        // A connection-only save never submits the saved credentials to Windows.
        bool editing = !filling && NetworkEdited();
        string invalid = !editing ? null :
            HotspotController.NetworkProblem(ssid.Text, password.Text) ??
            (SelectedBand() == "SixGigahertz" && Selected(security) != null &&
                    Selected(security) != "Wpa3" ?
                "The 6 GHz band needs WPA3 security. Choose WPA3, or another band." : null);
        // Only on a change, so a read that changes nothing doesn't lay out the window.
        if (validationNote.Text != (invalid ?? ""))
        {
            validationNote.Text = invalid ?? "";
            validationNote.Visible = invalid != null;
            if (clients.Height > clients.MinimumSize.Height)
            {
                clients.Height = clients.MinimumSize.Height;
            }
        }
        SaveLabel();
        UpdateTrayText();
        bool canSave = !saving && !filling && invalid == null && (editing || SourceEdited());
        // As in SaveSettings, focus mustn't fall to the next control.
        if (!canSave && ActiveControl == save) { ActiveControl = ssid.Enabled ? (Control)ssid : toggle; }
        save.Enabled = canSave;
        ScanNote();
    }

    void SaveLabel()
    {
        bool restarts = hotspot.TurnsOff;
        string label = restarts ? "&Save and restart" : "&Save settings";
        if (save.Text != label)
        {
            save.Text = label;
            tips.SetToolTip(save, restarts ?
                "Saving restarts the hotspot, which briefly disconnects devices." : "");
        }
    }

    static void Fill(ComboBox box, List<Choice> choices, string selected)
    {
        box.Items.Clear();
        box.Items.AddRange(choices.ToArray());
        box.SelectedItem = choices.FirstOrDefault(c => c.Id == selected) ??
            choices.FirstOrDefault();
    }

    static string Selected(ComboBox box) => (box.SelectedItem as Choice)?.Id;

    // The bands the adapter supports, or the usual ones when Windows can't say, and the
    // one set now.
    internal static List<Choice> BandChoices(AccessPoint ap)
    {
        if (string.IsNullOrEmpty(ap.Band)) { return new List<Choice>(); }
        var supported = ap.Bands ?? Array.Empty<string>();
        var bands = supported.Length > 0 ? supported :
            new[] { "Auto", "TwoPointFourGigahertz", "FiveGigahertz" };
        return bands.Union(new[] { ap.Band }).Select(b =>
        {
            string name = Diagnostics.BandName(b);
            return new Choice
            {
                Id = b,
                Text = char.ToUpperInvariant(name[0]) + name.Substring(1) +
                    (supported.Length == 0 || supported.Contains(b) ? "" : " (not supported)")
            };
        }).ToList();
    }

    // The security types the adapter supports and the one set now; none before
    // Windows 11, which can't say.
    internal static List<Choice> SecurityChoices(AccessPoint ap) =>
        ap.Securities.Union(ap.Security == null ? new string[0] : new[] { ap.Security })
            .Select(s => new Choice
            {
                Id = s,
                Text = Diagnostics.SecurityName(s) +
                    (ap.Securities.Contains(s) ? "" : " (not supported)")
            }).ToList();

    // Automatic first, naming what it shares now, then each connection with what makes
    // it a poor choice. A remembered choice that isn't connected stays listed.
    internal static List<Choice> SourceChoices(IReadOnlyList<SourceInfo> sources,
        string internetId, string chosen)
    {
        var now = HotspotController.Pick(sources, internetId, null);
        var choices = new List<Choice>
        {
            new Choice { Text = "Automatic" + (now == null ? "" : ": " + now.Label) }
        };
        choices.AddRange(sources.Select(s => new Choice
        {
            Id = s.Id,
            Text = s.Label + (s.Hardware ? "" : ", a VPN or virtual adapter") +
                (s.Internet ? "" : ", no internet")
        }));
        if (chosen != null && sources.All(s => s.Id != chosen))
        {
            choices.Add(new Choice
            {
                Id = chosen,
                Text = "Your earlier choice, not connected now"
            });
        }
        return choices;
    }

    void Render()
    {
        using var layout = new LayoutBatch(content, header);
        var now = hotspot.Status;
        status.Text = now == HotspotStatus.On ? "Hotspot is on" :
            hotspot.WaitSeconds > 0 ? "Waiting for internet: " + hotspot.WaitSeconds + " s" :
            now == HotspotStatus.Starting ? "Turning on..." :
            now == HotspotStatus.Stopping ? "Turning off..." :
            now == HotspotStatus.Checking ? "Checking the hotspot..." :
            now == HotspotStatus.Error ? "Hotspot problem" : "Hotspot is off";
        toggle.Text = trayToggle.Text = hotspot.TurnsOff ? "&Turn off" : "&Turn on";
        SaveLabel();
        tray.Icon = Icon = StateIcon(now);
        var verdict = now == HotspotStatus.On ? Verdict.Pass : now == HotspotStatus.Error ?
            Verdict.Fail : hotspot.WaitSeconds > 0 ? Verdict.Warn : Verdict.Skipped;
        // Only on a change, so unchanged polls don't repaint.
        if (verdict != shown)
        {
            shown = verdict;
            header.BackColor = Theme.Tint(shown);
            beacon.Invalidate();
        }
        // The saved band and security only, as read while the window was shown: no network
        // name or password, and no read just for this.
        UpdateTrayText();
        // Once per change of state, not at each step of the countdown.
        string state = hotspot.WaitSeconds > 0 ? "Waiting" : status.Text;
        if (state != announced)
        {
            announced = state;
            status.AccessibilityObject.RaiseAutomationNotification(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent,
                status.Text);
        }
        if (hotspot.Message != shownMessage)
        {
            shownMessage = hotspot.Message;
            if (shownMessage.Length > 0)
            {
                // The time last, so screen readers say what happened first.
                message.Text = shownMessage + " (" + DateTime.Now.ToShortTimeString() + ")";
            }
            // Only when the message changes, so a repeated problem doesn't nag. Notifications
            // leave out connection names, as Windows can show them on the lock screen.
            if (!Visible && !exiting && shownMessage.Length > 0)
            {
                ShowBalloon(now == HotspotStatus.Error, BalloonText(shownMessage),
                    now == HotspotStatus.Error ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
        }
        if (shownMessage.Length == 0)
        {
            message.Text = now == HotspotStatus.On ? "Nearby devices can join over Wi-Fi." :
                hotspot.WaitSeconds > 0 ? "Sharing will start when a connection is available." :
                now == HotspotStatus.Error ? "Choose Diagnose to check for a fix." :
                now == HotspotStatus.Checking ? "Reading your Wi-Fi settings." :
                now == HotspotStatus.Starting ? "Starting Wi-Fi sharing." :
                now == HotspotStatus.Stopping ? "Disconnecting nearby devices." :
                "Share this PC’s internet connection over Wi-Fi.";
        }
        Posture();
        WatchJoins();
        SetRows();
        // A click, a change in progress or a wake needs a quick look.
        Pace();
    }

    void UpdateTrayText()
    {
        string tip = TrayTooltip.Format(hotspot.Status,
            saved == null ? null : Diagnostics.BandName(saved.Band),
            saved?.Security == null ? null : Diagnostics.SecurityName(saved.Security),
            hotspot.DeviceCount, hotspot.MaxClients,
            hotspot.AutoOffAt?.ToLocalTime().ToShortTimeString());
        if (tray.Text != tip) { tray.Text = tip; }
    }

    static string BalloonText(string text) =>
        text.StartsWith("The internet connection changed, so the hotspot now shares ", StringComparison.Ordinal) ?
            "The internet connection changed, so the hotspot switched connections." :
        text.StartsWith("The hotspot stayed off, so it won't use ", StringComparison.Ordinal) ?
            "The hotspot stayed off so it won't use a metered connection." :
        text.StartsWith("The hotspot didn't turn on.", StringComparison.Ordinal) ?
            "The hotspot didn't turn on. Open One Click Hotspot for details." :
        text;

    // Under the status: the saved security and band, a stronger security the adapter
    // offers, and when auto-off is due. Hidden until the settings are read.
    void Posture()
    {
        var parts = new List<string>();
        if (saved != null)
        {
            if (saved.Security != null) { parts.Add(Diagnostics.SecurityName(saved.Security)); }
            string band = Diagnostics.BandName(saved.Band);
            if (!string.IsNullOrEmpty(band))
            {
                parts.Add(char.ToUpperInvariant(band[0]) + band.Substring(1));
            }
            if (saved.Security == "Wpa2" &&
                saved.Securities.Any(s => s == "Wpa3" || s == "Wpa3TransitionMode"))
            {
                parts.Add("WPA3 available");
            }
        }
        if (hotspot.Status == HotspotStatus.On && hotspot.AutoOffAt is DateTime at)
        {
            parts.Add("Turns off at " + at.ToLocalTime().ToShortTimeString());
        }
        string text = string.Join(" · ", parts);
        // Only on a change, so unchanged polls don't lay out the header.
        if (posture.Text != text)
        {
            posture.Text = text;
            posture.Visible = posture.Text.Length > 0;
            if (clients.Height > clients.MinimumSize.Height)
            {
                clients.Height = clients.MinimumSize.Height;
            }
        }
    }

    // The new-device alert, for this session only. The first complete list after it's
    // turned on, the hotspot comes on or the PC wakes is taken as known, silently; later
    // arrivals make one alert together that says how many, never which.
    void WatchJoins()
    {
        if (hotspot.Status != HotspotStatus.On)
        {
            seenClientMacs.Clear();
            recentClientMacs.Clear();
            seenClientsSeeded = false;
            return;
        }
        if (!notifyJoin.Checked || !hotspot.ClientsComplete) { return; }
        var macs = hotspot.Clients.Select(c => ClientSanitizer.CanonicalMac(c.Mac))
            .Where(mac => mac != null).ToList();
        if (!seenClientsSeeded)
        {
            seenClientMacs.UnionWith(macs);
            seenClientsSeeded = true;
            return;
        }
        int joined = 0;
        foreach (string mac in macs)
        {
            if (seenClientMacs.Add(mac))
            {
                recentClientMacs.Add(mac);
                joined++;
            }
        }
        if (joined > 0)
        {
            ShowBalloon(false, joined == 1 ? "A new device joined your hotspot." :
                joined + " new devices joined your hotspot.", ToolTipIcon.Info);
        }
    }

    void SetNotifyJoin(bool on)
    {
        try
        {
            os.WriteSetting("notifyJoin", on ? "yes" : null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException ||
            ex is System.Security.SecurityException)
        {
            // Kept for this session; Windows didn't let it be saved.
        }
        hotspot.WatchClients = on;
        // The devices on now are known, not new.
        seenClientsSeeded = false;
        recentClientMacs.Clear();
        SetRows();
    }

    void SetRows()
    {
        var list = hotspot.Clients;
        count.Text = "Connected devices: " + hotspot.DeviceCount +
            (hotspot.MaxClients > 0 ? " of " + hotspot.MaxClients : "");
        string Shown(string value) => value.Length == 0 ? "Unknown" : value;
        string NameCell(ClientInfo c) => recentClientMacs.Count > 0 &&
            recentClientMacs.Contains(ClientSanitizer.CanonicalMac(c.Mac) ?? "")
            ? Shown(c.Name) + " (new)" : Shown(c.Name);
        var sorted = list.Count == 0 ? list : list.OrderBy(c => c.Mac).ToList();
        // The list already holds the displayed values. Retain its rows when only
        // names or addresses change, and don't measure addresses on a rename.
        if (sorted.Count == clients.Items.Count)
        {
            int i = 0;
            bool resize = false;
            for (; i < sorted.Count; i++)
            {
                var cells = clients.Items[i].SubItems;
                var client = sorted[i];
                if (cells[2].Text != client.Mac) { break; }
                string name = NameCell(client), address = Shown(client.Address);
                if (cells[0].Text != name) { cells[0].Text = name; }
                if (cells[1].Text != address) { cells[1].Text = address; resize = true; }
            }
            if (i == sorted.Count)
            {
                if (resize) { SizeColumns(); }
                return;
            }
        }
        // The same devices stay selected, by MAC address, when the list is rebuilt.
        var selected = new HashSet<string>(clients.SelectedItems.Cast<ListViewItem>()
            .Select(item => item.SubItems[2].Text));
        string focused = clients.FocusedItem?.SubItems[2].Text;
        clients.BeginUpdate();
        try
        {
            clients.Items.Clear();
            foreach (var c in sorted)
            {
                var item = clients.Items.Add(new ListViewItem(new[] { NameCell(c), Shown(c.Address), c.Mac }));
                item.Selected = selected.Contains(c.Mac);
                item.Focused = c.Mac == focused;
            }
        }
        finally { clients.EndUpdate(); }
        clients.AccessibleDescription = sorted.Count == 0 ? DeviceList.Note : "";
        SizeColumns();
    }

    void ShowWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void ShowDiagnose()
    {
        if (diagnoseForm == null || diagnoseForm.IsDisposed)
        {
            diagnoseForm = new DiagnoseForm(os, hotspot);
        }
        diagnoseForm.Show();
        diagnoseForm.WindowState = FormWindowState.Normal;
        diagnoseForm.Activate();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == showMessage)
        {
            ShowWindow();
        }
        else if (m.Msg == WM_POWERBROADCAST && !IsDisposed)
        {
            int change = (int)m.WParam.ToInt64();
            if (change == PBT_APMSUSPEND)
            {
                PowerSuspending();
            }
            else if (change == PBT_APMRESUMEAUTOMATIC || change == PBT_APMRESUMESUSPEND)
            {
                PowerResumed();
            }
            else if (change == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero)
            {
                PowerSettingChanged(m.LParam);
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        else
        {
            exiting = true;
            timer.Stop();
            tray.Visible = false;
            ClearCopiedPassword();
            commandPipe?.Dispose();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Static events: left attached, they would keep this form alive.
            Microsoft.Win32.SystemEvents.PowerModeChanged -= Woke;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= Rethemed;
            os.NetworkChanged -= NetworkMoved;
            commandPipe?.Dispose();
            UnregisterPower();
            if (diagnoseForm != null && !diagnoseForm.IsDisposed)
            {
                diagnoseForm.Dispose();
            }
            diagnoseForm = null;
            timer.Dispose();
            secretTimer.Dispose();
            ClearCopiedPassword();
            clipboardTimer.Dispose();
            hotspot.Changed -= Render;
            tips.Dispose();
            // Gone on the second call: closing disposes the form, then Main does.
            clients.ContextMenuStrip?.Dispose();
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
            green?.Dispose();
            grey.Dispose();
            red?.Dispose();
            if (qr.Image != null)
            {
                var image = qr.Image;
                qr.Image = null;
                image.Dispose();
            }
            Theme.Reset();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    static extern IntPtr RegisterSuspendResumeNotification(IntPtr recipient, int flags);
    [DllImport("user32.dll")]
    static extern bool UnregisterSuspendResumeNotification(IntPtr handle);
    [DllImport("user32.dll")]
    static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting,
        int flags);
    [DllImport("user32.dll")]
    static extern bool UnregisterPowerSettingNotification(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetDefaultDllDirectories(uint flags);

    // Green and red are made the first time they're shown, at grey's size.
    Icon StateIcon(HotspotStatus state) =>
        state == HotspotStatus.On ? green ?? (green = DrawIcon(state, grey.Width)) :
        state == HotspotStatus.Error ? red ?? (red = DrawIcon(state, grey.Width)) : grey;

    internal static Icon DrawIcon(HotspotStatus state, int size)
    {
        var color = state == HotspotStatus.On ? Color.ForestGreen :
            state == HotspotStatus.Error ? Color.Firebrick : Color.Gray;
        using (var bitmap = new Bitmap(size, size))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            Artwork.Beacon(graphics, new Rectangle(0, 0, size, size), color, Color.White, state);
            var handle = bitmap.GetHicon();
            try
            {
                using (var icon = Icon.FromHandle(handle))
                {
                    return (Icon)icon.Clone();
                }
            }
            finally
            {
                DestroyIcon(handle);
            }
        }
    }

    // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (4551) and ERROR_ACCESS_DISABLED_BY_POLICY
    // (1260) are Smart App Control or an App Control policy refusing the unsigned library.
    internal static string NativeLoadMessage(Exception inner)
    {
        string detail = (inner?.Message ?? "").Trim();
        int code = (inner as Win32Exception)?.NativeErrorCode ?? 0;
        string gap = Environment.NewLine + Environment.NewLine;
        return "One Click Hotspot couldn't load its native library:" + gap + detail + gap +
            (code == 4551 || code == 1260 ? "Smart App Control or a Windows App Control " +
                "policy blocked it, because the library isn't signed. Smart App Control " +
                "has no per-app exceptions: it can only be turned off, in Windows Security " +
                "> App & browser control. An administrator can allow the app in an App " +
                "Control policy." :
            "Security software or an app control policy may have blocked it, or the disk " +
                "may be full.");
    }

    [STAThread]
    static int Main(string[] args)
    {
        // Before anything loads a library by name: only System32, never the EXE's folder
        // (often Downloads) or the working directory. LOAD_LIBRARY_SEARCH_SYSTEM32.
        try
        {
            SetDefaultDllDirectories(0x800);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException)
        {
        }
        // The EXE has no config file, so an older .NET Framework 4 would start it.
        using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
        {
            if (!(key?.GetValue("Release") is int release && release >= 528040))
            {
                const string needs = "One Click Hotspot needs .NET Framework 4.8. You can " +
                    "download it from https://dotnet.microsoft.com/download/dotnet-framework/net48";
                var early = CliCommand.Parse(args);
                if (early == CliAction.Gui || early == CliAction.Tray)
                {
                    MessageBox.Show(needs, "One Click Hotspot", MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                else
                {
                    CliConsole.WriteErr(needs);
                }
                return 1;
            }
        }
        CliAction action = CliCommand.Parse(args);
        if (action == CliAction.Invalid)
        {
            CliConsole.WriteErr("Usage: OneClickHotspot [--tray | --status | --on | --off | --toggle]");
            return CliExit.InvalidArgs;
        }
        if (action == CliAction.Admin)
        {
            try
            {
                // Each operation is one fixed word from Admin's list; the helper finds
                // the adapters itself.
                var platform = new WindowsPlatform();
                if (args.Length < 2 || !platform.IsAdmin()) { return -1; }
                return Admin.Execute(platform, args.Skip(1).ToList());
            }
            catch (Exception)
            {
                // The app reports every step as failed, instead of Windows showing a crash.
                return -1;
            }
        }
        if (action == CliAction.Status)
        {
            try
            {
                // A read only: no single-instance mutex, native library or window.
                var read = Task.Run(new WindowsPlatform().Tether);
                if (!read.Wait(30000))
                    throw new System.TimeoutException("Windows didn't answer within 30 s.");
                var info = read.Result;
                var status = info.State == TetherState.On ? HotspotStatus.On :
                    info.State == TetherState.Off ? HotspotStatus.Off :
                    info.State == TetherState.Transition ? HotspotStatus.Starting :
                    HotspotStatus.Checking;
                CliConsole.WriteOut(CliCommand.FormatStatus(status, info.Clients, info.MaxClients));
                return status == HotspotStatus.On ? CliExit.Ok :
                    status == HotspotStatus.Off ? CliExit.Off : CliExit.Error;
            }
            catch (Exception ex)
            {
                CliConsole.WriteErr("Couldn't read hotspot status: " + ex.Message);
                return CliExit.Error;
            }
        }
        bool first;
        System.Threading.Mutex instance;
        try
        {
            instance = UserMutex.CreateCurrentUser(@"Local\OneClickHotspot", out first);
        }
        catch (UnauthorizedAccessException)
        {
            instance = null;
            first = false;
        }
        using (instance)
        {
            if (action == CliAction.On || action == CliAction.Off || action == CliAction.Toggle)
            {
                return RunCommand(action, first);
            }
            // Started at sign-in, by the Run entry's --tray: stay in the tray and turn the
            // hotspot on.
            bool atLogin = action == CliAction.Tray;
            if (!first)
            {
                if (!atLogin)
                {
                    // The running copy shows its window. It isn't let take the foreground.
                    PostMessage(new IntPtr(0xffff), showMessage, IntPtr.Zero, IntPtr.Zero);
                }
                return CliExit.Ok;
            }
            Application.EnableVisualStyles();
            // Now, so a missing or blocked library is one clear message, not errors
            // throughout the app.
            try
            {
                RuntimeHelpers.RunClassConstructor(typeof(NativeCore).TypeHandle);
                NativeCore.PruneUnusedCaches();
            }
            catch (TypeInitializationException ex)
            {
                MessageBox.Show(NativeLoadMessage(ex.InnerException), "One Click Hotspot",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            using (var form = new HotspotForm(WindowsPlatform.ForApp()))
            {
                // Instead of .NET's error dialog.
                Application.ThreadException += (s, e) => form.Crashed(e.Exception);
                var handle = form.Handle;
                if (!atLogin)
                {
                    form.Show();
                }
                form.FormClosed += (s, e) => Application.ExitThread();
                form.BeginInvoke((Action)(async () => await form.Initialize(atLogin)));
                Application.Run();
            }
        }
        return 0;
    }

    // --on, --off or --toggle: the running copy carries it out, or, with none running,
    // this one does without a window, a question or a wait for internet.
    static int RunCommand(CliAction action, bool first)
    {
        byte cmd = action == CliAction.On ? LocalCommandPipe.CmdOn :
            action == CliAction.Off ? LocalCommandPipe.CmdOff : LocalCommandPipe.CmdToggle;
        byte reply;
        string reason = null;
        if (!first)
        {
            reply = LocalCommandPipe.Send(LocalCommandPipe.DefaultPipeName(), cmd, LocalCommandPipe.CommandTimeoutMs);
        }
        else
        {
            try
            {
                var platform = new WindowsPlatform();
                // Only a start needs the native library, to choose what to share.
                if (action == CliAction.On ||
                    action == CliAction.Toggle && platform.Tether().State != TetherState.On)
                {
                    RuntimeHelpers.RunClassConstructor(typeof(NativeCore).TypeHandle);
                }
                var controller = new HotspotController(platform, new SystemClock())
                {
                    Interactive = false
                };
                reply = Task.Run(() => controller.RunHeadlessCommand(cmd)).GetAwaiter().GetResult();
                reason = controller.Message;
            }
            catch (TypeInitializationException ex)
            {
                CliConsole.WriteErr(NativeLoadMessage(ex.InnerException));
                return CliExit.Error;
            }
            catch (Exception ex)
            {
                reply = LocalCommandPipe.ReplyFailed;
                reason = ex.Message;
            }
        }
        switch (reply)
        {
            case LocalCommandPipe.ReplyOk:
                return CliExit.Ok;
            case LocalCommandPipe.ReplyMetered:
                CliConsole.WriteErr("Turn on in the app window to confirm data cost on a " +
                    "metered connection.");
                return CliExit.MeteredConsentRequired;
            case LocalCommandPipe.ReplyBusy:
                CliConsole.WriteErr("The hotspot is busy or controlled by an elevated instance.");
                return CliExit.BusyOrElevated;
            default:
                CliConsole.WriteErr(string.IsNullOrEmpty(reason) ? "The hotspot command failed." :
                    reason);
                return CliExit.Failed;
        }
    }
}

// An item of a drop-down list: the value the app uses, and the text the user sees.
sealed class Choice
{
    public string Id, Text;

    public override string ToString() => Text;
}

// Each check with its verdict, repair button and the result of the last repair.
sealed class DiagnoseForm : DpiForm
{
    internal static readonly Dictionary<Verdict, string> Words = new Dictionary<Verdict, string>
    {
        { Verdict.Pass, "OK" },
        { Verdict.Warn, "Warning" },
        { Verdict.Fail, "Problem" },
        { Verdict.Skipped, "Not checked" },
        { Verdict.CantCheck, "Can't check" }
    };
    readonly IWindows os;
    readonly HotspotController hotspot;
    readonly Label summary = new BannerLabel();
    readonly ResultList list = new ResultList();
    readonly Button export = new ActionButton(), viewLog = new ActionButton();
    readonly RepairButton fixAll = new RepairButton();
    readonly Button close = new ActionButton();
    readonly Button again = new ActionButton(Artwork.Refresh, true);
    internal Func<string, bool, DialogResult> Confirm;
    Font bold;
    // The checks listed now, for the support bundle.
    List<Check> shown = new List<Check>();
    List<string> shownNames = new List<string>();

    public DiagnoseForm(IWindows os, HotspotController hotspot)
    {
        SuspendLayout();
        this.os = os;
        this.hotspot = hotspot;
        Confirm = ConfirmFixes;
        Text = "Diagnose - One Click Hotspot";
        ShowIcon = false;
        Font = UiLayout.Body;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(760, 640);
        // Wide enough for the longest button and Close at larger text sizes.
        MinimumSize = new Size((int)(460 * UiLayout.Scale), 360);
        LogicalMinimumSize = MinimumSize;
        StartPosition = FormStartPosition.CenterScreen;
        var content = UiLayout.Column();
        content.SuspendLayout();
        content.AutoSize = false;
        content.Dock = DockStyle.Fill;
        // 20 at the bottom with the buttons' margin, which spaces their rows when they wrap.
        content.Padding = new Padding(20, 16, 20, 12);
        content.RowCount = 3;
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(content);
        UiLayout.Text(summary, "Checking...");
        summary.Font = UiLayout.Subtitle;
        // Room for the mark, which grows with Windows' text size.
        int left = (int)(48 * UiLayout.Scale);
        summary.Padding = new Padding(left, 14, 16, 14);
        summary.Paint += (s, e) => Theme.Mark(e.Graphics, summaryState, summary.Font,
            0, summary.Height, summary.Padding.Left / 3);
        summary.UseMnemonic = false;
        summary.LiveSetting = AutomationLiveSetting.Polite;
        summary.Margin = new Padding(0, 0, 0, 10);
        list.Padding = Padding.Empty;
        list.Dock = DockStyle.Fill;
        list.Margin = Padding.Empty;
        list.FlowDirection = FlowDirection.TopDown;
        list.WrapContents = false;
        list.AutoScroll = true;
        list.AccessibleName = "Results";
        list.GotFocus += (s, e) => content.Invalidate();
        list.LostFocus += (s, e) => content.Invalidate();
        content.Paint += (s, e) =>
        {
            if (list.Focused && ShowFocusCues)
            {
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(list.Bounds, 3, 3),
                    ForeColor, content.BackColor);
            }
        };
        // Close at the right edge; the other actions at the left, wrapping when narrow.
        // In a column of their own: nested in a table, they'd be measured fully wrapped.
        content.ColumnCount = 2;
        content.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 16, 0, 0),
            WrapContents = true
        };
        actions.SuspendLayout();
        UiLayout.Button(export, "&Export support bundle...", 190);
        UiLayout.Button(viewLog, "View &log", 90);
        UiLayout.Button(fixAll, "&Fix all", 100);
        fixAll.Enabled = false;
        UiLayout.Button(again, "&Check again", 120);
        UiLayout.Button(close, "Close", 90);
        foreach (var button in new[] { export, viewLog, fixAll, again })
        {
            button.Margin = new Padding(0, 0, 8, 8);
            actions.Controls.Add(button);
        }
        close.Margin = new Padding(0, 16, 0, 8);
        content.Controls.Add(summary, 0, 0);
        content.Controls.Add(list, 0, 1);
        content.Controls.Add(actions, 0, 2);
        content.Controls.Add(close, 1, 2);
        content.SetColumnSpan(summary, 2);
        content.SetColumnSpan(list, 2);
        CancelButton = close;
        close.Click += (s, e) => Close();
        export.Click += async (s, e) => await Export();
        viewLog.Click += (s, e) => ViewLog();
        fixAll.Click += async (s, e) => await Fix();
        again.Click += async (s, e) => await Run(null);
        Shown += async (s, e) =>
        {
            // The results have focus as the window opens.
            ActiveControl = list;
            await Run(null);
        };
        actions.ResumeLayout(true);
        content.ResumeLayout(true);
        ResumeLayout(true);
    }

    // Disabling the results moves focus to View log; it goes back once they're listed.
    bool returnFocus;

    void DisableResults()
    {
        if (ActiveControl == list || list.Contains(ActiveControl))
        {
            returnFocus = true;
            ActiveControl = viewLog;
        }
        list.Enabled = again.Enabled = export.Enabled = fixAll.Enabled = false;
    }

    void ReturnFocus()
    {
        if (returnFocus && ActiveControl == viewLog) { ActiveControl = list; }
        returnFocus = false;
    }

    // The banner's text, with the tint and mark of its state.
    void Report(Verdict state, string text)
    {
        summaryState = state;
        summary.BackColor = Theme.Tint(state);
        summary.Text = text;
        summary.Invalidate();
    }

    // Let the table shrink the list back down to its minimum height when the header grows.
    public override Size GetPreferredSize(Size proposedSize) => MinimumSize;

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        base.ScaleControl(factor, specified);
        Height = MinimumSize.Height;
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        var previous = bold;
        bold = UiLayout.Typeface(Font.Size, true);
        if (list != null)
        {
            foreach (var heading in list.Controls.OfType<Label>().Where(c => c.Font == previous))
            {
                heading.Font = bold;
            }
        }
        previous?.Dispose();
    }

    protected override void OnLoad(EventArgs e)
    {
        Restyle();
        base.OnLoad(e);
        UiLayout.FitToScreen(this);
    }

    // Content stays live, so the list has its new width before AfterDpiScale reflows it.
    protected override LayoutBatch PauseDpiLayout() => new LayoutBatch(this, list);

    // The bold headings follow the font in OnFontChanged; these sizes come from their
    // 96 DPI values, and the results wrap again at the new width.
    protected override void AfterDpiScale(int newDpi)
    {
        summary.Padding = new Padding(UiLayout.ScalePixels((int)(48 * UiLayout.Scale), newDpi),
            UiLayout.ScalePixels(14, newDpi), UiLayout.ScalePixels(16, newDpi),
            UiLayout.ScalePixels(14, newDpi));
        var buttonPadding = new Padding(UiLayout.ScalePixels(10, newDpi),
            UiLayout.ScalePixels(1, newDpi), UiLayout.ScalePixels(10, newDpi),
            UiLayout.ScalePixels(1, newDpi));
        int buttonHeight = UiLayout.ScalePixels(32, newDpi);
        foreach (var (button, width) in new (Button button, int width)[]
        {
            (export, 190), (viewLog, 90), (fixAll, 100), (again, 120), (close, 90)
        })
        {
            button.Padding = buttonPadding;
            button.MinimumSize = new Size(UiLayout.ScalePixels(width, newDpi), buttonHeight);
        }
        foreach (var fix in list.Controls.OfType<RepairButton>())
        {
            fix.Padding = new Padding(UiLayout.ScalePixels(26, newDpi), 0, 0, 0);
        }
        list.Reflow();
    }

    // The theme as last read, and each check's text in the secondary color.
    public void Restyle()
    {
        Theme.Apply(this);
        list.Parent.BackColor = list.BackColor = Theme.Page;
        summary.BackColor = Theme.Tint(summaryState);
        foreach (var text in list.Controls.OfType<Label>())
        {
            text.BackColor = Theme.Surface;
            text.ForeColor = text.Font == bold ? Color.Empty : Theme.Secondary;
        }
        list.Invalidate();
    }

    // Runs every check and lists the results. A note, such as what a fix reported,
    // replaces the count of problems.
    Verdict summaryState = Verdict.Skipped;

    public async Task Run(string note, IList<Check> fixes = null)
    {
        DisableResults();
        Report(Verdict.Skipped, "Checking...");
        var stuck = fixes?.FirstOrDefault(c => c.NeedsRestart);
        // A restart needs fresh evidence. A timeout or a closed window cancels it.
        List<Check> checks;
        var names = new List<string>();
        try
        {
            checks = await Diagnostics.Run(os, hotspot, stuck?.Driver == true, names);
        }
        catch (Exception ex)
        {
            if (stuck != null) { stuck.NeedsRestart = false; }
            if (!IsDisposed)
            {
                summary.Text = (stuck == null ? "" : "Restart canceled. ") +
                    "Windows didn't answer, so nothing was checked. " + ex.Message;
                list.Enabled = again.Enabled = export.Enabled = true;
                ReturnFocus();
            }
            return;
        }
        if (IsDisposed)
        {
            return;
        }
        shown = checks;
        shownNames = names;
        if (stuck != null)
        {
            // Cancel even an approved restart if Windows recovered during the final read.
            var current = checks.Single(c => c.Name == stuck.Name);
            stuck.NeedsRestart = current.NeedsRestart;
            if (current.NeedsRestart) { current.Text = note = stuck.Error ?? current.Text; }
            else if (current.Verdict == Verdict.Pass) { stuck.Error = note = null; }
            else { stuck.Error = note = "Couldn't verify the driver. Restart canceled."; }
        }
        os.Log("Diagnose: " + string.Join("; ", checks
            .Where(c => c.Problem)
            .Select(c => Words[c.Verdict] + ": " + c.Name).DefaultIfEmpty("no problems")) + ".");
        using (new LayoutBatch(list))
        {
            for (int i = list.Controls.Count - 1; i >= 0; i--) { list.Controls[i].Dispose(); }
            // Problems first, then warnings, so they're seen without scrolling.
            foreach (var check in checks.OrderBy(c => c.Verdict == Verdict.Fail ? 0 :
                c.Verdict == Verdict.Warn ? 1 : 2))
            {
                Add(check, fixes?.FirstOrDefault(c => c.Name == check.Name));
            }
            list.AutoScrollPosition = Point.Empty;
            // The new fix buttons, styled before the list lays out.
            Theme.Apply(list);
        }
        list.Invalidate();
        int problems = checks.Count(c => c.Verdict == Verdict.Fail);
        int warnings = checks.Count(c => c.Verdict == Verdict.Warn);
        Report(problems > 0 ? Verdict.Fail : warnings > 0 ? Verdict.Warn :
                note != null || checks.Any(c => c.Verdict == Verdict.CantCheck) ?
                    Verdict.Skipped : Verdict.Pass,
            note ?? (problems + warnings == 0 ? "No problems found." : "Found " +
                Count(problems, "problem") + " and " + Count(warnings, "warning") + "."));
        list.Enabled = again.Enabled = export.Enabled = true;
        fixAll.Enabled = checks.Any(c => c.Problem && c.Fix != null);
        fixAll.ShowShield = checks.Any(c => c.Problem && c.FixNeedsAdmin);
        ReturnFocus();
    }

    static string Count(int n, string what) => n + " " + what + (n == 1 ? "" : "s");

    // The verdict's mark and words with the check's name, then its text and any fix,
    // in line with the name.
    void Add(Check check, Check applied)
    {
        int indent = Font.Height * 3 / 2;
        int side = list.Inset;
        var heading = new Label
        {
            AutoSize = true,
            UseMnemonic = false,
            Font = bold,
            BackColor = Theme.Surface,
            Margin = new Padding(side, side, side, 0),
            Padding = new Padding(indent, 0, 0, 0),
            Text = Words[check.Verdict] + ": " + check.Name
        };
        heading.Paint += (s, e) =>
            Theme.Mark(e.Graphics, check.Verdict, Font, 0, heading.Font.Height);
        list.Controls.Add(heading);
        string text = check.Text;
        if (applied != null && !applied.NeedsRestart)
        {
            string result = applied.Error ?? (applied.BandTarget == "TwoPointFourGigahertz" ?
                "Saved. Refresh Wi-Fi on your phone to check visibility." : applied.Target != null ?
                "Opened for review. Complete any changes there." :
                check.Verdict == Verdict.Pass ? "Fixed." :
                check.Problem ? "Still needs attention." : "Could not verify the change.");
            text += Environment.NewLine + applied.FixLabel + " - " + result;
        }
        list.Controls.Add(new Label
        {
            AutoSize = true,
            UseMnemonic = false,
            ForeColor = Theme.Secondary,
            BackColor = Theme.Surface,
            Margin = new Padding(side + indent, Font.Height / 5, side,
                check.Fix != null ? 0 : side + list.Gap),
            Text = text
        });
        if (check.Fix != null)
        {
            // The native button draws the system UAC shield when needed.
            Button fix = check.FixNeedsAdmin ? (Button)new RepairButton() : new ActionButton();
            UiLayout.Button(fix, check.FixLabel, 110);
            fix.MinimumSize = new Size(0, Font.Height * 7 / 4);
            fix.Margin = new Padding(side + indent, list.Gap, side, side + list.Gap);
            fix.Padding = Padding.Empty;
            fix.UseMnemonic = false;
            fix.AccessibleDescription = check.Name + ": " + check.Text;
            if (check.FixNeedsAdmin)
            {
                fix.Padding = new Padding(UiLayout.ScalePixels(26, CurrentDpi), 0, 0, 0);
                ((RepairButton)fix).ShowShield = true;
            }
            fix.Click += async (s, e) => await Fix(check);
            list.Controls.Add(fix);
        }
    }

    internal async Task Fix(Check check = null)
    {
        var fixes = check == null ? shown.Where(c => c.Problem && c.Fix != null).ToList() :
            new List<Check> { check };
        if (!again.Enabled || fixes.Count == 0) { return; }
        bool restart = false;
        SourceInfo metered = null;
        if (check == null || check.Confirm != null)
        {
            var actions = fixes.Select(c => c.Name + " - " + c.FixLabel).ToList();
            bool driver = fixes.Any(c => c.Driver);
            if (fixes.Any(c => c.Confirm != null))
            {
                actions.Add("");
                actions.AddRange(fixes.Select(c => c.Confirm).Where(t => t != null).Distinct());
                if (driver)
                {
                    actions.Add("Windows will restart both sharing services and test " +
                        "turning on the hotspot.");
                }
                // If we switch the shared connection, test the new one.
                var source = fixes.FirstOrDefault(c => c.Mode == 5)?.Share ??
                    fixes.Select(c => c.Share).FirstOrDefault(s => s != null);
                string cost = source == null ? null : Diagnostics.DataCost(source);
                if (cost != null)
                {
                    metered = source;
                    actions.Add(cost +
                        " Applying these fixes allows sharing it during this repair.");
                }
            }
            var answer = Confirm(string.Join(Environment.NewLine, actions), driver);
            if (answer != DialogResult.OK && answer != DialogResult.Yes) { return; }
            restart = answer == DialogResult.Yes || fixes.Any(c => c.NeedsRestart);
        }
        DisableResults();
        // A restart chosen here runs last, after the other fixes and a final check.
        bool Restarting() => restart && fixes.Any(c => c.NeedsRestart);
        var repairs = fixes.Where(c => !c.NeedsRestart).ToList();
        await hotspot.Repair(repairs, text =>
        {
            if (IsDisposed) { return; }
            summary.Text = text;
            summary.Refresh();
        }, metered, Restarting);
        foreach (var fix in repairs)
        {
            os.Log("Fix for " + fix.Name + (fix.Error == null ? ": done." :
                ": see the window for details."));
        }
        if (IsDisposed) { return; }
        await Run(check?.Error, fixes);
        if (!IsDisposed && Restarting())
        {
            RestartPc();
        }
    }

    void RestartPc()
    {
        try { os.RestartPc(); }
        catch (Exception ex)
        {
            Report(Verdict.Fail, "Windows couldn't restart. " + ex.Message);
        }
    }

    DialogResult ConfirmFixes(string message, bool driver)
    {
        if (!driver)
        {
            return MessageBox.Show(this, message, Text, MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        }
        using (var dialog = RepairDialog(message, out var restart))
        {
            var answer = dialog.ShowDialog(this);
            return answer == DialogResult.OK && restart.Checked ? DialogResult.Yes : answer;
        }
    }

    internal Form RepairDialog(string message, out CheckBox restart)
    {
        var dialog = new DpiForm();
        // Laid out at 96 DPI and scaled once, when it's complete; then to its monitor's DPI
        // from the system's, so it starts with the shared fonts.
        dialog.SuspendLayout();
        dialog.Text = "Confirm repairs";
        dialog.Font = UiLayout.Body;
        dialog.ShowIcon = false;
        dialog.StartPosition = FormStartPosition.CenterParent;
        // Room for larger text; FitToScreen keeps it on the screen.
        dialog.ClientSize = new Size((int)(540 * UiLayout.Scale), (int)(332 * UiLayout.Scale));
        dialog.MinimumSize = new Size(460, 300);
        dialog.LogicalMinimumSize = dialog.MinimumSize;
        dialog.AutoScaleDimensions = new SizeF(96, 96);
        dialog.AutoScaleMode = AutoScaleMode.Dpi;
        var panel = UiLayout.Column();
        panel.AutoSize = false;
        panel.Dock = DockStyle.Fill;
        panel.Padding = new Padding(20, 16, 20, 16);
        panel.BackColor = Theme.Page;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var title = UiLayout.Heading("Review repairs", Artwork.Diagnose);
        var detailBox = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Field,
            Padding = new Padding(12, 10, 8, 10), Margin = Padding.Empty };
        var details = new TextBox
        {
            Text = message, ReadOnly = true, Multiline = true, Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None, TabIndex = 0,
            ScrollBars = ScrollBars.Vertical, AccessibleName = "Repairs"
        };
        detailBox.Controls.Add(details);
        restart = new CheckBox
        {
            AutoSize = true, Margin = new Padding(0, 12, 0, 12), Dock = DockStyle.Fill,
            Text = "&Restart the PC if the test fails. Save your work first."
        };
        var actions = new FlowLayoutPanel
        {
            AutoSize = true, Anchor = AnchorStyles.Right, Margin = Padding.Empty
        };
        var apply = new ActionButton(Artwork.Diagnose, true) { DialogResult = DialogResult.OK };
        var cancel = new ActionButton { DialogResult = DialogResult.Cancel };
        UiLayout.Button(apply, "&Apply");
        UiLayout.Button(cancel, "Cancel");
        apply.Margin = new Padding(0, 0, 8, 0);
        actions.Controls.AddRange(new Control[] { apply, cancel });
        panel.Controls.AddRange(new Control[] { title, detailBox, restart, actions });
        dialog.Controls.Add(panel);
        // A stray Enter must not start a disruptive repair.
        dialog.AcceptButton = cancel;
        dialog.CancelButton = cancel;
        dialog.Load += (s, e) => { Theme.Apply(dialog); UiLayout.FitToScreen(dialog); };
        dialog.Rescaled = dpi =>
        {
            var pad = new Padding(UiLayout.ScalePixels(10, dpi), UiLayout.ScalePixels(1, dpi),
                UiLayout.ScalePixels(10, dpi), UiLayout.ScalePixels(1, dpi));
            var min = new Size(UiLayout.ScalePixels(112, dpi), UiLayout.ScalePixels(32, dpi));
            apply.Padding = cancel.Padding = pad;
            apply.MinimumSize = cancel.MinimumSize = min;
        };
        dialog.ResumeLayout(true);
        // Screen readers start on what will be done, without it all selected.
        dialog.ActiveControl = details;
        details.SelectionStart = 0;
        details.SelectionLength = 0;
        return dialog;
    }

    async Task Export()
    {
        string path;
        using (var dialog = new SaveFileDialog
        {
            FileName = "One Click Hotspot support " + DateTime.Now.ToString("yyyy-MM-dd HHmm"),
            DefaultExt = "zip",
            Filter = "Zip files (*.zip)|*.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }
            path = dialog.FileName;
        }
        await ExportTo(path);
    }

    internal async Task ExportTo(string path)
    {
        var checks = shown.ToList();
        var names = shownNames.ToList();
        bool canFix = fixAll.Enabled;
        list.Enabled = again.Enabled = export.Enabled = fixAll.Enabled = false;
        Report(Verdict.Skipped, "Saving the support bundle...");
        var cts = new System.Threading.CancellationTokenSource();
        var token = cts.Token;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        try
        {
            await os.ReadAsync(() =>
            {
                System.Threading.Interlocked.Exchange(ref started, 1);
                try
                {
                    Support.WriteBundle(path, os, checks, names, null, token);
                    return true;
                }
                finally
                {
                    done.TrySetResult(true);
                }
            });
            if (!IsDisposed)
            {
                Report(Verdict.Pass, "Saved the support bundle. It leaves out your " +
                    "network name, password, and device and IP addresses.");
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
            ex is System.TimeoutException || ex is OperationCanceledException)
        {
            if (ex is System.TimeoutException)
            {
                cts.Cancel();
            }
            if (!IsDisposed)
            {
                Report(Verdict.Fail, "The support bundle wasn't saved: " + ex.Message);
            }
        }
        finally
        {
            if (System.Threading.Volatile.Read(ref started) == 0 || done.Task.IsCompleted)
            {
                cts.Dispose();
            }
            else
            {
                _ = done.Task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
            }
            if (!IsDisposed)
            {
                list.Enabled = again.Enabled = export.Enabled = true;
                fixAll.Enabled = canFix;
            }
        }
    }

    void ViewLog()
    {
        string folder = os.LogFolder();
        if (string.IsNullOrEmpty(folder))
        {
            Report(Verdict.Warn, "The log didn't open: the log folder isn't available.");
            return;
        }
        try
        {
            os.Open(Path.Combine(folder, Support.LogName));
        }
        catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException ||
            ex is FileNotFoundException || ex is ArgumentException)
        {
            Report(Verdict.Warn, "The log didn't open: " + ex.Message);
        }
    }

    protected override void Dispose(bool disposing)
    {
        // After the labels that use it.
        base.Dispose(disposing);
        if (disposing)
        {
            bold?.Dispose();
        }
    }

}

// A native button loses its shield settings when Windows recreates or rethemes it.
sealed class RepairButton : Button
{
    bool shield;
    public bool ShowShield
    {
        get => shield;
        set { shield = value; if (IsHandleCreated) { ApplyShield(); } }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyShield();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // WM_THEMECHANGED, WM_DPICHANGED_AFTERPARENT
        if ((m.Msg == 0x031A || m.Msg == 0x02E3) && IsHandleCreated) { ApplyShield(); }
    }

    void ApplyShield()
    {
        // BCM_SETSHIELD, BCM_SETTEXTMARGIN
        SendMessage(Handle, 0x160C, IntPtr.Zero, shield ? new IntPtr(1) : IntPtr.Zero);
        int left = shield ? UiLayout.ScalePixels(8, UiLayout.WindowDpi(Handle)) : 1;
        SendMessage(Handle, 0x1604, IntPtr.Zero, new[] { left, 1, 1, 1 });
    }

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, int[] l);
}

// The Diagnose results, which the arrow and page keys scroll: a check without a fix has
// nothing in it to focus.
sealed class ResultList : FlowLayoutPanel
{
    bool reflowing;
    internal int Inset => Font.Height * 3 / 4;
    internal int Gap => Font.Height / 2;

    public ResultList()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    // The controls remain in reading and tab order. Paint each background from
    // the heading through the last control, including any wrapped description.
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int top = 0;
        foreach (Control row in Controls)
        {
            if (row is Label && row.Padding.Left > 0) { top = row.Top - Inset; }
            if (row.Margin.Bottom == 0) { continue; }
            var bounds = Rectangle.FromLTRB(0, top, ClientSize.Width, row.Bottom + Inset);
            if (!bounds.IntersectsWith(e.ClipRectangle)) { continue; }
            if (Theme.HighContrast)
            {
                e.Graphics.DrawRectangle(SystemPens.WindowFrame, bounds.X, bounds.Y,
                    bounds.Width - 1, bounds.Height - 1);
            }
            else
            {
                Artwork.Box(e.Graphics, bounds, Theme.Surface,
                    Theme.Blend(ForeColor, Theme.Surface, .11f), Gap);
            }
        }
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        Reflow();
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        // The rows before it already fit.
        Fit(e.Control);
    }

    internal void Reflow()
    {
        if (reflowing)
        {
            return;
        }
        reflowing = true;
        SuspendLayout();
        try
        {
            foreach (Control row in Controls)
            {
                Fit(row);
            }
        }
        finally
        {
            ResumeLayout(true);
            reflowing = false;
        }
    }

    void Fit(Control row)
    {
        int reserve = VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth;
        row.MaximumSize = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal -
            reserve - row.Margin.Horizontal), 0);
    }

    protected override bool IsInputKey(Keys key) =>
        key == Keys.Up || key == Keys.Down || key == Keys.PageUp || key == Keys.PageDown ||
        key == Keys.Home || key == Keys.End || base.IsInputKey(key);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        int line = FontHeight * 2, page = Math.Max(line, ClientSize.Height - line);
        int step = e.KeyCode == Keys.Up ? -line : e.KeyCode == Keys.Down ? line :
            e.KeyCode == Keys.PageUp ? -page : e.KeyCode == Keys.PageDown ? page : 0;
        if (step != 0 || e.KeyCode == Keys.Home || e.KeyCode == Keys.End)
        {
            int target = e.KeyCode == Keys.Home ? 0 : e.KeyCode == Keys.End ?
                VerticalScroll.Maximum : step - AutoScrollPosition.Y;
            AutoScrollPosition = new Point(0, Math.Max(0, target));
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }
}

// Keep the native Details view for selection, keyboard navigation and scrolling.
sealed class DeviceList : ListView
{
    internal const string Note = "No devices are connected.";
    readonly ImageList spacing = new ImageList();

    // Each device on a line: host name, IP address and MAC address, tab separated. A
    // device names itself, so control characters can't be allowed to add columns or lines.
    internal static string CopyText(IEnumerable<ListViewItem> rows) =>
        string.Join(Environment.NewLine, rows.Select(row => string.Join("\t",
            row.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(cell =>
                new string(cell.Text.Select(c => char.IsControl(c) ? ' ' : c).ToArray())))));

    public DeviceList()
    {
        DoubleBuffered = true;
        HeaderStyle = ColumnHeaderStyle.Nonclickable;
        SmallImageList = spacing;
        OwnerDraw = true;
        DrawItem += (s, e) => e.DrawDefault = true;
        DrawSubItem += (s, e) => e.DrawDefault = true;
        DrawColumnHeader += (s, e) =>
        {
            if (Theme.HighContrast) { e.DrawDefault = true; return; }
            using (var fill = new SolidBrush(Theme.Field))
            {
                e.Graphics.FillRectangle(fill, e.Bounds);
            }
            var area = Rectangle.Inflate(e.Bounds, -Font.Height / 4, 0);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, Font, area, Theme.Secondary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.SingleLine);
        };
    }

    // Let the table shrink the list back down to its minimum height when the header grows.
    public override Size GetPreferredSize(Size proposedSize) => MinimumSize;

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        base.ScaleControl(factor, specified);
        Height = MinimumSize.Height;
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (spacing != null)
        {
            spacing.ImageSize = new Size(1, Math.Min(256, Font.Height * 3 / 2));
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { spacing.Dispose(); }
    }

    // LVM_GETHEADER
    public IntPtr Header => SendMessage(Handle, 0x101F, IntPtr.Zero, IntPtr.Zero);

    protected override void WndProc(ref Message m)
    {
        // LVN_GETEMPTYMARKUP also supplies the empty message to Windows.
        if (m.Msg == 0x204E && Marshal.ReadInt32(m.LParam, 2 * IntPtr.Size) == -187)
        {
            var text = (Note + "\0").ToCharArray();
            Marshal.WriteInt32(m.LParam, 3 * IntPtr.Size, 1);
            Marshal.Copy(text, 0, m.LParam + 3 * IntPtr.Size + 4, text.Length);
            m.Result = new IntPtr(1);
            return;
        }
        base.WndProc(ref m);
        // WM_PAINT and WM_PRINTCLIENT. The system's empty message is hard to
        // read in dark mode and uses a smaller font than the table.
        if ((m.Msg == 0xF || m.Msg == 0x318 || m.Msg == 0x317) && Items.Count == 0)
        {
            var headings = new int[4];
            GetClientRect(Header, headings);
            var area = new Rectangle(0, headings[3], ClientSize.Width,
                ClientSize.Height - headings[3]);
            using (var graphics = m.WParam == IntPtr.Zero ? CreateGraphics() :
                Graphics.FromHdc(m.WParam))
            using (var back = new SolidBrush(BackColor))
            {
                graphics.FillRectangle(back, area);
                TextRenderer.DrawText(graphics, Note, Font, area,
                    Theme.HighContrast ? ForeColor : Theme.Secondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }
    }

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr window, int[] rect);
}

// The password box. Its own copy goes through the private clipboard, and cutting is
// off, so the native edit never puts the password on the clipboard unexcluded.
internal sealed class SecretTextBox : TextBox
{
    const int WM_CUT = 0x0300, WM_COPY = 0x0301;
    internal Action OnCopy;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_COPY)
        {
            OnCopy?.Invoke();
            return;
        }
        if (m.Msg == WM_CUT) { return; }
        base.WndProc(ref m);
    }
}

// The Windows clipboard, or a test's stand-in for it.
interface IClipboard
{
    bool Open(IntPtr owner);
    void Close();
    bool Empty();
    bool Set(uint format, byte[] data);
    uint Register(string name);
    IntPtr Owner { get; }
    // Changes whenever anything is copied.
    uint Sequence { get; }
}

sealed class PrivateClipboard
{
    readonly IClipboard clipboard;

    public PrivateClipboard(IClipboard clipboard)
    {
        this.clipboard = clipboard;
    }

    // Replaces what's on the clipboard with the text. A secret is kept out of clipboard
    // history, the cloud clipboard and clipboard monitors. Returns the clipboard's
    // sequence number afterwards, or 0 if nothing was copied.
    public uint Copy(IntPtr owner, string text, bool secret)
    {
        if (!Open(owner)) { return 0; }
        // The text and its terminating null, encoded once into a buffer that's wiped
        // after, with no extra copy of the string.
        string value = text ?? "";
        var bytes = new byte[Encoding.Unicode.GetByteCount(value) + 2];
        try
        {
            if (!clipboard.Empty()) { return 0; }
            // The exclusions first, and all or nothing.
            bool excluded = !secret || new[]
            {
                "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory",
                "CanUploadToCloudClipboard"
            }.All(name => clipboard.Set(clipboard.Register(name), new byte[4]));
            Encoding.Unicode.GetBytes(value, 0, value.Length, bytes, 0);
            // CF_UNICODETEXT
            if (!excluded || !clipboard.Set(13, bytes))
            {
                clipboard.Empty();
                return 0;
            }
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            clipboard.Close();
        }
        // Closing can add formats. A new owner can also race us after Close, so
        // never schedule a clear using that owner's sequence number.
        uint sequence = clipboard.Sequence;
        return clipboard.Owner == owner ? sequence : 0;
    }

    // Empties the clipboard if nothing was copied since it had this sequence number.
    // False only while another program holds it, to be tried again.
    public bool Clear(uint sequence)
    {
        if (sequence == 0 || clipboard.Sequence != sequence) { return true; }
        if (!Open(IntPtr.Zero)) { return false; }
        try
        {
            // Again, now that no one else can change it.
            return clipboard.Sequence != sequence || clipboard.Empty();
        }
        finally
        {
            clipboard.Close();
        }
    }

    // Another program may hold the clipboard for a moment.
    bool Open(IntPtr owner)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (clipboard.Open(owner)) { return true; }
            System.Threading.Thread.Sleep(10);
        }
        return false;
    }
}

sealed class WindowsClipboard : IClipboard
{
    public bool Open(IntPtr owner) => OpenClipboard(owner);
    public void Close() => CloseClipboard();
    public bool Empty() => EmptyClipboard();
    public uint Register(string name) => RegisterClipboardFormat(name);
    public IntPtr Owner => GetClipboardOwner();
    public uint Sequence => GetClipboardSequenceNumber();

    public bool Set(uint format, byte[] data)
    {
        if (format == 0) { return false; }
        // GMEM_MOVEABLE, as the clipboard requires.
        var memory = GlobalAlloc(2, new UIntPtr((uint)data.Length));
        if (memory == IntPtr.Zero) { return false; }
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == IntPtr.Zero) { return false; }
            try { Marshal.Copy(data, 0, pointer, data.Length); }
            finally { GlobalUnlock(memory); }
            if (SetClipboardData(format, memory) == IntPtr.Zero) { return false; }
            memory = IntPtr.Zero; // Only a successful SetClipboardData transfers ownership.
            return true;
        }
        finally
        {
            // Not handed to the clipboard: wiped before it's freed.
            if (memory != IntPtr.Zero)
            {
                var pointer = GlobalLock(memory);
                if (pointer != IntPtr.Zero)
                {
                    for (int i = 0; i < data.Length; i++) { Marshal.WriteByte(pointer, i, 0); }
                    GlobalUnlock(memory);
                }
                GlobalFree(memory);
            }
        }
    }

    [DllImport("user32.dll")]
    static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")]
    static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    static extern IntPtr GetClipboardOwner();
    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")]
    static extern IntPtr GlobalFree(IntPtr memory);
}

// Light or dark, following the app mode in Settings, in Windows 11's colors; high
// contrast keeps the system colors. Microsoft documents reading the mode and darkening
// the title bar (learn.microsoft.com/windows/apps/desktop/modernize/ui/apply-windows-themes),
// not dark controls: they get the styles File Explorer and the file dialog use.
static class Theme
{
    static readonly Color Back = Color.FromArgb(32, 32, 32);
    public static Color Page => HighContrast ? SystemColors.Control :
        Dark ? Color.FromArgb(22, 26, 33) : Color.FromArgb(241, 245, 250);
    public static Color Surface => HighContrast ? SystemColors.Control :
        Dark ? Color.FromArgb(33, 39, 49) : Color.White;
    public static Color Field => HighContrast ? SystemColors.Window :
        Dark ? Color.FromArgb(44, 51, 63) : Color.FromArgb(250, 252, 255);
    public static Color Border => HighContrast ? SystemColors.WindowText :
        Dark ? Color.FromArgb(84, 94, 111) : Color.FromArgb(186, 198, 211);
    public static Color Ink => HighContrast ? SystemColors.ControlText :
        Dark ? Color.FromArgb(129, 202, 255) : Color.FromArgb(16, 92, 170);
    public static Color Disabled => HighContrast ? SystemColors.GrayText :
        Dark ? Color.FromArgb(174, 185, 200) : Color.FromArgb(94, 108, 126);
    // The icon font for marks, at the size last drawn on the UI thread.
    static readonly object markLock = new object();
    static Font marks;
    static float markSize;

    public static void Reset()
    {
        lock (markLock)
        {
            marks?.Dispose();
            marks = null;
            markSize = 0;
        }
        Artwork.Reset();
    }

    // As last read. The device list checks it as it draws.
    public static bool Dark { get; private set; }

    public static bool HighContrast { get; private set; }

    // A main button's fill: darker in light mode, under white text, and lighter in dark
    // mode, under black, as Windows 11 draws one.
    public static Color Accent { get; private set; }

    // A field's border. In high contrast, focus is the highlight color.
    public static Color Outline(bool focused) =>
        HighContrast ? focused ? SystemColors.Highlight : SystemColors.WindowFrame :
        focused ? Ink : Border;

    // Text that explains rather than states.
    public static Color Secondary => HighContrast ? SystemColors.ControlText :
        Dark ? Color.FromArgb(192, 203, 219) : Color.FromArgb(73, 91, 113);

    // Reads the mode, high contrast and the accent color; true if any of them changed.
    public static bool Read()
    {
        var settings = new Windows.UI.ViewManagement.UISettings();
        var c = settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground);
        bool contrast = SystemInformation.HighContrast;
        // A light foreground means dark mode.
        bool dark = !contrast && 5 * c.G + 2 * c.R + c.B > 8 * 128;
        var a = settings.GetColorValue(dark ? Windows.UI.ViewManagement.UIColorType.AccentLight2 :
            Windows.UI.ViewManagement.UIColorType.AccentDark1);
        var accent = Color.FromArgb(a.R, a.G, a.B);
        bool changed = dark != Dark || contrast != HighContrast || accent != Accent;
        Dark = dark;
        HighContrast = contrast;
        Accent = accent;
        return changed;
    }

    // Windows 11's success, caution, critical and neutral colors. High contrast has one
    // color; the marks' shapes and the words tell the states apart.
    public static Color Signal(Verdict v) => HighContrast ? SystemColors.ControlText :
        Dark ? Pick(v, 0x59E0BC, 0xFFCC78, 0xFF9A9F, 0xB9C9DE) :
        Pick(v, 0x08775F, 0x995300, 0xBB283B, 0x52647C);

    // The background of a message in that state, or the window's in high contrast.
    public static Color Tint(Verdict v) => HighContrast ? Color.Empty :
        Dark ? Pick(v, 0x153B36, 0x46371E, 0x472B33, 0x203650) :
        Pick(v, 0xD9F6EC, 0xFFF1D1, 0xFFE8EC, 0xDFEDFF);

    public static void HotspotMark(Graphics graphics, Verdict verdict, PictureBox box)
    {
        Color fill = verdict == Verdict.Skipped ? Ink : Signal(verdict);
        Color ink = HighContrast ? SystemColors.Control : Dark ? Back : Color.White;
        Artwork.Beacon(graphics, box.ClientRectangle, fill, ink);
    }

    static Color Pick(Verdict v, int pass, int warn, int fail, int other) =>
        Color.FromArgb(255, Color.FromArgb(v == Verdict.Pass ? pass : v == Verdict.Warn ? warn :
            v == Verdict.Fail ? fail : other));

    // Windows 11's status icon at the left of a line of text: a circle, or a triangle
    // for a warning, in the state's color, with a check, !, x, - or ? on it.
    public static void Mark(Graphics g, Verdict v, Font body, int top, int line, int left = 0)
    {
        float size = body.Size * 8 / 7;
        lock (markLock)
        {
            if (marks == null || markSize != size)
            {
                marks?.Dispose();
                // Windows 10 and 11 have these glyphs.
                marks = new Font("Segoe MDL2 Assets", size);
                markSize = size;
            }
            var at = new Point(left, top + (line - marks.Height) / 2);
            char shape = (char)(v == Verdict.Warn ? 0xF139 : 0xF136);
            char sign = (char)(v == Verdict.Pass ? 0xF13E : v == Verdict.Warn ? 0xF13B :
                v == Verdict.Fail ? 0xF13D : v == Verdict.Skipped ? 0xF141 : 0xF142);
            TextRenderer.DrawText(g, shape.ToString(), marks, at, Signal(v),
                TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, sign.ToString(), marks, at, HighContrast ?
                SystemColors.Control : Dark ? Color.Black : Color.White, TextFormatFlags.NoPadding);
        }
    }

    // The main action, filled with the accent color; high contrast keeps the system's
    // button.
    public static void Primary(Button button)
    {
        var page = Dark ? Back : SystemColors.Control;
        button.FlatStyle = HighContrast ? FlatStyle.System : FlatStyle.Flat;
        button.BackColor = HighContrast ? Color.Empty : Accent;
        button.ForeColor = HighContrast ? Color.Empty : Dark ? Color.Black : Color.White;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Blend(Accent, page, 0.9f);
        button.FlatAppearance.MouseDownBackColor = Blend(Accent, page, 0.8f);
    }

    public static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R * t + b.R * (1 - t)), (int)(a.G * t + b.G * (1 - t)),
        (int)(a.B * t + b.B * (1 - t)));

    // Colors the control and the controls in it, and styles those Windows has created.
    public static void Apply(Control control)
    {
        if (control is Form || control is ToolStrip)
        {
            control.BackColor = !Dark ? Color.Empty : control is Form ? Back : Field;
            control.ForeColor = HighContrast ? Color.Empty : Dark ? Color.White :
                Color.FromArgb(24, 39, 58);
        }
        else if (control is TextBoxBase || control is ComboBox || control is ListView)
        {
            control.BackColor = HighContrast ? Color.Empty : control is ListView ? Surface : Field;
            control.ForeColor = HighContrast ? Color.Empty : Dark ? Color.White :
                Color.FromArgb(24, 39, 58);
        }
        else if (control is ActionButton action)
        {
            if (action.Primary) { Primary(action); }
            else { action.FlatStyle = HighContrast ? FlatStyle.System : FlatStyle.Flat; }
        }
        if (control is ChoiceBox choice) { choice.Restyle(); }
        if (control is Form && control.IsHandleCreated)
        {
            ApplyTitleBarDarkMode(control.Handle, Dark);
        }
        else if (control.IsHandleCreated)
        {
            SetWindowTheme(control.Handle, !Dark ? null :
                control is TextBoxBase || control is ComboBox ? "DarkMode_CFD" :
                "DarkMode_Explorer", null);
        }
        if (control is ToolStrip && control.IsHandleCreated)
        {
            // DWMWA_WINDOW_CORNER_PREFERENCE: small round corners, as Microsoft's
            // rounded-corners guide does for a ContextMenuStrip. Windows 10 ignores it.
            int round = 3;
            DwmSetWindowAttribute(control.Handle, 33, ref round, sizeof(int));
        }
        if (control is DeviceList list && list.IsHandleCreated)
        {
            SetWindowTheme(list.Header, Dark ? "DarkMode_ItemsView" : null, null);
        }
        foreach (Control child in control.Controls)
        {
            Apply(child);
        }
    }

    internal static void ApplyTitleBarDarkMode(IntPtr handle, bool dark,
        Func<IntPtr, int, int, int> setAttribute = null)
    {
        int Set(int attribute)
        {
            int value = dark ? 1 : 0;
            return setAttribute != null ? setAttribute(handle, attribute, value) :
                DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        }
        // Windows 10 1809 through 1909 used 19 for DWMWA_USE_IMMERSIVE_DARK_MODE.
        if (Set(20) != 0) { Set(19); }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value,
        int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr window, string app, string ids);
}

// Menus as Windows 11 draws them: a quiet, rounded highlight under the menu's own text
// color. High contrast keeps the system's highlight.
sealed class MenuRenderer : ToolStripSystemRenderer
{
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (Theme.HighContrast || !e.Item.Selected || !e.Item.Enabled)
        {
            base.OnRenderMenuItemBackground(e);
            return;
        }
        int r = e.Item.Height / 4;
        var box = new Rectangle(4, 1, e.Item.Width - 9, e.Item.Height - 3);
        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
        using (var brush = new SolidBrush(Theme.Dark ? Color.FromArgb(61, 61, 61) :
            Color.FromArgb(224, 224, 224)))
        {
            path.AddArc(box.Left, box.Top, 2 * r, 2 * r, 180, 90);
            path.AddArc(box.Right - 2 * r, box.Top, 2 * r, 2 * r, 270, 90);
            path.AddArc(box.Right - 2 * r, box.Bottom - 2 * r, 2 * r, 2 * r, 0, 90);
            path.AddArc(box.Left, box.Bottom - 2 * r, 2 * r, 2 * r, 90, 90);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.FillPath(brush, path);
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        if (!Theme.HighContrast && e.Item.Enabled)
        {
            e.TextColor = e.ToolStrip.ForeColor;
        }
        base.OnRenderItemText(e);
    }
}

// The log records what the app did and what Windows said, never the network name or
// password, and keeps about the newest 1 MB in two files. The support bundle hides the
// network name, password, and MAC and IP addresses too.
static class Support
{
    public const string LogName = "OneClickHotspot.log", OldLogName = "OneClickHotspot.1.log";
    public const int LogLimit = 512 * 1024;

    // Appends a line, first moving a full log to the old file.
    public static void Append(string folder, string text)
    {
        if (string.IsNullOrEmpty(folder) || !LocalPath.IsLocalRoot(folder)) { return; }
        try
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, LogName);
            if (LocalPath.HasReparsePoint(folder) ||
                File.Exists(path) && LocalPath.HasReparsePoint(path)) { return; }
            if (File.Exists(path) && new FileInfo(path).Length >= LogLimit)
            {
                string old = Path.Combine(folder, OldLogName);
                File.Delete(old);
                File.Move(path, old);
            }
            File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss  ",
                System.Globalization.CultureInfo.InvariantCulture) + text +
                Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // A full disk or a locked file must not stop the hotspot.
        }
    }

    internal static string About(IWindows os)
    {
        return "One Click Hotspot version " + typeof(Support).Assembly.GetName().Version +
            " on " + RuntimeInformation.OSDescription.Trim() + " (" +
            RuntimeInformation.ProcessArchitecture + " on " + RuntimeInformation.OSArchitecture +
            "), " + RuntimeInformation.FrameworkDescription +
            (os.IsAdmin() ? ", administrator" : ", standard user");
    }

    const string Octet = @"(?:25[0-5]|2[0-4]\d|1?\d?\d)";
    static readonly Regex MacAddress = new Regex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b|" +
        @"\b(?:[0-9A-Fa-f]{4}\.){2}[0-9A-Fa-f]{4}\b|" +
        @"(?<!-)\b[0-9A-Fa-f]{12}\b", RegexOptions.None);
    static readonly Regex Ipv4Address = new Regex(@"(?<!version )\b(?:" + Octet + @"\.){3}" +
        Octet + @"\b", RegexOptions.None);
    // Hex groups with "::" or at least three colons, so times don't match.
    static readonly Regex Ipv6Address = new Regex(@"(?<![\w:])(?=[0-9A-Fa-f:]*(?:::|:[0-9A-Fa-f]*:" +
        @"[0-9A-Fa-f]*:))[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?:%\w+)?(?![\w:])",
        RegexOptions.None);

    // Hides network names, the password, and MAC, IPv4 and IPv6 addresses. Versions,
    // times and the last part of ids look alike but stay.
    internal static string Redact(string text, IEnumerable<string> names, string passphrase)
    {
        if (!string.IsNullOrEmpty(passphrase))
        {
            text = text.Replace(passphrase, "[password]");
        }
        // Longest first, so a name inside another doesn't leave part of it.
        foreach (string name in names.Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.Ordinal).OrderByDescending(n => n.Length))
        {
            if (text.IndexOf(name, StringComparison.Ordinal) < 0) { continue; }
            // Whole words only on word-character edges, so a short name doesn't take letters
            // out of other words while punctuation-edged names still match.
            string start = char.IsLetterOrDigit(name[0]) || name[0] == '_' ? @"(?<!\w)" : "";
            string end = char.IsLetterOrDigit(name[name.Length - 1]) ||
                name[name.Length - 1] == '_' ? @"(?!\w)" : "";
            text = Regex.Replace(text, start + Regex.Escape(name) + end, "[network name]");
        }
        if (!MayContainAddress(text)) { return text; }
        text = MacAddress.Replace(text, "[MAC address]");
        text = Ipv4Address.Replace(text, "[IPv4 address]");
        return Ipv6Address.Replace(text, "[IPv6 address]");
    }

    // Reject only runs that cannot match any of the patterns above. A MAC
    // needs twelve hex digits, IPv4 three dots and IPv6 three colons or "::".
    // Include Unicode digits for \d. Ordinary timestamps satisfy none of these.
    static bool MayContainAddress(string text)
    {
        int digits = 0, dots = 0, colons = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsDigit(c) || c >= 'A' && c <= 'F' || c >= 'a' && c <= 'f')
            {
                if (++digits == 12) { return true; }
            }
            else if (c == ':')
            {
                if (++colons == 3 || i > 0 && text[i - 1] == ':') { return true; }
            }
            else if (c == '.')
            {
                if (++dots == 3) { return true; }
            }
            else if (c != '-') { digits = dots = colons = 0; }
        }
        return false;
    }

    // Windows names Wi-Fi and cellular connections after their networks.
    internal static bool Named(SourceInfo s) =>
        s.IanaType == 71 || s.IanaType == 243 || s.IanaType == 244;

    // Only read ordinary local log files. The app rotates at LogLimit plus
    // the final line. Keep an oversized, locked or redirected log out of a ZIP.
    static byte[] ReadLog(string folder, string name)
    {
        if (string.IsNullOrEmpty(folder) || !LocalPath.IsLocalRoot(folder)) { return null; }
        try
        {
            string path = Path.Combine(folder, name);
            if (!File.Exists(path) || LocalPath.HasReparsePoint(folder) ||
                LocalPath.HasReparsePoint(path)) { return null; }
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                // Allow rotation and appends without following a growing log.
                long length = file.Length;
                if (length > LogLimit + 8192) { return null; }
                using var reader = new BinaryReader(file);
                byte[] snapshot = reader.ReadBytes((int)length);
                return snapshot.Length == length ? snapshot : null;
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Old logs may contain connection names and credentials that are no longer
    // available for redaction. Only export events with a known, fixed vocabulary.
    internal static string ExportEvents(byte[] log, IEnumerable<Check> checks)
    {
        var events = new HashSet<string>(StringComparer.Ordinal)
        {
            "The PC woke from sleep or hibernation.", "Diagnose: no problems.",
            "Auto-off: turned the hotspot off."
        };
        var results = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in Enum.GetNames(typeof(HotspotStatus))) { events.Add("Status: " + state); }
        foreach (var check in checks)
        {
            events.Add("Fix for " + check.Name + ": done.");
            events.Add("Fix for " + check.Name + ": see the window for details.");
            results.Add("Problem: " + check.Name);
            results.Add("Warning: " + check.Name);
        }
        // Append writes UTF-8 with a line terminator. An in-progress event
        // could have an allowlisted prefix and a suffix still to come.
        int complete = Array.LastIndexOf(log, (byte)'\n') + 1;
        // StreamReader would decode a UTF-16 or UTF-32 log from its byte order mark.
        if (complete >= 2 && (log[0] == 0xFE && log[1] == 0xFF || log[0] == 0xFF && log[1] == 0xFE) ||
            complete >= 4 && log[0] == 0 && log[1] == 0 && log[2] == 0xFE && log[3] == 0xFF)
        {
            var decoded = new StringBuilder();
            using (var reader = new StreamReader(new MemoryStream(log, 0, complete, false)))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string text = ExportedText(line, events, results);
                    if (text != null) { decoded.Append(line, 0, 21).AppendLine(text); }
                }
            }
            return decoded.ToString();
        }
        var eventBytes = new HashSet<ByteSlice>(ByteSliceComparer.Instance);
        foreach (string text in events) { eventBytes.Add(new ByteSlice(Encoding.UTF8.GetBytes(text))); }
        var resultBytes = new HashSet<ByteSlice>(ByteSliceComparer.Instance);
        foreach (string text in results) { resultBytes.Add(new ByteSlice(Encoding.UTF8.GetBytes(text))); }
        byte[] newline = Encoding.UTF8.GetBytes(Environment.NewLine);
        using var clean = new MemoryStream();
        // Split lines as StreamReader.ReadLine does, after its UTF-8 byte order mark.
        int pos = complete >= 3 && log[0] == 0xEF && log[1] == 0xBB && log[2] == 0xBF ? 3 : 0;
        while (pos < complete)
        {
            int start = pos;
            bool ascii = true;
            while (log[pos] != '\n' && log[pos] != '\r')
            {
                ascii &= log[pos] < 0x80;
                pos++;
            }
            int length = pos - start;
            if (log[pos] == '\r' && log[pos + 1] == '\n') { pos++; }
            pos++;
            // A UTF-16 code unit takes 1 to 4 bytes of UTF-8, so the
            // decoded length is at least a quarter of the byte length.
            if (length < 22 || length > 4 * 2048) { continue; }
            if (!ascii)
            {
                // Rare: decode only this line and match it as text.
                string text = ExportedText(Encoding.UTF8.GetString(log, start, length), events,
                    results);
                if (text == null) { continue; }
                clean.Write(log, start, 21);
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                clean.Write(bytes, 0, bytes.Length);
            }
            else
            {
                if (length > 2048 || !IsValidTimestamp(log, start)) { continue; }
                int message = start + 21, messageLength = length - 21;
                if (StartsWith(log, message, messageLength, StartedPrefix))
                {
                    clean.Write(log, start, 21);
                    clean.Write(ApplicationStarted, 0, ApplicationStarted.Length);
                }
                else if (eventBytes.Contains(new ByteSlice(log, message, messageLength)) ||
                    IsDiagnoseResult(log, message, messageLength, resultBytes))
                {
                    clean.Write(log, start, length);
                }
                else { continue; }
            }
            clean.Write(newline, 0, newline.Length);
        }
        return clean.Length == 0 ? "" :
            Encoding.UTF8.GetString(clean.GetBuffer(), 0, (int)clean.Length);
    }

    static readonly string[] DiagnoseSeparator = { "; " };
    static readonly byte[] StartedPrefix = Encoding.UTF8.GetBytes(
        "Started One Click Hotspot version ");
    static readonly byte[] DiagnosePrefix = Encoding.UTF8.GetBytes("Diagnose: ");
    static readonly byte[] ApplicationStarted = Encoding.UTF8.GetBytes("Application started.");
    const string TimestampShape = "0000-00-00 00:00:00  ";

    // The text exported after a line's timestamp, or null to leave the line out.
    static string ExportedText(string line, HashSet<string> events, HashSet<string> results)
    {
        if (line.Length < 22 || line.Length > 2048 || !IsValidTimestamp(line)) { return null; }
        string text = line.Substring(21);
        if (text.StartsWith("Started One Click Hotspot version ", StringComparison.Ordinal))
        {
            return "Application started.";
        }
        return events.Contains(text) ||
            text.StartsWith("Diagnose: ", StringComparison.Ordinal) &&
            text.EndsWith(".", StringComparison.Ordinal) &&
            text.Substring(10, text.Length - 11).Split(DiagnoseSeparator,
                StringSplitOptions.None).All(results.Contains) ? text : null;
    }

    // "Diagnose: " then allowlisted results split by "; " then ".", as ExportedText.
    static bool IsDiagnoseResult(byte[] log, int offset, int length, HashSet<ByteSlice> results)
    {
        if (length <= DiagnosePrefix.Length || log[offset + length - 1] != '.' ||
            !StartsWith(log, offset, length, DiagnosePrefix)) { return false; }
        int end = offset + length - 1;
        for (int pos = offset + DiagnosePrefix.Length; ; )
        {
            int next = pos;
            while (next + 1 < end && (log[next] != ';' || log[next + 1] != ' ')) { next++; }
            if (next + 1 >= end) { next = end; }
            if (!results.Contains(new ByteSlice(log, pos, next - pos))) { return false; }
            if (next == end) { return true; }
            pos = next + 2;
        }
    }

    static bool StartsWith(byte[] buffer, int offset, int length, byte[] prefix)
    {
        if (length < prefix.Length) { return false; }
        for (int i = 0; i < prefix.Length; i++)
        {
            if (buffer[offset + i] != prefix[i]) { return false; }
        }
        return true;
    }

    // Exactly what DateTime.TryParseExact accepts for "yyyy-MM-dd HH:mm:ss"
    // with the invariant culture, then the two spaces Append writes.
    static bool IsValidTimestamp(byte[] buffer, int offset)
    {
        for (int i = 0; i < TimestampShape.Length; i++)
        {
            if (!FitsShape(i, (char)buffer[offset + i])) { return false; }
        }
        return IsValidTime(Number(buffer, offset, 4), Number(buffer, offset + 5, 2),
            Number(buffer, offset + 8, 2), Number(buffer, offset + 11, 2),
            Number(buffer, offset + 14, 2), Number(buffer, offset + 17, 2));
    }

    static bool IsValidTimestamp(string line)
    {
        for (int i = 0; i < TimestampShape.Length; i++)
        {
            if (!FitsShape(i, line[i])) { return false; }
        }
        return IsValidTime(Number(line, 0, 4), Number(line, 5, 2), Number(line, 8, 2),
            Number(line, 11, 2), Number(line, 14, 2), Number(line, 17, 2));
    }

    static bool FitsShape(int index, char c) =>
        TimestampShape[index] == '0' ? c >= '0' && c <= '9' : c == TimestampShape[index];

    static int Number(byte[] buffer, int offset, int digits)
    {
        int value = 0;
        for (int i = 0; i < digits; i++) { value = value * 10 + buffer[offset + i] - '0'; }
        return value;
    }

    static int Number(string text, int offset, int digits)
    {
        int value = 0;
        for (int i = 0; i < digits; i++) { value = value * 10 + text[offset + i] - '0'; }
        return value;
    }

    static bool IsValidTime(int year, int month, int day, int hour, int minute, int second) =>
        year >= 1 && month >= 1 && month <= 12 && day >= 1 &&
        day <= DateTime.DaysInMonth(year, month) && hour <= 23 && minute <= 59 && second <= 59;

    readonly struct ByteSlice
    {
        public readonly byte[] Buffer;
        public readonly int Offset;
        public readonly int Length;

        public ByteSlice(byte[] buffer) : this(buffer, 0, buffer.Length) { }

        public ByteSlice(byte[] buffer, int offset, int length)
        {
            Buffer = buffer;
            Offset = offset;
            Length = length;
        }
    }

    sealed class ByteSliceComparer : IEqualityComparer<ByteSlice>
    {
        internal static readonly ByteSliceComparer Instance = new ByteSliceComparer();

        public bool Equals(ByteSlice x, ByteSlice y)
        {
            if (x.Length != y.Length) { return false; }
            for (int i = 0; i < x.Length; i++)
            {
                if (x.Buffer[x.Offset + i] != y.Buffer[y.Offset + i]) { return false; }
            }
            return true;
        }

        // FNV-1a
        public int GetHashCode(ByteSlice slice)
        {
            uint hash = 2166136261;
            for (int i = 0; i < slice.Length; i++)
            {
                hash = unchecked((hash ^ slice.Buffer[slice.Offset + i]) * 16777619);
            }
            return (int)hash;
        }
    }

    // A zip of the app and Windows versions, the checks and the log. Seen are the network
    // names read with the checks, which may since have changed.
    public static void WriteBundle(string path, IWindows os, IEnumerable<Check> checks,
        IEnumerable<string> seen) => WriteBundle(path, os, checks, seen, null);

    internal static void WriteBundle(string path, IWindows os, IEnumerable<Check> checks,
        IEnumerable<string> seen, Action<ZipArchive> beforeCommit,
        System.Threading.CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(path);
        string folder = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(folder)) { throw new IOException("Invalid destination path."); }
        if (Directory.Exists(fullPath)) { throw new UnauthorizedAccessException("The destination path is a folder."); }
        if (File.Exists(fullPath) && LocalPath.HasReparsePoint(fullPath))
        {
            throw new IOException("The destination file is redirected.");
        }
        var report = checks.ToList();
        AccessPoint ap;
        try
        {
            ap = os.ReadAccessPoint(AccessPointRead.Credentials);
        }
        catch (Exception)
        {
            // Without the current credentials we cannot redact older log entries.
            ap = null;
        }
        // The log and checks name the connection shared.
        cancellation.ThrowIfCancellationRequested();
        bool complete = !string.IsNullOrEmpty(ap?.Ssid) && !string.IsNullOrEmpty(ap.Passphrase);
        var names = new List<string>(seen) { ap?.Ssid };
        try
        {
            names.AddRange(os.Sources().Where(Named).Select(s => s.Name));
        }
        catch (Exception)
        {
            // Windows can't list them while a driver resets.
        }
        string gap = Environment.NewLine + Environment.NewLine;
        var files = new Dictionary<string, string>
        {
            { "about.txt", About(os) },
            {
                "diagnostics.txt", string.Join(gap, report.Select(c =>
                    DiagnoseForm.Words[c.Verdict] + ": " + c.Name + Environment.NewLine +
                    (!complete ? "Details omitted because credentials could not be checked." :
                        c.Verdict == Verdict.CantCheck ? "Check unavailable." : c.Text) +
                    (!complete || c.Fix == null ? "" : Environment.NewLine + "Fix offered: " +
                    c.FixLabel)))
            }
        };
        foreach (string name in new[] { OldLogName, LogName })
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] log = complete ? ReadLog(os.LogFolder(), name) : null;
            if (log != null) { files[name] = ExportEvents(log, report); }
        }
        var unique = names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal)
            .ToList();
        // Write to a sibling temporary file so a failure never leaves a partial ZIP
        // or overwrites an existing good file.
        cancellation.ThrowIfCancellationRequested();
        string temp = Path.Combine(folder, ".OneClickHotspot-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                using (var resource = typeof(Support).Assembly.GetManifestResourceStream("THIRD-PARTY-NOTICES.txt.gz"))
                using (var unzip = new GZipStream(resource, CompressionMode.Decompress))
                using (var entry = zip.CreateEntry("THIRD-PARTY-NOTICES.txt", CompressionLevel.Fastest).Open())
                {
                    unzip.CopyTo(entry, 32768);
                }
                foreach (var file in files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    using (var writer = new StreamWriter(
                        zip.CreateEntry(file.Key, CompressionLevel.Fastest).Open()))
                    {
                        writer.Write(Redact(file.Value, unique, ap?.Passphrase));
                    }
                }
                beforeCommit?.Invoke(zip);
            }
            cancellation.ThrowIfCancellationRequested();
            ReplaceFile(temp, fullPath);
            temp = null;
        }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }
    }

    static void ReplaceFile(string source, string destination)
    {
        if (File.Exists(destination) && LocalPath.HasReparsePoint(destination))
        {
            throw new IOException("The destination file is redirected.");
        }
        // MOVEFILE_REPLACE_EXISTING (0x1) | MOVEFILE_WRITE_THROUGH (0x8)
        if (!MoveFileEx(source, destination, 0x1 | 0x8))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 5) { throw new UnauthorizedAccessException(new Win32Exception(error).Message); }
            throw new IOException(new Win32Exception(error).Message, Marshal.GetHRForLastWin32Error());
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);
}

enum HotspotStatus
{
    Off,
    Starting,
    On,
    Stopping,
    Error,
    // Windows isn't saying whether the hotspot is on.
    Checking
}

interface IClock
{
    long Ms { get; }
    // Wall-clock time; it runs ahead of Ms only when the PC slept or the time was set.
    long UtcMs { get; }
    Task Delay(int milliseconds);
}

sealed class SystemClock : IClock
{
    readonly Stopwatch watch = Stopwatch.StartNew();

    public long Ms => watch.ElapsedMilliseconds;

    public long UtcMs => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

    public Task Delay(int milliseconds) => Task.Delay(milliseconds);
}

// Turns the hotspot on and off, and keeps it on while the user wants it on. It runs on
// the UI thread and reaches Windows only through IWindows, so tests drive it with fakes.
sealed class HotspotController
{
    const int StartAttempts = 4, StopAttempts = 3, InternetWaitMs = 120000;
    const int DropLimit = 3, DropWindowMs = 60000, StuckMs = 45000, LateMs = 120000;
    const int FollowMs = 30000, RadioMs = 5000;
    // Windows' power saving turns a hotspot off after 5 minutes with no devices.
    const int IdleOffMs = 300000, HealthMs = 60000;
    // After a wake, a hotspot Windows turned off waits 3 s for the network to settle, 2 s
    // more after each change, and at most 10 s, before it's turned back on. A wall clock
    // more than 20 s ahead of the poll clock is a wake nothing reported.
    const int WakeSettleMs = 3000, WakeSettleStepMs = 2000, WakeSettleMaxMs = 10000;
    const int DriftMs = 20000;
    const string BusyText = "Wait until the hotspot has finished turning on or off, saving " +
        "settings or repairing.";
    // Auto-off warns 5 minutes before, and polls quickly in its last 20 seconds.
    const long AutoOffWarnMs = 300000, AutoOffFastMs = 20000;
    const string AutoOffLog = "Auto-off: turned the hotspot off.";
    static readonly string[] AutoOffChoices = { "30", "60", "120", "240" };
    readonly IWindows os;
    readonly IClock clock;
    readonly Queue<long> drops = new Queue<long>();
    // state: the latest one read; last: the latest On or Off, to spot drops.
    TetherState state = TetherState.Unknown, last = TetherState.Unknown;
    long transitionSince = -1, unknownSince = -1;
    // The hotspot was turned on again once since Windows stopped saying whether it's on.
    bool unknownRetried;
    // When the hotspot last had devices or came on; when its health was last checked;
    // until when drops don't count, as the network settles after waking or a change.
    long activeMs, checkedMs, graceUntil;
    // The connection this app started the hotspot on, as it was then; null when the
    // hotspot was started elsewhere.
    SourceInfo sharing;
    // Windows' internet connection, the count of connection changes and the time at the
    // last check of what to share; the count at the previous poll. The count is raised on
    // a worker.
    string followedInternet;
    long followedChanges, followedMs, seenChanges, networkChanges;
    bool started, failed, polling, repairing;
    // One change to the hotspot runs at a time: a start or stop, a settings write or a
    // repair. A turn on or off asked meanwhile is queued and applied after it.
    bool busy, queued, switching;
    // Counts the user's turn on and off clicks, and the count when the change in progress
    // began: a change overruled since leaves the hotspot as the user last asked.
    long intent, intentAtStart;
    // A start that finds nothing to share waits for a connection to come: automatic, as
    // at sign-in or when Windows turned the hotspot off. Armed when it gave up, with the
    // connection change count and the time it last looked.
    bool automatic, armed;
    long armedChanges, armedMs;
    // A start Windows timed out on may still come through until lateUntil; lateIntent is
    // the intent count when it began.
    long lateUntil, lateIntent;
    // A repair couldn't start the internet sharing driver, and it stayed in error 31.
    bool natWedged;
    SourceInfo repairConsent;
    long revision;
    // What the log last recorded.
    HotspotStatus loggedStatus;
    // The PC is going to sleep: a hotspot Windows turns off isn't turned back on.
    bool suspending;
    // When the PC last woke, until when to let its network settle, and the change count
    // last seen while settling.
    long resumedAt, settleUntil, settleChanges;
    // Both clocks at the last poll, to spot a wake nothing reported.
    long lastPollMs, lastPollUtc;
    bool clocked;
    bool displayOff, offSincePoll;
    internal bool DisplayOff
    {
        get => displayOff;
        set { displayOff = value; offSincePoll |= value; }
    }
    // The auto-off countdown: what was left at the last look, both clocks then, and
    // whether it warned. Expired marks a sleep it ran out in, to stop the radio after.
    bool autoOffActive, autoOffWarned, autoOffExpired;
    long autoOffRemainingMs, autoOffPrevMs, autoOffPrevUtc;

    public HotspotController(IWindows os, IClock clock)
    {
        this.os = os;
        this.clock = clock;
        os.NetworkChanged += () => System.Threading.Interlocked.Increment(ref networkChanges);
        AutoOffMinutes = ParseAutoOff(os.ReadSetting("autoOff"));
    }

    public bool Busy => busy;

    // False for a command from the command line: no questions and no wait for internet.
    public bool Interactive { get; set; } = true;

    // The last start stayed off because a metered connection needed a yes nobody could give.
    public bool MeteredBlocked { get; private set; }

    // Whether polls also list the devices while hidden, for the new-device alert.
    public bool WatchClients { get; set; }

    // The last poll listed every device Windows counted on a running hotspot.
    public bool ClientsComplete { get; private set; }

    internal bool LastNetworkWriteVerified { get; private set; }

    // Minutes until the hotspot turns itself off after it comes on; 0 for never.
    public int AutoOffMinutes { get; private set; }

    internal static int ParseAutoOff(string value) =>
        Array.IndexOf(AutoOffChoices, value) >= 0 ?
            int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    public void SetAutoOffMinutes(int minutes)
    {
        string value = minutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        minutes = ParseAutoOff(value);
        try
        {
            os.WriteSetting("autoOff", minutes > 0 ? value : null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException ||
            ex is System.Security.SecurityException)
        {
            Message = "Turn off automatically applies until the app closes; Windows didn't " +
                "let it be saved.";
        }
        AutoOffMinutes = minutes;
        ClearAutoOff();
        if (minutes > 0 && (Wanted || Status == HotspotStatus.On))
        {
            ArmAutoOff();
        }
        Update();
    }

    public long AutoOffRemainingMs => autoOffActive ?
        Math.Max(0, CurrentAutoOffRemainingMs(clock.Ms, clock.UtcMs)) : 0;

    // In UTC, from the injected clock, so tests get the same time each run.
    public DateTime? AutoOffAt => autoOffActive ?
        new DateTime(clock.UtcMs * TimeSpan.TicksPerMillisecond +
            AutoOffRemainingMs * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc) :
        (DateTime?)null;

    // Sleep can stop the monotonic clock and a time sync can move the wall clock back, so
    // the larger forward step of the two counts.
    long CurrentAutoOffRemainingMs(long now, long utc) => autoOffRemainingMs -
        Math.Max(Math.Max(0, now - autoOffPrevMs), Math.Max(0, utc - autoOffPrevUtc));

    void ArmAutoOff()
    {
        autoOffActive = AutoOffMinutes > 0;
        autoOffRemainingMs = AutoOffMinutes * 60000L;
        autoOffPrevMs = clock.Ms;
        autoOffPrevUtc = clock.UtcMs;
        autoOffWarned = autoOffExpired = false;
    }

    void ClearAutoOff()
    {
        autoOffActive = autoOffWarned = false;
        autoOffRemainingMs = 0;
    }

    void MarkAutoOffDue()
    {
        Wanted = automatic = armed = false;
        ClearAutoOff();
        autoOffExpired = true;
    }

    // Moves the countdown on; true once it has run out. Warns once, 5 minutes before.
    bool AdvanceAutoOff(long now, long utc)
    {
        if (!autoOffActive) { return false; }
        autoOffRemainingMs = CurrentAutoOffRemainingMs(now, utc);
        autoOffPrevMs = now;
        autoOffPrevUtc = utc;
        if (autoOffRemainingMs <= 0)
        {
            autoOffRemainingMs = 0;
            return true;
        }
        if (autoOffRemainingMs <= AutoOffWarnMs && !autoOffWarned)
        {
            autoOffWarned = true;
            Message = "Auto-off will turn the hotspot off in 5 minutes.";
        }
        return false;
    }

    // As if the user turned it off. Logs success only once the radio is confirmed off,
    // and keeps the expired state across failures so the next poll retries instead of rearming.
    async Task ExpireAutoOff()
    {
        await TurnOff();
        if (state == TetherState.Off && !failed)
        {
            autoOffExpired = false;
            os.Log(AutoOffLog);
            Message = "Auto-off turned the hotspot off.";
            Update();
        }
        else if (!Wanted)
        {
            autoOffExpired = true;
            Update();
        }
    }

    bool AutoOffExpiredBeforeStart()
    {
        if (!AdvanceAutoOff(clock.Ms, clock.UtcMs)) { return false; }
        Wanted = automatic = armed = false;
        ClearAutoOff();
        autoOffExpired = false;
        os.Log(AutoOffLog);
        Message = "Auto-off turned the hotspot off.";
        return true;
    }

    void ClearClients()
    {
        Clients = Array.Empty<ClientInfo>();
        DeviceCount = 0;
        ClientsComplete = false;
    }

    // A command from another copy or the command line, answered with a pipe reply byte.
    public async Task<byte> RunHeadlessCommand(byte cmd)
    {
        if (cmd != LocalCommandPipe.CmdOn && cmd != LocalCommandPipe.CmdOff &&
            cmd != LocalCommandPipe.CmdToggle)
        {
            return LocalCommandPipe.ReplyFailed;
        }
        if (busy) { return LocalCommandPipe.ReplyBusy; }
        bool on = cmd == LocalCommandPipe.CmdOn || cmd == LocalCommandPipe.CmdToggle &&
            !(TurnsOff || os.Tether().State == TetherState.On);
        // No one is there to answer a question or watch a 2 minute wait.
        var ask = Ask;
        bool interactive = Interactive;
        Ask = null;
        Interactive = false;
        try
        {
            if (on)
            {
                await TurnOn();
                return MeteredBlocked ? LocalCommandPipe.ReplyMetered :
                    Wanted && !failed ? LocalCommandPipe.ReplyOk : LocalCommandPipe.ReplyFailed;
            }
            await TurnOff();
            return !Wanted && !failed ? LocalCommandPipe.ReplyOk : LocalCommandPipe.ReplyFailed;
        }
        finally
        {
            Ask = ask;
            Interactive = interactive;
        }
    }

    public event Action Changed;

    public HotspotStatus Status { get; private set; }

    public bool Wanted { get; private set; }

    // Windows refused a start, or the hotspot turned itself off, since the user last
    // turned it on or off.
    public bool StartFailed { get; private set; }

    // The latest thing to tell the user, in plain words, or "".
    public string Message { get; private set; } = "";

    public IReadOnlyList<ClientInfo> Clients { get; private set; } = Array.Empty<ClientInfo>();

    // Whether polls list the devices, as the window shows them. Unlisted, Clients is
    // empty and DeviceCount is Windows' count.
    public bool ShowsClients { get; set; } = true;

    public int DeviceCount { get; private set; }

    public int MaxClients { get; private set; }

    // While waiting for an internet connection to share, the seconds left; otherwise 0.
    public int WaitSeconds { get; private set; }

    // The connection the user chose to share, or null to choose automatically.
    public string ChosenSource => os.ReadSetting("source");

    // How many times Windows said its connections changed.
    public long NetworkChanges => System.Threading.Interlocked.Read(ref networkChanges);

    // Asks the user a yes/no question. Unset, the answer is no.
    public Func<string, Task<bool>> Ask;

    public bool TurnsOff => Wanted || Status == HotspotStatus.On;

    // Nothing needs a quick look: the hotspot is on, or off as wanted, and no change, drop,
    // late start, wake, wait for a connection or network change not yet followed is being
    // watched. Polls can be far apart.
    public bool Steady
    {
        get
        {
            long now = clock.Ms;
            long changes = System.Threading.Interlocked.Read(ref networkChanges);
            // Back off only after a persistent unknown has settled to idle.
            // A network change, sharing, client monitoring or a timer stays fast.
            bool idleUnknown = state == TetherState.Unknown && unknownSince >= 0 &&
                Status == HotspotStatus.Off && last != TetherState.On && !WatchClients &&
                AutoOffMinutes == 0;
            return !busy && !started && !armed && !autoOffExpired && drops.Count == 0 && now >= graceUntil &&
                now >= lateUntil && now >= settleUntil && changes == seenChanges &&
                (state == TetherState.On && (!Wanted || sharing == null ||
                    changes == followedChanges) || (state == TetherState.Off || idleUnknown) && !Wanted) &&
                (!autoOffActive || CurrentAutoOffRemainingMs(now, clock.UtcMs) > AutoOffFastMs);
        }
    }

    public Task Toggle() => TurnsOff ? TurnOff() : TurnOn();

    public Task TurnOn() => TurnOn(false);

    // At sign-in, connections can take longer to come than a start waits for one.
    public Task TurnOnAtSignIn() => TurnOn(true);

    Task TurnOn(bool automatic)
    {
        intent++;
        this.automatic = automatic;
        armed = false;
        Wanted = true;
        failed = StartFailed = MeteredBlocked = false;
        Message = "";
        drops.Clear();
        // A fresh start counts down from the beginning.
        ClearAutoOff();
        autoOffExpired = false;
        return Apply();
    }

    // Never refused: a change in progress finishes without restarting the hotspot, then
    // the hotspot is stopped.
    public Task TurnOff()
    {
        intent++;
        automatic = armed = false;
        Wanted = false;
        failed = StartFailed = false;
        Message = "";
        drops.Clear();
        ClearAutoOff();
        autoOffExpired = false;
        return Apply();
    }

    // The user turned the hotspot on or off since the change in progress began.
    bool Overruled => intent != intentAtStart;

    // The PC is going to sleep, or into Modern Standby. Windows turns the hotspot off; it
    // comes back after the wake.
    public void Suspending()
    {
        revision++; // Ignore a poll still reading the pre-suspend network.
        suspending = true;
    }

    // The PC woke from sleep or hibernation. Windows turned the hotspot off and may do
    // so again while the network comes back; once it settles, a poll turns it back on.
    // Time asleep isn't time without devices, and earlier drops don't count.
    public void Resumed()
    {
        revision++;
        // Time up while asleep: no recovery, and the next poll stops a radio that's still on.
        if (AdvanceAutoOff(clock.Ms, clock.UtcMs))
        {
            MarkAutoOffDue();
            Update();
        }
        os.Log("The PC woke from sleep or hibernation.");
        suspending = false;
        drops.Clear();
        transitionSince = -1;
        long now = clock.Ms;
        activeMs = now;
        graceUntil = now + DropWindowMs;
        resumedAt = now;
        settleUntil = now + WakeSettleMs;
        settleChanges = System.Threading.Interlocked.Read(ref networkChanges);
        clocked = false;
    }

    // Whether a hotspot Windows turned off after a wake waits: while the network keeps
    // changing, 2 s at a time, but no longer than 10 s after the wake.
    bool Settling(long now, long changes)
    {
        if (changes != settleChanges && now < resumedAt + WakeSettleMaxMs)
        {
            settleChanges = changes;
            settleUntil = Math.Min(Math.Max(settleUntil, now + WakeSettleStepMs),
                resumedAt + WakeSettleMaxMs);
        }
        return now < settleUntil;
    }

    public async Task Poll()
    {
        if (busy || polling || suspending)
        {
            return;
        }
        polling = true;
        try { await PollCore(); }
        finally { polling = false; }
    }

    async Task PollCore()
    {
        long now = clock.Ms;
        // Belt and braces: the PC slept, but no wake was reported.
        long utc = clock.UtcMs;
        // The performance counter can advance through sleep too. With the display
        // off, a gap beyond two slow timer ticks suggests desktop execution paused.
        if (clocked && (utc - lastPollUtc - (now - lastPollMs) > DriftMs ||
            offSincePoll && now - lastPollMs > 2 * HotspotForm.SlowPollMs))
        {
            Resumed();
        }
        offSincePoll = displayOff;
        clocked = true;
        lastPollMs = now;
        lastPollUtc = utc;
        if (AdvanceAutoOff(now, utc)) { MarkAutoOffDue(); }
        long version = revision;
        bool checkHealth = now - checkedMs >= HealthMs;
        bool idle = now - activeMs >= IdleOffMs;
        bool wanted = Wanted;
        // What to share is checked again when Windows' internet connection moves, once its
        // connections have stopped changing for a poll, and every half a minute.
        long changes = System.Threading.Interlocked.Read(ref networkChanges);
        bool settled = changes == seenChanges;
        seenChanges = changes;
        bool follow = wanted && sharing != null;
        bool due = follow && (settled && changes != followedChanges ||
            now - followedMs >= FollowMs);
        bool retry = armed && !wanted && (settled && changes != armedChanges ||
            now - armedMs >= FollowMs);
        string followed = followedInternet;
        bool list = ShowsClients;
        bool watch = WatchClients;
        // Without an answer in time, it's as if Windows can't say.
        var snapshot = (Info: new TetherInfo(),
            Clients: (IReadOnlyList<ClientInfo>)Array.Empty<ClientInfo>(), Internet: (string)null,
            Sources: (IReadOnlyList<SourceInfo>)null, Health: (string)null, Wedged: (string)null,
            IdledOff: false, ReadClients: false, ClientsFailed: false);
        try
        {
            // An expired timer only needs the radio state. Don't wait for
            // names, clients or network health before stopping sharing.
            if (autoOffExpired)
                snapshot.Info = await os.ReadAsync(os.Tether, forAutoOff: true);
            else snapshot = await os.ReadAsync(() =>
            {
                var current = os.Tether();
                bool readClients = current.State == TetherState.On &&
                    (list || watch && current.Clients > 0);
                bool clientsFailed = false;
                IReadOnlyList<ClientInfo> clients = Array.Empty<ClientInfo>();
                if (readClients)
                {
                    // The state and count still stand when the list can't be read.
                    try { clients = os.Clients(); }
                    catch (Exception) { clientsFailed = true; }
                }
                bool readInternet = retry || follow && current.State == TetherState.On;
                string internet = readInternet ? os.InternetSourceId() : null;
                var sources = retry || follow && current.State == TetherState.On &&
                    (due || internet != followed) ? Sources() : null;
                string health = current.State == TetherState.On && checkHealth ?
                    Unhealthy(readInternet, internet) : null;
                // It turned itself off: whether it can come back before the PC restarts,
                // and whether Windows' power saving did it.
                bool off = wanted && current.State == TetherState.Off;
                string wedged = off && NatWedged() ? Diagnostics.WedgedText(os) : null;
                bool idledOff = off && idle && os.PowerSaving() == true;
                return (current, clients, internet, sources, health, wedged, idledOff,
                    readClients, clientsFailed);
            });
        }
        catch (Exception)
        {
            // Read again at the next poll.
        }
        // A user's click or resume while a read was in flight wins over this snapshot.
        if (busy || revision != version) { return; }
        var info = snapshot.Info;
        state = info.State;
        ClientsComplete = false;
        if (state == TetherState.On || state == TetherState.Off)
        {
            // It was on, or had just been started, and now is off. A 3 s poll can miss a
            // short On, so a start followed by Off counts too. A moment in transition
            // between two Ons doesn't.
            if ((last == TetherState.On || started) && state == TetherState.Off && Wanted &&
                now >= graceUntil && !suspending)
            {
                drops.Enqueue(now);
                StartFailed = true;
            }
            started = false;
            last = state;
        }
        transitionSince = state != TetherState.Transition ? -1 :
            transitionSince < 0 ? now : transitionSince;
        unknownSince = state != TetherState.Unknown ? -1 :
            unknownSince < 0 ? now : unknownSince;
        unknownRetried = unknownRetried && state == TetherState.Unknown;
        while (drops.Count > 0 && now - drops.Peek() > DropWindowMs)
        {
            drops.Dequeue();
        }
        // Auto-off comes before any recovery: a radio still on after an expired sleep or
        // failed turn-off is stopped instead of rearming, and success logs only when off.
        if (autoOffExpired)
        {
            if (state == TetherState.On)
            {
                await ExpireAutoOff();
                return;
            }
            if (state == TetherState.Off)
            {
                autoOffExpired = false;
                os.Log(AutoOffLog);
                Message = "Auto-off turned the hotspot off.";
            }
        }
        else
        {
            if (!Wanted && state == TetherState.Off) { ClearAutoOff(); }
            else if (state == TetherState.On && AutoOffMinutes > 0 && !autoOffActive) { ArmAutoOff(); }
        }
        bool stuck = transitionSince >= 0 && now - transitionSince > StuckMs;
        // Windows stopped saying whether the hotspot is on: it's turned on again once.
        if (Wanted && unknownSince >= 0 && now - unknownSince > StuckMs && !unknownRetried)
        {
            unknownSince = now;
            unknownRetried = true;
            Message = "Windows stopped saying whether the hotspot is on, so One Click " +
                "Hotspot turned it on again.";
            await Apply();
            return;
        }
        stuck = stuck || unknownRetried && now - unknownSince > StuckMs;
        // Turning it back on would only drop again.
        if (Wanted && snapshot.Wedged != null)
        {
            Wanted = false;
            await Apply();
            Fail("The hotspot turned itself off, so One Click Hotspot stopped trying. " +
                snapshot.Wedged);
            return;
        }
        if (Wanted && (drops.Count >= DropLimit || stuck))
        {
            string why = state == TetherState.Unknown ? "Windows stopped saying whether the " +
                "hotspot is on" : stuck ? "Windows got stuck turning the hotspot on or off" :
                "The hotspot turned itself off " + DropLimit + " times in a minute";
            Wanted = false;
            await Apply();
            Fail(why + ", so One Click Hotspot stopped trying.");
            return;
        }
        // A start Windows timed out on came through after all: kept if the user hasn't
        // turned the hotspot on or off since, otherwise stopped.
        if (!Wanted && state == TetherState.On && now < lateUntil)
        {
            lateUntil = 0;
            if (intent != lateIntent)
            {
                await Apply();
                return;
            }
            Wanted = true;
            failed = StartFailed = false;
            Message = "Windows turned the hotspot on after all.";
            activeMs = checkedMs = now;
        }
        if (retry)
        {
            armedChanges = changes;
            armedMs = now;
            if (armed && !Wanted && snapshot.Sources != null &&
                Pick(snapshot.Sources, snapshot.Internet, ChosenSource) != null)
            {
                armed = false;
                Wanted = true;
                failed = StartFailed = false;
                Message = "";
                drops.Clear();
                await Apply();
                return;
            }
        }
        // Not while the PC goes to sleep, or its network settles after a wake.
        if (Wanted && state == TetherState.Off && !suspending && !Settling(now, changes))
        {
            automatic = true;
            Message = snapshot.IdledOff ? "Windows turned the hotspot off after 5 minutes " +
                "with no devices, so One Click Hotspot turned it back on. To stop this, " +
                "choose Keep hotspot on with no devices." :
                "Windows turned the hotspot off, so One Click Hotspot turned it back on.";
            await Apply();
            return;
        }
        MaxClients = info.MaxClients;
        Clients = snapshot.Clients;
        DeviceCount = state != TetherState.On ? 0 : list && !snapshot.ClientsFailed ?
            Math.Max(Clients.Count, Math.Max(0, info.Clients)) : Math.Max(0, info.Clients);
        ClientsComplete = state == TetherState.On && (snapshot.ReadClients ?
            !snapshot.ClientsFailed && (info.Clients < 0 || Clients.Count >= info.Clients) :
            info.Clients == 0 && (list || watch));
        if (DeviceCount > 0)
        {
            activeMs = now;
        }
        if (Wanted && state == TetherState.On && sharing != null && snapshot.Sources != null &&
            await Follow(now, changes, snapshot.Internet, snapshot.Sources))
        {
            return;
        }
        if (state == TetherState.On && now - checkedMs >= HealthMs)
        {
            checkedMs = now;
            Message = snapshot.Health ?? Message;
        }
        Update();
    }

    // The hotspot moves when another connection is now the one to share, and its user
    // is asked again when the shared connection joined a network that costs data. Drops
    // while the network settles don't count. Returns whether anything was changed.
    async Task<bool> Follow(long now, long changes, string internet,
        IReadOnlyList<SourceInfo> sources)
    {
        if (internet != followedInternet || changes != followedChanges)
        {
            graceUntil = now + DropWindowMs;
        }
        followedInternet = internet;
        followedChanges = changes;
        followedMs = now;
        var pick = Pick(sources, internet, ChosenSource);
        var current = sources.FirstOrDefault(s => s.Id == sharing.Id);
        // With nothing to share, it's checked again later.
        if (pick == null || pick == current && SameCost(current, sharing))
        {
            return false;
        }
        if (pick == current)
        {
            await Exclusive(async () =>
            {
                if (await Consent(current))
                {
                    sharing = current;
                }
                else if (!Overruled)
                {
                    await Switch();
                }
            });
            return true;
        }
        string error = null;
        await Exclusive(async () => error = await Cycle());
        if (error == null && !Overruled && sharing != null)
        {
            Message = "The internet connection changed, so the hotspot now shares " +
                sharing.Label + ".";
            Update();
        }
        return true;
    }

    // Runs on a worker: a failed DNS lookup must not block buttons or tray clicks.
    string Unhealthy(bool hasInternet, string internet)
    {
        try
        {
            if (NatWedged())
            {
                return Diagnostics.WedgedText(os);
            }
            // Without internet on this PC, lookups fail for a reason the user can see, so
            // an offline PC isn't kept waiting on a lookup. An upstream DNS error still
            // means this PC answered.
            if ((hasInternet ? internet : os.InternetSourceId()) == null)
            {
                return null;
            }
            return os.DnsProbe(os.IcsGateway()) != DnsProbeResult.Blocked ? null :
                "Devices on the hotspot can't look up websites, because this PC isn't " +
                "answering their requests (DNS). Diagnose shows what may be blocking it.";
        }
        catch (Exception)
        {
            // Windows didn't answer; checked again in a minute.
            return null;
        }
    }

    // Whether the internet sharing driver can't load again until the PC restarts: it isn't
    // running, and it failed to unload since Windows started or a repair couldn't start it.
    // Windows' log is read only while the driver isn't running.
    internal bool NatWedged(ServiceInfo driver = null)
    {
        try
        {
            driver = driver ?? os.Service("ipnat");
            return (!driver.Running || driver.ExitCode == 31) &&
                (natWedged && driver.ExitCode == 31 || os.NatUnloadFailed());
        }
        catch (Exception)
        {
            // Windows didn't answer, so the driver isn't known to be stuck.
            return false;
        }
    }

    // Windows takes an SSID of 1-32 printable UTF-8 bytes and a passphrase of 8-63
    // printable ASCII characters. Anything else is refused here, before Windows sees it.
    internal static string NetworkProblem(string ssid, string passphrase)
    {
        int problem = NativeCore.Validate(ssid, passphrase);
        if (problem == 1)
        {
            return "The network name must be 1 to 32 bytes long, with visible text and " +
                "no control characters. Accented letters, other alphabets and emoji " +
                "take 2 to 4 bytes each.";
        }
        if (problem == 2)
        {
            return "The password must be 8 to 63 characters, using only English letters, " +
                "digits, spaces and the symbols on a US keyboard.";
        }
        return null;
    }

    // The connection to share: the user's choice while it has internet; otherwise a
    // physical adapter with internet, the one Windows uses first, as devices on a hotspot
    // sharing a VPN or virtual adapter often get no internet. Null when nothing has
    // internet.
    internal static SourceInfo Pick(IEnumerable<SourceInfo> sources, string internetId,
        string chosen)
    {
        return NativeCore.Pick(sources, internetId, chosen);
    }

    // Shares this connection from now on, or chooses automatically when null. A running
    // hotspot restarts to switch. Returns what went wrong, or null.
    public Task<string> ChooseSource(string id) => Gated(() => SwitchSource(id));

    async Task<string> SwitchSource(string id)
    {
        os.WriteSetting("source", id);
        return os.Tether().State == TetherState.On ? await Cycle() : null;
    }

    // Runs a change as the one in progress, or says to wait for the one running. Returns
    // what went wrong, or null.
    async Task<string> Gated(Func<Task<string>> change)
    {
        if (busy)
        {
            Message = BusyText;
            Update();
            return Message;
        }
        string error = null;
        await Exclusive(async () => error = await change());
        return error;
    }

    // Runs a change as the one in progress, then a turn on or off asked meanwhile. The
    // caller has checked that no other change is running.
    async Task Exclusive(Func<Task> change)
    {
        busy = true;
        revision++;
        intentAtStart = intent;
        try
        {
            await change();
        }
        finally
        {
            while (queued)
            {
                queued = false;
                await Switch();
            }
            busy = false;
            state = os.Tether().State;
            if (state == TetherState.On)
            {
                // Turned on, or found on: idle time and health count from now.
                activeMs = checkedMs = clock.Ms;
            }
            else
            {
                ClearClients();
                if (state == TetherState.Off)
                {
                    sharing = null;
                    if (!Wanted)
                    {
                        // Off for good, as after a failure: nothing left to count down.
                        ClearAutoOff();
                    }
                }
            }
            Update();
        }
    }

    // Starts or stops the hotspot, as wanted, within a change.
    async Task Switch()
    {
        // What this does to the hotspot must not count as drops.
        last = TetherState.Unknown;
        started = false;
        transitionSince = -1;
        switching = true;
        Update();
        try
        {
            if (Wanted)
            {
                await Start();
            }
            else
            {
                await Stop();
            }
        }
        catch (Exception ex)
        {
            Wanted = false;
            Fail("Something unexpected went wrong: " + ex.Message);
        }
        finally
        {
            switching = false;
        }
    }

    // Stops the hotspot and starts it again, as switching connections needs, unless the
    // user turns it on or off meanwhile. Returns what went wrong, or null.
    async Task<string> Cycle()
    {
        failed = StartFailed = false;
        Message = "";
        drops.Clear();
        Wanted = false;
        await Switch();
        if (!failed && !Overruled)
        {
            Wanted = true;
            await Switch();
        }
        return failed ? Message : null;
    }

    // One change, so the poller's recovery and the user's settings stay out of a
    // deliberate service or adapter reset. restarting says whether the PC restarts next.
    public async Task Repair(IList<Check> fixes, Action<string> progress,
        SourceInfo metered = null, Func<bool> restarting = null)
    {
        if (busy)
        {
            foreach (var fix in fixes) { fix.Error = BusyText; }
            return;
        }
        await Exclusive(async () =>
        {
            // Only until the repair ends: a turn on queued meanwhile asks as usual.
            repairing = true;
            repairConsent = metered;
            try { await RepairAll(fixes, progress, restarting); }
            finally
            {
                repairConsent = null;
                repairing = false;
            }
        });
    }

    async Task RepairAll(IList<Check> fixes, Action<string> progress, Func<bool> restarting)
    {
        var driver = fixes.FirstOrDefault(c => c.Driver);
        bool wasOn = driver != null && (Wanted || os.Tether().State == TetherState.On);
        var elevated = fixes.Where(c => c.FixNeedsAdmin).ToList();
        var local = fixes.Where(c => !c.FixNeedsAdmin && c.Target == null).ToList();
        var radio = local.FirstOrDefault(c => c.Mode == 2);
        if (radio != null && !elevated.Any(c => c.Mode == 1 ||
            c.Operations.Contains(Admin.WlanService)))
        {
            await ApplyFix(radio, radio.Fix);
            local.Remove(radio);
        }
        bool attempted = false;
        if (elevated.Count > 0)
        {
            progress("Repairing the adapter, services or driver...");
            attempted = await Admin.Batch(os, elevated, fixes.Count == 1);
        }
        // Settings are changed here directly, as this repair is the change in progress.
        var band = local.FirstOrDefault(c => c.Mode == 8);
        var security = local.FirstOrDefault(c => c.Mode == 9);
        foreach (var fix in local.Where(c => c != security || band == null))
        {
            // One write and one hotspot restart for the band and security.
            await ApplyFix(fix, fix.Mode == 8 || fix.Mode == 9 ?
                () => NetworkFix(band?.BandTarget, security != null) :
                fix.Mode == 5 ? () => SwitchSource(null) :
                fix.Mode == 6 ? () => PowerSavingFix(false) : fix.Fix);
        }
        if (band != null && security != null)
        {
            security.Error = band.Error;
        }
        if (driver != null && attempted)
        {
            progress("Checking the driver and testing hotspot startup...");
            try { await VerifyDriver(driver, wasOn); }
            catch (Exception ex)
            {
                driver.Error = "Could not verify the repair. " + ex.Message;
            }
        }
        // Settings can't repair policies, hardware or a router. Open each page once, unless
        // the PC restarts next and would close it.
        bool restart = restarting?.Invoke() == true;
        foreach (var group in fixes.Where(c => c.Target != null).GroupBy(c => c.Target))
        {
            var first = group.First();
            if (restart)
            {
                first.Error = "Not opened, as the PC was set to restart next.";
            }
            else
            {
                await ApplyFix(first, first.Fix);
            }
            foreach (var fix in group) { fix.Error = first.Error; }
        }

        async Task ApplyFix(Check fix, Func<Task<string>> action)
        {
            progress(fix.FixLabel + "...");
            try { fix.Error = await action(); }
            catch (Exception ex) { fix.Error = "The fix didn't work: " + ex.Message; }
        }
    }

    async Task VerifyDriver(Check driver, bool wasOn)
    {
        driver.NeedsRestart = false;
        bool Running()
        {
            var service = os.Service("ipnat");
            return service.Exists && service.Running && service.ExitCode != 31;
        }
        if (Running())
        {
            if (Overruled)
            {
                driver.Error = "The driver is running. The hotspot startup test was " +
                    "skipped, because the hotspot was turned on or off during the repair.";
                return;
            }
            // With sharing capability, which only the full read has.
            var source = (await ReadSources(diagnostic: true)).Pick;
            if (source == null)
            {
                driver.Error = "The driver is running. Connect to the internet to test startup.";
                return;
            }
            if (source.Capability.StartsWith("Disabled"))
            {
                driver.Error = "The driver is running. Check Sharing allowed before testing.";
                return;
            }
            if (os.Tether().State == TetherState.On)
            {
                await Cycle();
            }
            else
            {
                failed = StartFailed = false;
                Message = "";
                drops.Clear();
                Wanted = true;
                await Switch();
            }
            try
            {
                if (os.Tether().State == TetherState.On && !failed && Running()) { return; }
                if (!failed && (!Wanted || Overruled))
                {
                    driver.Error = "The hotspot startup test was canceled. " + Message;
                    return;
                }
            }
            finally
            {
                // Off again if it was off, unless the user has decided since.
                if (!wasOn && !Overruled && os.Tether().State == TetherState.On)
                {
                    Wanted = false;
                    await Switch();
                    if (failed) { driver.Error = Message; }
                }
            }
        }
        else
        {
            var service = os.Service("ipnat");
            natWedged = !service.Running && service.ExitCode == 31;
        }
        driver.NeedsRestart = true;
        driver.Error = "The driver or hotspot did not start. " + Diagnostics.RestartText(os);
    }

    public Task<string> FixNetwork(string band, bool security) =>
        Gated(() => NetworkFix(band, security));

    async Task<string> NetworkFix(string band, bool security)
    {
        // Use the current credentials, even if they changed since Diagnose opened. WPA2
        // isn't allowed on 6 GHz, so it takes any band.
        var ap = await os.ReadAsync(() => os.ReadAccessPoint());
        if (band == "TwoPointFourGigahertz" && ap.Band == band && !security)
        {
            return null;
        }
        if (band == "TwoPointFourGigahertz" &&
            (ap.Bands?.Contains(band) != true || ap.Security != null &&
                ap.Securities.Length > 0 && !ap.Securities.Contains(ap.Security)))
        {
            return "This adapter can't use 2.4 GHz with the current security settings.";
        }
        return await WriteNetwork(ap.Ssid, ap.Passphrase,
            band ?? (security && ap.Band == "SixGigahertz" ? "Auto" : null),
            security ? "Wpa2" : null, ap);
    }

    // A null band or security stays as it is. Returns what went wrong, or null.
    public Task<string> SaveNetwork(string ssid, string passphrase, string band = null,
        string security = null) => Gated(() => WriteNetwork(ssid, passphrase, band, security));

    // Windows applies the settings at the next start, so a running hotspot stops first
    // and restarts after, unless the user turned it on or off meanwhile.
    async Task<string> WriteNetwork(string ssid, string passphrase, string band,
        string security, AccessPoint current = null)
    {
        LastNetworkWriteVerified = false;
        string problem = NetworkProblem(ssid, passphrase);
        if (problem != null)
        {
            Message = problem;
            Update();
            return problem;
        }
        var before = os.Tether().State;
        if (before != TetherState.On && before != TetherState.Off)
        {
            Message = "Wait until Windows reports the hotspot is on or off, then save again.";
            Update();
            return Message;
        }
        bool restart = before == TetherState.On;
        bool stopped = false;
        // Shown as turning on or off until the hotspot is back.
        switching = restart;
        Update();
        string error = null;
        try
        {
            var ap = current ?? await os.ReadAsync(() => os.ReadAccessPoint());
            band = band ?? ap.Band;
            security = security ?? ap.Security;
            // An adapter without WPA3 can't start a WPA3 hotspot; every adapter has WPA2.
            string unsupported = ap.Securities.Length > 0 &&
                !ap.Securities.Contains(security) ? security : null;
            security = unsupported == null ? security : "Wpa2";
            if (band == "SixGigahertz" && security != null && security != "Wpa3")
            {
                switching = false;
                Message = "The 6 GHz band needs WPA3 security. Choose WPA3, or another band.";
                return Message;
            }
            if (restart && !await Stop())
            {
                // It's still on, with the settings it had.
                failed = false;
                switching = false;
                Message = "The hotspot settings weren't changed, because the hotspot didn't " +
                    "turn off to apply them. Try again in a moment.";
                return Message;
            }
            stopped = restart;
            if (os.Tether().State != TetherState.Off)
            {
                return CancelSave("Windows couldn't confirm the hotspot was off. Check its settings before retrying.");
            }
            // An optional band or security repair must never restore credentials
            // replaced through Windows Settings while the radio was stopping.
            if (restart && current != null)
            {
                var latest = await os.ReadAsync(() => os.ReadAccessPoint());
                if (latest.Ssid != current.Ssid || latest.Passphrase != current.Passphrase ||
                    latest.Security != current.Security || latest.Band != current.Band)
                {
                    return CancelSave("The hotspot settings changed during the repair. Review them before turning it back on.");
                }
            }
            ap.Ssid = ssid;
            ap.Passphrase = passphrase;
            ap.Band = band;
            ap.Security = security;
            await os.WriteAccessPoint(ap);
            var kept = await os.ReadAsync(() => os.ReadAccessPoint());
            error = kept.Ssid != ssid || kept.Passphrase != passphrase || kept.Band != band ||
                kept.Security != security ? "Windows didn't keep the new hotspot settings." :
                null;
            if (error == null) { LastNetworkWriteVerified = true; }
            Message = error ?? (unsupported == null ? "Saved the hotspot settings." :
                "Saved the hotspot settings with WPA2 security, because this Wi-Fi adapter " +
                "doesn't support " + Diagnostics.SecurityName(unsupported) + ".");
        }
        catch (Exception)
        {
            // A Windows error can contain user input. Never echo it here.
            error = "Windows couldn't confirm the hotspot settings. Review them and try again.";
            Message = error;
        }
        switching = false;
        if (error != null && (stopped || !restart && queued && Wanted))
        {
            return CancelSave(error + " The hotspot stayed off. Review the settings before turning it back on.");
        }
        if (!restart || Overruled)
        {
            return error;
        }
        failed = false;
        Wanted = true;
        await Switch();
        return failed ? Message : error;

        string CancelSave(string reason)
        {
            // A queued restart must not bring back an old or partially saved password.
            switching = queued = Wanted = armed = false;
            Fail(reason);
            return reason;
        }
    }

    // Returns what went wrong, or null.
    public Task<string> SetPowerSaving(bool on) => Gated(() => PowerSavingFix(on));

    async Task<string> PowerSavingFix(bool on)
    {
        try
        {
            bool? now = os.PowerSaving();
            if (now == null || now == on)
            {
                return null;
            }
            await os.SetPowerSaving(on);
            return null;
        }
        catch (Exception ex)
        {
            Message = "Power saving wasn't changed: " + ex.Message;
            Update();
            return Message;
        }
    }

    // Turns start at sign-in on or off. Returns what went wrong, or null.
    public string SetStartup(bool on)
    {
        try
        {
            os.SetStartup(on);
            return null;
        }
        catch (Exception ex)
        {
            Message = "Start at sign-in wasn't changed: " + ex.Message;
            Update();
            return Message;
        }
    }

    internal static string Explain(TetherResult result)
    {
        switch (result.Status)
        {
            case "WiFiDeviceOff":
                return "Wi-Fi is off. Turn on Wi-Fi and turn off airplane mode, then try again.";
            case "MobileBroadbandDeviceOff":
                return "The cellular connection being shared is turned off.";
            case "EntitlementCheckFailure":
            case "EntitlementCheckTimeout":
                return "Your mobile carrier didn't allow sharing this connection.";
            case "OperationInProgress":
                return "Windows was still busy turning the hotspot on or off.";
            case "BluetoothDeviceOff":
                return "Windows is set to share over Bluetooth, and Bluetooth is off.";
            case "NetworkLimitedConnectivity":
                return "The connection being shared has no internet access.";
            case "RadioRestriction":
                return "Windows isn't allowing the Wi-Fi radio to run a hotspot right now.";
            case "BandInterference":
                return "The hotspot's Wi-Fi band clashes with the Wi-Fi network this PC " +
                    "uses for internet. Set the hotspot band to Any.";
            case "Timeout":
                return "Windows didn't answer within a minute.";
            default:
                return result.Message.Length > 0 ? "Windows said: " + result.Message :
                    "Windows didn't say why (" + result.Status + ").";
        }
    }

    async Task Apply()
    {
        if (busy)
        {
            queued = true;
            Update();
            return;
        }
        await Exclusive(Switch);
    }

    // Windows can agree to turn on Wi-Fi and leave it off, as airplane mode or a hardware
    // switch can, so it's on only once Windows says so.
    public async Task<bool> TurnOnWifi()
    {
        if (!await os.TurnOnWifiRadio())
        {
            return false;
        }
        for (int waited = 0; !(await os.WifiRadio()).On; waited += 250)
        {
            if (waited >= RadioMs)
            {
                return false;
            }
            await clock.Delay(250);
        }
        return true;
    }

    async Task Start()
    {
        long asked = intent;
        // A restart or recovery after the time ran out stays off.
        if (AutoOffExpiredBeforeStart()) { return; }
        try
        {
            var radio = await os.WifiRadio();
            if (radio.Allowed && radio.Present && !radio.On)
            {
                await TurnOnWifi();
            }
        }
        catch (Exception)
        {
            // Not fatal: if Wi-Fi stays off, the start below says so in plain words.
        }
        if (os.Tether().State == TetherState.On)
        {
            started = true;
            if (!autoOffActive) { ArmAutoOff(); }
            return;
        }
        sharing = null;
        ClearClients();
        var result = new TetherResult();
        for (int attempt = 1; attempt <= StartAttempts && Wanted; attempt++)
        {
            // An adapter can join a different network between attempts or while
            // the user is reading the data-cost prompt.
            var source = await Source();
            if (source == null || asked != intent || !await Consent(source) ||
                !Wanted || asked != intent || AutoOffExpiredBeforeStart())
            {
                return;
            }
            result = await os.Start(source.Id);
            if (result.Status == "Timeout")
            {
                lateUntil = clock.Ms + LateMs;
                lateIntent = asked;
            }
            if (result.Ok || result.Status == "AlreadyOn")
            {
                lateUntil = 0;
                started = true;
                sharing = source;
                followedInternet = os.InternetSourceId();
                followedMs = clock.Ms;
                // A restart to switch connections or save settings keeps the countdown.
                if (!autoOffActive) { ArmAutoOff(); }
                return;
            }
            if (attempt < StartAttempts && Wanted)
            {
                await clock.Delay(2000 * attempt);
            }
        }
        if (Wanted)
        {
            Wanted = false;
            StartFailed = true;
            Fail("The hotspot didn't turn on. " +
                (NatWedged() ? Diagnostics.WedgedText(os) : Explain(result)));
        }
    }

    // Waits up to 2 minutes for a connection with internet to share, as one may be
    // reconnecting. Null when none came, or the user turned the hotspot off meanwhile.
    async Task<SourceInfo> Source()
    {
        const int interval = 2000;
        long end = clock.Ms + (Interactive ? InternetWaitMs : 0);
        // Also limit attempts if the monotonic timer stalls during a resume.
        for (int retries = InternetWaitMs / interval; ; retries--)
        {
            if (AutoOffExpiredBeforeStart()) { return null; }
            var (sources, source) = await ReadSources();
            if (AutoOffExpiredBeforeStart()) { return null; }
            long remaining = end - clock.Ms;
            if (source != null || !Wanted || remaining <= 0 || retries == 0)
            {
                WaitSeconds = 0;
                if (source == null && Wanted)
                {
                    Wanted = false;
                    armed = automatic;
                    armedChanges = System.Threading.Interlocked.Read(ref networkChanges);
                    armedMs = clock.Ms;
                    Fail("The hotspot didn't turn on. " + Diagnostics.NoInternet(sources) +
                        (armed ? " It turns on when a connection with internet comes." : ""));
                }
                return Wanted ? source : null;
            }
            WaitSeconds = (int)((remaining + 999) / 1000);
            Update();
            await clock.Delay(interval);
        }
    }

    // The connections and the one to share, read on a worker, with the user's choice read
    // once for the pass. When Windows doesn't answer in time, nothing is known to be safe
    // to share, so the caller waits and tries again.
    async Task<(IReadOnlyList<SourceInfo> List, SourceInfo Pick)> ReadSources(
        bool diagnostic = false)
    {
        string chosen = ChosenSource;
        try
        {
            return await os.ReadAsync(() =>
            {
                var list = Sources(diagnostic);
                return (list, PickSource(list, chosen));
            });
        }
        catch (Exception)
        {
            return (Array.Empty<SourceInfo>(), null);
        }
    }

    // Windows' default internet connection only breaks ties between two or more online
    // connections when the user's own choice isn't already online.
    SourceInfo PickSource(IReadOnlyList<SourceInfo> sources, string chosen)
    {
        string internetId = sources.Count(s => s.Internet) > 1 &&
            (chosen == null || !sources.Any(s => s.Internet && s.Id == chosen)) ?
            os.InternetSourceId() : null;
        return Pick(sources, internetId, chosen);
    }

    // Listing the connections fails while a driver is resetting; then the one Windows uses
    // for internet is read on its own. When even that can't be read, nothing is known to
    // be safe to share, so the caller waits and tries again.
    IReadOnlyList<SourceInfo> Sources(bool diagnostic = false)
    {
        try
        {
            return os.Sources(diagnostic);
        }
        catch (Exception)
        {
            try
            {
                var source = os.InternetSource();
                return source == null ? Array.Empty<SourceInfo>() : new[] { source };
            }
            catch (Exception)
            {
                return Array.Empty<SourceInfo>();
            }
        }
    }

    // Devices on the hotspot use a metered connection's data, so sharing one needs the
    // user's yes. It's for that network, not the adapter, as a Wi-Fi adapter's networks
    // share its id. It's remembered only for a network Windows identifies, and asked
    // again each time while roaming or over the data limit.
    async Task<bool> Consent(SourceInfo source)
    {
        string cost = Diagnostics.DataCost(source);
        if (cost == null) { return true; }
        bool identified = Identified(source);
        bool remember = identified && !source.Roaming &&
            !source.OverDataLimit;
        string key = "metered-ok " + source.NetworkId;
        bool approved = remember && os.ReadSetting(key) == "yes" ||
            repairConsent != null && identified && SameCost(repairConsent, source);
        long requested = intent;
        bool allowed = approved || !repairing && Ask != null &&
            await Ask(cost + " Turn on the hotspot anyway?");
        if (intent != requested || !Wanted) { return false; }
        if (!allowed)
        {
            MeteredBlocked = !repairing && Ask == null;
            Wanted = false;
            Message = "The hotspot stayed off, so it won't use " + source.Label + "'s data.";
            return false;
        }
        // The prompt may have stayed open across a network switch. Don't
        // persist consent for a stale connection, even if it later returns.
        var live = (await ReadSources()).Pick;
        if (intent != requested || !Wanted) { return false; }
        if (live == null || !SameCost(live, source))
        {
            Wanted = false;
            Fail("The connection changed while confirming data costs. Turn on again to review it.");
            return false;
        }
        if (remember && !approved)
        {
            // Consent is still valid for this start when a read-only profile
            // cannot remember it. Ask again next time.
            try { os.WriteSetting(key, "yes"); }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException ||
                ex is System.Security.SecurityException) { }
        }
        return true;
    }

    static bool Identified(SourceInfo source) =>
        !string.IsNullOrWhiteSpace(source.NetworkId) &&
        !(Guid.TryParse(source.NetworkId, out var id) && id == Guid.Empty);

    // A different profile name disproves identity even when Windows couldn't
    // provide a network GUID. A matching name never grants remembered consent.
    static bool SameCost(SourceInfo a, SourceInfo b) => a.Id == b.Id &&
        a.NetworkId == b.NetworkId && (Identified(a) || a.Name == b.Name) &&
        a.Cost == b.Cost && a.Cellular == b.Cellular &&
        a.Roaming == b.Roaming && a.OverDataLimit == b.OverDataLimit;

    // Returns whether the hotspot is off.
    async Task<bool> Stop()
    {
        var result = new TetherResult();
        for (int attempt = 1; attempt <= StopAttempts; attempt++)
        {
            if (os.Tether().State == TetherState.Off)
            {
                sharing = null;
                ClearClients();
                return true;
            }
            result = await os.Stop();
            if (result.Ok)
            {
                sharing = null;
                ClearClients();
                return true;
            }
            if (attempt < StopAttempts)
            {
                await clock.Delay(2000 * attempt);
            }
        }
        if (os.Tether().State == TetherState.Off)
        {
            sharing = null;
            ClearClients();
            return true;
        }
        Fail("Windows didn't confirm that the hotspot is off. " + Explain(result) +
            " You can also turn it off in Settings > Network & internet > Mobile hotspot.");
        return false;
    }

    void Fail(string text)
    {
        failed = true;
        Message = text;
        Update();
    }

    void Update()
    {
        Status = switching || queued || state == TetherState.Transition ?
                (Wanted ? HotspotStatus.Starting : HotspotStatus.Stopping) :
            state == TetherState.On ? HotspotStatus.On :
            failed ? HotspotStatus.Error :
            // Shown as off once Windows has said nothing for a while and it's not wanted.
            state == TetherState.Unknown && (autoOffExpired || autoOffActive || Wanted ||
                unknownSince >= 0 && clock.Ms - unknownSince <= StuckMs) ? HotspotStatus.Checking :
            HotspotStatus.Off;
        // The log gets each change the user is shown, once.
        if (Status != loggedStatus)
        {
            loggedStatus = Status;
            os.Log("Status: " + Status);
        }
        Changed?.Invoke();
    }
}

// Fixes that need administrator rights run in a second copy of this exe, started
// through a UAC prompt with each operation as one fixed word on its command line. No
// device id or other data crosses: the helper finds the adapters itself.
// - service:<name>: give it back its Windows start type if disabled, then start it;
// - driver-restart:ipnat: cycle the driver between stops and starts of its services;
// - adapter-power: stop Windows turning the Wi-Fi adapter off to save power;
// - device-enable and device-restart, for the Wi-Fi adapter;
// - virtual-device-enable and virtual-device-restart, for Windows' virtual Wi-Fi
//   adapter that runs the hotspot.
static class Admin
{
    public const string RestartNat = "driver-restart:ipnat", WlanService = "service:wlansvc";
    // Set in the helper's exit code, past the bit of the 30th operation, when every change
    // worked but Windows needs a restart to finish one.
    internal const int RebootFlag = 1 << 30;
    const int MaxOps = 30;

    static readonly Dictionary<string, string> DefaultStart = new Dictionary<string, string>
    {
        { "icssvc", "demand" },
        { "SharedAccess", "demand" },
        { "wlansvc", "auto" }
    };

    static readonly HashSet<string> Verbs = new HashSet<string>(StringComparer.Ordinal)
    {
        "service:icssvc", "service:SharedAccess", WlanService, RestartNat, "adapter-power",
        "device-enable", "device-restart", "virtual-device-enable", "virtual-device-restart"
    };

    // Only these words, so a crafted command line can't turn the helper into a general
    // admin tool.
    internal static bool Valid(string op) => op != null && Verbs.Contains(op);

    // A whole command line is checked before any of it runs: 1 to 30 known words, each
    // at most once.
    internal static bool ValidBatch(IList<string> ops) =>
        ops != null && ops.Count > 0 && ops.Count <= MaxOps && ops.All(Valid) &&
        new HashSet<string>(ops, StringComparer.Ordinal).Count == ops.Count;

    // App side. Returns null when every operation worked, else what to tell the user.
    public static async Task<string> Run(IWindows os, IList<string> ops)
    {
        if (ops == null || ops.Count == 0)
        {
            return "Windows didn't run the administrator repair.";
        }
        return Failure(await os.Elevate(ops), ops);
    }

    public static async Task<bool> Batch(IWindows os, List<Check> elevated, bool single)
    {
        int Order(string op) =>
            op == "device-enable" ? 0 : op == "virtual-device-enable" ? 1 :
            op == "adapter-power" ? 2 : op == "device-restart" ? 3 :
            op == "virtual-device-restart" ? 4 : op == WlanService ? 5 :
            op == "service:SharedAccess" ? 6 : op == "service:icssvc" ? 7 : 8;
        var ops = elevated.SelectMany(c => c.Operations).Distinct().OrderBy(Order).ToList();
        if (ops.Count == 0)
        {
            foreach (var fix in elevated)
            {
                fix.Error = "Windows didn't run the administrator repair.";
            }
            return false;
        }
        try
        {
            int? code = await os.Elevate(ops);
            foreach (var fix in elevated)
            {
                fix.Error = Failure(code, ops, single ? null : fix.Operations);
            }
            return code >= 0 && (code & ~RebootFlag) < 1 << ops.Count;
        }
        catch (Exception ex)
        {
            foreach (var fix in elevated) { fix.Error = "Repair failed. " + ex.Message; }
            return false;
        }
    }

    // The helper returns one bit per operation. Two fixes can share an adapter restart.
    static string Failure(int? code, IList<string> ops, IList<string> selected = null)
    {
        if (code == null)
        {
            return selected == null ? "You declined the administrator prompt, so nothing " +
                "was changed." : "Administrator permission declined. This fix was skipped.";
        }
        bool reboot = code > 0 && (code & RebootFlag) != 0;
        int bits = reboot ? code.Value & ~RebootFlag : code.Value;
        var failed = (selected ?? ops).Where(op => bits < 0 || bits >= 1 << ops.Count ||
            (bits & 1 << ops.IndexOf(op)) != 0).Select(Describe).ToList();
        if (failed.Count == 0)
        {
            return bits < 0 ? "Windows didn't run the administrator repair." :
                reboot && (selected ?? ops).Any(op => op.Contains("device-")) ?
                "Done. Windows needs a PC restart to finish changing the adapter." : null;
        }
        return "Windows didn't allow " + string.Join(", or ", failed) + ".";
    }

    static string Describe(string op)
    {
        switch (op)
        {
            case "service:icssvc":
                return "starting the Windows Mobile Hotspot service";
            case WlanService:
                return "starting the WLAN AutoConfig service";
            case "service:SharedAccess":
                return "starting the Internet Connection Sharing service";
            case "adapter-power":
                return "stopping Windows from turning off the Wi-Fi adapter to save power";
            case RestartNat:
                return "restarting the internet sharing driver and its services";
            case "device-enable":
                return "turning on the Wi-Fi adapter";
            case "virtual-device-enable":
                return "turning on the hotspot's virtual Wi-Fi adapter";
            case "virtual-device-restart":
                return "restarting the hotspot's virtual Wi-Fi adapter";
            default:
                return "restarting the Wi-Fi adapter";
        }
    }

    // Helper side, elevated. Returns a bit per failed operation, and RebootFlag when
    // Windows needs a restart to finish a device change; -1, with nothing run, for a
    // command line the app wouldn't write. It writes no log as administrator.
    public static int Execute(IWindows os, IList<string> ops)
    {
        if (!ValidBatch(ops))
        {
            return -1;
        }
        int failed = 0;
        bool reboot = false;
        for (int i = 0; i < ops.Count; i++)
        {
            try
            {
                reboot |= Apply(os, ops[i]);
            }
            catch (Exception)
            {
                failed |= 1 << i;
            }
        }
        return failed | (reboot ? RebootFlag : 0);
    }

    // Returns whether Windows needs a restart to finish.
    static bool Apply(IWindows os, string op)
    {
        if (op.StartsWith("service:", StringComparison.Ordinal))
        {
            string name = op.Substring("service:".Length);
            if (os.Service(name).StartMode == "disabled")
            {
                os.SetServiceStartMode(name, DefaultStart[name]);
            }
            os.StartService(name);
            return false;
        }
        if (op == RestartNat)
        {
            try
            {
                os.StopService("icssvc");
                os.StopService("SharedAccess");
                os.StopService("ipnat");
                os.StartService("ipnat");
            }
            finally
            {
                // Restore both services even if the driver won't load.
                try { os.StartService("SharedAccess"); }
                finally { os.StartService("icssvc"); }
            }
            return false;
        }
        bool hosted = op.StartsWith("virtual-", StringComparison.Ordinal);
        string id = (hosted ? os.VirtualWifiAdapter() : os.WifiAdapter())?.InstanceId;
        if (string.IsNullOrWhiteSpace(id) || id.Length >= 512 || id.Any(char.IsControl))
        {
            throw new InvalidOperationException("Windows has no such Wi-Fi adapter.");
        }
        switch (op)
        {
            case "adapter-power":
                os.SetAdapterPower(id, false);
                return false;
            case "device-enable":
            case "virtual-device-enable":
                return os.EnableDevice(id);
            default:
                return os.RestartDevice(id);
        }
    }
}

enum Verdict
{
    Pass,
    Warn,
    Fail,
    // Not checked now: it needs something that failed above, or the hotspot on.
    Skipped,
    // No supported Windows API can tell; the text says so and what to look for instead.
    CantCheck
}

// One line of the Diagnose screen. Fix is null when the app can't fix it; otherwise it
// returns what to tell the user, or null when the fix worked.
sealed class Check
{
    public int Mode;
    public string Name = "", Text = "";
    public Verdict Verdict;
    public string FixLabel;
    public string BandTarget;
    public string[] Operations;
    public bool FixNeedsAdmin => Operations != null;
    public bool Driver => Operations?.Contains(Admin.RestartNat) == true;
    public bool Problem => Verdict == Verdict.Warn || Verdict == Verdict.Fail;
    public string Target, Error;
    // Only a PC restart can fix it: its fix, or what a failed driver repair found.
    public bool NeedsRestart;
    public SourceInfo Share;
    public Func<Task<string>> Fix;
    // Asked before the fix runs, or null.
    public string Confirm;
}

// Checks this PC for each way the hotspot can fail, numbered as the failure modes in
// the spec. Checks only read; a fix runs when its button is clicked. Of mode 15, only
// restarts are checked: recovery handles sleep, network changes and updates.
static class Diagnostics
{
    const string Disconnect = "Wi-Fi or hotspot devices may disconnect briefly.";
    const string HotspotPage = "ms-settings:network-mobilehotspot";
    static readonly Dictionary<string, string> BandNames = new Dictionary<string, string>
    {
        { "Auto", "any band" },
        { "TwoPointFourGigahertz", "2.4 GHz" },
        { "FiveGigahertz", "5 GHz" },
        { "SixGigahertz", "6 GHz" }
    };

    internal static string BandName(string band) =>
        band != null && BandNames.TryGetValue(band, out var name) ? name : band;

    internal static string SecurityName(string security) =>
        security == "Wpa3TransitionMode" ? "WPA3/WPA2" : security.ToUpperInvariant();

    // Names gets the network names the checks may hold, for the support bundle to hide.
    public static async Task<List<Check>> Run(IWindows os, HotspotController hotspot,
        bool failedTest = false, List<string> names = null)
    {
        // Each fact is read once. When Windows doesn't answer, every check that needs
        // the fact says so.
        var adapter = new Lazy<AdapterInfo>(os.WifiAdapter);
        // The full read, with each connection's band and sharing capability.
        var sources = new Lazy<IReadOnlyList<SourceInfo>>(() => os.Sources(true));
        var internetId = new Lazy<string>(os.InternetSourceId);
        var internet = new Lazy<SourceInfo>(() =>
            sources.Value.FirstOrDefault(s => s.Id == internetId.Value));
        // What turning the hotspot on would share.
        var shared = new Lazy<SourceInfo>(() => HotspotController.Pick(sources.Value,
            internetId.Value, hotspot.ChosenSource));
        var ap = new Lazy<AccessPoint>(() => os.ReadAccessPoint(AccessPointRead.Diagnosis));
        var radio = os.WifiRadio();
        try
        {
            await radio;
        }
        catch (Exception)
        {
            // The check that needs it reports it.
        }
        var completed = await os.ReadAsync(() =>
        {
            var tether = os.Tether();
            var clients = new Lazy<IReadOnlyList<ClientInfo>>(() =>
                tether.State == TetherState.On ? os.Clients() : new ClientInfo[0]);
            // What the running hotspot shares; null when it's off, or Windows doesn't say.
            var actual = new Lazy<SourceInfo>(() =>
            {
                if (tether.State != TetherState.On)
                {
                    return null;
                }
                string id;
                try { id = os.SharedConnectionId(); }
                catch (Exception) { return null; }
                return sources.Value.FirstOrDefault(s => s.Id == id);
            });
            var checks = new List<Check>();
            void Add(int mode, string name, Action<Check> check)
            {
                var c = new Check { Mode = mode, Name = name };
                try
                {
                    check(c);
                    if (c.Target != null)
                    {
                        c.Fix = () =>
                        {
                            os.Open(c.Target);
                            return Task.FromResult<string>(null);
                        };
                    }
                }
                catch (Exception ex)
                {
                    c = new Check
                    {
                        Mode = mode,
                        Name = name,
                        Verdict = Verdict.CantCheck,
                        Text = "Windows didn't answer: " + ex.Message
                    };
                }
                checks.Add(c);
            }
            Add(1, "Wi-Fi adapter", c => Adapter(c, os, adapter.Value));
            Add(2, "Wi-Fi", c => WifiSwitch(c, hotspot, radio.GetAwaiter().GetResult()));
            Add(3, "Mobile Hotspot service", c => Service(c, os, "icssvc"));
            Add(3, "Internet Connection Sharing service", c => Service(c, os, "SharedAccess"));
            Add(3, "WLAN AutoConfig service", c => Service(c, os, "wlansvc"));
            Add(3, "Internet sharing driver", c => Nat(c, os, hotspot, failedTest, tether));
            Add(4, "Internet connection", c => Internet(c, shared.Value, sources.Value));
            Add(5, "Connection shared", c => Shared(c, os, hotspot, actual.Value ?? shared.Value,
                actual.Value != null ? "The hotspot shares " :
                tether.State == TetherState.On ? "Windows didn't say which connection the " +
                "hotspot shares. Turned on now, it would share " :
                "Turned on, the hotspot shares ", internet.Value, sources.Value));
            Add(6, "Hotspot power saving", c => PowerSaving(c, os, hotspot));
            Add(7, "Wi-Fi adapter power saving", c => AdapterPower(c, os, adapter.Value));
            Add(8, "Wi-Fi band", c => Band(c, ap.Value, sources.Value, hotspot, tether.State));
            Add(9, "Network name and password", c => Network(c, ap.Value, hotspot));
            Add(10, "Sharing allowed", c => Policy(c, os, actual.Value ?? shared.Value));
            Add(11, "Address range", c => Subnet(c, os, tether.State));
            Add(12, "Addresses and name lookups", c => Traffic(c, os, tether, clients.Value));
            Add(13, "Connected devices", c => Devices(c, tether));
            Add(14, "Data costs", c => Metered(c, actual.Value ?? shared.Value));
            Add(15, "After a restart", c => Restarts(c, os, hotspot));
            Add(16, "Mobile hotspot settings page", c => SettingsPage(c, checks));
            Add(17, "Permissions", c => Permissions(c, os));
            // Include data charges for a test or restart in the repair confirmation.
            if (shared.IsValueCreated && shared.Value != null)
            {
                foreach (var check in checks.Where(c => c.Driver || c.Confirm != null &&
                    (c.Mode == 8 || c.Mode == 9) && tether.State == TetherState.On))
                {
                    check.Share = shared.Value;
                }
            }
            return checks;
        }, 120000);
        // A timed-out worker may still be inside a driver. Only the caller
        // publishes names, together with the checks from the completed run.
        if (ap.IsValueCreated) { names?.Add(ap.Value.Ssid); }
        if (sources.IsValueCreated)
        {
            names?.AddRange(sources.Value.Where(Support.Named).Select(s => s.Name));
        }
        return completed;
    }

    // 1. Missing, turned off in Device Manager (code 22), or failed (any other code).
    static void Adapter(Check c, IWindows os, AdapterInfo adapter)
    {
        if (adapter.Name.Length == 0)
        {
            c.Verdict = Verdict.Fail;
            c.Text = "Windows can't find a Wi-Fi adapter, and a hotspot needs one. If this " +
                "PC uses a USB Wi-Fi adapter, plug it in; otherwise look under Network " +
                "adapters in Device Manager.";
            DeviceManager(c);
            return;
        }
        string driver = adapter.DriverVersion.Length == 0 ? "" : " Its driver is version " +
            adapter.DriverVersion + (adapter.DriverDate.Length == 0 ? "" : ", from " +
            adapter.DriverDate) + ".";
        if (adapter.Problem == 0)
        {
            c.Text = adapter.Name + " is working." + driver;
            VirtualAdapter(c, os);
            return;
        }
        c.Verdict = Verdict.Fail;
        if (adapter.Problem == 22)
        {
            c.Text = adapter.Name + " is turned off in Device Manager.";
            Elevated(c, os, "Turn on the Wi-Fi adapter", "device-enable");
            return;
        }
        c.Text = adapter.Name + " isn't working (Windows error code " + adapter.Problem +
            "). Restarting it usually helps. If the problem comes back, update its driver " +
            "from Settings > Windows Update > Advanced options > Optional updates, or from " +
            "the PC or adapter maker's website." + driver;
        Elevated(c, os, "Restart the Wi-Fi adapter", "device-restart");
        c.Confirm = Disconnect;
    }

    // The hotspot runs on Windows' virtual Wi-Fi adapter (Wi-Fi Direct). A working
    // adapter whose virtual one is turned off or failed can't start a hotspot. Not
    // finding one isn't a fault: Windows may add it only as the hotspot starts.
    static void VirtualAdapter(Check c, IWindows os)
    {
        AdapterInfo hosted;
        try
        {
            hosted = os.VirtualWifiAdapter();
        }
        catch (Exception)
        {
            return;
        }
        if (hosted == null || hosted.Name.Length == 0 || hosted.Problem == 0)
        {
            return;
        }
        c.Verdict = Verdict.Fail;
        if (hosted.Problem == 22)
        {
            c.Text += " But " + hosted.Name + ", the virtual adapter Windows runs the " +
                "hotspot on, is turned off in Device Manager, so the hotspot can't start.";
            Elevated(c, os, "Turn on the virtual Wi-Fi adapter", "virtual-device-enable");
            return;
        }
        c.Text += " But " + hosted.Name + ", the virtual adapter Windows runs the hotspot " +
            "on, isn't working (Windows error code " + hosted.Problem + "), so the hotspot " +
            "can't start. Restarting it usually helps.";
        Elevated(c, os, "Restart the virtual Wi-Fi adapter", "virtual-device-restart");
        c.Confirm = Disconnect;
    }

    // 2. Wi-Fi switched off, or airplane mode. The Radios API needs no administrator.
    static void WifiSwitch(Check c, HotspotController hotspot, RadioInfo radio)
    {
        if (!radio.Allowed)
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = "Windows doesn't let One Click Hotspot see or switch Wi-Fi. Allow it in " +
                "Settings > Privacy & security > Radios, or turn on Wi-Fi from the network " +
                "icon on the taskbar.";
            Link(c, "Open Radios settings", "ms-settings:privacy-radios");
        }
        else if (!radio.Present)
        {
            c.Verdict = Verdict.Fail;
            c.Text = "Windows has no Wi-Fi to switch on, because the Wi-Fi adapter is " +
                "missing or not working.";
            DeviceManager(c);
        }
        else if (!radio.On)
        {
            c.Verdict = Verdict.Fail;
            // Every radio off is also a PC whose only radio is Wi-Fi.
            c.Text = "Wi-Fi is off." + (radio.AllOff ? " Airplane mode may be on." : "");
            c.FixLabel = "Turn on Wi-Fi";
            c.Fix = async () => await hotspot.TurnOnWifi() ? null :
                "Windows didn't turn on Wi-Fi. Turn it on from the network icon on the taskbar.";
        }
        else
        {
            c.Text = "Wi-Fi is on.";
        }
    }

    // 3. Mobile Hotspot and Internet Connection Sharing start when needed, so only
    // disabled is a fault; WLAN AutoConfig must also be running.
    static void Service(Check c, IWindows os, string name)
    {
        var service = os.Service(name);
        if (!service.Exists)
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The " + c.Name + " isn't part of this copy of Windows, so the hotspot " +
                "can't run. Repair Windows to restore the missing service.";
            Link(c, "Open Recovery settings", "ms-settings:recovery");
        }
        else if (service.StartMode == "disabled")
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The " + c.Name + " is disabled, so Windows can't run the hotspot.";
            Elevated(c, os, "Turn the service back on", "service:" + name);
        }
        else if (name == "wlansvc" && !service.Running)
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The WLAN AutoConfig service isn't running, so Wi-Fi doesn't work.";
            Elevated(c, os, "Start the service", "service:" + name);
        }
        else
        {
            c.Text = "The " + c.Name + " is " + (service.Running ? "running." : "ready.");
        }
    }

    // 3. After a Wi-Fi driver reset, the NAT driver often stops with exit code 31 and loads
    // again with the next hotspot start. If it also failed to unload, it can't load again
    // until Windows restarts, and restarting the driver can't help.
    // Shut down leaves a stuck driver in memory only with Fast Startup on, so the advice
    // to choose Restart is given only then.
    const string RestartNeeded = "A PC restart is needed. Choose Restart because " +
        "Shut down may leave the driver stuck when Fast Startup is on.";
    const string StuckCause = "Windows' internet sharing driver stopped after an " +
        "error, usually a Wi-Fi driver reset, and then the hotspot didn't start or turned " +
        "itself off. Try restarting the driver first. If it stays stuck, ";
    const string WedgedCause = "Windows' internet sharing driver is stuck until the " +
        "PC restarts, usually after a Wi-Fi driver reset, so the hotspot can't stay on. " +
        "Restarting the driver can't fix this. ";

    internal static string RestartText(IWindows os) =>
        FastStartup(os) ? RestartNeeded : "A PC restart is needed.";

    internal static string WedgedText(IWindows os) => WedgedCause + RestartText(os);

    static string StuckText(IWindows os) => StuckCause + (FastStartup(os) ? "use Restart. " +
        "Shut down may leave it stuck when Fast Startup is on." : "restart the PC.");

    // Unknown is taken as on, Windows' default.
    static bool FastStartup(IWindows os)
    {
        try { return os.FastStartup(); }
        catch (Exception) { return true; }
    }

    static void Nat(Check c, IWindows os, HotspotController hotspot, bool failedTest,
        TetherInfo tether)
    {
        var driver = os.Service("ipnat");
        if (!driver.Exists)
        {
            c.Verdict = Verdict.Fail;
            c.Text = "Windows is missing its internet sharing driver. Repair Windows to " +
                "restore it.";
            Link(c, "Open Recovery settings", "ms-settings:recovery");
            return;
        }
        // After a failed repair, a running driver alone can't prove recovery.
        if (driver.Running && driver.ExitCode != 31 &&
            (!failedTest || tether.State == TetherState.On))
        {
            c.Text = "Windows' internet sharing driver is running.";
            return;
        }
        if (failedTest || hotspot.NatWedged(driver))
        {
            c.Verdict = Verdict.Fail;
            c.Text = WedgedText(os);
            c.FixLabel = "Restart the PC";
            c.Confirm = "The PC restarts last. Save your work in other apps first.";
            // Diagnose restarts it after the other fixes and a final check.
            c.NeedsRestart = true;
            c.Fix = () =>
            {
                os.RestartPc();
                return Task.FromResult<string>(null);
            };
            return;
        }
        if (driver.ExitCode != 31 || !hotspot.StartFailed)
        {
            c.Text = driver.ExitCode != 31 ? "Windows' internet sharing driver is ready to " +
                "start on demand." : "Windows' internet sharing driver stopped after an " +
                "earlier error. It will start with the hotspot.";
            return;
        }
        c.Verdict = Verdict.Fail;
        c.Text = StuckText(os);
        Elevated(c, os, "Restart the internet sharing driver", Admin.RestartNat);
        c.Confirm = Disconnect;
        c.Fix = async () =>
        {
            await hotspot.Repair(new[] { c }, _ => { });
            return c.Error;
        };
    }

    // 4. Nothing to share. Turning on waits 2 minutes for a connection.
    static void Internet(Check c, SourceInfo shared, IReadOnlyList<SourceInfo> sources)
    {
        if (shared == null)
        {
            c.Verdict = Verdict.Fail;
            c.Text = NoInternet(sources);
            Link(c, "Open network settings", "ms-settings:network-status");
            return;
        }
        c.Text = "This PC is connected to the internet.";
    }

    // Why there's nothing to share. Virtual adapters are always connected, so only
    // physical ones are named.
    internal static string NoInternet(IEnumerable<SourceInfo> sources)
    {
        var local = sources.FirstOrDefault(s => s.Hardware);
        return local == null ? "This PC isn't connected to the internet, so there's " +
            "nothing to share. Connect to Wi-Fi or plug in a network cable." : local.Label +
            " is connected but has no internet access, so there's nothing to share. If the " +
            "network has a sign-in page, sign in from a browser; otherwise connect to " +
            "another network.";
    }

    // 5. VPN and virtual adapters (WireGuard, Surfshark, NordVPN, Tailscale, Hyper-V and
    // WSL vEthernet) aren't hardware. Devices on a hotspot sharing one, or on a PC whose
    // internet goes through one, often get no internet. Whether a VPN passes their
    // traffic can't be checked from here.
    static void Shared(Check c, IWindows os, HotspotController hotspot, SourceInfo shared,
        string shares, SourceInfo internet, IReadOnlyList<SourceInfo> sources)
    {
        if (shared == null)
        {
            c.Verdict = Verdict.Skipped;
            c.Text = "Needs an internet connection.";
            return;
        }
        c.Text = shares + shared.Label + ".";
        var vpn = new[] { shared, internet }.FirstOrDefault(s => s != null && !s.Hardware);
        if (vpn == null)
        {
            VpnRoutes(c, os);
            return;
        }
        c.Verdict = Verdict.Warn;
        c.Text += (vpn == shared ? " It's" : " This PC's internet goes through " +
            vpn.Label + ",") + (vpn.VpnTunnel ? " a VPN" : vpn.LocalVirtualSwitch ?
            " a Hyper-V or WSL virtual switch" : " a VPN or virtual adapter") +
            ", so devices on the hotspot may connect but get no internet.";
        // Only the user's choice puts a VPN ahead of a physical adapter.
        var automatic = HotspotController.Pick(sources, internet?.Id, null);
        if (vpn == shared && automatic.Hardware)
        {
            c.FixLabel = "Share " + automatic.Label + " instead";
            c.Fix = () => hotspot.ChooseSource(null);
            c.Confirm = Disconnect;
            c.Share = automatic;
            return;
        }
        c.Text += " If that happens, disconnect the VPN while you use the hotspot.";
        Link(c, "Open VPN settings", "ms-settings:network-vpn");
    }

    // A VPN can route all traffic, or the hotspot's own range, through its tunnel while
    // the hotspot shares a physical adapter. Its routes say so; whether it lets the
    // hotspot's devices through can't be checked from here.
    static void VpnRoutes(Check c, IWindows os)
    {
        int routes;
        try
        {
            routes = os.VpnRoutes(os.IcsGateway());
        }
        catch (Exception)
        {
            return;
        }
        if ((routes & 3) == 0)
        {
            return;
        }
        c.Verdict = Verdict.Warn;
        c.Text += (routes & 1) != 0 ? " A VPN on this PC sends all internet traffic " +
            "through its tunnel (a default or 0.0.0.0/1 route), which can leave devices on " +
            "the hotspot with no internet even though it shares a physical connection." :
            " A VPN on this PC routes addresses that overlap the hotspot's range through " +
            "its tunnel, which can stop devices on the hotspot reaching the internet.";
        c.Text += " If that happens, disconnect the VPN, or allow local network sharing in " +
            "its settings, while you use the hotspot.";
        Link(c, "Open VPN settings", "ms-settings:network-vpn");
    }

    // 6. Windows turns the hotspot off after 5 minutes with no devices.
    static void PowerSaving(Check c, IWindows os, HotspotController hotspot)
    {
        bool? on = os.PowerSaving();
        if (on == null)
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = "Windows didn't say whether it turns the hotspot off when no devices " +
                "are connected.";
            Link(c, "Open Mobile hotspot settings", HotspotPage);
        }
        else if (on.Value)
        {
            c.Verdict = Verdict.Warn;
            c.Text = "Windows turns the hotspot off after 5 minutes with no devices connected.";
            c.FixLabel = "Keep the hotspot on";
            c.Fix = () => hotspot.SetPowerSaving(false);
        }
        else
        {
            c.Text = "Windows keeps the hotspot on when no devices are connected.";
        }
    }

    // 7. Device Manager's "Allow the computer to turn off this device to save power".
    // The change applies when the adapter restarts, so the fix restarts it.
    static void AdapterPower(Check c, IWindows os, AdapterInfo adapter)
    {
        if (adapter.Name.Length == 0)
        {
            c.Verdict = Verdict.Skipped;
            c.Text = "Needs a Wi-Fi adapter.";
            return;
        }
        string power = os.AdapterPowerManagement(adapter.InstanceId);
        if (power == "blocked")
        {
            c.Text = "Windows never turns the Wi-Fi adapter off to save power.";
            return;
        }
        if (power == "set" || power == "unsupported")
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = power == "set" ? "Windows is set never to turn the Wi-Fi adapter off to " +
                "save power, but the adapter's driver didn't confirm it." : "The Wi-Fi " +
                "adapter's driver doesn't offer Windows' setting to turn it off to save power.";
            return;
        }
        c.Verdict = power == "allowed" ? Verdict.Warn : Verdict.CantCheck;
        c.Text = (power == "allowed" ? "Windows may turn the Wi-Fi adapter off to save " +
            "power, which drops the hotspot." : "Windows didn't say whether it may turn " +
            "the Wi-Fi adapter off to save power, which would drop the hotspot.") +
            " The fix restarts the adapter, so Wi-Fi drops for a few seconds.";
        Elevated(c, os, "Stop Windows turning it off", "adapter-power", "device-restart");
        c.Confirm = Disconnect;
    }

    // 8. A band the adapter can't use, or one that differs from the Wi-Fi network this
    // PC is on, shared or not: many adapters can only use one band at a time. Whether the
    // devices joining support 5 or 6 GHz can't be checked from this PC.
    static void Band(Check c, AccessPoint ap, IReadOnlyList<SourceInfo> sources,
        HotspotController hotspot, TetherState state)
    {
        if (string.IsNullOrEmpty(ap.Band))
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = "Windows didn't report the hotspot's Wi-Fi band.";
            return;
        }
        var bands = ap.Bands ?? Array.Empty<string>();
        // Don't undo a working 2.4 GHz setting because the upstream band
        // differs or is unavailable. Startup has already succeeded when On.
        var wifi = sources.FirstOrDefault(s => s.IanaType == 71 && s.Hardware);
        string band = BandName(ap.Band);
        if (bands.Length > 0 && !bands.Contains(ap.Band))
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The hotspot is set to " + band + ", which this Wi-Fi adapter can't use.";
        }
        else if (ap.Band == "SixGigahertz" && ap.Security != null && ap.Security != "Wpa3")
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The hotspot is set to 6 GHz with " + SecurityName(ap.Security) +
                " security, but 6 GHz needs WPA3, so the hotspot won't start.";
        }
        // Channels 52-144 share 5 GHz with radar (DFS). Many adapters can't run a hotspot
        // beside a network there, and Windows picks 5 GHz for any band too.
        else if (state != TetherState.On && wifi != null &&
            wifi.WifiFrequencyKhz >= 5250000 && wifi.WifiFrequencyKhz <= 5730000 &&
            (ap.Band == "FiveGigahertz" || ap.Band == "Auto" && hotspot.StartFailed) &&
            bands.Contains("TwoPointFourGigahertz"))
        {
            c.Verdict = Verdict.Warn;
            c.Text = "This PC's Wi-Fi network is on a 5 GHz channel shared with radar " +
                "(DFS), where many adapters can't start a hotspot, and the hotspot is set " +
                "to " + band + ". Use 2.4 GHz for the hotspot.";
            UseTwoPointFour(c, hotspot);
            return;
        }
        else if (state != TetherState.On && ap.Band != "Auto" &&
            wifi?.WifiBand != null && wifi.WifiBand != band)
        {
            c.Verdict = Verdict.Warn;
            c.Text = "This PC is on a " + wifi.WifiBand + " Wi-Fi network and the " +
                "hotspot is set to " + band + ". Many adapters can only use one band at a " +
                "time, so the hotspot may not start.";
        }
        else if (state != TetherState.On && ap.Band != "Auto" && wifi != null && wifi.WifiBand == null)
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = (wifi.WifiLocationDenied ? "Windows won't say which band this PC's " +
                "Wi-Fi network uses while location access is off" : "Windows couldn't read " +
                "which band this PC's Wi-Fi network uses") + ", so a clash with the " +
                "hotspot's " + band + " can't be checked. If the hotspot won't start, use " +
                "any band.";
        }
        else
        {
            c.Text = "The hotspot is set to " + band + ".";
            if (ap.Band == "TwoPointFourGigahertz" || !bands.Contains("TwoPointFourGigahertz"))
            {
                return;
            }
            // Only the phone can confirm visibility. Keep this out of Fix all.
            c.Text += " Visibility can't be checked from this PC. If your phone can't find " +
                "the network, try 2.4 GHz, then refresh Wi-Fi on the phone.";
            if (wifi == null && (ap.Band == "Auto" || ap.Band == "FiveGigahertz"))
            {
                c.Text += " Some Intel and Realtek adapters can't run a 5 GHz hotspot while " +
                    "this PC isn't on Wi-Fi itself; 2.4 GHz helps there too.";
            }
            UseTwoPointFour(c, hotspot);
            return;
        }
        c.BandTarget = "Auto";
        c.FixLabel = "Use any band";
        c.Confirm = Disconnect;
        c.Fix = () => hotspot.FixNetwork(c.BandTarget, false);
    }

    static void UseTwoPointFour(Check c, HotspotController hotspot)
    {
        c.BandTarget = "TwoPointFourGigahertz";
        c.FixLabel = "Use 2.4 GHz";
        c.Confirm = "Keep your network name, password and security setting. " +
            "If the hotspot is on, it will restart. " + Disconnect;
        c.Fix = () => hotspot.FixNetwork(c.BandTarget, false);
    }

    // 9. A name or password Windows won't take, or a security type the adapter doesn't
    // support. Whether the devices joining support WPA3 can't be checked from this PC.
    static void Network(Check c, AccessPoint ap, HotspotController hotspot)
    {
        string problem = HotspotController.NetworkProblem(ap.Ssid, ap.Passphrase);
        if (problem != null)
        {
            c.Verdict = Verdict.Fail;
            c.Text = problem + " Choose a new value in Mobile hotspot settings.";
            Link(c, "Edit the network in Settings", HotspotPage);
        }
        else if (ap.Security != null && !ap.Securities.Contains(ap.Security))
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The hotspot is set to " + SecurityName(ap.Security) + " security, which " +
                "this Wi-Fi adapter doesn't support.";
            c.FixLabel = "Use WPA2";
            c.Confirm = Disconnect;
            c.Fix = () => hotspot.FixNetwork(null, true);
        }
        else
        {
            c.Text = "The network name and password are valid." + (ap.Security != "Wpa3" ?
                "" : " The hotspot uses WPA3, which older devices can't join, and that " +
                "can't be checked from here; if one can't connect, use WPA2" +
                (ap.Band == "SixGigahertz" ? " and any band." : "."));
        }
    }

    // 10. Sharing turned off by the organization (Group Policy or MDM), the carrier or
    // the Windows edition. Show the relevant settings without changing the policy.
    static void Policy(Check c, IWindows os, SourceInfo shared)
    {
        var policy = os.Policies();
        string capability = shared?.Capability ?? "Enabled";
        c.Verdict = Verdict.Fail;
        if (policy.MdmInternetSharing == 0)
        {
            c.Text = "Your organization's device management has turned off internet " +
                "sharing on this PC. Only your IT department can turn it back on.";
            Link(c, "Open work or school settings", "ms-settings:workplace");
        }
        else if (policy.ShowSharedAccessUi == 0 || capability == "DisabledByGroupPolicy")
        {
            c.Text = "A Group Policy on this PC prohibits internet connection sharing. Only " +
                "your IT department or an administrator of this PC can change it.";
            Link(c, "Open work or school settings", "ms-settings:workplace");
        }
        else if (capability == "DisabledByOperator" ||
            capability == "DisabledByRequiredAppNotInstalled")
        {
            c.Text = "Your mobile carrier doesn't allow sharing this connection" +
                (capability == "DisabledByOperator" ? "." : " without its app installed.") +
                " Check the plan with your carrier.";
            Link(c, "Open cellular settings", "ms-settings:network-cellular");
        }
        else if (capability == "DisabledBySku")
        {
            c.Text = "This edition of Windows doesn't include the mobile hotspot.";
            Link(c, "Check the Windows edition", "ms-settings:about");
        }
        else if (capability == "DisabledByHardwareLimitation")
        {
            c.Text = "Windows says the Wi-Fi adapter or its driver can't run a hotspot. A " +
                "newer driver may add it.";
            Link(c, "Check optional driver updates", "ms-settings:windowsupdate-optionalupdates");
        }
        else if (capability != "Enabled" && capability != "Unknown")
        {
            c.Text = "Windows says this connection can't be shared (" + capability +
                "). Try another network.";
            Link(c, "Open network settings", "ms-settings:network-status");
        }
        else
        {
            c.Verdict = Verdict.Pass;
            c.Text = "Nothing on this PC prevents sharing.";
        }
    }

    // 11. The hotspot gives devices addresses in the ICS range, 192.168.137.0/24 unless
    // changed. A network this PC is on that overlaps it breaks their internet.
    static void Subnet(Check c, IWindows os, TetherState state)
    {
        string gateway = os.IcsGateway();
        string range = gateway.Substring(0, gateway.LastIndexOf('.') + 1) + "x";
        // Some drivers expose a second hardware Wi-Fi interface instead of a
        // Wi-Fi Direct adapter, and HomeNet reports neither sharing role. Only
        // exempt the exact gateway binding served by the running ICS service.
        string binding = gateway + "/24";
        var interfaces = os.Interfaces(gateway);
        var hosts = interfaces.Where(s => s.Addresses.Contains(binding)).ToList();
        var own = state == TetherState.On && hosts.Count == 1 && hosts[0].LocalWifiGateway &&
            os.IcsDhcp(gateway) ? hosts[0] : null;
        var clash = interfaces.FirstOrDefault(s => s.Addresses.Any(a =>
            !(s == own && a == binding) && Overlaps(a, gateway)));
        if (clash == null)
        {
            c.Text = own == null ? "The hotspot's address range (" + range + ") is free." :
                own.Name + " is the hotspot's own gateway. No other network overlaps " +
                range + ".";
            return;
        }
        c.Verdict = Verdict.Fail;
        if (clash.LocalVirtualSwitch)
        {
            // Hyper-V and WSL pick their range at start, so no router is involved.
            c.Text = clash.Label + " is a Hyper-V or WSL virtual switch on this PC that uses " +
                "the same addresses as the hotspot (" + range + "), which can prevent " +
                "devices from reaching the internet. Restart WSL (wsl --shutdown) or " +
                "Hyper-V networking, or restart the PC, so it picks another range, or " +
                "change the address range Windows' internet sharing uses.";
            return;
        }
        c.Text = clash.Label + " uses the same addresses as the hotspot (" + range + "), " +
            "which can prevent devices from reaching the internet. Change the address range " +
            "on that network's router, for example to 192.168.1.x, or connect this PC to " +
            "another network.";
        Link(c, "Choose another network", "ms-settings:network-status");
    }

    // Whether an address/prefix overlaps the gateway's /24.
    internal static bool Overlaps(string cidr, string gateway)
    {
        return NativeCore.Overlaps(cidr, gateway);
    }

    // 12. Security software blocking the hotspot's DNS or DHCP. DNS is asked from this PC
    // at the hotspot's address; a DHCP block can only be seen in the addresses devices got.
    static void Traffic(Check c, IWindows os, TetherInfo tether,
        IReadOnlyList<ClientInfo> clients)
    {
        if (tether.State != TetherState.On)
        {
            c.Verdict = Verdict.Skipped;
            c.Text = "Turn the hotspot on to check that devices get addresses and can look " +
                "up websites.";
            return;
        }
        string gateway = os.IcsGateway();
        var dns = os.DnsProbe(gateway);
        // Security software is read only once something is blocked.
        string Blamed()
        {
            IReadOnlyList<string> firewalls;
            try
            {
                firewalls = os.Firewalls();
            }
            catch (Exception)
            {
                // Naming them is only a hint.
                firewalls = Array.Empty<string>();
            }
            return "Security software or a firewall rule may be blocking " +
                (firewalls.Count == 0 ? "it" : "it (found: " + string.Join(", ", firewalls) + ")");
        }
        string BlockAll()
        {
            try
            {
                return !os.FirewallBlocksAllInbound() ? "" : " Windows Firewall is set to " +
                    "block all incoming connections, which blocks the hotspot too: turn off " +
                    "Block all incoming connections in Windows Security > Firewall & network " +
                    "protection.";
            }
            catch (Exception)
            {
                return "";
            }
        }
        if (dns == DnsProbeResult.Blocked)
        {
            c.Verdict = Verdict.Fail;
            c.Text = "Devices on the hotspot can't look up websites, because this PC isn't " +
                "answering their requests (DNS). " + Blamed() + ". Allow Internet Connection " +
                "Sharing, or DNS on port 53, for the hotspot network." + BlockAll();
        }
        else if (dns == DnsProbeResult.UpstreamError)
        {
            // An answer, even an error, came through port 53, so no firewall blocked it.
            c.Verdict = Verdict.Warn;
            c.Text = "This PC answers name lookups (DNS) on the hotspot network, so no " +
                "firewall is blocking them, but the answer was an error from the DNS server " +
                "this PC uses. Check a VPN's DNS, a local DNS service at 127.0.0.1 such as " +
                "Pi-hole, or Tailscale DNS, or try another network.";
            Link(c, "Open network settings", "ms-settings:network-status");
            return;
        }
        else if (clients.Any(client => !FromHotspot(client.Address, gateway)))
        {
            string blamed = Blamed();
            c.Verdict = Verdict.Warn;
            c.Text = "A device has joined but hasn't been given an address by the hotspot. If " +
                "that lasts, " + blamed.Substring(0, 1).ToLowerInvariant() +
                blamed.Substring(1) + ": allow DHCP on ports 67 and 68. A DHCP block can't " +
                "be checked directly." + BlockAll();
        }
        else if (tether.Clients > clients.Count)
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = "This PC answers name lookups (DNS) on the hotspot network, but Windows " +
                "counts " + tether.Clients + " devices and listed " + clients.Count + ", so " +
                "whether they got addresses can't be checked.";
            return;
        }
        else
        {
            c.Text = clients.Count == 0 ? "No devices have joined yet, and this PC answers " +
                "name lookups (DNS) on the hotspot network. Addresses are checked once one " +
                "joins." : "Devices get addresses from the hotspot, and this PC answers name " +
                "lookups (DNS) at its address.";
            return;
        }
        Link(c, "Open firewall settings", "windowsdefender://network/");
    }

    // An address the hotspot gave: in the /24 Windows' sharing serves, so not one a device
    // assigned itself (169.254.x.x) or kept from another network.
    internal static bool FromHotspot(string address, string gateway) =>
        System.Net.IPAddress.TryParse(address, out var ip) &&
        System.Net.IPAddress.TryParse(gateway, out var hotspot) &&
        ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(hotspot) &&
        ip.GetAddressBytes().Take(3).SequenceEqual(hotspot.GetAddressBytes().Take(3));

    // 13. Windows lets at most MaxClients (8) devices join.
    static void Devices(Check c, TetherInfo tether)
    {
        int max = tether.MaxClients > 0 ? tether.MaxClients : 8;
        if (tether.State != TetherState.On)
        {
            c.Text = "Up to " + max + " devices can join.";
        }
        else if (tether.Clients < 0)
        {
            c.Verdict = Verdict.CantCheck;
            c.Text = "Windows didn't say how many devices are connected. Up to " + max +
                " can join.";
        }
        else if (tether.Clients >= max)
        {
            c.Verdict = Verdict.Warn;
            c.Text = "The hotspot is full: " + tether.Clients + " of " + max + " devices, " +
                "the most Windows allows. Check the list and disconnect one on the device.";
            Link(c, "See connected devices", HotspotPage);
        }
        else
        {
            c.Text = tether.Clients + " of " + max + " devices connected.";
        }
    }

    // 14. Devices on the hotspot use this connection's data allowance. Turning on asks
    // first.
    static void Metered(Check c, SourceInfo shared)
    {
        if (shared == null)
        {
            c.Verdict = Verdict.Skipped;
            c.Text = "Needs an internet connection.";
            return;
        }
        string cost = DataCost(shared);
        c.Verdict = cost == null ? Verdict.Pass : Verdict.Warn;
        c.Text = cost ?? shared.Label + " isn't metered.";
        if (cost != null)
        {
            c.Text += " Review your plan or choose another connection.";
            Link(c, "Review connection settings", shared.Cellular ?
                "ms-settings:network-cellular" : "ms-settings:network-status");
        }
    }

    // What sharing this connection costs, or null when Windows says it's unmetered.
    internal static string DataCost(SourceInfo source)
    {
        bool metered = source.Cost == "Fixed" || source.Cost == "Variable";
        bool free = source.Cost == "Unrestricted";
        if (free && !source.Cellular && !source.Roaming && !source.OverDataLimit)
        {
            return null;
        }
        string usage = ", so devices on the hotspot use your data allowance.";
        return (source.Cellular ? source.Label + " is a cellular connection" + usage :
            metered ? source.Label + " is set as metered" + usage :
            free ? source.Label + " may charge for data." : "Windows doesn't say whether " +
            source.Label + " is metered, so devices on the hotspot may use your data " +
            "allowance.") +
            (source.Roaming ? " You're roaming, which can cost extra." : "") +
            (source.OverDataLimit ? " You're already over your data limit." : "");
    }

    // 15. After a restart, the hotspot comes back only if the app starts at sign-in. The
    // hotspot belongs to the signed-in user, so Windows can't start it before sign-in.
    static void Restarts(Check c, IWindows os, HotspotController hotspot)
    {
        if (os.StartsAtSignIn())
        {
            c.Text = "After a restart, the hotspot turns on once you sign in. Windows " +
                "doesn't allow it before sign-in.";
            return;
        }
        c.Verdict = Verdict.Warn;
        c.Text = "After a restart, the hotspot stays off until you turn it on, because " +
            "start at sign-in is off.";
        c.FixLabel = "Start at sign-in";
        c.Fix = () => Task.FromResult(hotspot.SetStartup(true));
    }

    // 16. Whether the Settings page opens can't be checked from this PC. It needs the
    // Wi-Fi adapter and the services, which are checked above.
    static void SettingsPage(Check c, IReadOnlyList<Check> earlier)
    {
        Link(c, "Open the page", HotspotPage);
        if (earlier.Any(e => (e.Mode == 1 || e.Mode == 3) && e.Verdict == Verdict.Fail))
        {
            c.Verdict = Verdict.Fail;
            c.Text = "The Mobile hotspot page may stay blank. Fix the adapter, service " +
                "or driver problems above, then open the page.";
            return;
        }
        c.Verdict = Verdict.CantCheck;
        c.Text = "Whether the Mobile hotspot page in Settings opens can't be checked from " +
            "here, but the adapter and services it needs are working.";
    }

    // 17. Everything else works for a standard user; fixes that need administrator
    // rights are marked and ask through UAC.
    static void Permissions(Check c, IWindows os)
    {
        c.Text = os.IsAdmin() ? "One Click Hotspot is running as administrator." :
            "One Click Hotspot runs without administrator rights. Fixes marked with a " +
            "shield ask Windows for permission first.";
    }

    static void Elevated(Check c, IWindows os, string label, params string[] ops)
    {
        c.FixLabel = label;
        c.Operations = ops;
        c.Fix = () => Admin.Run(os, ops);
    }

    static void DeviceManager(Check c) =>
        Link(c, "Open Device Manager", Path.Combine(Environment.SystemDirectory, "devmgmt.msc"));

    static void Link(Check c, string label, string target)
    {
        c.FixLabel = label;
        c.Target = target;
    }
}

enum TetherState
{
    Unknown,
    Off,
    On,
    Transition
}

sealed class TetherInfo
{
    public TetherState State;
    // Clients is -1 when Windows can't say.
    public int Clients, MaxClients;
}

// Status is a TetheringOperationStatus name, or Timeout or Error.
sealed class TetherResult
{
    public string Status = "", Message = "";

    public bool Ok
    {
        get { return Status == "Success"; }
    }
}

// A connected network the hotspot could share. Id is the adapter's; NetworkId is the
// network it's connected to, or "" when Windows can't say.
sealed class SourceInfo
{
    public string Id = "", Name = "", Description = "", NetworkId = "";
    public int IanaType;
    public bool Hardware, Internet, Roaming, OverDataLimit, Cellular;
    public string Cost = "Unknown", Capability = "Enabled";
    public string[] Addresses = new string[0];
    public bool LocalWifiGateway;
    // A Hyper-V or WSL switch inside this PC, or a VPN's tunnel. Neither is Hardware.
    public bool LocalVirtualSwitch, VpnTunnel;
    // Read only for Diagnose: the Wi-Fi network's band and frequency, 0 when unknown,
    // and whether Windows withheld them because location access is off.
    public string WifiBand;
    public int WifiFrequencyKhz;
    public bool WifiLocationDenied;

    public string Label => Description.Length > 0 && Description != Name ?
        Name + " (" + Description + ")" : Name;
}

enum AccessPointRead { Settings, Diagnosis, Credentials }

sealed class AccessPoint
{
    public string Ssid = "", Passphrase = "", Band, Security;
    public string[] Bands = new string[0], Securities = new string[0];
}

sealed class ClientInfo
{
    public string Mac = "", Name = "", Address = "";
}

sealed class AdapterInfo
{
    public string Name = "", InstanceId = "", DriverVersion = "", DriverDate = "";
    public int Problem;
}

sealed class RadioInfo
{
    public bool Allowed, Present, On, AllOff;
}

sealed class ServiceInfo
{
    public bool Exists, Running;
    // Windows SCM start modes: auto, delayed-auto, demand or disabled.
    public string StartMode = "";
    public int ExitCode;
}

sealed class PolicyInfo
{
    public int? MdmInternetSharing, ShowSharedAccessUi;
}

// The thin layer over Windows. Each member maps onto one WinRT, WMI, service,
// registry or Win32 call, so the logic above it can be tested with a fake. Start and
// Stop report failures in their result instead of throwing; Tether and Clients return
// Unknown or nothing when Windows can't answer. A null sourceId means the connection
// Windows uses for internet.
interface IWindows
{
    // Potentially blocking reads run away from the window thread; fakes stay deterministic.
    Task<T> ReadAsync<T>(Func<T> read, int milliseconds = 30000, bool forAutoOff = false);
    // The connected networks. The diagnostic read also asks each one's sharing capability
    // and Wi-Fi band, which take longer; polls and the window don't need them.
    IReadOnlyList<SourceInfo> Sources(bool diagnostic = false);
    string InternetSourceId();
    // Raised, on a worker, when Windows' connections change.
    event Action NetworkChanged;
    // The connection Windows' internet sharing shares now, from its settings; null when
    // none. Throws when they can't be read.
    string SharedConnectionId();
    // Every interface that's up, with its IPv4 addresses, whether Windows has a connection
    // for it or not; apart from the hotspot's own.
    IReadOnlyList<SourceInfo> Interfaces(string gateway);
    bool IcsDhcp(string gateway);
    // The connection Windows uses for internet, read on its own; null when there's none.
    // Throws when its connectivity or cost can't be read.
    SourceInfo InternetSource();
    TetherInfo Tether();
    Task<TetherResult> Start(string sourceId);
    Task<TetherResult> Stop();
    AccessPoint ReadAccessPoint(AccessPointRead read = AccessPointRead.Settings);
    Task WriteAccessPoint(AccessPoint ap);
    IReadOnlyList<ClientInfo> Clients();
    bool? PowerSaving();
    Task SetPowerSaving(bool enabled);
    Task<RadioInfo> WifiRadio();
    Task<bool> TurnOnWifiRadio();
    AdapterInfo WifiAdapter();
    // Windows' virtual Wi-Fi adapter the hotspot runs on; an empty Name when there's none.
    AdapterInfo VirtualWifiAdapter();
    // "allowed", "blocked", "unsupported", "set" (by this PC's settings, unconfirmed by
    // the driver) or "unknown".
    string AdapterPowerManagement(string instanceId);
    ServiceInfo Service(string name);
    // Whether Windows logged, since it started, that the internet sharing driver failed to
    // unload. Its old copy then stays in memory, and it can't load until the PC restarts.
    bool NatUnloadFailed();
    // Fast Startup, which keeps a stuck driver through Shut down. Unknown is on.
    bool FastStartup();
    PolicyInfo Policies();
    string IcsGateway();
    // The enabled firewall products Windows Security knows of.
    IReadOnlyList<string> Firewalls();
    // Windows Firewall's "Block all incoming connections" on the public or private
    // profile; false when it can't say.
    bool FirewallBlocksAllInbound();
    // Whether the hotspot's DNS answers, refuses or relays an upstream error.
    DnsProbeResult DnsProbe(string gateway);
    // A VPN's routes: bit 1 for a default or split-default route, bit 2 for a route
    // overlapping the gateway's range.
    int VpnRoutes(string gateway);
    bool IsAdmin();
    // The app's own settings for this user; null when unset. Writing null removes one.
    string ReadSetting(string name);
    void WriteSetting(string name, string value);
    // The app's log: appends a line, and the folder that holds it.
    void Log(string text);
    string LogFolder();
    // Opens a Settings page (an ms-settings: link) or a file.
    void Open(string target);
    // Like Start > Restart: apps with unsaved work can still hold it up.
    void RestartPc();
    // Start at sign-in, for this user.
    bool StartsAtSignIn();
    void SetStartup(bool on);
    // Starts this exe with these operations through a UAC prompt. Returns its exit
    // code, or null when the user declined.
    Task<int?> Elevate(IList<string> ops);
    // Need administrator rights; run in the elevated copy.
    void SetServiceStartMode(string name, string mode);
    void StopService(string name);
    void StartService(string name);
    void SetAdapterPower(string instanceId, bool allowed);
    // Return whether Windows needs a restart to finish.
    bool RestartDevice(string instanceId);
    bool EnableDevice(string instanceId);
}

static class Wait
{
    // Windows calls can hang while the Wi-Fi driver is resetting. One that takes too long
    // is canceled, through the token start passes to AsTask, and the app stops waiting.
    public static async Task<T> Within<T>(
        Func<System.Threading.CancellationToken, Task<T>> start, int milliseconds, string what)
    {
        Task<T> task = null;
        await Within(token => (Task)(task = start(token)), milliseconds, what);
        return task.Result;
    }

    public static async Task Within(Func<System.Threading.CancellationToken, Task> start,
        int milliseconds, string what)
    {
        var cancel = new System.Threading.CancellationTokenSource();
        bool timedOut = false;
        try
        {
            var task = start(cancel.Token);
            if (!task.IsCompleted)
            {
                // Let successful reads release their timers immediately without
                // signaling the operation's cancellation token.
                using (var deadline = new System.Threading.CancellationTokenSource())
                {
                    var timeout = Task.Delay(milliseconds, deadline.Token);
                    if (await Task.WhenAny(task, timeout) != task && !task.IsCompleted)
                    {
                        timedOut = true;
                        try { cancel.Cancel(); }
                        finally
                        {
                            _ = task.ContinueWith(t =>
                            {
                                _ = t.Exception;
                                cancel.Dispose();
                            }, TaskScheduler.Default);
                        }
                        throw new System.TimeoutException(what + " took longer than " +
                            milliseconds / 1000 + " s.");
                    }
                    deadline.Cancel();
                }
            }
            await task;
        }
        finally
        {
            if (!timedOut)
            {
                cancel.Dispose();
            }
        }
    }
}

// Adapter kinds and descriptions change only with the adapters, so connection lists read
// them at most once a minute and again after the connections change. Kinds and
// descriptions are kept apart, so a read of kinds alone never drops descriptions.
internal sealed class AdapterMetadataCache
{
    readonly object gate = new object();
    readonly IClock clock;
    readonly long ttlMs;
    long nextRead, kindsApplied, descriptionsApplied;
    Entry<Dictionary<string, NativeAdapterKind>> kinds;
    Entry<Dictionary<string, string>> descriptions;

    sealed class Entry<T>
    {
        public long Epoch, CapturedMs;
        public T Value;
    }

    internal AdapterMetadataCache(IClock clock, long ttlMs = 60000)
    {
        this.clock = clock;
        this.ttlMs = ttlMs;
    }

    // Descriptions are read and returned only when readDescriptions is given, else null.
    // Windows is asked outside the lock; a read overtaken by a later start or Clear()
    // is returned to its caller without overwriting newer cached state.
    internal (Dictionary<string, NativeAdapterKind> Kinds, Dictionary<string, string> Descriptions)
        Get(long currentEpoch, Func<long> readEpoch, bool forceRefresh,
            Func<Dictionary<string, NativeAdapterKind>> readKinds,
            Func<Dictionary<string, string>> readDescriptions)
    {
        Dictionary<string, NativeAdapterKind> cachedKinds = null;
        Dictionary<string, string> cachedDescriptions = null;
        long readId;
        lock (gate)
        {
            if (!forceRefresh)
            {
                cachedKinds = Fresh(kinds, currentEpoch);
                cachedDescriptions = readDescriptions == null ? null :
                    Fresh(descriptions, currentEpoch);
                if (cachedKinds != null && (readDescriptions == null || cachedDescriptions != null))
                {
                    return (cachedKinds, cachedDescriptions);
                }
            }
            readId = ++nextRead;
        }
        var readKindsNow = cachedKinds == null ? readKinds() : null;
        var readDescriptionsNow = readDescriptions != null && cachedDescriptions == null ?
            readDescriptions() : null;
        lock (gate)
        {
            if (readEpoch() == currentEpoch)
            {
                long now = clock.Ms;
                if (readKindsNow != null && readId > kindsApplied)
                {
                    kinds = Keep(readKindsNow, currentEpoch, now);
                    kindsApplied = readId;
                }
                if (readDescriptionsNow != null && readId > descriptionsApplied)
                {
                    descriptions = Keep(readDescriptionsNow, currentEpoch, now);
                    descriptionsApplied = readId;
                }
            }
        }
        return (cachedKinds ?? readKindsNow, cachedDescriptions ?? readDescriptionsNow);
    }

    T Fresh<T>(Entry<T> entry, long epoch) where T : class =>
        entry != null && entry.Epoch == epoch && clock.Ms - entry.CapturedMs < ttlMs ?
            entry.Value : null;

    static Entry<T> Keep<T>(T value, long epoch, long now) =>
        new Entry<T> { Epoch = epoch, CapturedMs = now, Value = value };

    internal void Clear()
    {
        lock (gate)
        {
            long clearId = ++nextRead;
            kinds = null;
            descriptions = null;
            kindsApplied = clearId;
            descriptionsApplied = clearId;
        }
    }
}

sealed class WindowsPlatform : IWindows
{
    VerifiedExecutable executable;

    public static WindowsPlatform ForApp()
    {
        var platform = new WindowsPlatform();
        try
        {
            using (var process = Process.GetCurrentProcess())
            {
                platform.executable = new VerifiedExecutable(process.MainModule.FileName);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
            ex is Win32Exception || ex is System.Security.SecurityException)
        {
            // Normal sharing still works. A missing baseline disables elevation and startup registration.
        }
        return platform;
    }

    // Polling, the settings fields, and diagnostics can overlap. A synchronous
    // Windows call keeps its slot until it returns, even if its caller gave up.
    readonly System.Threading.SemaphoreSlim reads = new System.Threading.SemaphoreSlim(8, 8);
    readonly System.Threading.SemaphoreSlim autoOffRead = new System.Threading.SemaphoreSlim(1, 1);

    public Task<T> ReadAsync<T>(Func<T> read, int milliseconds = 30000, bool forAutoOff = false) =>
        Wait.Within(token =>
        {
            var slots = forAutoOff ? autoOffRead : reads;
            if (!slots.Wait(0))
                throw new System.TimeoutException("Windows is still processing earlier requests. Try again shortly.");
            // Schedule without a cancellation token so the finally always runs.
            return Task.Run(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    return read();
                }
                finally { slots.Release(); }
            });
        }, milliseconds, "Reading from Windows");
    const string ApConfig =
        "Windows.Networking.NetworkOperators.NetworkOperatorTetheringAccessPointConfiguration";
    readonly Dictionary<string, NetworkOperatorTetheringManager> managers =
        new Dictionary<string, NetworkOperatorTetheringManager>(StringComparer.OrdinalIgnoreCase);
    long managerEpoch;
    bool watching;
    Action networkChanged;
    readonly AdapterMetadataCache adapterCache = new AdapterMetadataCache(new SystemClock());

    // Watched first, so a change to the connections moves the epoch on.
    long CurrentEpoch()
    {
        Watch();
        return Epoch();
    }

    long Epoch()
    {
        lock (managers)
        {
            return managerEpoch;
        }
    }

    // Each adapter's description by its GUID, the first listed for a GUID winning.
    static Dictionary<string, string> Descriptions()
    {
        var descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!Guid.TryParse(nic.Id, out var id)) { continue; }
            string key = id.ToString("B");
            if (!descriptions.ContainsKey(key)) { descriptions.Add(key, nic.Description); }
        }
        return descriptions;
    }

    // NetworkAdapter is a WinRT call. Hold its result only for this enumeration.
    internal static IEnumerable<(T Profile, A Adapter)> WithAdapters<T, A>(
        IEnumerable<T> profiles, Func<T, A> getAdapter) where A : class
    {
        foreach (var profile in profiles)
        {
            var adapter = getAdapter(profile);
            if (adapter != null) { yield return (profile, adapter); }
        }
    }

    // A diagnosis reads the adapters again.
    public IReadOnlyList<SourceInfo> Sources(bool diagnostic = false)
    {
        var (kinds, descriptions) = adapterCache.Get(CurrentEpoch(), Epoch, diagnostic,
            NativeCore.AdapterKinds, Descriptions);
        var sources = new List<SourceInfo>();
        var profiles = WithAdapters(NetworkInformation.GetConnectionProfiles(), p => p.NetworkAdapter)
            .Select(p => (p.Profile, p.Adapter, Id: p.Adapter.NetworkAdapterId,
                Level: p.Profile.GetNetworkConnectivityLevel()));
        foreach (var (profile, adapter, id, level) in BestPerAdapter(profiles, p => p.Id, p => (int)p.Level))
        {
            if (level == NetworkConnectivityLevel.None)
            {
                continue;
            }
            var source = Describe(profile, adapter, id, level, diagnostic);
            source.Description = descriptions.TryGetValue(source.Id, out var description) ?
                description : "";
            Classify(source, kinds);
            sources.Add(source);
        }
        return sources;
    }

    // A Wi-Fi adapter keeps a profile for each network it joined, and one adapter can list
    // a stale local-only profile beside its online one. Each adapter's best connectivity
    // wins, in the order Windows listed the adapters.
    internal static List<T> BestPerAdapter<T>(IEnumerable<T> profiles, Func<T, Guid> adapter,
        Func<T, int> level) =>
        profiles.GroupBy(adapter).Select(g => g.Aggregate((best, p) =>
            level(p) > level(best) ? p : best)).ToList();

    // Physical, tethered (USB, Bluetooth PAN) and Hyper-V external switches are hardware;
    // a switch inside this PC and a VPN's tunnel are not. Unlisted adapters aren't either.
    static void Classify(SourceInfo source, Dictionary<string, NativeAdapterKind> kinds)
    {
        if (kinds.TryGetValue(source.Id, out var kind))
        {
            source.Hardware = kind.Hardware;
            source.LocalVirtualSwitch = kind.LocalVirtualSwitch;
            source.VpnTunnel = kind.VpnTunnel;
        }
    }

    public SourceInfo InternetSource()
    {
        var profile = NetworkInformation.GetInternetConnectionProfile();
        var adapter = profile?.NetworkAdapter;
        if (adapter == null)
        {
            return null;
        }
        var source = Describe(profile, adapter, adapter.NetworkAdapterId, profile.GetNetworkConnectivityLevel(), false);
        try
        {
            Classify(source, adapterCache.Get(CurrentEpoch(), Epoch, false,
                NativeCore.AdapterKinds, null).Kinds);
        }
        catch (Win32Exception)
        {
            // Only for choosing between connections; this is the only one known.
        }
        return source;
    }

    static SourceInfo Describe(ConnectionProfile profile, NetworkAdapter adapter, Guid id,
        NetworkConnectivityLevel level, bool diagnostic)
    {
        var cost = profile.GetConnectionCost();
        var source = new SourceInfo
        {
            Id = id.ToString("B"),
            Name = profile.ProfileName ?? "",
            NetworkId = NetworkId(adapter),
            IanaType = (int)adapter.IanaInterfaceType,
            Internet = level == NetworkConnectivityLevel.InternetAccess,
            Cost = cost.NetworkCostType.ToString(),
            Roaming = cost.Roaming,
            OverDataLimit = cost.OverDataLimit,
            Cellular = profile.IsWwanConnectionProfile
        };
        if (diagnostic)
        {
            source.Capability = Capability(profile);
            if (profile.IsWlanConnectionProfile)
            {
                var (khz, denied) = Wlan.Frequency(id);
                source.WifiFrequencyKhz = khz;
                source.WifiLocationDenied = denied;
                source.WifiBand = NativeCore.BandOf(khz);
            }
        }
        return source;
    }

    // The network the adapter is connected to, as Windows identifies it.
    static string NetworkId(NetworkAdapter adapter)
    {
        try
        {
            return adapter.NetworkItem.NetworkId.ToString("B");
        }
        catch (Exception)
        {
            return "";
        }
    }

    static string Capability(ConnectionProfile profile)
    {
        try
        {
            return NetworkOperatorTetheringManager
                .GetTetheringCapabilityFromConnectionProfile(profile).ToString();
        }
        catch (Exception)
        {
            return "Unknown";
        }
    }

    static string[] Ipv4(IPInterfaceProperties properties)
    {
        return properties.UnicastAddresses
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address + "/" + a.PrefixLength)
            .ToArray();
    }

    public string InternetSourceId() =>
        NetworkInformation.GetInternetConnectionProfile()?.NetworkAdapter?.NetworkAdapterId.ToString("B");

    // The manager for a connection's profile: the profile connected now, as a Wi-Fi
    // adapter keeps one for each network it joined before. Without a connection, the one
    // Windows uses for internet, else any: any connection reaches the one hotspot, so it
    // can be read and stopped. Windows is asked outside the lock, as it can be slow.
    NetworkOperatorTetheringManager Manager(string sourceId)
    {
        string key = sourceId ?? "";
        Watch();
        long epoch;
        lock (managers)
        {
            if (managers.TryGetValue(key, out var cached))
            {
                return cached;
            }
            epoch = managerEpoch;
        }
        var profile = sourceId == null ? NetworkInformation.GetInternetConnectionProfile() :
            null;
        if (profile?.NetworkAdapter == null)
        {
            // The best connected profile, so a stale local-only one never hides an online
            // one; else any.
            profile = WithAdapters(NetworkInformation.GetConnectionProfiles(), p => p.NetworkAdapter)
                .Where(p => sourceId == null || p.Adapter.NetworkAdapterId.ToString("B") == sourceId)
                .Select(p => (p.Profile, Level: (int)p.Profile.GetNetworkConnectivityLevel()))
                .Aggregate(((ConnectionProfile)null, -1), (best, p) =>
                    p.Level > best.Item2 ? (p.Profile, p.Level) : best).Item1;
        }
        if (profile == null)
        {
            throw new InvalidOperationException(sourceId == null ?
                "This PC isn't connected to any network." :
                "That connection is no longer available.");
        }
        var manager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
        lock (managers)
        {
            if (epoch == managerEpoch)
            {
                managers[key] = manager;
            }
        }
        return manager;
    }

    public event Action NetworkChanged
    {
        add
        {
            Watch();
            networkChanged += value;
        }
        remove
        {
            networkChanged -= value;
        }
    }

    // Each manager belongs to a profile, so all are dropped when the connections change.
    void Watch()
    {
        lock (managers)
        {
            if (watching)
            {
                return;
            }
            watching = true;
        }
        NetworkInformation.NetworkStatusChanged += sender =>
        {
            Forget();
            networkChanged?.Invoke();
        };
    }

    // A manager for a vanished or reset connection throws from then on.
    void Forget()
    {
        lock (managers)
        {
            managerEpoch++;
            managers.Clear();
        }
        // Outside the managers lock: the cache takes its own, then reads the epoch.
        adapterCache.Clear();
    }

    public TetherInfo Tether()
    {
        var info = new TetherInfo();
        NetworkOperatorTetheringManager manager;
        try
        {
            manager = Manager(null);
            var state = manager.TetheringOperationalState;
            info.State = state == TetheringOperationalState.On ? TetherState.On :
                state == TetheringOperationalState.Off ? TetherState.Off :
                state == TetheringOperationalState.InTransition ? TetherState.Transition :
                TetherState.Unknown;
        }
        catch (Exception)
        {
            Forget();
            return info;
        }
        // The counts can fail while the state reads.
        try
        {
            info.Clients = (int)manager.ClientCount;
            info.MaxClients = (int)manager.MaxClientCount;
        }
        catch (Exception)
        {
            info.Clients = -1;
        }
        return info;
    }

    public Task<TetherResult> Start(string sourceId)
    {
        return Operate(sourceId, true);
    }

    public Task<TetherResult> Stop()
    {
        return Operate(null, false);
    }

    async Task<TetherResult> Operate(string sourceId, bool start)
    {
        try
        {
            var manager = Manager(sourceId);
            var result = await Wait.Within(token => start ?
                manager.StartTetheringAsync().AsTask(token) :
                manager.StopTetheringAsync().AsTask(token), 60000,
                start ? "Starting the hotspot" : "Stopping the hotspot");
            return new TetherResult
            {
                Status = result.Status.ToString(),
                Message = result.AdditionalErrorMessage ?? ""
            };
        }
        catch (Exception ex)
        {
            Forget();
            return new TetherResult
            {
                Status = ex is System.TimeoutException ? "Timeout" : "Error",
                Message = ex.Message
            };
        }
    }

    public AccessPoint ReadAccessPoint(AccessPointRead read = AccessPointRead.Settings)
    {
        var config = Manager(null).GetCurrentAccessPointConfiguration();
        var ap = new AccessPoint { Ssid = config.Ssid, Passphrase = config.Passphrase };
        if (read == AccessPointRead.Credentials) { return ap; }
        bool diagnosis = read == AccessPointRead.Diagnosis;
        if (ApiInformation.IsPropertyPresent(ApConfig, "Band"))
        {
            ReadBand(config, ap, diagnosis);
        }
        if (ApiInformation.IsPropertyPresent(ApConfig, "AuthenticationKind"))
        {
            ReadSecurity(config, ap, diagnosis);
        }
        return ap;
    }

    // Keep the newer WinRT enum out of methods JIT-compiled on older Windows builds.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ReadBand(NetworkOperatorTetheringAccessPointConfiguration config,
        AccessPoint ap, bool diagnosis)
    {
        var current = config.Band;
        ap.Band = current.ToString();
        var bands = (TetheringWiFiBand[])Enum.GetValues(typeof(TetheringWiFiBand));
        bool Supported(TetheringWiFiBand band) => BandSupported(config, band);
        ap.Bands = diagnosis
            ? DiagnosticBands(bands, current, TetheringWiFiBand.TwoPointFourGigahertz, Supported)
            : bands.Where(Supported).Select(band => band.ToString()).ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteBand(NetworkOperatorTetheringAccessPointConfiguration config, string band)
    {
        config.Band = (TetheringWiFiBand)Enum.Parse(typeof(TetheringWiFiBand), band);
    }

    // The band check needs current support, the 2.4 GHz fallback and the
    // distinction between an unsupported choice and an empty support list.
    internal static string[] DiagnosticBands<T>(T[] bands, T current, T fallback, Func<T, bool> supported)
    {
        bool Needed(T band) => EqualityComparer<T>.Default.Equals(band, current) ||
            EqualityComparer<T>.Default.Equals(band, fallback);
        var matches = bands.Where(Needed).Where(supported).Select(b => b.ToString()).ToArray();
        return matches.Length != 0 ? matches :
            bands.Where(b => !Needed(b)).Where(supported).Take(1).Select(b => b.ToString()).ToArray();
    }

    static bool BandSupported(NetworkOperatorTetheringAccessPointConfiguration config,
        TetheringWiFiBand band)
    {
        try
        {
            return config.IsBandSupported(band);
        }
        catch (ArgumentException)
        {
            // Bands newer than this Windows version.
            return false;
        }
    }

    // Kept out of line: TetheringWiFiAuthenticationKind only exists on Windows 11
    // 24H2+, and the JIT must not see it on older versions.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ReadSecurity(NetworkOperatorTetheringAccessPointConfiguration config,
        AccessPoint ap, bool diagnosis)
    {
        var current = config.AuthenticationKind;
        ap.Security = current.ToString();
        ap.Securities = Enum.GetValues(typeof(TetheringWiFiAuthenticationKind))
            .Cast<TetheringWiFiAuthenticationKind>()
            .Where(kind => (!diagnosis || kind == current) && config.IsAuthenticationKindSupported(kind))
            .Select(kind => kind.ToString())
            .ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WriteSecurity(NetworkOperatorTetheringAccessPointConfiguration config,
        string security)
    {
        config.AuthenticationKind = (TetheringWiFiAuthenticationKind)Enum.Parse(
            typeof(TetheringWiFiAuthenticationKind), security);
    }

    public async Task WriteAccessPoint(AccessPoint ap)
    {
        var manager = Manager(null);
        var config = manager.GetCurrentAccessPointConfiguration();
        config.Ssid = ap.Ssid;
        config.Passphrase = ap.Passphrase;
        if (ap.Band != null && ApiInformation.IsPropertyPresent(ApConfig, "Band"))
        {
            WriteBand(config, ap.Band);
        }
        if (ap.Security != null && ApiInformation.IsPropertyPresent(ApConfig, "AuthenticationKind"))
        {
            WriteSecurity(config, ap.Security);
        }
        await Wait.Within(token => manager.ConfigureAccessPointAsync(config).AsTask(token),
            30000, "Saving the network settings");
    }

    public IReadOnlyList<ClientInfo> Clients()
    {
        var clients = new List<ClientInfo>();
        IReadOnlyList<NetworkOperatorTetheringClient> found;
        try
        {
            found = Manager(null).GetTetheringClients();
        }
        catch (Exception)
        {
            Forget();
            return clients;
        }
        // Most polls find no devices. Avoid enumerating addresses and neighbours
        // until a connected client actually needs an IPv4 fallback.
        Dictionary<string, string> arp = null;
        foreach (var client in found)
        {
            IReadOnlyList<HostName> names;
            string mac;
            try
            {
                names = client.HostNames.ToList();
                mac = client.MacAddress ?? "";
            }
            catch (Exception)
            {
                // It left while being read.
                continue;
            }
            string address = names.Where(h => h.Type == HostNameType.Ipv4)
                .Select(h => h.CanonicalName).FirstOrDefault();
            if (address == null)
            {
                if (arp == null)
                {
                    try { arp = NativeCore.Neighbors(IcsGateway()); }
                    catch (Win32Exception) { arp = new Dictionary<string, string>(); }
                }
                if (arp.TryGetValue(MacKey(mac), out var neighbor)) { address = neighbor; }
            }
            clients.Add(new ClientInfo
            {
                Mac = mac,
                // A device names itself, so its name is cleaned before it's shown.
                Name = ClientSanitizer.SanitizeDisplayName(names
                    .Where(h => h.Type == HostNameType.DomainName)
                    .Select(h => h.DisplayName).FirstOrDefault()),
                Address = address ?? ""
            });
        }
        // Windows' sharing names the devices it gave addresses to in hosts.ics, read only
        // when the hotspot didn't say.
        Dictionary<string, string> named = null;
        foreach (var client in clients.Where(c => c.Name.Length == 0 && c.Address.Length > 0))
        {
            if (named == null)
            {
                string gateway = IcsGateway();
                if (!Diagnostics.FromHotspot(client.Address, gateway)) { continue; }
                named = ParseHostsIcs(ReadHostsIcs(), gateway);
            }
            if (named.TryGetValue(client.Address, out var name))
            {
                client.Name = ClientSanitizer.SanitizeDisplayName(name);
            }
        }
        return clients;
    }

    // An ordinary local file of at most 256 KB; else nothing.
    static string ReadHostsIcs()
    {
        try
        {
            var file = new FileInfo(Path.Combine(Environment.SystemDirectory,
                @"drivers\etc\hosts.ics"));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return "";
            }
            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
                return ReadHostsText(stream);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
            ex is System.Security.SecurityException)
        {
            return "";
        }
    }

    internal static string ReadHostsText(Stream stream)
    {
        // Use the open file's byte length, including any BOM. Allow a sentinel
        // character for growth and discard an inconsistent snapshot.
        long length = stream.Length;
        if (length <= 0 || length > 256 * 1024) { return ""; }
        using (var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true))
        {
            var buffer = new char[(int)length + 1];
            int read = reader.ReadBlock(buffer, 0, buffer.Length);
            return read > length || stream.Length != length ? "" : new string(buffer, 0, read);
        }
    }

    // Lines of "address name.mshome.net # comment" for addresses in the gateway's /24,
    // name by address, the last line for an address winning. The domain is dropped.
    internal static Dictionary<string, string> ParseHostsIcs(string content, string gateway)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reader = new StringReader(content ?? ""))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                int hash = line.IndexOf('#');
                var words = (hash < 0 ? line : line.Substring(0, hash))
                    .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 2 || !Diagnostics.FromHotspot(words[0], gateway) ||
                    System.Net.IPAddress.Parse(words[0]).ToString() != words[0])
                {
                    continue;
                }
                string name = words[1];
                if (name.EndsWith(".mshome.net", StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(0, name.Length - ".mshome.net".Length);
                }
                if (name.Length == 0 || name.Length > 253 || name.Any(ch => char.IsControl(ch) ||
                    ch > 126))
                {
                    continue;
                }
                names[words[0]] = name;
            }
        }
        return names;
    }

    static string MacKey(string mac)
    {
        return Regex.Replace(mac, "[^0-9a-fA-F]", "").ToUpperInvariant();
    }

    // Null before Windows 10 2004, or while the hotspot service can't say.
    public bool? PowerSaving()
    {
        if (!ApiInformation.IsMethodPresent(
            "Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager",
            "IsNoConnectionsTimeoutEnabled"))
        {
            return null;
        }
        try
        {
            return ReadNoConnectionsTimeout();
        }
        catch (Exception)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool ReadNoConnectionsTimeout() =>
        NetworkOperatorTetheringManager.IsNoConnectionsTimeoutEnabled();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Windows.Foundation.IAsyncAction StartNoConnectionsTimeoutChange(bool enabled) =>
        enabled ? NetworkOperatorTetheringManager.EnableNoConnectionsTimeoutAsync() :
            NetworkOperatorTetheringManager.DisableNoConnectionsTimeoutAsync();

    public Task SetPowerSaving(bool enabled)
    {
        if (!ApiInformation.IsMethodPresent(
            "Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager",
            enabled ? "EnableNoConnectionsTimeoutAsync" : "DisableNoConnectionsTimeoutAsync"))
        {
            return Task.FromException(new NotSupportedException(
                "Windows 10 2004 or newer is required for idle power saving."));
        }
        var operation = StartNoConnectionsTimeoutChange(enabled);
        return Wait.Within(token => operation.AsTask(token), 15000, "Changing power saving");
    }

    public async Task<RadioInfo> WifiRadio()
    {
        var info = new RadioInfo();
        info.Allowed = await Wait.Within(token => Radio.RequestAccessAsync().AsTask(token),
            15000, "Asking for radio access") == RadioAccessStatus.Allowed;
        if (!info.Allowed)
        {
            return info;
        }
        var radios = await Wait.Within(token => Radio.GetRadiosAsync().AsTask(token), 15000,
            "Reading radios");
        // A PC can have more than one Wi-Fi radio, such as a USB adapter beside its own.
        var wifi = radios.Where(r => r.Kind == RadioKind.WiFi).ToList();
        info.Present = wifi.Count > 0;
        info.On = wifi.Any(r => r.State == RadioState.On);
        info.AllOff = radios.Count > 0 && radios.All(r => r.State != RadioState.On);
        return info;
    }

    // Every Wi-Fi radio that's off; true only when Windows allowed each.
    public async Task<bool> TurnOnWifiRadio()
    {
        var radios = await Wait.Within(token => Radio.GetRadiosAsync().AsTask(token), 15000,
            "Reading radios");
        var wifi = radios.Where(r => r.Kind == RadioKind.WiFi).ToList();
        if (wifi.Count == 0)
        {
            return false;
        }
        bool allowed = true;
        foreach (var radio in wifi.Where(r => r.State != RadioState.On))
        {
            var status = await Wait.Within(token => radio.SetStateAsync(RadioState.On)
                .AsTask(token), 15000, "Turning on Wi-Fi");
            allowed &= status == RadioAccessStatus.Allowed;
        }
        return allowed;
    }

    public AdapterInfo WifiAdapter() => NativeCore.WifiAdapter();

    public AdapterInfo VirtualWifiAdapter() => NativeCore.VirtualWifiAdapter();

    // Device Manager's "Allow the computer to turn off this device to save power", as the
    // adapter's driver reports it to Windows: "allowed", "blocked" or "unsupported". It's
    // read by the adapter's key alone, so another adapter's failing driver can't fail it.
    // When Windows can't say, the setting NDIS keeps as bits 0x8 and 0x10 of
    // PnPCapabilities: "set", or "allowed" without them, or "unknown" without the value.
    // Anyone can read both.
    public string AdapterPowerManagement(string instanceId)
    {
        try
        {
            using (var key = DriverKey(instanceId, false))
            {
                if (key == null)
                {
                    return "unknown";
                }
                try
                {
                    // AllowComputerToTurnOffDevice: 0 unsupported, 1 disabled, 2 enabled,
                    // 3 inactive.
                    string id = Guid.Parse((string)key.GetValue("NetCfgInstanceId"))
                        .ToString("B");
                    var path = new ManagementPath(
                        "MSFT_NetAdapterPowerManagementSettingData.InstanceID='" + id + "'");
                    var options = new ObjectGetOptions(null, TimeSpan.FromSeconds(10), false);
                    using (var row = new ManagementObject(
                        new ManagementScope(@"root\StandardCimv2"), path, options))
                    {
                        row.Get();
                        int allow = Convert.ToInt32(row["AllowComputerToTurnOffDevice"] ?? 3);
                        if (allow != 3)
                        {
                            return allow == 0 ? "unsupported" : allow == 1 ? "blocked" :
                                "allowed";
                        }
                    }
                }
                catch (Exception ex) when (ex is ManagementException ||
                    ex is UnauthorizedAccessException || ex is FormatException ||
                    ex is ArgumentNullException || ex is COMException)
                {
                    // Read from the registry below.
                }
                return PowerFromCapabilities(key.GetValue("PnPCapabilities") as int?);
            }
        }
        catch (System.Security.SecurityException)
        {
            return "unknown";
        }
    }

    // 0x8 and 0x10 are what Device Manager's checkbox sets; either keeps the adapter on.
    internal const int NoPowerOff = 0x18;

    internal static string PowerFromCapabilities(int? caps) =>
        caps == null ? "unknown" : (caps & NoPowerOff) != 0 ? "set" : "allowed";

    internal static int WithPowerOff(int caps, bool allowed) =>
        allowed ? caps & ~NoPowerOff : caps | NoPowerOff;

    // The adapter's driver settings, Class\{guid}\NNNN, named in its Enum key.
    static Microsoft.Win32.RegistryKey DriverKey(string instanceId, bool writable)
    {
        using (var device = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Enum\" + instanceId))
        {
            var driver = device?.GetValue("Driver") as string;
            return driver == null ? null : Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\" + driver, writable);
        }
    }

    public ServiceInfo Service(string name) => NativeCore.Service(name);

    // Kernel-PnP event 1080 goes to its Device Management log, not System, and signed-in
    // users can read it. The newest is compared with when Windows started, as the kernel
    // keeps it through clock changes. A log that's missing or closed to this user says no.
    public bool NatUnloadFailed()
    {
        try
        {
            var record = Newest("Microsoft-Windows-Kernel-PnP/Device Management",
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] and EventID=1080]" +
                " and EventData[Data[@Name='FailureName']='\\Driver\\IPNAT']]");
            return record != null && record.Value >= BootTimeUtc();
        }
        catch (Exception ex) when (ex is System.Diagnostics.Eventing.Reader.EventLogNotFoundException ||
            ex is UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The time of a log's newest matching event, in UTC, or null.
    static DateTime? Newest(string log, string xpath)
    {
        var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(log,
            System.Diagnostics.Eventing.Reader.PathType.LogName, xpath) { ReverseDirection = true };
        using (var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query))
        using (var record = reader.ReadEvent())
        {
            return record?.TimeCreated?.ToUniversalTime();
        }
    }

    // From the kernel's SystemTimeOfDayInformation (3), whose first field is the boot time
    // as a UTC FILETIME. Else Kernel-General's "operating system started" event, else the
    // tick count.
    static DateTime BootTimeUtc()
    {
        var info = new byte[48];
        if (NtQuerySystemInformation(3, info, info.Length, out _) == 0)
        {
            long boot = BitConverter.ToInt64(info, 0);
            if (boot > 0) { return DateTime.FromFileTimeUtc(boot); }
        }
        try
        {
            var started = Newest("System", "*[System[Provider[@Name=" +
                "'Microsoft-Windows-Kernel-General'] and EventID=12]]");
            if (started != null) { return started.Value; }
        }
        catch (Exception ex) when (ex is System.Diagnostics.Eventing.Reader.EventLogException ||
            ex is UnauthorizedAccessException)
        {
        }
        return DateTime.UtcNow - TimeSpan.FromMilliseconds(GetTickCount64());
    }

    // Shut down only hibernates the kernel while HiberbootEnabled is 1.
    public bool FastStartup() => RegistryInt(
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled") != 0;

    public PolicyInfo Policies()
    {
        return new PolicyInfo
        {
            MdmInternetSharing = RegistryInt(
                @"SOFTWARE\Microsoft\PolicyManager\current\device\Wifi", "AllowInternetSharing"),
            ShowSharedAccessUi = RegistryInt(
                @"SOFTWARE\Policies\Microsoft\Windows\Network Connections",
                "NC_ShowSharedAccessUI")
        };
    }

    static int? RegistryInt(string key, string name)
    {
        using (var opened = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key))
        {
            var value = opened == null ? null : opened.GetValue(name);
            return value is int ? (int?)value : null;
        }
    }

    internal static string NormalizeGateway(string value)
    {
        var trimmed = value?.Trim();
        return trimmed != null && trimmed.Count(c => c == '.') == 3 &&
            System.Net.IPAddress.TryParse(trimmed, out var ip) &&
            ip.AddressFamily == AddressFamily.InterNetwork &&
            ip.ToString() == trimmed ? trimmed : "192.168.137.1";
    }

    public string IcsGateway()
    {
        using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters"))
        {
            var value = key == null ? null : key.GetValue("ScopeAddress") as string;
            return NormalizeGateway(value);
        }
    }

    // Windows Server and LTSC have no Security Center; the query then fails, and the caller
    // names none.
    public IReadOnlyList<string> Firewalls() => EnabledFirewalls(Query(@"root\SecurityCenter2",
        "SELECT displayName, productState FROM FirewallProduct")
        .Select(row => (Convert.ToString(row["displayName"]), row["productState"])));

    // productState's bits 12-15 are 1 while the product is on. Named once each.
    internal static IReadOnlyList<string> EnabledFirewalls(
        IEnumerable<(string Name, object State)> products) =>
        products.Where(p => !string.IsNullOrWhiteSpace(p.Name) && p.State != null &&
            ((Convert.ToUInt32(p.State) >> 12) & 0xF) == 1)
            .Select(p => p.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // NET_FW_PROFILE2_PRIVATE (2) and NET_FW_PROFILE2_PUBLIC (4), only where Windows
    // Firewall is on for the profile.
    public bool FirewallBlocksAllInbound()
    {
        var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", false);
        if (type == null) { return false; }
        object policy = null;
        try
        {
            policy = Activator.CreateInstance(type);
            bool Get(string name, int profile) => Convert.ToBoolean(type.InvokeMember(name,
                System.Reflection.BindingFlags.GetProperty, null, policy, new object[] { profile }));
            return new[] { 2, 4 }.Any(profile => Get("FirewallEnabled", profile) &&
                Get("BlockAllInboundTraffic", profile));
        }
        catch (Exception ex) when (ex is COMException || ex is UnauthorizedAccessException ||
            ex is System.Reflection.TargetInvocationException || ex is MissingMethodException ||
            ex is InvalidCastException)
        {
            return false;
        }
        finally
        {
            if (policy != null && Marshal.IsComObject(policy)) { Marshal.FinalReleaseComObject(policy); }
        }
    }

    public DnsProbeResult DnsProbe(string gateway) => NativeCore.DnsProbe(gateway);

    public int VpnRoutes(string gateway) => NativeCore.VpnRoutes(gateway);

    // The process token's groups do not change while it runs.
    static readonly Lazy<bool> isAdmin = new Lazy<bool>(() =>
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    });

    public bool IsAdmin() => isAdmin.Value;

    const string SettingsKey = @"Software\OneClickHotspot";

    public string ReadSetting(string name)
    {
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey))
        {
            return key?.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames)
                as string;
        }
    }

    public void WriteSetting(string name, string value)
    {
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey))
        {
            key.DeleteValue(name, false);
            if (value != null)
            {
                key.SetValue(name, value);
            }
        }
    }

    public void Log(string text) => Support.Append(LogFolder(), text);

    string logFolder;

    // Run as administrator, the log goes where only administrators can write, as the
    // native cache does, not to a folder the user's other programs could swap.
    public string LogFolder() => logFolder ?? (logFolder = LogFolder(IsAdmin(),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    // Null, so nothing is logged, when that folder isn't on a local drive. An elevated
    // copy never falls back to the user's folder. NativeCore isn't asked, so logging
    // never loads the native library.
    internal static string LogFolder(bool admin, string programFiles, string localAppData)
    {
        string root = admin ? programFiles : localAppData;
        return LocalPath.IsLocalRoot(root) ? Path.Combine(root, "OneClickHotspot") : null;
    }

    public void Open(string target)
    {
        try
        {
            Process.Start(OpenInfo(target))?.Dispose();
        }
        catch (Win32Exception) when (target.StartsWith("windowsdefender:",
            StringComparison.OrdinalIgnoreCase))
        {
            // Windows Security is missing or removed, as on Server and LTSC.
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                "control.exe"), "/name Microsoft.WindowsFirewall") { UseShellExecute = false })
                ?.Dispose();
        }
    }

    // The log opens in Windows' own Notepad, never through the user's .log association,
    // which an elevated copy would run as administrator.
    internal static ProcessStartInfo OpenInfo(string target) =>
        target.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ?
            new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                "\"" + target + "\"") { UseShellExecute = false } :
            new ProcessStartInfo(target) { UseShellExecute = true };

    public void RestartPc()
    {
        Run("shutdown.exe", "/r /t 0");
    }

    // An entry in this user's Run key starts the app in the tray at sign-in. Task Manager
    // and Settings turn such an entry off by giving its StartupApproved value an odd first
    // byte, and leave the entry.
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string RunName = "OneClickHotspot";

    // Keep literal percent sequences in portable paths (including "%20").
    static string RunCommand(string path) => "\"" + path + "\" --tray";

    string CurrentPath()
    {
        if (executable != null) { return executable.FileName; }
        using (var process = Process.GetCurrentProcess()) { return process.MainModule.FileName; }
    }

    // Off when the entry starts another copy, such as one moved since.
    public bool StartsAtSignIn()
    {
        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
        using (var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey))
        {
            return string.Equals(run?.GetValue(RunName, null,
                Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                RunCommand(CurrentPath()),
                StringComparison.OrdinalIgnoreCase) &&
                !(approved?.GetValue(RunName) is byte[] state && state.Length > 0 &&
                    (state[0] & 1) != 0);
        }
    }

    internal static void ChangeStartup(VerifiedExecutable app, bool on,
        Action<string> update, Action clearApproval)
    {
        if (!on)
        {
            update(null);
            clearApproval();
            return;
        }
        if (app == null) { throw new IOException("Reopen a verified copy before enabling startup."); }
        using (app.OpenVerified())
        {
            // Never re-enable a disabled older entry if writing the new one fails.
            update(RunCommand(app.FileName));
            clearApproval();
        }
    }

    public void SetStartup(bool on)
    {
        using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
        using (var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
        {
            ChangeStartup(executable, on, command =>
            {
                if (command == null) { run.DeleteValue(RunName, false); }
                else { run.SetValue(RunName, command, Microsoft.Win32.RegistryValueKind.String); }
            }, () => approved?.DeleteValue(RunName, false));
        }
    }

    public async Task<int?> Elevate(IList<string> ops)
    {
        if (executable == null)
        {
            throw new IOException("The EXE couldn't be verified at launch. Reopen it from a local folder.");
        }
        var info = new ProcessStartInfo(executable.FileName, AdminArguments(ops))
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.SystemDirectory,
            Verb = "runas"
        };
        try
        {
            using (executable.OpenVerified())
            using (var process = Process.Start(info))
            {
                // Its own steps time out sooner; an unprivileged process can't kill it.
                bool exited = await Task.Run(() => process.WaitForExit(300000));
                return exited ? process.ExitCode : -1;
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return null;
        }
    }

    // The helper's command line: each operation a word from Admin's list, nothing else.
    internal static string AdminArguments(IList<string> ops)
    {
        if (!Admin.ValidBatch(ops))
        {
            throw new ArgumentException("Only the app's own repairs can run as administrator.");
        }
        return "--admin " + string.Join(" ", ops);
    }

    public void SetServiceStartMode(string name, string mode) =>
        NativeCore.SetServiceStartMode(name, mode);

    // Only this service, unlike ServiceController.Stop, which would also stop unrelated
    // dependent services. Returns once it has stopped.
    public void StopService(string name) => NativeCore.StopService(name);

    public void StartService(string name)
    {
        using (var service = new ServiceController(name))
        {
            if (service.Status == ServiceControllerStatus.StopPending)
            {
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            if (service.Status == ServiceControllerStatus.Stopped)
            {
                service.Start();
            }
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
    }

    // Applies when the adapter next starts.
    public void SetAdapterPower(string instanceId, bool allowed)
    {
        using (var key = DriverKey(instanceId, true))
        {
            if (key == null)
            {
                throw new InvalidOperationException("Windows has no settings for the adapter.");
            }
            int caps = key.GetValue("PnPCapabilities") as int? ?? 0;
            key.SetValue("PnPCapabilities", WithPowerOff(caps, allowed),
                Microsoft.Win32.RegistryValueKind.DWord);
        }
    }

    public string SharedConnectionId() => SharingSides("IsIcsPublic").FirstOrDefault();

    // Windows' internet sharing's public or private connections. HomeNet's reference reads
    // HNet_Connection.Guid="{...}", the adapter's id. Unlike HNetCfg.HNetShare, which
    // lists nothing without administrator rights, anyone can read it. Hyper-V's switches
    // can be private sides too.
    static List<string> SharingSides(string side) => Query(@"root\Microsoft\HomeNet",
        "SELECT Connection FROM HNet_ConnectionProperties WHERE " + side + " = TRUE")
        .Select(row => Regex.Match(row["Connection"] as string ?? "", "\\{[0-9A-Fa-f-]{36}\\}"))
        .Where(id => id.Success).Select(id => Guid.Parse(id.Value).ToString("B"))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public bool IcsDhcp(string gateway) => NativeCore.IcsDhcp(gateway);

    // Exclude known private adapters first. Subnet also checks whether an
    // otherwise ordinary Wi-Fi interface owns the active ICS DHCP binding.
    public IReadOnlyList<SourceInfo> Interfaces(string gateway)
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            own.UnionWith(SharingSides("IsIcsPrivate"));
        }
        catch (Exception ex) when (ex is ManagementException || ex is COMException ||
            ex is UnauthorizedAccessException)
        {
            // Left to the adapter's kind below.
        }
        Dictionary<string, NativeAdapterKind> kinds;
        try
        {
            kinds = adapterCache.Get(CurrentEpoch(), Epoch, false, NativeCore.AdapterKinds, null)
                .Kinds;
        }
        catch (Win32Exception)
        {
            kinds = new Dictionary<string, NativeAdapterKind>();
        }
        var interfaces = new List<SourceInfo>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up ||
                n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            string id = Guid.TryParse(n.Id, out var guid) ? guid.ToString("B") : n.Id;
            kinds.TryGetValue(id, out var kind);
            // The hotspot's own adapters, whatever Windows' language names them. A Hyper-V
            // or WSL switch is checked even as a private side: its range is its own.
            if (kind?.WifiDirectVirtual == true ||
                own.Contains(id) && kind?.LocalVirtualSwitch != true)
            {
                continue;
            }
            var ip = n.GetIPProperties();
            interfaces.Add(new SourceInfo
            {
                Id = n.Id, Name = n.Name, Description = n.Description, Addresses = Ipv4(ip),
                LocalVirtualSwitch = kind?.LocalVirtualSwitch == true,
                VpnTunnel = kind?.VpnTunnel == true,
                LocalWifiGateway = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                    !ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork) &&
                    ip.UnicastAddresses.Any(a => a.Address.ToString() == gateway &&
                        a.PrefixLength == 24 && a.PrefixOrigin == PrefixOrigin.Manual)
            });
        }
        return interfaces;
    }

    public bool RestartDevice(string instanceId) => NativeCore.RestartDevice(instanceId);

    public bool EnableDevice(string instanceId) => NativeCore.EnableDevice(instanceId);

    // Runs a Windows tool, and throws with its output when it fails.
    static void Run(string exe, string arguments)
    {
        // A 32-bit process on 64-bit Windows sees SysWOW64 as System32.
        string system = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ?
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Sysnative") : Environment.SystemDirectory;
        // Console tools write in the OEM code page.
        var oem = Encoding.GetEncoding((int)GetOEMCP());
        var info = new ProcessStartInfo(Path.Combine(system, exe), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = oem,
            StandardErrorEncoding = oem
        };
        using (var process = Process.Start(info))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60000))
            {
                process.Kill();
                throw new System.TimeoutException(exe + " didn't finish within a minute.");
            }
            // ERROR_SHUTDOWN_IS_SCHEDULED
            if (process.ExitCode == 1190)
            {
                throw new InvalidOperationException("Windows already has a restart or shut " +
                    "down scheduled. Let it finish, or cancel it, then restart the PC.");
            }
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(exe + " failed (" + process.ExitCode + "): " +
                    (error.Result + " " + output.Result).Trim());
            }
        }
    }

    // WMI waits forever by default, and network adapter queries block while a
    // driver is resetting, so every query has a time limit.
    static List<Dictionary<string, object>> Query(string scope, string wql)
    {
        var rows = new List<Dictionary<string, object>>();
        using (var searcher = new ManagementObjectSearcher(scope, wql))
        {
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);
            using (var results = searcher.Get())
            {
                foreach (ManagementBaseObject item in results)
                {
                    using (item)
                    {
                        rows.Add(item.Properties.Cast<PropertyData>()
                            .ToDictionary(p => p.Name, p => p.Value));
                    }
                }
            }
        }
        return rows;
    }

    [DllImport("kernel32.dll")]
    static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")]
    static extern uint GetOEMCP();
    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, byte[] info, int length,
        out int returned);
}

static class Wlan
{
    public static (int Kilohertz, bool LocationDenied) Frequency(Guid iface) =>
        NativeCore.WifiFrequency(iface);
}

static class WifiQr
{
    // A WPA3-only hotspot is named SAE, as phones can't join it as WPA.
    public static Bitmap Render(string ssid, string pass, string security, int pixels) =>
        NativeCore.RenderWifiQr(ssid, pass, security == "Wpa3", pixels);
}
