using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using ChatLogger.Helpers;
using ChatLogger.User2Json;
using MetroFramework.Forms;
using Newtonsoft.Json;

namespace ChatLogger.ViewChats
{
    // Reads the log files written by ChatLogWriter and shows them as a chat:
    // friends on the left, the selected conversation (with the friend's picture) on the right.
    public partial class ChatsVisualizer : MetroForm
    {
        private class ChatEntry
        {
            public string Path;
            public ulong Id;
            public string Name;
            public bool IsGroup;
            public DateTime LastWrite;
            public override string ToString() { return Name; }
        }

        private class ChatLine
        {
            public string Time, Author, Text;
        }

        private const int MaxMessages = 2000;
        private const int WM_SETREDRAW = 0x000B;

        [DllImport("user32.dll")]
        private static extern int SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        private static readonly HttpClient Http = new HttpClient();
        private static readonly Dictionary<ulong, Image> AvatarCache = new Dictionary<ulong, Image>();
        private static readonly Regex LineRegex = new Regex(@"^\[(?<time>[^\]]+)\] (?<author>.*?): (?<text>.*)$", RegexOptions.Compiled);

        private static readonly Color Back = Color.FromArgb(17, 17, 17);
        private static readonly Color PanelBack = Color.FromArgb(28, 28, 28);
        private static readonly Color Light = Color.FromArgb(220, 220, 220);
        private static readonly Color Grey = Color.FromArgb(138, 138, 138);
        private static readonly Color Blue = Color.FromArgb(93, 178, 255);
        private static readonly Color Green = Color.FromArgb(129, 185, 0);

        private readonly Font fontName = new Font("Segoe UI", 10f, FontStyle.Bold);
        private readonly Font fontSmall = new Font("Segoe UI", 8.5f);
        private readonly Font fontTitle = new Font("Segoe UI", 15f, FontStyle.Bold);

        private readonly HashSet<ulong> loadingAvatars = new HashSet<ulong>();
        private readonly List<string> accountDirs = new List<string>();

        private ListBox chatList;
        private ComboBox cmbAccount;
        private Panel header;
        private PictureBox picAvatar;
        private System.Windows.Forms.Label lblName, lblInfo, lblEmpty;
        private LinkLabel linkOpenFile;
        private RichTextBox chatBox;
        private System.Windows.Forms.Timer refreshTimer;

        private string currentAccountDir;
        private ChatEntry current;
        private long lastLength;
        private DateTime lastWriteUtc;
        private bool updatingList;

        public ChatsVisualizer()
        {
            InitializeComponent();
            BuildLayout();
        }

        #region Layout

        private void BuildLayout()
        {
            if (string.IsNullOrEmpty(Text)) Text = "Chat viewer";
            MinimumSize = new Size(800, 450);
            ClientSize = new Size(1081, 560);

            // Left column
            text_search.Text = "";
            text_search.WaterMark = "Search...";
            text_search.Location = new Point(23, 65);
            text_search.Size = new Size(290, 23);
            text_search.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            text_search.TextChanged += (s, e) => ReloadList();

            cmbAccount = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(23, 94),
                Size = new Size(290, 23),
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                BackColor = PanelBack,
                ForeColor = Light,
                FlatStyle = FlatStyle.Flat,
                Visible = false,
            };
            cmbAccount.SelectedIndexChanged += (s, e) =>
            {
                if (cmbAccount.SelectedIndex >= 0 && cmbAccount.SelectedIndex < accountDirs.Count)
                {
                    currentAccountDir = accountDirs[cmbAccount.SelectedIndex];
                    current = null;
                    ReloadList();
                }
            };

