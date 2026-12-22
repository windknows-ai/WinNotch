// The settings window: everything the right-click menu offers, plus what doesn't fit a menu
// (the shortcut). Dark, sized for the display's scale, and live: every change applies at once
// and is saved to settings.ini. It re-reads the notch's state whenever it's activated, so
// changes made from the menu meanwhile show up.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace WinNotch
{
    sealed class SettingsWindow : Form
    {
        static readonly Color Back = DarkUI.Back;
        static readonly Color Side = Color.FromArgb(24, 24, 24);
        static readonly Color Muted = DarkUI.Muted;
        static readonly Color Accent = DarkUI.Accent;
        /// Where a row's field starts, and how wide it is.
        const float FieldX = 128, FieldW = 322;

        readonly NotchWindow notch;
        readonly float s;
        readonly Dictionary<string, Panel> pages = new Dictionary<string, Panel>();
        readonly Dictionary<string, Button> tabs = new Dictionary<string, Button>();
        readonly List<KeyValuePair<Item, CheckBox>> itemBoxes = new List<KeyValuePair<Item, CheckBox>>();
        readonly Dictionary<Item, string> itemLabels = new Dictionary<Item, string>();
        readonly ToolTip tips = new ToolTip();

        ComboBox modeBox, displayBox, visualizerBox;
        CheckBox autostartBox, twoRowsBox;
        DarkSlider opacityBar;
        Label opacityValue;
        readonly TextBox[] shortcutBoxes = new TextBox[NotchWindow.ShortcutCount];
        readonly Label[] shortcutNotes = new Label[NotchWindow.ShortcutCount];
        Label modeStatus;
        RadioButton barRadio, ringRadio;
        Button resetButton;
        Screen[] screens = new Screen[0];
        bool loading, recording;
        int recordingWhich;

        public SettingsWindow(NotchWindow notch)
        {
            this.notch = notch;
            s = DeviceDpi / 96f;
            AutoScaleMode = AutoScaleMode.None;
            Text = "WinNotch Settings";
            Icon = NotchWindow.AppIcon();
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Back;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9.75f);
            ClientSize = new Size(S(640), S(668));
            KeyPreview = true;

            var sidebar = new Panel { Dock = DockStyle.Left, Width = S(160), BackColor = Side };
            Controls.Add(sidebar);
            AddTab(sidebar, "general", "General", 0);
            AddTab(sidebar, "content", "Content", 1);
            AddTab(sidebar, "activities", "Activities", 2);
            AddTab(sidebar, "music", "Music", 3);
            AddTab(sidebar, "phone", "Phone", 4);

            BuildGeneral(AddPage("general"));
            BuildContent(AddPage("content"));
            BuildActivities(AddPage("activities"));
            BuildMusic(AddPage("music"));
            BuildPhone(AddPage("phone"));
            ShowPage("general");
            Reload();
        }

        int S(float dip) { return (int)Math.Round(dip * s); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1; // a dark title bar to match (Windows 10 2004+ / 11)
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            Reload();
        }

        /// Closed, it's only hidden: it opens at once the next time.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            ActiveControl = null; // what was typed is kept, a shortcut being recorded isn't
            Hide();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (recording) notch.PauseShortcuts(false);
            base.OnFormClosed(e);
        }

        internal const int PageCount = 5;

        /// Makes a page's controls (Windows' part of them) ahead of the window being shown.
        internal void MakeReady(int index)
        {
            var handle = Handle;
            foreach (Control control in Controls)
                if (index-- == 0 || control.Dock == DockStyle.Left) MakeHandles(control);
        }

        static void MakeHandles(Control control)
        {
            var handle = control.Handle;
            foreach (Control child in control.Controls) MakeHandles(child);
        }

        internal void CenterOn(Screen on)
        {
            StartPosition = FormStartPosition.Manual;
            var area = on.WorkingArea;
            Location = new Point(area.X + Math.Max(0, (area.Width - Width) / 2), area.Y + Math.Max(0, (area.Height - Height) / 2));
        }

        // MARK: Structure

        void AddTab(Panel sidebar, string key, string label, int index)
        {
            var tab = new Button
            {
                Text = label,
                TextAlign = ContentAlignment.MiddleLeft,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                BackColor = Side,
                Bounds = new Rectangle(S(10), S(16) + index * S(40), S(140), S(34)),
                Padding = new Padding(S(10), 0, 0, 0),
                Cursor = Cursors.Hand,
            };
            tab.FlatAppearance.BorderSize = 0;
            tab.FlatAppearance.MouseOverBackColor = Color.FromArgb(40, 40, 40);
            tab.FlatAppearance.MouseDownBackColor = Color.FromArgb(48, 48, 48);
            tab.Click += delegate { ShowPage(key); };
            sidebar.Controls.Add(tab);
            tabs[key] = tab;
        }

        Panel AddPage(string key)
        {
            var page = new Panel { Bounds = new Rectangle(S(160), 0, ClientSize.Width - S(160), ClientSize.Height), BackColor = Back, Visible = false };
            Controls.Add(page);
            pages[key] = page;
            return page;
        }

        internal void ShowPage(string key)
        {
            if (!pages.ContainsKey(key)) key = "general";
            foreach (var pair in pages) pair.Value.Visible = pair.Key == key;
            foreach (var pair in tabs) pair.Value.BackColor = pair.Key == key ? Color.FromArgb(52, 52, 52) : Side;
            ActiveControl = tabs[key]; // or the focus frame sits on another page's tab
        }

        // MARK: General

        void BuildGeneral(Panel page)
        {
            int y = Heading(page, "General", S(22));

            modeBox = Combo(page, "Mode", ref y);
            modeBox.Items.AddRange(new object[]
            {
                "Default (opens when pointed at)",
                "Always open",
                "Always open with charts",
                "Always open with music",
                "Auto (open on the desktop)",
            });
            modeBox.SelectedIndexChanged += delegate
            {
                if (loading) return;
                var modes = new[] { NotchMode.AlwaysBump, NotchMode.AlwaysNotch, NotchMode.AlwaysDetail, NotchMode.AlwaysMusic, NotchMode.Auto };
                notch.ChooseMode(modes[modeBox.SelectedIndex]);
            };

            modeStatus = Label(page, "", S(FieldX - 3), y - S(8));
            modeStatus.ForeColor = Muted;
            y += S(22);

            displayBox = Combo(page, "Display", ref y);
            displayBox.SelectedIndexChanged += delegate
            {
                if (loading || displayBox.SelectedIndex < 0 || displayBox.SelectedIndex >= screens.Length) return;
                notch.ChooseDisplay(screens[displayBox.SelectedIndex].DeviceName);
            };

            ShortcutRow(page, "Modes key", 0, ref y);
            ShortcutRow(page, "Music key", 1, ref y);
            ShortcutRow(page, "Terminal key", 2, ref y);
            y += S(4);

            autostartBox = Check(page, "Launch WinNotch when you sign in", S(FieldX), y);
            autostartBox.CheckedChanged += delegate
            {
                if (!loading) notch.SetAutostart(autostartBox.Checked);
            };
            y += S(28);

            twoRowsBox = Check(page, "Drag items into a second row", S(FieldX), y);
            twoRowsBox.CheckedChanged += delegate { if (!loading) notch.SetTwoRows(twoRowsBox.Checked); };
            y += S(36);

            Label(page, "Opacity", S(24), y + S(4));
            opacityBar = new DarkSlider(s)
            {
                Bounds = new Rectangle(S(FieldX - 8), y, S(268), S(28)),
                Minimum = 30, Maximum = 100, SmallChange = 5, LargeChange = 10,
                AccessibleName = "Opacity",
            };
            opacityValue = Label(page, "", S(394), y + S(4));
            opacityBar.ValueChanged += delegate
            {
                opacityValue.Text = opacityBar.Value + "%";
                if (!loading) notch.SetOpacity(opacityBar.Value);
            };
            page.Controls.Add(opacityBar);
            y += S(40);
            var note = Label(page, "Settings are saved to %APPDATA%\\WinNotch\\settings.ini", S(24), y);
            note.ForeColor = Muted;
        }

        /// A shortcut field: click it and press the keys. 0 cycles the modes, 1 shows the music view.
        void ShortcutRow(Panel page, string label, int which, ref int y)
        {
            Label(page, label, S(24), y + S(4));
            var field = new DarkField(s) { Bounds = new Rectangle(S(FieldX), y, S(196), S(28)), Cursor = Cursors.Hand };
            var box = field.Box;
            box.AccessibleName = label;
            box.ReadOnly = true;
            box.TextAlign = HorizontalAlignment.Center;
            box.Cursor = Cursors.Hand;
            box.ShortcutsEnabled = false;
            box.Enter += delegate
            {
                recording = true;
                recordingWhich = which;
                notch.PauseShortcuts(true);
                box.Text = "Press keys…";
                shortcutNotes[which].Text = "Hold Ctrl and/or Alt and press a key. Backspace turns it off.";
                shortcutNotes[which].ForeColor = Muted;
            };
            box.Leave += delegate
            {
                if (!recording || recordingWhich != which) return;
                recording = false;
                notch.PauseShortcuts(false);
                ShowShortcuts();
            };
            box.KeyDown += (sender, e) => OnShortcutKey(which, e);
            page.Controls.Add(field);
            shortcutBoxes[which] = box;
            var reset = FlatButton(page, "Reset", new Rectangle(S(FieldX + 206), y, S(80), S(28)));
            reset.Click += delegate
            {
                recording = false;
                notch.SetShortcut(which, NotchWindow.DefaultShortcut(which));
                ShowShortcuts();
            };
            y += S(32);
            shortcutNotes[which] = Label(page, "", S(FieldX - 3), y);
            shortcutNotes[which].ForeColor = Muted;
            y += S(54); // room for the note to wrap onto a second line
        }

        void OnShortcutKey(int which, KeyEventArgs e)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            if (e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete)
            {
                recording = false;
                notch.SetShortcut(which, Keys.None);
                ShowShortcuts();
                return;
            }
            Keys keys = e.KeyCode | e.Modifiers;
            if (!Shortcut.IsValid(keys))
            {
                // Still holding modifiers, or a key without Ctrl/Alt: show what's held so far.
                shortcutBoxes[which].Text = ((e.Modifiers & Keys.Control) != 0 ? "Ctrl+" : "")
                    + ((e.Modifiers & Keys.Alt) != 0 ? "Alt+" : "")
                    + ((e.Modifiers & Keys.Shift) != 0 ? "Shift+" : "") + "…";
                return;
            }
            recording = false;
            notch.PauseShortcuts(false); // the other one comes back
            notch.SetShortcut(which, keys); // registers it right away
            ShowShortcuts();
            ActiveControl = null; // done recording
        }

        void ShowShortcuts()
        {
            string[] purpose =
            {
                "Cycles the modes: your default, Always open, with charts, with music.",
                "Shows only the music view, until pressed again.",
                "Opens the quick terminal under the notch; press again or Esc to hide it.",
            };
            for (int which = 0; which < NotchWindow.ShortcutCount; which++)
            {
                if (recording && recordingWhich == which) continue;
                var keys = notch.GetShortcut(which);
                shortcutBoxes[which].Text = Shortcut.Format(keys);
                var note = shortcutNotes[which];
                if (keys == Keys.None)
                {
                    note.Text = "No shortcut.";
                    note.ForeColor = Muted;
                }
                else if (!recording && !notch.ShortcutWorks(which))
                {
                    note.Text = "Another app already uses this. Pick a different one.";
                    note.ForeColor = Color.FromArgb(255, 110, 100);
                }
                else
                {
                    note.Text = purpose[which];
                    note.ForeColor = Muted;
                }
            }
        }

        // MARK: Content

        void BuildContent(Panel page)
        {
            int y = Heading(page, "Content", S(22));
            var intro = Label(page, "What the open notch shows. Long-press a group in the notch to move it.", S(24), y);
            intro.ForeColor = Muted;
            y += intro.Height + S(12);

            int left = S(24), right = S(250);
            int ly = y, ry = y;
            ly = Group(page, "CPU", left, ly, new[] { Item.Cpu, Item.CpuTemp, Item.CpuClock, Item.CpuPower },
                new[] { "Usage", "Temperature", "Clock speed", "Power" });
            ly = Group(page, "Memory", left, ly, new[] { Item.Ram }, new[] { "Usage" });
            ly = Group(page, "GPU", left, ly, new[] { Item.Gpu, Item.GpuTemp, Item.GpuClock, Item.GpuPower, Item.GpuFan },
                new[] { "Usage", "Temperature", "Clock speed", "Power", "Fan speed" });
            ly = Group(page, "Weekly usage", left, ly, new[] { Item.CodexWeek, Item.ClaudeWeek, Item.GeminiWeek }, new[] { "Codex", "Claude Code", "Gemini (Antigravity)" });
            ry = Group(page, "Frame rate", right, ry, new[] { Item.Fps, Item.FpsLow }, new[] { "FPS", "1% low" });
            ry = Group(page, "Other", right, ry, new[] { Item.Media, Item.Network, Item.Disk, Item.Clock, Item.Date, Item.Battery },
                new[] { "Now playing", "Network speed", "Disk activity", "Clock", "Date", "Battery" });

            var meters = Label(page, "METERS", right, ry);
            meters.ForeColor = Muted;
            meters.Font = new Font("Segoe UI", 8f, FontStyle.Bold);
            ry += S(22);
            barRadio = Radio(page, "Bar", right, ry);
            ringRadio = Radio(page, "Ring", right + S(80), ry);
            barRadio.CheckedChanged += delegate { if (!loading && barRadio.Checked) notch.SetMeterStyle(NotchWindow.MeterStyle.Bar); };
            ringRadio.CheckedChanged += delegate { if (!loading && ringRadio.Checked) notch.SetMeterStyle(NotchWindow.MeterStyle.Ring); };
            ry += S(40);


            resetButton = FlatButton(page, "Reset arrangement", new Rectangle(left, ly, S(170), S(30)));
            resetButton.Click += delegate
            {
                notch.ResetArrangement();
                Reload();
            };
        }

        /// A titled column of item checkboxes. Returns the y below it.
        int Group(Panel page, string title, int x, int y, Item[] items, string[] labels)
        {
            var heading = Label(page, title.ToUpperInvariant(), x, y);
            heading.ForeColor = Muted;
            heading.Font = new Font("Segoe UI", 8f, FontStyle.Bold);
            y += S(22);
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                var box = Check(page, labels[i], x, y);
                box.CheckedChanged += delegate
                {
                    if (!loading && box.Checked != notch.Shows(item)) notch.ToggleItem(item);
                };
                itemBoxes.Add(new KeyValuePair<Item, CheckBox>(item, box));
                itemLabels[item] = labels[i];
                y += S(26);
            }
            return y + S(12);
        }

        // MARK: Music

        CheckBox lyricsBox, lyricsHeaderBox;

        void BuildMusic(Panel page)
        {
            int y = Heading(page, "Music", S(22));
            visualizerBox = Combo(page, "Visualizer", ref y);
            visualizerBox.Items.AddRange(new object[] { "Off", "Bars", "Mirror", "Wave", "Dots", "Oscilloscope" });
            visualizerBox.SelectedIndexChanged += delegate
            {
                if (!loading) notch.SetVisualizer((VisualizerStyle)visualizerBox.SelectedIndex);
            };
            var visNote = Label(page, "Shown in the music view and on the Now Playing card. Click it in the music view to try the next style.", S(FieldX - 3), y - S(8));
            visNote.ForeColor = Muted;
            y += visNote.Height + S(16);

            lyricsBox = Check(page, "Show synced lyrics", S(24), y);
            lyricsBox.CheckedChanged += delegate
            {
                if (!loading) notch.SetLyrics(lyricsBox.Checked);
                lyricsHeaderBox.Enabled = lyricsBox.Checked;
            };
            y += S(28);
            var lyricsNote = Label(page, "First in the AMLL database's list of word-timed lyrics, downloaded from GitHub daily (nothing about the song is sent); "
                + "if it isn't there, on lrclib.net, a free lyrics database: its title, artist, album and length are sent there. "
                + "Found lyrics are kept in %APPDATA%\\WinNotch\\lyrics, so a song is only looked up once.", S(44), y);
            lyricsNote.ForeColor = Muted;
            y += lyricsNote.Height + S(12);
            lyricsHeaderBox = Check(page, "Show the current line instead of the title", S(44), y);
            lyricsHeaderBox.CheckedChanged += delegate { if (!loading) notch.SetLyricsInHeader(lyricsHeaderBox.Checked); };
        }

