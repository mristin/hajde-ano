namespace HajdeAno.Core.Documents;

/// <summary>A kind of machine-readable code.</summary>
public enum CodeKind
{
    /// <summary>A 2D code: QR code, Data Matrix, Aztec, …</summary>
    Matrix,

    /// <summary>A 1D barcode: parallel bars.</summary>
    Bars,
}

/// <summary>A code found in an image, in pixels.</summary>
/// <param name="Kind"></param>
/// <param name="X0"></param>
/// <param name="Y0"></param>
/// <param name="X1"></param>
/// <param name="Y1"></param>
/// <param name="Coarse">
/// Found only with large cells (a code with large modules, or something else that is
/// dense, such as a logo): to be trusted only if it can be decoded.
/// </param>
public sealed record FoundCode(CodeKind Kind, int X0, int Y0, int X1, int Y1, bool Coarse = false);

/// <summary>
/// Finds the areas of machine-readable codes (QR codes, Data Matrix, barcodes) in a page
/// image, without decoding them: codes on scans are often too damaged to decode, but
/// they may still be readable by a better reader, and may hold names or addresses.
/// A 2D code is a compact square-ish block of dense black-and-white texture without a
/// blank row or column (text has blank rows between its lines); a barcode is a block of
/// parallel bars (the pixel columns are uniform, the rows alternate often).
/// </summary>
public static class CodeFinder
{
    /// <summary>Find codes in a BGRA image rendered at <paramref name="dpi"/>.</summary>
    public static List<FoundCode> Find(byte[] bgra, int width, int height, double dpi)
    {
        var dark = new bool[width * height];
        for (var i = 0; i < width * height; i++)
        {
            var b = bgra[(4 * i) + 0];
            var g = bgra[(4 * i) + 1];
            var r = bgra[(4 * i) + 2];
            dark[i] = ((299 * r) + (587 * g) + (114 * b)) / 1000 < 128;
        }

        var mm = dpi / 25.4;

        // Cells of a size that suits small modules, and twice that for codes with large
        // modules (whose cells would otherwise lie inside single modules).
        var found = new List<FoundCode>();
        foreach (var cellMm in new[] { 1.4, 2.8 })
        {
            foreach (
                var code in FindWithCells(
                    dark,
                    width,
                    height,
                    mm,
                    Math.Max(4, (int)Math.Round(cellMm * mm))
                )
            )
            {
                var overlapping = found.FindIndex(f =>
                    f.Kind == code.Kind
                    && f.X0 < code.X1
                    && code.X0 < f.X1
                    && f.Y0 < code.Y1
                    && code.Y0 < f.Y1
                );
                if (overlapping < 0)
                {
                    found.Add(code with { Coarse = cellMm > 1.4 });
                }
                else
                {
                    var f = found[overlapping];
                    found[overlapping] = f with
                    {
                        X0 = Math.Min(f.X0, code.X0),
                        Y0 = Math.Min(f.Y0, code.Y0),
                        X1 = Math.Max(f.X1, code.X1),
                        Y1 = Math.Max(f.Y1, code.Y1),
                    };
                }
            }
        }

        return found;
    }

