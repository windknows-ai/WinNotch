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
        static readonly Color Back = Color.FromArgb(32, 32, 32);
        static readonly Color Side = Color.FromArgb(24, 24, 24);
        static readonly Color Field = Color.FromArgb(48, 48, 48);
        static readonly Color Edge = Color.FromArgb(78, 78, 78);
        static readonly Color Muted = Color.FromArgb(160, 160, 160);
        static readonly Color Accent = Color.FromArgb(70, 155, 255);

        readonly NotchWindow notch;
        readonly float s;
        readonly Dictionary<string, Panel> pages = new Dictionary<string, Panel>();
        readonly Dictionary<string, Button> tabs = new Dictionary<string, Button>();
        readonly List<KeyValuePair<Item, CheckBox>> itemBoxes = new List<KeyValuePair<Item, CheckBox>>();
        readonly Dictionary<Item, string> itemLabels = new Dictionary<Item, string>();
        readonly ToolTip tips = new ToolTip();

        ComboBox modeBox, displayBox, visualizerBox;
        CheckBox autostartBox, twoRowsBox;
        TrackBar opacityBar;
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

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (recording) notch.PauseShortcuts(false);
            base.OnFormClosed(e);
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
        }

        // MARK: General

        void BuildGeneral(Panel page)
        {
            int y = Heading(page, "General", S(22));

            modeBox = Combo(page, "Default", ref y);
            modeBox.Items.AddRange(new object[]
            {
                "Default — opens when you point at it",
                "Always open",
                "Always open with charts",
                "Always open with music",
                "Auto — notch on the desktop, bump over windows",
            });
            modeBox.SelectedIndexChanged += delegate
            {
                if (loading) return;
                var modes = new[] { NotchMode.AlwaysBump, NotchMode.AlwaysNotch, NotchMode.AlwaysDetail, NotchMode.AlwaysMusic, NotchMode.Auto };
                notch.ChooseMode(modes[modeBox.SelectedIndex]);
            };

            modeStatus = Label(page, "", S(120), y - S(10));
            modeStatus.ForeColor = Accent;
            y += S(18);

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

            autostartBox = Check(page, "Launch WinNotch when you sign in", S(120), y);
            autostartBox.CheckedChanged += delegate
            {
                if (!loading) notch.SetAutostart(autostartBox.Checked);
            };
            y += S(44);

            twoRowsBox = Check(page, "Drag items into a second row", S(120), y);
            twoRowsBox.CheckedChanged += delegate { if (!loading) notch.SetTwoRows(twoRowsBox.Checked); };
            y += S(34);

            Label(page, "Opacity", S(24), y + S(4));
            opacityBar = new TrackBar
            {
                Bounds = new Rectangle(S(112), y, S(260), S(30)),
                Minimum = 30, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10,
                BackColor = Back, AutoSize = false,
            };
            opacityValue = Label(page, "", S(380), y + S(4));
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
            var box = new TextBox
            {
                Bounds = new Rectangle(S(120), y, S(200), S(28)),
                ReadOnly = true,
                BackColor = Field,
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                TextAlign = HorizontalAlignment.Center,
                Cursor = Cursors.Hand,
                ShortcutsEnabled = false,
            };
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
            page.Controls.Add(box);
            shortcutBoxes[which] = box;
            var reset = FlatButton(page, "Reset", new Rectangle(S(330), y, S(80), S(28)));
            reset.Click += delegate
            {
                recording = false;
                notch.SetShortcut(which, NotchWindow.DefaultShortcut(which));
                ShowShortcuts();
            };
            y += S(32);
            shortcutNotes[which] = Label(page, "", S(120), y);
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
            var visNote = Label(page, "Shown in the music view and on the Now Playing card. Click it in the music view to try the next style.", S(120), y - S(12));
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
            lyricsHeaderBox = Check(page, "Show the current line in place of the title in the notch", S(44), y);
            lyricsHeaderBox.CheckedChanged += delegate { if (!loading) notch.SetLyricsInHeader(lyricsHeaderBox.Checked); };
        }

