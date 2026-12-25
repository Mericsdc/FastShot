using System.Diagnostics;

namespace FastShot;

/// <summary>Manual scrolling with a live stitched preview; auto-scroll is an optional helper.</summary>
public sealed class ScrollingCaptureSession
{
    const string ScrollDown = "Aşağı kaydırın; istediğiniz yerde Bitir’e basın.";
    const string Scrolling = "Otomatik kaydırılıyor. Fareyi oynatarak durdurabilirsiniz.";

    /// <summary>What lies inside the selection: the app at each of the <see cref="ScrollSpots.Points"/>, and where its window is.</summary>
    sealed record Scene(IntPtr[] Apps, Dictionary<IntPtr, Native.RECT> Bounds);

    readonly RecordRequest request;
    readonly Native.POINT[] points;
    readonly Action<BitmapSource, double> completed;
    readonly CancellationTokenSource cancellation = new();
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    PanelWindow? shade, controls, preview;
    PanelDrag? drag;
    IntPtr bar;
    ScrollingCaptureHud? hud;
    readonly ScrollingCapturePreview previewView = new();
    volatile bool automatic, changeSpot, finishRequested;
    AutoScroll auto = new(0);
    List<ScrollSpots.Spot> spots = [];
    bool running, discard, previewVisible = true, captureReady;
    Native.POINT autoPoint, previousCursor;
    long stoppedByMouse = long.MinValue / 2;
    Scene? scene;
    int capturedWidth, capturedHeight;
    string message = ScrollDown;
    public event Action? Finished;

    public ScrollingCaptureSession(RecordRequest request, Action<BitmapSource, double> completed)
    {
        this.request = request; this.completed = completed;
        points = ScrollSpots.Points(request.PixelRect);
        capturedWidth = request.PixelRect.Width; capturedHeight = request.PixelRect.Height;
    }

    public void Show()
    {
        if (running || completion.Task.IsCompleted) return;
        running = true;
        try
        {
            var r = request.PixelRect; var monitor = request.Monitor.Bounds; var s = request.Scale;
            shade = new PanelWindow(new ScrollingCaptureShade(new Rect((r.Left - monitor.Left) / s, (r.Top - monitor.Top) / s, r.Width / s, r.Height / s)),
                monitor, transparent: true, activatable: false, clickThrough: true);
            shade.ExcludeFromCapture(); shade.Show(activate: false);
            hud = new ScrollingCaptureHud(ToggleAutomatic, Finish, Cancel, () => { previewVisible = !previewVisible; Refresh(); });
            controls = new PanelWindow(hud.Root, r, transparent: true, activatable: false);
            controls.ExcludeFromCapture();
            bar = controls.Handle;
            drag = new PanelDrag(controls, Refresh);
            controls.Source.AddHook(Shortcut);
            Native.RegisterHotKey(controls.Handle, 1, Native.MOD_NOREPEAT, 0x0D);
            Native.RegisterHotKey(controls.Handle, 2, Native.MOD_NOREPEAT, 0x1B);
            controls.Closed += () => { if (running) Cancel(); };
            preview = new PanelWindow(previewView.Root, r, transparent: true, activatable: false, clickThrough: true);
            preview.ExcludeFromCapture();
            Refresh(); controls.Show(activate: false);
            // The chosen window may have been behind another one, or the shortcut menu may have had the focus.
            if (request.Window != IntPtr.Zero && Native.IsWindow(request.Window)) Native.ForceForeground(request.Window);
            _ = Run();
        }
        catch { Close(); throw; }
    }

    public void Cancel()
    {
        if (completion.Task.IsCompleted) return;
        discard = true; automatic = false; cancellation.Cancel();
        if (!running) Close();
    }
    public Task CancelAsync() { Cancel(); return completion.Task; }

