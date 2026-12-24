namespace NKExplorer.UI;

internal static class TextPrompt
{
    public static string? Show(IWin32Window owner, string title, string initialValue)
    {
        using var dialog = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(440, 106)
        };
        var input = new TextBox { Left = 12, Top = 14, Width = 416, Text = initialValue, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        var confirm = new Button { Text = "확인", DialogResult = DialogResult.OK, Left = 272, Top = 56, Width = 75, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, Left = 353, Top = 56, Width = 75, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        dialog.Controls.AddRange([input, confirm, cancel]);
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog(owner) == DialogResult.OK ? input.Text : null;
    }
}
