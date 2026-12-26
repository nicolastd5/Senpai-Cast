using System.Text.Json;
using System.Text.Json.Serialization;

namespace SenpaiCast.Server;

sealed class HistoryItem
{
    public string Link { get; set; } = "";
    public string? Episode { get; set; }
    public string? Title { get; set; }
    public double? Number { get; set; }
    public bool Enhance { get; set; }
    public bool Fast { get; set; }
    public string? Audio { get; set; }
    public string? Mode { get; set; } // "720p → 1080p", quando foi melhorado
    public long At { get; set; }
}

// Porte do History: episódios que tocaram (mais recentes primeiro, sem repetir)
// e o último link usado. Persiste em history.json.
sealed class History
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true };
    readonly string? _file;
    public List<HistoryItem> Items { get; private set; } = new();
    public string? LastLink { get; private set; }

    public History(string? file = null)
    {
        _file = file;
        try
        {
            if (file != null && File.Exists(file))
            {
                var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("items", out var it) && it.ValueKind == JsonValueKind.Array)
                    Items = it.Deserialize<List<HistoryItem>>(Json) ?? new();
                if (doc.RootElement.TryGetProperty("lastLink", out var ll) && ll.ValueKind == JsonValueKind.String)
                    LastLink = ll.GetString();
            }
        }
        catch { }
    }

    void Save()
    {
        if (_file == null) return;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(new { lastLink = LastLink, items = Items }, Json)); } catch { }
    }

    public void Link(string url) { LastLink = url; Save(); }

    public void Record(string link, string? episode, string? title, double? number, bool enhance, bool fast, string? audio, string? mode = null)
    {
        var key = $"{link}|{episode ?? ""}";
        Items = Items.Where(x => $"{x.Link}|{x.Episode ?? ""}" != key).ToList();
        Items.Insert(0, new HistoryItem { Link = link, Episode = episode, Title = title, Number = number, Enhance = enhance, Fast = fast, Audio = audio, Mode = mode, At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        Items = Items.Take(30).ToList();
        LastLink = link;
        Save();
    }

    public void Clear() { Items = new(); Save(); }
}