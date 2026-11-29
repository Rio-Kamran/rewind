using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Rewind
{
    /// <summary>
    /// Rewind's own clip player (opened by Play / double-click in the clip window): the clip on a
    /// black surface, a scrub bar, play/pause, ±5 s, frame steps, Game / Mic switches that mix the
    /// two recorded tracks (Windows' player only ever plays the first), volume, loop, full screen,
    /// and Trim / Show in folder. Keys: Space/K play, ←/→ or J/L ±5 s, , and . one frame,
    /// ↑/↓ volume, M mute, F or double-click full screen, Esc leaves full screen, then closes.
    /// </summary>
    internal sealed class PlayerForm : Form
    {
        // Remembered for the rest of this Rewind run, so switching Mic off sticks between clips.
        private static int s_volume = 100;
        private static readonly HashSet<string> s_tracksOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool s_loop;

        private static readonly Color BarColor = Color.FromArgb(24, 24, 24);
        private static readonly Color ButtonColor = Color.FromArgb(48, 48, 48);

        private readonly ClipInfo _clip;
        private readonly PlayerMedia _media;
        private readonly Action<ClipInfo, IWin32Window> _trim;
        private readonly ClipPlayer _player;
        private readonly VideoSurface _surface = new VideoSurface();
        private readonly SeekBar _seek = new SeekBar();
        private readonly Panel _bar = new Panel();
        private readonly Button _playButton = new Button();
        private readonly Label _time = new Label();
        private readonly TrackBar _volume = new TrackBar();
        private readonly CheckBox _loop = new CheckBox();
        private readonly Button _fullButton = new Button();
        private readonly List<CheckBox> _trackBoxes = new List<CheckBox>();
        private readonly System.Windows.Forms.Timer _tick = new System.Windows.Forms.Timer { Interval = 50 };
        private readonly System.Windows.Forms.Timer _resizeTimer = new System.Windows.Forms.Timer { Interval = 200 };
        private readonly System.Windows.Forms.Timer _scrubTimer = new System.Windows.Forms.Timer { Interval = 70 };
        private readonly System.Windows.Forms.Timer _keySeekTimer = new System.Windows.Forms.Timer { Interval = 70 };
        private double _pendingKeySeek = -1;
        private Point _lastMouse = new Point(int.MinValue, int.MinValue);
        private readonly Stopwatch _idle = Stopwatch.StartNew();
        private double _pendingScrub = -1;
        private bool _wasPlayingBeforeScrub;
        private bool _fullScreen;
        private Rectangle _normalBounds;
        private FormWindowState _normalState;
        private bool _cursorHidden;
        private int _mutedFrom = -1;
        private bool _started;

        public PlayerForm(string ffmpegPath, ClipInfo clip, PlayerMedia media, Action<ClipInfo, IWin32Window> trim)
        {
            if (clip == null) throw new ArgumentNullException("clip");
            if (media == null) throw new ArgumentNullException("media");
            _clip = clip;
            _media = media;
            _trim = trim;
            _player = new ClipPlayer(ffmpegPath, clip.Path, media, _surface.Present);
            try { Build(media); }
            catch
            {
                _player.Dispose(); // gives back the 1 ms timer and the job handle
                throw;
            }
        }

        /// <summary>The clip this window is playing (the clip window closes the player before renaming or deleting it).</summary>
        public string ClipPath
        {
            get { return _clip.Path; }
        }

        private void Build(PlayerMedia media)
        {
            _player.Ended += () => Ui(OnEnded);
            _player.Failed += () => Ui(OnFailed);
            _player.Volume = s_volume / 100.0;

            Text = Path.GetFileNameWithoutExtension(_clip.Path) + " — Rewind";
            BackColor = Color.Black;
            KeyPreview = true;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(560, 380);
            Size = StartSize(media);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { /* default icon */ }

            _surface.Dock = DockStyle.Fill;
            _surface.SetVideoShape(media.Width, media.Height);
            _surface.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) TogglePlay(); };
            _surface.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) { TogglePlay(); ToggleFullScreen(); } };
            _surface.MouseMove += (s, e) => MouseMoved();

            BuildBar();
            Controls.Add(_surface);
            Controls.Add(_bar);

            _tick.Tick += (s, e) => Tick();
            _resizeTimer.Tick += (s, e) => { _resizeTimer.Stop(); _player.Resize(DecodeSize()); };
            _scrubTimer.Tick += (s, e) => FlushScrub();
            _keySeekTimer.Tick += (s, e) => FlushKeySeek();
        }

        /// <summary>Runs `ffmpeg -i` on the clip (about 0.1 s) and reads what the player needs. Throws with ffmpeg's reason when it isn't a playable video.</summary>
        public static PlayerMedia Probe(string ffmpegPath, string clipPath)
        {
            var info = new ProcessStartInfo(ffmpegPath, "-hide_banner -nostdin -i " + FfmpegArgs.Quote(clipPath))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            string output;
            using (var process = Process.Start(info))
            {
                if (process == null) throw new InvalidOperationException("ffmpeg didn't start.");
                var reader = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(10000)) { try { process.Kill(); } catch (InvalidOperationException) { } }
                output = reader.Wait(2000) ? reader.Result : "";
            }
            var media = PlayerPlan.ParseMedia(output);
            if (media == null) throw new InvalidOperationException("ffmpeg found no video in it" + (output.Length > 0 ? ": " + ClipSaver.Tail(output.Trim()) : "."));
            return media;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _started = true;
            _player.Start(DecodeSize(), 0, true);
            _tick.Start();
            Log.Info("player: playing " + _clip.FileName + " (" + _media.Width + "x" + _media.Height + ", " + _media.AudioTracks.Count + " audio tracks)");
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!_started || WindowState == FormWindowState.Minimized) return;
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _tick.Stop();
            _resizeTimer.Stop();
            _scrubTimer.Stop();
            _keySeekTimer.Stop();
            if (_cursorHidden) { Cursor.Show(); _cursorHidden = false; }
            _player.Dispose();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _player.Dispose();
                _tick.Dispose();
                _resizeTimer.Dispose();
                _scrubTimer.Dispose();
                _keySeekTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Woke();
            switch (keyData)
            {
                case Keys.Space:
                case Keys.K:
                    TogglePlay(); return true;
                case Keys.Left:
                case Keys.J:
                    Jump(-5); return true;
                case Keys.Right:
                case Keys.L:
                    Jump(5); return true;
                case Keys.Oemcomma:
                    Step(-1); return true;
                case Keys.OemPeriod:
                    Step(1); return true;
                case Keys.Home:
                    _pendingKeySeek = -1; _player.Seek(0); return true;
                case Keys.Up:
                    _volume.Value = Math.Min(100, _volume.Value + 10); return true;
                case Keys.Down:
                    _volume.Value = Math.Max(0, _volume.Value - 10); return true;
                case Keys.M:
                    ToggleMute(); return true;
                case Keys.F:
                case Keys.F11:
                    ToggleFullScreen(); return true;
                case Keys.Escape:
                    if (_fullScreen) ToggleFullScreen(); else Close();
                    return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---- layout ----

        private void BuildBar()
        {
            _bar.Dock = DockStyle.Bottom;
            _bar.Height = 62;
            _bar.BackColor = BarColor;
            _bar.MouseMove += (s, e) => MouseMoved();

            _seek.Dock = DockStyle.Top;
            _seek.Duration = _media.DurationSeconds;
            _seek.ScrubStarted += () =>
            {
                _wasPlayingBeforeScrub = _player.Playing;
                _player.Pause();
            };
            _seek.Scrub += seconds => { _pendingScrub = seconds; _scrubTimer.Start(); UpdateTime(seconds); };
            _seek.Committed += seconds =>
            {
                _scrubTimer.Stop();
                _pendingScrub = -1;
                _player.Seek(seconds, _wasPlayingBeforeScrub);
                UpdatePlayButton();
            };

            var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(6, 2, 6, 0), BackColor = BarColor };
            Dark(_playButton, "❚❚  Pause", (s, e) => TogglePlay());
            _playButton.Width = 92;
            var back = new Button();
            Dark(back, "« 5 s", (s, e) => Jump(-5));
            var forward = new Button();
            Dark(forward, "5 s »", (s, e) => Jump(5));
            _time.AutoSize = true;
            _time.ForeColor = Color.Gainsboro;
            _time.Font = new Font("Segoe UI", 10f);
            _time.Margin = new Padding(10, 8, 16, 0);
            UpdateTime(0);
            row.Controls.AddRange(new Control[] { _playButton, back, forward, _time });

            for (var i = 0; i < _media.AudioTracks.Count; i++)
            {
                var index = i;
                var name = _media.AudioTracks[i];
                var box = new CheckBox
                {
                    Text = name,
                    Checked = !s_tracksOff.Contains(name),
                    AutoSize = true,
                    ForeColor = Color.Gainsboro,
                    Margin = new Padding(4, 8, 4, 0),
                    TabStop = false
                };
                if (!box.Checked) _player.SetTrack(index, false); // before Start, so no restart happens
                box.CheckedChanged += (s, e) =>
                {
                    if (box.Checked) s_tracksOff.Remove(name); else s_tracksOff.Add(name);
                    _player.SetTrack(index, box.Checked);
                };
                _trackBoxes.Add(box);
                row.Controls.Add(box);
            }
            if (_media.AudioTracks.Count == 0)
                row.Controls.Add(new Label { Text = "no sound", AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(4, 8, 4, 0) });

            var volumeLabel = new Label { Text = "Volume", AutoSize = true, ForeColor = Color.Gainsboro, Margin = new Padding(12, 8, 0, 0) };
            _volume.Minimum = 0;
            _volume.Maximum = 100;
            _volume.TickStyle = TickStyle.None;
            _volume.Width = 110;
            _volume.Value = s_volume;
            _volume.TabStop = false;
            _volume.Margin = new Padding(0, 4, 8, 0);
            _volume.BackColor = BarColor;
            _volume.ValueChanged += (s, e) =>
            {
                s_volume = _volume.Value;
                _player.Volume = _volume.Value / 100.0;
                if (_volume.Value > 0) _mutedFrom = -1;
            };

            _loop.Text = "Loop";
            _loop.Checked = s_loop;
            _loop.AutoSize = true;
            _loop.ForeColor = Color.Gainsboro;
            _loop.Margin = new Padding(4, 8, 12, 0);
            _loop.TabStop = false;
            _loop.CheckedChanged += (s, e) => s_loop = _loop.Checked;

            var trim = new Button();
            Dark(trim, "Trim / GIF…", (s, e) => Trim());
            trim.Enabled = _trim != null;
            var show = new Button();
            Dark(show, "Show in folder", (s, e) => ShowInFolder());
            Dark(_fullButton, "Full screen", (s, e) => ToggleFullScreen());
            row.Controls.AddRange(new Control[] { volumeLabel, _volume, _loop, trim, show, _fullButton });

            _bar.Controls.Add(row);
            _bar.Controls.Add(_seek);
        }

        private static void Dark(Button button, string text, EventHandler onClick)
        {
            button.Text = text;
            button.AutoSize = true;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = ButtonColor;
            button.ForeColor = Color.White;
            button.Margin = new Padding(3, 3, 3, 0);
            button.TabStop = false;
            button.Click += onClick;
        }

        /// <summary>The clip at 1:1 if it fits, else ~75 % of the screen with the clip's shape, plus the bar.</summary>
        private static Size StartSize(PlayerMedia media)
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            var fit = PlayerPlan.Fit(media.Width, media.Height,
                Math.Min(media.Width, (int)(area.Width * 0.75)), Math.Min(media.Height, (int)(area.Height * 0.75) - 62));
            if (fit.IsEmpty) return new Size(1280, 780);
            return new Size(Math.Max(560, fit.Width + 16), Math.Max(380, fit.Height + 62 + 39));
        }

        // ---- playback ----

        private Size DecodeSize()
        {
            var box = _fullScreen ? ClientSize : _surface.ClientSize;
            return PlayerPlan.DecodeSize(_media.Width, _media.Height, box.Width, box.Height);
        }

        private void TogglePlay()
        {
            _player.TogglePlay();
            UpdatePlayButton();
        }

        /// <summary>±N seconds. Held keys repeat ~30 times a second: they add up here and one seek goes out every 70 ms.</summary>
        private void Jump(double seconds)
        {
            QueueKeySeek(seconds);
        }

        /// <summary>One frame forward or back; pauses first, like every player's , and . keys.</summary>
        private void Step(int frames)
        {
            _player.Pause();
            UpdatePlayButton();
            QueueKeySeek(frames / Math.Max(1, _media.Fps));
        }

        private void QueueKeySeek(double by)
        {
            var from = _pendingKeySeek >= 0 ? _pendingKeySeek : _player.Position;
            _pendingKeySeek = PlayerPlan.ClampSeek(from + by, _media.DurationSeconds, _media.Fps);
            UpdateTime(_pendingKeySeek);
            _seek.Position = _pendingKeySeek;
            if (!_keySeekTimer.Enabled) { FlushKeySeek(); _keySeekTimer.Start(); } // the first press goes at once
        }

        private void FlushKeySeek()
        {
            if (_pendingKeySeek < 0) { _keySeekTimer.Stop(); return; }
            _player.Seek(_pendingKeySeek);
            _pendingKeySeek = -1;
        }

        private void ToggleMute()
        {
            if (_volume.Value > 0) { _mutedFrom = _volume.Value; _volume.Value = 0; }
            else _volume.Value = _mutedFrom > 0 ? _mutedFrom : 100;
        }

        private void FlushScrub()
        {
            _scrubTimer.Stop();
            if (_pendingScrub < 0) return;
            _player.Seek(_pendingScrub); // paused, so this decodes and shows just the frame under the mouse
            _pendingScrub = -1;
        }

        private void OnFailed()
        {
            if (IsDisposed) return;
            UpdatePlayButton();
            _time.Text = "Couldn't play from here (see rewind.log)";
        }

        private void OnEnded()
        {
            if (IsDisposed) return;
            if (_loop.Checked) { _player.Start(DecodeSize(), 0, true); }
            UpdatePlayButton();
            Tick();
        }

        private void Tick()
        {
            UpdatePlayButton();
            if (!_seek.Dragging && _pendingKeySeek < 0)
            {
                var at = _player.Position;
                _seek.Position = at;
                UpdateTime(at);
            }
            // Full screen: the bar and pointer tuck away after 2.5 s without the mouse moving.
            if (_fullScreen && _player.Playing && _idle.ElapsedMilliseconds > 2500 && ActiveForm == this
                && Bounds.Contains(Cursor.Position) && !_bar.ClientRectangle.Contains(_bar.PointToClient(Cursor.Position)))
            {
                if (_bar.Visible) _bar.Visible = false;
                if (!_cursorHidden) { Cursor.Hide(); _cursorHidden = true; }
            }
        }

        /// <summary>
        /// Windows sends a fake mouse move whenever something under a still pointer changes (the bar
        /// hiding resizes the picture), which would bring the bar straight back; only a real move counts.
        /// </summary>
        private void MouseMoved()
        {
            var at = Cursor.Position;
            if (at == _lastMouse) return;
            _lastMouse = at;
            Woke();
        }

        private void Woke()
        {
            _idle.Restart();
            if (!_bar.Visible) _bar.Visible = true;
            if (_cursorHidden) { Cursor.Show(); _cursorHidden = false; }
        }

        private void UpdatePlayButton()
        {
            var text = _player.Playing ? "❚❚  Pause" : "▶  Play";
            if (_playButton.Text != text) _playButton.Text = text;
        }

        private void UpdateTime(double seconds)
        {
            _time.Text = PlayerPlan.Clock(seconds) + " / " + PlayerPlan.Clock(_media.DurationSeconds);
        }

        private void ToggleFullScreen()
        {
            SuspendLayout();
            if (!_fullScreen)
            {
                _normalState = WindowState;
                if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
                _normalBounds = Bounds;
                FormBorderStyle = FormBorderStyle.None;
                Bounds = Screen.FromControl(this).Bounds;
                _fullButton.Text = "Exit full screen";
                _fullScreen = true;
            }
            else
            {
                _fullScreen = false;
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = _normalBounds;
                WindowState = _normalState;
                _fullButton.Text = "Full screen";
                Woke();
            }
            ResumeLayout(true);
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }

        private void Trim()
        {
            if (_trim == null) return;
            _player.Pause();
            UpdatePlayButton();
            if (_fullScreen) ToggleFullScreen();
            _trim(_clip, this);
        }

        private void ShowInFolder()
        {
            try { Process.Start("explorer.exe", Shell.SelectInExplorerArgs(_clip.Path)); }
            catch (Exception error) { MessageBox.Show(this, "Couldn't open the folder: " + error.Message, "Rewind"); }
        }

        private void Ui(Action action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { /* closing */ }
        }
    }
}