            chatList = new ListBox
            {
                Location = new Point(23, 123),
                Size = new Size(290, ClientSize.Height - 123 - 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = 46,
                BackColor = Back,
                ForeColor = Light,
                IntegralHeight = false,
            };
            typeof(ListBox).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?.SetValue(chatList, true, null);
            chatList.DrawItem += ChatList_DrawItem;
            chatList.SelectedIndexChanged += ChatList_SelectedIndexChanged;

            // Right side: header with the friend's picture
            int rightX = 325;
            int rightW = ClientSize.Width - rightX - 23;

            header = new Panel
            {
                Location = new Point(rightX, 65),
                Size = new Size(rightW, 64),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = PanelBack,
            };
            picAvatar = new PictureBox
            {
                Location = new Point(4, 4),
                Size = new Size(56, 56),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.FromArgb(40, 40, 40),
            };
            lblName = new System.Windows.Forms.Label
            {
                Location = new Point(70, 6),
                Size = new Size(rightW - 200, 30),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = fontTitle,
                ForeColor = Blue,
                AutoEllipsis = true,
                Text = "Select a conversation",
            };
            lblInfo = new System.Windows.Forms.Label
            {
                Location = new Point(72, 38),
                Size = new Size(rightW - 200, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = fontSmall,
                ForeColor = Grey,
                AutoEllipsis = true,
            };
            linkOpenFile = new LinkLabel
            {
                Text = "Open file",
                AutoSize = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                LinkColor = Blue,
                ActiveLinkColor = Light,
                Visible = false,
            };
            linkOpenFile.Location = new Point(header.Width - 70, 24);
            linkOpenFile.LinkClicked += (s, e) =>
            {
                if (current != null && File.Exists(current.Path)) Process.Start(current.Path);
            };
            header.Controls.AddRange(new Control[] { picAvatar, lblName, lblInfo, linkOpenFile });

            chatBox = new RichTextBox
            {
                Location = new Point(rightX, 135),
                Size = new Size(rightW, ClientSize.Height - 135 - 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                ReadOnly = true,
                BackColor = Back,
                ForeColor = Light,
                DetectUrls = true,
                HideSelection = false,
            };
            chatBox.LinkClicked += (s, e) =>
            {
                // Only open web links
                if (e.LinkText.StartsWith("http://") || e.LinkText.StartsWith("https://")) Process.Start(e.LinkText);
            };

            lblEmpty = new System.Windows.Forms.Label
            {
                AutoSize = false,
                Location = chatBox.Location,
                Size = chatBox.Size,
                Anchor = chatBox.Anchor,
                ForeColor = Grey,
                BackColor = Back,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 11f),
                Visible = false,
            };

            Controls.Add(cmbAccount);
            Controls.Add(chatList);
            Controls.Add(header);
            Controls.Add(chatBox);
            Controls.Add(lblEmpty);
            lblEmpty.BringToFront();

            refreshTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            refreshTimer.Tick += RefreshTimer_Tick;
        }

        #endregion

        #region Loading the list

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            LoadAccounts();
            refreshTimer.Start();
            Activated += (s, a) => ReloadList(); // pick up new chats when coming back to the window
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            refreshTimer.Stop();
            base.OnFormClosed(e);
        }

        private string LogsRoot()
        {
            try
            {
                var settings = JsonConvert.DeserializeObject<ChatLoggerSettings>(File.ReadAllText(Program.SettingsJsonFile));
                if (!string.IsNullOrWhiteSpace(settings.PathLogs)) return settings.PathLogs;
            }
            catch (Exception ex)
            {
                Console.WriteLine("ChatView: could not read settings: " + ex.Message);
            }
            return Program.ChatLogsFolder;
        }

        private void LoadAccounts()
        {
            accountDirs.Clear();
            string root = LogsRoot();

            if (Directory.Exists(root))
            {
                accountDirs.AddRange(Directory.GetDirectories(root)
                    .Where(d => Regex.IsMatch(Path.GetFileName(d), @"^\d{17}$"))
                    .OrderByDescending(d => Directory.GetLastWriteTime(d)));
            }

            cmbAccount.Items.Clear();
            foreach (var d in accountDirs) cmbAccount.Items.Add(Path.GetFileName(d));
            cmbAccount.Visible = accountDirs.Count > 1;

            if (accountDirs.Count == 0)
            {
                currentAccountDir = null;
                ShowEmpty("No chat logs found in:\n" + root);
                return;
            }

            // Prefer the account that is logged in right now
            int index = 0;
            if (HandleLogin.IsLoggedIn && !string.IsNullOrEmpty(HandleLogin.steamID))
            {
                int found = accountDirs.FindIndex(d => Path.GetFileName(d) == HandleLogin.steamID);
                if (found >= 0) index = found;
            }

            cmbAccount.SelectedIndex = index; // triggers ReloadList
            if (accountDirs.Count == 1)
            {
                currentAccountDir = accountDirs[0];
                ReloadList();
            }
        }

