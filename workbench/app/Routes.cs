using System.IO;
using System.Text.Json;

namespace Workbench;

/// <summary>Saved menu routes: named key presses with the pauses they were made with.</summary>
public static class Routes
{
    public record Step(string Label, int WaitMs);      // Label: a KeyMap entry

    public static Dictionary<string, List<Step>> Load(string file) =>
        File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, List<Step>>>(File.ReadAllText(file))! : [];

    public static void Save(string file, Dictionary<string, List<Step>> routes) =>
        File.WriteAllText(file, JsonSerializer.Serialize(routes, new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>The pause before a press: as recorded, at most 5 s.</summary>
    public static int Wait(long? last, long now) => last is { } l ? (int)Math.Min(now - l, 5000) : 0;

    public static bool SelfTest()
    {
        var file = Path.GetTempFileName();
        try
        {
            var missing = Load(file + ".none").Count == 0;
            Save(file, new() { ["carplay"] = [new("MENU", Wait(null, 500)), new("● press", Wait(500, 1700)), new("BACK", Wait(1700, 60_000))] });
            return missing && Load(file).TryGetValue("carplay", out var steps)
                   && steps.SequenceEqual([new("MENU", 0), new("● press", 1200), new("BACK", 5000)]);
        }
        finally { File.Delete(file); }
    }
}
