namespace FastShot;

/// <summary>Where auto-scroll can turn the wheel: the windows visible inside the selection, and spots on them to try in turn.</summary>
public static class ScrollSpots
{
    public const int Grid = 7;
    /// <summary>A spot and the top-level window it is on.</summary>
    public readonly record struct Spot(Native.POINT Point, IntPtr Root);

    /// <summary>Evenly spread points inside the selection, row by row.</summary>
    public static Native.POINT[] Points(Native.RECT area)
    {
        var points = new Native.POINT[Grid * Grid];
        for (var i = 0; i < points.Length; i++)
            points[i] = new Native.POINT
            {
                X = area.Left + (int)(area.Width * (i % Grid + 0.5) / Grid),
                Y = area.Top + (int)(area.Height * (i / Grid + 0.5) / Grid),
            };
        return points;
    }

    /// <summary>The spots to try, the most likely first. <paramref name="at"/> gives the control under a point and its window,
    /// or zeros where nothing can scroll (the desktop, the taskbar, FastShot's own bar). The chosen window comes first, then
    /// the one with most of the selection; in each window the middle of every control, then its left and right parts (panes of
    /// apps that draw everything in a single control).</summary>
    public static List<Spot> Find(Native.RECT area, IntPtr preferred, Func<Native.POINT, (IntPtr Control, IntPtr Root)> at, int limit = 8)
    {
        var seen = Points(area).Select(p => (Point: p, Under: at(p))).Where(s => s.Under.Root != IntPtr.Zero).ToList();
        var spots = new List<Spot>();
        foreach (var window in seen.GroupBy(s => s.Under.Root).OrderByDescending(g => g.Key == preferred).ThenByDescending(g => g.Count()))
        {
            void Add(IEnumerable<Native.POINT> among, double fraction)
            {
                var points = among.ToList();
                double x = points.Min(p => p.X) + (points.Max(p => p.X) - points.Min(p => p.X)) * fraction, y = points.Average(p => p.Y);
                var nearest = points.MinBy(p => Math.Abs(p.X - x) + Math.Abs(p.Y - y));
                if (!spots.Any(s => s.Point.X == nearest.X && s.Point.Y == nearest.Y)) spots.Add(new Spot(nearest, window.Key));
            }
            var controls = window.GroupBy(s => s.Under.Control).OrderByDescending(g => g.Count()).Select(g => g.Select(s => s.Point).ToList()).ToList();
            foreach (var control in controls.Take(3)) Add(control, 0.5);
            Add(controls[0], 0.85);
            Add(controls[0], 0.15);
        }
        return spots.Take(limit).ToList();
    }
}

/// <summary>Decides when auto-scroll turns the wheel, moves on to another spot or stops. It tries each spot until something
/// scrolls, so the selection may be a whole app or a whole screen with the scrolling part anywhere in it.</summary>
public sealed class AutoScroll(int spots)
{
    public enum Step { Wait, Wheel, NextSpot, PageEnd, NothingScrolls, Lost }

    /// <summary>Between two turns of the wheel; smooth scrolling has settled by then.</summary>
    public const int Interval = 600;
    /// <summary>Frames in a row that match nothing before giving up; a few are normal while a page loads or animates.</summary>
    const int LostFrames = 10;

    int idle, unmatched;
    bool wheeled, answered;

    public int Spot { get; private set; }
    /// <summary>The wheel has moved something at this spot.</summary>
    public bool Scrolled { get; private set; }

    /// <summary>Takes the result of the newest frame.</summary>
    public void Observe(ScrollAppendResult result)
    {
        unmatched = result == ScrollAppendResult.Ambiguous ? unmatched + 1 : 0;
        if (!wheeled || result is not (ScrollAppendResult.Added or ScrollAppendResult.Revisited)) return;
        answered = Scrolled = true;
    }

    /// <summary>What to do <paramref name="elapsed"/> milliseconds after the last turn of the wheel.</summary>
    public Step Next(long elapsed)
    {
        if (unmatched > 0) return unmatched >= LostFrames ? Step.Lost : Step.Wait;
        if (elapsed < Interval) return Step.Wait;
        if (wheeled) idle = answered ? 0 : idle + 1;
        if (idle >= (Scrolled ? 3 : 2))
        {
            if (Scrolled) return Step.PageEnd;
            if (Spot + 1 >= spots) return Step.NothingScrolls;
            Spot++;
            idle = 0;
            wheeled = answered = false;
            return Step.NextSpot;
        }
        wheeled = true;
        answered = false;
        return Step.Wheel;
    }
}