        private List<ChatEntry> ReadEntries()
        {
            var result = new List<ChatEntry>();
            if (currentAccountDir == null || !Directory.Exists(currentAccountDir)) return result;

            AddEntries(result, currentAccountDir, false);
            AddEntries(result, Path.Combine(currentAccountDir, "Groups"), true);
            return result.OrderByDescending(x => x.LastWrite).ToList();
        }

        private static void AddEntries(List<ChatEntry> list, string folder, bool isGroup)
        {
            if (!Directory.Exists(folder)) return;

            foreach (var file in Directory.GetFiles(folder, "*.txt"))
            {
                var m = Regex.Match(Path.GetFileNameWithoutExtension(file), @"^\[(?<id>\d+)\]\s*-?\s*(?<name>.*)$");
                if (!m.Success || !ulong.TryParse(m.Groups["id"].Value, out ulong id)) continue;

                string name = m.Groups["name"].Value.Trim();
                list.Add(new ChatEntry
                {
                    Path = file,
                    Id = id,
                    Name = name.Length > 0 ? name : id.ToString(),
                    IsGroup = isGroup,
                    LastWrite = File.GetLastWriteTime(file),
                });
            }
        }

        private void ReloadList()
        {
            if (chatList == null || updatingList) return;
            updatingList = true;
            try
            {
                string selectedPath = current != null ? current.Path : null;
                string filter = (text_search.Text ?? "").Trim();

                var entries = ReadEntries()
                    .Where(x => filter.Length == 0 || x.Name.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0
                                || x.Id.ToString().Contains(filter))
                    .ToList();

                chatList.BeginUpdate();
                chatList.Items.Clear();
                foreach (var e in entries) chatList.Items.Add(e);
                int sel = entries.FindIndex(x => x.Path == selectedPath);
                if (sel >= 0) chatList.SelectedIndex = sel;
                chatList.EndUpdate();

                foreach (var e in entries.Where(x => !x.IsGroup).Take(60)) _ = LoadAvatarAsync(e.Id);

                if (entries.Count == 0 && current == null)
                {
                    ShowEmpty(filter.Length > 0 ? "No chats match your search." : "No chat logs found for this account yet.");
                }
                else if (current == null)
                {
                    ShowEmpty("Select a conversation on the left.");
                }
            }
            finally
            {
                updatingList = false;
            }
        }

        private void ShowEmpty(string text)
        {
            lblEmpty.Text = text;
            lblEmpty.Visible = true;
            chatBox.Visible = false;
            header.Visible = false;
        }

        #endregion

        #region Avatars

