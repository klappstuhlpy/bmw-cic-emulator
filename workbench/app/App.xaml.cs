using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Workbench;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        if (e.Args.Contains("--selftest")) { Shutdown(KeyMap.SelfTest() && LogBuffer.SelfTest() && CodingStore.SelfTest() && BootView.SelfTest() && VolumeStrip.SelfTest() && Routes.SelfTest() && Usb.SelfTest() ? 0 : 1); return; }
        // hidden: render the windows to PNG, off screen and without an agent:  --screenshot <folder> [sample screen.png] [boot picture.png]
        if (e.Args is ["--screenshot", var folder, .. var rest]) { Screenshots(folder, rest.FirstOrDefault(), rest.ElementAtOrDefault(1)); return; }
        new MainWindow().Show();
    }

    private void Screenshots(string folder, string? sample, string? splash)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var main = new MainWindow(preview: true);
        Snap(main, "main", () => main.Preview(sample));
        main.ShowLogs();
        Snap(main, "logs");
        Snap(main, "boot", () => main.PreviewBoot(splash));
        List<Usb.Device> usb = [new("2-3", "0000:0001", "USB Mass Storage", "a", false, false), new("1-9", "0000:0002", "Wireless adapter", "b", true, true),
            new("4-1", "0000:0003", "USB Input Device", "c", false, false)];
        var menu = main.PreviewUsbMenu(usb, new() { ["a"] = new("Flash Disk", [new("E:", "MY STICK", 32L << 30)]), ["b"] = new("802.11ac NIC", []), ["c"] = new("Gaming Keyboard", []) });
        menu.Measure(new Size(600, 800));               // drawn without opening it: nothing appears on screen
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        Save(menu, "usbmenu");
        Snap(main, "min", () => { main.ShowLogs(false); (main.Width, main.Height, main.MaxHeight) = (main.MinWidth, main.MinHeight, main.MinHeight); });    // the smallest window
        main.MaxHeight = double.PositiveInfinity;
        Snap(new FilesWindow(null), "files");
        foreach (var tab in new[] { "Shell", "Phone", "Coding", "Connect" })
        {
            var tools = new ToolsWindow(null);
            Snap(tools, "tools-" + tab.ToLowerInvariant(), () => tools.Preview(tab));
        }

        void Snap(Window w, string name, Action? fill = null)
        {
            if (!w.IsVisible)
            {
                (w.WindowStartupLocation, w.Left, w.Top, w.ShowActivated, w.ShowInTaskbar) = (WindowStartupLocation.Manual, -30000, 0, false, false);
                w.Show();
            }
            fill?.Invoke();
            var settle = new System.Windows.Threading.DispatcherFrame();          // the theme animates expanding
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => { timer.Stop(); settle.Continue = false; };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(settle);
            w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Save((FrameworkElement)w.Content, name);
        }

        void Save(FrameworkElement content, string name)
        {
            var size = new Size(content.ActualWidth + 20, content.ActualHeight + 20);
            var visual = new DrawingVisual();
            using (var g = visual.RenderOpen())
            {
                g.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), null, new Rect(size));
                g.DrawRectangle(new VisualBrush(content), null, new Rect(10, 10, content.ActualWidth, content.ActualHeight));
            }
            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var f = File.Create(Path.Combine(folder, $"after-{name}.png"));
            png.Save(f);
        }

        Shutdown(0);
    }
}
