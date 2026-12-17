using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace HajdeAno.Core.Documents;

/// <summary>A glyph of a PDF: the letter <paramref name="Letter"/> of page <paramref name="Page"/>.</summary>
/// <param name="Page">The 1-based page number.</param>
/// <param name="Letter">Index into <see cref="Page.Letters"/> of PdfPig.</param>
/// <param name="Line">Index into <see cref="PdfText.Lines"/>.</param>
/// <param name="X0">Start of the glyph along its line (in the frame of the line).</param>
/// <param name="X1">End of the glyph along its line (in the frame of the line).</param>
public sealed record PdfGlyphRef(int Page, int Letter, int Line, double X0 = 0, double X1 = 0);

/// <summary>A reconstructed line of text of a PDF page.</summary>
/// <param name="Page">The 1-based page number.</param>
/// <param name="Angle">Direction of the baseline in radians (0 is left to right).</param>
/// <param name="Bottom">Lower edge of the line (in its frame: page space rotated by -Angle).</param>
/// <param name="Top">Upper edge of the line (in its frame).</param>
public sealed record PdfLine(int Page, double Angle, double Bottom = 0, double Top = 0);

/// <summary>
/// A quadrilateral on a PDF page, in PDF user space (points, y up): where some text is.
/// The corners go around: start of the baseline side, its end, then the upper side back.
/// </summary>
public sealed record PdfQuad(int Page, IReadOnlyList<(double X, double Y)> Corners);

/// <summary>The text of a PDF, reconstructed from the positions of its glyphs.</summary>
/// <remarks>
/// Every character of <see cref="Text"/> maps to the glyph it came from, or to null for
/// spaces and line breaks that the reader inserted. Detection works on the text; the
/// anonymized PDF is produced from the glyphs of the detected spans.
/// </remarks>
public sealed class PdfText
{
    public required string Text { get; init; }

    /// <summary>For every character of <see cref="Text"/>: its glyph, or null if inserted.</summary>
    public required IReadOnlyList<PdfGlyphRef?> Map { get; init; }

    public required IReadOnlyList<PdfLine> Lines { get; init; }

    public required int PageCount { get; init; }

    /// <summary>Pages with images but no text at all: scans without OCR (1-based).</summary>
    public required IReadOnlyList<int> PagesWithoutText { get; init; }

    /// <summary>Pages that contain images (1-based).</summary>
    public required IReadOnlyList<int> PagesWithImages { get; init; }

    /// <summary>Per page (index 0 is page 1): from the frame of the glyphs to user space.</summary>
    internal IReadOnlyList<Pdf.PdfMatrix> DisplayToUser { get; init; } = [];

    /// <summary>
    /// Where the characters <paramref name="start"/> to <paramref name="start"/> +
    /// <paramref name="length"/> are on the pages: one quadrilateral per line they span.
    /// Inserted spaces and line breaks have no place of their own.
    /// </summary>
    public IReadOnlyList<PdfQuad> Quads(int start, int length)
    {
        var end = Math.Min(Map.Count, start + length);
        var extents = new Dictionary<int, (double X0, double X1)>();
        var order = new List<int>();
        for (var i = Math.Max(0, start); i < end; i++)
        {
            if (Map[i] is not { } glyph)
            {
                continue;
            }

            if (extents.TryGetValue(glyph.Line, out var e))
            {
                extents[glyph.Line] = (Math.Min(e.X0, glyph.X0), Math.Max(e.X1, glyph.X1));
            }
            else
            {
                extents[glyph.Line] = (glyph.X0, glyph.X1);
                order.Add(glyph.Line);
            }
        }

        var quads = new List<PdfQuad>(order.Count);
        foreach (var index in order)
        {
            var line = Lines[index];
            var (x0, x1) = extents[index];
            var area = new Pdf.PdfArea(line.Page, line.Angle, x0, x1, line.Bottom, line.Top);
            var toUser =
                line.Page - 1 < DisplayToUser.Count
                    ? DisplayToUser[line.Page - 1]
                    : Pdf.PdfMatrix.Identity;
            quads.Add(
                new PdfQuad(line.Page, area.Corners().Select(c => toUser.Apply(c.X, c.Y)).ToList())
            );
        }

        return quads;
    }
}

