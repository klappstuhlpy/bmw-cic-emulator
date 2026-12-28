using System.Text.Json;
using System.Windows.Input;

namespace Workbench;

/// <summary>The one table of keys: translation, the buttons' requests and the on-screen legend all come from it.</summary>
public static class KeyMap
{
    public enum Group { Knob, Buttons, Wheel }

    /// <summary>Label: the button (and the name a saved route keeps); Shown: the keys, written under it.</summary>
    public record Entry(Key[] Keys, string Label, string Shown, string Does, string Path, Dictionary<string, object> Body, Group Group, bool Repeats = false);

    private static Entry Tap(string name, string label, string shown, string does, Group group, params Key[] keys) =>
        new(keys, label, shown, does, "/key", new() { ["name"] = name }, group);

    private static Entry Turn(int n, string label, string shown, string does, params Key[] keys) =>
        new(keys, label, shown, does, "/rot", new() { ["n"] = n }, Group.Knob, Repeats: true);

    /// <summary>A button of the steering wheel or a favourite: it reaches the HMI over MOST.</summary>
    private static Entry Wheel(string name, string label, string shown, string does, Key key) =>
        new([key], label, shown, does, "/button", new() { ["name"] = name }, Group.Wheel);

    public static readonly Entry[] All =
    [
        Tap("left", "◀", "Left", "push the knob left", Group.Knob, Key.Left),
        Tap("up", "▲", "Up", "push the knob up", Group.Knob, Key.Up),
        Tap("down", "▼", "Down", "push the knob down", Group.Knob, Key.Down),
        Tap("right", "▶", "Right", "push the knob right", Group.Knob, Key.Right),
        Turn(-1, "⟲ turn", "Q", "turn left", Key.Q, Key.OemComma),
        Tap("enter", "● press", "Enter", "press the knob", Group.Knob, Key.Enter),
        Tap("esc", "● long", "Esc", "long press of the knob", Group.Knob, Key.Escape),
        Turn(1, "turn ⟳", "E", "turn right", Key.E, Key.OemPeriod),
        Tap("MENU", "MENU", "1", "main menu", Group.Buttons, Key.D1),
        Tap("BACK", "BACK", "2", "one step back", Group.Buttons, Key.D2),
        Tap("OPTION", "OPTION", "3", "options of this screen", Group.Buttons, Key.D3),
        Tap("RADIO", "RADIO", "4", "radio", Group.Buttons, Key.D4),
        Tap("CD", "CD", "5", "CD / Multimedia", Group.Buttons, Key.D5),
        Tap("NAV", "NAV", "6", "navigation", Group.Buttons, Key.D6),
        Tap("TEL", "TEL", "7", "telephone", Group.Buttons, Key.D7),
        Tap("quit", "hold BACK", "Bksp  Del", "BACK held long", Group.Buttons, Key.Back, Key.Delete),
        Wheel("voice", "voice", "V", "voice button on the steering wheel", Key.V),
        Wheel("phone", "phone", "P", "phone button on the steering wheel", Key.P),
        .. Enumerable.Range(1, 8).Select(i => Wheel($"fav{i}", $"★ {i}", $"F{i}", $"favourite {i}; right click holds it 3 s (stores)", Key.F1 + (i - 1))),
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
            (Key.V, """/button {"name":"voice"}"""), (Key.P, """/button {"name":"phone"}"""),
            (Key.F1, """/button {"name":"fav1"}"""), (Key.F8, """/button {"name":"fav8"}"""),
        ];
        return want.All(w => Translate(w.Item1) is { } e && $"{e.Path} {JsonSerializer.Serialize(e.Body)}" == w.Item2)
               && Translate(Key.F9) is null
               && All.SelectMany(e => e.Keys).GroupBy(k => k).All(g => g.Count() == 1)
               && All.Select(e => e.Label).Distinct().Count() == All.Length;
    }
}
