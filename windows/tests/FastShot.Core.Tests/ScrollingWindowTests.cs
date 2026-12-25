using System.Windows.Media.Imaging;
using Xunit;

namespace FastShot.Core.Tests;

/// <summary>Whole windows and whole screens, where only a part of the selection scrolls.</summary>
public class ScrollingWindowTests
{
    const int Width = 240, Height = 300;

    static uint Noise(int x, int y)
    {
        var hash = unchecked((uint)(y * 15485863 + x * 32452843));
        hash ^= hash >> 13; hash *= 0x85ebca6b;
        return hash ^ (hash >> 16);
    }

    /// <summary>A still, detailed screen with a page scrolled by <paramref name="scroll"/> inside [left, right) × [top, bottom).</summary>
    static byte[] Screen(int scroll, int left, int top, int right, int bottom, Func<int, int, uint>? page = null)
    {
        page ??= (x, y) => Noise(x, y + 5000);
        var pixels = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var moving = x >= left && x < right && y >= top && y < bottom;
                var value = moving ? page(x, y - top + scroll) : Noise(x, y);
                BitConverter.TryWriteBytes(pixels.AsSpan((y * Width + x) * 4), value | 0xFF000000);
            }
        return pixels;
    }

    static byte[] Pixels(BitmapSource image)
    {
        var bytes = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(bytes, image.PixelWidth * 4, 0);
        return bytes;
    }

    [Theory]
    [InlineData(70, 30, 240, 300)]   // an app with a title bar and a side menu
    [InlineData(60, 130, 200, 260)]  // a window in the middle of a full-screen selection
    [InlineData(0, 120, 240, 300)]   // a header taller than a quarter of the selection
    public void OnlyThePartThatScrollsIsStitched(int left, int top, int right, int bottom) => Sta.Run(() =>
    {
        var stitcher = new ScrollStitcher(Screen(0, left, top, right, bottom), Width, Height);
        Assert.Equal(ScrollAppendResult.Added, stitcher.Append(Screen(45, left, top, right, bottom)));
        Assert.Equal(ScrollAppendResult.Added, stitcher.Append(Screen(90, left, top, right, bottom)));
        Assert.Equal(ScrollAppendResult.Revisited, stitcher.Append(Screen(45, left, top, right, bottom)));
        Assert.Equal(ScrollAppendResult.Added, stitcher.Append(Screen(100, left, top, right, bottom)));
        var image = stitcher.Image();
        Assert.Equal(right - left, image.PixelWidth);
        Assert.Equal(Height + 100, image.PixelHeight);
        var actual = Pixels(image);
        for (var y = top; y < bottom + 100; y += 7)
            Assert.Equal(Noise(left + 3, y - top + 5000) | 0xFF000000, BitConverter.ToUInt32(actual, (y * image.PixelWidth + 3) * 4));
    });

    [Fact]
    public void SomethingSmallChangingOnAStillPageIsNotScrolling()
    {
        var first = Screen(0, 0, 0, 0, 0);
        var stitcher = new ScrollStitcher(first, Width, Height);
        // A 30 × 12 button lights up under the pointer.
        var next = (byte[])first.Clone();
        for (var y = 100; y < 112; y++) for (var x = 50; x < 80; x++) next[(y * Width + x) * 4] ^= 0x7F;
        Assert.Equal(ScrollAppendResult.Unchanged, stitcher.Append(next));
        Assert.Equal(Height, stitcher.Height);
    }

    [Fact]
    public void RepeatedIconsOfAScrollingListAreNotTakenForASideMenu() => Sta.Run(() =>
    {
        // Rows of 20 pixels, each starting with the same icon, scrolled by exactly two rows: the icon column does not change.
        static uint List(int x, int y) => x < 40 ? Noise(x, y % 20) : Noise(x, y + 5000);
        var stitcher = new ScrollStitcher(Screen(0, 0, 0, Width, Height, List), Width, Height);
        Assert.Equal(ScrollAppendResult.Added, stitcher.Append(Screen(40, 0, 0, Width, Height, List)));
        Assert.Equal(Width, stitcher.Image().PixelWidth);
        Assert.Equal(Screen(0, 0, 0, Width, Height, List), Pixels(stitcher.Image()).Take(Width * Height * 4));
    });

    [Theory]
    [InlineData(37)]
    [InlineData(60)]
    [InlineData(120)]
    public void MostlyWhiteTextPageBesideASideMenuKeepsItsMargins(int step) => Sta.Run(() =>
    {
        // Lines of dark "letters" of uneven length on white, with 20 white columns on both sides.
        static uint Text(int x, int y)
        {
            var line = y / 18;
            var written = x >= 100 && x < 130 + Noise(7, line) % 90 && y % 18 < 10 && Noise(x / 5, line) % 4 != 0;
            return written && Noise(x, y) % 3 != 0 ? 0x202020u : 0xFFFFFFu;
        }
        var stitcher = new ScrollStitcher(Screen(0, 80, 40, Width, Height, Text), Width, Height);
        for (var scroll = step; scroll <= step * 4; scroll += step)
            Assert.Equal(ScrollAppendResult.Added, stitcher.Append(Screen(scroll, 80, 40, Width, Height, Text)));
        Assert.Equal(Height + step * 4, stitcher.Height);
        Assert.Equal(Width - 80, stitcher.Image().PixelWidth);
    });
}