/// <summary>
/// Read the text of a PDF. The order of the glyphs in the file is not trusted: OCR text
/// layers position each word on its own, often without spaces and in arbitrary order.
/// Words, lines, columns and the reading order are reconstructed from the geometry.
/// </summary>
public static class PdfTextReader
{
    /// <summary>Gap along the baseline, relative to the font size, that separates words.</summary>
    internal const double WordGap = 0.18;

    /// <summary>Gap along the baseline, relative to the font size, that separates columns.</summary>
    internal const double ColumnGap = 2.5;

    /// <summary>Open a PDF for reading; the text is never logged.</summary>
    /// <exception cref="InvalidDataException">The data is not a readable PDF.</exception>
    public static PdfDocument Open(ReadOnlyMemory<byte> pdf)
    {
        try
        {
            return PdfDocument.Open(pdf, new ParsingOptions { UseLenientParsing = true });
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The message of the parser may quote content of the file.
            throw new InvalidDataException(
                $"The file is not a readable PDF ({e.GetType().Name}).",
                e
            );
        }
    }

    /// <exception cref="InvalidDataException">The data is not a readable PDF.</exception>
    public static PdfText Read(ReadOnlyMemory<byte> pdf)
    {
        using var document = Open(pdf);
        return Read(document);
    }

    public static PdfText Read(PdfDocument document)
    {
        var text = new StringBuilder();
        var map = new List<PdfGlyphRef?>();
        var lines = new List<PdfLine>();
        var withoutText = new List<int>();
        var withImages = new List<int>();
        var displayToUser = new List<Pdf.PdfMatrix>();

        for (var number = 1; number <= document.NumberOfPages; number++)
        {
            Page page;
            try
            {
                page = document.GetPage(number);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new InvalidDataException(
                    $"Page {number} of the PDF cannot be read ({e.GetType().Name}).",
                    e
                );
            }

            displayToUser.Add(Pdf.PdfMatrix.DisplayToUser(page));
            var hasImages = page.NumberOfImages > 0;
            if (hasImages)
            {
                withImages.Add(number);
            }

            var pageLines = ReadLines(page.Letters);
            if (pageLines.Count == 0)
            {
                if (hasImages)
                {
                    withoutText.Add(number);
                }

                continue;
            }

            if (text.Length > 0)
            {
                Append(text, map, "\n\n");
            }

            Line? previous = null;
            foreach (var line in pageLines)
            {
                if (previous is not null)
                {
                    Append(text, map, IsParagraphBreak(previous, line) ? "\n\n" : "\n");
                }

                var lineIndex = lines.Count;
                lines.Add(new PdfLine(number, line.Angle, line.Bottom, line.Top));
                Glyph? last = null;
                foreach (var g in line.Glyphs)
                {
                    if (last is not null && g.X0 - last.X1 > WordGap * Math.Max(g.Size, last.Size))
                    {
                        Append(text, map, " ");
                    }

                    foreach (var c in g.Value)
                    {
                        text.Append(c);
                        map.Add(new PdfGlyphRef(number, g.Index, lineIndex, g.X0, g.X1));
                    }

                    last = g;
                }

                previous = line;
            }
        }

        return new PdfText
        {
            Text = text.ToString(),
            Map = map,
            Lines = lines,
            PageCount = document.NumberOfPages,
            PagesWithoutText = withoutText,
            PagesWithImages = withImages,
            DisplayToUser = displayToUser,
        };
    }

    private static void Append(StringBuilder text, List<PdfGlyphRef?> map, string s)
    {
        text.Append(s);
        for (var i = 0; i < s.Length; i++)
        {
            map.Add(null);
        }
    }