    IntPtr Shortcut(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Native.WM_HOTKEY)
        {
            handled = true;
            if (wParam.ToInt32() == 2) Cancel();
            else if (captureReady) Finish();
        }
        return IntPtr.Zero;
    }

    internal void Finish()
    {
        if (finishRequested || completion.Task.IsCompleted) return;
        automatic = false; RestoreCursor(); finishRequested = true; hud?.SetFinishing();
    }

    internal void ToggleAutomatic()
    {
        if (finishRequested) return;
        if (automatic) { automatic = false; RestoreCursor(); message = ScrollDown; Refresh(); return; }
        // Moving the pointer to this button has just stopped it; the click meant the same.
        if (Environment.TickCount64 - stoppedByMouse < 1200) return;
        var r = request.PixelRect;
        var preferred = request.Window != IntPtr.Zero ? request.Window
            : Native.GetAncestor(Native.WindowFromPoint(new Native.POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 }), Native.GA_ROOT);
        spots = ScrollSpots.Find(r, preferred, point =>
        {
            var control = Native.WindowFromPoint(point); var root = Native.GetAncestor(control, Native.GA_ROOT);
            return root == IntPtr.Zero || root == bar || ScreenGrabber.IsShell(root) ? default : (control, root);
        });
        if (spots.Count == 0) { message = "Seçilen alanda kaydırılacak bir pencere yok."; Refresh(); return; }
        auto = new AutoScroll(spots.Count);
        previousCursor = Native.CursorPosition();
        changeSpot = true; automatic = true;
        message = Scrolling; Refresh();
    }

    /// <summary>The window that owns whatever is at a point: an app's own tooltips and pop-ups count as the app.</summary>
    static IntPtr AppAt(Native.POINT point) => Native.GetAncestor(Native.WindowFromPoint(point), Native.GA_ROOTOWNER);

    Scene Look()
    {
        var apps = points.Select(AppAt).ToArray();
        var bounds = new Dictionary<IntPtr, Native.RECT>();
        foreach (var app in apps.Distinct())
            if (app != bar && app != IntPtr.Zero && Native.GetWindowRect(app, out var rect)) bounds[app] = rect;
        return new Scene(apps, bounds);
    }

    /// <summary>The same windows are still visible in the same places. Which one has the focus does not matter.</summary>
    bool SceneIntact()
    {
        if (scene is not { } known) return false;
        foreach (var (app, was) in known.Bounds)
            if (!Native.GetWindowRect(app, out var now) || Native.IsIconic(app)
                || now.Left != was.Left || now.Top != was.Top || now.Right != was.Right || now.Bottom != was.Bottom) return false;
        for (var i = 0; i < points.Length; i++)
        {
            var app = AppAt(points[i]);
            if (app != known.Apps[i] && app != bar && known.Apps[i] != bar) return false;
        }
        return true;
    }

    /// <summary>Puts the pointer on the current spot and its window in front. True when that may have changed what is visible.</summary>
    async Task<bool> GoToSpot(CancellationToken token)
    {
        var spot = spots[auto.Spot];
        var raise = Native.GetForegroundWindow() != spot.Root;
        await controls!.Content.Dispatcher.InvokeAsync(() =>
        {
            if (raise) Native.ForceForeground(spot.Root);
            autoPoint = spot.Point;
            Native.SetCursorPos(autoPoint.X, autoPoint.Y);
        });
        await Task.Delay(raise ? 250 : 120, token);
        return raise;
    }

    /// <summary>A hand resting on the mouse moves it a little; only a real movement stops auto-scroll.</summary>
    bool PointerStayed()
    {
        var cursor = Native.CursorPosition();
        var reach = 40 * request.Scale;
        return Math.Abs(cursor.X - autoPoint.X) <= reach && Math.Abs(cursor.Y - autoPoint.Y) <= reach;
    }

    void RestoreCursor()
    {
        if ((autoPoint.X != 0 || autoPoint.Y != 0) && PointerStayed())
            Native.SetCursorPos(previousCursor.X, previousCursor.Y);
        autoPoint = default;
    }

    async Task Run()
    {
        var token = cancellation.Token; var r = request.PixelRect;
        try
        {
            await Task.Delay(250, token);
            var result = await Task.Run(async () =>
            {
                scene = Look();
                using var capture = new GdiCapture(r.Width, r.Height);
                byte[]? Grab()
                {
                    if (!SceneIntact()) return null;
                    if (!capture.Grab(r.Left, r.Top, cursor: false)) throw new IOException("Ekran okunamadı.");
                    return SceneIntact() ? capture.ToArray() : null;
                }
                ScrollStitcher? stitcher = null;
                var wheelTime = Stopwatch.StartNew(); string? warning = null;
                var lastMessage = ""; var idleInfo = ScrollDown;
                while (!token.IsCancellationRequested)
                {
                    var finish = finishRequested;
                    if (finish) await Task.Delay(160, token);
                    if (automatic && changeSpot)
                    {
                        changeSpot = false;
                        // While nothing has been stitched, start again from what is visible at the new spot.
                        var fresh = stitcher is null || stitcher.Height == r.Height;
                        if (await GoToSpot(token) || fresh) scene = Look();
                        if (fresh) stitcher = null;
                    }
                    var frame = Grab();
                    BitmapSource? image = null;
                    if (frame is not null)
                    {
                        var next = ScrollAppendResult.Added;
                        if (stitcher is null) stitcher = new ScrollStitcher(frame, r.Width, r.Height);
                        else
                        {
                            next = stitcher.Append(frame, token);
                            if (automatic) auto.Observe(next);
                        }
                        if (next == ScrollAppendResult.Added) { image = stitcher.Preview(300, 720); warning = null; idleInfo = ScrollDown; }
                        else if (next == ScrollAppendResult.Revisited)
                        { warning = null; idleInfo = "Bu bölüm zaten yakalandı. Aşağı kaydırarak devam edebilirsiniz."; }
                        else if (next == ScrollAppendResult.Ambiguous && !automatic)
                            idleInfo = warning = "Daha yavaş kaydırın veya son yakalanan bölüme dönün; önizleme korundu.";
                        else if (next == ScrollAppendResult.LimitReached)
                        { automatic = false; idleInfo = warning = "Görüntü sınırına ulaşıldı. Bitir ile yakalanan bölümü alın."; }

                        if (automatic && !finish && !changeSpot && wheelTime.ElapsedMilliseconds >= AutoScroll.Interval)
                        {
                            void StopAutomatic(string why) { automatic = false; idleInfo = why; RestoreCursor(); }
                            if (!PointerStayed())
                            {
                                // On its way to a button of the bar the pointer only holds the wheel.
                                if (Native.WindowFromPoint(Native.CursorPosition()) != bar)
                                {
                                    stoppedByMouse = Environment.TickCount64;
                                    StopAutomatic("Fare oynatıldı, otomatik kaydırma durdu. Elle kaydırın veya yeniden başlatın.");
                                }
                            }
                            else
                            {
                                switch (auto.Next(wheelTime.ElapsedMilliseconds))
                                {
                                    case AutoScroll.Step.Wheel:
                                        Native.SetCursorPos(autoPoint.X, autoPoint.Y);
                                        if (!Native.ScrollWheel(-120)) { automatic = false; throw new InvalidOperationException("Windows kaydırma girdisini kabul etmedi."); }
                                        wheelTime.Restart();
                                        break;
                                    case AutoScroll.Step.NextSpot: changeSpot = true; break;
                                    case AutoScroll.Step.PageEnd: StopAutomatic("Sayfa sonu: Bitir’e basın veya elle kaydırmaya devam edin."); break;
                                    case AutoScroll.Step.NothingScrolls:
                                        StopAutomatic("Kayan bir içerik bulunamadı. Fareyi kayacak yere götürüp elle kaydırın. Yönetici olarak çalışan uygulamalar otomatik kaydırılamaz.");
                                        break;
                                    case AutoScroll.Step.Lost:
                                        StopAutomatic(warning = "Kareler eşleşmedi. Yukarı, son yakalanan bölüme dönüp yavaşça elle kaydırın; önizleme korundu.");
                                        break;
                                }
                            }
                        }
                    }
                    var info = frame is null ? "Bekletildi: seçilen alanın üstü örtülü ya da pencere taşındı; eski hâline getirin." : automatic ? Scrolling : idleInfo;
                    if (image is not null || info != lastMessage)
                    {
                        lastMessage = info;
                        var width = stitcher?.Width ?? r.Width; var height = stitcher?.Height ?? r.Height; var ready = stitcher is not null;
                        await controls!.Content.Dispatcher.InvokeAsync(() =>
                        {
                            capturedWidth = width; capturedHeight = height; message = info; captureReady = ready;
                            previewView.Update(image, width, height, 440);
                            if (!finishRequested) Refresh();
                        });
                    }
                    if (finish) return (image: stitcher?.Image(), warning: frame is null ? "Son kare alınamadı. Son geçerli önizleme saklandı." : warning);
                    await Task.Delay(80, token);
                }
                return (image: (BitmapSource?)null, warning: (string?)null);
            }, token);
            if (!discard && result.image is not null)
            {
                shade?.Hide(); controls?.Hide(); preview?.Hide();
                completed(result.image, request.Scale);
                if (result.warning is { } warning) Toast.Show("Kaydırmalı yakalama", Icons.Scan, warning);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            RestoreCursor(); Close();
            if (!discard) Output.ShowError(error, "Kaydırmalı yakalama durdu");
        }
        finally { RestoreCursor(); Close(); }
    }

    void Refresh()
    {
        if (hud is null || controls is null || preview is null || completion.Task.IsCompleted) return;
        hud.Update(message, capturedWidth, capturedHeight, automatic, captureReady, previewVisible);
        var work = request.Monitor.Work; var s = controls.Scale;
        var bar = hud.Measure(new Size(work.Width / s, work.Height / s));
        var maxPreviewHeight = Math.Max(1, Math.Min(440, work.Height / s - bar.Height - 80));
        var thumb = previewView.Update(null, capturedWidth, capturedHeight, maxPreviewHeight);
        var r = request.PixelRect;
        var placement = ScrollingCaptureLayout.Place(new Rect(r.Left, r.Top, r.Width, r.Height), new Rect(work.Left, work.Top, work.Width, work.Height),
            new Size(Math.Ceiling(bar.Width * s), Math.Ceiling(bar.Height * s)), new Size(Math.Ceiling(thumb.Width * s), Math.Ceiling(thumb.Height * s)), 10 * s,
            drag is { Moved: true } ? new Point(controls.Bounds.Left, controls.Bounds.Top) : null);
        static Native.RECT Bounds(Rect rect) => new((int)rect.Left, (int)rect.Top, (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
        controls.SetBounds(Bounds(placement.Toolbar));
        if (!placement.Preview.IsEmpty) preview.SetBounds(Bounds(placement.Preview));
        if (previewVisible && previewView.HasImage && !placement.Preview.IsEmpty) preview.Show(activate: false); else preview.Hide();
    }

    void Close()
    {
        if (completion.Task.IsCompleted) return;
        running = false;
        if (controls is not null && !controls.IsDisposed)
        {
            Native.UnregisterHotKey(controls.Handle, 1); Native.UnregisterHotKey(controls.Handle, 2);
            controls.Source.RemoveHook(Shortcut);
        }
        preview?.Dispose(); controls?.Dispose(); shade?.Dispose();
        cancellation.Dispose(); completion.TrySetResult(); Finished?.Invoke();
    }
}
