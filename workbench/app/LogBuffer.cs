using System.Text;

namespace Workbench;

/// <summary>A log as lines, each with the time its first piece reached us (MinValue: history, no time).</summary>
public sealed class LogBuffer
{
    private const int Max = 4000;
    private readonly List<(DateTime At, string Text)> _lines = [];
    private bool _open;                 // the last line has not had its newline yet

    public void Add(string text, DateTime at)
    {
        var parts = text.Replace("\r", "").Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i == 0 && _open) _lines[^1] = (_lines[^1].At, _lines[^1].Text + parts[0]);
            else if (i < parts.Length - 1 || parts[i] != "") _lines.Add((at, parts[i]));
        }
        if (text != "") _open = !text.EndsWith('\n');
        if (_lines.Count > Max) _lines.RemoveRange(0, _lines.Count - Max);
    }

    public string Show(string filter, bool times)
    {
        var all = new StringBuilder();
        foreach (var (at, text) in _lines)
        {
            if (text.Trim().Length == 0 || !text.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            if (times) all.Append(at == DateTime.MinValue ? "          " : $"{at:HH:mm:ss}  ");
            all.Append(text).Append('\n');
        }
        return all.ToString().TrimEnd('\n');
    }

    public static bool SelfTest()
    {
        var log = new LogBuffer();
        var t = new DateTime(2026, 1, 1, 1, 2, 3);
        log.Add("old\nha", DateTime.MinValue);
        log.Add("lf\nnew", t);
        log.Add("", t);
        log.Add("\nlast\n", t);
        return log.Show("", false) == "old\nhalf\nnew\nlast" && log.Show("ne", true) == "01:02:03  new" && log.Show("half", true) == "          half";
    }
}