    private static bool IsParagraphBreak(Line previous, Line line)
    {
        if (Math.Abs(previous.Angle - line.Angle) > 1e-6)
        {
            return true;
        }

        // A line that is not directly below the previous one starts a new block (the next
        // column, or a paragraph after extra spacing).
        var size = Math.Max(previous.Size, line.Size);
        var down = previous.Y - line.Y;
        return down < 0 || down > 1.9 * size;
    }

    /// <summary>A glyph in the upright frame of its orientation.</summary>
    internal sealed record Glyph(
        int Index,
        string Value,
        double X0,
        double X1,
        double Y,
        double Size
    );

    /// <summary>A line in the upright frame of its orientation.</summary>
    internal sealed class Line(double angle, List<Glyph> glyphs, int row)
    {
        public double Angle { get; } = angle;

        /// <summary>The row (baseline) the line was cut from.</summary>
        public int Row { get; } = row;

        public List<Glyph> Glyphs { get; } = glyphs;

        public double X0 => Glyphs[0].X0;

        public double X1 => Glyphs.Max(g => g.X1);

        /// <summary>Baseline (median of the glyphs).</summary>
        public double Y { get; } = Median(glyphs.Select(g => g.Y));

        public double Size { get; } = Median(glyphs.Select(g => g.Size));

        public double Bottom => Y - (0.3 * Size);

        public double Top => Y + (0.9 * Size);
    }

    /// <summary>Reconstruct the lines of a page, in reading order.</summary>
    internal static List<Line> ReadLines(IReadOnlyList<Letter> letters)
    {
        var result = new List<Line>();
        foreach (var group in GroupByOrientation(letters).OrderByDescending(g => g.Glyphs.Count))
        {
            var lines = BuildLines(group.Glyphs)
                .Select(l => new Line(group.Angle, l.Glyphs, l.Row))
                .ToList();
            result.AddRange(JoinRows(ReadingOrder(lines)));
        }

        return result;
    }

    private sealed record OrientationGroup(double Angle, List<Glyph> Glyphs);

    /// <summary>
    /// Group the glyphs by the direction of their baseline and rotate every group into an
    /// upright frame (text running left to right, y up).
    /// </summary>
    private static List<OrientationGroup> GroupByOrientation(IReadOnlyList<Letter> letters)
    {
        var candidates = new List<(int Index, Letter Letter, double Angle)>();
        for (var i = 0; i < letters.Count; i++)
        {
            var l = letters[i];
            if (string.IsNullOrWhiteSpace(l.Value) || l.Value.All(char.IsControl))
            {
                continue;
            }

            candidates.Add((i, l, AngleOf(l)));
        }

        // Cluster the angles: consecutive angles (sorted) closer than 3° belong together.
        // This keeps slightly skewed scanned lines in one group.
        var sorted = candidates.OrderBy(c => c.Angle).ToList();
        var clusters = new List<List<(int Index, Letter Letter, double Angle)>>();
        foreach (var c in sorted)
        {
            if (clusters.Count > 0 && c.Angle - clusters[^1][^1].Angle < 3 * Math.PI / 180)
            {
                clusters[^1].Add(c);
            }
            else
            {
                clusters.Add([c]);
            }
        }

        // The angles wrap around at ±180°.
        if (
            clusters.Count > 1
            && clusters[0][0].Angle + (2 * Math.PI) - clusters[^1][^1].Angle < 3 * Math.PI / 180
        )
        {
            clusters[0].AddRange(clusters[^1]);
            clusters.RemoveAt(clusters.Count - 1);
        }

        var groups = new List<OrientationGroup>();
        foreach (var cluster in clusters)
        {
            // Mean direction (as a vector, to handle the wrap-around).
            var angle = Math.Atan2(
                cluster.Sum(c => Math.Sin(c.Angle)),
                cluster.Sum(c => Math.Cos(c.Angle))
            );
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            var glyphs = new List<Glyph>();
            foreach (var (index, l, _) in cluster)
            {
                var start = l.StartBaseLine;
                var x0 = (start.X * cos) + (start.Y * sin);
                var y = (-start.X * sin) + (start.Y * cos);
                var advance = Distance(
                    l.StartBaseLine.X,
                    l.StartBaseLine.Y,
                    l.EndBaseLine.X,
                    l.EndBaseLine.Y
                );
                if (advance <= 0)
                {
                    advance = Math.Max(l.BoundingBox.Width, 0.01);
                }

                var size = l.PointSize > 0 ? l.PointSize : Math.Max(l.BoundingBox.Height, 1);
                glyphs.Add(new Glyph(index, l.Value, x0, x0 + advance, y, size));
            }

            groups.Add(new OrientationGroup(angle, glyphs));
        }

        return groups;
    }

