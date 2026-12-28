namespace Workbench;

/// <summary>What lies over the screen: our boot picture while there is nothing to see, a plain message when that goes on too long.</summary>
public static class BootView
{
    public const int Limit = 360;       // s; a boot takes about 2.5 min

    /// <param name="picture">the unit's screen shows something (not black)</param>
    public static (bool Splash, string Hint) Decide(string state, bool ready, bool picture, int bootSeconds)
    {
        if (state == "stopped") return (false, "unit stopped: Start (Ctrl+R)");
        if (picture) return (false, "");
        if (state == "hung") return (false, "the unit does not answer: see Logs, or Stop it");
        if (state == "running" && ready) return (false, "the unit says it is ready, but its screen is black: see Logs");
        if (bootSeconds >= Limit) return (false, $"still no picture after {bootSeconds / 60} min: the boot probably failed, see Logs");
        return (true, "");
    }

    public static bool SelfTest() =>
        Decide("starting", false, false, 5) == (true, "") && Decide("running", false, false, 90).Splash
        && Decide("running", false, true, 90) == (false, "")                 // the real picture wins
        && Decide("running", true, false, 200) is { Splash: false, Hint.Length: > 0 }
        && Decide("running", false, false, Limit) is { Splash: false, Hint.Length: > 0 }
        && Decide("stopped", false, false, 0) is { Splash: false, Hint.Length: > 0 }
        && Decide("hung", false, false, 1) is { Splash: false, Hint.Length: > 0 };
}
