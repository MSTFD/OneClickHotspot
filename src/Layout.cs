using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Windows.Foundation.Metadata;

// Content determines row heights; the window determines the available width. Spacing
// is on a 4 px grid.
static class UiLayout
{
    // Settings' Text size, 1 to 2.25, which WinForms' fonts don't follow by themselves.
    // Read before the fonts, which are made with it.
    internal static float Scale { get; } = TextScale();

    // Windows 11's type ramp: body, body strong and subtitle. Shared, so windows
    // opened again don't each make fonts.
    public static readonly Font Body = ScaledTypeface(10.5f, false, Scale);
    public static readonly Font Strong = ScaledTypeface(10.5f, true, Scale);
    public static readonly Font Title = ScaledTypeface(17, true, Scale);
    public static readonly Font Subtitle = ScaledTypeface(12, true, Scale);
    public static readonly Font Caption = ScaledTypeface(9.75f, false, Scale);

    internal static Font ScaledTypeface(float size, bool semibold, float scale) =>
        Typeface(size * scale, semibold);

    static float TextScale()
    {
        try
        {
            if (ApiInformation.IsTypePresent("Windows.UI.ViewManagement.UISettings"))
            {
                return Math.Max(1, Math.Min(2.25f, (float)TextScaleFactor()));
            }
        }
        catch (Exception)
        {
            // The usual size where Windows can't say.
        }
        return 1;
    }

    // Kept apart, so a WinRT type that can't load fails here, inside the try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static double TextScaleFactor() =>
        new Windows.UI.ViewManagement.UISettings().TextScaleFactor;

    // Segoe UI Variable, or Segoe UI on Windows 10, which hasn't got it.
    public static Font Typeface(float size, bool semibold)
    {
        var font = new Font("Segoe UI Variable Text" + (semibold ? " Semibold" : ""), size);
        if (font.Name.StartsWith("Segoe UI Variable", StringComparison.Ordinal))
        {
            return font;
        }
        font.Dispose();
        return new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", size);
    }

    public static TableLayoutPanel Column(bool card = false)
    {
        TableLayoutPanel table = card ? new Card() : new TableLayoutPanel();
        table.AutoSize = true;
        table.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        table.Dock = DockStyle.Top;
        table.ColumnCount = 1;
        table.Margin = Padding.Empty;
        table.GrowStyle = TableLayoutPanelGrowStyle.AddRows;
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
    }

    public static Label Heading(string text, string icon)
    {
        var label = new Label { Font = Subtitle, Padding = new Padding(28, 0, 0, 0) };
        Text(label, text);
        label.Margin = new Padding(0, 0, 0, 10);
        label.Paint += (s, e) => Artwork.Glyph(e.Graphics, icon, Theme.Ink,
            new Rectangle(0, 0, label.Padding.Left * 3 / 4, label.Height));
        return label;
    }

    public static void Text(Label label, string text)
    {
        label.Text = text;
        label.AutoSize = true;
        label.Dock = DockStyle.Fill;
        label.Margin = Padding.Empty;
    }

    public static TableLayoutPanel Field(string caption, Control input)
    {
        var field = Column();
        var label = new Label();
        Text(label, caption);
        label.Font = Strong;
        label.Margin = new Padding(0, 0, 0, 3);
        input.AccessibleName = caption.Replace("&", "");
        input.Margin = Padding.Empty;
        input.AutoSize = true;
        if (input is TextBox edit)
        {
            // Keep the native edit (including its caret, IME, selection and password
            // support). The surrounding panel provides the inset and focus outline.
            edit.BorderStyle = BorderStyle.None;
            edit.Dock = DockStyle.Top;
            var frame = new EditFrame();
            frame.Controls.Add(edit);
            input = frame;
        }
        input.Dock = DockStyle.Top;
        input.Margin = new Padding(0, 0, 0, 6);
        field.Controls.Add(label);
        field.Controls.Add(input);
        return field;
    }

    public static void Button(Button button, string text, int width = 112)
    {
        button.Text = text;
        button.AutoSize = true;
        button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        button.MinimumSize = new Size(width, 32);
        button.Padding = new Padding(10, 1, 10, 1);
        button.Margin = Padding.Empty;
        button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        button.FlatStyle = button is ActionButton ? FlatStyle.Flat : FlatStyle.System;
    }

    public static void FitToScreen(Form form)
    {
        var area = Screen.FromControl(form).WorkingArea;
        form.MinimumSize = new Size(Math.Min(form.MinimumSize.Width, area.Width),
            Math.Min(form.MinimumSize.Height, area.Height));
        form.Size = new Size(Math.Min(form.Width, area.Width), Math.Min(form.Height, area.Height));
        form.Location = new Point(area.Left + (area.Width - form.Width) / 2,
            area.Top + (area.Height - form.Height) / 2);
    }
}
