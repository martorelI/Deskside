namespace Deckside.App.Ui;

/// <summary>Messages and questions ("No" is the default answer).</summary>
internal static class Dialogs
{
    private static string Name => Deckside.Core.AppInfo.Name;

    public static void Info(IWin32Window? owner, string text, string? title = null) =>
        MessageBox.Show(owner, text, title ?? Name, MessageBoxButtons.OK, MessageBoxIcon.Information);

    public static void Error(IWin32Window? owner, string text, string? title = null) =>
        MessageBox.Show(owner, text, title ?? Name, MessageBoxButtons.OK, MessageBoxIcon.Error);

    public static bool Ask(IWin32Window? owner, string text, string? title = null) =>
        MessageBox.Show(owner, text, title ?? Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    /// <summary>Strong warning: red band, the text in a scrollable box and "Cancel" as the default button.</summary>
    public static bool Warn(IWin32Window? owner, string text, string title)
    {
        using var f = new Form
        {
            AutoScaleDimensions = new SizeF(96F, 96F),
            AutoScaleMode = AutoScaleMode.Dpi,
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(620, 440),
            BackColor = Theme.Surface,
            Font = Theme.Body,
        };
        var band = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Theme.Danger };
        band.Controls.Add(new Label { Text = "⚠  " + title, Dock = DockStyle.Fill, ForeColor = Color.White, Font = Theme.Section, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(18, 0, 0, 0) });
        var box = new TextBox
        {
            Text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal),
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, Dock = DockStyle.Fill, Font = Theme.Body,
        };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = new Padding(20, 16, 20, 8) };
        middle.Controls.Add(box);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), BackColor = Theme.Background };
        var cancel = Make.Secondary(Text.S("Cancel"));
        cancel.DialogResult = DialogResult.Cancel;
        var ok = Make.Danger(Text.S("Continue"));
        ok.DialogResult = DialogResult.OK;
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        f.Controls.Add(middle);
        f.Controls.Add(buttons);
        f.Controls.Add(band);
        f.AcceptButton = cancel;
        f.CancelButton = cancel;
        f.Shown += (_, _) => cancel.Focus();
        return f.ShowDialog(owner) == DialogResult.OK;
    }
}
