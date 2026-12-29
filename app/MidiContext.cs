using SenpaiCast.Server;

namespace SenpaiCast;

// Contexto do app: bandeja + janela. Sobe o Castor e o servidor HTTP — por padrão
// o servidor C# embutido (sem Node); o modo Node (server.mjs) fica como alternativa.
sealed class MidiContext : ApplicationContext
{
    readonly Services _services;
    readonly Setup _setup;
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _menu; // o mesmo na bandeja e no botão Menu da janela
    readonly string _title;
    readonly string _root;
    readonly string _modeFile;
    readonly ToolStripMenuItem _modeItem;
    MidiForm? _form;
    SetupForm? _setupForm;
    MidiServer? _server;
    string _mode;
    readonly Updater _updater;
    readonly ToolStripMenuItem _updateItem;
    readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60_000 };
    // De quanto em quanto tempo procura atualização; 30 min fica bem dentro do limite
    // de consultas por hora da API do GitHub (60 por IP).
    const int UpdateEveryMinutes = 30;
    const int UpdateEveryMs = UpdateEveryMinutes * 60_000;
    Version? _notified;

    public MidiContext(Updater updater)
    {
        _updater = updater;
        _root = FindRoot();
        _services = new Services(_root);
        _setup = new Setup(_root);
        _modeFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "server-mode.txt");
        _mode = File.Exists(_modeFile) && File.ReadAllText(_modeFile).Trim() == "node" ? "node" : "embedded";

        _title = "Senpai Cast " + _updater.Current.ToString(3);
        _tray = new NotifyIcon { Text = _title + " — clique para abrir", Visible = true, Icon = TryIcon() };
        var menu = _menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkMenu()), ForeColor = Color.White, ShowImageMargin = false };
        menu.Items.Add(new ToolStripLabel(_title) { ForeColor = Color.Silver });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Mostrar janela", null, (_, _) => ShowWindow());
        menu.Items.Add("Navegar nos sites", null, (_, _) => { ShowWindow(); _form?.OpenBrowse(); });
        menu.Items.Add("Abrir no navegador", null, (_, _) => MidiForm.OpenBrowser());
        menu.Items.Add("Player…", null, (_, _) => OpenPlayerDialog());
        _modeItem = new ToolStripMenuItem();
        _modeItem.Click += (_, _) => SwitchMode();
        menu.Items.Add(_modeItem);
        menu.Items.Add("Dependências…", null, (_, _) => OpenSetup());
        menu.Items.Add("Reiniciar servidor", null, (_, _) => RestartServer());
        _updateItem = new ToolStripMenuItem("Procurar atualização") { Enabled = _updater.Enabled };
        if (!_updater.Enabled) _updateItem.Text = "Atualização: use git pull nesta cópia";
        _updateItem.Click += (_, _) => { if (_updater.Ready != null) Exit(reopen: true); else _ = CheckUpdate(manual: true); };
        menu.Items.Add(_updateItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => Exit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();
        _tray.BalloonTipClicked += (_, _) => { if (_updater.Ready != null) Exit(reopen: true); };
        UpdateModeItem();
        // Um minuto depois de abrir, para não disputar a rede com o início; depois, a cada 30 min.
        _updateTimer.Tick += (_, _) => { _updateTimer.Interval = UpdateEveryMs; _ = CheckUpdate(manual: false); };
        if (_updater.Enabled) _updateTimer.Start();

        if (ReadyForMode()) { StartServices(); ShowWindow(); }
        else OpenSetup();
    }

    // No modo embutido o Node é opcional (o servidor é C#); só ffmpeg + Castor bastam.
    bool ReadyForMode() => _mode == "embedded" ? _setup.HasFfmpeg && _setup.HasCastor : _setup.Ready;

    void UpdateModeItem() => _modeItem.Text = _mode == "embedded" ? "Servidor: embutido (C#) — trocar p/ Node" : "Servidor: Node — trocar p/ embutido (C#)";

    void StartServices()
    {
        _services.StartCastor();
        StartHttpServer();
    }

    void StartHttpServer()
    {
        try
        {
            if (_mode == "embedded")
            {
                _server = new MidiServer(_root, 8090);
                _server.StartAsync().GetAwaiter().GetResult();
            }
            else _services.StartNode();
        }
        catch (Exception e)
        {
            _services.Note("O servidor não abriu: " + e.Message);
            _tray.ShowBalloonTip(10_000, "Senpai Cast", "O servidor não abriu: " + e.Message, ToolTipIcon.Error);
        }
    }

    void StopHttpServer()
    {
        if (_server != null) { try { _server.StopAsync().GetAwaiter().GetResult(); } catch { } _server = null; }
        else _services.StopNode();
    }

    void SwitchMode()
    {
        StopHttpServer();
        _mode = _mode == "embedded" ? "node" : "embedded";
        try { File.WriteAllText(_modeFile, _mode); } catch { }
        UpdateModeItem();
        if (ReadyForMode()) StartHttpServer(); else OpenSetup();
    }

    void RestartServer() { StopHttpServer(); StartHttpServer(); }

    async Task CheckUpdate(bool manual)
    {
        if (!_updateItem.Enabled) return; // já procurando
        _updateItem.Enabled = false;
        _updateItem.Text = "Procurando atualização…";
        string? message = null;
        try
        {
            if (await _updater.CheckAsync() is { } v)
            {
                if (manual || _notified != v) message = $"A versão {v} está pronta. Clique para reiniciar agora ou continue usando: ela entra quando você sair.";
                _notified = v;
            }
            else if (manual) message = $"Você já tem a versão mais nova ({_updater.Current.ToString(3)}).";
        }
        catch (Exception e) { if (manual) message = "Não consegui atualizar: " + e.Message; } // falha na automática tenta de novo no próximo ciclo
        _updateItem.Text = _updater.Ready is { } ready ? $"Reiniciar e atualizar para {ready}" : "Procurar atualização";
        _updateItem.Enabled = true;
        if (message != null) _tray.ShowBalloonTip(10_000, "Senpai Cast", message, ToolTipIcon.Info);
        // A próxima automática conta a partir desta checagem (feita agora, manual ou não).
        _updateTimer.Stop();
        _updateTimer.Interval = UpdateEveryMs;
        _updateTimer.Start();
    }

    void OpenPlayerDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Abrir vídeo no player",
            Filter = "Vídeos|*.mp4;*.mkv;*.m4v;*.webm;*.mov;*.avi;*.ts;*.m2ts;*.flv;*.wmv|Todos os arquivos|*.*",
        };
        if (dlg.ShowDialog() == DialogResult.OK)
            MidiForm.OpenPlayer(new[] { (dlg.FileName, Path.GetFileName(dlg.FileName)) });
    }

    void OpenSetup()
    {
        if (_setupForm != null && !_setupForm.IsDisposed) { _setupForm.Activate(); return; }
        _setupForm = new SetupForm(_setup, () => { StartServices(); ShowWindow(); }, ReadyForMode);
        _setupForm.Show();
    }

    public static string FindRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "server.mjs"))) return dir.FullName;
        return System.AppContext.BaseDirectory;
    }

    static Icon TryIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; }
        catch { return SystemIcons.Application; }
    }

    void ShowWindow()
    {
        if (_form == null || _form.IsDisposed) _form = new MidiForm(_menu, _title);
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    void Exit(bool reopen = false)
    {
        // Some da tela antes: o servidor pode levar até 2 s para largar um pedido em andamento.
        _tray.Visible = false;
        _form?.Hide();
        StopHttpServer();
        _services.StopCastor();
        _tray.Dispose();
        _form?.Dispose();
        try { if (_updater.Ready != null) _updater.StartInstall(reopen); } catch { }
        Application.ExitThread();
    }
}

// As cores da página, para o menu não destoar da janela.
sealed class DarkMenu : ProfessionalColorTable
{
    static readonly Color Back = Color.FromArgb(0x26, 0x26, 0x29), Hover = Color.FromArgb(0x3a, 0x3a, 0x3f);
    public override Color ToolStripDropDownBackground => Back;
    public override Color ImageMarginGradientBegin => Back;
    public override Color ImageMarginGradientMiddle => Back;
    public override Color ImageMarginGradientEnd => Back;
    public override Color MenuItemSelected => Hover;
    public override Color MenuItemBorder => Hover;
    public override Color MenuBorder => Hover;
    public override Color SeparatorDark => Hover;
    public override Color SeparatorLight => Hover;
}
