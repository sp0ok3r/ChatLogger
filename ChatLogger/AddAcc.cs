using ChatLogger.UserSettings;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.IO;
using ChatLogger.Helpers;
using Win32Interop.Methods;

namespace ChatLogger
{
    public partial class AddAcc : MetroFramework.Forms.MetroForm
    {
        public AddAcc()
        {
            InitializeComponent(); this.Activate();
            txtBox_AccPW.PromptText = "Password (optional)";
            this.components.SetStyle(this);
            this.FormBorderStyle = FormBorderStyle.None;
            Region = System.Drawing.Region.FromHrgn(Gdi32.CreateRoundRectRgn(0, 0, Width, Height, 5, 5));

            IntPtr ptr = Gdi32.CreateRoundRectRgn(1, 1, btn_addAcc.Width, btn_addAcc.Height, 5, 5);
            btn_addAcc.Region = Region.FromHrgn(ptr);
            Gdi32.DeleteObject(ptr);

        }
        private void btn_addAcc_Click(object sender, EventArgs e)
        {
            AddAccJson(txtBox_AccUser.Text, txtBox_AccPW.Text);
        }

        public void AddAccJson(string user, string password)
        {
            user = (user ?? "").Trim();
            if (user.Length == 0)
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Alert", "Please enter a username.");
                return;
            }

            try
            {
                var list = AccountStore.Load();
                if (list.Accounts.Any(a => string.Equals(a.username, user, StringComparison.OrdinalIgnoreCase)))
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Alert", "Duplicate username found!");
                    return;
                }

                list.Accounts.Add(new UserAccounts
                {
                    LoginState = 1,
                    username = user,
                    password = password ?? "", // can stay empty: the password is asked when logging in
                    LoginKey = "0",
                    SteamID = 0
                });

                AccountStore.Save(list);
                Close();
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Could not add the account");
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Could not add the account: " + ex.Message);
            }
        }

        #region link2json
        private void metroLink_AccountsJSONPath_Click(object sender, EventArgs e)
        {
            Extensions.OpenInEditor(Program.AccountsJsonFile);
        }
        #endregion

    }
}
