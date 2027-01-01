using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Workbench;

public partial class MainWindow : Window
{
    private Agent? _agent;                              // the agent of the unit on show
    private readonly bool _preview;                     // only rendered (--screenshot): as with a live agent
    private readonly Dictionary<string, Agent> _agents = [];
    private readonly Dictionary<string, UnitItem> _units = [];
    private bool _listing;                              // the unit list is being rebuilt: not the user's choice

    private sealed record UnitItem(string Name, string Profile, bool Running, string Var)
    {
        public override string ToString() => Running ? "● " + Name : "    " + Name;
    }
    private string _state = "stopped";
    private bool _ready;                                // the HMI takes input
    private string _why = "";                           // why the last start failed
    private string _stale = "";                         // the status loop's banner: goes when its cause does
    private long _since = Environment.TickCount64;      // when _state last changed
    private readonly Dictionary<string, string> _busy = [];      // unit -> what is being done to it ("stopping"...)
    private readonly SemaphoreSlim _keys = new(1);      // presses arrive in the order they were made
    private long _lastTurn, _lastActivity;              // Environment.TickCount64
    private byte[] _frame = [];
    private readonly Dictionary<string, long> _logOffsets = [];
    private readonly Dictionary<string, LogBuffer> _logs = [];
    private bool _apps;                                 // the running unit has the app platform
    private bool _combox = true;                        // the next start has the simulated Combox
    private bool _startApps;                            // the next start has the app platform
    private long? _uptime;                              // TickCount64 when the unit's session began
    private readonly Queue<long> _changes = [];         // when the picture changed, the last 3 s
    private long _changed, _fetchMs;
    private bool _picture;                              // the screen shows something, not black
    private long _bootFrom = Environment.TickCount64;   // when this boot began
    private readonly CodingStore _coding = new();
    private string _note = "";
    // the car's boot picture per unit, read once from its flash; kept in memory only (BMW's, never written anywhere)
    private readonly Dictionary<string, Task<BitmapSource?>> _splashes = [];
    private string _source = "console";
    private FilesWindow? _files;
    private ToolsWindow? _tools;
    private Dictionary<string, List<Routes.Step>> _routes = [];
    private List<Routes.Step>? _recording;
    private long? _lastPress;
    private CancellationTokenSource? _playing;
    private readonly Dictionary<string, HashSet<string>> _usb = [];     // unit -> vid:pid of the devices it has
    private string? _task;                              // "name: state" of the last build or push
    private bool _taskRunning;
    private readonly List<Button> _input = [];          // the buttons that drive the unit
    private const double Shape = 480.0 / 1280.0;        // height / width of the CIC screen; boot frames of another size get black bars

    public MainWindow() : this(false) { }