    internal static double AngleOf(Letter l)
    {
        var dx = l.EndBaseLine.X - l.StartBaseLine.X;
        var dy = l.EndBaseLine.Y - l.StartBaseLine.Y;
        if (Math.Abs(dx) + Math.Abs(dy) < 1e-9)
        {
            return l.TextOrientation switch
            {
                TextOrientation.Rotate90 => Math.PI / 2,
                TextOrientation.Rotate180 => Math.PI,
                TextOrientation.Rotate270 => -Math.PI / 2,
                _ => 0,
            };
        }

        return Math.Atan2(dy, dx);
    }

    private static double Distance(double x0, double y0, double x1, double y1) =>
        Math.Sqrt(((x1 - x0) * (x1 - x0)) + ((y1 - y0) * (y1 - y0)));

    /// <summary>Glyphs on (about) the same baseline, while lines are built.</summary>
    private sealed class Row(double top)
    {
        private double _sumY;
        private double _sumSize;

        /// <summary>The baseline of the first glyph (rows are made in descending order).</summary>
        public double Top { get; } = top;

        public List<Glyph> Glyphs { get; } = [];

        public double Y => _sumY / Glyphs.Count;

        public double Size => _sumSize / Glyphs.Count;

        public void Add(Glyph g)
        {
            Glyphs.Add(g);
            _sumY += g.Y;
            _sumSize += g.Size;
        }
    }

    /// <summary>
    /// Build lines from glyphs: glyphs on the same baseline form a row; a row is split
    /// where a wide gap separates columns. Duplicated glyphs (simulated bold) are dropped.
    /// </summary>
    private static List<(List<Glyph> Glyphs, int Row)> BuildLines(List<Glyph> glyphs)
    {
        // Rows: sort by baseline (top first) and join glyphs whose baseline is close to the
        // row's baseline, relative to the smaller font size (tolerates superscripts and
        // the jitter of OCR word boxes).
        // Every row is a candidate (not only the latest ones): on a slightly rotated scan,
        // the baseline of a line rises along it, and rows of other small text elsewhere on
        // the page can come in between in the order by baseline. A row is represented by
        // the average baseline and size of its glyphs, not by its first glyph (which may be
        // a speck of OCR noise of a tiny size).
        var rows = new List<Row>();
        foreach (var g in glyphs.OrderByDescending(g => g.Y).ThenBy(g => g.X0))
        {
            Row? best = null;
            var bestDistance = double.PositiveInfinity;
            for (var r = rows.Count - 1; r >= 0; r--)
            {
                var row = rows[r];
                if (row.Top - g.Y > 2 * Math.Max(row.Size, g.Size))
                {
                    break; // Rows are in descending order of their first baseline.
                }

                var distance = Math.Abs(row.Y - g.Y);
                if (distance <= 0.45 * Math.Min(row.Size, g.Size) && distance < bestDistance)
                {
                    best = row;
                    bestDistance = distance;
                }
            }

            if (best is null)
            {
                best = new Row(g.Y);
                rows.Add(best);
            }

            best.Add(g);
        }

        var lines = new List<(List<Glyph> Glyphs, int Row)>();
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            var ordered = row.Glyphs.OrderBy(g => g.X0).ToList();
            var current = new List<Glyph>();
            foreach (var g in ordered)
            {
                if (current.Count > 0)
                {
                    var last = current[^1];
                    var size = Math.Max(last.Size, g.Size);
                    if (
                        g.Value == last.Value
                        && Math.Abs(g.X0 - last.X0) < 0.15 * size
                        && Math.Abs(g.Y - last.Y) < 0.15 * size
                    )
                    {
                        continue; // Duplicate (simulated bold or shadow).
                    }

                    if (g.X0 - current.Max(c => c.X1) > ColumnGap * size)
                    {
                        lines.Add((current, rowIndex));
                        current = [];
                    }
                }

                current.Add(g);
            }

            if (current.Count > 0)
            {
                lines.Add((current, rowIndex));
            }
        }

