using ChatLogger.User2Json;
using ChatLogger.UserSettings;
using Newtonsoft.Json;
using System;
using System.Windows.Forms;
using System.IO;
using System.Diagnostics;
using ChatLogger.Helpers;
using Win32Interop.Methods;
using System.Drawing;
using System.Linq;

namespace ChatLogger
{
    public partial class EditAcc : MetroFramework.Forms.MetroForm
    {
        public EditAcc()
        {
            InitializeComponent();
            this.components.SetStyle(this);

            this.Activate();
            this.FormBorderStyle = FormBorderStyle.None;
            Region = Region.FromHrgn(Gdi32.CreateRoundRectRgn(0, 0, Width, Height, 5, 5));

            foreach (var button in this.Controls.OfType<MetroFramework.Controls.MetroButton>())
            {
                IntPtr ptr = Gdi32.CreateRoundRectRgn(1, 1, button.Width, button.Height, 5, 5);
                button.Region = Region.FromHrgn(ptr);
                Gdi32.DeleteObject(ptr);
            }

        }

        private void EditAcc_Load(object sender, EventArgs e)
        {
            EditSelected(Main.SelectedUser);
        }
        private ulong selectedSteamID = 0;
        public void EditSelected(string user)
        {
            var list = AccountStore.Load();
            foreach (var a in list.Accounts)
            {
                if (a.username == user)
                {
                    combox_defaultState.SelectedIndex = a.LoginState;
                    txtBox_user.Text = a.username;
                    txtBox_pw.Text = a.password;
                    selectedSteamID = a.SteamID;
                }
            }

            var Settingslist = SettingsStore.Load();

            if (Settingslist.startupAcc == selectedSteamID && Settingslist.startupAcc.ToString().Length > 0)
            {
                toggle_autoLogin.Enabled = true;
                toggle_autoLogin.Checked = true;
            }
            if (Settingslist.startupAcc != 0 && Settingslist.startupAcc != selectedSteamID)
            {
                toggle_autoLogin.Enabled = false;
            }
            if (selectedSteamID == 0)
            {
                toggle_autoLogin.Enabled = false;
                toggle_autoLogin.Checked = false;
            }
        }

        private void BTN_SUBMIT_Click(object sender, EventArgs e)
        {
            AccountStore.Update(list =>
            {
                foreach (var a in list.Accounts)
                {
                    if (a.username == txtBox_user.Text)
                    {
                        a.LoginState = combox_defaultState.SelectedIndex;
                        a.password = txtBox_pw.Text;
                    }
                }
            });

            SettingsStore.Update(settings =>
            {
                settings.startupAcc = toggle_autoLogin.Checked ? selectedSteamID : 0;
            });

            Close();
        }

        private void MetroLink_AccountsJSONPath_Click(object sender, EventArgs e)
        {
            Extensions.OpenInEditor(Program.AccountsJsonFile);
        }

        private void btn_delete_Click(object sender, EventArgs e)
        {
            string user = Main.SelectedUser;
            ulong deletedSteamID = 0;

            AccountStore.Update(list =>
            {
                var account = list.Accounts.Find(x => x.username == user);
                if (account != null) deletedSteamID = account.SteamID;
                list.Accounts.RemoveAll(x => x.username == user);
            });

            // Don't leave the saved login behind, and don't auto-login to an account that no longer exists
            if (TokenStore.Exists(user)) TokenStore.Delete(user);
            if (deletedSteamID != 0)
            {
                SettingsStore.Update(settings =>
                {
                    if (settings.startupAcc == deletedSteamID) settings.startupAcc = 0;
                });
            }

            Close();
        }
    }
}
