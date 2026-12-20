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
            public bool IsPinned;
            public int Unread;
            public override string ToString() { return Name; }
        }

        private class ChatLine
        {
            public string Time, Author, Text;
        }

        private class ViewerAccountState
        {
            public List<string> PinnedChats { get; set; }
            public Dictionary<string, int> ChatReadCounts { get; set; }

            public ViewerAccountState()
            {
                PinnedChats = new List<string>();
                ChatReadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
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

        private readonly Font fontName = new Font("Segoe UI Emoji", 10f, FontStyle.Bold);
        private readonly Font fontSmall = new Font("Segoe UI Emoji", 8.5f);
        private readonly Font fontTitle = new Font("Segoe UI Emoji", 15f, FontStyle.Bold);

        private readonly HashSet<ulong> loadingAvatars = new HashSet<ulong>();
        private readonly List<string> accountDirs = new List<string>();

        private ListBox chatList;
        private ComboBox cmbAccount;
        private Panel header;
        private PictureBox picAvatar;
        private System.Windows.Forms.Label lblName, lblInfo, lblEmpty;
        private Button linkOpenFile;
        private RichTextBox chatBox;
        private System.Windows.Forms.Timer refreshTimer;
        private TextBox txtMessageSearch;
        private Button btnSearchPrev, btnSearchNext;
        private Label lblSearchMatches;
        private Button linkShowAll, linkExport, linkFetchHistory;
        private FlowLayoutPanel headerActions;
        private LinkLabel linkNewMessages;
        private ContextMenuStrip chatListMenu;
        private ToolStripMenuItem menuOpenLog, menuViewHtml, menuCopyName, menuCopyId, menuExport, menuPin;
        private ContextMenuStrip chatContextMenu;
        private ToolStripMenuItem menuCopySelection, menuCopyMessage, menuCopyConversation;
        private ComboBox cmbAuthorFilter;
        private DateTimePicker dateJump;
        private Button btnJumpDate;
        private Button linkStats;

        private string currentAccountDir;
        private ChatEntry current;
        private long lastLength;
        private DateTime lastWriteUtc;
        private bool updatingList;
        private bool showAllMessages;
        private int lastMessageCount;
        private int pendingNewCount;
        private readonly List<int> searchMatches = new List<int>();
        private int currentSearchMatch = -1;
        private readonly HashSet<string> pinnedChats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> chatReadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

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
                    LoadViewerState();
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
            chatListMenu = new ContextMenuStrip();
            menuOpenLog = new ToolStripMenuItem("Open log");
            menuOpenLog.Click += (s, e) => OpenSelectedLog();
            menuViewHtml = new ToolStripMenuItem("View in HTML");
            menuViewHtml.Click += (s, e) => ViewSelectedChatInHtml();
            menuCopyName = new ToolStripMenuItem("Copy conversation name");
            menuCopyName.Click += (s, e) => CopySelectedName();
            menuCopyId = new ToolStripMenuItem("Copy Steam ID");
            menuCopyId.Click += (s, e) => CopySelectedId();
            menuExport = new ToolStripMenuItem("Export conversation");
            menuExport.Click += (s, e) => ExportCurrent();
            menuPin = new ToolStripMenuItem("Pin conversation");
            menuPin.Click += (s, e) => ToggleSelectedPin();
            chatListMenu.Items.AddRange(new ToolStripItem[] { menuOpenLog, menuViewHtml, menuCopyName, menuCopyId, new ToolStripSeparator(), menuPin, menuExport });
            chatList.ContextMenuStrip = chatListMenu;
            chatList.MouseDown += ChatList_MouseDown;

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
                Size = new Size(Math.Max(0, rightW - 90), 30),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = fontTitle,
                ForeColor = Blue,
                AutoEllipsis = true,
                Text = "Select a conversation",
            };
            lblInfo = new System.Windows.Forms.Label
            {
                Location = new Point(72, 38),
                Size = new Size(Math.Max(0, rightW - 90), 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Font = fontSmall,
                ForeColor = Grey,
                AutoEllipsis = true,
            };
            linkOpenFile = CreateHeaderButton("Open file", 85);
            linkOpenFile.Visible = false;
            linkOpenFile.Click += (s, e) =>
            {
                if (current != null && File.Exists(current.Path)) Process.Start(current.Path);
            };
            linkShowAll = CreateHeaderButton("Show all", 84);
            linkShowAll.Visible = false;
            linkShowAll.Click += (s, e) =>
            {
                showAllMessages = !showAllMessages;
                linkShowAll.Text = showAllMessages ? "Show latest" : "Show all";
                RenderCurrent();
            };
            linkExport = CreateHeaderButton("Export", 70);
            linkExport.Visible = false;
            linkExport.Click += (s, e) => ExportCurrent();
            linkStats = CreateHeaderButton("Stats", 70);
            linkStats.Visible = false;
            linkStats.Click += (s, e) => ShowStatistics();
            linkFetchHistory = CreateHeaderButton("Fetch older", 100);
            linkFetchHistory.Visible = false;
            linkFetchHistory.Click += (s, e) =>
            {
                if (current != null && HandleLogin.RequestFriendMessageHistory(current.Id))
                {
                    linkFetchHistory.Text = "Fetching...";
                    linkFetchHistory.Enabled = false;
                    Task.Delay(5000).ContinueWith(_ =>
                    {
                        if (!IsDisposed)
                        {
                            BeginInvoke(new Action(() =>
                            {
                                linkFetchHistory.Text = "Fetch older";
                                linkFetchHistory.Enabled = true;
                                ReloadList();
                                RenderCurrent();
                            }));
                        }
                    });
                }
            };
            headerActions = new FlowLayoutPanel
            {
                Location = new Point(rightX, 135),
                Size = new Size(rightW, 34),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = PanelBack,
                Padding = Padding.Empty,
                Visible = false,
            };
            headerActions.Controls.AddRange(new Control[]
            {
                linkOpenFile, linkExport, linkStats, linkShowAll, linkFetchHistory
            });
            header.Controls.AddRange(new Control[] { picAvatar, lblName, lblInfo });

            Panel searchBar = new Panel
            {
                Name = "messageSearchBar",
                Location = new Point(rightX, 174),
                Size = new Size(rightW, 32),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = PanelBack,
                Visible = false,
            };
            txtMessageSearch = new TextBox
            {
                Location = new Point(6, 5),
                Size = new Size(180, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                BackColor = Back,
                ForeColor = Light
            };
            txtMessageSearch.TextChanged += (s, e) => UpdateMessageSearch();
            txtMessageSearch.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    JumpToMessageMatch(e.Shift ? -1 : 1);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            };
            btnSearchPrev = new Button
            {
                Text = "<",
                Location = new Point(192, 4),
                Size = new Size(28, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBack,
                ForeColor = Light,
            };
            btnSearchPrev.FlatAppearance.BorderColor = Grey;
            btnSearchPrev.Click += (s, e) => JumpToMessageMatch(-1);
            btnSearchNext = new Button
            {
                Text = ">",
                Location = new Point(222, 4),
                Size = new Size(28, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBack,
                ForeColor = Light,
            };
            btnSearchNext.FlatAppearance.BorderColor = Grey;
            btnSearchNext.Click += (s, e) => JumpToMessageMatch(1);
            lblSearchMatches = new Label
            {
                Location = new Point(256, 7),
                Size = new Size(64, 18),
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                ForeColor = Grey,
                TextAlign = ContentAlignment.MiddleRight,
            };
            cmbAuthorFilter = new ComboBox
            {
                Size = new Size(72, 24),
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = PanelBack,
                ForeColor = Light,
                FlatStyle = FlatStyle.Flat,
            };
            cmbAuthorFilter.Items.AddRange(new object[] { "All", "Incoming", "Outgoing" });
            cmbAuthorFilter.SelectedIndex = 0;
            cmbAuthorFilter.SelectedIndexChanged += (s, e) => RenderCurrent();
            dateJump = new DateTimePicker
            {
                Size = new Size(100, 24),
                Format = DateTimePickerFormat.Short,
                CalendarMonthBackground = Back,
                CalendarForeColor = Light,
            };
            btnJumpDate = new Button
            {
                Text = "Jump",
                Size = new Size(42, 24),
                FlatStyle = FlatStyle.Flat,
                BackColor = PanelBack,
                ForeColor = Light,
            };
            btnJumpDate.FlatAppearance.BorderColor = Grey;
            btnJumpDate.Click += (s, e) => JumpToDate(dateJump.Value.Date);
            var filterBar = new FlowLayoutPanel
            {
                Location = new Point(searchBar.Width - 230, 3),
                Size = new Size(230, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = PanelBack,
                Padding = Padding.Empty,
            };
            cmbAuthorFilter.Margin = new Padding(2, 1, 2, 0);
            dateJump.Margin = new Padding(2, 1, 2, 0);
            btnJumpDate.Margin = new Padding(2, 1, 2, 0);
            filterBar.Controls.AddRange(new Control[] { cmbAuthorFilter, dateJump, btnJumpDate });
            searchBar.Controls.AddRange(new Control[] { txtMessageSearch, btnSearchPrev, btnSearchNext, lblSearchMatches, filterBar });
            searchBar.Resize += (s, e) => LayoutMessageSearchBar(searchBar, filterBar);
            LayoutMessageSearchBar(searchBar, filterBar);

            chatBox = new RichTextBox
            {
                Location = new Point(rightX, 210),
                Size = new Size(rightW, ClientSize.Height - 210 - 20),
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
            chatContextMenu = new ContextMenuStrip();
            menuCopySelection = new ToolStripMenuItem("Copy selected text");
            menuCopySelection.Click += (s, e) =>
            {
                if (chatBox.SelectionLength > 0) Clipboard.SetText(chatBox.SelectedText);
            };
            menuCopyMessage = new ToolStripMenuItem("Copy message at cursor");
            menuCopyMessage.Click += (s, e) => CopyMessageAtCursor();
            menuCopyConversation = new ToolStripMenuItem("Copy entire conversation");
            menuCopyConversation.Click += (s, e) =>
            {
                if (current != null) Clipboard.SetText(chatBox.Text);
            };
            chatContextMenu.Items.AddRange(new ToolStripItem[] { menuCopySelection, menuCopyMessage, menuCopyConversation });
            chatBox.ContextMenuStrip = chatContextMenu;
            linkNewMessages = new LinkLabel
            {
                Text = "New messages",
                AutoSize = true,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                LinkColor = Light,
                ActiveLinkColor = Blue,
                BackColor = Green,
                Visible = false,
            };
            linkNewMessages.Location = new Point(chatBox.Right - 130, chatBox.Bottom - 32);
            linkNewMessages.LinkClicked += (s, e) =>
            {
                pendingNewCount = 0;
                linkNewMessages.Visible = false;
                RenderCurrent();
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
            Controls.Add(headerActions);
            Controls.Add(searchBar);
            Controls.Add(chatBox);
            Controls.Add(linkNewMessages);
            Controls.Add(lblEmpty);
            lblEmpty.BringToFront();

            refreshTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            refreshTimer.Tick += RefreshTimer_Tick;
        }

        private Button CreateHeaderButton(string text, int width)
        {
            var button = new Button
            {
                Text = text,
                Size = new Size(width, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(38, 38, 38),
                ForeColor = Light,
                Font = fontSmall,
                Padding = new Padding(8, 3, 8, 3),
                Margin = new Padding(2, 0, 2, 0),
                UseVisualStyleBackColor = false,
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(58, 58, 58);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(48, 68, 88);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(38, 58, 78);
            return button;
        }

        private void LayoutMessageSearchBar(Panel searchBar, FlowLayoutPanel filterBar)
        {
            filterBar.Location = new Point(Math.Max(0, searchBar.ClientSize.Width - filterBar.Width), 3);
            int leftEnd = Math.Max(190, filterBar.Left - 8);
            txtMessageSearch.Width = Math.Max(70, leftEnd - 132);
            btnSearchPrev.Location = new Point(leftEnd - 116, 4);
            btnSearchNext.Location = new Point(leftEnd - 86, 4);
            lblSearchMatches.Location = new Point(leftEnd - 58, 7);
            lblSearchMatches.Size = new Size(54, 18);
        }

        #endregion

        #region Loading the list

        private string GetViewerStateKey(string path)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(currentAccountDir)) return path ?? "";
            try
            {
                Uri accountUri = new Uri(AppendDirectorySeparatorChar(currentAccountDir));
                Uri pathUri = new Uri(path);
                return Uri.UnescapeDataString(accountUri.MakeRelativeUri(pathUri).ToString()).Replace('/', '\\');
            }
            catch (Exception)
            {
                return Path.GetFileName(path);
            }
        }

        private static string AppendDirectorySeparatorChar(string path)
        {
            if (path.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)) return path;
            return path + Path.DirectorySeparatorChar;
        }

        private string ChatViewerStatePath()
        {
            if (string.IsNullOrEmpty(currentAccountDir)) return null;
            string steamId = Path.GetFileName(currentAccountDir.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return Path.Combine(currentAccountDir, "ChatViewer-" + steamId + ".json");
        }

        private void LoadViewerState()
        {
            pinnedChats.Clear();
            chatReadCounts.Clear();
            if (string.IsNullOrEmpty(currentAccountDir)) return;
            try
            {
                string statePath = ChatViewerStatePath();
                if (string.IsNullOrEmpty(statePath)) return;
                if (!File.Exists(statePath)) return;
                var state = JsonConvert.DeserializeObject<ViewerAccountState>(File.ReadAllText(statePath))
                    ?? new ViewerAccountState();
                if (state.PinnedChats != null)
                {
                    foreach (string relativePath in state.PinnedChats)
                        if (!string.IsNullOrWhiteSpace(relativePath))
                            pinnedChats.Add(Path.GetFullPath(Path.Combine(currentAccountDir, relativePath)));
                }
                if (state.ChatReadCounts != null)
                {
                    foreach (var pair in state.ChatReadCounts)
                        chatReadCounts[pair.Key.Replace('/', '\\')] = pair.Value;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ChatView: could not load viewer state: " + ex.Message);
            }
        }

        private void SaveViewerState()
        {
            if (string.IsNullOrEmpty(currentAccountDir)) return;
            try
            {
                var state = new ViewerAccountState
                {
                    PinnedChats = pinnedChats
                        .Select(path => GetViewerStateKey(path))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ChatReadCounts = new Dictionary<string, int>(chatReadCounts),
                };
                string statePath = ChatViewerStatePath();
                if (string.IsNullOrEmpty(statePath)) return;
                JsonFile.WriteAtomic(statePath, JsonConvert.SerializeObject(state, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Console.WriteLine("ChatView: could not save viewer state: " + ex.Message);
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            LoadViewerState();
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
                var settings = SettingsStore.Load();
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
                LoadViewerState();
                ReloadList();
            }
        }

        private List<ChatEntry> ReadEntries()
        {
            var result = new List<ChatEntry>();
            if (currentAccountDir == null || !Directory.Exists(currentAccountDir)) return result;

            AddEntries(result, currentAccountDir, false);
            AddEntries(result, Path.Combine(currentAccountDir, "Groups"), true);
            return result
                .OrderByDescending(x => x.IsPinned)
                .ThenByDescending(x => x.LastWrite)
                .ToList();
        }

        private void AddEntries(List<ChatEntry> list, string folder, bool isGroup)
        {
            if (!Directory.Exists(folder)) return;

            foreach (var file in Directory.GetFiles(folder, "*.txt"))
            {
                var m = Regex.Match(Path.GetFileNameWithoutExtension(file), @"^\[(?<id>\d+)\]\s*-?\s*(?<name>.*)$");
                if (!m.Success || !ulong.TryParse(m.Groups["id"].Value, out ulong id)) continue;

                string name = m.Groups["name"].Value.Trim();
                int messageCount = 0;
                try { messageCount = ReadChat(file).Count; } catch (Exception) { }
                chatReadCounts.TryGetValue(GetViewerStateKey(file), out int readCount);
                list.Add(new ChatEntry
                {
                    Path = file,
                    Id = id,
                    Name = name.Length > 0 ? name : id.ToString(),
                    IsGroup = isGroup,
                    LastWrite = File.GetLastWriteTime(file),
                    IsPinned = pinnedChats.Contains(file),
                    Unread = Math.Max(0, messageCount - readCount),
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
            headerActions.Visible = false;
            linkNewMessages.Visible = false;
            if (Controls["messageSearchBar"] != null) Controls["messageSearchBar"].Visible = false;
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

            if (entry.IsPinned)
            {
                TextRenderer.DrawText(e.Graphics, "PIN", fontSmall,
                    new Rectangle(e.Bounds.Right - 48, e.Bounds.Y + 6, 40, 16),
                    Blue, TextFormatFlags.Right | TextFormatFlags.NoPadding);
            }
            if (entry.Unread > 0)
            {
                string badge = entry.Unread > 99 ? "99+" : entry.Unread.ToString();
                var badgeRect = new Rectangle(e.Bounds.Right - 34 - badge.Length * 3, e.Bounds.Bottom - 21, 24 + badge.Length * 3, 16);
                using (var badgeBack = new SolidBrush(Green))
                    e.Graphics.FillEllipse(badgeBack, badgeRect);
                TextRenderer.DrawText(e.Graphics, badge, fontSmall, badgeRect, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        #endregion

        #region Showing a conversation

        private void ChatList_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            int index = chatList.IndexFromPoint(e.Location);
            if (index >= 0)
            {
                chatList.SelectedIndex = index;
                var entry = chatList.SelectedItem as ChatEntry;
                if (entry != null) menuPin.Text = entry.IsPinned ? "Unpin conversation" : "Pin conversation";
            }
        }

        private void OpenSelectedLog()
        {
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry != null && File.Exists(entry.Path)) Process.Start(entry.Path);
        }

        private void CopySelectedName()
        {
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry != null) Clipboard.SetText(entry.Name);
        }

        private void CopySelectedId()
        {
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry != null) Clipboard.SetText(entry.Id.ToString());
        }

        private void ViewSelectedChatInHtml()
        {
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry == null || !File.Exists(entry.Path)) return;

            try
            {
                var messages = ReadChat(entry.Path);
                var html = new StringBuilder();
                html.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>")
                    .Append(System.Net.WebUtility.HtmlEncode(entry.Name))
                    .Append("</title><style>")
                    .Append("body{background:#111;color:#ddd;font:14px 'Segoe UI',sans-serif;max-width:900px;margin:auto;padding:24px}")
                    .Append(".message{clear:both;width:fit-content;max-width:76%;margin:10px 0;padding:10px 12px;border-radius:10px}")
                    .Append(".message.received{margin-right:auto;background:#282828}")
                    .Append(".message.mine{margin-left:auto;background:#1e3e28}")
                    .Append(".meta{font-weight:bold;margin-bottom:4px;white-space:pre-wrap}")
                    .Append(".received .meta{color:#5db2ff}.mine .meta{color:#81b900}")
                    .Append(".text{white-space:pre-wrap;overflow-wrap:anywhere}")
                    .Append("footer{position:fixed;right:16px;bottom:12px;color:#888;font-size:12px}")
                    .Append("</style></head><body><h1>")
                    .Append(System.Net.WebUtility.HtmlEncode(entry.Name))
                    .Append("</h1>");

                foreach (var message in messages)
                {
                    bool mine = IsMine(entry, message.Author);
                    html.Append("<div class=\"message ")
                        .Append(mine ? "mine" : "received")
                        .Append("\"><div class=\"meta\">")
                        .Append(System.Net.WebUtility.HtmlEncode(message.Time))
                        .Append(" — ")
                        .Append(System.Net.WebUtility.HtmlEncode(message.Author))
                        .Append("</div><div class=\"text\">")
                        .Append(System.Net.WebUtility.HtmlEncode(message.Text))
                        .Append("</div></div>");
                }

                html.Append("<footer>ChatLogger by sp0ok3r</footer></body></html>");
                string accountId = Path.GetFileName(currentAccountDir.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string htmlFolder = Path.Combine(Path.GetTempPath(), "ChatLogger", accountId);
                Directory.CreateDirectory(htmlFolder);
                string htmlPath = Path.Combine(htmlFolder, entry.Id + ".html");
                File.WriteAllText(htmlPath, html.ToString(), Encoding.UTF8);
                Process.Start(htmlPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not open the HTML chat view:\n" + ex.Message, "HTML view failed",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void CopyMessageAtCursor()
        {
            if (chatBox.TextLength == 0) return;
            int cursor = chatBox.SelectionStart;
            int start = chatBox.Text.LastIndexOf("\n\n", Math.Max(0, cursor - 1), StringComparison.Ordinal);
            start = start < 0 ? 0 : start + 2;
            int end = chatBox.Text.IndexOf("\n\n", cursor, StringComparison.Ordinal);
            if (end < 0) end = chatBox.TextLength;
            if (end > start)
            {
                string message = chatBox.Text.Substring(start, end - start).Trim();
                if (message.Length > 0) Clipboard.SetText(message);
            }
        }

        private void ToggleSelectedPin()
        {
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry == null) return;
            if (pinnedChats.Contains(entry.Path)) pinnedChats.Remove(entry.Path);
            else pinnedChats.Add(entry.Path);
            entry.IsPinned = pinnedChats.Contains(entry.Path);
            menuPin.Text = entry.IsPinned ? "Unpin conversation" : "Pin conversation";
            SaveViewerState();
            ReloadList();
        }

        private void ShowStatistics()
        {
            if (current == null || !File.Exists(current.Path)) return;
            try
            {
                var messages = ReadChat(current.Path);
                int incoming = 0, outgoing = 0;
                var authors = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
                DateTime first = DateTime.MaxValue, last = DateTime.MinValue;
                foreach (var msg in messages)
                {
                    if (IsMine(msg.Author)) outgoing++;
                    else incoming++;
                    authors[msg.Author] = authors.ContainsKey(msg.Author) ? authors[msg.Author] + 1 : 1;
                    if (DateTime.TryParse(msg.Time, CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime stamp))
                    {
                        first = stamp < first ? stamp : first;
                        last = stamp > last ? stamp : last;
                    }
                }
                var topAuthors = authors.OrderByDescending(pair => pair.Value).Take(5)
                    .Select(pair => pair.Key + ": " + pair.Value).ToArray();
                string dateRange = first == DateTime.MaxValue
                    ? "Unknown"
                    : first.ToString("g") + " - " + last.ToString("g");
                string text = "Messages: " + messages.Count
                    + "\nIncoming: " + incoming
                    + "\nOutgoing: " + outgoing
                    + "\nUnique authors: " + authors.Count
                    + "\nDate range: " + dateRange
                    + "\n\nTop authors:\n" + (topAuthors.Length == 0 ? "None" : string.Join("\n", topAuthors));
                MessageBox.Show(this, text, "Chat statistics", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not calculate statistics:\n" + ex.Message, "Statistics",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ExportCurrent()
        {
            if (current == null || !File.Exists(current.Path)) return;

            using (var dialog = new SaveFileDialog())
            {
                dialog.Title = "Export chat";
                dialog.Filter = "Text files (*.txt)|*.txt|JSON files (*.json)|*.json|HTML files (*.html)|*.html";
                dialog.DefaultExt = "txt";
                dialog.AddExtension = true;
                dialog.FileName = Sanitize(current.Name) + " - chat.txt";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                try
                {
                    var messages = ReadChat(current.Path);
                    if (dialog.FilterIndex == 2)
                    {
                        var json = JsonConvert.SerializeObject(messages, Formatting.Indented);
                        File.WriteAllText(dialog.FileName, json, Encoding.UTF8);
                    }
                    else if (dialog.FilterIndex == 3)
                    {
                        var sb = new StringBuilder();
                        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>")
                            .Append(System.Net.WebUtility.HtmlEncode(current.Name))
                            .Append("</title><style>")
                            .Append("body{background:#111;color:#ddd;font:14px 'Segoe UI',sans-serif;max-width:900px;margin:auto;padding:24px}")
                            .Append(".message{margin:10px 0;padding:10px 12px;border-radius:8px;background:#282828}")
                            .Append(".meta{color:#5db2ff;font-weight:bold;margin-bottom:4px}")
                            .Append("footer{position:fixed;right:16px;bottom:12px;color:#888;font-size:12px}")
                            .Append("</style></head><body><h1>")
                            .Append(System.Net.WebUtility.HtmlEncode(current.Name))
                            .Append("</h1>");
                        foreach (var msg in messages)
                        {
                            sb.Append("<div class=\"message\"><div class=\"meta\">")
                                .Append(System.Net.WebUtility.HtmlEncode(msg.Time))
                                .Append(" - ").Append(System.Net.WebUtility.HtmlEncode(msg.Author))
                                .Append("</div>").Append(System.Net.WebUtility.HtmlEncode(msg.Text).Replace("\n", "<br>"))
                                .Append("</div>");
                        }
                        sb.Append("<footer>ChatLogger by sp0ok3r</footer></body></html>");
                        File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
                    }
                    else
                    {
                        var sb = new StringBuilder();
                        foreach (var msg in messages)
                        {
                            sb.Append('[').Append(msg.Time).Append("] ");
                            sb.Append(msg.Author).Append(": ");
                            sb.AppendLine(msg.Text);
                            sb.AppendLine();
                        }
                        File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not export the chat:\n" + ex.Message, "Export failed",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void ChatList_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (updatingList) return;
            var entry = chatList.SelectedItem as ChatEntry;
            if (entry == null || (current != null && current.Path == entry.Path)) return;

            current = entry;
            lblEmpty.Visible = false;
            chatBox.Visible = true;
            header.Visible = true;
            headerActions.Visible = true;
            linkOpenFile.Visible = true;
            linkFetchHistory.Visible = !entry.IsGroup;
            linkFetchHistory.BringToFront();
            linkShowAll.Visible = true;
            linkExport.Visible = true;
            ((Panel)Controls["messageSearchBar"]).Visible = true;
            txtMessageSearch.Text = "";
            pendingNewCount = 0;
            linkNewMessages.Visible = false;
            showAllMessages = false;
            linkShowAll.Text = "Show all";
            linkStats.Visible = true;

            lblName.Text = entry.Name;
            picAvatar.Image = null;
            if (!entry.IsGroup)
            {
                if (AvatarCache.TryGetValue(entry.Id, out Image img)) picAvatar.Image = img;
                else _ = LoadAvatarAsync(entry.Id);
            }

            RenderCurrent();
            try
            {
                int count = ReadChat(entry.Path).Count;
                chatReadCounts[GetViewerStateKey(entry.Path)] = count;
                entry.Unread = 0;
                SaveViewerState();
                chatList.Invalidate();
            }
            catch (Exception ex)
            {
                Console.WriteLine("ChatView: could not mark conversation read: " + ex.Message);
            }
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
                if (IsScrolledToBottom())
                {
                    pendingNewCount = 0;
                    linkNewMessages.Visible = false;
                    RenderCurrent();
                    chatReadCounts[GetViewerStateKey(current.Path)] = ReadChat(current.Path).Count;
                    SaveViewerState();
                    ReloadList();
                }
                else
                {
                    int newCount = ReadChat(current.Path).Count;
                    int added = Math.Max(0, newCount - lastMessageCount);
                    pendingNewCount += added;
                    lastLength = fi.Length;
                    lastWriteUtc = fi.LastWriteTimeUtc;
                    lastMessageCount = newCount;
                    if (pendingNewCount > 0)
                    {
                        linkNewMessages.Text = pendingNewCount == 1
                            ? "1 new message"
                            : pendingNewCount + " new messages";
                        linkNewMessages.Location = new Point(chatBox.Right - linkNewMessages.Width - 8, chatBox.Bottom - 32);
                        linkNewMessages.Visible = true;
                        linkNewMessages.BringToFront();
                    }
                    ReloadList();
                }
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
                separator = SettingsStore.Load().Separator;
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
            return IsMine(current, author);
        }

        private bool IsMine(ChatEntry conversation, string author)
        {
            if (conversation == null || conversation.IsGroup)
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
            return Sanitize(author) != Sanitize(conversation.Name);
        }

        private void UpdateMessageSearch()
        {
            searchMatches.Clear();
            currentSearchMatch = -1;
            string query = txtMessageSearch.Text ?? "";
            if (query.Length == 0)
            {
                lblSearchMatches.Text = "";
                chatBox.SelectionLength = 0;
                return;
            }

            string text = chatBox.Text;
            int start = 0;
            while (start < text.Length)
            {
                int found = text.IndexOf(query, start, StringComparison.CurrentCultureIgnoreCase);
                if (found < 0) break;
                searchMatches.Add(found);
                start = found + Math.Max(1, query.Length);
            }

            lblSearchMatches.Text = searchMatches.Count == 0 ? "0 matches" : "1 / " + searchMatches.Count;
            if (searchMatches.Count > 0)
            {
                currentSearchMatch = 0;
                SelectMessageMatch(searchMatches[0]);
            }
        }

        private void JumpToMessageMatch(int direction)
        {
            if (searchMatches.Count == 0) return;
            currentSearchMatch = (currentSearchMatch + direction + searchMatches.Count) % searchMatches.Count;
            lblSearchMatches.Text = (currentSearchMatch + 1) + " / " + searchMatches.Count;
            SelectMessageMatch(searchMatches[currentSearchMatch]);
        }

        private void SelectMessageMatch(int index)
        {
            string query = txtMessageSearch.Text ?? "";
            if (query.Length == 0) return;
            chatBox.SelectionStart = index;
            chatBox.SelectionLength = query.Length;
            chatBox.ScrollToCaret();
            chatBox.Focus();
        }

        private void JumpToDate(DateTime date)
        {
            if (chatBox.TextLength == 0) return;
            string text = date.ToString("D");
            int index = chatBox.Find(text);
            if (index >= 0)
            {
                chatBox.SelectionStart = index;
                chatBox.SelectionLength = text.Length;
                chatBox.ScrollToCaret();
                chatBox.Focus();
                return;
            }

            var messages = ReadChat(current.Path);
            var stamp = messages
                .Select(msg => DateTime.TryParse(msg.Time, CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime parsed) ? parsed : DateTime.MinValue)
                .Where(value => value.Date >= date)
                .OrderBy(value => value)
                .FirstOrDefault();
            if (stamp != DateTime.MinValue)
            {
                string nearest = stamp.ToString("D");
                index = chatBox.Find(nearest);
                if (index >= 0)
                {
                    chatBox.SelectionStart = index;
                    chatBox.SelectionLength = nearest.Length;
                    chatBox.ScrollToCaret();
                    chatBox.Focus();
                }
            }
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
            lastMessageCount = total;
            if (!showAllMessages && total > MaxMessages) messages = messages.GetRange(total - MaxMessages, MaxMessages);

            lblInfo.Text = current.Id + "  •  " + total + (total == 1 ? " message" : " messages")
                           + "  •  last: " + current.LastWrite.ToString("g")
                           + (!showAllMessages && total > MaxMessages ? "  •  showing the last " + MaxMessages : "");

            SendMessage(chatBox.Handle, WM_SETREDRAW, 0, 0); // no flicker while building
            try
            {
                chatBox.Clear();
                DateTime lastDay = DateTime.MinValue;

                foreach (var msg in messages)
                {
                    bool hasDate = DateTime.TryParse(msg.Time, CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime stamp);
                    bool mine = IsMine(msg.Author);
                    string filter = cmbAuthorFilter != null ? (cmbAuthorFilter.SelectedItem as string) : "All";
                    if (filter == "Incoming" && mine) continue;
                    if (filter == "Outgoing" && !mine) continue;

                    if (hasDate && stamp.Date != lastDay)
                    {
                        lastDay = stamp.Date;
                        Append(stamp.ToString("D") + "\n", Grey, FontStyle.Regular, 8.5f, HorizontalAlignment.Center, 0, 0, Color.Empty);
                    }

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
            if (txtMessageSearch != null && txtMessageSearch.Text.Length > 0) UpdateMessageSearch();
        }

        private readonly Dictionary<string, Font> fontCache = new Dictionary<string, Font>();

        private Font GetFont(float size, FontStyle style)
        {
            string key = size + "/" + (int)style;
            if (!fontCache.TryGetValue(key, out Font f))
            {
                f = new Font("Segoe UI Emoji", size, style);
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