    internal MainWindow(bool preview)
    {
        _preview = preview;
        InitializeComponent();
        Volume.Turned += OnVolumeTurned;
        Volume.Muting += OnVolumeMuting;
        AddButtons();
        RouteName.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateUi()));
        RouteName.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(UpdateUi);
        if (!preview) Loaded += async (_, _) => await Run();
        var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        clock.Tick += (_, _) => { ShowStats(); ShowScreenState(); };
        clock.Start();
        Closing += OnClosing;
        Closed += (_, _) => { foreach (var a in _agents.Values) a.Dispose(); };
        PreviewKeyDown += OnKey;
        UpdateUi();
    }

    /// <summary>For --screenshot: the window as with a ready unit, no agent.</summary>
    internal void Preview(string? sample)
    {
        (_state, _ready) = ("running", true);
        _listing = true;                                    // no agent for the sample unit
        UnitBox.ItemsSource = new[] { new UnitItem("f25", "f25", true, "") };
        UnitBox.SelectedIndex = 0;
        foreach (var name in new[] { "Build plugin", "Push plugin", "Build image" }) AddTask(name, "a command from workbench/local.json");
        (_apps, _uptime, _changed, _fetchMs) = (true, Environment.TickCount64 - 754_000, Environment.TickCount64 - 2000, 24);
        if (sample != null) Screen.Source = Decode(File.ReadAllBytes(sample));
        (_frame, _picture) = ([0], true);
        UpdateUi();
        ShowStats();
    }

    /// <summary>For --screenshot: the log panel with example lines.</summary>
    internal void ShowLogs(bool open = true)
    {
        if (!open) { LogPanel.IsExpanded = false; return; }
        var log = _logs["console"] = new LogBuffer();
        log.Add("srv-starter-QNX: starting HmiMain\n", DateTime.MinValue);
        log.Add("layermanager: context 3 shown\nHmiMain: menu drawn\n", new DateTime(2026, 1, 1, 12, 34, 56));
        foreach (var name in new[] { "console", "emulator", "mtp" }) AddSource(name);
        ShowLog();
        LogPanel.IsExpanded = true;
        Height = 1000;
        UpdateLayout();
    }

    private void ShowStats()
    {
        var now = Environment.TickCount64;
        while (_changes.Count > 0 && now - _changes.Peek() > 3000) _changes.Dequeue();
        Uptime.Text = _state == "running" && _uptime is { } up ? $"uptime {TimeSpan.FromMilliseconds(now - up):hh\\:mm\\:ss}" : "uptime —";
        ScreenStats.Text = _frame.Length == 0 ? "screen: —"
            : $"screen: {_changes.Count / 3.0:0.0} changes/s · fetch {_fetchMs} ms · last change {(now - _changed) / 1000} s ago";
    }

    private void AddTask(string name, string command)
    {
        var button = new Button { Content = name, ToolTip = $"run in WSL, output in the build log:\n{command}" };
        button.Click += async (_, _) => await RunTask(name);
        TaskButtons.Children.Add(button);
        TaskCard.Visibility = Visibility.Visible;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _files?.Close();                                // it asks about unsaved changes
        e.Cancel = _files != null;
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;       // typing in the filter or reading a log
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var button = (e.Key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) switch
            {
                (Key.R, true) => StopButton,
                (Key.R, false) => StartButton.IsEnabled ? StartButton : RestartButton,
                (Key.S, false) => ShotButton,
                (Key.C, false) when Screen.Source != null => CopyScreen(),
                _ => null,
            };
            if (button is not { IsEnabled: true }) return;
            e.Handled = true;
            if (!e.IsRepeat) button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || KeyMap.Translate(e.Key) is not { } entry) return;
        e.Handled = true;
        if (e.IsRepeat && (!entry.Repeats || Environment.TickCount64 - _lastTurn < 90)) return;      // the CIC follows ~11 detents/s
        _lastTurn = Environment.TickCount64;
        await Send(entry);
    }

    private Button? CopyScreen()
    {
        OnCopyScreen(this, new RoutedEventArgs());
        return null;
    }

    private async void OnScreenWheel(object sender, MouseWheelEventArgs e)
    {
        if (Environment.TickCount64 - _lastTurn < 90) return;
        _lastTurn = Environment.TickCount64;
        await Send(KeyMap.All.First(k => k.Path == "/rot" && (int)k.Body["n"] == (e.Delta > 0 ? -1 : 1)));
    }

    private void AddButtons()
    {
        // the knob as it lies under the hand; "" leaves a gap
        foreach (var label in new[] { "⟲ turn", "▲", "turn ⟳", "◀", "● press", "▶", "● long", "▼", "" })
            if (label == "") KnobButtons.Children.Add(new Border());
            else AddButton(KnobButtons, KeyMap.All.First(k => k.Label == label));
        foreach (var entry in KeyMap.All.Where(k => k.Group == KeyMap.Group.Buttons)) AddButton(CarButtons, entry);
        foreach (var entry in KeyMap.All.Where(k => k.Group == KeyMap.Group.Wheel)) AddButton(WheelButtons, entry);
    }

    /// <summary>A button with its keyboard key written under its name: the legend.</summary>
    private void AddButton(Panel panel, KeyMap.Entry entry)
    {
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = entry.Label, HorizontalAlignment = HorizontalAlignment.Center });
        content.Children.Add(new TextBlock { Text = entry.Shown, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.55, FontSize = 10 });
        var button = new Button { Content = content, Padding = new Thickness(4, 2, 4, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
        System.Windows.Automation.AutomationProperties.SetName(button, entry.Does);
        button.Click += async (_, _) => await Send(entry);
        // right click: the long form of the same control
        var held = entry.Path switch
        {
            "/rot" => entry with { Body = new() { ["n"] = 5 * (int)entry.Body["n"] } },
            "/button" when ((string)entry.Body["name"]).StartsWith("fav") => entry with { Body = new() { ["name"] = entry.Body["name"], ["secs"] = 3.2 } },
            "/key" when entry.Group == KeyMap.Group.Buttons && (string)entry.Body["name"] != "quit" => entry with { Path = "/hold", Body = new() { ["name"] = entry.Body["name"], ["secs"] = 2 } },
            _ => null,
        };
        button.ToolTip = $"{entry.Does}\nkey: {entry.Shown}" + held?.Path switch
        {
            "/rot" => "\nright click: 5 steps",
            "/hold" => "\nright click: hold 2 s",
            "/button" => "\nright click: hold 3 s (stores)",
            _ => "",
        };
        if (entry.Path == "/button") button.ToolTip = $"{entry.Does.Split(';')[0]}\nkey: {entry.Shown}" + (held != null ? "\nright click: hold 3 s (stores)" : "");
        if (held != null) button.MouseRightButtonUp += async (_, _) => await Send(held);
        _input.Add(button);
        panel.Children.Add(button);
    }

    // ---- what the window shows ----

    private bool CanDrive => _state == "running" && _ready;

    /// <summary>The one place that says which button works when.</summary>
    private void UpdateUi()
    {
        var unit = _agent?.Settings.Unit;
        var doing = unit == null ? null : _busy.GetValueOrDefault(unit);
        var alive = _preview || _agent is { Alive: true };
        var idle = alive && doing == null;
        StartButton.IsEnabled = idle && _state == "stopped";
        ComboxBox.IsEnabled = idle;
        ComboxBox.IsChecked = _combox;
        AppsBox.IsEnabled = idle;
        AppsBox.IsChecked = _startApps;
        StopButton.IsEnabled = RestartButton.IsEnabled = idle && _state is "running" or "hung";
        // only when the unit may be stuck: booting, not answering, or busy with a start or stop
        KillButton.Visibility = alive && (_state is "starting" or "hung" || _state == "running" && (!_ready || doing != null)) ? Visibility.Visible : Visibility.Collapsed;
        FilesButton.IsEnabled = alive && CanDrive;
        InstallButton.IsEnabled = alive && CanDrive && !_taskRunning;
        ToolsButton.IsEnabled = alive && _state != "stopped";       // also a unit that hangs in its boot: Debug
        ShotButton.IsEnabled = CopyItem.IsEnabled = _frame.Length > 0;
        ResetItem.IsEnabled = alive && CanDrive;
        PhoneItem.IsEnabled = alive && CanDrive && _apps;
        foreach (var b in _input) b.IsEnabled = CanDrive;
        RecordButton.IsEnabled = _playing == null && (_recording != null || CanDrive);
        PlayButton.IsEnabled = _recording == null && (_playing != null || CanDrive && _routes.ContainsKey(RouteName.Text.Trim()));
        RecordButton.Content = _recording == null ? "● Record" : $"■ Save ({_recording.Count})";
        PlayButton.Content = _playing == null ? "▶ Play" : "■ Stop";
        RouteName.IsEnabled = _recording == null && _playing == null;
        foreach (var b in TaskButtons.Children.OfType<Button>()) b.IsEnabled = !_taskRunning;

        var (text, colour) = doing != null ? (doing + "…", Colors.Orange) : _state switch
        {
            "running" when _ready => ("ready", Colors.LimeGreen),
            "running" => ("booting", Colors.Orange),
            "starting" => ("starting", Colors.Orange),
            "hung" => ("not answering", Colors.OrangeRed),
            _ => ("stopped", Colors.Gray),
        };
        var waiting = doing != null || _state == "starting" || _state == "running" && !_ready;
        if (waiting && doing == null) text += $" {TimeSpan.FromMilliseconds(Environment.TickCount64 - _bootFrom):m\\:ss}";
        if (_agent != null || _preview) StatusText.Text = alive ? text : "agent ended";
        StatusText.ToolTip = alive ? text : "the agent ended: restart the Workbench";
        List<string> extra = [];
        if (unit != null && _usb.GetValueOrDefault(unit) is { Count: > 0 } ids) extra.Add("USB " + string.Join(" ", ids));
        if (_task != null) extra.Add(_task);
        Extra.Text = string.Join("   |   ", extra);
        StateDot.Fill = new SolidColorBrush(alive ? colour : Colors.Gray);
        Progress.Visibility = waiting || _taskRunning ? Visibility.Visible : Visibility.Hidden;
        ShowScreenState();
    }

    private BitmapSource? _previewSplash;     // --screenshot only

    private async Task<BitmapSource?> ReadSplash(Agent agent)
    {
        try { return Decode(await agent.Splash()); }
        catch (Exception e) when (e is HttpRequestException or NotSupportedException or IOException)
        {
            return null;                    // no car flash for this profile: plain black
        }
    }

    private void ShowScreenState()
    {
        var seconds = (int)((Environment.TickCount64 - _bootFrom) / 1000);
        var (splash, hint) = BootView.Decide(_state, _ready, _picture && Screen.Source != null, seconds);
        Splash.Visibility = splash ? Visibility.Visible : Visibility.Collapsed;
        var picture = _agent != null && _splashes.GetValueOrDefault(_agent.Settings.Unit) is { IsCompletedSuccessfully: true } read ? read.Result : _previewSplash;
        SplashImage.Source = picture;
        SplashText.Text = $"starting the unit  {TimeSpan.FromSeconds(seconds):m\\:ss}";
        ScreenHint.Text = hint;
        ScreenHint.Visibility = hint == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Whether a frame shows anything: a sample of its pixels.</summary>
    private static bool NotBlack(BitmapSource image)
    {
        var bgr = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        var pixels = new byte[bgr.PixelWidth * bgr.PixelHeight * 4];
        bgr.CopyPixels(pixels, bgr.PixelWidth * 4, 0);
        var lit = 0;
        for (var i = 0; i + 2 < pixels.Length; i += 4 * 97)
            if (pixels[i] > 24 || pixels[i + 1] > 24 || pixels[i + 2] > 24) lit++;
        return lit > 20;
    }

    /// <summary>For --screenshot: a unit that is booting.</summary>
    internal void PreviewBoot(string? splash = null)
    {
        if (splash != null) _previewSplash = Decode(File.ReadAllBytes(splash));
        LogPanel.IsExpanded = false;
        (_state, _ready, _picture, _bootFrom, _frame) = ("running", false, false, Environment.TickCount64 - 47_000, []);
        Screen.Source = null;
        Height = 830;
        UpdateUi();
        ShowStats();
    }

    /// <summary>A message above the screen; it stays until it is closed or the next one.</summary>
    private void Notify(string text, bool error = true)
    {
        BannerText.Text = text;
        Banner.Background = new SolidColorBrush(error ? Color.FromRgb(0x5A, 0x1F, 0x1F) : Color.FromRgb(0x1F, 0x3A, 0x5A));
        Banner.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => Notify("");

    // ---- the loops ----

    private async Task Run()
    {
        try { _agent = await Agent.Start(); }
        catch (Exception e) { StatusText.Text = "no agent"; Notify(e.Message); return; }
        _agents[_agent.Settings.Unit] = _agent;
        try { _routes = Routes.Load(RoutesFile); ShowRoutes(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { Notify("routes.json: " + e.Message); }
        foreach (var (name, command) in _agent.Settings.Tasks ?? []) AddTask(name, command);
        _ = Watch();
        _ = FollowLogs();
        while (true)
        {
            // one request at a time: a slow emulator slows the picture, nothing piles up
            var asked = _agent;
            if (_state != "stopped" && asked.Alive)
                try
                {
                    var before = Environment.TickCount64;
                    var frame = await asked.Screen();
                    _fetchMs = Environment.TickCount64 - before;
                    if (asked == _agent && !frame.AsSpan().SequenceEqual(_frame))
                    {
                        var (image, picture) = await Task.Run(() => { var i = Decode(frame); return (i, NotBlack(i)); });
                        if (asked == _agent && _state != "stopped")
                        {
                            (_frame, Screen.Source, _lastActivity, _picture) = (frame, image, Environment.TickCount64, picture);
                            _changed = _lastActivity;
                            _changes.Enqueue(_changed);
                            ShotButton.IsEnabled = true;
                            ShowScreenState();
                        }
                    }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or NotSupportedException or IOException or ObjectDisposedException) { await Task.Delay(1000); }
            // every frame costs the emulator CPU: fast only while the picture moves or keys are pressed
            await Task.Delay(Environment.TickCount64 - _lastActivity < 1000 ? 30 : 300);
        }
    }

    private static BitmapImage Decode(byte[] png)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();                                  // made off the UI thread, shown on it
        return image;
    }

    private async Task Watch()
    {
        var seen = false;                               // a first status of this window
        while (true)
        {
            var asked = _agent!;
            if (asked.Alive)
                try
                {
                    await ListUnits();
                    var s = await asked.Status();
                    if (asked != _agent) continue;              // switched meanwhile
                    var state = s.GetProperty("state").GetString()!;
                    var ready = s.GetProperty("hmi_ready").GetBoolean();
                    if (state != _state) _since = Environment.TickCount64;
                    var booting = state != "stopped" && !ready && (_state == "stopped" || _ready);       // a start, or a reboot
                    (_state, _ready) = (state, ready);
                    _apps = s.TryGetProperty("apps", out var apps) && apps.GetBoolean();
                    _combox = !s.TryGetProperty("combox", out var box) || box.GetBoolean();
                    _startApps = s.TryGetProperty("start_apps", out var chosen) ? chosen.GetBoolean() : asked.Settings.Apps;
                    _uptime = s.TryGetProperty("uptime", out var up) ? Environment.TickCount64 - up.GetInt64() * 1000 : null;
                    if (booting) _bootFrom = !seen && _uptime is { } began ? began : Environment.TickCount64;      // opened mid-boot
                    seen = true;
                    if (!_splashes.ContainsKey(asked.Settings.Unit)) _splashes[asked.Settings.Unit] = ReadSplash(asked);
                    // the coding is read in the background, so that its window opens at once
                    if (!CanDrive) _coding.Drop(asked.Settings.Unit);
                    else _ = Coding(asked, background: true).ContinueWith(t => t.Exception, TaskScheduler.Default);
                    _taskRunning = false;
                    _task = null;
                    if (s.TryGetProperty("task", out var t))
                    {
                        _task = $"{t.GetProperty("name").GetString()}: {t.GetProperty("state").GetString()}";
                        _taskRunning = t.GetProperty("state").GetString() == "running";
                    }
                    var why = s.TryGetProperty("error", out var w) ? w.GetString()! : "";
                    var note = s.TryGetProperty("note", out var n) ? n.GetString()! : "";     // why a USB stick will not work
                    // a banner of this loop goes when its cause does; other banners stay
                    if (_stale != "" && _stale != why && _stale != note)
                    {
                        if (BannerText.Text == _stale) Notify("");
                        _stale = "";
                    }
                    if (why != _why && why != "") Notify(_stale = why);
                    _why = why;
                    if (note != _note && note != "") Notify(_stale = note);
                    _note = note;
                    Volume.Connect(s.TryGetProperty("audio", out var audio) ? audio.GetInt32() : 0);
                    if (_state == "stopped")
                    {
                        Screen.Source = null;
                        _frame = [];
                        // the next boot has new logs: forget this one's, keep the build output
                        foreach (var name in _logs.Keys.Where(n => n is not ("build" or "emulator" or "install")).ToList()) { _logs.Remove(name); _logOffsets.Remove(name); }
                    }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify(_stale = "the agent does not answer: " + e.Message); }
            else if (_why != "agent")
            {
                _why = "agent";
                Notify("the agent ended. Restart the Workbench.\n" + asked.Errors);
            }
            UpdateUi();
            await Task.Delay(2000);
        }
    }

    private async Task FollowLogs()
    {
        while (true)
        {
            var asked = _agent!;
            // only while the panel is open: each read costs the emulated unit an FTP session
            if (LogPanel.IsExpanded && asked.Alive)
                try
                {
                    var sources = await asked.Logs(_logOffsets);
                    var changed = false;
                    if (asked == _agent)
                        foreach (var source in sources.EnumerateObject())
                        {
                            _logOffsets[source.Name] = source.Value.GetProperty("offset").GetInt64();
                            var added = source.Value.GetProperty("text").GetString()!;
                            var first = !_logs.TryGetValue(source.Name, out var log);
                            if (first || source.Value.GetProperty("reset").GetBoolean()) log = _logs[source.Name] = new LogBuffer();
                            log!.Add(added, first ? DateTime.MinValue : DateTime.Now);       // the first read is history: no time
                            if (!LogSources.Children.OfType<RadioButton>().Any(b => (string)b.Tag == source.Name)) AddSource(source.Name);
                            changed |= added.Length > 0 && source.Name == _source;
                        }
                    if (changed) ShowLog();
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { }      // the status bar reports the unit
            await Task.Delay(1500);
        }
    }

    private void AddSource(string name)
    {
        var tip = name switch
        {
            "console" => "the unit's serial console",
            "emulator" => "what `cic run` prints (units started from here)",
            "build" => "output of the task buttons",
            "install" => "the last stick install: progress, the script's reports, the result",
            "mtp" => "MOST messages between the HMI and the emulator's fakes",
            "apps" => "the app supervisor's log",
            "aa" => "the native Android Auto service",
            _ => "a guest log file from workbench/local.json",
        };
        var button = new RadioButton { Tag = name, Content = name, ToolTip = tip, IsChecked = name == _source, Focusable = false, Margin = new Thickness(0, 0, 12, 0),
            MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        button.Checked += (_, _) => { _source = name; ShowLog(); };
        LogSources.Children.Add(button);
    }

    private void ShowLog()
    {
        LogText.Text = _logs.TryGetValue(_source, out var log) ? log.Show(LogFilter.Text, LogTimes.IsChecked == true) : "";
        if (LogFollow.IsChecked == true) LogText.ScrollToEnd();
    }

    private void OnFilter(object sender, TextChangedEventArgs e) => ShowLog();

    private void OnLogOption(object sender, RoutedEventArgs e) => ShowLog();

    private void OnLogCopy(object sender, RoutedEventArgs e) => ToClipboard(() => Clipboard.SetText(LogText.SelectionLength > 0 ? LogText.SelectedText : LogText.Text));

    private void OnLogClear(object sender, RoutedEventArgs e) { _logs[_source] = new LogBuffer(); ShowLog(); }

    private void OnLogSave(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = $"{_agent?.Settings.Unit}-{_source}-{DateTime.Now:yyyyMMdd-HHmmss}.log" };
        if (dialog.ShowDialog(this) != true) return;
        try { File.WriteAllText(dialog.FileName, LogText.Text); Notify("log saved: " + dialog.FileName, error: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notify(ex.Message); }
    }

    private void ToClipboard(Action copy)
    {
        try { copy(); }
        catch (System.Runtime.InteropServices.ExternalException ex) { Notify("clipboard: " + ex.Message); }      // held by another program
    }

    private void OnCopyScreen(object sender, RoutedEventArgs e)
    {
        if (Screen.Source is BitmapSource image) ToClipboard(() => Clipboard.SetImage(image));
    }

    private async void OnReset(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        if (MessageBox.Show(this, $"Reboot unit {agent.Settings.Unit}?", "CIC Workbench", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        await Job(agent, "resetting", async () => await agent.Post("/reset"));
    }

    private async void OnPhoneOut(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        await Job(agent, "unplugging the phone", async () => await agent.Post("/aa/disconnect"));
    }


    private Task<CodingData> Coding(Agent agent, bool refresh = false, bool background = false)
    {
        var session = _uptime is { } began ? DateTime.Now.AddMilliseconds(began - Environment.TickCount64) : DateTime.MinValue;
        return _coding.Get(agent.Settings.Unit, session, () => ToolsWindow.ReadCoding(agent), refresh, background);
    }

    private async Task ListUnits()
    {
        var units = (await _agent!.Units()).EnumerateArray().Select(u => new UnitItem(u.GetProperty("name").GetString()!,
            u.GetProperty("profile").GetString()!, u.GetProperty("running").GetBoolean(),
            u.GetProperty("var").GetString()!)).ToList();
        if (units.SequenceEqual(_units.Values) || UnitBox.IsDropDownOpen) return;
        _units.Clear();
        foreach (var u in units) _units[u.Name] = u;
        SelectUnit(units);
    }

    private void SelectUnit(IEnumerable<UnitItem> units)
    {
        _listing = true;
        UnitBox.ItemsSource = units.ToList();
        UnitBox.SelectedItem = units.FirstOrDefault(u => u.Name == _agent!.Settings.Unit);
        _listing = false;
    }

    /// <summary>The unit's agent, started on first use.  Agents stay for the life of the window.</summary>
    private async Task<Agent> AgentFor(UnitItem unit)
    {
        if (_agents.TryGetValue(unit.Name, out var agent))
        {
            if (agent.Alive && agent.Var == unit.Var) return agent;
            if (agent != _agent) agent.Dispose();
        }
        return _agents[unit.Name] = await Agent.Start(unit.Name, unit.Profile, unit.Var);
    }

    private async void OnUnit(object sender, SelectionChangedEventArgs e)
    {
        if (_listing || UnitBox.SelectedItem is not UnitItem unit || unit.Name == _agent?.Settings.Unit) return;
        UnitBox.IsEnabled = false;
        try
        {
            _files?.Close();                                // it belongs to the unit that was on show
            if (_files != null) return;                     // unsaved changes are kept: stay
            var next = await AgentFor(unit);
            _files?.Close();
            _tools?.Close();
            _playing?.Cancel();
            (_agent, _state, _ready, _why, _recording, _task, _taskRunning, _picture, _bootFrom) =
                (next, "stopped", false, "", null, null, false, false, Environment.TickCount64);
            Screen.Source = null;
            _frame = [];
            _logs.Clear();
            _logOffsets.Clear();
            LogSources.Children.Clear();
            _source = "console";
            ShowLog();
            Notify("");
        }
        catch (Exception ex) { Notify(ex.Message); }
        finally
        {
            UnitBox.IsEnabled = true;
            if (_agent != null && (UnitBox.SelectedItem as UnitItem)?.Name != _agent.Settings.Unit) SelectUnit(_units.Values);
            UpdateUi();
            OnScreenClick(this, null!);
        }
    }

    // ---- start and stop ----

    private object? StartBody(Agent agent) => _usb.TryGetValue(agent.Settings.Unit, out var ids) && ids.Count > 0 ? new { usb = string.Join(",", ids) } : null;

    /// <summary>One start/stop job per unit: its buttons stay off until it is done, also when the view switches.</summary>
    private async Task Job(Agent agent, string doing, Func<Task> act)
    {
        var unit = agent.Settings.Unit;
        if (!_busy.TryAdd(unit, doing)) return;
        Notify("");
        UpdateUi();
        try { await act(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify($"{unit}: {ex.Message}"); }
        finally { _busy.Remove(unit); UpdateUi(); }
    }

    private async void OnCombox(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        var on = ComboxBox.IsChecked == true;
        await Job(agent, "saving", async () =>
        {
            await agent.Post("/combox", new { on });
            if (agent == _agent) _combox = on;
        });
    }

    private async void OnApps(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        var on = AppsBox.IsChecked == true;
        await Job(agent, "saving", async () =>
        {
            await agent.Post("/apps", new { on });
            if (agent == _agent) _startApps = on;
        });
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        await Job(agent, "starting", async () =>
        {
            await agent.Post("/start", StartBody(agent));
            _coding.Drop(agent.Settings.Unit);
            if (agent == _agent) (_state, _since, _bootFrom, _picture) = ("starting", Environment.TickCount64, Environment.TickCount64, false);
        });
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        await Job(agent, "stopping (writing files to disk)", () => Stop(agent));
    }

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        await Job(agent, "restarting", async () =>
        {
            if (!await Stop(agent)) return;
            for (var i = 0; i < 60 && await Running(agent); i++) await Task.Delay(1000);
            await agent.Post("/start", StartBody(agent));
        });
    }

    // not a Job: it must work while a start or stop is still waiting for the unit
    private async void OnKill(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        var unit = agent.Settings.Unit;
        if (MessageBox.Show(this, $"Force stop unit {unit}?\n\nThe emulator is killed without writing the unit's files. Files it has not written yet may be lost.",
            "CIC Workbench", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try { await agent.Post("/kill"); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify($"{unit}: {ex.Message}"); }
    }

    /// <summary>False: the user kept the unit running.</summary>
    private async Task<bool> Stop(Agent agent)
    {
        try { await agent.Post("/stop"); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var answer = MessageBox.Show(this, $"Unit {agent.Settings.Unit}: {ex.Message}\n\nStop anyway? Files the unit has not written yet may be lost.",
                "CIC Workbench", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) { Notify($"{agent.Settings.Unit}: {ex.Message}"); return false; }
            await agent.Post("/stop", new { force = true });
        }
        return true;
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        StartAllItem.IsEnabled = _units.Values.Any(u => !u.Running);
        StopAllItem.IsEnabled = _units.Values.Any(u => u.Running);
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.IsOpen = true;
    }

    private async void OnStartAll(object sender, RoutedEventArgs e) =>
        await ForAll(u => !u.Running, "Start", "starting", a => a.Post("/start", StartBody(a)));

    // no forced stop here: a unit that cannot sync is reported and left running
    private async void OnStopAll(object sender, RoutedEventArgs e) =>
        await ForAll(u => u.Running, "Stop", "stopping", a => a.Post("/stop"));

    private async Task ForAll(Func<UnitItem, bool> which, string verb, string doing, Func<Agent, Task> act)
    {
        var units = _units.Values.Where(which).ToList();
        if (units.Count == 0 || MessageBox.Show(this, $"{verb} {units.Count} unit(s): {string.Join(", ", units.Select(u => u.Name))}?", "CIC Workbench",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        var failed = new List<string>();
        await Task.WhenAll(units.Select(async u =>
        {
            try
            {
                var agent = await AgentFor(u);
                await Job(agent, doing, async () =>
                {
                    try { await act(agent); }
                    catch (Exception ex) { failed.Add($"{u.Name}: {ex.Message}"); }
                });
            }
            catch (Exception ex) { failed.Add($"{u.Name}: {ex.Message}"); }
        }));
        if (failed.Count > 0) Notify(string.Join("\n", failed));
    }

    // ---- other actions ----

    private async Task RunTask(string name)
    {
        try
        {
            Notify("");
            await _agent!.Post("/run", new { task = name });
            Follow(name, "build");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify(e.Message); }
        UpdateUi();
    }

    /// <summary>A task has started: show the log it writes.</summary>
    private void Follow(string name, string log)
    {
        (_taskRunning, _task) = (true, name + ": running");
        _logOffsets.Remove(log);
        _logs.Remove(log);
        _source = log;
        foreach (var other in LogSources.Children.OfType<RadioButton>()) other.IsChecked = (string)other.Tag == _source;
        ShowLog();
        LogPanel.IsExpanded = true;
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        var agent = _agent!;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "The top folder of a plugin's USB stick (the one with copie_scr.sh)" };
        if (dialog.ShowDialog(this) != true) return;
        if (MessageBox.Show(this, $"Run {dialog.FolderName}\\copie_scr.sh on emulated unit {agent.Settings.Unit}?\n\nIt changes this unit like the stick changes a car, and may restart it. "
                + "The folder is only read.", "CIC Workbench", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try
        {
            Notify("");
            await agent.Post("/install", new { folder = dialog.FolderName });
            if (agent == _agent) Follow("install plugin", "install");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify(ex.Message); }
        OnScreenClick(this, null!);                       // the keyboard drives the menu of the installer
        UpdateUi();
    }

    private void OnShot(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "CIC Workbench");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, $"{_agent?.Settings.Unit}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            File.WriteAllBytes(file, _frame);
            Notify("screenshot saved: " + file, error: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notify(ex.Message); }
    }

    private void OnFiles(object sender, RoutedEventArgs e)
    {
        if (_files == null)
        {
            _files = new FilesWindow(_agent) { Owner = this };
            _files.Closed += (_, _) => _files = null;
        }
        _files.Show();
        _files.Activate();
    }

    private void OnTools(object sender, RoutedEventArgs e) => ShowTools("Shell");

    private void ShowTools(string tab)
    {
        if (_tools == null)
        {
            var agent = _agent!;
            _tools = new ToolsWindow(agent, refresh => Coding(agent, refresh)) { Owner = this };
            _tools.Closed += (_, _) => _tools = null;
        }
        _tools.Show();
        _tools.Activate();
        _tools.Open(tab);
    }

    // ---- routes ----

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
            if (name == "") { Notify("type a name for the route first"); RouteName.Focus(); return; }
            (_recording, _lastPress) = ([], null);
            Notify("");
        }
        else
        {
            if (_recording.Count > 0)
            {
                _routes[name] = _recording;
                try { Routes.Save(RoutesFile, _routes); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notify(ex.Message); }
                ShowRoutes();
            }
            _recording = null;
        }
        UpdateUi();
    }

    private async void OnPlay(object sender, RoutedEventArgs e)
    {
        OnScreenClick(this, null!);
        if (_playing != null) { _playing.Cancel(); return; }
        if (!_routes.TryGetValue(RouteName.Text.Trim(), out var steps)) return;
        using var playing = _playing = new CancellationTokenSource();
        UpdateUi();
        try
        {
            foreach (var step in steps)
            {
                await Task.Delay(step.WaitMs, playing.Token);
                if (!CanDrive) break;
                if (KeyMap.All.FirstOrDefault(k => k.Label == step.Label) is { } entry) await Send(entry);
            }
        }
        catch (OperationCanceledException) { }
        _playing = null;
        UpdateUi();
    }

    // ---- input ----

    /// <summary>Back to driving the CIC with the keyboard.</summary>
    private void OnScreenClick(object sender, MouseButtonEventArgs e) { Keyboard.ClearFocus(); Focus(); }

    private void OnScreenResized(object sender, SizeChangedEventArgs e) => FitScreen();

    /// <summary>No bars beside the booted CIC screen: the window's height follows its width, as far as the monitor allows.</summary>
    private void FitScreen()
    {
        if (WindowState != WindowState.Normal || ScreenHost.ActualWidth <= 0) return;
        var extra = ScreenHost.ActualHeight - ScreenHost.ActualWidth * Shape;
        var height = Math.Clamp(ActualHeight - extra, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        if (Math.Abs(height - ActualHeight) > 1) Height = height;
    }

    /// <summary>The volume strip turned: the same steps on the unit's volume knob.</summary>
    private async void OnVolumeTurned(int n)
    {
        if (_agent is not { Alive: true } agent || !CanDrive) return;
        try { await agent.Post("/volume", new { n }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify(e.Message); }
    }

    private async void OnVolumeMuting(bool mute)
    {
        if (_agent is not { Alive: true } agent || !CanDrive) return;
        // refused while the unit's memory stand-in is off: mute then stays a matter of this PC
        try { await agent.Post("/volume", new { mute }); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { }
    }

    private async Task Send(KeyMap.Entry entry)
    {
        if (_agent is not { Alive: true } agent || !CanDrive) return;
        _lastActivity = Environment.TickCount64;
        if (_recording != null)
        {
            _recording.Add(new(entry.Label, Routes.Wait(_lastPress, _lastActivity)));
            _lastPress = _lastActivity;
            UpdateUi();
        }
        await _keys.WaitAsync();
        try { await agent.Post(entry.Path, entry.Body); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ObjectDisposedException) { Notify(e.Message); }
        finally { _keys.Release(); }
    }

    // ---- USB ----

    /// <summary>A menu of the PC's USB devices, each with what can be done with it.  The names come a moment later.</summary>
    private async void OnUsb(object sender, RoutedEventArgs e)
    {
        if (_agent == null) return;
        var agent = _agent;                             // the unit the menu is for, also after the view switches
        var menu = new ContextMenu { PlacementTarget = UsbButton, MinWidth = 380 };
        menu.Items.Add(new MenuItem { Header = "looking for USB devices…", IsEnabled = false });
        menu.IsOpen = true;
        UsbButton.IsEnabled = false;
        try
        {
            var devices = await Usb.List();
            var headers = FillUsbMenu(menu, devices, agent);
            UsbButton.IsEnabled = true;
            await Usb.Names(devices);
            foreach (var (d, item) in headers) item.Header = UsbHeader(d, Usb.Cached(d), HolderOf(d));
        }
        catch (Exception ex) { menu.IsOpen = false; Notify("USB (usbipd-win): " + ex.Message); }
        finally { UsbButton.IsEnabled = true; }
    }

    private string? HolderOf(Usb.Device d) => _usb.FirstOrDefault(p => p.Value.Contains(d.Id)).Key;

    private List<(Usb.Device, MenuItem)> FillUsbMenu(ContextMenu menu, List<Usb.Device> devices, Agent agent, string? preview = null)
    {
        var (unit, distro) = (preview ?? agent.Settings.Unit, preview != null ? "" : agent.Settings.Distro);
        var items = new List<(Usb.Device, MenuItem)>();
        menu.Items.Clear();
        if (devices.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "no USB device found: plug one in and open the menu again", IsEnabled = false });
            return items;
        }
        menu.Items.Add(new MenuItem { Header = $"USB devices of this PC (give one to unit {unit})".Replace("_", "__"), IsEnabled = false });
        // what is away from Windows first: that is what one comes back for
        foreach (var d in devices.OrderByDescending(d => HolderOf(d) != null || d.Attached).ThenBy(d => d.BusId))
        {
            var holder = HolderOf(d);
            var item = new MenuItem { Header = UsbHeader(d, Usb.Cached(d), holder), ToolTip = $"{d.Name}\nbus {d.BusId}, id {d.Id}" };
            var give = new MenuItem { Header = $"Give to unit {unit}".Replace("_", "__"), IsEnabled = holder == null };      // one unit at a time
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
                Notify($"{Usb.Title(d, Usb.Cached(d))} is back in Windows", error: false);
            });
            item.Items.Add(give);
            item.Items.Add(back);
            menu.Items.Add(item);
            items.Add((d, item));
        }
        return items;
    }

    /// <summary>Name, then where it is and what to watch out for.</summary>
    private static StackPanel UsbHeader(Usb.Device d, Usb.Info? info, string? holder)
    {
        var drive = info is { Drives.Count: > 0 };
        var where = holder != null ? $"with unit {holder}" : d.Attached ? "in WSL" : "in Windows";
        var header = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
        header.Children.Add(new TextBlock { Text = Usb.Title(d, info), FontWeight = FontWeights.SemiBold });
        var line = new TextBlock { FontSize = 11, Opacity = 0.7,
            Text = $"{where}  ·  {(drive && info!.Product != "" ? info.Product + "  ·  " : "")}{d.Id}  ·  bus {d.BusId}" };
        if (holder != null || d.Attached) (line.Foreground, line.Opacity) = (Brushes.DeepSkyBlue, 1);
        header.Children.Add(line);
        if (drive) header.Children.Add(new TextBlock { FontSize = 11, Foreground = Brushes.Orange,
            Text = holder != null || d.Attached ? "⚠ drive: Windows does not have it until returned" : "⚠ drive: close its files first; the unit can write to it" });
        return header;
    }

    /// <summary>For --screenshot: the USB menu with example devices, not opened.</summary>
    internal ContextMenu PreviewUsbMenu(List<Usb.Device> devices, Dictionary<string, Usb.Info> names)
    {
        var menu = new ContextMenu { MinWidth = 380 };
        var items = FillUsbMenu(menu, devices, null!, "f25");
        foreach (var (d, item) in items) item.Header = UsbHeader(d, names.GetValueOrDefault(d.InstanceId), d.Attached ? "f25" : null);
        return menu;
    }

    private static async Task<bool> Running(Agent agent) => (await agent.Status()).GetProperty("state").GetString() != "stopped";

    private async Task Give(Usb.Device d, Agent agent, string distro)
    {
        var unit = agent.Settings.Unit;
        if (!d.Attached)
        {
            Notify($"checking {d.Name}…", error: false);
            var (why, storage) = await Usb.Check(d);
            if (why != null && d.Shared)
            {
                // an earlier forced bind keeps Windows' drivers off, so it cannot be judged: hand it back first, then look again
                await Usb.Return(d);
                d = d with { Shared = false };
                for (var i = 0; why != null && i < 10; i++)         // Windows takes a few seconds to load them
                {
                    await Task.Delay(1000);
                    (why, storage) = await Usb.Check(d);
                }
            }
            Notify("");
            if (why != null) { MessageBox.Show(this, $"{d.Name} stays in Windows: {why}.", "CIC Workbench"); return; }
            var steps = (d.Shared ? "" : "- share it with usbipd (Windows asks for administrator rights)\n")
                + $"- write a udev rule for {d.Id} in WSL ({distro}) as root\n- attach it to WSL";
            if (MessageBox.Show(this, $"Give {d.Name} to unit {unit}? Windows cannot use it until you return it.\n\n{(storage ? Usb.StorageWarning + "\n\n" : "")}{steps}", "CIC Workbench",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            await Usb.Attach(d, distro);
        }
        if (!_usb.TryGetValue(unit, out var mine)) _usb[unit] = mine = [];
        if (await Running(agent)) await agent.Post("/usb", new { action = "add", id = d.Id });       // plugged in like into the car
        mine.Add(d.Id);
        UpdateUi();
    }

    private async Task UsbAction(Func<Task> act)
    {
        UsbButton.IsEnabled = false;
        Notify("");
        try { await act(); }
        catch (Exception ex) { Notify(ex.Message); }
        finally { UsbButton.IsEnabled = true; UpdateUi(); }
    }
}
