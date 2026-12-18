using System.Drawing;
using System.Windows.Forms;

namespace ChatLogger.Helpers
{
    // Asks for a password when it is needed. It is used once and never saved.
    public static class PasswordPrompt
    {
        public static string Ask(IWin32Window owner, string username)
        {
            var form = new Form
            {
                Text = "ChatLogger",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(340, 130),
                BackColor = Color.FromArgb(34, 34, 34),
                ForeColor = Color.White,
            };

            var label = new Label
            {
                Text = "Password for " + username + " (used once, not saved):",
                Location = new Point(16, 14),
                Size = new Size(308, 20),
            };
            var box = new TextBox
            {
                UseSystemPasswordChar = true,
                Location = new Point(16, 40),
                Size = new Size(308, 23),
            };
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(168, 86), Size = new Size(75, 28), ForeColor = Color.Black };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(249, 86), Size = new Size(75, 28), ForeColor = Color.Black };

            form.Controls.AddRange(new Control[] { label, box, ok, cancel });
            form.AcceptButton = ok;
            form.CancelButton = cancel;

            string result = null;
            if (form.ShowDialog(owner) == DialogResult.OK && box.Text.Length > 0) result = box.Text;
            form.Dispose();
            return result;
        }
    }
}