// MARK: Phone

        ComboBox phoneServiceBox;
        TextBox phoneServerBox, phoneTargetBox, phoneTokenBox, phoneSkipBox;
        Label phoneServerLabel, phoneTargetLabel, phoneTokenLabel, phoneServiceNote, phoneStatus;
        CheckBox phoneAwayBox, phoneDetailsBox;
        Button phoneTestButton;

        void BuildPhone(Panel page)
        {
            int y = Heading(page, "Phone", S(22));
            var intro = Label(page, "Passes the notifications Windows shows at the bottom right on to your phone. Nothing is sent until you pick a service.", S(24), y);
            intro.ForeColor = Muted;
            y += intro.Height + S(16);

            phoneServiceBox = Combo(page, "Service", ref y);
            phoneServiceBox.Items.AddRange(new object[] { "Off", "ntfy  (Android, iPhone)", "Bark  (iPhone)", "Webhook" });
            phoneServiceBox.SelectedIndexChanged += delegate
            {
                if (loading) return;
                var picked = (PhoneService)phoneServiceBox.SelectedIndex;
                Settings.Set("phoneService", picked.ToString().ToLowerInvariant());
                PhoneRelay.Reload();
                UpdatePhoneFields();
                // A topic nobody will guess, ready to type into the phone (saved as it's set).
                if (picked == PhoneService.Ntfy && phoneTargetBox.Text.Trim().Length == 0) phoneTargetBox.Text = PhoneRelay.RandomTopic();
            };
            // How to set up the picked service, step by step.
            phoneServiceNote = Label(page, "", S(24), y - S(6));
            phoneServiceNote.ForeColor = Muted;
            y += S(66);

            phoneServerLabel = Label(page, "Server", S(24), y + S(3));
            phoneServerBox = TextField(page, y, "phoneServer", false);
            y += S(38);
            phoneTargetLabel = Label(page, "Topic", S(24), y + S(3));
            phoneTargetBox = TextField(page, y, "phoneTarget", false);
            y += S(38);
            phoneTokenLabel = Label(page, "Token", S(24), y + S(3));
            phoneTokenBox = TextField(page, y, "phoneToken", true);
            y += S(42);

            phoneAwayBox = Check(page, "Only while I'm away: locked, or no input for 5 minutes", S(24), y);
            phoneAwayBox.CheckedChanged += delegate { if (!loading) { Settings.Set("phoneOnlyAway", phoneAwayBox.Checked ? "1" : "0"); PhoneRelay.Reload(); } };
            y += S(28);
            phoneDetailsBox = Check(page, "Include the message text, not just the app and the title", S(24), y);
            phoneDetailsBox.CheckedChanged += delegate { if (!loading) { Settings.Set("phoneDetails", phoneDetailsBox.Checked ? "1" : "0"); PhoneRelay.Reload(); } };
            y += S(38);

            Label(page, "Skip apps", S(24), y + S(3));
            phoneSkipBox = TextField(page, y, "phoneSkip", false);
            y += S(30);
            var skipNote = Label(page, "Separated by commas, e.g. Outlook, Teams", S(120), y);
            skipNote.ForeColor = Muted;
            y += skipNote.Height + S(16);

            phoneTestButton = FlatButton(page, "Send a test", new Rectangle(S(24), y, S(130), S(30)));
            phoneStatus = Label(page, "", S(166), y + S(6));
            phoneStatus.ForeColor = Muted;
            phoneTestButton.Click += delegate
            {
                phoneTestButton.Enabled = false;
                phoneStatus.ForeColor = Muted;
                phoneStatus.Text = "Sending…";
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    string error = PhoneRelay.SendTest();
                    string problem = error == null ? PhoneRelay.AccessProblem() : null;
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            phoneTestButton.Enabled = true;
                            phoneStatus.ForeColor = error == null && problem == null ? Color.FromArgb(120, 210, 140) : Color.FromArgb(255, 140, 120);
                            phoneStatus.Text = error ?? (problem == null ? "Sent. Check your phone." : "Sent, but " + problem);
                        });
                    }
                    catch (InvalidOperationException) { }
                });
            };
            y += S(46);

            var privacy = Label(page, "Sends the app's name, the title and, if ticked, the text to the service you pick. "
                + "On ntfy.sh anyone who knows a topic can read it: make it long and random. The token is stored encrypted.", S(24), y);
            privacy.ForeColor = Muted;
        }

        /// A one-line text box at the right of a row's label; saved to Settings as it's typed.
        TextBox TextField(Panel page, int y, string key, bool secret)
        {
            var box = new TextBox
            {
                Bounds = new Rectangle(S(120), y, S(330), S(26)),
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Field,
                ForeColor = Color.White,
                UseSystemPasswordChar = secret,
            };
            box.TextChanged += delegate
            {
                if (loading) return;
                Settings.Set(key, secret ? PhoneRelay.Protect(box.Text) : box.Text.Trim());
                PhoneRelay.Reload();
            };
            page.Controls.Add(box);
            return box;
        }

        void ReloadPhone()
        {
            phoneServiceBox.SelectedIndex = (int)PhoneRelay.Service;
            phoneServerBox.Text = Settings.Get("phoneServer") ?? "";
            phoneTargetBox.Text = Settings.Get("phoneTarget") ?? "";
            phoneTokenBox.Text = PhoneRelay.Unprotect(Settings.Get("phoneToken"));
            phoneSkipBox.Text = Settings.Get("phoneSkip") ?? "";
            phoneAwayBox.Checked = Settings.Get("phoneOnlyAway") != "0";
            phoneDetailsBox.Checked = Settings.Get("phoneDetails") != "0";
            UpdatePhoneFields();
        }

        /// Which boxes the picked service uses, and what they're called.
        void UpdatePhoneFields()
        {
            var service = (PhoneService)Math.Max(0, phoneServiceBox.SelectedIndex);
            bool on = service != PhoneService.Off;
            phoneServerLabel.Text = service == PhoneService.Webhook ? "URL" : "Server";
            phoneTargetLabel.Text = service == PhoneService.Bark ? "Device key" : "Topic";
            phoneTargetLabel.Visible = phoneTargetBox.Visible = service != PhoneService.Webhook;
            phoneTokenLabel.Visible = phoneTokenBox.Visible = service == PhoneService.Ntfy;
            foreach (Control c in new Control[] { phoneServerBox, phoneTargetBox, phoneTokenBox, phoneSkipBox, phoneAwayBox, phoneDetailsBox, phoneTestButton })
                c.Enabled = on;
            string[] notes =
            {
                "Pick a service to see how to set it up.",
                "1. Install the ntfy app on your phone.\n"
                    + "2. In it, tap + and subscribe to the Topic below.\n"
                    + "3. Press Send a test: it should arrive in seconds.",
                "1. Install Bark on your iPhone; allow notifications.\n"
                    + "2. Copy the key from its address: api.day.app/KEY/...\n"
                    + "3. Paste it as the Device key below; Send a test.",
                "Each notification is POSTed to the URL as JSON: app, title, body, time.",
            };
            phoneServiceNote.Text = notes[(int)service];
            // Grey hints in the empty boxes.
            Cue(phoneServerBox, service == PhoneService.Ntfy ? "ntfy.sh (leave empty)" : service == PhoneService.Bark ? "api.day.app (leave empty)" : "https://...");
            Cue(phoneTokenBox, "Only for your own server");
            Cue(phoneSkipBox, "None");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, string lParam);

        /// A grey hint shown while the box is empty (EM_SETCUEBANNER).
        static void Cue(TextBox box, string hint)
        {
            SendMessage(box.Handle, 0x1501, IntPtr.Zero, hint);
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
                "Bluetooth devices connecting, and their battery running low", "Caps Lock", "Microphone muted or unmuted",
                "Camera, microphone or location in use (a dot while it is)", "Screenshots (drag them out, or keep them on the shelf)" };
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
            gpuBackgroundBox.Font = new Font("Segoe UI Semibold", 9.75f);
            gpuBackgroundBox.CheckedChanged += delegate { if (!loading) notch.SetGpuBackground(gpuBackgroundBox.Checked); };
            y += S(28);
            var gpuNote = Label(page, "Records the GPU chart while the notch is closed. This can keep a laptop's GPU awake.", S(44), y);
            gpuNote.ForeColor = Muted;
        }

        // MARK: Reading the notch's state

        internal void UpdateModeStatus()
        {
            modeStatus.Text = notch.AlwaysOpen ? "Clicks pass through the notch; hold Ctrl to use it." : "";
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
            var box = new ComboBox
            {
                Bounds = new Rectangle(S(120), y, S(330), S(28)),
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.Flat,
                BackColor = Field,
                ForeColor = Color.White,
            };
            page.Controls.Add(box);
            y += S(44);
            return box;
        }

        CheckBox Check(Panel page, string text, int x, int y)
        {
            var box = new CheckBox { Text = text, AutoSize = true, Location = new Point(x, y), FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand };
            box.FlatAppearance.BorderColor = Edge;
            box.FlatAppearance.CheckedBackColor = Accent;
            page.Controls.Add(box);
            return box;
        }

        RadioButton Radio(Panel page, string text, int x, int y)
        {
            var radio = new RadioButton { Text = text, AutoSize = true, Location = new Point(x, y), FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand };
            radio.FlatAppearance.BorderColor = Edge;
            radio.FlatAppearance.CheckedBackColor = Accent;
            page.Controls.Add(radio);
            return radio;
        }

        Button FlatButton(Panel page, string text, Rectangle bounds)
        {
            var button = new Button { Text = text, Bounds = bounds, FlatStyle = FlatStyle.Flat, BackColor = Field, ForeColor = Color.White, Cursor = Cursors.Hand };
            button.FlatAppearance.BorderColor = Edge;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 60, 60);
            page.Controls.Add(button);
            return button;
        }
    }
}
