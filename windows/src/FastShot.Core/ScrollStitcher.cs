using System.IO;
using System.Windows.Media.Imaging;

namespace FastShot.Core;

public enum ScrollAppendResult { Added, Unchanged, Ambiguous, LimitReached, Revisited }

/// <summary>Matches vertical overlaps of equal-sized BGRA frames. Refuses unrelated or ambiguous
/// frames rather than silently losing content. A fixed top/bottom band is retained only once, and
/// what stands still beside the scrolling part (a side menu, the desktop, another window) is cut off.</summary>
public sealed class ScrollStitcher
{
    public const long MaxBytes = 128L * 1024 * 1024;
    readonly int width, height, stride;
    readonly MemoryStream pixels = new();
    byte[] previous;
    int position, furthest;
    /// <summary>The columns of the result; <see cref="pixels"/> keeps full rows.</summary>
    int cropLeft, cropRight;
    bool cropped;
    int? fixedTop, fixedBottom;
    public int Width => cropRight - cropLeft;
    public int Height => (int)(pixels.Length / stride);
    /// <summary>Current viewport offset. Revisiting captured content never duplicates it.</summary>
    public int Position => position;

    public ScrollStitcher(byte[] first, int width, int height)
    {
        if (width < 32 || height < 64 || height > 32767 || first.LongLength != (long)width * height * 4 || first.LongLength > MaxBytes)
            throw new ArgumentException("Kaydırılacak alan en az 32 × 64 piksel olmalı ve 128 MB'ı aşmamalı.");
        this.width = width; this.height = height; stride = width * 4;
        cropRight = width;
        previous = (byte[])first.Clone();
        pixels.Write(first);
    }

    /// <summary>The part of the selection that changed between two frames: still rows above and below it, and its columns.</summary>
    readonly record struct Area(int Top, int Bottom, int Left, int Right);

    static bool Differs(byte[] a, int p, byte[] b, int q) =>
        Math.Abs(a[p] - b[q]) > 8 || Math.Abs(a[p + 1] - b[q + 1]) > 8 || Math.Abs(a[p + 2] - b[q + 2]) > 8;

    /// <summary>Null when what changed is too small to be a scrolled page (a caret, a button under the pointer).</summary>
    Area? Moving(byte[] frame)
    {
        var rows = new int[height]; long total = 0;
        for (var y = 0; y < height; y++)
        {
            for (int p = y * stride, end = p + stride; p < end; p += 4) if (Differs(previous, p, frame, p)) rows[y]++;
            total += rows[y];
        }
        // A clock or a caret elsewhere must not stretch the area.
        var slack = total / 200;
        int top = 0, bottom = 0;
        for (var skipped = 0L; top < height && (skipped += rows[top]) <= slack; top++) { }
        for (var skipped = 0L; bottom < height - top && (skipped += rows[height - 1 - bottom]) <= slack; bottom++) { }
        if (height - top - bottom < Math.Max(48, height / 6)) return null;

        // Still columns with detail beside the changed ones are something else; still blank ones are the page's own margin.
        var changed = new bool[width]; var detail = new bool[width];
        for (var y = top; y < height - bottom; y++)
            for (int x = 0, p = y * stride; x < width; x++, p += 4)
            {
                if (!changed[x]) changed[x] = Differs(previous, p, frame, p);
                if (!detail[x] && y > top) detail[x] = Differs(previous, p, previous, p - stride);
            }
        var first = Array.IndexOf(changed, true); var last = Array.LastIndexOf(changed, true);
        if (first < 0 || last - first + 1 < Math.Max(32, width / 8)) return null;
        var left = first == 0 ? 0 : Array.LastIndexOf(detail, true, first - 1) + 1;
        var after = last == width - 1 ? -1 : Array.IndexOf(detail, true, last + 1);
        var right = after < 0 ? width : after;
        // Leave out the rest of the side menu too: up to where its background ends.
        bool Edge(int x)
        {
            for (var i = 0; i < 12; i++)
            {
                var p = (top + (height - top - bottom - 1) * i / 11) * stride + x * 4;
                if (!Differs(previous, p, previous, p - 4)) return false;
            }
            return true;
        }
        if (left > 0) for (var x = left; x <= first; x++) if (Edge(x)) { left = x; break; }
        if (right < width) for (var x = right; x > last; x--) if (Edge(x)) { right = x; break; }
        return new Area(top, bottom, left, right);
    }

    /// <summary>How far the page moved between the previous frame and this one; null when that is not certain.</summary>
    int? Offset(byte[] frame, int top, int bottom, int left, int right, CancellationToken cancellation)
    {
        var rows = height - top - bottom;
        var yStep = Math.Max(1, rows / 100);
        var maxShift = rows * 3 / 4;
        var minShift = -Math.Min(position, maxShift);
        var scores = new double[maxShift - minShift + 1];
        var best = double.MaxValue; var offset = 0;
        for (var shift = minShift; shift <= maxShift; shift++)
        {
            if (shift == 0) continue;
            if ((shift & 63) == 0) cancellation.ThrowIfCancellationRequested();
            double sum = 0; var count = 0;
            for (var y = top + Math.Max(0, -shift); y < height - bottom - Math.Max(0, shift); y += yStep)
            { sum += RowError(frame, y + shift, y, left, right); count++; }
            var score = scores[shift - minShift] = count == 0 ? double.MaxValue : sum / count;
            if (score < best) { best = score; offset = shift; }
        }
        if (offset == 0 || best > 6) return null;
        // Repeated rows/blank pages do not contain enough evidence to infer a displacement.
        for (var shift = minShift; shift <= maxShift; shift++)
            if (shift != 0 && Math.Abs(shift - offset) > 3 && scores[shift - minShift] <= best + 0.8) return null;
        return offset;
    }

