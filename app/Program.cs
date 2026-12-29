namespace SenpaiCast;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // SenpaiCast.exe --player "video.mp4" ["melhorado.mp4"] → abre o player (1 = assistir, 2 = comparar).
        if (args.Length >= 2 && args[0] == "--player")
        {
            ApplicationConfiguration.Initialize();
            var files = args.Skip(1).Where(File.Exists).Select(p => (p, Path.GetFileName(p))).ToArray();
            if (files.Length > 0) Application.Run(new PlayerForm(files));
            return;
        }
        // Chamado pelo Updater, no executável recém-baixado.
        if (args is ["--install-update", var root, var pid, var reopen])
        {
            Updater.Install(root, int.Parse(pid), reopen == "1");
            return;
        }
        using var mutex = new Mutex(true, "SenpaiCast.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(L.T("O Senpai Cast já está aberto — procure o ícone na bandeja, perto do relógio.", "Senpai Cast is already open — look for its icon in the tray, near the clock."), "Senpai Cast", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // Baixada antes, mas o PC desligou sem passar pelo Sair: troca agora.
        var updater = new Updater(MidiContext.FindRoot());
        try { if (updater.Ready != null) { updater.StartInstall(reopen: true); return; } } catch { }
        ApplicationConfiguration.Initialize();
        Application.Run(new MidiContext(updater));
        GC.KeepAlive(mutex);
    }
}