// MARK: Phone

        ComboBox phoneServiceBox;
        TextBox phoneServerBox, phoneTargetBox, phoneTokenBox, phoneSkipBox;
        Label phoneServerLabel, phoneTargetLabel, phoneTokenLabel, phoneSkipLabel, phoneSkipNote, phoneServiceNote, phoneStatus, phonePrivacy;
        CheckBox phoneAwayBox, phoneDetailsBox;
        Button phoneTestButton, phoneCopyButton;
        Timer phoneCheck;
        int phoneTop, phoneTest;

        void BuildPhone(Panel page)
        {
            int y = Heading(page, "Phone", S(22));
            var intro = Label(page, "Passes Windows' notifications on to your phone. Nothing is sent until you pick a service.", S(24), y);
            intro.ForeColor = Muted;
            y += intro.Height + S(14);

            phoneServiceBox = Combo(page, "Service", ref y);
            phoneServiceBox.Items.AddRange(new object[] { "Off", "ntfy (Android, iPhone)", "Bark (iPhone)", "Webhook" });
            phoneServiceBox.SelectedIndexChanged += delegate
            {
                if (loading) return;
                var picked = (PhoneService)phoneServiceBox.SelectedIndex;
                Settings.Set("phoneService", picked.ToString().ToLowerInvariant());
                PhoneRelay.Reload();
                phoneTest++; // a test still on its way was for the other service
                phoneTestButton.Enabled = true;
                loading = true;
                try { LoadPhoneFields(); }
                finally { loading = false; }
                // A topic nobody will guess, ready to type into the phone (saved as it's set).
                if (picked == PhoneService.Ntfy && phoneTargetBox.Text.Length == 0) phoneTargetBox.Text = PhoneRelay.RandomTopic();
                PhoneStatus("", Muted);
                phoneCheck.Start();
            };
            phoneTop = y; // the rest is placed by LayoutPhone, for the service picked

            phoneServiceNote = Label(page, "", S(24), y);
            phoneServiceNote.ForeColor = Muted;
            phoneServerLabel = Label(page, "Server", S(24), y);
            phoneServerBox = TextField(page, "Server", "Server", false);
            phoneTargetLabel = Label(page, "Topic", S(24), y);
            phoneTargetBox = TextField(page, "Topic", "Target", false);
            phoneCopyButton = FlatButton(page, "Copy", new Rectangle(S(FieldX + FieldW - 54), y, S(54), S(28)));
            phoneCopyButton.Click += delegate
            {
                if (phoneTargetBox.Text.Trim().Length == 0) return;
                try { Clipboard.SetText(phoneTargetBox.Text.Trim()); PhoneStatus("Topic copied.", Muted); }
                catch (System.Runtime.InteropServices.ExternalException) { PhoneStatus("Another app is using the clipboard. Try again.", PhoneBad); }
            };
            phoneTokenLabel = Label(page, "Token", S(24), y);
            phoneTokenBox = TextField(page, "Token", "Token", true);

            phoneAwayBox = Check(page, "Only while I'm away (locked, or idle for 5 min)", S(24), y);
            phoneAwayBox.CheckedChanged += delegate { if (!loading) { Settings.Set("phoneOnlyAway", phoneAwayBox.Checked ? "1" : "0"); PhoneRelay.Reload(); } };
            phoneDetailsBox = Check(page, "Include the text, not just the app and title", S(24), y);
            phoneDetailsBox.CheckedChanged += delegate { if (!loading) { Settings.Set("phoneDetails", phoneDetailsBox.Checked ? "1" : "0"); PhoneRelay.Reload(); } };

            phoneSkipLabel = Label(page, "Skip apps", S(24), y);
            phoneSkipBox = TextField(page, "Skip apps", null, false);
            phoneSkipNote = Label(page, "Separated by commas, e.g. Outlook, Teams", S(FieldX - 3), y);
            phoneSkipNote.ForeColor = Muted;

            phoneTestButton = FlatButton(page, "Send a test", new Rectangle(S(24), y, S(130), S(30)));
            phoneStatus = Label(page, "", S(24), y);
            phoneTestButton.Click += delegate
            {
                int test = ++phoneTest;
                phoneTestButton.Enabled = false;
                PhoneStatus("Sending…", Muted);
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    string error = PhoneRelay.SendTest();
                    string problem = error == null ? PhoneRelay.AccessProblem() : null;
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            if (test != phoneTest) return;
                            phoneTestButton.Enabled = true;
                            if (error != null) PhoneStatus(error, PhoneBad);
                            else if (problem != null) PhoneStatus("The test was sent, but real ones won't be yet. " + problem, PhoneBad);
                            else PhoneStatus("Sent. Check your phone.", Color.FromArgb(120, 210, 140));
                        });
                    }
                    catch (InvalidOperationException) { }
                });
            };

            phonePrivacy = Label(page, "", S(24), y);
            phonePrivacy.ForeColor = Muted;

            // Whether Windows lets the notifications be read is known a moment after a service
            // is picked: said here right away, not only after a test.
            phoneCheck = new Timer { Interval = 1200 };
            phoneCheck.Tick += delegate
            {
                phoneCheck.Stop();
                if (PhoneRelay.Problem != null && phoneStatus.Text.Length == 0) PhoneStatus(PhoneRelay.Problem, PhoneBad);
            };
            Disposed += delegate { phoneCheck.Dispose(); };
        }

        static readonly Color PhoneBad = Color.FromArgb(255, 140, 120);

        void PhoneStatus(string text, Color color)
        {
            phoneStatus.ForeColor = color;
            phoneStatus.Text = text;
            LayoutPhone();
        }

        /// A one-line text box at the right of a row's label; saved as it's typed, for the picked
        /// service (part: which of its settings), or for them all (null: the apps to skip).
        TextBox TextField(Panel page, string name, string part, bool secret)
        {
            var field = new DarkField(s) { Bounds = new Rectangle(S(FieldX), 0, S(FieldW), S(28)) };
            var box = field.Box;
            box.AccessibleName = name;
            box.UseSystemPasswordChar = secret;
            box.TextChanged += delegate
            {
                if (loading) return;
                string key = part == null ? "phoneSkip" : PhoneRelay.Key(PhoneRelay.Service, part);
                Settings.Set(key, secret ? PhoneRelay.Protect(box.Text.Trim()) : box.Text.Trim());
                PhoneRelay.Reload();
                if (phoneStatus.Text.Length > 0 && phoneTestButton.Enabled) PhoneStatus("", Muted); // it was about the old text
            };
            page.Controls.Add(field);
            return box;
        }

        void ReloadPhone()
        {
            // Back from Windows' settings, perhaps with the access just granted: try again.
            if (PhoneRelay.Problem != null)
            {
                PhoneRelay.Reload();
                if (phoneTestButton.Enabled) PhoneStatus("", Muted);
                phoneCheck.Start();
            }
            phoneServiceBox.SelectedIndex = (int)PhoneRelay.Service;
            phoneSkipBox.Text = Settings.Get("phoneSkip") ?? "";
            phoneAwayBox.Checked = Settings.Get("phoneOnlyAway") != "0";
            phoneDetailsBox.Checked = Settings.Get("phoneDetails") != "0";
            LoadPhoneFields();
        }

        /// The picked service's own server, topic or key, and token; what its boxes are called.
        void LoadPhoneFields()
        {
            var service = PhoneRelay.Service;
            phoneServerBox.Text = Settings.Get(PhoneRelay.Key(service, "Server")) ?? "";
            phoneTargetBox.Text = Settings.Get(PhoneRelay.Key(service, "Target")) ?? "";
            phoneTokenBox.Text = PhoneRelay.Unprotect(Settings.Get(PhoneRelay.Key(service, "Token")));

            phoneServerLabel.Text = service == PhoneService.Webhook ? "URL" : "Server";
            phoneTargetLabel.Text = phoneTargetBox.AccessibleName = service == PhoneService.Bark ? "Device key" : "Topic";
            phoneServiceNote.Text = new[]
            {
                "Pick a service to see how to set it up.",
                "1. Install the ntfy app on your phone.\n"
                    + "2. In it, tap + and subscribe to the topic below.\n"
                    + "3. Press Send a test: it arrives within seconds.",
                "1. Install Bark on your iPhone and allow notifications.\n"
                    + "2. Copy the key from its address: api.day.app/KEY/...\n"
                    + "3. Paste it below and press Send a test.",
                "Each notification is POSTed to the URL as JSON:\napp, title, body and time.",
            }[(int)service];
            phonePrivacy.Text = service == PhoneService.Ntfy
                ? "On ntfy.sh anyone who knows the topic can read it: keep it long and random. The token is stored encrypted."
                : "The app's name, the title and, if ticked, the text go to this service.";
            // Grey hints in the empty boxes.
            ((CueBox)phoneServerBox).Cue = service == PhoneService.Ntfy ? "ntfy.sh (leave empty)" : service == PhoneService.Bark ? "api.day.app (leave empty)" : "https://...";
            ((CueBox)phoneTargetBox).Cue = service == PhoneService.Bark ? "The key from Bark's address" : "A long, random name";
            ((CueBox)phoneTokenBox).Cue = "Only for your own server";
            ((CueBox)phoneSkipBox).Cue = "None";
            LayoutPhone();
        }

        /// The rows the picked service needs, one below the other.
        void LayoutPhone()
        {
            var service = PhoneRelay.Service;
            bool on = service != PhoneService.Off, topic = service == PhoneService.Ntfy;
            int y = phoneTop - S(6);
            phoneServiceNote.Top = y;
            y += phoneServiceNote.Height + S(12);

            Action<Label, TextBox, bool> row = (label, box, show) =>
            {
                label.Visible = box.Parent.Visible = show;
                if (!show) return;
                label.Top = y + S(4);
                box.Parent.Top = y;
                y += S(36);
            };
            int targetY = y + (service == PhoneService.Webhook ? 0 : S(36));
            row(phoneServerLabel, phoneServerBox, on);
            row(phoneTargetLabel, phoneTargetBox, on && service != PhoneService.Webhook);
            phoneTargetBox.Parent.Width = S(topic ? FieldW - 60 : FieldW);
            phoneCopyButton.Visible = topic;
            phoneCopyButton.Top = targetY;
            row(phoneTokenLabel, phoneTokenBox, topic);
            y += S(4);

            foreach (var c in new Control[] { phoneAwayBox, phoneDetailsBox, phoneSkipNote, phoneTestButton, phoneStatus, phonePrivacy }) c.Visible = on;
            phoneAwayBox.Top = y;
            phoneDetailsBox.Top = y + S(27);
            y += S(64);
            row(phoneSkipLabel, phoneSkipBox, on);
            phoneSkipNote.Top = y - S(5);
            y += phoneSkipNote.Height + S(8);

            phoneTestButton.Top = y;
            // A short answer beside the button; a longer one below it, as wide as the page.
            var one = TextRenderer.MeasureText(phoneStatus.Text, phoneStatus.Font);
            bool beside = one.Width < phoneStatus.Parent.Width - S(166) - S(24);
            phoneStatus.Location = beside ? new Point(S(166), y + S(6)) : new Point(S(24), y + S(38));
            y += S(42);
            if (!beside) y += phoneStatus.Height + S(6);
            phonePrivacy.Top = y;
        }

