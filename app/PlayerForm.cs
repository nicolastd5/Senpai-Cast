using LibVLCSharp.Shared;
using LibVLCSharp.WinForms;

namespace SenpaiCast;

// Player nativo (LibVLC): assiste qualquer arquivo e compara original × melhorado
// lado a lado com playback sincronizado (ou A/B). Janela separada, redimensionável.
sealed class PlayerForm : Form
{
    readonly LibVLC _libvlc;
    readonly List<MediaPlayer> _players = new();
    readonly List<VideoView> _views = new();
    readonly List<Panel> _cells = new();
    readonly TableLayoutPanel _video = new() { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Black };
    readonly TrackBar _seek = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, TickStyle = TickStyle.None };
    readonly Label _time = new() { AutoSize = true, ForeColor = Color.FromArgb(147, 161, 176), Text = "00:00 / 00:00", Margin = new Padding(8, 10, 8, 0) };
    readonly Button _play = new() { Text = "▶", Width = 48 };
    readonly Button _ab = new() { Text = "A/B", Width = 56 };
    readonly Button _full = new() { Text = "⛶", Width = 44 };
    readonly TrackBar _vol = new() { Width = 110, Minimum = 0, Maximum = 100, Value = 80, TickStyle = TickStyle.None };
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    readonly bool _compare;
    int _abState; // 0 = ambos, 1 = original, 2 = melhorado
    bool _dragging, _playing, _fullscreen;
    FormBorderStyle _oldBorder;
    FormWindowState _oldState;

    public PlayerForm((string path, string label)[] files)
    {
        _compare = files.Length >= 2;
        Text = _compare ? "Senpai Cast — Comparar qualidade" : "Senpai Cast — Player";
        ClientSize = new Size(_compare ? 1280 : 960, 720);
        MinimumSize = new Size(720, 480);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(15, 20, 27);
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // No single-file o Assembly.Location é vazio; aponta o libvlc explicitamente.
        var vlcDir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
        if (Directory.Exists(vlcDir)) Core.Initialize(vlcDir); else Core.Initialize();
        _libvlc = new LibVLC("--no-video-title-show", "--quiet");

        for (int i = 0; i < (_compare ? 2 : 1); i++)
        {
            var (path, label) = files[i];
            var cell = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
            var lbl = new Label { Text = label, Dock = DockStyle.Top, Height = 26, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.FromArgb(238, 242, 246), BackColor = Color.FromArgb(26, 34, 45), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
            var vv = new VideoView { Dock = DockStyle.Fill, BackColor = Color.Black };
            var mp = new MediaPlayer(_libvlc);
            vv.MediaPlayer = mp;
            mp.Media = new Media(_libvlc, path, FromType.FromPath);
            mp.Volume = _vol.Value;
            cell.Controls.Add(vv);
            cell.Controls.Add(lbl);
            _cells.Add(cell); _views.Add(vv); _players.Add(mp);
            _video.Controls.Add(cell, i, 0);
        }
        ApplyLayout();

        var controls = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 6, RowCount = 1, Height = 56, Padding = new Padding(10, 8, 10, 8), BackColor = Color.FromArgb(19, 26, 35) };
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        StyleBtn(_play); StyleBtn(_ab); StyleBtn(_full);
        _ab.Visible = _compare;
        controls.Controls.Add(_play, 0, 0);
        controls.Controls.Add(_seek, 1, 0);
        controls.Controls.Add(_time, 2, 0);
        controls.Controls.Add(_ab, 3, 0);
        controls.Controls.Add(_vol, 4, 0);
        controls.Controls.Add(_full, 5, 0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        root.Controls.Add(_video, 0, 0);
        root.Controls.Add(controls, 0, 1);
        Controls.Add(root);

        _play.Click += (_, _) => TogglePlay();
        _ab.Click += (_, _) => { _abState = (_abState + 1) % 3; ApplyLayout(); };
        _full.Click += (_, _) => ToggleFullscreen();
        _seek.Scroll += (_, _) => { _dragging = true; SeekTo(_seek.Value); };
        _seek.MouseUp += (_, _) => _dragging = false;
        _vol.ValueChanged += (_, _) => { foreach (var mp in _players) mp.Volume = _vol.Value; };
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();
        KeyDown += OnKey;
        FormClosing += (_, _) => Cleanup();
        Shown += (_, _) => { foreach (var mp in _players) mp.Play(); _playing = true; _play.Text = "⏸"; };
    }

    void StyleBtn(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Color.FromArgb(42, 53, 67);
        b.BackColor = Color.FromArgb(32, 42, 55);
        b.ForeColor = Color.FromArgb(238, 242, 246);
        b.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
        b.Cursor = Cursors.Hand;
        b.Margin = new Padding(3);
        b.Height = 34;
    }

    void ApplyLayout()
    {
        _video.ColumnStyles.Clear();
        if (!_compare)
        {
            _video.ColumnCount = 1;
            _video.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _cells[0].Visible = true;
            return;
        }
        _video.ColumnCount = 2;
        if (_abState == 0) { _video.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); _video.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); _cells[0].Visible = true; _cells[1].Visible = true; }
        else if (_abState == 1) { _video.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); _video.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0)); _cells[0].Visible = true; _cells[1].Visible = false; }
        else { _video.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0)); _video.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); _cells[0].Visible = false; _cells[1].Visible = true; }
        _ab.Text = _abState switch { 1 => "Só A", 2 => "Só B", _ => "A/B" };
    }

    void TogglePlay()
    {
        if (_playing) { foreach (var mp in _players) mp.SetPause(true); _playing = false; _play.Text = "▶"; }
        else { foreach (var mp in _players) mp.SetPause(false); _playing = true; _play.Text = "⏸"; }
    }

    void SeekTo(int permille)
    {
        var len = _players[0].Length;
        if (len <= 0) return;
        var t = (long)(len * (permille / 1000.0));
        foreach (var mp in _players) mp.Time = t;
    }

    void UpdateTime()
    {
        if (_players.Count == 0) return;
        var mp = _players[0];
        var len = mp.Length;
        var cur = mp.Time;
        if (len > 0 && !_dragging) _seek.Value = Math.Clamp((int)(cur * 1000.0 / len), 0, 1000);
        _time.Text = $"{Fmt(cur)} / {Fmt(len)}";
        if (_playing && !mp.IsPlaying && len > 0 && cur >= len - 300) { _playing = false; _play.Text = "▶"; }
    }

    static string Fmt(long ms)
    {
        if (ms < 0) ms = 0;
        var s = ms / 1000;
        return $"{s / 60}:{s % 60:D2}";
    }

    void ToggleFullscreen()
    {
        if (!_fullscreen) { _oldBorder = FormBorderStyle; _oldState = WindowState; FormBorderStyle = FormBorderStyle.None; WindowState = FormWindowState.Maximized; _fullscreen = true; }
        else { FormBorderStyle = _oldBorder; WindowState = _oldState; _fullscreen = false; }
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space) { TogglePlay(); e.Handled = true; }
        else if (e.KeyCode == Keys.Escape && _fullscreen) ToggleFullscreen();
        else if (e.KeyCode == Keys.F) ToggleFullscreen();
        else if (e.KeyCode == Keys.Left) { foreach (var mp in _players) mp.Time = Math.Max(0, mp.Time - 10000); }
        else if (e.KeyCode == Keys.Right) { foreach (var mp in _players) mp.Time += 10000; }
        else if (e.KeyCode == Keys.A && _compare) { _abState = (_abState + 1) % 3; ApplyLayout(); }
    }

    void Cleanup()
    {
        _timer.Stop();
        foreach (var mp in _players) { try { mp.Stop(); } catch { } mp.Dispose(); }
        foreach (var vv in _views) vv.Dispose();
        _libvlc.Dispose();
    }
}