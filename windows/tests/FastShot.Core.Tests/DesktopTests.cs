using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FastShot;
using Xunit;

namespace FastShot.Core.Tests;

/// <summary>Runs only with FASTSHOT_TEST_DESKTOP=1: these press real keys, move the pointer and open windows, so nobody should be
/// using the computer meanwhile.</summary>
public sealed class DesktopFactAttribute : FactAttribute
{
    public DesktopFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("FASTSHOT_TEST_DESKTOP") != "1") Skip = "FASTSHOT_TEST_DESKTOP=1 değil";
    }
}

[CollectionDefinition("Desktop", DisableParallelization = true)]
public class DesktopCollection;

/// <summary>What unit tests cannot show: that the key, the wheel and the pointer reach FastShot and other windows.</summary>
[Collection("Desktop")]
public class DesktopTests
{
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);

    static void Pump(int milliseconds, Func<bool>? until = null)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds && until?.Invoke() != true)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }

    /// <summary>A window of "another program": its own thread and message loop.</summary>
    sealed class Program : IDisposable
    {
        readonly Thread thread;
        Dispatcher dispatcher = null!;
        public PanelWindow Window = null!;

        public Program(Native.RECT bounds, Func<FrameworkElement> content)
        {
            using var ready = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                Window = new PanelWindow(content(), bounds, transparent: false);
                Window.Show();
                ready.Set();
                Dispatcher.Run();
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
        }

        public T Do<T>(Func<T> work) => dispatcher.Invoke(work);
        public void Dispose() { dispatcher.Invoke(Window.Dispose); dispatcher.InvokeShutdown(); thread.Join(2000); }
    }

    [DesktopFact]
    public void PrintScreenWorksAlthoughAnotherProgramOwnsIt() => Sta.Run(() =>
    {
        using var other = new Program(new(50, 50, 350, 250), () => new Border { Background = Brushes.SteelBlue });
        var stolen = 0;
        other.Do(() =>
        {
            other.Window.Source.AddHook((IntPtr _, int message, IntPtr _, IntPtr _, ref bool _) => { if (message == Native.WM_HOTKEY) stolen++; return IntPtr.Zero; });
            return Native.RegisterHotKey(other.Window.Handle, 7, Native.MOD_NOREPEAT, KeyCombo.VK_SNAPSHOT);
        });
        var center = HotKeyCenter.Shared;
        var fired = 0;
        try
        {
            Assert.True(center.Register(KeyCombo.PrintScreen, () => fired++));
            for (var press = 1; press <= 3; press++)
            {
                keybd_event(0x2C, 0, 0, UIntPtr.Zero); keybd_event(0x2C, 0, 2, UIntPtr.Zero);
                var wanted = press;
                Pump(2000, () => fired == wanted);
                Assert.Equal(press, fired);
                // Another window coming to the front renews the hook.
                other.Do(() => { other.Window.Activate(); return 0; });
                Pump(700);
            }
            Assert.Equal(0, stolen);
            // While a capture is open the key brings it back instead.
            var raised = 0;
            center.Suspend(() => raised++);
            keybd_event(0x2C, 0, 0, UIntPtr.Zero); keybd_event(0x2C, 0, 2, UIntPtr.Zero);
            Pump(2000, () => raised == 1);
            Assert.Equal((1, 3), (raised, fired));
            center.Resume();
        }
        finally { center.UnregisterAll(); other.Do(() => Native.UnregisterHotKey(other.Window.Handle, 7)); }
    });

    [DesktopFact]
    public void AFloatingBarFollowsThePointerAndStaysThere() => Sta.Run(() =>
    {
        var panel = new PanelWindow(new Border { Background = Brushes.Black }, new(300, 300, 500, 340), transparent: true, activatable: false);
        var dropped = 0;
        var drag = new PanelDrag(panel, () => dropped++);
        panel.Show(activate: false);
        Pump(300);
        Native.SetCursorPos(320, 320); Pump(100);
        mouse_event(2, 0, 0, 0, UIntPtr.Zero); Pump(100);
        for (var step = 1; step <= 26; step++) { Native.SetCursorPos(320 + step * 5, 320 - step * 6); Pump(20); }
        mouse_event(4, 0, 0, 0, UIntPtr.Zero); Pump(300, () => dropped > 0);
        var bounds = panel.Bounds;
        Assert.Equal((430, 144, 200, 40), (bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        Assert.True(drag.Moved); Assert.Equal(1, dropped);
        Native.SetCursorPos(600, 500); Pump(100);
        Assert.Equal(430, panel.Bounds.Left);
        panel.Dispose();
    });

    static BitmapSource Noise(int width, int height, int seed)
    {
        // 6 px blocks: detailed, and still the same after the window is drawn at any position.
        var random = new Random(seed); var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y += 6)
            for (var x = 0; x < width; x += 6)
            {
                var color = random.Next() | unchecked((int)0xFF000000);
                for (var v = y; v < Math.Min(height, y + 6); v++)
                    for (var u = x; u < Math.Min(width, x + 6); u++) BitConverter.TryWriteBytes(pixels.AsSpan((v * width + u) * 4), color);
            }
        return ImageExporter.FromBgra(pixels, width, height, width * 4);
    }

    static Image Picture(int width, int height, int seed) => new() { Source = Noise(width, height, seed), Width = width, Height = height, Stretch = Stretch.None };

    /// <summary>An app with a title bar, a side menu and a page of <paramref name="page"/> pixels that scrolls.</summary>
    static FrameworkElement App(int width, int height, int page)
    {
        var dock = new DockPanel { Background = Brushes.White };
        var title = Picture(width, 40, 1); DockPanel.SetDock(title, Dock.Top); dock.Children.Add(title);
        var menu = Picture(150, height - 40, 2); DockPanel.SetDock(menu, Dock.Left); dock.Children.Add(menu);
        dock.Children.Add(new ScrollViewer { Content = Picture(width - 150, page, 3), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden });
        return dock;
    }

    [DesktopTheory]
    [InlineData(true)]  // the app was clicked in the overlay
    [InlineData(false)] // a region was drawn around it, with the app off its middle
    public void AutoScrollCapturesTheWholePageOfAnAppWithoutTheFocus(bool chosen) => Sta.Run(() =>
    {
        const int width = 450, height = 340, page = 700;
        Native.RECT place = new(40, 40, 40 + width, 40 + height);
        using var app = new Program(place, () => App(width, height, page));
        using var focused = new Program(new(700, 20, 760, 60), () => new Border { Background = Brushes.Gray });
        Pump(500);
        Assert.NotEqual(app.Window.Handle, Native.GetForegroundWindow());
        var monitor = MonitorInfo.All().First(m => m.Primary);
        var region = chosen ? place : new Native.RECT(10, 10, 960, 420);
        var request = new RecordRequest(monitor, new Rect(region.Left - monitor.Bounds.Left, region.Top - monitor.Bounds.Top, region.Width, region.Height), 1, chosen ? app.Window.Handle : IntPtr.Zero);
        BitmapSource? result = null; var finished = false;
        var session = new ScrollingCaptureSession(request, (image, _) => result = image);
        session.Finished += () => finished = true;
        session.Show();
        Pump(900);
        session.ToggleAutomatic();
        // 400 pixels at 48 a turn, each 0.6 s.
        Pump(9000);
        session.Finish();
        Pump(3000, () => finished);
        Assert.NotNull(result);
        if (Environment.GetEnvironmentVariable("FASTSHOT_LAYOUT_PREVIEW") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"autoscroll-{chosen}.png"), ImageExporter.Encode(result, ImageFormat.Png));
        }
        Assert.InRange(result.PixelHeight, region.Height + 390, region.Height + 410);
        Assert.InRange(result.PixelWidth, width - 150 - 6, width - 150 + 6);
    });
}

public sealed class DesktopTheoryAttribute : TheoryAttribute
{
    public DesktopTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("FASTSHOT_TEST_DESKTOP") != "1") Skip = "FASTSHOT_TEST_DESKTOP=1 değil";
    }
}
