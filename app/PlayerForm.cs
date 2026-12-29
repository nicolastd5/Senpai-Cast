using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using LibVLCSharp.Shared;
using LibVLCSharp.WinForms;

namespace SenpaiCast;

// Player nativo (LibVLC): assiste arquivos e o que ainda está sendo melhorado (link http do
// servidor), e compara original × melhorado lado a lado. Em tela cheia, a barra flutua e some.
sealed class PlayerForm : Form
{
    static readonly Color Bg = Color.FromArgb(26, 26, 28), Ink = Color.FromArgb(243, 243, 244), Dim = Color.FromArgb(173, 173, 181);
    const string PlayIcon = "\uE768", PauseIcon = "\uE769", FullIcon = "\uE740", WindowIcon = "\uE73F", VolIcon = "\uE767", MuteIcon = "\uE74F";
    const int BarHeight = 64;

    readonly LibVLC _libvlc;
    readonly List<MediaPlayer> _players = new();
    readonly List<VideoView> _views = new();
    readonly List<Panel> _cells = new();
    readonly List<Label> _labels = new();
    readonly TableLayoutPanel _video = new() { ColumnCount = 2, RowCount = 1, BackColor = Color.Black };
    readonly TableLayoutPanel _bar = new() { RowCount = 1, Height = BarHeight, Padding = new Padding(10, 12, 10, 12), BackColor = Bg };
    readonly Slider _seek = new() { Dock = DockStyle.Fill, AccessibleName = L.T("Posição do vídeo", "Video position") };
    readonly Slider _vol = new() { Dock = DockStyle.Fill, Value = 0.8, AccessibleName = "Volume" };
    readonly Label _time = new() { AutoSize = true, Anchor = AnchorStyles.None, ForeColor = Dim, Font = new Font("Segoe UI", 9.5f), Text = "0:00 / 0:00", Margin = new Padding(8, 0, 8, 0) };
    readonly Button _play, _mute, _ab, _full;
    readonly ToolTip _tips = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 200 };
    readonly bool _compare;
    readonly string? _readyUrl; // ainda sendo melhorado: onde perguntar até onde já dá para ir
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    double? _ready; // segundos já melhorados; null = vídeo inteiro
    bool _asking;
    int _abState; // 0 = ambos, 1 = original, 2 = melhorado
    bool _playing, _fullscreen, _muted, _cursorHidden;
    Rectangle _oldBounds;
    FormWindowState _oldState;
    Point _lastMouse;
    long _movedAt;

    public PlayerForm((string path, string label)[] files)
    {
        _compare = files.Length >= 2;
        Text = _compare ? L.T("Comparar qualidade - Senpai Cast", "Compare quality - Senpai Cast") : $"{files[0].label} - Senpai Cast";
        ClientSize = new Size(_compare ? 1280 : 1060, _compare ? 720 : 660);
        MinimumSize = new Size(720, 480);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // No single-file o Assembly.Location é vazio; aponta o libvlc explicitamente.
        var vlcDir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
        if (Directory.Exists(vlcDir)) Core.Initialize(vlcDir); else Core.Initialize();
        _libvlc = new LibVLC("--no-video-title-show", "--quiet");

        for (int i = 0; i < (_compare ? 2 : 1); i++)
        {
            var (path, label) = files[i];
            var live = path.StartsWith("http://", StringComparison.Ordinal);
            if (live) { _readyUrl = path.Replace("index.m3u8", "ready"); _ready = 0; }
            var cell = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, Margin = Padding.Empty };
            var vv = new VideoView { Dock = DockStyle.Fill, BackColor = Color.Black };
            // Sem isto o VLC fica com o mouse e o teclado, e a janela não percebe os cliques.
            var mp = new MediaPlayer(_libvlc) { EnableMouseInput = false, EnableKeyInput = false };
            vv.MediaPlayer = mp;
            using (var media = new Media(_libvlc, path, live ? FromType.FromLocation : FromType.FromPath)) mp.Media = media;
            mp.Volume = 80;
            vv.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) TogglePlay(); };
            vv.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) { TogglePlay(); ToggleFullscreen(); } };
            cell.Controls.Add(vv);
            if (_compare)
            {
                var lbl = new Label { Text = label, Dock = DockStyle.Top, Height = 28, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Ink, BackColor = Bg, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
                cell.Controls.Add(lbl);
                _labels.Add(lbl);
            }
            _cells.Add(cell); _views.Add(vv); _players.Add(mp);
            _video.Controls.Add(cell, i, 0);
        }
        _video.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _play = Btn(PauseIcon, L.T("Pausar (espaço)", "Pause (space)"), TogglePlay);
        var back = Btn("−10 s", L.T("Voltar 10 segundos (seta para a esquerda)", "Back 10 seconds (left arrow)"), () => Jump(-10), 64);
        var next = Btn("+10 s", L.T("Avançar 10 segundos (seta para a direita)", "Forward 10 seconds (right arrow)"), () => Jump(10), 64);
        _mute = Btn(VolIcon, L.T("Sem som (M)", "Mute (M)"), ToggleMute);
        _ab = Btn("A/B", L.T("Alternar entre os dois e só um (A)", "Switch between both and just one (A)"), ToggleAb, 64);
        foreach (var b in new[] { back, next, _ab }) b.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        _full = Btn(FullIcon, L.T("Tela cheia (F ou dois cliques)", "Full screen (F or double click)"), ToggleFullscreen);
        _ab.Visible = _compare;

        void Add(Control c, SizeType type = SizeType.AutoSize, float size = 0) { _bar.ColumnStyles.Add(new ColumnStyle(type, size)); _bar.Controls.Add(c, _bar.ColumnCount++, 0); }
        _bar.ColumnCount = 0;
        _bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Add(back); Add(_play); Add(next);
        Add(_seek, SizeType.Percent, 100);
        Add(_time); Add(_ab); Add(_mute);
        Add(_vol, SizeType.Absolute, 110);
        Add(_full);

        Controls.Add(_bar); // antes do vídeo: fica por cima quando flutua
        Controls.Add(_video);
        ApplyLayout();

        _seek.Moved += SeekTo;
        _vol.Moved += v => { SetVolume(v); };
        MouseWheel += (_, e) => SetVolume(_vol.Value + Math.Sign(e.Delta) * 0.05);
        _timer.Tick += (_, _) => Tick();
        KeyDown += OnKey;
        FormClosing += (_, _) => Cleanup();
        Shown += (_, _) => { foreach (var mp in _players) mp.Play(); _playing = true; _timer.Start(); _views[0].Focus(); };
    }

    Button Btn(string icon, string tip, Action click, int width = 44)
    {
        var b = new IconButton { Text = icon, Width = width, Height = 40, Margin = new Padding(2, 0, 2, 0), FlatStyle = FlatStyle.Flat, BackColor = Bg, ForeColor = Ink, Font = new Font("Segoe MDL2 Assets", 12f), Cursor = Cursors.Hand, AccessibleName = tip, TabStop = false };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(61, 61, 66);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(50, 50, 54);
        b.Click += (_, _) => click();
        _tips.SetToolTip(b, tip);
        return b;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // barra de título escura
    }

    protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); PlaceBars(); }

    // Na janela, a barra fica embaixo do vídeo; em tela cheia o vídeo ocupa tudo e ela flutua por cima.
    void PlaceBars()
    {
        if (_full == null) return;
        _bar.SetBounds(0, ClientSize.Height - BarHeight, ClientSize.Width, BarHeight);
        _video.SetBounds(0, 0, ClientSize.Width, _fullscreen ? ClientSize.Height : ClientSize.Height - BarHeight);
    }

    void ApplyLayout()
    {
        _video.ColumnStyles.Clear();
        _video.ColumnCount = _cells.Count;
        for (int i = 0; i < _cells.Count; i++)
        {
            _cells[i].Visible = _abState == 0 || _abState == i + 1;
            _video.ColumnStyles.Add(_cells[i].Visible ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.Absolute, 0));
        }
        _ab.Text = _abState switch { 1 => L.T("Só A", "A only"), 2 => L.T("Só B", "B only"), _ => "A/B" };
    }

    void ToggleAb() { _abState = (_abState + 1) % 3; ApplyLayout(); }

    void TogglePlay()
    {
        _playing = !_playing;
        foreach (var mp in _players)
        {
            if (_playing && mp.State == VLCState.Ended) { mp.Stop(); mp.Play(); } // acabou: começa de novo
            else mp.SetPause(!_playing);
        }
    }

    void ToggleMute() { _muted = !_muted; SetVolume(_vol.Value, keepMute: true); }

    void SetVolume(double v, bool keepMute = false)
    {
        if (!keepMute) _muted = false;
        _vol.Value = Math.Clamp(v, 0, 1);
        foreach (var mp in _players) mp.Volume = _muted ? 0 : (int)Math.Round(_vol.Value * 100);
        _mute.Text = _muted || _vol.Value == 0 ? MuteIcon : VolIcon;
        _movedAt = Environment.TickCount64; // mostra a barra também quando muda pelo teclado
    }

    void SeekTo(double fraction) => GoTo((long)(_players[0].Length * fraction));
    void Jump(int seconds) => GoTo(_players[0].Time + seconds * 1000);

    void GoTo(long ms)
    {
        var len = _players[0].Length;
        if (len <= 0) return;
        // Só até onde já foi melhorado, com uma sobra para o vídeo não parar esperando.
        var max = _ready is { } r ? Math.Max(_players[0].Time, (long)((r - 8) * 1000)) : len - 500;
        var t = Math.Clamp(ms, 0, Math.Max(0, max));
        foreach (var mp in _players) mp.Time = t;
        _seek.Value = (double)t / len;
        _movedAt = Environment.TickCount64;
    }

    void Tick()
    {
        var mp = _players[0];
        var len = mp.Length;
        var cur = Math.Max(0, mp.Time);
        if (len > 0) _seek.Value = (double)cur / len;
        _seek.Loaded = _ready is { } r && len > 0 ? Math.Min(1, r * 1000 / len) : 1;
        if (mp.State is VLCState.Ended or VLCState.Error) _playing = false;
        _time.Text = mp.State == VLCState.Error ? L.T("Não consegui abrir o vídeo", "Could not open the video") : len <= 0 ? L.T("Abrindo…", "Opening…") : $"{Fmt(cur)} / {Fmt(len)}";
        _play.Text = _playing ? PauseIcon : PlayIcon;
        if (_ready != null && !_asking) _ = AskReady();
        HideWhenIdle();
    }

    async Task AskReady()
    {
        _asking = true;
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(_readyUrl));
            _ready = doc.RootElement.GetProperty("done").GetBoolean() ? null : doc.RootElement.GetProperty("seconds").GetDouble();
            await Task.Delay(1000);
        }
        catch { await Task.Delay(3000); }
        finally { _asking = false; }
    }

    // Em tela cheia, barra e cursor somem depois de 2,5 s sem mexer o mouse.
    void HideWhenIdle()
    {
        if (Cursor.Position != _lastMouse) { _lastMouse = Cursor.Position; _movedAt = Environment.TickCount64; }
        var over = _bar.Visible && _bar.RectangleToScreen(_bar.ClientRectangle).Contains(_lastMouse);
        var idle = _fullscreen && _playing && !over && Environment.TickCount64 - _movedAt > 2500;
        if (_bar.Visible == idle) _bar.Visible = !idle;
        var hide = idle && ActiveForm == this;
        if (_cursorHidden == hide) return;
        _cursorHidden = hide;
        if (hide) Cursor.Hide(); else Cursor.Show();
    }

    static string Fmt(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t.Minutes}:{t:ss}";
    }

    // Cobre a tela inteira, inclusive a barra do Windows. Precisa sair do maximizado antes:
    // uma janela maximizada só vai até a barra de tarefas.
    void ToggleFullscreen()
    {
        SuspendLayout();
        if (!_fullscreen)
        {
            var screen = Screen.FromControl(this).Bounds;
            _oldState = WindowState;
            _oldBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _fullscreen = true;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen;
            TopMost = true;
        }
        else
        {
            _fullscreen = false;
            TopMost = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _oldBounds;
            WindowState = _oldState;
        }
        foreach (var l in _labels) l.Visible = !_fullscreen;
        _full.Text = _fullscreen ? WindowIcon : FullIcon;
        _movedAt = Environment.TickCount64;
        ResumeLayout(true);
        PlaceBars();
    }

    // Alt+Tab com a tela cheia ligada: não pode ficar na frente do outro programa.
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); TopMost = false; }
    protected override void OnActivated(EventArgs e) { base.OnActivated(e); TopMost = _fullscreen; }

    void OnKey(object? sender, KeyEventArgs e)
    {
        Action? act = e.KeyCode switch
        {
            Keys.Space or Keys.K => TogglePlay,
            Keys.Escape when _fullscreen => ToggleFullscreen,
            Keys.F or Keys.F11 => ToggleFullscreen,
            Keys.Left => () => Jump(-10),
            Keys.Right => () => Jump(10),
            Keys.Up => () => SetVolume(_vol.Value + 0.05),
            Keys.Down => () => SetVolume(_vol.Value - 0.05),
            Keys.M => ToggleMute,
            Keys.A when _compare => ToggleAb,
            _ => null,
        };
        if (act == null) return;
        act();
        e.Handled = e.SuppressKeyPress = true;
    }

    // As setas são do vídeo, não de mudar o foco entre os botões.
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key is not (Keys.Left or Keys.Right or Keys.Up or Keys.Down)) return base.ProcessCmdKey(ref msg, key);
        OnKey(this, new KeyEventArgs(key));
        return true;
    }

    void Cleanup()
    {
        _timer.Stop();
        if (_cursorHidden) Cursor.Show();
        foreach (var mp in _players) { try { mp.Stop(); } catch { } mp.Dispose(); }
        foreach (var vv in _views) vv.Dispose();
        _tips.Dispose();
        _libvlc.Dispose();
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // Sem foco pelo clique: o espaço tem que pausar, não apertar de novo o último botão.
    sealed class IconButton : Button
    {
        public IconButton() => SetStyle(ControlStyles.Selectable, false);
        protected override bool ShowFocusCues => false;
        public override void NotifyDefault(bool value) => base.NotifyDefault(false); // senão ganha um contorno branco
    }
}

