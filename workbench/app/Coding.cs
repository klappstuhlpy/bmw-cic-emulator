namespace Workbench;

public sealed record Feature(string Name, string Alias, string Block, int Byte, string Mask, int Value);

public sealed record CodingData(List<Feature> Features, string Note, DateTime At);

/// <summary>Each unit's coding, read once per run of the unit: the window opens from here.</summary>
public sealed class CodingStore
{
    private sealed record Entry(DateTime Session, DateTime Asked, Task<CodingData> Data);

    private readonly Dictionary<string, Entry> _units = [];

    /// <summary>The unit's coding: what is held (or being read) for this run of it, else <paramref name="load"/>.
    /// A failed read is not held, except that without <paramref name="refresh"/> the background read waits a minute.</summary>
    public Task<CodingData> Get(string unit, DateTime session, Func<Task<CodingData>> load, bool refresh = false, bool background = false)
    {
        if (!refresh && _units.TryGetValue(unit, out var e) && (e.Session - session).Duration() < TimeSpan.FromSeconds(10)
            && (!(e.Data.IsFaulted || e.Data.IsCanceled) || background && DateTime.Now - e.Asked < TimeSpan.FromMinutes(1)))
            return e.Data;
        var data = load();
        _units[unit] = new(session, DateTime.Now, data);
        return data;
    }

    /// <summary>The unit stopped, restarts or is reset.</summary>
    public void Drop(string unit) => _units.Remove(unit);

    public static bool SelfTest()
    {
        var (store, reads, now) = (new CodingStore(), 0, DateTime.Now);
        Task<CodingData> Read() { reads++; return Task.FromResult(new CodingData([], "", now)); }
        Task<CodingData> Fail() { reads++; return Task.FromException<CodingData>(new InvalidOperationException()); }
        store.Get("a", now, Read);
        store.Get("a", now.AddSeconds(2), Read);                 // the same run
        store.Get("b", now, Read);
        var ok = reads == 2;
        store.Get("a", now.AddMinutes(5), Read);                 // restarted
        store.Get("a", now.AddMinutes(5), Read, refresh: true);
        store.Drop("a");
        store.Get("a", now.AddMinutes(5), Read);
        ok &= reads == 5;
        store.Get("c", now, Fail);
        _ = store.Get("c", now, Fail, background: true).Exception;      // not again right away
        ok &= reads == 6;
        _ = store.Get("c", now, Fail).Exception;                        // the user asks: try again
        return ok && reads == 7;
    }
}
