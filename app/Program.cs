namespace MIDIATV;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // MIDIATV.exe --player "video.mp4" ["melhorado.mp4"] → abre o player (1 = assistir, 2 = comparar).
        if (args.Length >= 2 && args[0] == "--player")
        {
            ApplicationConfiguration.Initialize();
            var files = args.Skip(1).Where(File.Exists).Select(p => (p, Path.GetFileName(p))).ToArray();
            if (files.Length > 0) Application.Run(new PlayerForm(files));
            return;
        }
        using var mutex = new Mutex(true, "MIDIATV.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("O MIDIATV já está aberto — procure o ícone na bandeja, perto do relógio.", "MIDIATV", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MidiContext());
        GC.KeepAlive(mutex);
    }
}