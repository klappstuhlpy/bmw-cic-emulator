using System.Text.Json;
using System.Windows.Input;

namespace Workbench;

/// <summary>The one table of keys: translation, the buttons' requests and the on-screen legend all come from it.</summary>
public static class KeyMap
{
    public record Entry(Key[] Keys, string Shown, string Does, string Path, Dictionary<string, object> Body, bool Repeats = false);

    private static Entry Tap(string name, string shown, string does, params Key[] keys) =>
        new(keys, shown, does, "/key", new() { ["name"] = name });

    private static Entry Turn(int n, string shown, string does, params Key[] keys) =>
        new(keys, shown, does, "/rot", new() { ["n"] = n }, Repeats: true);

    public static readonly Entry[] All =
    [
        Tap("left", "Left", "push the knob left", Key.Left),
        Tap("up", "Up", "push the knob up", Key.Up),
        Tap("right", "Right", "push the knob right", Key.Right),
        Tap("down", "Down", "push the knob down", Key.Down),
        Tap("enter", "Enter", "press the knob", Key.Enter),
        Tap("esc", "Esc", "long press of the knob", Key.Escape),
        Turn(-1, "Q or ,", "turn left", Key.Q, Key.OemComma),
        Turn(1, "E or .", "turn right", Key.E, Key.OemPeriod),
        Tap("MENU", "1", "MENU", Key.D1),
        Tap("BACK", "2", "BACK", Key.D2),
        Tap("OPTION", "3", "OPTION", Key.D3),
        Tap("RADIO", "4", "RADIO", Key.D4),
        Tap("CD", "5", "CD / Multimedia", Key.D5),
        Tap("NAV", "6", "NAV", Key.D6),
        Tap("TEL", "7", "TEL", Key.D7),
        Tap("quit", "Backspace or Delete", "hold BACK", Key.Back, Key.Delete),
    ];

    public static Entry? Translate(Key key) => All.FirstOrDefault(e => e.Keys.Contains(key));

    public static bool SelfTest()
    {
        (Key, string)[] want =
        [
            (Key.Left, """/key {"name":"left"}"""), (Key.Up, """/key {"name":"up"}"""),
            (Key.Right, """/key {"name":"right"}"""), (Key.Down, """/key {"name":"down"}"""),
            (Key.Return, """/key {"name":"enter"}"""), (Key.Escape, """/key {"name":"esc"}"""),
            (Key.Q, """/rot {"n":-1}"""), (Key.OemComma, """/rot {"n":-1}"""),
            (Key.E, """/rot {"n":1}"""), (Key.OemPeriod, """/rot {"n":1}"""),
            (Key.D1, """/key {"name":"MENU"}"""), (Key.D2, """/key {"name":"BACK"}"""),
            (Key.D3, """/key {"name":"OPTION"}"""), (Key.D4, """/key {"name":"RADIO"}"""),
            (Key.D5, """/key {"name":"CD"}"""), (Key.D6, """/key {"name":"NAV"}"""),
            (Key.D7, """/key {"name":"TEL"}"""),
            (Key.Back, """/key {"name":"quit"}"""), (Key.Delete, """/key {"name":"quit"}"""),
        ];
        return want.All(w => Translate(w.Item1) is { } e && $"{e.Path} {JsonSerializer.Serialize(e.Body)}" == w.Item2)
               && Translate(Key.F1) is null;
    }
}
