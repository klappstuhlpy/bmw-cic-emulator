using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;

namespace Workbench;

/// <summary>One guest command at a time, and how the unit is doing.  Both type on the unit's console, so only on request.</summary>
public partial class ToolsWindow : Window
{
    private readonly Agent _agent;
    private List<Feature> _features = [];
    private string _ssh = "";
    private readonly Func<bool, Task<CodingData>>? _coding;      // true: read again
    private static string _lastFilter = "";                     // the coding search, kept while the app runs
    private static bool _lastActive;

    public ToolsWindow(Agent? agent, Func<bool, Task<CodingData>>? coding = null)     // null: only rendered (--screenshot)
    {
        InitializeComponent();
        _coding = coding;
        var (filter, active) = (_lastFilter, _lastActive);
        (CodingFilter.Text, CodingActive.IsChecked) = (filter, active);
        _agent = agent!;
        if (agent != null) Title += " — " + agent.Settings.Unit;
        Loaded += (_, _) => Command.Focus();
    }

    /// <summary>Show a tab; Coding and Connect fetch on the first look.</summary>
    public void Open(string tab) =>
        Tabs.SelectedItem = Tabs.Items.OfType<System.Windows.Controls.TabItem>().First(t => (string)t.Header == tab);

    private async void OnTab(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Tabs || _agent == null) return;          // the grid's selection bubbles up here
        var tab = (string)((System.Windows.Controls.TabItem)Tabs.SelectedItem).Header;
        if (tab == "Phone") await Ask("/phone", new { what = "" });
        if (tab == "Coding") await ShowCoding(refresh: false);
        if (tab == "Connect") await ReadPorts();
    }

    /// <summary>For --screenshot.</summary>
    internal void Preview(string tab)
    {
        _features = [new("REMOTE_HMI", "aktiv", "HMI", 19, "0x38", 1), new("CDMM_TV_EPG", "nicht_aktiv", "HMI", 2, "0x02", 0)];
        CodingAt.Text = "loaded at 12:34";
        Filter();
        ShowPorts(new() { ["ssh"] = 52022, ["ftp"] = 52021, ["telnet"] = 52023 }, "ssh -p 52022 root@127.0.0.1", "");
        Tabs.SelectedItem = Tabs.Items.OfType<System.Windows.Controls.TabItem>().First(t => (string)t.Header == tab);
    }

    private async void OnCodingRead(object sender, RoutedEventArgs e) => await ShowCoding(refresh: true);

    /// <summary>One read of the unit's coding, for the store.</summary>
    internal static async Task<CodingData> ReadCoding(Agent agent)
    {
        var r = JsonDocument.Parse(await agent.Post("/coding")).RootElement;
        var features = r.GetProperty("features").EnumerateArray().Select(f => new Feature(f.GetProperty("name").GetString()!, f.GetProperty("alias").GetString()!,
            f.GetProperty("block").GetString()!, f.GetProperty("byte").GetInt32(), $"0x{f.GetProperty("mask").GetInt32():x2}", f.GetProperty("value").GetInt32())).ToList();
        var raw = string.Join("\n", r.GetProperty("raw").EnumerateObject().Select(b => $"{b.Name}: {b.Value.GetString()}"));
        var note = $"Read only, from the running unit (profile {r.GetProperty("profile").GetString()}). An emulated unit runs the coding built from its profile, not necessarily your car's."
            + (features.Count == 0 ? "\nThis profile's HmiMain has no readable feature table; raw blocks:\n" + raw : "");
        return new(features, note, DateTime.Now);
    }

    private async Task ShowCoding(bool refresh)
    {
        if (_coding == null || !CodingRead.IsEnabled) return;
        CodingRead.IsEnabled = false;
        try
        {
            var reading = _coding(refresh);
            if (!reading.IsCompleted) CodingAt.Text = "reading the unit's coding…";
            var data = await reading;
            (_features, CodingNote.Text, CodingAt.Text) = (data.Features, data.Note, $"loaded at {data.At:HH:mm}");
            Filter();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { (CodingNote.Text, CodingAt.Text) = (e.Message, "not loaded"); }
        CodingRead.IsEnabled = true;
    }

    private void OnCodingFilter(object sender, RoutedEventArgs e)
    {
        if (CodingGrid == null) return;                 // while the window is being built
        (_lastFilter, _lastActive) = (CodingFilter.Text, CodingActive.IsChecked == true);
        Filter();
    }

    private void Filter()
    {
        var text = CodingFilter.Text.Trim();
        CodingGrid.ItemsSource = _features.Where(f => (CodingActive.IsChecked != true || f.Value != 0 && f.Alias != "nicht_aktiv")
            && $"{f.Name} {f.Block} {f.Alias}".Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async Task ReadPorts()
    {
        try
        {
            var r = JsonDocument.Parse(await _agent.Post("/connect")).RootElement;
            ShowPorts(r.GetProperty("ports").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32()),
                r.GetProperty("ssh").GetString()!, r.GetProperty("env").GetString()!);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { ConnectNote.Text = e.Message; }
    }

    private void ShowPorts(Dictionary<string, int> ports, string ssh, string env)
    {
        _ssh = ssh;
        Ports.Children.Clear();
        foreach (var (name, port) in ports.OrderBy(p => p.Key))
        {
            var command = name switch
            {
                "ssh" => ssh == "" ? "" : ssh,
                "ftp" => $"ftp://127.0.0.1:{port}",
                "telnet" => $"telnet 127.0.0.1 {port}",
                _ => $"127.0.0.1:{port}",
            };
            var row = new System.Windows.Controls.DockPanel();
            var label = new System.Windows.Controls.TextBlock { Text = $"{name}  {port}", Width = 120, VerticalAlignment = VerticalAlignment.Center, FontFamily = new("Consolas") };
            var copy = new System.Windows.Controls.Button { Content = "Copy", IsEnabled = command != "", ToolTip = $"copy the {name} command or address" };
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(command); ConnectNote.Text = "copied"; }
                catch (System.Runtime.InteropServices.ExternalException e) { ConnectNote.Text = e.Message; }
            };
            System.Windows.Controls.DockPanel.SetDock(label, System.Windows.Controls.Dock.Left);
            System.Windows.Controls.DockPanel.SetDock(copy, System.Windows.Controls.Dock.Right);
            row.Children.Add(label);
            row.Children.Add(copy);
            row.Children.Add(new System.Windows.Controls.TextBox
            {
                Text = command == "" ? "no sshd: start the unit with the app platform (\"apps\": true)" : command,
                IsReadOnly = true, Margin = new Thickness(3), FontFamily = new("Consolas"),
            });
            Ports.Children.Add(row);
        }
        SshButton.IsEnabled = ssh != "";
        ConnectNote.Text = (ssh == "" ? "" : "ssh runs inside WSL (the key is there). ")
            + (env == "" ? "" : $"Login for ftp and telnet: CIC_USER / CIC_PASS in {env} (emulator only; not shown here).");
    }

    private void OnSsh(object sender, RoutedEventArgs e)
    {
        if (_ssh == "" || _agent == null) return;
        var start = new System.Diagnostics.ProcessStartInfo("wsl.exe") { UseShellExecute = true };
        foreach (var a in new[] { "-d", _agent.Settings.Distro, "--exec" }.Concat(_ssh.Split(' '))) start.ArgumentList.Add(a);
        try { System.Diagnostics.Process.Start(start)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception ex) { ConnectNote.Text = ex.Message; }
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
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Output.AppendText(e.Message + "\n\n"); }
        Output.ScrollToEnd();
        RunButton.IsEnabled = true;
    }

    private async void OnPhone(object sender, RoutedEventArgs e)
    {
        var what = (string)((System.Windows.Controls.Button)sender).Tag;
        await Ask("/phone", new { what, number = Number.Text.Trim() });
    }

    private async void OnSong(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Sound files|*.wav;*.mp3;*.m4a;*.flac;*.ogg;*.sbc|All files|*.*" };
        if (dialog.ShowDialog(this) == true) await Ask("/phone", new { what = "play", file = dialog.FileName });
    }

    private async void OnWireless(object sender, RoutedEventArgs e) =>
        await Ask("/wireless", new { what = (string)((System.Windows.Controls.Button)sender).Tag });

    /// <summary>One request of the Phone tab; the answer, or why not, replaces what is shown.</summary>
    private async Task Ask(string path, object body)
    {
        if (_agent == null) return;
        PhoneOutput.Text = "asking…";
        try
        {
            var r = JsonDocument.Parse(await _agent.Post(path, body)).RootElement;
            PhoneOutput.Text = r.GetProperty(path == "/phone" ? "events" : "text").GetString()!.Replace("\r", "").TrimEnd();
            if (PhoneOutput.Text == "") PhoneOutput.Text = "nothing running";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { PhoneOutput.Text = ex.Message; }
    }

    private async void OnDebug(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        button.IsEnabled = false;
        try
        {
            var reply = JsonDocument.Parse(await _agent.Post("/debug", new { what = (string)button.Tag })).RootElement;
            Debug.AppendText($"# {button.Content}\n{reply.GetProperty("output").GetString()}\n\n");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Debug.AppendText(ex.Message + "\n\n"); }
        Debug.ScrollToEnd();
        button.IsEnabled = true;
    }

    private async void OnPlugins(object sender, RoutedEventArgs e)
    {
        PluginsButton.IsEnabled = false;
        Plugins.Text = "reading the unit's disks…";
        try { Plugins.Text = JsonDocument.Parse(await _agent.Post("/plugins")).RootElement.GetProperty("text").GetString(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Plugins.Text = ex.Message; }
        PluginsButton.IsEnabled = true;
    }

    private async void OnBundle(object sender, RoutedEventArgs e)
    {
        BundleButton.IsEnabled = false;
        Health.Text = "collecting…";
        try
        {
            var path = JsonDocument.Parse(await _agent.Post("/bundle")).RootElement.GetProperty("path").GetString();
            Health.Text = $"saved in WSL:\n{path}\n\nIt can hold private data (coding, phones in logs): share it only with people you trust.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Health.Text = ex.Message; }
        BundleButton.IsEnabled = true;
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
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Health.Text = ex.Message; }
        RefreshButton.IsEnabled = true;
    }
}
