using System.Text.Json;
using System.Windows.Input;

namespace Workbench;

/// <summary>The one table of keys: translation, the buttons' requests and the on-screen legend all come from it.</summary>
public static class KeyMap
{
    /// <summary>Label: the button; Shown: the keys, written under it; Knob: which of the two groups.</summary>
    public record Entry(Key[] Keys, string Label, string Shown, string Does, string Path, Dictionary<string, object> Body, bool Knob = false, bool Repeats = false);

    private static Entry Tap(string name, string label, string shown, string does, bool knob, params Key[] keys) =>
        new(keys, label, shown, does, "/key", new() { ["name"] = name }, knob);

    private static Entry Turn(int n, string label, string shown, string does, params Key[] keys) =>
        new(keys, label, shown, does, "/rot", new() { ["n"] = n }, Knob: true, Repeats: true);

    public static readonly Entry[] All =
    [
        Tap("left", "◀", "Left", "push the knob left", true, Key.Left),
        Tap("up", "▲", "Up", "push the knob up", true, Key.Up),
        Tap("down", "▼", "Down", "push the knob down", true, Key.Down),
        Tap("right", "▶", "Right", "push the knob right", true, Key.Right),
        Turn(-1, "⟲ turn", "Q", "turn left", Key.Q, Key.OemComma),
        Tap("enter", "● press", "Enter", "press the knob", true, Key.Enter),
        Tap("esc", "● long", "Esc", "long press of the knob", true, Key.Escape),
        Turn(1, "turn ⟳", "E", "turn right", Key.E, Key.OemPeriod),
        Tap("MENU", "MENU", "1", "main menu", false, Key.D1),
        Tap("BACK", "BACK", "2", "one step back", false, Key.D2),
        Tap("OPTION", "OPTION", "3", "options of this screen", false, Key.D3),
        Tap("RADIO", "RADIO", "4", "radio", false, Key.D4),
        Tap("CD", "CD", "5", "CD / Multimedia", false, Key.D5),
        Tap("NAV", "NAV", "6", "navigation", false, Key.D6),
        Tap("TEL", "TEL", "7", "telephone", false, Key.D7),
        Tap("quit", "hold BACK", "Bksp  Del", "BACK held long", false, Key.Back, Key.Delete),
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
