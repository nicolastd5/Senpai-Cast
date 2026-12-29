namespace SenpaiCast;

// Idioma do app nativo: segue o da página, que avisa ao abrir. Antes disso, vale o último usado ou o do Windows.
static class L
{
    static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "language.txt");
    public static bool English { get; private set; } = Load();
    public static event Action? Changed;

    public static string T(string pt, string en) => English ? en : pt;

    static bool Load()
    {
        try { if (File.Exists(FilePath)) return File.ReadAllText(FilePath).Trim() == "en"; } catch { }
        return System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "pt";
    }

    public static void Set(bool english)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, english ? "en" : "pt"); } catch { }
        if (English == english) return;
        English = english;
        Changed?.Invoke();
    }
}
