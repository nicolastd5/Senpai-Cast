namespace MIDIATV;

static class Program
{
    [STAThread]
    static void Main()
    {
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