using ChatLogger.Helpers;
using ChatLogger.User2Json;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Windows.Forms;
using Win32Interop.Methods;
using System.IO;

namespace ChatLogger
{
    public partial class Update : MetroFramework.Forms.MetroForm
    {
        private static string newVersion;
        private readonly string releaseUrl;

        public Update(string up, string changelog, string pageUrl)
        {
            InitializeComponent();
            newVersion = up;
            releaseUrl = pageUrl ?? "https://github.com/sp0ok3r/ChatLogger/releases";
            txtBox_changelog.Text += changelog;
            lbl_infoversion.Text = up;
            this.components.SetStyle(this);
            this.FormBorderStyle = FormBorderStyle.None;
            Region = System.Drawing.Region.FromHrgn(Gdi32.CreateRoundRectRgn(0, 0, Width, Height, 5, 5));
            
            IntPtr ptr = Gdi32.CreateRoundRectRgn(1, 1, btn_installupdate.Width, btn_installupdate.Height, 5, 5);
            btn_installupdate.Region = Region.FromHrgn(ptr);
            Gdi32.DeleteObject(ptr);
        }
        private void Update_Shown(object sender, EventArgs e)
        {
            this.Activate();
        }
        private void Update_FormClosed(object sender, FormClosedEventArgs e)
        {
            Application.Exit();
        }

        private void btn_installupdate_Click(object sender, EventArgs e)
        {
            Process.Start(Program.ExecutablePath);
            Process.Start(releaseUrl);
        }
    }
}
