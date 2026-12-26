namespace MIDIATV;

// Contexto do app: ícone na bandeja + janela. Sobe os serviços ao iniciar e
// derruba tudo ao sair. Achar a raiz do projeto (server.mjs) a partir do exe.
sealed class MidiContext : ApplicationContext
{
    readonly Services _services;
    readonly NotifyIcon _tray;
    MidiForm? _form;

    public MidiContext()
    {
        var root = FindRoot();
        _services = new Services(root);
        _tray = new NotifyIcon { Text = "MIDIATV — clique para abrir", Visible = true, Icon = TryIcon() };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Mostrar janela", null, (_, _) => ShowWindow());
        menu.Items.Add("Abrir no navegador", null, (_, _) => MidiForm.OpenBrowser());
        menu.Items.Add("Reiniciar servidor", null, (_, _) => _services.RestartNode());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => Exit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();

        _services.StartCastor();
        _services.StartNode();
        ShowWindow();
    }

    static string FindRoot()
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
        if (_form == null || _form.IsDisposed) _form = new MidiForm();
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    void Exit()
    {
        _services.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _form?.Dispose();
        Application.ExitThread();
    }
}