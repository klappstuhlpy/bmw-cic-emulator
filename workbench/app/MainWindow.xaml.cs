using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Workbench;

public partial class MainWindow : Window
{
    private Agent? _agent;                              // the agent of the unit on show
    private readonly Dictionary<string, Agent> _agents = [];
    private readonly Dictionary<string, UnitItem> _units = [];
    private bool _listing;                              // the unit list is being rebuilt: not the user's choice

    private sealed record UnitItem(string Name, string Profile, bool Running, string Var)
    {
        public override string ToString() => Running ? "● " + Name : "    " + Name;
    }
    private string _state = "stopped";
    private string _problem = "";
    private readonly SemaphoreSlim _keys = new(1);      // presses arrive in the order they were made
    private long _lastTurn, _lastActivity;              // Environment.TickCount64
    private byte[] _frame = [];
    private readonly Dictionary<string, long> _logOffsets = [];
    private readonly Dictionary<string, string> _logs = [];
    private string _source = "console";
    private FilesWindow? _files;
    private ToolsWindow? _tools;
    private Dictionary<string, List<Routes.Step>> _routes = [];
    private List<Routes.Step>? _recording;
    private long? _lastPress;
    private bool _playing;
    private bool _restart;                              // start again once the unit has stopped
    private readonly Dictionary<string, HashSet<string>> _usb = [];     // unit -> vid:pid of the devices it has
    private string _task = "";                          // "name: state" of the last build or push
    private const double Shape = 480.0 / 1280.0;        // height / width of the CIC screen; boot frames of another size get black bars

