using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace FastShot;

/// <summary>Lets a floating bar be dragged by its grip or by any part that is not a button. The bar never takes the focus, and
/// Windows moves such a window only once the button is released, so it follows the pointer here instead.</summary>
public sealed class PanelDrag
{
    readonly FrameworkElement content;
    readonly PanelWindow panel;
    Native.POINT start;
    Native.RECT original;

    /// <summary>Set once the user has moved the bar: from then on it stays there.</summary>
    public bool Moved { get; private set; }

    public PanelDrag(PanelWindow panel, Action dropped)
    {
        this.panel = panel;
        content = panel.Content;
        var pulling = false;
        content.MouseLeftButtonDown += (_, e) =>
        {
            start = Native.CursorPosition();
            original = panel.Bounds;
            pulling = content.CaptureMouse();
            e.Handled = true;
        };
        void Follow()
        {
            if (!pulling) return;
            var cursor = Native.CursorPosition();
            int dx = cursor.X - start.X, dy = cursor.Y - start.Y;
            if (!Moved && Math.Abs(dx) + Math.Abs(dy) < 4) return;
            Moved = true;
            panel.SetBounds(Inside(Shifted(original, dx, dy), MonitorInfo.AtCursor().Work));
        }
        content.MouseMove += (_, _) => Follow();
        content.MouseLeftButtonUp += (_, _) => { Follow(); if (pulling) content.ReleaseMouseCapture(); };
        content.LostMouseCapture += (_, _) =>
        {
            if (!pulling) return;
            pulling = false;
            if (Moved) dropped();
        };
    }

    /// <summary>The bar at its new size where the user left it, whole on the screen it is on.</summary>
    public Native.RECT Place(int width, int height)
    {
        var b = panel.Bounds;
        var work = MonitorInfo.At(b.Left + b.Width / 2, b.Top + b.Height / 2).Work;
        return Inside(new Native.RECT(b.Left, b.Top, b.Left + width, b.Top + height), work);
    }

    static Native.RECT Shifted(Native.RECT r, int dx, int dy) => new(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);

    public static Native.RECT Inside(Native.RECT r, Native.RECT work)
    {
        var x = Math.Max(work.Left, Math.Min(r.Left, work.Right - r.Width));
        var y = Math.Max(work.Top, Math.Min(r.Top, work.Bottom - r.Height));
        return new Native.RECT(x, y, x + r.Width, y + r.Height);
    }

    /// <summary>Two columns of dots, the usual sign for "drag here".</summary>
    public static FrameworkElement Grip()
    {
        var dots = new UniformGrid { Columns = 2, Width = 8, Height = 14 };
        for (var i = 0; i < 6; i++) dots.Children.Add(new Ellipse { Width = 2.5, Height = 2.5, Fill = UiPalette.Hud.Secondary });
        return new Border
        {
            Child = dots, Background = Brushes.Transparent, Padding = new Thickness(5, 4, 5, 4), Cursor = Cursors.SizeAll,
            ToolTip = "Sürükleyerek taşıyın", VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
