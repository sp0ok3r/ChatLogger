
using System;
using System.Windows.Forms;
using ChatLogger.Helpers;
using Win32Interop.Methods;
using System.Drawing;
using System.Linq;

namespace ChatLogger
{
    public partial class SteamGuard : MetroFramework.Forms.MetroForm
    {
        public static string AuthCode;

        public SteamGuard(string EmailorPhone,string user,bool lastcodeError)
        {
            InitializeComponent(); this.Activate();
            AuthCode = "";
            this.components.SetStyle(this);
            this.FormBorderStyle = FormBorderStyle.None;
            Region = Region.FromHrgn(Gdi32.CreateRoundRectRgn(0, 0, Width, Height, 5, 5));

            foreach (var button in this.Controls.OfType<MetroFramework.Controls.MetroButton>())
            {
                IntPtr ptr = Gdi32.CreateRoundRectRgn(1, 1, button.Width, button.Height, 5, 5);
                button.Region = Region.FromHrgn(ptr);
                Gdi32.DeleteObject(ptr);
            }

            if (lastcodeError)
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "The previous two-factor auth code you have provided is incorrect, please try again.");

            }

            lbl_account.Text = user;
            if (EmailorPhone == "Phone") {
                lbl_infoemailorPhone.Text = "Enter your two-factor authentication code";
                lbl_emojiInfo.Text = "📱";
            }
            else
            {
                lbl_infoemailorPhone.Text = "Enter Steam Guard code from your email";
                lbl_emojiInfo.Text = "📧";
                MongoToolTip.SetToolTip(lbl_emojiInfo, EmailorPhone);
            }

        }

        private void SteamGuard_Load(object sender, EventArgs e)
        {
            txtBox_Code.Focus();
        }

        private void btn_submit_Click(object sender, EventArgs e)
        {
            string code = txtBox_Code.Text.Trim();
            if (code.Length == 5)
            {
                AuthCode = code;
                this.Close();
            }
        }

        private void btn_cancel_Click(object sender, EventArgs e)
        {
            //HandleLogin.Logout();
            this.Close();
        }
    }
}