    public MainWindow()
    {
        InitializeComponent();
        foreach (var entry in KeyMap.All) AddButton(entry);
        Loaded += async (_, _) => await Run();
        Closed += (_, _) => { foreach (var a in _agents.Values) a.Dispose(); };
        PreviewKeyDown += async (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) return;       // typing in the filter or reading a log
            if (Keyboard.Modifiers != ModifierKeys.None || KeyMap.Translate(e.Key) is not { } entry) return;
            e.Handled = true;
            if (e.IsRepeat && (!entry.Repeats || Environment.TickCount64 - _lastTurn < 90)) return;      // the CIC follows ~11 detents/s
            _lastTurn = Environment.TickCount64;
            await Send(entry);
        };
    }

    private async Task FollowLogs()
    {
        while (_agent!.Alive)
        {
            // only while the panel is open: each read costs the emulated unit an FTP session
            if (LogPanel.IsExpanded)
                try
                {
                    var changed = false;
                    foreach (var source in (await _agent.Logs(_logOffsets)).EnumerateObject())
                    {
                        _logOffsets[source.Name] = source.Value.GetProperty("offset").GetInt64();
                        var added = source.Value.GetProperty("text").GetString()!;
                        var all = source.Value.GetProperty("reset").GetBoolean() ? added : _logs.GetValueOrDefault(source.Name, "") + added;
                        if (!_logs.ContainsKey(source.Name)) AddSource(source.Name);
                        _logs[source.Name] = all.Length > 200_000 ? all[^200_000..] : all;
                        changed |= added.Length > 0 && source.Name == _source;
                    }
                    if (changed) ShowLog();
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }      // the status bar reports the unit
            await Task.Delay(1500);
        }
    }

    private void AddSource(string name)
    {
        var button = new RadioButton { Tag = name, Content = name, IsChecked = name == _source, Focusable = false, Margin = new Thickness(0, 0, 12, 0),
            Foreground = Foreground, VerticalAlignment = VerticalAlignment.Center };
        button.Checked += (_, _) => { _source = name; ShowLog(); };
        LogSources.Children.Add(button);
    }

    private async Task RunTask(string name)
    {
        try
        {
            await _agent!.Post("/run", new { task = name });
            _problem = "";
            _logOffsets.Remove("build");
            _logs.Remove("build");
            LogSources.Children.OfType<RadioButton>().Where(b => (string)b.Tag == "build").ToList().ForEach(LogSources.Children.Remove);
            _source = "build";                          // show what it prints
            foreach (var other in LogSources.Children.OfType<RadioButton>()) other.IsChecked = false;
            LogPanel.IsExpanded = true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { _problem = e.Message; }
    }

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        _restart = true;
        await Stop();
    }

    private void OnFiles(object sender, RoutedEventArgs e)
    {
        if (_files == null)
        {
            _files = new FilesWindow(_agent!) { Owner = this };
            _files.Closed += (_, _) => _files = null;
        }
        _files.Show();
        _files.Activate();
    }

    private void OnTools(object sender, RoutedEventArgs e)
    {
        if (_tools == null)
        {
            _tools = new ToolsWindow(_agent!) { Owner = this };
            _tools.Closed += (_, _) => _tools = null;
        }
        _tools.Show();
        _tools.Activate();
    }

    private static string RoutesFile => Path.Combine(Agent.Root(), "workbench", "routes.json");

    private void ShowRoutes()
    {
        var name = RouteName.Text;
        RouteName.ItemsSource = _routes.Keys.Order().ToList();
        RouteName.Text = name;
    }

    private void OnRecord(object sender, RoutedEventArgs e)
    {
        var name = RouteName.Text.Trim();
        OnScreenClick(this, null!);                       // the keyboard drives the CIC again
        if (_recording == null)
        {
            if (name == "") { _problem = "type a name for the route first"; Status(""); return; }
            (_recording, _lastPress, _problem) = ([], null, "");
            RecordButton.Content = "■ Save";
            PlayButton.IsEnabled = RouteName.IsEnabled = false;
            return;
        }
        if (_recording.Count > 0)
        {
            _routes[name] = _recording;
            try { Routes.Save(RoutesFile, _routes); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _problem = ex.Message; }
            ShowRoutes();
        }
        _recording = null;
        RecordButton.Content = "● Record";
        PlayButton.IsEnabled = RouteName.IsEnabled = true;
    }

    private async void OnPlay(object sender, RoutedEventArgs e)
    {
        OnScreenClick(this, null!);
        if (_playing) { _playing = false; return; }
        if (!_routes.TryGetValue(RouteName.Text.Trim(), out var steps)) return;
        _playing = true;
        PlayButton.Content = "■ Stop";
        RecordButton.IsEnabled = RouteName.IsEnabled = false;
        foreach (var step in steps)
        {
            await Task.Delay(step.WaitMs);
            if (!_playing || _state != "running") break;
            if (KeyMap.All.FirstOrDefault(k => k.Label == step.Label) is { } entry) await Send(entry);
        }
        _playing = false;
        PlayButton.Content = "▶ Play";
        RecordButton.IsEnabled = RouteName.IsEnabled = true;
    }

    private void ShowLog()
    {
        var follow = LogText.VerticalOffset + LogText.ViewportHeight >= LogText.ExtentHeight - 4;      // not while scrolled up
        var filter = LogFilter.Text;
        LogText.Text = string.Join("\n", _logs.GetValueOrDefault(_source, "").Split('\n')
            .Where(l => l.Trim().Length > 0 && l.Contains(filter, StringComparison.OrdinalIgnoreCase)));
        if (follow) LogText.ScrollToEnd();
    }

    private void OnFilter(object sender, TextChangedEventArgs e) => ShowLog();

    /// <summary>Back to driving the CIC with the keyboard.</summary>
    private void OnScreenClick(object sender, MouseButtonEventArgs e) { Keyboard.ClearFocus(); Focus(); }

    /// <summary>A button with its keyboard key written under it: the legend.</summary>
    private void AddButton(KeyMap.Entry entry)
    {
        var button = new Button { Content = entry.Label, ToolTip = entry.Does };
        button.Click += async (_, _) => await Send(entry);
        var column = new StackPanel();
        column.Children.Add(button);
        column.Children.Add(new TextBlock { Text = entry.Shown, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.6, FontSize = 11 });
        (entry.Knob ? KnobButtons : CarButtons).Children.Add(column);
    }

    private async Task Run()
    {
        try { _agent = await Agent.Start(); }
        catch (Exception e) { StatusText.Text = e.Message; return; }
        _agents[_agent.Settings.Unit] = _agent;
        try { _routes = Routes.Load(RoutesFile); ShowRoutes(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { _problem = "routes.json: " + e.Message; }
        foreach (var name in _agent.Settings.Tasks?.Keys ?? Enumerable.Empty<string>())
        {
            var button = new Button { Content = name };
            button.Click += async (_, _) => await RunTask(name);
            TaskButtons.Children.Add(button);
        }
        _ = Watch();
        _ = FollowLogs();
        while (_agent.Alive)
        {
            // one request at a time: a slow emulator slows the picture, nothing piles up
            if (_state != "stopped")
                try
                {
                    var frame = await _agent.Screen();
                    if (!frame.AsSpan().SequenceEqual(_frame)) { Show(_frame = frame); _lastActivity = Environment.TickCount64; }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or NotSupportedException or IOException) { await Task.Delay(1000); }
            // every frame costs the emulator CPU: fast only while the picture moves or keys are pressed
            await Task.Delay(Environment.TickCount64 - _lastActivity < 1000 ? 30 : 300);
        }
    }

    private async Task Watch()
    {
        while (_agent!.Alive)
        {
            try
            {
                var asked = _agent;
                await ListUnits();
                var s = await asked.Status();
                if (asked != _agent) continue;              // switched meanwhile
                _state = s.GetProperty("state").GetString()!;
                var ready = s.GetProperty("hmi_ready").GetBoolean();
                StartButton.IsEnabled = _state == "stopped";
                StopButton.IsEnabled = _state is "running" or "hung";
                RestartButton.IsEnabled = StopButton.IsEnabled;
                FilesButton.IsEnabled = ToolsButton.IsEnabled = _state == "running" && ready;
                _task = s.TryGetProperty("task", out var t) ? $"   |   {t.GetProperty("name").GetString()}: {t.GetProperty("state").GetString()}" : "";
                Volume.Connect(s.TryGetProperty("audio", out var audio) ? audio.GetInt32() : 0);
                if (_restart && _state == "stopped") { _restart = false; OnStart(this, new RoutedEventArgs()); }
                if (_state == "stopped")
                {
                    Screen.Source = null;
                    _frame = [];
                    // the next boot has new logs: forget this one's, keep the build output
                    foreach (var name in _logs.Keys.Where(n => n != "build").ToList()) { _logs[name] = ""; _logOffsets.Remove(name); }
                }
                var usb = _usb.TryGetValue(_agent.Settings.Unit, out var ids) && ids.Count > 0 ? $"   |   USB {string.Join(" ", ids)}" : "";
                var shown = _state switch { "running" => ready ? "ready" : "booting", "hung" => "not answering", _ => _state };
                var error = s.TryGetProperty("error", out var why) ? "\n" + why.GetString() : "";
                Status($"unit {_agent.Settings.Unit}: {shown}{usb}{_task}{error}");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { Status("agent does not answer: " + e.Message); }
            await Task.Delay(2000);
        }
        StartButton.IsEnabled = StopButton.IsEnabled = false;
        StatusText.Text = "the agent ended. Restart the Workbench.\n" + _agent.Errors;
    }

    private async Task ListUnits()
    {
        var units = (await _agent!.Units()).EnumerateArray().Select(u => new UnitItem(u.GetProperty("name").GetString()!,
            u.GetProperty("profile").GetString()!, u.GetProperty("running").GetBoolean(),
            u.GetProperty("var").GetString()!)).ToList();
        if (units.SequenceEqual(_units.Values) || UnitBox.IsDropDownOpen) return;
        _units.Clear();
        foreach (var u in units) _units[u.Name] = u;
        _listing = true;
        UnitBox.ItemsSource = units;
        UnitBox.SelectedItem = units.FirstOrDefault(u => u.Name == _agent.Settings.Unit);
        _listing = false;
    }

    /// <summary>The unit's agent, started on first use.  Agents stay for the life of the window.</summary>
    private async Task<Agent> AgentFor(UnitItem unit)
    {
        if (_agents.TryGetValue(unit.Name, out var agent) && agent.Alive && agent.Var == unit.Var) return agent;
        return _agents[unit.Name] = await Agent.Start(unit.Name, unit.Profile, unit.Var);
    }

    private async void OnUnit(object sender, SelectionChangedEventArgs e)
    {
        if (_listing || UnitBox.SelectedItem is not UnitItem unit || unit.Name == _agent?.Settings.Unit) return;
        UnitBox.IsEnabled = false;
        try
        {
            var next = await AgentFor(unit);
            _files?.Close();                                // they belong to the unit that was on show
            _tools?.Close();
            (_agent, _state, _restart, _playing, _recording, _problem, _task) = (next, "stopped", false, false, null, "", "");
            RecordButton.Content = "● Record";
            PlayButton.IsEnabled = RouteName.IsEnabled = true;
            Screen.Source = null;
            _frame = [];
            _logs.Clear();
            _logOffsets.Clear();
            LogSources.Children.Clear();
            _source = "console";
            ShowLog();
            StartButton.IsEnabled = StopButton.IsEnabled = RestartButton.IsEnabled = FilesButton.IsEnabled = ToolsButton.IsEnabled = false;
            Status($"unit {unit.Name}: …");
        }
        catch (Exception ex) { _problem = ex.Message; }
        finally { UnitBox.IsEnabled = true; OnScreenClick(this, null!); }
    }

    private async void OnStartAll(object sender, RoutedEventArgs e) => await ForAll(u => !u.Running, a => a.Post("/start", StartBody(a)));

    // no forced stop here: a unit that cannot sync is reported and left running
    private async void OnStopAll(object sender, RoutedEventArgs e) => await ForAll(u => u.Running, a => a.Post("/stop"));

    private async Task ForAll(Func<UnitItem, bool> which, Func<Agent, Task> act)
    {
        StartAllButton.IsEnabled = StopAllButton.IsEnabled = false;
        var failed = new List<string>();
        await Task.WhenAll(_units.Values.Where(which).ToList().Select(async u =>
        {
            try { await act(await AgentFor(u)); }
            catch (Exception ex) { failed.Add($"{u.Name}: {ex.Message}"); }
        }));
        _problem = string.Join("; ", failed);
        StartAllButton.IsEnabled = StopAllButton.IsEnabled = true;
    }

    private void Status(string state) => StatusText.Text = _problem == "" ? state : $"{state}  —  {_problem}";

    private void Show(byte[] png)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        Screen.Source = image;
    }

    private void OnScreenResized(object sender, SizeChangedEventArgs e) => FitScreen();

    /// <summary>No bars beside the booted CIC screen: the window's height follows its width.</summary>
    private void FitScreen()
    {
        if (WindowState != WindowState.Normal || ScreenHost.ActualWidth <= 0) return;
        var extra = ScreenHost.ActualHeight - ScreenHost.ActualWidth * Shape;
        if (Math.Abs(extra) > 1) Height = Math.Max(MinHeight, ActualHeight - extra);
    }

    private async Task Send(KeyMap.Entry entry)
    {
        if (_agent is not { Alive: true } || _state != "running") return;
        _lastActivity = Environment.TickCount64;
        if (_recording != null)
        {
            _recording.Add(new(entry.Label, Routes.Wait(_lastPress, _lastActivity)));
            _lastPress = _lastActivity;
        }
        await _keys.WaitAsync();
        try { await _agent.Post(entry.Path, entry.Body); _problem = ""; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { _problem = e.Message; }
        finally { _keys.Release(); }
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        try { await _agent!.Post("/start", StartBody(_agent)); _problem = ""; _state = "starting"; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _problem = ex.Message; }
    }

    private object? StartBody(Agent agent) => _usb.TryGetValue(agent.Settings.Unit, out var ids) && ids.Count > 0 ? new { usb = string.Join(",", ids) } : null;

    /// <summary>A menu of the PC's USB devices, each with what can be done with it.</summary>
    private async void OnUsb(object sender, RoutedEventArgs e)
    {
        if (_agent == null) return;
        var agent = _agent;                             // the unit the menu is for, also after the view switches
        var (unit, distro) = (agent.Settings.Unit, agent.Settings.Distro);
        var menu = new ContextMenu { PlacementTarget = UsbButton };
        try
        {
            foreach (var d in await Usb.List())
            {
                var used = _usb.GetValueOrDefault(unit)?.Contains(d.Id) == true;
                // "__": a single underscore in a header is an access key
                var item = new MenuItem { Header = $"{d.BusId}  {d.Id}  {d.Name}{(used ? $"  (for {unit})" : d.Attached ? "  (in WSL)" : "")}".Replace("_", "__") };
                var give = new MenuItem { Header = $"Give to unit {unit}".Replace("_", "__"), IsEnabled = !used };
                give.Click += async (_, _) => await UsbAction(() => Give(d, agent, distro));
                var back = new MenuItem { Header = "Return to Windows", IsEnabled = d.Shared || d.Attached };
                back.Click += async (_, _) => await UsbAction(async () =>
                {
                    foreach (var (u, ids) in _usb.Where(p => p.Value.Contains(d.Id)).ToList())
                    {
                        if (_agents.TryGetValue(u, out var a) && a.Alive && await Running(a))
                            try { await a.Post("/usb", new { action = "del", id = d.Id }); }
                            catch (HttpRequestException ex) when (ex.Message.Contains("not found")) { }     // the unit never had it
                        ids.Remove(d.Id);                       // only once it is out of the unit
                    }
                    await Usb.Return(d);
                    _problem = $"{d.Name} is back in Windows";
                });
                item.Items.Add(give);
                item.Items.Add(back);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }
        catch (Exception ex) { _problem = "usbipd-win: " + ex.Message; Status(""); }
    }

    private static async Task<bool> Running(Agent agent) => (await agent.Status()).GetProperty("state").GetString() != "stopped";

    private async Task Give(Usb.Device d, Agent agent, string distro)
    {
        var unit = agent.Settings.Unit;
        if (!d.Attached)
        {
            _problem = $"checking {d.Name}…";
            var (why, storage) = await Usb.Check(d);
            if (why != null) { _problem = ""; MessageBox.Show(this, $"{d.Name} stays in Windows: {why}.", "CIC Workbench"); return; }
            var steps = (d.Shared ? "" : "- share it with usbipd (Windows asks for administrator rights)\n")
                + $"- write a udev rule for {d.Id} in WSL ({distro}) as root\n- attach it to WSL";
            if (MessageBox.Show(this, $"Give {d.Name} to unit {unit}? Windows cannot use it until you return it.\n\n{(storage ? Usb.StorageWarning + "\n\n" : "")}{steps}", "CIC Workbench",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) { _problem = ""; return; }
            await Usb.Attach(d, distro);
        }
        if (!_usb.TryGetValue(unit, out var mine)) _usb[unit] = mine = [];
        if (await Running(agent)) await agent.Post("/usb", new { action = "add", id = d.Id });       // plugged in like into the car
        mine.Add(d.Id);
        _problem = "";
    }

    private async Task UsbAction(Func<Task> act)
    {
        UsbButton.IsEnabled = false;
        try { await act(); }
        catch (Exception ex) { _problem = ex.Message; }
        finally { UsbButton.IsEnabled = true; }
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        _restart = false;
        await Stop();
    }

    private async Task Stop()
    {
        StopButton.IsEnabled = false;
        Status("stopping: writing the unit's files to disk…");
        try { await _agent!.Post("/stop"); _problem = ""; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var answer = MessageBox.Show(this, ex.Message + "\n\nStop anyway? Files the unit has not written yet may be lost.",
                "CIC Workbench", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) { _problem = ex.Message; _restart = false; return; }
            try { await _agent!.Post("/stop", new { force = true }); _problem = ""; }
            catch (Exception again) when (again is HttpRequestException or TaskCanceledException) { _problem = again.Message; }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _problem = ex.Message; }
    }
}