        return lines;
    }

    /// <summary>
    /// Join parts of the same row that are read one right after the other (a label and
    /// its value), so that they form one line again. Parts of real columns are not
    /// adjacent in reading order and stay apart.
    /// </summary>
    private static List<Line> JoinRows(List<Line> ordered)
    {
        var result = new List<Line>();
        foreach (var line in ordered)
        {
            if (result.Count > 0 && result[^1].Row == line.Row && line.X0 > result[^1].X1)
            {
                var previous = result[^1];
                result[^1] = new Line(
                    previous.Angle,
                    [.. previous.Glyphs, .. line.Glyphs],
                    line.Row
                );
            }
            else
            {
                result.Add(line);
            }
        }

        return result;
    }

    /// <summary>
    /// Order lines for reading by recursive XY-cut: split at the widest empty band, either
    /// horizontal (top part first) or vertical (left part first).
    /// </summary>
    internal static List<Line> ReadingOrder(List<Line> lines)
    {
        var result = new List<Line>();
        Cut(lines, result, 0);
        return result;
    }

    private static void Cut(List<Line> lines, List<Line> result, int depth)
    {
        if (lines.Count <= 1 || depth > 64)
        {
            result.AddRange(lines.OrderByDescending(l => l.Y).ThenBy(l => l.X0));
            return;
        }

        var (hGap, hAt) = WidestGap(lines.Select(l => (l.Bottom, l.Top)));
        var (vGap, vAt) = WidestGap(lines.Select(l => (l.X0, l.X1)));
        var size = Median(lines.Select(l => l.Size));

        // A vertical cut (columns) needs a real gutter; a horizontal cut any gap.
        if (vGap > 0.8 * size && vGap >= hGap)
        {
            Cut(lines.Where(l => l.X1 <= vAt).ToList(), result, depth + 1);
            Cut(lines.Where(l => l.X1 > vAt).ToList(), result, depth + 1);
        }
        else if (hGap > 0)
        {
            Cut(lines.Where(l => l.Bottom >= hAt).ToList(), result, depth + 1);
            Cut(lines.Where(l => l.Bottom < hAt).ToList(), result, depth + 1);
        }
        else
        {
            result.AddRange(lines.OrderByDescending(l => l.Y).ThenBy(l => l.X0));
        }
    }

    /// <summary>
    /// The widest gap between the projected intervals and a coordinate inside it (the
    /// lower end of the gap). (0, NaN) if the intervals cover one connected range.
    /// </summary>
    private static (double Width, double At) WidestGap(
        IEnumerable<(double Low, double High)> intervals
    )
    {
        var sorted = intervals.OrderBy(i => i.Low).ToList();
        var best = (Width: 0.0, At: double.NaN);
        var reach = sorted[0].High;
        foreach (var (low, high) in sorted.Skip(1))
        {
            if (low - reach > best.Width)
            {
                best = (low - reach, reach);
            }

            reach = Math.Max(reach, high);
        }

        return best;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
    }
}
