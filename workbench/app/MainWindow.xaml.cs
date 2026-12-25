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
    private double _shape = 480.0 / 1280.0;             // height / width of the CIC screen, updated from each frame

    public MainWindow()
    {
        InitializeComponent();
        Legend.ItemsSource = KeyMap.All;
        AddButtons(KnobButtons, ("◀", Key.Left), ("▲", Key.Up), ("▼", Key.Down), ("▶", Key.Right),
            ("⟲ turn", Key.Q), ("● press", Key.Enter), ("turn ⟳", Key.E));
        AddButtons(CarButtons, ("MENU", Key.D1), ("BACK", Key.D2), ("OPTION", Key.D3), ("RADIO", Key.D4), ("CD", Key.D5),
            ("NAV", Key.D6), ("TEL", Key.D7), ("hold BACK", Key.Back));
        Loaded += async (_, _) => await Run();
        Closed += (_, _) => _agent?.Dispose();
        PreviewKeyDown += async (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || KeyMap.Translate(e.Key) is not { } entry) return;
            e.Handled = true;
            if (!e.IsRepeat || entry.Repeats) await Send(entry);
        };
    }

    private void AddButtons(Panel panel, params (string Label, Key Key)[] buttons)
    {
        foreach (var (label, key) in buttons)
        {
            var button = new Button { Content = label };
            button.Click += async (_, _) => await Send(KeyMap.Translate(key)!);
            panel.Children.Add(button);
        }
    }

    private async Task Run()
    {
        try { _agent = await Agent.Start(); }
        catch (Exception e) { StatusText.Text = e.Message; return; }
        _ = Watch();
        while (_agent.Alive)
        {
            // one request at a time: a slow emulator slows the picture, nothing piles up
            if (_state != "stopped")
                try { Show(await _agent.Screen()); }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or NotSupportedException or IOException) { await Task.Delay(1000); }
            await Task.Delay(200);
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
                StopButton.IsEnabled = _state == "running";
                if (_state == "stopped") Screen.Source = null;
                Status($"unit {_agent.Settings.Unit}: {(_state == "running" ? ready ? "ready" : "booting" : _state)}");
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
        StopButton.IsEnabled = false;
        Status("stopping: writing the unit's files to disk…");
        try { await _agent!.Post("/stop"); _problem = ""; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var answer = MessageBox.Show(this, ex.Message + "\n\nStop anyway? Files the unit has not written yet may be lost.",
                "CIC Workbench", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) { _problem = ex.Message; return; }
            try { await _agent!.Post("/stop", new { force = true }); _problem = ""; }
            catch (Exception again) when (again is HttpRequestException or TaskCanceledException) { _problem = again.Message; }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { _problem = ex.Message; }
    }
}
