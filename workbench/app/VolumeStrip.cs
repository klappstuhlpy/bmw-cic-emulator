using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Workbench;

/// <summary>The mixer strip at the right edge: plays the unit's sound (emulator/aahost/audiosink.py: 16 bit, 48 kHz, stereo) through
/// the PC's default output, with fader, mute and a peak meter behind both.</summary>
public sealed class VolumeStrip : DockPanel
{
    private readonly Meter _meter = new();
    private int _port;
    private CancellationTokenSource? _stop;

    /// <summary>The fader or the wheel turned by this many knob steps (+ louder): the unit gets them as its volume knob.</summary>
    public event Action<int>? Turned;

    /// <summary>Mute toggled (the unit's memory stand-in for a volume popup follows it, if it is on).</summary>
    public event Action<bool>? Muting;

    public VolumeStrip()
    {
        Width = 90;
        var mute = new ToggleButton { Content = "Mute", Focusable = false, Width = 78, MinHeight = 36, FontSize = 14, Margin = new Thickness(0, 6, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A)), ToolTip = "silence the unit's sound on this PC" };
        mute.Click += (_, _) => Muting?.Invoke(_meter.Muted = mute.IsChecked == true);
        var values = new UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 0) };
        var gain = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xA8, 0xFF)) };
        var peak = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center };
        values.Children.Add(gain);
        values.Children.Add(peak);
        SetDock(mute, Dock.Bottom);
        SetDock(values, Dock.Bottom);
        Children.Add(mute);
        Children.Add(values);
        Children.Add(_meter);
        _meter.ToolTip = "the unit's sound on this PC: drag or scroll the fader: it turns the unit's volume knob and sets the level on this PC (middle = as sent, above = louder, double-click = back to 0 dB); the bars show the level";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            _meter.Tick();
            gain.Text = Meter.Show(_meter.FaderDb);
            peak.Text = Meter.Show(_meter.PeakDb);
            if (_meter.TakeSteps() is var n && n != 0) Turned?.Invoke(n);
        };
        timer.Start();
    }

    /// <summary>The unit's sound port; 0 = none.</summary>
    public void Connect(int port)
    {
        if (port == _port) return;
        _port = port;
        _stop?.Cancel();
        if (port == 0) return;
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        _ = Task.Run(() => Play(port, stop));
    }

    private async Task Play(int port, CancellationToken stop)
    {
        var chunk = new byte[WaveOut.Size];
        while (!stop.IsCancellationRequested)
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, stop);
                using var output = new WaveOut();
                var stream = client.GetStream();
                while (true)
                {
                    await stream.ReadExactlyAsync(chunk, stop);
                    _meter.Feed(Scale(chunk, _meter.Gain));
                    output.Write(chunk);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
            {
                try { await Task.Delay(1000, stop); }
                catch (OperationCanceledException) { }
            }
    }

    /// <summary>Applies the gain to interleaved 16-bit stereo and returns the two peaks of what is left (1 = full scale).</summary>
    internal static (double Left, double Right) Scale(Span<byte> pcm, double gain)
    {
        var s = MemoryMarshal.Cast<byte, short>(pcm);
        int left = 0, right = 0;
        for (var i = 0; i + 1 < s.Length; i += 2)
        {
            // above 0 dB a loud sample would wrap around: it is clipped instead
            s[i] = (short)Math.Clamp(s[i] * gain, short.MinValue, short.MaxValue);
            s[i + 1] = (short)Math.Clamp(s[i + 1] * gain, short.MinValue, short.MaxValue);
            left = Math.Max(left, Math.Abs((int)s[i]));
            right = Math.Max(right, Math.Abs((int)s[i + 1]));
        }
        return (left / 32768.0, right / 32768.0);
    }

    public static bool SelfTest()
    {
        var pcm = MemoryMarshal.AsBytes<short>(new short[] { 30000, -30000 }).ToArray();
        Scale(pcm, Math.Pow(10, 12 / 20.0));
        var s = MemoryMarshal.Cast<byte, short>(pcm);
        var meter = new Meter();
        meter.Turn(-3);
        return s[0] == short.MaxValue && s[1] == short.MinValue && meter.TakeSteps() == 3 && meter.TakeSteps() == 0
            && Meter.Db(0) == 12 && Meter.Db(0.5) == 0 && double.IsNegativeInfinity(Meter.Db(1));
    }

    /// <summary>Fader with its scale, two level bars with peak hold, their scale.</summary>
    private sealed class Meter : FrameworkElement
    {
        private const double Floor = -60, Fall = 24 /* dB/s */, Top = 22, Bottom = 10;    // room for the last labels
        private static readonly double[] Marks = [12, 9, 6, 3, 0, -6, -12, -24];      // then -∞, evenly spaced: 0 dB in the middle
        private static readonly Brush Text = new SolidColorBrush(Color.FromRgb(0xB0, 0xB0, 0xB0));
        private static readonly Brush Well = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0C));
        private readonly double[] _level = [Floor, Floor], _hold = [Floor, Floor];
        private readonly long[] _held = new long[2];
        private readonly double[] _fed = new double[2];       // highest peaks since the last tick (audio thread)
        private double _position = 0.5;                       // of the fader, 0 = top; starts at 0 dB
        private long _last = Environment.TickCount64;

        public bool Muted;
        public const double Step = 0.02;       // of the fader per knob step, one notch of the mouse wheel
        private double _sent = 0.5;            // the fader position the unit's knob has been turned to

        /// <summary>Knob steps the fader has moved since the last call, at most 20 (what one request takes).</summary>
        public int TakeSteps()
        {
            var n = Math.Clamp((int)Math.Round((_sent - _position) / Step), -20, 20);
            _sent -= n * Step;
            return n;
        }
        public double FaderDb => Db(_position);
        public double Gain => Muted || double.IsNegativeInfinity(FaderDb) ? 0 : Math.Pow(10, FaderDb / 20);
        public double PeakDb => Math.Max(_hold[0], _hold[1]) is var p && p > Floor ? p : double.NegativeInfinity;

        public static string Show(double db) => double.IsNegativeInfinity(db) ? "-∞" : (db > 0.05 ? "+" : "") + db.ToString("0.0", CultureInfo.InvariantCulture);

        internal static double Db(double position)
        {
            if (position >= 0.999) return double.NegativeInfinity;
            var at = position * Marks.Length;
            var i = Math.Min((int)at, Marks.Length - 1);
            var next = i + 1 < Marks.Length ? Marks[i + 1] : Floor;
            return Marks[i] + (next - Marks[i]) * (at - i);
        }

        internal void Turn(int notches) => _position = Math.Clamp(_position + notches * Step, 0, 1);

        public void Feed((double Left, double Right) peak)
        {
            lock (_fed) { _fed[0] = Math.Max(_fed[0], peak.Left); _fed[1] = Math.Max(_fed[1], peak.Right); }
        }

        public void Tick()
        {
            var now = Environment.TickCount64;
            var fall = Fall * (now - _last) / 1000.0;
            _last = now;
            var before = (_level[0], _level[1], _hold[0], _hold[1]);
            for (var i = 0; i < 2; i++)
            {
                double peak;
                lock (_fed) { peak = _fed[i]; _fed[i] = 0; }
                var db = peak > 0 ? Math.Max(Floor, 20 * Math.Log10(peak)) : Floor;
                _level[i] = Math.Max(db, _level[i] - fall);
                if (_level[i] >= _hold[i] || now - _held[i] > 1500) { _hold[i] = _level[i]; _held[i] = now; }
            }
            if (before != (_level[0], _level[1], _hold[0], _hold[1])) InvalidateVisual();      // silence costs nothing
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) { _position = 0.5; InvalidateVisual(); return; }
            CaptureMouse();
            Drag(e);
        }
        protected override void OnMouseMove(MouseEventArgs e) { if (IsMouseCaptured) Drag(e); }
        protected override void OnMouseUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            _position = Math.Clamp(_position - e.Delta / 120 * Step, 0, 1);
            InvalidateVisual();
        }

        private void Drag(MouseEventArgs e)
        {
            var height = ActualHeight - Top - Bottom;
            if (height > 0) _position = Math.Clamp((e.GetPosition(this).Y - Top) / height, 0, 1);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext g)
        {
            var height = ActualHeight - Top - Bottom;
            if (height <= 0) return;
            g.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));      // the mouse hits everywhere
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            void Label(string text, double x, double y, bool rightAligned)
            {
                var t = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, Text, dpi);
                g.DrawText(t, new Point(rightAligned ? x - t.Width : x, y - t.Height / 2));
            }
            Label("dB", 22, 8, true);
            var step = height / Marks.Length < 14 ? 2 : 1;     // a short strip: every other number, 0 dB stays
            for (var i = 0; i <= Marks.Length; i += step)
            {
                var y = Top + height * i / Marks.Length;
                Label(i < Marks.Length ? (Marks[i] > 0 ? "+" : "") + Marks[i].ToString(CultureInfo.InvariantCulture) : "-∞", 22, y, true);
                g.DrawRectangle(Text, null, new Rect(24, y, i < Marks.Length && Marks[i] == 0 ? 9 : 3, 1));    // 0 dB stands out
            }
            g.DrawRectangle(Well, null, new Rect(33, Top, 3, height));
            var handle = new Rect(28, Top + height * _position - 11, 13, 22);
            g.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)), new Pen(Brushes.White, 1.5), handle, 3, 3);
            g.DrawRectangle(Brushes.White, null, new Rect(30, handle.Y + 10.5, 9, 1.5));

            var colours = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, Top), EndPoint = new Point(0, Top + height) };
            colours.GradientStops.Add(new GradientStop(Color.FromRgb(0xF5, 0x8A, 0x23), 0));
            colours.GradientStops.Add(new GradientStop(Color.FromRgb(0xF2, 0xE9, 0x4E), 9 / -Floor));
            colours.GradientStops.Add(new GradientStop(Color.FromRgb(0x3E, 0xE0, 0x4A), 20 / -Floor));
            colours.GradientStops.Add(new GradientStop(Color.FromRgb(0x2E, 0x8B, 0x40), 1));
            double Y(double db) => Top + height * db / Floor;
            for (var i = 0; i < 2; i++)
            {
                var x = 45 + i * 10;
                g.DrawRectangle(Well, null, new Rect(x, Top, 9, height));
                g.DrawRectangle(colours, null, new Rect(x, Y(_level[i]), 9, Top + height - Y(_level[i])));
                if (_hold[i] > Floor) g.DrawRectangle(colours, null, new Rect(x, Y(_hold[i]), 9, 2));
            }
            for (var db = 0; db >= -54; db -= height / 10 < 14 ? 12 : 6)
            {
                g.DrawRectangle(Text, null, new Rect(66, Y(db), 3, 1));
                Label(db.ToString(CultureInfo.InvariantCulture), 71, Y(db), false);
            }
            Label("dB", 71, Top + height, false);
        }
    }
}

