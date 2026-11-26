using System;
using System.Drawing;
using System.Windows.Forms;

namespace UAD.UI.Forms
{
    internal sealed class AutoClosingMessageBox : Form
    {
        private const int RelaySeconds = 5;
        private readonly Label countdown = new Label();
        private readonly Timer relayTimer = new Timer { Interval = 1000 };
        private int remainingSeconds = RelaySeconds;

        private AutoClosingMessageBox(string message, string caption, MessageBoxIcon icon)
        {
            Text = caption;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Font = SystemFonts.MessageBoxFont;

            var layout = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 3,
                Padding = new Padding(16),
                Dock = DockStyle.Fill
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var image = new PictureBox
            {
                Image = GetIcon(icon).ToBitmap(),
                SizeMode = PictureBoxSizeMode.CenterImage,
                Size = new Size(36, 36),
                Margin = new Padding(0, 0, 12, 0)
            };
            layout.Controls.Add(image, 0, 0);
            var body = new Label
            {
                Text = message,
                AutoSize = true,
                MaximumSize = new Size(440, 0),
                Margin = new Padding(0, 4, 0, 10)
            };
            layout.Controls.Add(body, 1, 0);
            layout.SetColumnSpan(body, 1);

            countdown.Text = "Closing in 5 seconds…";
            countdown.AutoSize = true;
            countdown.ForeColor = SystemColors.GrayText;
            countdown.Anchor = AnchorStyles.Left;
            layout.Controls.Add(countdown, 1, 1);

            var close = new Button
            {
                Text = "OK",
                DialogResult = DialogResult.OK,
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                Margin = new Padding(0, 12, 0, 0)
            };
            layout.Controls.Add(close, 1, 2);
            Controls.Add(layout);
            AcceptButton = close;
            CancelButton = close;
            relayTimer.Tick += OnRelayTick;
            Shown += (sender, args) => relayTimer.Start();
            FormClosed += (sender, args) => relayTimer.Stop();
        }

        public static void Show(IWin32Window owner, string message, string caption, MessageBoxIcon icon)
        {
            using (var dialog = new AutoClosingMessageBox(message, caption, icon))
                dialog.ShowDialog(owner);
        }

        private void OnRelayTick(object sender, EventArgs e)
        {
            remainingSeconds--;
            if (remainingSeconds <= 0)
            {
                Close();
                return;
            }
            countdown.Text = "Closing in " + remainingSeconds + " second" +
                (remainingSeconds == 1 ? string.Empty : "s") + "…";
        }

        private static Icon GetIcon(MessageBoxIcon icon)
        {
            if (icon == MessageBoxIcon.Error || icon == MessageBoxIcon.Hand || icon == MessageBoxIcon.Stop)
                return SystemIcons.Error;
            if (icon == MessageBoxIcon.Warning || icon == MessageBoxIcon.Exclamation)
                return SystemIcons.Warning;
            if (icon == MessageBoxIcon.Question) return SystemIcons.Question;
            return SystemIcons.Information;
        }
    }
}