    /// <summary>Mean difference between row <paramref name="a"/> of the previous frame and row <paramref name="b"/> of this one.</summary>
    double RowError(byte[] frame, int a, int b, int left, int right)
    {
        var xStep = Math.Max(1, (right - left) / 80);
        long sum = 0; var count = 0;
        // The last columns are usually the scroll bar.
        for (var x = left + 4; x < right - 16; x += xStep)
        {
            var p = a * stride + x * 4; var q = b * stride + x * 4;
            for (var c = 0; c < 3; c++) { sum += Math.Abs(previous[p + c] - frame[q + c]); count++; }
        }
        return sum / (double)Math.Max(1, count);
    }

    /// <summary>Whether still columns really stand still. Those of a list (the same icon in every row) also look still
    /// after scrolling by whole rows, but they match the page moved by <paramref name="offset"/> too.</summary>
    bool StandsStill(byte[] frame, Area area, int offset, int left, int right)
    {
        var mismatches = 0;
        for (var y = area.Top + Math.Max(0, -offset); y < height - area.Bottom - Math.Max(0, offset); y++)
            for (var x = left; x < right; x++)
                if (Differs(previous, (y + offset) * stride + x * 4, frame, y * stride + x * 4) && ++mismatches > 16) return true;
        return false;
    }

    public ScrollAppendResult Append(byte[] frame, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (frame.Length != previous.Length) throw new ArgumentException("Kare boyutu değişti.", nameof(frame));
        if (frame.AsSpan().SequenceEqual(previous)) return ScrollAppendResult.Unchanged;
        double still = 0; var stillRows = 0;
        for (var y = 0; y < height; y += Math.Max(1, height / 100)) { still += RowError(frame, y, y, 0, width); stillRows++; }
        var almostSame = still / stillRows < 0.6;

        var top = 0; var bottom = 0;
        int? found = null;
        // First only the part that changed: in a whole window or screen, most of the rest does not scroll.
        var area = Moving(frame);
        if (area is { } moving)
        {
            top = moving.Top; bottom = Math.Max(moving.Bottom, fixedBottom ?? 0);
            if (height - top - bottom >= 32) found = Offset(frame, top, bottom, moving.Left, moving.Right, cancellation);
        }
        if (found is null)
        {
            // A small change over most of a still page is not a scroll.
            if (almostSame) return ScrollAppendResult.Unchanged;
            // Then the whole selection without its stationary chrome: a mostly blank page has little that changes.
            top = 0; bottom = 0;
            while (top < height / 4 && RowError(frame, top, top, 0, width) < 0.6) top++;
            while (bottom < height / 6 && RowError(frame, height - bottom - 1, height - bottom - 1, 0, width) < 0.6) bottom++;
            // A large blank margin is not evidence of fixed browser chrome.
            if (top == height / 4 || top < 8) top = 0;
            if (bottom == height / 6 || bottom < 8) bottom = 0;
            top = fixedTop ?? top;
            bottom = fixedBottom ?? bottom;
            found = Offset(frame, top, bottom, 0, width, cancellation);
            if (found is not null) { fixedTop ??= top; fixedBottom ??= bottom; }
        }
        if (found is not { } offset) return ScrollAppendResult.Ambiguous;
        var nextPosition = position + offset;
        var added = Math.Max(0, nextPosition - furthest);
        if (Height + added > 32767 || pixels.Length + (long)added * stride > MaxBytes) return ScrollAppendResult.LimitReached;
        if (!cropped && area is { } sides)
        {
            cropped = true;
            if (sides.Left > 0 && StandsStill(frame, sides, offset, 0, sides.Left)) cropLeft = sides.Left;
            if (sides.Right < width && StandsStill(frame, sides, offset, sides.Right, width)) cropRight = sides.Right;
        }
        previous = (byte[])frame.Clone();
        position = nextPosition;
        if (added == 0) return ScrollAppendResult.Revisited;
        // Replace the old fixed footer with new content and the current footer.
        pixels.SetLength(pixels.Length - (long)bottom * stride);
        pixels.Position = pixels.Length;
        pixels.Write(frame, (height - bottom - added) * stride, (added + bottom) * stride);
        furthest = position;
        return ScrollAppendResult.Added;
    }

    public BitmapSource Image()
    {
        if (Width == width) return ImageExporter.FromBgra(pixels.ToArray(), width, Height, stride);
        var rows = Height; var source = pixels.GetBuffer(); var data = new byte[Width * 4 * rows];
        for (var y = 0; y < rows; y++) Buffer.BlockCopy(source, y * stride + cropLeft * 4, data, y * Width * 4, Width * 4);
        return ImageExporter.FromBgra(data, Width, rows, Width * 4);
    }

    /// <summary>A bounded thumbnail without copying the full (up to 128 MB) capture each time.</summary>
    public BitmapSource Preview(int maxWidth, int maxHeight)
    {
        if (maxWidth < 1 || maxHeight < 1) throw new ArgumentOutOfRangeException(nameof(maxWidth));
        var scale = Math.Min(1, Math.Min(maxWidth / (double)Width, maxHeight / (double)Height));
        var w = Math.Max(1, (int)(Width * scale)); var h = Math.Max(1, (int)(Height * scale));
        var data = new byte[w * h * 4]; var source = pixels.GetBuffer();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                Buffer.BlockCopy(source, ((int)((long)y * Height / h) * width + cropLeft + (int)((long)x * Width / w)) * 4, data, (y * w + x) * 4, 4);
        return ImageExporter.FromBgra(data, w, h, w * 4);
    }
}