/// <summary>Windows' waveOut: a few 20 ms buffers, what finds no free one is dropped.</summary>
internal sealed class WaveOut : IDisposable
{
    public const int Size = 3840;                              // 20 ms of 48 kHz 16-bit stereo
    private const int Buffers = 25, InQueue = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Format { public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header { public nint Data; public uint Length, Recorded; public nint User; public uint Flags, Loops; public nint Next, Reserved; }

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out nint handle, int device, in Format format, nint callback, nint instance, int flags);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(nint handle, nint header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(nint handle, nint header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(nint handle, nint header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutReset(nint handle);
    [DllImport("winmm.dll")] private static extern int waveOutClose(nint handle);

    private static readonly int HeaderSize = Marshal.SizeOf<Header>();
    private static readonly int FlagsAt = (int)Marshal.OffsetOf<Header>(nameof(Header.Flags));
    private readonly nint _handle;
    private readonly nint[] _buffers = new nint[Buffers];      // each: the header, then its data

    public WaveOut()
    {
        var format = new Format { Tag = 1, Channels = 2, Rate = 48000, BytesPerSecond = 192000, Align = 4, Bits = 16 };
        if (waveOutOpen(out _handle, -1, format, 0, 0, 0) != 0) throw new IOException("no sound output");
        for (var i = 0; i < Buffers; i++)
        {
            var b = _buffers[i] = Marshal.AllocHGlobal(HeaderSize + Size);
            Marshal.StructureToPtr(new Header { Data = b + HeaderSize, Length = Size }, b, false);
            waveOutPrepareHeader(_handle, b, HeaderSize);
        }
    }

    private bool Queued(nint b) => (Marshal.ReadInt32(b, FlagsAt) & InQueue) != 0;

    public void Write(byte[] chunk)
    {
        // run dry: 100 ms of silence first, so that an uneven arrival does not crackle
        if (!_buffers.Any(Queued))
            for (var i = 0; i < 5; i++) Queue(new byte[Size]);
        Queue(chunk);
    }

    private void Queue(byte[] chunk)
    {
        var b = _buffers.FirstOrDefault(x => !Queued(x));
        if (b == 0) return;
        Marshal.Copy(chunk, 0, b + HeaderSize, Size);
        waveOutWrite(_handle, b, HeaderSize);
    }

    public void Dispose()
    {
        waveOutReset(_handle);
        foreach (var b in _buffers)
        {
            waveOutUnprepareHeader(_handle, b, HeaderSize);
            Marshal.FreeHGlobal(b);
        }
        waveOutClose(_handle);
    }
}