// MARK: Activities

        readonly List<KeyValuePair<LiveKind, CheckBox>> liveBoxes = new List<KeyValuePair<LiveKind, CheckBox>>();
        CheckBox gpuBackgroundBox;

        void BuildActivities(Panel page)
        {
            int y = Heading(page, "Activities", S(22));
            var intro = Label(page, "Things the notch shows on its own for a moment.", S(24), y);
            intro.ForeColor = Muted;
            y += intro.Height + S(14);

            var kinds = new List<LiveKind> { LiveKind.Volume, LiveKind.Brightness, LiveKind.Media, LiveKind.Charging, LiveKind.Bluetooth, LiveKind.CapsLock, LiveKind.Microphone,
                LiveKind.Privacy, LiveKind.Screenshot };
            var labels = new List<string> { "Volume (point at it to adjust; click it for the mixer)", "Brightness (the laptop's own screen)", "Song changes", "Charger plugged in or out",
                "Bluetooth devices connecting or running low", "Caps Lock", "Microphone muted or unmuted",
                "Camera, microphone or location in use", "Screenshots (drag out, or keep on the shelf)" };
            // Only where Claude Code or Codex is installed.
            if (NotchWindow.AgentsInstalled)
            {
                kinds.Add(LiveKind.Agents);
                labels.Add("Claude Code and Codex at work, and when they finish");
            }
            for (int i = 0; i < kinds.Count; i++)
            {
                var kind = kinds[i];
                var box = Check(page, labels[i], S(24), y);
                box.CheckedChanged += delegate { if (!loading) notch.SetLive(kind, box.Checked); };
                liveBoxes.Add(new KeyValuePair<LiveKind, CheckBox>(kind, box));
                y += S(27);
                if (kind == LiveKind.Volume)
                {
                    var note = Label(page, "Windows shows its own volume popup too; it can't be turned off.", S(44), y - S(4));
                    note.ForeColor = Muted;
                    y += note.Height + S(2);
                }
                if (kind == LiveKind.Agents && AgentHook.ClaudeInstalled)
                {
                    // Claude Code's permission prompts only show through its hooks.
                    var hook = Check(page, "Also when Claude Code asks for permission", S(44), y - S(2));
                    hook.Checked = AgentHook.Installed;
                    hook.CheckedChanged += delegate
                    {
                        if (loading) return;
                        string error = hook.Checked ? AgentHook.Install() : AgentHook.Remove();
                        if (error == null) return;
                        MessageBox.Show(this, "Couldn't change Claude Code's settings: " + error, "WinNotch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        loading = true;
                        hook.Checked = AgentHook.Installed;
                        loading = false;
                    };
                    y += S(25);
                    var note = Label(page, "Adds a hook to Claude Code's settings, for its new sessions.", S(64), y - S(2));
                    note.ForeColor = Muted;
                    y += note.Height + S(4);
                }
            }
            y += S(14);

            gpuBackgroundBox = Check(page, "Watch the GPU in the background", S(24), y);
            gpuBackgroundBox.CheckedChanged += delegate { if (!loading) notch.SetGpuBackground(gpuBackgroundBox.Checked); };
            y += S(28);
            var gpuNote = Label(page, "Records the GPU chart while the notch is closed. This can keep a laptop's GPU awake.", S(44), y);
            gpuNote.ForeColor = Muted;
        }

        // MARK: Reading the notch's state

        internal void UpdateModeStatus()
        {
            modeStatus.Text = notch.AlwaysOpen ? "Clicks pass through it; hold Ctrl to use it."
                : "Push the pointer to the top of the screen.";
        }

        void Reload()
        {
            loading = true;
            try
            {
                var modes = new[] { NotchMode.AlwaysBump, NotchMode.AlwaysNotch, NotchMode.AlwaysDetail, NotchMode.AlwaysMusic, NotchMode.Auto };
                modeBox.SelectedIndex = Array.IndexOf(modes, notch.Mode);
                UpdateModeStatus();

                screens = Screen.AllScreens;
                Array.Sort(screens, (a, b) => NotchWindow.DisplayNumber(a).CompareTo(NotchWindow.DisplayNumber(b)));
                displayBox.Items.Clear();
                string current = notch.CurrentDisplay;
                for (int i = 0; i < screens.Length; i++)
                {
                    var sc = screens[i];
                    displayBox.Items.Add("Display " + NotchWindow.DisplayNumber(sc) + "   " + sc.Bounds.Width + " × " + sc.Bounds.Height + (sc.Primary ? "   (primary)" : ""));
                    if (sc.DeviceName == current) displayBox.SelectedIndex = i;
                }
                displayBox.Enabled = screens.Length > 1;

                twoRowsBox.Checked = notch.TwoRows;
                opacityBar.Value = notch.NotchOpacity;
                opacityValue.Text = notch.NotchOpacity + "%";
                autostartBox.Checked = Autostart.IsOn;
                ShowShortcuts();

                foreach (var pair in itemBoxes)
                {
                    string reason = notch.Unavailable(pair.Key);
                    bool on = notch.Shows(pair.Key);
                    pair.Value.Checked = on;
                    pair.Value.Enabled = reason == null || on;
                    pair.Value.Text = reason == null ? itemLabels[pair.Key] : itemLabels[pair.Key] + "  (not available)";
                    tips.SetToolTip(pair.Value, reason);
                }
                visualizerBox.SelectedIndex = (int)notch.Visualizer;
                lyricsBox.Checked = notch.LyricsOn;
                lyricsHeaderBox.Checked = notch.LyricsInHeader;
                lyricsHeaderBox.Enabled = notch.LyricsOn;
                barRadio.Checked = notch.Meters == NotchWindow.MeterStyle.Bar;
                ringRadio.Checked = notch.Meters == NotchWindow.MeterStyle.Ring;
                resetButton.Enabled = notch.Arranged;

                foreach (var pair in liveBoxes) pair.Value.Checked = (notch.Live & pair.Key) != 0;
                gpuBackgroundBox.Checked = notch.GpuBackground;
                ReloadPhone();
            }
            finally { loading = false; }
        }

        // MARK: Dark controls

        int Heading(Panel page, string text, int y)
        {
            var label = new Label { Text = text, AutoSize = true, Location = new Point(S(22), y), Font = new Font("Segoe UI Semibold", 15f), ForeColor = Color.White };
            page.Controls.Add(label);
            return y + S(50);
        }

/// A label; text longer than the page wraps instead of running off its edge.
        Label Label(Panel page, string text, int x, int y)
        {
            var label = new Label
            {
                Text = text,
                AutoSize = true,
                MaximumSize = new Size(page.Width - x - S(24), 0),
                Location = new Point(x, y),
                ForeColor = Color.White,
                BackColor = Color.Transparent,
            };
            page.Controls.Add(label);
            return label;
        }

        ComboBox Combo(Panel page, string label, ref int y)
        {
            Label(page, label, S(24), y + S(4));
            var box = new DarkCombo(s) { Bounds = new Rectangle(S(FieldX), y, S(FieldW), S(28)), AccessibleName = label };
            page.Controls.Add(box);
            y += S(44);
            return box;
        }

        CheckBox Check(Panel page, string text, int x, int y)
        {
            var box = new DarkCheck(s) { Text = text, AutoSize = true, Location = new Point(x, y), ForeColor = Color.White, Cursor = Cursors.Hand };
            page.Controls.Add(box);
            return box;
        }

        RadioButton Radio(Panel page, string text, int x, int y)
        {
            var radio = new DarkRadio(s) { Text = text, AutoSize = true, Location = new Point(x, y), ForeColor = Color.White, Cursor = Cursors.Hand };
            page.Controls.Add(radio);
            return radio;
        }

        Button FlatButton(Panel page, string text, Rectangle bounds)
        {
            var button = new DarkButton(s) { Text = text, Bounds = bounds, ForeColor = Color.White, Cursor = Cursors.Hand };
            page.Controls.Add(button);
            return button;
        }
    }
}
