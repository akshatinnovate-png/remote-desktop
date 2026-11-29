namespace RemoteDesktop.Core;

// Finds which parts of the screen changed between two captures, so only those
// parts are encoded and sent. The image is split into square tiles; changed
// tiles are merged into horizontal runs, and runs that line up in consecutive
// tile rows are merged into taller rectangles.
public static class TileDiff
{
    public readonly record struct Rect(int X, int Y, int W, int H);

    // prev and cur are 32-bit-per-pixel images of the same size and stride.
    public static List<Rect> Find(ReadOnlySpan<byte> prev, ReadOnlySpan<byte> cur, int width, int height, int stride, int tile = 64)
    {
        var cols = (width + tile - 1) / tile;
        var rows = (height + tile - 1) / tile;
        var result = new List<Rect>();
        // Open rectangles from the previous tile row, keyed by their column span.
        var open = new Dictionary<(int C0, int C1), int>(); // span -> index in result

        var changed = new bool[cols];
        for (int ty = 0; ty < rows; ty++)
        {
            var y0 = ty * tile;
            var y1 = Math.Min(height, y0 + tile);
            for (int tx = 0; tx < cols; tx++)
            {
                var x0 = tx * tile;
                var bytes = Math.Min(tile, width - x0) * 4;
                changed[tx] = false;
                for (int y = y0; y < y1; y++)
                {
                    var off = y * stride + x0 * 4;
                    if (!prev.Slice(off, bytes).SequenceEqual(cur.Slice(off, bytes)))
                    {
                        changed[tx] = true;
                        break;
                    }
                }
            }

            var nextOpen = new Dictionary<(int, int), int>();
            for (int c = 0; c < cols; c++)
            {
                if (!changed[c]) continue;
                var c0 = c;
                while (c + 1 < cols && changed[c + 1]) c++;
                var span = (c0, c);
                var x = c0 * tile;
                var w = Math.Min(width, (c + 1) * tile) - x;
                if (open.TryGetValue(span, out var idx))
                {
                    var r = result[idx];
                    result[idx] = r with { H = y1 - r.Y };
                    nextOpen[span] = idx;
                }
                else
                {
                    result.Add(new Rect(x, y0, w, y1 - y0));
                    nextOpen[span] = result.Count - 1;
                }
            }
            open = nextOpen;
        }
        return result;
    }
}
