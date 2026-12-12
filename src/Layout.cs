using System;
using System.Drawing;
using System.Windows.Forms;

// Content determines row heights; the window determines the available width. Spacing
// is on a 4 px grid.
static class UiLayout
{
    // Windows 11's type ramp: body, body strong and subtitle. Shared, so windows
    // opened again don't each make fonts.
    public static readonly Font Body = Typeface(10.5f, false);
    public static readonly Font Strong = Typeface(10.5f, true);
    public static readonly Font Subtitle = Typeface(15, true);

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

    public static TableLayoutPanel Column()
    {
        var table = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            ColumnCount = 1,
            Margin = Padding.Empty,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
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
        label.Margin = new Padding(0, 0, 0, 4);
        input.Dock = DockStyle.Top;
        // Sized as Windows draws it: a combo box is taller than its default size.
        input.AutoSize = true;
        input.Margin = new Padding(0, 0, 0, 8);
        input.AccessibleName = caption.Replace("&", "");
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
        button.Padding = new Padding(12, 4, 12, 4);
        button.Margin = Padding.Empty;
        button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        button.FlatStyle = FlatStyle.System;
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
