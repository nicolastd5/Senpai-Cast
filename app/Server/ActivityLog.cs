namespace SenpaiCast.Server;

// Mensagem do que está acontecendo em cada pedido em andamento (resolvedor,
// protetor, preparo). A UI lê em /api/state e mostra em tempo real.
public sealed class ActivityLogScope : IDisposable
{
    readonly int _id;
    internal ActivityLogScope(int id) { _id = id; }
    public void Set(string? text) => ActivityLog.Set(_id, text);
    public void Dispose() => ActivityLog.End(_id);
}

public static class ActivityLog
{
    sealed record Entry(string Text, long At);
    static readonly object Gate = new();
    static readonly Dictionary<int, Entry> Active = new();
    static int _next;

    public static ActivityLogScope Begin() => new(Interlocked.Increment(ref _next));

    internal static void Set(int id, string? text)
    {
        lock (Gate)
        {
            if (string.IsNullOrEmpty(text)) Active.Remove(id);
            else Active[id] = new Entry(text, Environment.TickCount64);
        }
    }

    internal static void End(int id) { lock (Gate) Active.Remove(id); }

    public static string? Current
    {
        get
        {
            lock (Gate)
            {
                Entry? best = null;
                foreach (var e in Active.Values) if (best == null || e.At > best.At) best = e;
                return best?.Text;
            }
        }
    }
}