        private async Task LoadAvatarAsync(ulong id)
        {
            if (AvatarCache.ContainsKey(id) || !loadingAvatars.Add(id)) return;
            try
            {
                string url = await Task.Run(() => HandleLogin.GetAvatarLink(id));
                Image img = await TryDownloadImage(url);

                if (img == null)
                {
                    // The cached avatar hash didn't work: ask the Steam profile page instead
                    url = await Task.Run(() => Extensions.ResolveAvatar(id.ToString()));
                    img = await TryDownloadImage(url);
                }

                if (img != null && !IsDisposed)
                {
                    AvatarCache[id] = img;
                    chatList.Invalidate();
                    if (current != null && current.Id == id && !current.IsGroup) picAvatar.Image = img;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ChatView: avatar failed: " + ex.Message);
            }
            finally
            {
                loadingAvatars.Remove(id);
            }
        }

        private static async Task<Image> TryDownloadImage(string url)
        {
            if (string.IsNullOrEmpty(url) || !url.StartsWith("http")) return null;
            try
            {
                byte[] data = await Http.GetByteArrayAsync(url);
                using (var ms = new MemoryStream(data))
                using (var original = Image.FromStream(ms))
                {
                    return new Bitmap(original); // copy, so the stream can be closed
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void DrawAvatar(Graphics g, ChatEntry entry, Rectangle rect)
        {
            if (!entry.IsGroup && AvatarCache.TryGetValue(entry.Id, out Image img))
            {
                g.DrawImage(img, rect);
                return;
            }

            // Placeholder: coloured square with the first letter
            using (var brush = new SolidBrush(ColorFor(entry.Name)))
            {
                g.FillRectangle(brush, rect);
            }
            string letter = entry.IsGroup ? "#" : entry.Name.Substring(0, 1).ToUpper();
            TextRenderer.DrawText(g, letter, fontName, rect, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        private static Color ColorFor(string text)
        {
            Color[] palette =
            {
                Color.FromArgb(93, 178, 255), Color.FromArgb(129, 185, 0), Color.FromArgb(230, 126, 34),
                Color.FromArgb(155, 89, 182), Color.FromArgb(231, 76, 60), Color.FromArgb(26, 188, 156),
                Color.FromArgb(241, 196, 15), Color.FromArgb(52, 152, 219),
            };
            int hash = 17;
            foreach (char c in text ?? "") hash = unchecked(hash * 31 + c);
            return palette[Math.Abs(hash % palette.Length)];
        }

        #endregion

        #region Drawing the list

        private void ChatList_DrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= chatList.Items.Count) return;

            var entry = (ChatEntry)chatList.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;

            using (var back = new SolidBrush(selected ? Color.FromArgb(38, 66, 94) : Back))
            {
                e.Graphics.FillRectangle(back, e.Bounds);
            }

            DrawAvatar(e.Graphics, entry, new Rectangle(e.Bounds.X + 8, e.Bounds.Y + 5, 36, 36));

            var nameRect = new Rectangle(e.Bounds.X + 54, e.Bounds.Y + 6, e.Bounds.Width - 60, 18);
            var infoRect = new Rectangle(e.Bounds.X + 54, e.Bounds.Y + 25, e.Bounds.Width - 60, 15);
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.Left;

            TextRenderer.DrawText(e.Graphics, entry.Name, fontName, nameRect, Light, flags);
            string info = (entry.IsGroup ? "Group • " : "") + entry.LastWrite.ToString("g");
            TextRenderer.DrawText(e.Graphics, info, fontSmall, infoRect, Grey, flags);
        }

        #endregion

        #region Showing a conversation

        private void ChatList_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (updatingList) return;
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry == null || (current != null && current.Path == entry.Path)) return;

            current = entry;
            lblEmpty.Visible = false;
            chatBox.Visible = true;
            header.Visible = true;
            linkOpenFile.Visible = true;

            lblName.Text = entry.Name;
            picAvatar.Image = null;
            if (!entry.IsGroup)
            {
                if (AvatarCache.TryGetValue(entry.Id, out Image img)) picAvatar.Image = img;
                else _ = LoadAvatarAsync(entry.Id);
            }

            RenderCurrent();
        }

        private void RefreshTimer_Tick(object sender, EventArgs e)
        {
            if (current == null) return;
            try
            {
                var fi = new FileInfo(current.Path);
                if (!fi.Exists) return;
                if (fi.Length == lastLength && fi.LastWriteTimeUtc == lastWriteUtc) return;

                // Don't yank the view away while someone is reading older messages
                if (IsScrolledToBottom()) RenderCurrent();
            }
            catch (Exception ex)
            {
                Console.WriteLine("ChatView refresh: " + ex.Message);
            }
        }

        private bool IsScrolledToBottom()
        {
            if (chatBox.TextLength == 0) return true;
            int idx = chatBox.GetCharIndexFromPosition(new Point(5, chatBox.ClientSize.Height - 2));
            return chatBox.GetLineFromCharIndex(idx) >= chatBox.GetLineFromCharIndex(chatBox.TextLength) - 2;
        }

        private List<ChatLine> ReadChat(string path)
        {
            var messages = new List<ChatLine>();
            string separator = null;
            try
            {
                separator = JsonConvert.DeserializeObject<ChatLoggerSettings>(File.ReadAllText(Program.SettingsJsonFile)).Separator;
            }
            catch (Exception) { }

            // FileShare.ReadWrite: the logger may be writing at the same time
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
            {
                ChatLine cur = null;
                string raw;
                while ((raw = sr.ReadLine()) != null)
                {
                    if (!string.IsNullOrEmpty(separator) && raw.Trim() == separator.Trim())
                    {
                        cur = null; // day separator; the viewer draws its own date headers
                        continue;
                    }

                    var m = LineRegex.Match(raw);
                    if (m.Success)
                    {
                        cur = new ChatLine { Time = m.Groups["time"].Value, Author = m.Groups["author"].Value, Text = m.Groups["text"].Value };
                        messages.Add(cur);
                    }
                    else if (cur != null)
                    {
                        cur.Text += "\n" + raw; // continuation of a multi-line message
                    }
                }
            }
            return messages;
        }

        private static string Sanitize(string s)
        {
            return Regex.Replace(s ?? "", "[^A-Za-z0-9 _]", "").Trim();
        }

        private bool IsMine(string author)
        {
            if (current == null || current.IsGroup)
            {
                // In groups we only know "me" when this account is logged in right now
                return HandleLogin.IsLoggedIn && HandleLogin.steamID == Path.GetFileName(currentAccountDir ?? "")
                       && author == HandleLogin.UserPersonaName;
            }

            if (HandleLogin.IsLoggedIn && HandleLogin.steamID == Path.GetFileName(currentAccountDir ?? "")
                && author == HandleLogin.UserPersonaName)
            {
                return true;
            }

            // The log file is named after the friend, so any other author is me
            return Sanitize(author) != Sanitize(current.Name);
        }

        private void RenderCurrent()
        {
            if (current == null) return;

            List<ChatLine> messages;
            try
            {
                var fi = new FileInfo(current.Path);
                lastLength = fi.Length;
                lastWriteUtc = fi.LastWriteTimeUtc;
                messages = ReadChat(current.Path);
            }
            catch (Exception ex)
            {
                ShowEmpty("Could not read this chat:\n" + ex.Message);
                return;
            }

            int total = messages.Count;
            if (total > MaxMessages) messages = messages.GetRange(total - MaxMessages, MaxMessages);

            lblInfo.Text = current.Id + "  •  " + total + (total == 1 ? " message" : " messages")
                           + "  •  last: " + current.LastWrite.ToString("g")
                           + (total > MaxMessages ? "  •  showing the last " + MaxMessages : "");

            SendMessage(chatBox.Handle, WM_SETREDRAW, 0, 0); // no flicker while building
            try
            {
                chatBox.Clear();
                DateTime lastDay = DateTime.MinValue;

                foreach (var msg in messages)
                {
                    bool hasDate = DateTime.TryParse(msg.Time, CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime stamp);

                    if (hasDate && stamp.Date != lastDay)
                    {
                        lastDay = stamp.Date;
                        Append(stamp.ToString("D") + "\n", Grey, FontStyle.Regular, 8.5f, HorizontalAlignment.Center, 0, 0, Color.Empty);
                    }

                    bool mine = IsMine(msg.Author);
                    string time = hasDate ? stamp.ToString("HH:mm") : msg.Time;
                    var align = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                    int left = mine ? 140 : 8, right = mine ? 8 : 140;

                    Color nameColor = mine ? Green : (current.IsGroup ? ColorFor(msg.Author) : Blue);
                    string who = mine ? "You" : msg.Author;

                    Append(who + "   " + time + "\n", nameColor, FontStyle.Bold, 8.5f, align, left, right, Color.Empty);
                    Append(" " + msg.Text.TrimEnd() + " \n", Light, FontStyle.Regular, 10f, align, left, right,
                        mine ? Color.FromArgb(30, 62, 40) : Color.FromArgb(40, 40, 40));
                    Append("\n", Light, FontStyle.Regular, 4f, HorizontalAlignment.Left, 0, 0, Color.Empty); // spacing
                }
            }
            finally
            {
                SendMessage(chatBox.Handle, WM_SETREDRAW, 1, 0);
                chatBox.Invalidate();
            }

            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.SelectionLength = 0;
            chatBox.ScrollToCaret();
        }

        private readonly Dictionary<string, Font> fontCache = new Dictionary<string, Font>();

        private Font GetFont(float size, FontStyle style)
        {
            string key = size + "/" + (int)style;
            if (!fontCache.TryGetValue(key, out Font f))
            {
                f = new Font("Segoe UI", size, style);
                fontCache[key] = f;
            }
            return f;
        }

        private void Append(string text, Color color, FontStyle style, float size,
                            HorizontalAlignment align, int indentLeft, int indentRight, Color background)
        {
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.SelectionLength = 0;
            chatBox.SelectionAlignment = align;
            chatBox.SelectionIndent = indentLeft;
            chatBox.SelectionRightIndent = indentRight;
            chatBox.SelectionFont = GetFont(size, style);
            chatBox.SelectionColor = color;
            chatBox.SelectionBackColor = background.IsEmpty ? Back : background;
            chatBox.AppendText(text);
        }

        #endregion
    }
}