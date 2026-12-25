using FastShot;
using Xunit;
using static FastShot.AutoScroll.Step;

namespace FastShot.Core.Tests;

public class AutoScrollTests
{
    static readonly Native.RECT Area = new(0, 0, 700, 700);
    static readonly IntPtr Browser = new(10), Page = new(11), Notes = new(20), Text = new(21);

    [Fact]
    public void ScrollsUntilThePageNoLongerMoves()
    {
        var auto = new AutoScroll(4);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(Wheel, auto.Next(600));
            Assert.Equal(Wait, auto.Next(80));
            auto.Observe(ScrollAppendResult.Added);
        }
        foreach (var expected in new[] { Wheel, Wheel, Wheel, PageEnd })
        {
            Assert.Equal(expected, auto.Next(600));
            auto.Observe(ScrollAppendResult.Unchanged);
        }
        Assert.Equal(0, auto.Spot);
    }

    [Fact]
    public void TriesTheOtherSpotsWhenTheFirstDoesNotScroll()
    {
        var auto = new AutoScroll(3);
        foreach (var expected in new[] { Wheel, Wheel, NextSpot, Wheel, Wheel, NextSpot, Wheel })
        {
            Assert.Equal(expected, auto.Next(600));
            auto.Observe(ScrollAppendResult.Unchanged);
        }
        Assert.Equal(2, auto.Spot);
        auto.Observe(ScrollAppendResult.Added);
        Assert.True(auto.Scrolled);
        Assert.Equal(Wheel, auto.Next(600));
    }

    [Fact]
    public void SaysSoWhenNothingScrolls()
    {
        var auto = new AutoScroll(1);
        Assert.Equal([Wheel, Wheel, NothingScrolls], new[] { auto.Next(600), auto.Next(600), auto.Next(600) });
    }

    [Fact]
    public void AFewUnmatchedFramesOnlyPauseTheWheel()
    {
        var auto = new AutoScroll(1);
        Assert.Equal(Wheel, auto.Next(600));
        for (var i = 0; i < 9; i++) { auto.Observe(ScrollAppendResult.Ambiguous); Assert.Equal(Wait, auto.Next(5000)); }
        auto.Observe(ScrollAppendResult.Added);
        Assert.Equal(Wheel, auto.Next(600));
        for (var i = 0; i < 10; i++) auto.Observe(ScrollAppendResult.Ambiguous);
        Assert.Equal(Lost, auto.Next(600));
    }

    [Fact]
    public void ScrollsAWindowAwayFromTheMiddleOfTheSelection()
    {
        // The desktop in the middle, a browser only in the top right corner.
        var spots = ScrollSpots.Find(Area, IntPtr.Zero, p => p.X > 450 && p.Y < 250 ? (Page, Browser) : default);
        Assert.NotEmpty(spots);
        Assert.All(spots, s => Assert.True(s.Root == Browser && s.Point.X > 450 && s.Point.Y < 250));
    }

    [Fact]
    public void TheChosenWindowComesBeforeALargerOne()
    {
        (IntPtr, IntPtr) At(Native.POINT p) => p.X < 200 ? (Text, Notes) : (Page, Browser);
        Assert.Equal(Browser, ScrollSpots.Find(Area, IntPtr.Zero, At)[0].Root);
        var chosen = ScrollSpots.Find(Area, Notes, At);
        Assert.Equal(Notes, chosen[0].Root);
        Assert.Contains(chosen, s => s.Root == Browser);
    }

    [Fact]
    public void SeveralPartsOfAnAppThatIsOneControlAreTried()
    {
        var spots = ScrollSpots.Find(Area, IntPtr.Zero, _ => (Browser, Browser));
        Assert.Equal((350, 350), (spots[0].Point.X, spots[0].Point.Y));
        Assert.Contains(spots, s => s.Point.X < 200);
        Assert.Contains(spots, s => s.Point.X > 500);
        Assert.Equal(spots.Count, spots.Select(s => (s.Point.X, s.Point.Y)).Distinct().Count());
    }

    [Fact]
    public void NothingToScrollGivesNoSpots() => Assert.Empty(ScrollSpots.Find(Area, IntPtr.Zero, _ => default));
}