// Barra de posição e de volume: clica ou arrasta em qualquer ponto. Valores de 0 a 1.
sealed class Slider : Control
{
    static readonly Color Track = Color.FromArgb(61, 61, 66), Done = Color.FromArgb(116, 116, 124), Accent = Color.FromArgb(255, 185, 56);
    double _value, _loaded = 1;
    bool _drag;
    public event Action<double>? Moved;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value { get => _value; set { if (_drag || Math.Abs(_value - value) < 1e-5) return; _value = value; Invalidate(); } }
    // Até onde já dá para assistir.
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Loaded { get => _loaded; set { if (Math.Abs(_loaded - value) < 1e-5) return; _loaded = value; Invalidate(); } }

    public Slider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.Slider;
    }

    const int Pad = 9;
    double At(int x) => Math.Clamp((x - Pad) / (double)Math.Max(1, Width - 2 * Pad), 0, 1);

    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _drag = true; _value = At(e.X); Invalidate(); } }
    protected override void OnMouseMove(MouseEventArgs e) { if (_drag) { _value = At(e.X); Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { if (!_drag) return; _drag = false; Moved?.Invoke(_value); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int w = Width - 2 * Pad, y = Height / 2 - 2;
        void Bar(Color c, double to) { if (w * to < 1) return; using var b = new SolidBrush(c); g.FillRectangle(b, Pad, y, (float)(w * to), 4); }
        Bar(Track, 1);
        if (_loaded < 1) Bar(Done, _loaded);
        Bar(Accent, _value);
        using var dot = new SolidBrush(Accent);
        g.FillEllipse(dot, (float)(Pad + w * _value - 7), Height / 2f - 7, 14, 14);
    }
}
