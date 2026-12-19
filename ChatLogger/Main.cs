using ChatLogger.UserSettings;
using Newtonsoft.Json;
using System;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.IO;
using Gameloop.Vdf;
using Gameloop.Vdf.Linq;
using ChatLogger.Helpers;
using ChatLogger.User2Json;
using System.Threading;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using Newtonsoft.Json.Linq;
using System.Media;
using MetroFramework;
using Win32Interop.Methods;
using MetroFramework.Controls;
using Microsoft.Win32;
using System.Timers;
using MetroFramework.Forms;

using SteamKit2;

namespace ChatLogger
{
    public partial class Main : MetroFramework.Forms.MetroForm
    {
        public static Random rnd = new Random();
        public static string usernameJSON;
        public static string passwordJSON;
        public static string SelectedUser = "";
        private static List<SteamLoginUsers> _users;

        private HandleLogin handleLogin = new HandleLogin();
        private bool replacingHandleLogin;


        private static bool TryParseVersion(string text, out System.Version version)
        {
            // Accepts "1.0.5", "v1.0.5" and "1.0.3a" (the letter is ignored)
            version = null;
            var m = Regex.Match(text ?? "", @"\d+(\.\d+){1,3}");
            return m.Success && System.Version.TryParse(m.Value, out version);
        }

        private async Task UpdateChecker()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var client = new HttpClient())
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("ChatLogger");
                    string api = "https://api.github.com/repos/sp0ok3r/ChatLogger/";

                    string latestTag = null, notes = "", pageUrl = null;
                    System.Version latest = null;

                    // 1) Latest published release
                    var response = await client.GetAsync(api + "releases/latest");
                    if (response.IsSuccessStatusCode)
                    {
                        var release = JObject.Parse(await response.Content.ReadAsStringAsync());
                        latestTag = (string)release["tag_name"];
                        notes = (string)release["body"] ?? "";
                        pageUrl = (string)release["html_url"];
                        TryParseVersion(latestTag, out latest);
                    }
                    else
                    {
                        // 2) No published release (404): use the highest tag instead
                        var tags = JArray.Parse(await client.GetStringAsync(api + "tags"));
                        foreach (var tag in tags)
                        {
                            string name = (string)tag["name"];
                            if (TryParseVersion(name, out var v) && (latest == null || v > latest))
                            {
                                latest = v;
                                latestTag = name;
                            }
                        }
                        if (latestTag != null) pageUrl = "https://github.com/sp0ok3r/ChatLogger/releases/tag/" + Uri.EscapeDataString(latestTag);
                    }

                    // Remember the check only after it worked, so a failure is retried next start
                    var settings = SettingsStore.Load();
                    settings.LastTimeCheckedUpdate = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                    SettingsStore.Save(settings);

