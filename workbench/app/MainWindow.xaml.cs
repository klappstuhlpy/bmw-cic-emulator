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
    private Agent? _agent;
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
    private string _task = "";                          // "name: state" of the last build or push
    private double _shape = 480.0 / 1280.0;             // height / width of the CIC screen, updated from each frame

    public MainWindow()
    {
        InitializeComponent();
        foreach (var entry in KeyMap.All) AddButton(entry);
        Loaded += async (_, _) => await Run();
        Closed += (_, _) => _agent?.Dispose();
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
                var s = await _agent.Status();
                _state = s.GetProperty("state").GetString()!;
                var ready = s.GetProperty("hmi_ready").GetBoolean();
                StartButton.IsEnabled = _state == "stopped";
                StopButton.IsEnabled = _state is "running" or "hung";
                RestartButton.IsEnabled = StopButton.IsEnabled;
                FilesButton.IsEnabled = ToolsButton.IsEnabled = _state == "running" && ready;
                _task = s.TryGetProperty("task", out var t) ? $"   |   {t.GetProperty("name").GetString()}: {t.GetProperty("state").GetString()}" : "";
                if (_restart && _state == "stopped") { _restart = false; OnStart(this, new RoutedEventArgs()); }
                if (_state == "stopped")
                {
                    Screen.Source = null;
                    _frame = [];
                    // the next boot has new logs: forget this one's, keep the build output
                    foreach (var name in _logs.Keys.Where(n => n != "build").ToList()) { _logs[name] = ""; _logOffsets.Remove(name); }
                }
                var shown = _state switch { "running" => ready ? "ready" : "booting", "hung" => "not answering", _ => _state };
                var error = s.TryGetProperty("error", out var why) ? "\n" + why.GetString() : "";
                Status($"unit {_agent.Settings.Unit}: {shown}{_task}{error}");
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { Status("agent does not answer: " + e.Message); }
            await Task.Delay(2000);
        }
        StartButton.IsEnabled = StopButton.IsEnabled = false;
        StatusText.Text = "the agent ended. Restart the Workbench.\n" + _agent.Errors;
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
        var shape = (double)image.PixelHeight / image.PixelWidth;
        if (Math.Abs(shape - _shape) > 0.001) { _shape = shape; FitScreen(); }
    }

    private void OnScreenResized(object sender, SizeChangedEventArgs e) => FitScreen();

    /// <summary>No bars beside the CIC screen: the window's height follows its width.</summary>
    private void FitScreen()
    {
        if (WindowState != WindowState.Normal || ScreenHost.ActualWidth <= 0) return;
        var extra = ScreenHost.ActualHeight - ScreenHost.ActualWidth * _shape;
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
        try { await _agent!.Post("/start"); _problem = ""; _state = "starting"; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _problem = ex.Message; }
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
