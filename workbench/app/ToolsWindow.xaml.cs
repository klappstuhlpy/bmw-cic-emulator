using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;

namespace Workbench;

/// <summary>One guest command at a time, and how the unit is doing.  Both type on the unit's console, so only on request.</summary>
public partial class ToolsWindow : Window
{
    private readonly Agent _agent;

    public ToolsWindow(Agent agent)
    {
        InitializeComponent();
        _agent = agent;
        Loaded += (_, _) => Command.Focus();
    }

    private async void OnCommandKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && RunButton.IsEnabled) await Run();
    }

    private async void OnRun(object sender, RoutedEventArgs e) => await Run();

    private async Task Run()
    {
        var command = Command.Text;
        if (command.Trim() == "") return;
        RunButton.IsEnabled = false;
        Output.AppendText($"# {command}\n");
        try
        {
            var reply = JsonDocument.Parse(await _agent.Post("/sh", new { cmd = command })).RootElement;
            Output.AppendText(reply.GetProperty("output").GetString()!.Replace("\r", "").TrimEnd() + "\n\n");
            Command.Clear();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { Output.AppendText(e.Message + "\n\n"); }
        Output.ScrollToEnd();
        RunButton.IsEnabled = true;
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        Health.Text = "asking the unit…";
        try
        {
            var h = JsonDocument.Parse(await _agent.Post("/health")).RootElement;
            var dumps = string.Join("\n", h.GetProperty("dumps").EnumerateArray().Select(d => d.GetString()));
            Health.Text = $"resets since start: {h.GetProperty("resets")}    reboots: {h.GetProperty("reboots")}    free memory: {h.GetProperty("free_mem").GetString()}\n\n"
                + $"crash dumps (/mnt/hbdebug):\n{(dumps == "" ? "none" : dumps)}\n\nprocesses:\n{h.GetProperty("processes").GetString()}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { Health.Text = ex.Message; }
        RefreshButton.IsEnabled = true;
    }
}