                    if (latest != null && latest > System.Version.Parse(Program.Version))
                    {
                        Invoke(new Action(() =>
                        {
                            new Update(latestTag, notes, pageUrl).Show();
                        }));
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Update check failed: " + ex.Message);
            }
        }

        private bool loadingImages;
        private bool profileImagesReloadRequested;
        private bool avatarLoadedFromSteam;
        private ulong avatarLoadedFor;

        private static readonly HttpClient ImageHttp = new HttpClient();

        // Loads the avatar and flag of the account that is logged in now.
        // If it fails (Steam hasn't sent our avatar yet, no internet...), avatarLoadedFor is reset
        // so the next refresh tries again.
        private async Task LoadProfileImages()
        {
            if (loadingImages)
            {
                profileImagesReloadRequested = true;
                return;
            }

            loadingImages = true;
            try
            {
                while (true)
                {
                    ulong id = HandleLogin.CurrentSteamID;
                    if (id == 0) break;

                    try
                    {
                        string url = await Task.Run(() => HandleLogin.GetAvatarLink(id));
                        if (string.IsNullOrEmpty(url) || !url.StartsWith("http")) throw new InvalidOperationException("no avatar link yet");

                        byte[] data = await ImageHttp.GetByteArrayAsync(url);
                        using (var ms = new MemoryStream(data))
                        {
                            Image avatar = new Bitmap(Image.FromStream(ms));
                            if (id == HandleLogin.CurrentSteamID) picBox_SteamAvatar.Image = avatar;
                        }

                        string country = HandleLogin.UserCountry;
                        if (!string.IsNullOrEmpty(country))
                        {
                            byte[] flag = await ImageHttp.GetByteArrayAsync("https://flagcdn.com/w20/" + country.ToLower() + ".png");
                            using (var ms = new MemoryStream(flag))
                            {
                                Image flagImage = new Bitmap(Image.FromStream(ms));
                                if (id == HandleLogin.CurrentSteamID) btnLabel_PersonaAndFlag.Image = flagImage;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Could not load profile images (will retry): " + ex.Message);
                        if (id == HandleLogin.CurrentSteamID) avatarLoadedFor = 0; // retry on the next refresh
                    }

                    if (id == HandleLogin.CurrentSteamID) break; // otherwise the account changed meanwhile: load again
                }
            }
            finally
            {
                loadingImages = false;
                if (profileImagesReloadRequested)
                {
                    profileImagesReloadRequested = false;
                    _ = LoadProfileImages();
                }
            }
        }

        public void OnPowerChange(object s, PowerModeChangedEventArgs e)
        {
            switch (e.Mode)
            {
                case PowerModes.Resume:
                    handleLogin.OnResume();
                    break;
                case PowerModes.Suspend:
                    break;
            }
        }


        public Main()
        {
            InitializeComponent();

            SystemEvents.PowerModeChanged += OnPowerChange;
            lbl_infoversion.Text = Program.Version;
            ChatLoggerTabControl.SelectedTab = metroTab_AddAcc;
            this.components.SetStyle(this);
            Region = Region.FromHrgn(Gdi32.CreateRoundRectRgn(0, 0, Width, Height, 5, 5));

            IntPtr ptrLogout = Gdi32.CreateRoundRectRgn(1, 1, btn_logout.Width, btn_logout.Height, 5, 5);
            btn_logout.Region = Region.FromHrgn(ptrLogout);
            Gdi32.DeleteObject(ptrLogout);
            foreach (Control tab in ChatLoggerTabControl.Controls)
            {
                TabPage tabPage = (TabPage)tab;
                foreach (Control control in tabPage.Controls.OfType<MetroButton>())
                {
                    IntPtr ptr = Gdi32.CreateRoundRectRgn(1, 1, control.Width, control.Height, 5, 5);
                    control.Region = Region.FromHrgn(ptr);
                    Gdi32.DeleteObject(ptr);
                }
            }


            lbl_connecting.Visible = false;
            lbl_currentUsername.Visible = false;
            btnLabel_PersonaAndFlag.Visible = false;
            btn_logout.Visible = false;
            panel_steamStates.Visible = false;
            picBox_SteamAvatar.Visible = false;

        }

        // Run something on the UI thread (events from HandleLogin come from background threads)
        private void RunOnUi(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // the window is closing
            }
        }

        // Asks for the password when there is no saved login and none was stored
        private async Task LoginAsync(string username, string password)
        {
            if (string.IsNullOrEmpty(username) || replacingHandleLogin) return;

            if (!TokenStore.Exists(username) && string.IsNullOrEmpty(password))
            {
                password = PasswordPrompt.Ask(this, username);
                if (password == null) return; // cancelled
            }

            await handleLogin.StartLogin(username, password);
        }

        private void SubscribeHandleLogin(HandleLogin login)
        {
            login.StateChanged += (s, args) => RunOnUi(() => RefreshState(null, null));
            login.MessageLogged += (text, sent) => RunOnUi(() => OnMessageLogged(text, sent));
        }

        private void Main_Shown(object sender, EventArgs e)
        {
            if (AccountStore.RecoveredBackup != null || SettingsStore.RecoveredBackup != null)
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error",
                    "A data file was unreadable and has been reset. The old file was kept next to it (.corrupt-...).");
            }

            // The window updates when HandleLogin raises an event; this slow timer further down is only a safety net.
            SubscribeHandleLogin(handleLogin);

            var Settingslist = SettingsStore.Load();

            // Check for updates at most once a day (also on first run)
            bool due = !DateTime.TryParse(Settingslist.LastTimeCheckedUpdate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime last)
                       || (DateTime.Now - last).TotalHours >= 24;
            if (due)
            {
                _ = UpdateChecker();
            }

            if (Settingslist.startupAcc != 0)
            {
                var list = AccountStore.Load();

                btn_login2selected.Enabled = false;
                foreach (var a in list.Accounts)
                {
                    if (a.SteamID == Settingslist.startupAcc)
                    {
                        usernameJSON = a.username;
                        passwordJSON = a.password;
                    }
                }

                _ = LoginAsync(usernameJSON, passwordJSON);
            }

            System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
            uiTimer.Tick += new EventHandler(RefreshState);
            uiTimer.Interval = 10000;
            uiTimer.Start();
            RefreshState(null, null); // show the right state right away

            combox_Colors.SelectedIndex = Settingslist.startupColor;
            //
            if (Settingslist.Separator.Length > 0)
            {
                txtBox_saveSeparator.Text = Settingslist.Separator;
            }

            txtBox_logDir.Text = Settingslist.PathLogs; // never empty: SettingsStore falls back to the default folder

            //Settings LOAD to Main Form
            toggle_startWindows.Checked = Settingslist.startup;
            combox_historysettings.SelectedIndex = Settingslist.HistorySettings;

            if (Settingslist.hideInTaskBar)
            {
                toggle_hideInTask.Checked = true;
                this.ShowInTaskbar = false;
            }
            else
            {
                this.ShowInTaskbar = true;
                toggle_hideInTask.Checked = false;
            }


            if (Settingslist.startMinimized)
            {
                chck_Minimized.Checked = true;
                this.WindowState = FormWindowState.Minimized;
            }
            else
            {
                chck_Minimized.Checked = false;
                this.WindowState = FormWindowState.Normal;
            }

            if (Settingslist.playsound)
            {
                toggle_playSound.Checked = true;
                Stream str = Properties.Resources.ChatLogger_Success;
                SoundPlayer snd = new SoundPlayer(str);
                snd.Play();
            }
            else
            {
                toggle_playSound.Checked = false;
            }
        }

        public void RefreshAccountList()
        {
            int i = 0;
            AccountsList_Grid.Rows.Clear();
            var list = AccountStore.Load().Accounts;
            foreach (var a in list.OrderByDescending(x => x.LastLoginTime))
            {
                bool LoginK = true;
                if (string.IsNullOrEmpty(a.LoginKey) || a.LoginKey == "0")
                {
                    LoginK = false;
                }

                string[] row = { a.username, (a.SteamID).ToString(), (LoginK).ToString() };
                AccountsList_Grid.Rows.Add(row);

                if (TokenStore.Exists(a.username))
                {
                    AccountsList_Grid.Rows[i].Cells[0].Style.ForeColor = Color.White;
                }

                if (!string.IsNullOrEmpty(a.password))
                {
                    AccountsList_Grid.Rows[i].Cells[0].Style.ForeColor = Color.White;
                }
                i++;
            }
            Acc_ScrollBar.Maximum = AccountsList_Grid.Rows.Count;
            AccountsList_Grid.ClearSelection();
        }

        public static void LoginusersVDF_ToFile()
        {
            _users = GetLoginUsers().ToList();

            if (_users.Count == 0)
            {
                throw new IOException(@"Cannot find saved users!");
            }

            var list = AccountStore.Load();
            bool changed = false;
            foreach (var user in _users)
            {
                if (list.Accounts.Any(a => a.username == user.AccountName))
                {
                    continue;
                }

                list.Accounts.Add(new UserAccounts
                {
                    LastLoginTime = user.LastLoginTime.ToString(),
                    LoginState = 1,
                    username = user.AccountName,
                    password = "",
                    SteamID = user.SteamId64,
                    LoginKey = "0"
                });
                changed = true;
            }

            if (changed) AccountStore.Save(list);
        }


        public static IEnumerable<User2Json.SteamLoginUsers> GetLoginUsers()
        {
            if (SteamPath.SteamLocation == null)
            {
                SteamPath.Init();
            }

            if (string.IsNullOrEmpty(SteamPath.SteamLocation))
            {
                throw new IOException("Steam installation not found");
            }

            dynamic volvo = VdfConvert.Deserialize(File.ReadAllText(SteamPath.SteamLocation + @"\config\loginusers.vdf"));
            VToken v2 = volvo.Value;
            return v2.Children().Select(child => new SteamLoginUsers((VProperty)child)).OrderByDescending(user => user.LastLoginTime).ToList();
        }


        private void Main_Load(object sender, EventArgs e)
        {
            try // Saved some gamers
            {
                LoginusersVDF_ToFile();
            }
            catch (Exception x)
            {
                AppLog.Warn("Could not import the Steam accounts (starting anyway): " + x.Message);
            }

            Directory.CreateDirectory(Program.SentryFolder);
            Directory.CreateDirectory(Program.ChatLogsFolder);
            RefreshAccountList();
        }
        private void HandleFormAddAccClosed(Object sender, FormClosedEventArgs e)
        {
            RefreshAccountList();
            btn_addAcc.Enabled = true;
        }
        private void HandleFormEditAccClosed(Object sender, FormClosedEventArgs e)
        {
            RefreshAccountList();
            btn_editAcc.Enabled = true;
        }
        private void btn_addAcc_Click(object sender, EventArgs e)
        {
            btn_addAcc.Enabled = false;
            Form AddAcc = new AddAcc();
            AddAcc.FormClosed += HandleFormAddAccClosed;
            AddAcc.Show();
        }

        private void AccountsList_Grid_CellClick(object sender, DataGridViewCellEventArgs e)
        {
            if (AccountsList_Grid.SelectedRows.Count > 0)
            {
                SelectedUser = AccountsList_Grid.SelectedRows[0].Cells[0].Value.ToString();
            }
        }

        private void btn_editAcc_Click(object sender, EventArgs e)
        {
            if (AccountsList_Grid.SelectedRows.Count > 0)
            {
                SelectedUser = AccountsList_Grid.SelectedRows[0].Cells[0].Value.ToString();
                btn_editAcc.Enabled = false;
                Form EditAcc = new EditAcc();
                EditAcc.FormClosed += HandleFormEditAccClosed;
                EditAcc.Show();
            }
            else
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Please select an account!");
            }
        }


        public async void btn_login2selected_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(SelectedUser))
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Info", "Please select an account!");
                return;
            }

            var account = AccountStore.Load().Accounts.Find(a => a.username == SelectedUser);
            if (account == null) return;

            btn_login2selected.Enabled = false;
            usernameJSON = account.username;
            passwordJSON = account.password;

            try
            {
                await LoginAsync(account.username, account.password);
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Login button");
            }

            RefreshState(null, null); // enables the button again if nothing is going on (e.g. the password prompt was cancelled)
        }

        private void Acc_ScrollBar_Scroll(object sender, ScrollEventArgs e)
        {
            if (e.NewValue >= AccountsList_Grid.Rows.Count)
            {
                return;
            }
            AccountsList_Grid.FirstDisplayedScrollingRowIndex = e.NewValue;
        }

        private void metroLink_spk_Click(object sender, EventArgs e)
        {
            Process.Start("http://steamcommunity.com/profiles/76561198041931474");
        }

        private void metroLink_spkMusic_Click(object sender, EventArgs e)
        {
            //Process.Start("");
        }

        private void RefreshState(object sender, EventArgs e)
        {
            try
            {
                if (HandleLogin.IsLoggedIn)
                {
                    btn_login2selected.Enabled = false;

                    // first time after logging in, with the history turned on
                    if (!historyPrimed && combox_historysettings.SelectedIndex != 0)
                    {
                        historyPrimed = true;

                        richtxtbox_HistoryLogs.Clear();
                        richtxtbox_HistoryLogs.Text = "Waiting for new messages...";
                        richtxtbox_HistoryLogs.ForeColor = SystemColors.GrayText;
                    }



                    lbl_connecting.Visible = true;
                    lbl_currentUsername.Visible = true;
                    btnLabel_PersonaAndFlag.Visible = true;
                    btn_logout.Visible = true;
                    panel_steamStates.Visible = true;
                    picBox_SteamAvatar.Visible = true;

                    // Reload when a different account logs in, so the old avatar/flag never stays on top
                    if (avatarLoadedFor != HandleLogin.CurrentSteamID)
                    {
                        avatarLoadedFor = HandleLogin.CurrentSteamID;
                        avatarLoadedFromSteam = false;
                        picBox_SteamAvatar.ImageLocation = null;
                        picBox_SteamAvatar.Image = null;
                        btnLabel_PersonaAndFlag.Image = null;
                        _ = LoadProfileImages();
                    }
                    else if (HandleLogin.HasOwnAvatar && !avatarLoadedFromSteam)
                    {
                        avatarLoadedFromSteam = true;
                        picBox_SteamAvatar.ImageLocation = null;
                        picBox_SteamAvatar.Image = null;
                        _ = LoadProfileImages();
                    }

                    btnLabel_PersonaAndFlag.Invoke(new Action(() => btnLabel_PersonaAndFlag.Text = " " + HandleLogin.UserPersonaName));

                    panel_steamStates.BackColor = Color.LightSkyBlue;
                    lbl_currentUsername.Invoke(new Action(() => lbl_currentUsername.Text = HandleLogin.CurrentUsername));

                    progressRecord.Visible = true;
                    lbl_recording.Visible = true;
                    lbl_recording.Text = "Recording...";

                }
                else if (HandleLogin.IsReconnecting)
                {
                    // Connection lost: keep the avatar, name and history, just show the state
                    btn_login2selected.Enabled = false;
                    panel_steamStates.BackColor = Color.Orange;
                    progressRecord.Visible = false;
                    lbl_recording.Visible = true;
                    lbl_recording.Text = "Reconnecting...";
                }
                else
                {
                    historyPrimed = false;

                    avatarLoadedFor = 0;
                    avatarLoadedFromSteam = false;
                    picBox_SteamAvatar.ImageLocation = null;
                    picBox_SteamAvatar.Image = null;
                    btnLabel_PersonaAndFlag.Image = null;

                    richtxtbox_HistoryLogs.Clear();
                    richtxtbox_HistoryLogs.Text = "Waiting for loggin...";
                    richtxtbox_HistoryLogs.ForeColor = SystemColors.GrayText;

                    lbl_recording.Visible = false;
                    progressRecord.Visible = false;

                    lbl_connecting.Visible = false;
                    lbl_currentUsername.Visible = false;
                    btnLabel_PersonaAndFlag.Visible = false;
                    btn_logout.Visible = false;
                    panel_steamStates.Visible = false;
                    picBox_SteamAvatar.Visible = false;


                    btn_login2selected.Enabled = !HandleLogin.IsConnecting;
                    btnLabel_PersonaAndFlag.Invoke(new Action(() => btnLabel_PersonaAndFlag.Text = "None"));


                    panel_steamStates.BackColor = Color.Gray;
                    picBox_SteamAvatar.BackColor = Color.FromArgb(255, 25, 25, 25);
                    lbl_currentUsername.Invoke(new Action(() => lbl_currentUsername.Text = "None"));
                }
            }
            catch (Exception ewe)
            {
                AppLog.Error(ewe, "RefreshState");
            }
        }

        public void AppendText(RichTextBox box, string text, bool AddNewLine = false) //Thanks Nathan Baulch
        {

            string firstLine = box.Lines.Length > 0 ? box.Lines[0] : "";
            if (firstLine == "Waiting for new messages..." || firstLine == "Waiting for loggin...")
            {
                box.Clear();
            }

            box.SelectionStart = 0;
            box.SelectionLength = 0;

            if (AddNewLine)
            {
                text += Environment.NewLine;
            }

            box.Select(0, 0);


            box.SelectionColor = Color.FromArgb(rnd.Next(20, 255), rnd.Next(20, 255), rnd.Next(20, 255));
            // box.AppendText(text);
            box.SelectedText = text;
            box.SelectionColor = box.ForeColor;
        }

        private bool historyPrimed;

        // Called on the UI thread every time a chat message has been saved
        private void OnMessageLogged(string text, bool sent)
        {
            try
            {
                // 0 = off, 1 = only my messages, 2 = only the other person's, 3 = both
                int mode = combox_historysettings.SelectedIndex;
                bool show = mode == 3 || (mode == 1 && sent) || (mode == 2 && !sent);
                if (!show) return;

                AppendText(richtxtbox_HistoryLogs, text, true);
                scrollbar_history.Maximum = Math.Max(1, richtxtbox_HistoryLogs.Lines.Length);
            }
            catch (Exception err)
            {
                AppLog.Error(err, "OnMessageLogged");
            }
        }

        private void metrolink_historySettings_Click(object sender, EventArgs e)
        {
            ChatLoggerTabControl.SelectedIndex = 3;
        }

        public async void btn_logout_Click(object sender, EventArgs e)
        {
            // Also works while it is reconnecting: that cancels the reconnecting
            if ((HandleLogin.IsLoggedIn || HandleLogin.IsReconnecting || HandleLogin.IsConnecting)
                && !replacingHandleLogin)
            {
                replacingHandleLogin = true;
                btn_login2selected.Enabled = false;

                richtxtbox_HistoryLogs.Clear();
                richtxtbox_HistoryLogs.Text = "Waiting for loggin...";
                richtxtbox_HistoryLogs.ForeColor = SystemColors.GrayText;

                try
                {
                    await handleLogin.StopAfterLogoutAsync();
                    if (IsDisposed) return;

                    handleLogin = new HandleLogin();
                    SubscribeHandleLogin(handleLogin);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "Replacing Steam client after logout");
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Could not reset the Steam connection: " + ex.Message);
                }
                finally
                {
                    replacingHandleLogin = false;
                    if (!IsDisposed) RefreshState(null, null);
                }
            }
            else
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Not logged!");
            }
        }

        private void toggle_startWindows_CheckedChanged(object sender, EventArgs e)
        {
            var Settingslist = SettingsStore.Load();

            if (toggle_startWindows.Checked)
            {
                Settingslist.startup = true;

                Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
                key.SetValue("ChatLogger", Program.ExecutablePath + @"\ChatLogger.exe");
            }
            else
            {
                Settingslist.startup = false;

                Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
                key.DeleteValue("ChatLogger", false);
            }
            SettingsStore.Save(Settingslist);
        }

        private void chck_Minimized_CheckedChanged(object sender, EventArgs e)
        {
            var Settingslist = SettingsStore.Load();

            if (chck_Minimized.Checked)
            {
                Settingslist.startMinimized = true;
            }
            else
            {
                Settingslist.startMinimized = false;
            }
            SettingsStore.Save(Settingslist);
        }

        private void toggle_playSound_CheckedChanged(object sender, EventArgs e)
        {
            var Settingslist = SettingsStore.Load();
            if (toggle_playSound.Checked)
            {
                Settingslist.playsound = true;
            }
            else
            {
                Settingslist.playsound = false;
            }
            SettingsStore.Save(Settingslist);
        }

        private void btn_separationSave_Click(object sender, EventArgs e)
        {
            if (!String.IsNullOrEmpty(txtBox_saveSeparator.Text))
            {
                var Settingslist = SettingsStore.Load();

                Settingslist.Separator = txtBox_saveSeparator.Text;

                SettingsStore.Save(Settingslist);
            }
            else
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Please write something :/");
            }
        }

        private void metroLink_ChatLogsPath_Click(object sender, EventArgs e)
        {
            if (HandleLogin.IsLoggedIn == true)
            {
                var Settingslist = SettingsStore.Load();
                string file = Settingslist.PathLogs + @"\" + HandleLogin.steamID;
                if (Directory.Exists(file))
                {
                    Process.Start(file);
                }
                else
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Info", "No messages recorded.");
                }
            }
            else
            {
                Process.Start(Program.ChatLogsFolder);
            }
        }

        private void combox_Colors_SelectedIndexChanged(object sender, EventArgs e)
        {
            var Settingslist = SettingsStore.Load();

            Settingslist.startupColor = combox_Colors.SelectedIndex;

            SettingsStore.Save(Settingslist);

            this.components.SetStyle(this);
            this.Refresh();
        }

        private void btn_setpathLogs_Click(object sender, EventArgs e)
        {
            using (var fbd = new FolderBrowserDialog())
            {
                DialogResult result = fbd.ShowDialog();

                if (result == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
                {
                    var Settingslist = SettingsStore.Load();

                    Settingslist.PathLogs = fbd.SelectedPath;
                    txtBox_logDir.Text = fbd.SelectedPath;
                    SettingsStore.Save(Settingslist);
                }
            }
        }

        private void link_usedefaultPath_Click(object sender, EventArgs e)
        {
            var Settingslist = SettingsStore.Load();
            Settingslist.PathLogs = Program.ChatLogsFolder;
            txtBox_logDir.Text = Program.ChatLogsFolder;
            SettingsStore.Save(Settingslist);
        }

        private void Main_FormClosed(object sender, FormClosedEventArgs e)
        {
            if (HandleLogin.IsLoggedIn == true)
            {
                handleLogin.Logout();
            }

            notifyIcon_ChatLogger.Icon = null;
            Environment.Exit(1);
        }

        private void pictureBox1_Click(object sender, EventArgs e)
        {
            Process.Start("https://github.com/sp0ok3r/ChatLogger");
        }

        private void lbl_infoversion_Click(object sender, EventArgs e)
        {
            Process.Start("https://github.com/sp0ok3r/ChatLogger");
        }

        private void toggle_hideInTask_CheckedChanged(object sender, EventArgs e)
        {
            var Settingslist = SettingsStore.Load();
            if (toggle_hideInTask.Checked)
            {
                Settingslist.hideInTaskBar = true;
                this.ShowInTaskbar = false;
            }
            else
            {
                Settingslist.hideInTaskBar = false;
                this.ShowInTaskbar = true;
            }
            SettingsStore.Save(Settingslist);
        }

        private void Main_Resize(object sender, EventArgs e)
        {
            if (FormWindowState.Minimized == WindowState && !this.ShowInTaskbar) // 254iq
            {
                Hide();
            }
        }

        private void notifyIcon_ChatLogger_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            this.Activate();
            this.Show();
            this.WindowState = FormWindowState.Normal;
        }

        private void link_github_Click(object sender, EventArgs e)
        {
            Process.Start("https://github.com/sp0ok3r/ChatLogger");
        }

        private void link_reportBugFeature_Click(object sender, EventArgs e)
        {
            Process.Start("https://github.com/sp0ok3r/ChatLogger/issues");
        }

        private void picBox_SteamAvatar_Click(object sender, EventArgs e)
        {
            Process.Start("http://steamcommunity.com/profiles/" + HandleLogin.CurrentSteamID);
        }

        private void combox_historysettings_SelectedIndexChanged(object sender, EventArgs e)
        {

            var Settingslist = SettingsStore.Load();
            Settingslist.HistorySettings = combox_historysettings.SelectedIndex;
            SettingsStore.Save(Settingslist);

        }

        private void richtxtbox_HistoryLogs_LinkClicked(object sender, LinkClickedEventArgs e)
        {
            Process.Start(e.LinkText);
        }

        private void metroScrollBar1_Scroll(object sender, ScrollEventArgs e)
        {
            if (e.NewValue >= richtxtbox_HistoryLogs.Lines.Count())
            {
                return;
            }

            richtxtbox_HistoryLogs.SelectionStart = richtxtbox_HistoryLogs.Find(richtxtbox_HistoryLogs.Lines[e.NewValue]);
            richtxtbox_HistoryLogs.ScrollToCaret();
        }

        private void metroButton1_Click(object sender, EventArgs e)
        {

        }

        private void btn_openChatsView_Click(object sender, EventArgs e)
        {
            Form EditAcc = new ViewChats.ChatsVisualizer();
            // EditAcc.FormClosed += HandleFormEditAccClosed;
            EditAcc.Show();
        }

        private void editAccToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (AccountsList_Grid.SelectedRows.Count > 0)
            {
                SelectedUser = AccountsList_Grid.SelectedRows[0].Cells[0].Value.ToString();
                btn_editAcc.Enabled = false;
                Form EditAcc = new EditAcc();
                EditAcc.FormClosed += HandleFormEditAccClosed;
                EditAcc.Show();
            }
            else
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Please select an account!");
            }
        }

        private void AddAccToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Form AddAcc = new AddAcc();
            AddAcc.FormClosed += HandleFormAddAccClosed;
            AddAcc.Show();

        }
    }
}