    private static List<FoundCode> FindWithCells(
        bool[] dark,
        int width,
        int height,
        double mm,
        int cell
    )
    {
        var cw = width / cell;
        var ch = height / cell;
        var matrix = new bool[cw * ch];
        var bars = new bool[cw * ch];
        for (var cy = 0; cy < ch; cy++)
        {
            for (var cx = 0; cx < cw; cx++)
            {
                int darkCount = 0,
                    th = 0,
                    tv = 0;
                for (var y = cy * cell; y < (cy + 1) * cell; y++)
                {
                    for (var x = cx * cell; x < (cx + 1) * cell; x++)
                    {
                        var d = dark[(y * width) + x];
                        darkCount += d ? 1 : 0;
                        if (x > cx * cell && d != dark[(y * width) + x - 1])
                        {
                            th++;
                        }

                        if (y > cy * cell && d != dark[((y - 1) * width) + x])
                        {
                            tv++;
                        }
                    }
                }

                var fraction = (double)darkCount / (cell * cell);
                var perLineH = (double)th / cell;
                var perLineV = (double)tv / cell;
                // Solid cells count too: the finder squares of a QR code are solid.
                matrix[(cy * cw) + cx] =
                    fraction > 0.85 || (fraction > 0.15 && perLineH >= 0.5 && perLineV >= 0.5);
                // A wide bar fills a whole cell.
                bars[(cy * cw) + cx] =
                    (fraction > 0.85 && perLineV < 0.2)
                    || (fraction > 0.15 && perLineH >= 1 && perLineV < 0.35 * perLineH);
            }
        }

        var found = new List<FoundCode>();
        foreach (var (kind, cells) in new[] { (CodeKind.Matrix, matrix), (CodeKind.Bars, bars) })
        {
            foreach (var (x0, y0, x1, y1, count) in Merge(Components(cells, cw, ch)))
            {
                var w = x1 - x0 + 1;
                var h = y1 - y0 + 1;
                double wMm;
                double hMm;
                var fill = (double)count / (w * h);
                var box = Trim(
                    dark,
                    width,
                    new FoundCode(
                        kind,
                        x0 * cell,
                        y0 * cell,
                        Math.Min(width, (x1 + 1) * cell),
                        Math.Min(height, (y1 + 1) * cell)
                    )
                );
                wMm = (box.X1 - box.X0) / mm;
                hMm = (box.Y1 - box.Y0) / mm;
                var ok =
                    kind == CodeKind.Matrix
                        ? wMm is >= 5 and <= 60
                            && hMm is >= 5 and <= 60
                            && wMm / hMm is > 0.4 and < 2.5
                            && fill > 0.5
                            && BlankLines(dark, width, box) < 0.05
                            && Changes(dark, width, box) >= 0.25 * (box.X1 - box.X0) / mm
                        : wMm is >= 12 and <= 120
                            && hMm >= 4
                            && fill > 0.6
                            && UniformColumns(dark, width, box) > 0.7;
                if (ok)
                {
                    found.Add(box);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Black-and-white changes along a row, on average over the rows of the box. A code
    /// changes about once per module (a few per millimetre); a solid box hardly at all.
    /// </summary>
    private static double Changes(bool[] dark, int width, FoundCode b)
    {
        long changes = 0;
        for (var y = b.Y0; y < b.Y1; y++)
        {
            for (var x = b.X0 + 1; x < b.X1; x++)
            {
                changes += dark[(y * width) + x] != dark[(y * width) + x - 1] ? 1 : 0;
            }
        }

        return (double)changes / Math.Max(1, b.Y1 - b.Y0);
    }

    /// <summary>The box shrunk to its dark pixels.</summary>
    private static FoundCode Trim(bool[] dark, int width, FoundCode b)
    {
        int x0 = b.X1,
            y0 = b.Y1,
            x1 = b.X0,
            y1 = b.Y0;
        for (var y = b.Y0; y < b.Y1; y++)
        {
            for (var x = b.X0; x < b.X1; x++)
            {
                if (dark[(y * width) + x])
                {
                    x0 = Math.Min(x0, x);
                    y0 = Math.Min(y0, y);
                    x1 = Math.Max(x1, x + 1);
                    y1 = Math.Max(y1, y + 1);
                }
            }
        }

        return x1 <= x0 ? b : b with { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1 };
    }

    /// <summary>The share of pixel rows and columns of the box without any dark pixel.</summary>
    private static double BlankLines(bool[] dark, int width, FoundCode b)
    {
        var blank = 0;
        for (var y = b.Y0; y < b.Y1; y++)
        {
            var any = false;
            for (var x = b.X0; x < b.X1 && !any; x++)
            {
                any = dark[(y * width) + x];
            }

            blank += any ? 0 : 1;
        }

        for (var x = b.X0; x < b.X1; x++)
        {
            var any = false;
            for (var y = b.Y0; y < b.Y1 && !any; y++)
            {
                any = dark[(y * width) + x];
            }

            blank += any ? 0 : 1;
        }

        return (double)blank / (b.Y1 - b.Y0 + b.X1 - b.X0);
    }

    /// <summary>The share of pixel columns of the box that are (nearly) all dark or all light.</summary>
    private static double UniformColumns(bool[] dark, int width, FoundCode b)
    {
        var uniform = 0;
        var h = b.Y1 - b.Y0;
        for (var x = b.X0; x < b.X1; x++)
        {
            var d = 0;
            for (var y = b.Y0; y < b.Y1; y++)
            {
                d += dark[(y * width) + x] ? 1 : 0;
            }

            uniform += d < 0.15 * h || d > 0.85 * h ? 1 : 0;
        }

        return (double)uniform / (b.X1 - b.X0);
    }

    /// <summary>
    /// Merge components whose boxes overlap or nearly touch (at most a cell apart): the
    /// light areas inside a code can split it.
    /// </summary>
    private static List<(int X0, int Y0, int X1, int Y1, int Count)> Merge(
        List<(int X0, int Y0, int X1, int Y1, int Count)> boxes
    )
    {
        var merged = true;
        while (merged)
        {
            merged = false;
            for (var i = 0; i < boxes.Count && !merged; i++)
            {
                for (var j = i + 1; j < boxes.Count && !merged; j++)
                {
                    var (a, b) = (boxes[i], boxes[j]);
                    if (
                        a.X0 <= b.X1 + 2
                        && b.X0 <= a.X1 + 2
                        && a.Y0 <= b.Y1 + 2
                        && b.Y0 <= a.Y1 + 2
                    )
                    {
                        boxes[i] = (
                            Math.Min(a.X0, b.X0),
                            Math.Min(a.Y0, b.Y0),
                            Math.Max(a.X1, b.X1),
                            Math.Max(a.Y1, b.Y1),
                            a.Count + b.Count
                        );
                        boxes.RemoveAt(j);
                        merged = true;
                    }
                }
            }
        }

        return boxes;
    }

    private static List<(int X0, int Y0, int X1, int Y1, int Count)> Components(
        bool[] cells,
        int cw,
        int ch
    )
    {
        var seen = new bool[cells.Length];
        var result = new List<(int, int, int, int, int)>();
        var stack = new Stack<int>();
        for (var start = 0; start < cells.Length; start++)
        {
            if (!cells[start] || seen[start])
            {
                continue;
            }

            int x0 = int.MaxValue,
                y0 = int.MaxValue,
                x1 = -1,
                y1 = -1,
                count = 0;
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                var x = i % cw;
                var y = i / cw;
                count++;
                x0 = Math.Min(x0, x);
                y0 = Math.Min(y0, y);
                x1 = Math.Max(x1, x);
                y1 = Math.Max(y1, y);
                foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= cw || ny >= ch)
                    {
                        continue;
                    }

                    var n = (ny * cw) + nx;
                    if (cells[n] && !seen[n])
                    {
                        seen[n] = true;
                        stack.Push(n);
                    }
                }
            }

            result.Add((x0, y0, x1, y1, count));
        }

        return result;
    }
}
