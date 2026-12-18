using System.Globalization;
using System.Text;
using HajdeAno.Core.Documents.Pdf;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Graphics.Operations.InlineImages;
using UglyToad.PdfPig.Graphics.Operations.MarkedContent;
using UglyToad.PdfPig.Graphics.Operations.SpecialGraphicsState;
using UglyToad.PdfPig.Graphics.Operations.TextPositioning;
using UglyToad.PdfPig.Graphics.Operations.TextShowing;
using UglyToad.PdfPig.Graphics.Operations.TextState;
using UglyToad.PdfPig.Parser;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace HajdeAno.Core.Documents;

/// <summary>
/// The PDF cannot be anonymized safely. The message never contains content of the PDF.
/// </summary>
public sealed class PdfAnonymizationException(string message, Exception? inner = null)
    : IOException(message, inner);

/// <summary>Replace <paramref name="Length"/> characters of the text from <paramref name="Start"/>.</summary>
public sealed record PdfReplacement(int Start, int Length, string Placeholder);

/// <summary>The anonymized PDF.</summary>
/// <param name="Pdf">The bytes of the new PDF.</param>
/// <param name="Replaced">Number of replaced spans.</param>
public sealed record PdfAnonymizationResult(byte[] Pdf, int Replaced);

/// <summary>
/// Produce an anonymized copy of a PDF: the glyphs of the replaced spans are removed from
/// the content streams, the pixels underneath are erased in images (scans), and the
/// placeholder is written in their place. See DESIGN.md, "PDF output".
/// </summary>
/// <remarks>
/// The output is written anew from a whitelist of objects (pages, their resources and
/// contents), so metadata, annotations, forms, outlines, attachments, the structure tree
/// and earlier revisions of the source are never copied. Before the result is returned,
/// it is read again and verified; any doubt raises <see cref="PdfAnonymizationException"/>
/// instead of returning a partially anonymized document.
/// </remarks>
public static class PdfAnonymizer
{
    /// <summary>Resource name prefix of everything this class adds to a page.</summary>
    private const string Prefix = "HAno";

    /// <summary>
    /// Anonymize with the replaced detections of a review, and erase the given codes
    /// (QR codes, barcodes; see <see cref="PdfCodes"/>).
    /// </summary>
    public static PdfAnonymizationResult Anonymize(
        ReadOnlyMemory<byte> pdf,
        IEnumerable<Detection> detections,
        IReadOnlyList<PdfCode>? codes = null
    ) =>
        Anonymize(
            pdf,
            detections
                .Where(d => d.IsReplaced && d.Placeholder is not null)
                .Select(d => new PdfReplacement(d.Start, d.Length, d.Placeholder!))
                .ToList(),
            codes
        );

    /// <exception cref="PdfAnonymizationException">The PDF cannot be anonymized safely.</exception>
    /// <exception cref="InvalidDataException">The data is not a readable PDF.</exception>
    public static PdfAnonymizationResult Anonymize(
        ReadOnlyMemory<byte> pdf,
        IReadOnlyList<PdfReplacement> replacements,
        IReadOnlyList<PdfCode>? codes = null
    )
    {
        codes ??= [];
        using var document = PdfTextReader.Open(pdf);
        var text = PdfTextReader.Read(document);
        if (text.PagesWithoutText.Count > 0)
        {
            throw new PdfAnonymizationException(
                $"Page(s) {string.Join(", ", text.PagesWithoutText)} of the PDF are scanned images without text (no OCR). Their content cannot be checked, so no anonymized PDF can be made. Run OCR on the PDF first."
            );
        }

        foreach (var r in replacements)
        {
            if (r.Start < 0 || r.Length <= 0 || r.Start + r.Length > text.Text.Length)
            {
                throw new ArgumentException("A replacement lies outside of the text of the PDF.");
            }
        }

        var plans = Plan(document, text, replacements, codes);
        var output = Write(document, plans, out var fontNumber, out var replaced);
        Verify(output, text, replacements, plans, fontNumber);
        VerifyReplacedObjectsAreGone(output, replaced);
        VerifyCodes(output, codes);
        return new PdfAnonymizationResult(output, replacements.Count);
    }

    // ---------------------------------------------------------------------------------
    // Planning: which glyphs go, which areas are erased, where the placeholders go.
    // ---------------------------------------------------------------------------------

    /// <summary>A placeholder to write where a value was removed.</summary>
    /// <param name="Text">The placeholder.</param>
    /// <param name="X">Start of the value on its baseline (as displayed, see PagePlan).</param>
    /// <param name="Y">Start of the value on its baseline (as displayed).</param>
    /// <param name="Angle">Direction of the line.</param>
    /// <param name="Size">Font size of the value.</param>
    /// <param name="Width">Width of the removed value along the line.</param>
    /// <param name="Scale">Horizontal scale in percent (Tz), set by <see cref="Layout"/>.</param>
    /// <param name="FontSize">Font size to write, set by <see cref="Layout"/>.</param>
    /// <param name="Limit">The placeholder ends here at the latest (along its line).</param>
    private sealed record PlaceholderPlan(
        string Text,
        double X,
        double Y,
        double Angle,
        double Size,
        double Width,
        double Scale = 100,
        double FontSize = 0,
        double Limit = double.PositiveInfinity
    )
    {
        /// <summary>The placeholder as written: ASCII only, never anything raw.</summary>
        public string Ascii { get; } =
            new(Text.Select(c => c is >= ' ' and < (char)127 ? c : '?').ToArray());

        /// <summary>Width at the size of the value, without scaling.</summary>
        public double Natural => HelveticaWidth(Ascii) / 1000 * Size;
    }

    private sealed class PagePlan
    {
        public HashSet<int> Removed { get; } = [];

        public List<PdfArea> RemoveAreas { get; } = [];

        public List<PdfArea> EraseAreas { get; } = [];

        public List<PlaceholderPlan> Placeholders { get; } = [];

        /// <summary>
        /// The areas and placeholders are in the frame of PdfPig's letters (as displayed);
        /// this maps them to user space, where content, images and text matrices live.
        /// </summary>
        public PdfMatrix DisplayToUser { get; set; } = PdfMatrix.Identity;
    }

    private static Dictionary<int, PagePlan> Plan(
        PdfDocument document,
        PdfText text,
        IReadOnlyList<PdfReplacement> replacements,
        IReadOnlyList<PdfCode> codes
    )
    {
        var plans = new Dictionary<int, PagePlan>();
        var pages = new Dictionary<int, Page>();
        Page GetPage(int n) => pages.TryGetValue(n, out var p) ? p : pages[n] = document.GetPage(n);

        // Codes: their pixels are erased (they are given in user space).
        foreach (var code in codes)
        {
            if (code.Page < 1 || code.Page > document.NumberOfPages)
            {
                throw new ArgumentException("A code lies outside of the pages of the PDF.");
            }

            var page = GetPage(code.Page);
            var plan = plans.TryGetValue(code.Page, out var existing)
                ? existing
                : plans[code.Page] = new PagePlan { DisplayToUser = PdfMatrix.DisplayToUser(page) };
            var toDisplay = plan.DisplayToUser.Invert() ?? PdfMatrix.Identity;
            var corners = new[]
            {
                toDisplay.Apply(code.X0, code.Y0),
                toDisplay.Apply(code.X1, code.Y0),
                toDisplay.Apply(code.X1, code.Y1),
                toDisplay.Apply(code.X0, code.Y1),
            };
            plan.EraseAreas.Add(
                new PdfArea(
                    code.Page,
                    0,
                    corners.Min(c => c.X),
                    corners.Max(c => c.X),
                    corners.Min(c => c.Y),
                    corners.Max(c => c.Y)
                )
            );
        }

        foreach (var r in replacements)
        {
            var groups = new List<(int Line, List<int> Letters)>();
            for (var i = r.Start; i < r.Start + r.Length; i++)
            {
                if (text.Map[i] is not { } g)
                {
                    continue;
                }

                var group = groups.FindIndex(x => x.Line == g.Line);
                if (group < 0)
                {
                    groups.Add((g.Line, [g.Letter]));
                }
                else if (!groups[group].Letters.Contains(g.Letter))
                {
                    groups[group].Letters.Add(g.Letter);
                }
            }

            var first = true;
            foreach (var (line, letterIndices) in groups)
            {
                var pageNumber = text.Lines[line].Page;
                var page = GetPage(pageNumber);
                var plan = plans.TryGetValue(pageNumber, out var p)
                    ? p
                    : plans[pageNumber] = new PagePlan
                    {
                        DisplayToUser = PdfMatrix.DisplayToUser(page),
                    };
                var angle = text.Lines[line].Angle;
                var frame = new PdfArea(pageNumber, angle, 0, 0, 0, 0);

                var letters = letterIndices.Select(i => page.Letters[i]).ToList();
                var size = Median(letters.Select(Size));
                var starts = letters
                    .Select(l => frame.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y))
                    .ToList();
                var ends = letters
                    .Select(l => frame.ToFrame(l.EndBaseLine.X, l.EndBaseLine.Y))
                    .ToList();
                var x0 = starts.Concat(ends).Min(s => s.X);
                var x1 = starts.Concat(ends).Max(s => s.X);
                var y = Median(starts.Select(s => s.Y));
                var corners = letters
                    .SelectMany(l =>
                        new[]
                        {
                            l.BoundingBox.BottomLeft,
                            l.BoundingBox.BottomRight,
                            l.BoundingBox.TopLeft,
                            l.BoundingBox.TopRight,
                        }
                    )
                    .Select(c => frame.ToFrame(c.X, c.Y))
                    .ToList();
                var bottom = Math.Min(y - (0.25 * size), corners.Min(c => c.Y));
                var top = Math.Max(y + (0.8 * size), corners.Max(c => c.Y));

                var remove = new PdfArea(
                    pageNumber,
                    angle,
                    x0 - (0.02 * size),
                    x1 + (0.02 * size),
                    bottom,
                    top
                );
                plan.RemoveAreas.Add(remove);
                plan.EraseAreas.Add(remove.Grow(0.08 * size, 0.1 * size));
                foreach (var i in letterIndices)
                {
                    plan.Removed.Add(i);
                }

                if (
                    first
                    && VerticalColumn(
                        page,
                        letters,
                        r.Placeholder,
                        angle,
                        x0,
                        x1,
                        y,
                        size,
                        bottom,
                        top
                    )
                        is { } vertical
                )
                {
                    plan.Placeholders.Add(vertical);
                    first = false;
                }
                else if (first)
                {
                    var (px, py) = frame.ToPage(x0, y);
                    plan.Placeholders.Add(
                        new PlaceholderPlan(
                            r.Placeholder,
                            px,
                            py,
                            angle,
                            VisibleSize(page, letters, size, angle, frame, y),
                            x1 - x0
                        )
                    );
                    first = false;
                }
            }
        }

        // Every glyph inside a removed area goes, too: duplicates (simulated bold), glyphs
        // without Unicode and spaces that the text does not refer to.
        foreach (var (pageNumber, plan) in plans)
        {
            var page = GetPage(pageNumber);
            for (var i = 0; i < page.Letters.Count; i++)
            {
                if (InAnyArea(page.Letters[i], plan.RemoveAreas))
                {
                    plan.Removed.Add(i);
                }
            }

            Layout(page, plan);
        }

        return plans;
    }

    /// <summary>
    /// Where text starts after a wide gap on its row (the start of a column), from the
    /// kept letters of the page, as (x, y, angle) on the page.
    /// </summary>
    private static List<(double X, double Y, double Angle)> ColumnStarts(Page page, PagePlan plan)
    {
        var letters = page
            .Letters.Where(
                (l, i) => !plan.Removed.Contains(i) && !string.IsNullOrWhiteSpace(l.Value)
            )
            .Select(l =>
            {
                var angle = PdfTextReader.AngleOf(l);
                var frame = new PdfArea(page.Number, angle, 0, 0, 0, 0);
                var (x0, y) = frame.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y);
                var (x1, _) = frame.ToFrame(l.EndBaseLine.X, l.EndBaseLine.Y);
                return (L: l, Angle: angle, X0: x0, X1: x1, Y: y, Size: Size(l));
            })
            .OrderBy(l => Math.Round(l.Angle, 2))
            .ThenByDescending(l => l.Y)
            .ThenBy(l => l.X0)
            .ToList();
        // Rows: letters of one direction on (almost) the same baseline, left to right.
        var rows = new List<(double Angle, double Y, double Size, List<int> Members)>();
        for (var i = 0; i < letters.Count; i++)
        {
            var l = letters[i];
            var row = rows.FindLastIndex(r =>
                Math.Abs(Math.IEEERemainder(r.Angle - l.Angle, 2 * Math.PI)) < 0.01
                && Math.Abs(r.Y - l.Y) < 0.5 * Math.Min(r.Size, l.Size)
            );
            if (row < 0 || row < rows.Count - 3)
            {
                rows.Add((l.Angle, l.Y, l.Size, [i]));
            }
            else
            {
                rows[row].Members.Add(i);
            }
        }

        var result = new List<(double, double, double)>();
        foreach (var row in rows)
        {
            var before = double.NegativeInfinity;
            foreach (var i in row.Members.OrderBy(i => letters[i].X0))
            {
                var l = letters[i];
                if (l.X0 - before > PdfTextReader.ColumnGap * l.Size)
                {
                    result.Add((l.L.StartBaseLine.X, l.L.StartBaseLine.Y, l.Angle));
                }

                before = Math.Max(before, l.X1);
            }
        }

        return result;
    }

    /// <summary>
    /// Lay out the placeholders of each line. A placeholder is often longer than the value
    /// ("Mia" becomes "[PERSON_2_FIRST]"), or much shorter. It must never overlap text that
    /// stays or another placeholder, and must not leave a gap that a reader would take for
    /// a column break: either would mix up the text for every reader (and the check that
    /// every placeholder is in the output would refuse the file).
    /// <list type="bullet">
    /// <item>Placeholders with no kept text between them (adjacent values) form a run that
    /// shares the room up to the next kept text, one after another with a word gap.</item>
    /// <item>A placeholder shorter than its value is stretched over all of it: a gap
    /// would be read as a space (before a comma) or a column break.</item>
    /// <item>A run that does not fit is compressed (down to 60 %), then made smaller.</item>
    /// </list>
    /// </summary>
    private static void Layout(Page page, PagePlan plan)
    {
        const double Gap = 0.3; // A word gap, relative to the font size (the reader: 0.18).
        const double MinScale = 60;

        static bool SameDirection(double a, double b) =>
            Math.Abs(Math.IEEERemainder(a - b, 2 * Math.PI)) < 10 * Math.PI / 180;

        var starts = ColumnStarts(page, plan);

        // Each placeholder in the frame of its line: start, baseline, where the next kept
        // text on the line starts, and where the next column starts.
        var unsorted = plan
            .Placeholders.Select(ph =>
            {
                var frame = new PdfArea(page.Number, ph.Angle, 0, 0, 0, 0);
                var (x, y) = frame.ToFrame(ph.X, ph.Y);
                var kept = double.PositiveInfinity;
                for (var i = 0; i < page.Letters.Count; i++)
                {
                    var l = page.Letters[i];
                    if (
                        plan.Removed.Contains(i)
                        || string.IsNullOrWhiteSpace(l.Value)
                        || !SameDirection(PdfTextReader.AngleOf(l), ph.Angle)
                    )
                    {
                        continue;
                    }

                    var (lx, ly) = frame.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y);
                    if (Math.Abs(ly - y) < 0.5 * ph.Size && lx > x + (0.5 * ph.Width))
                    {
                        kept = Math.Min(kept, lx);
                    }
                }

                // Text of another column nearby (a few lines up or down), to the right of
                // the value: the placeholder must leave the gutter before it.
                var valueEnd = x + ph.Width;
                var barrier = double.PositiveInfinity;
                foreach (var (sx, sy, sAngle) in starts)
                {
                    if (!SameDirection(sAngle, ph.Angle))
                    {
                        continue;
                    }

                    var (fx, fy) = frame.ToFrame(sx, sy);
                    if (fx > valueEnd && Math.Abs(fy - y) < 4 * ph.Size)
                    {
                        barrier = Math.Min(barrier, fx);
                    }
                }

                return (Ph: ph, Frame: frame, X: x, Y: y, Kept: kept, Barrier: barrier);
            })
            .OrderByDescending(i => i.Y)
            .ToList();

        // Group into lines, left to right. Directions only nearly agree in scans (a
        // slightly rotated page gives angles of 0.00 and 0.01), so lines are found with a
        // tolerance, not by the exact angle: neighbours on a line must know of each other.
        var lineGroups = new List<List<int>>();
        for (var i = 0; i < unsorted.Count; i++)
        {
            var line = lineGroups.FirstOrDefault(g =>
                SameDirection(unsorted[g[0]].Ph.Angle, unsorted[i].Ph.Angle)
                && Math.Abs(unsorted[g[0]].Y - unsorted[i].Y)
                    < 0.5 * Math.Min(unsorted[g[0]].Ph.Size, unsorted[i].Ph.Size)
            );
            if (line is null)
            {
                lineGroups.Add([i]);
            }
            else
            {
                line.Add(i);
            }
        }

        var items = lineGroups
            .SelectMany(g => g.Select(i => unsorted[i]).OrderBy(i => i.X))
            .ToList();

        var result = new Dictionary<PlaceholderPlan, PlaceholderPlan>();

        bool SameLine(int a, int b) =>
            SameDirection(items[a].Ph.Angle, items[b].Ph.Angle)
            && Math.Abs(items[a].Y - items[b].Y) < 0.5 * items[a].Ph.Size;

        // Where the text after a placeholder starts: kept text, or the next placeholder.
        double Next(int a) =>
            a + 1 < items.Count && SameLine(a, a + 1) && items[a + 1].X > items[a].X
                ? Math.Min(items[a].Kept, items[a + 1].X)
                : items[a].Kept;

        // A gap wider than this after a value separates columns (the reader: 2.5).
        const double WordSpace = 2.0;
        var k = 0;
        while (k < items.Count)
        {
            // A run: the next placeholder follows on the same line after a word gap, with
            // no kept text between them.
            var run = new List<int> { k };
            while (
                k + 1 < items.Count
                && SameLine(k, k + 1)
                && items[k + 1].X > items[k].X
                && items[k + 1].X < items[k].Kept
                && items[k + 1].X - (items[k].X + items[k].Ph.Width) <= WordSpace * items[k].Ph.Size
            )
            {
                k++;
                run.Add(k);
            }

            k++;
            var last = items[run[^1]];
            var size = items[run[0]].Ph.Size;
            var next = Next(run[^1]);
            var valueEnd = last.X + last.Ph.Width;
            // Up to the next word; before a column gap, only so far that it stays one.
            var columnMargin = (PdfTextReader.ColumnGap + 0.5) * size;
            var end =
                next - valueEnd > WordSpace * size ? next - columnMargin : next - (Gap * size);
            // At least the value itself, unless the next word starts inside it (OCR word
            // boxes overlap): then up to that word, never over it (touching it, as a comma
            // after a name does, is fine; a gap would be read as a space).
            end = Math.Max(
                Math.Min(end, last.Barrier - columnMargin),
                Math.Min(valueEnd, next - (0.02 * size))
            );
            // Never beyond the limit of the placeholder (vertical text: the next text in its
            // column, or the edge of the page).
            end = Math.Min(end, Math.Max(last.Ph.Limit, valueEnd));

            // Natural layout: each at its value (or after the previous one), stretched over
            // its value if shorter.
            // A placeholder shorter than its value is stretched only as far as needed: up
            // to the next text if it touched the value (a gap would be read as a space, e.g.
            // before a comma), else so far that the gap stays a word gap and is not read
            // as a column break; at the end of a line or before another column, not at all.
            var widths = run.Select(
                    (i, j) =>
                    {
                        var item = items[i];
                        var ph = item.Ph;
                        if (ph.Natural <= 0 || ph.Natural >= ph.Width)
                        {
                            return ph.Natural;
                        }

                        var after = j + 1 < run.Count ? items[run[j + 1]].X : next;
                        var gap = after - (item.X + ph.Width);
                        if (double.IsPositiveInfinity(after) || gap > WordSpace * ph.Size)
                        {
                            return ph.Natural; // The end of a line or of a column.
                        }

                        return gap < PdfTextReader.WordGap * ph.Size
                            ? ph.Width
                            : Math.Clamp(
                                after - item.X - (WordSpace * ph.Size),
                                ph.Natural,
                                ph.Width
                            );
                    }
                )
                .ToList();
            var positions = new List<double>();
            var cursor = double.NegativeInfinity;
            for (var j = 0; j < run.Count; j++)
            {
                var x = Math.Max(items[run[j]].X, cursor);
                positions.Add(x);
                cursor = x + widths[j] + (Gap * items[run[j]].Ph.Size);
            }

            var factor = 1.0;
            if (positions[^1] + widths[^1] > end)
            {
                // Packed from the start of the run, all compressed alike.
                var gaps = Gap * size * (run.Count - 1);
                var natural = run.Sum(i => items[i].Ph.Natural);
                factor =
                    natural <= 0 ? 1 : Math.Max(0.01, (end - items[run[0]].X - gaps) / natural);
                cursor = items[run[0]].X;
                for (var j = 0; j < run.Count; j++)
                {
                    widths[j] = items[run[j]].Ph.Natural * factor;
                    positions[j] = cursor;
                    cursor += widths[j] + (Gap * size);
                }
            }

            for (var j = 0; j < run.Count; j++)
            {
                var item = items[run[j]];
                var ph = item.Ph;
                var scale = ph.Natural <= 0 ? 100 : widths[j] / ph.Natural * 100;
                var fontSize = ph.Size;
                if (scale < MinScale)
                {
                    fontSize = ph.Size * scale / MinScale;
                    scale = MinScale;
                }

                var (px, py) = item.Frame.ToPage(positions[j], item.Y);
                result[ph] = ph with { X = px, Y = py, Scale = scale, FontSize = fontSize };
            }
        }

        for (var i = 0; i < plan.Placeholders.Count; i++)
        {
            plan.Placeholders[i] = result[plan.Placeholders[i]];
        }
    }

    private static bool InAnyArea(Letter l, IEnumerable<PdfArea> areas)
    {
        var b = l.BoundingBox;
        var cx = (b.BottomLeft.X + b.BottomRight.X + b.TopLeft.X + b.TopRight.X) / 4;
        var cy = (b.BottomLeft.Y + b.BottomRight.Y + b.TopLeft.Y + b.TopRight.Y) / 4;
        var angle = PdfTextReader.AngleOf(l);
        return areas.Any(a =>
            a.Contains(cx, cy)
            && Math.Abs(Math.IEEERemainder(angle - a.Angle, 2 * Math.PI)) < 10 * Math.PI / 180
            && OnTheLineOf(l, a)
        );
    }

    /// <summary>
    /// The letter stands on the line of the area: its baseline is in the lower half of the
    /// area (which reaches from below the descenders to above the ascenders). With tight
    /// line spacing, the area also covers the bottom of the line above, e.g. the center of
    /// a "." there, which must stay.
    /// </summary>
    private static bool OnTheLineOf(Letter l, PdfArea area)
    {
        var (_, baseline) = area.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y);
        return baseline >= area.Y0 && baseline <= (area.Y0 + area.Y1) / 2;
    }

    /// <summary>
    /// A placeholder running upwards, for a value that is a piece of vertical text which
    /// the OCR read as a column of short horizontal pieces (e.g. a code printed along the
    /// edge of the page): the value is narrow, other short pieces are stacked right above
    /// or below it, and a horizontal placeholder would not fit before the edge of the page.
    /// Null if the value is not such a piece.
    /// </summary>
    private static PlaceholderPlan? VerticalColumn(
        Page page,
        List<Letter> value,
        string placeholder,
        double angle,
        double x0,
        double x1,
        double y,
        double size,
        double bottom,
        double top
    )
    {
        var width = x1 - x0;
        var natural = HelveticaWidth(placeholder) / 1000 * size;
        if (
            Math.Abs(Math.IEEERemainder(angle, 2 * Math.PI)) > 10 * Math.PI / 180
            || width <= 0
            || width > 3 * size
            || page.Width - x0 >= 0.6 * natural
        )
        {
            return null;
        }

        // The pieces of the column: short horizontal text overlapping the value
        // horizontally, on other lines close above or below.
        var values = value.ToHashSet();
        var stack = page
            .Letters.Where(l =>
                !values.Contains(l)
                && !string.IsNullOrWhiteSpace(l.Value)
                && Math.Abs(Math.IEEERemainder(PdfTextReader.AngleOf(l), 2 * Math.PI))
                    < 10 * Math.PI / 180
            )
            .Where(l =>
            {
                var lx0 = Math.Min(l.StartBaseLine.X, l.EndBaseLine.X);
                var lx1 = Math.Max(l.StartBaseLine.X, l.EndBaseLine.X);
                var overlap = Math.Min(x1, lx1) - Math.Max(x0, lx0);
                var dy = Math.Abs(l.StartBaseLine.Y - y);
                return overlap > 0.5 * Math.Min(width, Math.Max(lx1 - lx0, 0.1 * size))
                    && dy > 0.6 * size
                    && dy < 2.5 * size;
            })
            .ToList();
        if (stack.Count == 0)
        {
            return null;
        }

        // Upright in the column, as wide as the column allows; from the bottom of the value
        // upwards, at most up to the next text in the column or the top of the column.
        var fontSize = Math.Min(size, width / 0.72);
        var center = (x0 + x1) / 2;
        var limit = page
            .Letters.Where(l =>
                !values.Contains(l)
                && !string.IsNullOrWhiteSpace(l.Value)
                && l.BoundingBox.Bottom >= top - (0.05 * size)
                && Math.Min(x1, l.BoundingBox.Right) - Math.Max(x0, l.BoundingBox.Left) > 0
            )
            .Select(l => l.BoundingBox.Bottom - (0.1 * fontSize))
            .DefaultIfEmpty(page.Height)
            .Min();
        // Not beyond the column either: the OCR may have missed printed text above it.
        limit = Math.Min(limit, Math.Max(top, stack.Max(l => l.BoundingBox.Top)));
        return new PlaceholderPlan(
            placeholder,
            center + (0.36 * fontSize),
            bottom,
            Math.PI / 2,
            fontSize,
            top - bottom,
            Limit: Math.Max(limit, top)
        );
    }

    /// <summary>
    /// The size of the text as it is seen, for the placeholder. OCR text layers (Tesseract's
    /// GlyphLessFont) give the height of the whole line as font size, about twice the size
    /// of the printed text: a placeholder of that size would overlap the lines around it.
    /// The letters of a line advance by about half the font size, so the size is at most
    /// twice the median advance of the letters on the line, where that is clearly smaller.
    /// </summary>
    private static double VisibleSize(
        Page page,
        List<Letter> value,
        double size,
        double angle,
        PdfArea frame,
        double y
    )
    {
        var advances = page
            .Letters.Where(l =>
                !string.IsNullOrWhiteSpace(l.Value)
                && Math.Abs(Math.IEEERemainder(PdfTextReader.AngleOf(l) - angle, 2 * Math.PI))
                    < 10 * Math.PI / 180
                && Math.Abs(frame.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y).Y - y) < 0.3 * size
            )
            .Concat(value)
            .Select(l =>
            {
                var (sx, _) = frame.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y);
                var (ex, _) = frame.ToFrame(l.EndBaseLine.X, l.EndBaseLine.Y);
                return ex - sx;
            })
            .Where(a => a > 0)
            .ToList();
        if (advances.Count < 3)
        {
            return size;
        }

        // Only where the font size is clearly too large (OCR layers): for normal text the
        // estimate scatters around the font size, which is right as it is.
        var visible = 2 * Median(advances);
        return visible < 0.75 * size ? Math.Max(visible, 0.4 * size) : size;
    }

    private static double Size(Letter l) =>
        l.PointSize > 0 ? l.PointSize : Math.Max(1, l.BoundingBox.Height);

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count == 0 ? 0 : sorted[sorted.Count / 2];
    }

    // ---------------------------------------------------------------------------------
    // Writing.
    // ---------------------------------------------------------------------------------

    private static byte[] Write(
        PdfDocument document,
        Dictionary<int, PagePlan> plans,
        out long fontNumber,
        out HashSet<string> replaced
    )
    {
        replaced = [];
        var kept = new HashSet<string>();
        var scanner = document.Structure.TokenScanner;
        var writer = new PdfObjectWriter(scanner);
        var font = writer.Add(
            new DictionaryToken(
                new Dictionary<NameToken, IToken>
                {
                    [NameToken.Type] = NameToken.Font,
                    [NameToken.Subtype] = NameToken.Type1,
                    [NameToken.BaseFont] = NameToken.Create("Helvetica"),
                    [NameToken.Encoding] = NameToken.Create("WinAnsiEncoding"),
                }
            )
        );
        fontNumber = font.Data.ObjectNumber;

        var pagesRef = writer.Reserve();
        var kids = new List<IToken>();
        for (var number = 1; number <= document.NumberOfPages; number++)
        {
            var page = document.GetPage(number);
            var plan = plans.TryGetValue(number, out var p) ? p : new PagePlan();
            kids.Add(WritePage(document, page, plan, writer, pagesRef, font, replaced, kept));
        }

        // An original still drawn unchanged elsewhere (a form shared by pages, changed
        // on one of them only) stays, as it must.
        replaced.ExceptWith(kept);

        writer.Set(
            pagesRef,
            new DictionaryToken(
                new Dictionary<NameToken, IToken>
                {
                    [NameToken.Type] = NameToken.Pages,
                    [NameToken.Kids] = new ArrayToken(kids),
                    [NameToken.Count] = new NumericToken(kids.Count),
                }
            )
        );
        var catalog = writer.Add(
            new DictionaryToken(
                new Dictionary<NameToken, IToken>
                {
                    [NameToken.Type] = NameToken.Catalog,
                    [NameToken.Pages] = pagesRef,
                }
            )
        );
        return writer.Write(catalog);
    }

    private static IndirectReferenceToken WritePage(
        PdfDocument document,
        Page page,
        PagePlan plan,
        PdfObjectWriter writer,
        IndirectReferenceToken parent,
        IndirectReferenceToken font,
        HashSet<string> replaced,
        HashSet<string> kept
    )
    {
        var scanner = document.Structure.TokenScanner;
        var resources = InheritedResources(page.Dictionary, scanner)
            ?? new DictionaryToken(new Dictionary<NameToken, IToken>());

        var rewriter = new ContentRewriter(page, plan, scanner);
        var (ops, extra) = rewriter.Process(page.Operations, resources, new TextGraphicsState());
        rewriter.CheckAllRemoved();
        replaced.UnionWith(rewriter.Replaced);
        kept.UnionWith(rewriter.Kept);

        using var content = new MemoryStream();
        content.Write("q\n"u8);
        foreach (var op in ops)
        {
            op.Write(content);
        }

        content.Write("\nQ\n"u8);

        resources = WithXObjects(resources, extra, scanner, rewriter.Invoked(resources));
        if (plan.Placeholders.Count > 0)
        {
            var fonts = PdfObjectWriter.Resolve<DictionaryToken>(
                resources.Data.GetValueOrDefault(NameToken.Font.Data),
                scanner
            ) ?? new DictionaryToken(new Dictionary<NameToken, IToken>());
            var fontName = UniqueName(fonts, Prefix + "Ph");
            resources = resources.With(NameToken.Font, fonts.With(fontName, font));
            foreach (var ph in plan.Placeholders)
            {
                WritePlaceholder(content, ph, fontName, plan.DisplayToUser);
            }
        }

        var media = page.MediaBox.Bounds;
        var crop = page.CropBox.Bounds;
        var dictionary = new Dictionary<NameToken, IToken>
        {
            [NameToken.Type] = NameToken.Page,
            [NameToken.Parent] = parent,
            [NameToken.MediaBox] = Rectangle(media),
            [NameToken.CropBox] = Rectangle(crop),
            [NameToken.Rotate] = new NumericToken(page.Rotation.Value),
            [NameToken.Resources] = writer.Copy(resources),
            [NameToken.Contents] = writer.Add(
                PdfObjectWriter.FlateStream(
                    new DictionaryToken(new Dictionary<NameToken, IToken>()),
                    content.ToArray()
                )
            ),
        };
        if (page.Dictionary.TryGet(NameToken.Group, out var group))
        {
            dictionary[NameToken.Group] = writer.Copy(group);
        }

        // The page dictionary is new and refers only to objects of the output (the copier
        // would drop its "Parent"), so it is stored as it is.
        var reference = writer.Reserve();
        writer.SetRaw(reference, new DictionaryToken(dictionary));
        return reference;
    }

    private static ArrayToken Rectangle(PdfRectangle r) =>
        new([
            new NumericToken(r.Left),
            new NumericToken(r.Bottom),
            new NumericToken(r.Right),
            new NumericToken(r.Top),
        ]);

    private static DictionaryToken? InheritedResources(
        DictionaryToken page,
        IPdfTokenScanner scanner
    )
    {
        var current = page;
        for (var depth = 0; depth < 64 && current is not null; depth++)
        {
            if (current.TryGet(NameToken.Resources, out var resources))
            {
                return PdfObjectWriter.Resolve<DictionaryToken>(resources, scanner);
            }

            current = current.TryGet(NameToken.Parent, out var parent)
                ? PdfObjectWriter.Resolve<DictionaryToken>(parent, scanner)
                : null;
        }

        return null;
    }

    /// <summary>
    /// The resources with the new images and forms (<paramref name="extra"/>), and with
    /// only those of the others that the content still draws (<paramref name="invoked"/>):
    /// an image that was replaced by its erased copy must not stay in the file, where it
    /// would not be seen on the page but could be extracted.
    /// </summary>
    private static DictionaryToken WithXObjects(
        DictionaryToken resources,
        Dictionary<string, IToken> extra,
        IPdfTokenScanner scanner,
        HashSet<string> invoked
    )
    {
        var original = PdfObjectWriter.Resolve<DictionaryToken>(
            resources.Data.GetValueOrDefault(NameToken.Xobject.Data),
            scanner
        );
        if (original is null && extra.Count == 0)
        {
            return resources;
        }

        var xobjects = new Dictionary<NameToken, IToken>();
        foreach (var (name, token) in original?.Data ?? new Dictionary<string, IToken>())
        {
            if (invoked.Contains(name))
            {
                xobjects[NameToken.Create(name)] = token;
            }
        }

        foreach (var (name, token) in extra)
        {
            xobjects[NameToken.Create(name)] = token;
        }

        return resources.With(NameToken.Xobject, new DictionaryToken(xobjects));
    }

    private static string UniqueName(DictionaryToken dictionary, string stem)
    {
        var name = stem;
        for (var i = 1; dictionary.ContainsKey(NameToken.Create(name)); i++)
        {
            name = stem + i.ToString(CultureInfo.InvariantCulture);
        }

        return name;
    }

    private static readonly Lazy<Dictionary<int, double>> HelveticaWidths = new(() =>
    {
        var metrics = Standard14.GetAdobeFontMetrics(Standard14Font.Helvetica);
        var widths = new Dictionary<int, double>();
        foreach (var m in metrics.CharacterMetrics.Values)
        {
            if (m.CharacterCode is >= 32 and < 127)
            {
                widths[m.CharacterCode] = m.Width.X;
            }
        }

        return widths;
    });

    /// <summary>Width of an ASCII text in Helvetica, in 1/1000 of the font size.</summary>
    internal static double HelveticaWidth(string text) =>
        text.Sum(c => HelveticaWidths.Value.GetValueOrDefault(c, 556));

    private static void WritePlaceholder(
        MemoryStream content,
        PlaceholderPlan ph,
        string fontName,
        PdfMatrix displayToUser
    )
    {
        // Laid out by Layout: position, horizontal scale and size.
        var ascii = ph.Ascii;
        var size = ph.FontSize > 0 ? ph.FontSize : ph.Size;
        var scale = ph.Scale;
        // The text matrix in the displayed frame, then into user space (where the content
        // stream draws), so that the placeholder appears where the value was.
        var tm = new PdfMatrix(
            Math.Cos(ph.Angle),
            Math.Sin(ph.Angle),
            -Math.Sin(ph.Angle),
            Math.Cos(ph.Angle),
            ph.X,
            ph.Y
        ).Then(displayToUser);
        var escaped = ascii
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);
        var s = string.Create(
            CultureInfo.InvariantCulture,
            $"q BT /{fontName} {N(size)} Tf {N(scale)} Tz 0 Tr 0 Tc 0 Tw 0 Ts 0 g {N(tm.A)} {N(tm.B)} {N(tm.C)} {N(tm.D)} {N(tm.E)} {N(tm.F)} Tm ({escaped}) Tj ET Q\n"
        );
        content.Write(Encoding.ASCII.GetBytes(s));
    }

    private static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>The part of the graphics state that matters for rewriting.</summary>
    private sealed class TextGraphicsState
    {
        public PdfMatrix Ctm { get; set; } = PdfMatrix.Identity;

        public double CharSpacing { get; set; }

        public double WordSpacing { get; set; }

        public double FontSize { get; set; }

        public TextGraphicsState Clone() => (TextGraphicsState)MemberwiseClone();
    }

    /// <summary>
    /// Rewrite the content of a page and of the form XObjects it uses, removing the
    /// planned glyphs and erasing the planned areas in images.
    /// </summary>
    private sealed class ContentRewriter(Page page, PagePlan plan, IPdfTokenScanner scanner)
    {
        private readonly Dictionary<int, List<int>> _lettersBySequence = page
            .Letters.Select((l, i) => (l, i))
            .GroupBy(x => x.l.TextSequence)
            .ToDictionary(g => g.Key, g => g.Select(x => x.i).ToList());

        private readonly HashSet<int> _done = [];
        private int _sequence;
        private int _renamed;

        /// <summary>The names of images and forms drawn, per resources (content stream).</summary>
        private readonly Dictionary<DictionaryToken, HashSet<string>> _invoked = new(
            ReferenceEqualityComparer.Instance
        );

        /// <summary>SHA-256 of the data of the images and forms replaced by changed copies.</summary>
        public HashSet<string> Replaced { get; } = [];

        /// <summary>SHA-256 of the data of the images and forms still drawn unchanged.</summary>
        public HashSet<string> Kept { get; } = [];

        /// <summary>The images and forms drawn by content that uses these resources.</summary>
        public HashSet<string> Invoked(DictionaryToken resources) =>
            _invoked.TryGetValue(resources, out var names) ? names : [];

        public void CheckAllRemoved()
        {
            if (!plan.Removed.IsSubsetOf(_done))
            {
                throw new PdfAnonymizationException(
                    $"Some text on page {page.Number} could not be located in the content of the PDF, so it cannot be removed safely."
                );
            }
        }

        public (List<IGraphicsStateOperation> Ops, Dictionary<string, IToken> Extra) Process(
            IReadOnlyList<IGraphicsStateOperation> operations,
            DictionaryToken resources,
            TextGraphicsState initial
        )
        {
            var output = new List<IGraphicsStateOperation>(operations.Count);
            var extra = new Dictionary<string, IToken>();
            var stack = new Stack<TextGraphicsState>();
            var state = initial.Clone();

            foreach (var op in operations)
            {
                switch (op)
                {
                    case Push:
                        stack.Push(state.Clone());
                        break;
                    case Pop:
                        if (stack.Count > 0)
                        {
                            state = stack.Pop();
                        }

                        break;
                    case ModifyCurrentTransformationMatrix cm:
                        state.Ctm = PdfMatrix.FromArray(cm.Value).Then(state.Ctm);
                        break;
                    case SetCharacterSpacing tc:
                        state.CharSpacing = tc.Spacing;
                        break;
                    case SetWordSpacing tw:
                        state.WordSpacing = tw.Spacing;
                        break;
                    case SetFontAndSize tf:
                        state.FontSize = tf.Size;
                        break;
                    case MoveToNextLineShowTextWithSpacing quote:
                        state.WordSpacing = quote.WordSpacing;
                        state.CharSpacing = quote.CharacterSpacing;
                        break;
                }

                switch (op)
                {
                    case ShowText
                    or ShowTextsWithPositioning
                    or MoveToNextLineShowText
                    or MoveToNextLineShowTextWithSpacing:
                        _sequence++;
                        output.AddRange(RewriteShow(op, state));
                        break;
                    case InvokeNamedXObject xobject:
                        var invoked = InvokeXObject(xobject, resources, state, extra);
                        if (!_invoked.TryGetValue(resources, out var names))
                        {
                            _invoked[resources] = names = [];
                        }

                        names.Add(invoked.Name.Data);
                        if (ReferenceEquals(invoked, xobject))
                        {
                            KeepHash(xobject, resources);
                        }

                        output.Add(invoked);
                        break;
                    case EndInlineImage:
                        CheckInlineImage(state);
                        output.Add(op);
                        break;
                    case SetNonStrokeColorAdvanced { PatternName: { } pattern }:
                        CheckPattern(pattern, resources);
                        output.Add(op);
                        break;
                    case SetStrokeColorAdvanced { PatternName: { } pattern }:
                        CheckPattern(pattern, resources);
                        output.Add(op);
                        break;
                    case BeginMarkedContentWithProperties bdc
                        when HasReplacementText(bdc.Properties):
                        output.Add(new BeginMarkedContent(bdc.Name));
                        break;
                    case DesignateMarkedContentPointWithProperties dp
                        when HasReplacementText(dp.Properties):
                        output.Add(new DesignateMarkedContentPoint(dp.Name));
                        break;
                    default:
                        output.Add(op);
                        break;
                }
            }

            return (output, extra);
        }

        private static bool HasReplacementText(DictionaryToken? properties) =>
            properties is not null
            && (
                properties.ContainsKey(NameToken.ActualText)
                || properties.ContainsKey(NameToken.Alt)
                || properties.ContainsKey(NameToken.Create("E"))
            );

        private IEnumerable<IGraphicsStateOperation> RewriteShow(
            IGraphicsStateOperation op,
            TextGraphicsState state
        )
        {
            var letters = _lettersBySequence.GetValueOrDefault(_sequence) ?? [];
            if (!letters.Any(plan.Removed.Contains))
            {
                return [op];
            }

            var font = page.Letters[letters[0]].GetFont()
                ?? throw new PdfAnonymizationException(
                    $"A font on page {page.Number} cannot be read, so text cannot be removed safely."
                );
            if (font.IsVertical)
            {
                throw new PdfAnonymizationException(
                    $"Page {page.Number} contains vertical text, which is not supported."
                );
            }

            if (Math.Abs(state.FontSize) < 1e-9)
            {
                throw new PdfAnonymizationException(
                    $"Page {page.Number} contains text with font size 0, which is not supported."
                );
            }

            IReadOnlyList<IToken> elements = op switch
            {
                ShowText tj => [Bytes(tj.Bytes, tj.Text)],
                MoveToNextLineShowText q => [Bytes(q.Bytes, q.Text)],
                MoveToNextLineShowTextWithSpacing qq => [Bytes(qq.Bytes, qq.Text)],
                ShowTextsWithPositioning tj => tj.Array,
                _ => [],
            };

            var array = new List<IToken>();
            var current = new List<byte>();
            var pending = 0.0;
            var k = 0;

            void FlushString()
            {
                if (current.Count > 0)
                {
                    array.Add(Hex(current));
                    current.Clear();
                }
            }

            void FlushNumber()
            {
                if (Math.Abs(pending) > 1e-9)
                {
                    array.Add(new NumericToken(Math.Round(pending, 4)));
                }

                pending = 0;
            }

            foreach (var element in elements)
            {
                byte[] bytes;
                switch (element)
                {
                    case NumericToken n:
                        FlushString();
                        pending += n.Double;
                        continue;
                    case StringToken s:
                        bytes = s.GetBytes();
                        break;
                    case HexToken h:
                        bytes = h.Bytes.ToArray();
                        break;
                    default:
                        continue;
                }

                var input = new MemoryInputBytes(bytes);
                var position = 0;
                while (input.MoveNext())
                {
                    var code = font.ReadCharacterCode(input, out var length);
                    if (length <= 0 || position + length > bytes.Length || k >= letters.Count)
                    {
                        throw Mismatch();
                    }

                    var codeBytes = bytes.AsSpan(position, length);
                    position += length;
                    var letter = letters[k++];
                    if (plan.Removed.Contains(letter))
                    {
                        _done.Add(letter);
                        FlushString();
                        var wordSpacing = length == 1 && code == 32 ? state.WordSpacing : 0;
                        var w0 = font.GetBoundingBox(code).Width;
                        pending -=
                            1000 * (w0 + ((state.CharSpacing + wordSpacing) / state.FontSize));
                    }
                    else
                    {
                        FlushNumber();
                        current.AddRange(codeBytes);
                    }
                }

                if (position != bytes.Length)
                {
                    throw Mismatch();
                }
            }

            if (k != letters.Count)
            {
                throw Mismatch();
            }

            FlushString();
            FlushNumber();
            var tjOut = new ShowTextsWithPositioning(array);
            return op switch
            {
                MoveToNextLineShowText => [MoveToNextLine.Value, tjOut],
                MoveToNextLineShowTextWithSpacing qq =>
                [
                    new SetWordSpacing(qq.WordSpacing),
                    new SetCharacterSpacing(qq.CharacterSpacing),
                    MoveToNextLine.Value,
                    tjOut,
                ],
                _ => [tjOut],
            };
        }

        private PdfAnonymizationException Mismatch() =>
            new(
                $"The text encoding of a font on page {page.Number} is not supported, so text cannot be removed safely."
            );

        /// <summary>
        /// The bytes of a text operation. The content parser keeps the string as text, one
        /// character per byte (Latin-1), and so does PdfPig when it reads the glyphs.
        /// </summary>
        private static StringToken Bytes(ReadOnlyMemory<byte> bytes, string? text)
        {
            var data =
                bytes.IsEmpty && text is not null
                    ? Encoding.Latin1.GetBytes(text)
                    : bytes.ToArray();
            return new StringToken(
                Encoding.Latin1.GetString(data),
                StringToken.Encoding.Iso88591,
                data
            );
        }

        private static HexToken Hex(List<byte> bytes) =>
            new(Convert.ToHexString(bytes.ToArray()).AsSpan());

        private InvokeNamedXObject InvokeXObject(
            InvokeNamedXObject op,
            DictionaryToken resources,
            TextGraphicsState state,
            Dictionary<string, IToken> extra
        )
        {
            var xobjects = PdfObjectWriter.Resolve<DictionaryToken>(
                resources.Data.GetValueOrDefault(NameToken.Xobject.Data),
                scanner
            );
            if (
                xobjects is null
                || !xobjects.TryGet(op.Name, out var token)
                || PdfObjectWriter.Resolve(token, scanner) is not StreamToken stream
            )
            {
                return op;
            }

            var subtype = PdfObjectWriter.Resolve<NameToken>(
                stream.StreamDictionary.Data.GetValueOrDefault(NameToken.Subtype.Data),
                scanner
            );
            if (subtype?.Data == NameToken.Image.Data)
            {
                var rects = PixelRects(stream.StreamDictionary, state.Ctm);
                if (rects.Count == 0)
                {
                    return op;
                }

                var erased = PdfImageEraser.Erase(stream, rects, scanner);
                Replaced.Add(Hash(stream));
                return Rename(op, erased, extra);
            }

            if (subtype?.Data != NameToken.Form.Data)
            {
                return op;
            }

            var matrix = PdfObjectWriter.Resolve<ArrayToken>(
                stream.StreamDictionary.Data.GetValueOrDefault(NameToken.Matrix.Data),
                scanner
            );
            var formState = state.Clone();
            if (matrix is not null)
            {
                formState.Ctm = PdfMatrix
                    .FromArray(matrix.Data.OfType<NumericToken>().Select(n => n.Double).ToList())
                    .Then(state.Ctm);
            }

            var formResources = PdfObjectWriter.Resolve<DictionaryToken>(
                stream.StreamDictionary.Data.GetValueOrDefault(NameToken.Resources.Data),
                scanner
            ) ?? resources;

            var data = PdfObjectWriter.Decode(stream, scanner);
            IReadOnlyList<IGraphicsStateOperation> operations;
            try
            {
                operations = new PageContentParser(
                    ReflectionGraphicsStateOperationFactory.Instance,
                    new StackDepthGuard(256),
                    true
                ).Parse(
                    page.Number,
                    new MemoryInputBytes(data),
                    PdfObjectWriter.SilentLog.Instance
                );
            }
            catch (Exception e) when (e is not (OutOfMemoryException or PdfAnonymizationException))
            {
                throw new PdfAnonymizationException(
                    $"A form on page {page.Number} cannot be read ({e.GetType().Name}).",
                    e
                );
            }

            var before = _done.Count;
            var (ops, formExtra) = Process(operations, formResources, formState);
            var changed =
                _done.Count != before
                || formExtra.Count > 0
                || !ReferenceEquals(ops, operations)
                    && ops.Zip(operations).Any(p => !ReferenceEquals(p.First, p.Second));
            if (!changed)
            {
                return op;
            }

            using var content = new MemoryStream();
            foreach (var o in ops)
            {
                o.Write(content);
            }

            var dictionary = stream.StreamDictionary.With(
                NameToken.Resources,
                WithXObjects(formResources, formExtra, scanner, Invoked(formResources))
            );
            Replaced.Add(Hash(stream));
            return Rename(op, PdfObjectWriter.FlateStream(dictionary, content.ToArray()), extra);
        }

        private void KeepHash(InvokeNamedXObject op, DictionaryToken resources)
        {
            var xobjects = PdfObjectWriter.Resolve<DictionaryToken>(
                resources.Data.GetValueOrDefault(NameToken.Xobject.Data),
                scanner
            );
            if (
                xobjects is not null
                && xobjects.TryGet(op.Name, out var token)
                && PdfObjectWriter.Resolve(token, scanner) is StreamToken stream
            )
            {
                Kept.Add(Hash(stream));
            }
        }

        private InvokeNamedXObject Rename(
            InvokeNamedXObject op,
            StreamToken replacement,
            Dictionary<string, IToken> extra
        )
        {
            var name = $"{Prefix}X{++_renamed}_{page.Number}";
            extra[name] = replacement;
            return new InvokeNamedXObject(NameToken.Create(name));
        }

        /// <summary>The pixels of an image (drawn with the CTM) covered by the erase areas.</summary>
        private List<PixelRect> PixelRects(DictionaryToken image, PdfMatrix ctm)
        {
            var result = new List<PixelRect>();
            if (plan.EraseAreas.Count == 0)
            {
                return result;
            }

            var width = PdfObjectWriter
                .Resolve<NumericToken>(image.Data.GetValueOrDefault(NameToken.Width.Data), scanner)
                ?.Int
                ?? 0;
            var height = PdfObjectWriter
                .Resolve<NumericToken>(image.Data.GetValueOrDefault(NameToken.Height.Data), scanner)
                ?.Int
                ?? 0;
            if (width <= 0 || height <= 0 || ctm.Invert() is not { } inverse)
            {
                return result;
            }

            foreach (var area in plan.EraseAreas)
            {
                var points = UserCorners(area).Select(c => inverse.Apply(c.X, c.Y)).ToList();
                var x0 = (int)Math.Floor(points.Min(p => p.X) * width);
                var x1 = (int)Math.Ceiling(points.Max(p => p.X) * width);
                var y0 = (int)Math.Floor((1 - points.Max(p => p.Y)) * height);
                var y1 = (int)Math.Ceiling((1 - points.Min(p => p.Y)) * height);
                var rect = new PixelRect(
                    Math.Clamp(x0, 0, width),
                    Math.Clamp(y0, 0, height),
                    Math.Clamp(x1, 0, width),
                    Math.Clamp(y1, 0, height)
                );
                if (!rect.IsEmpty)
                {
                    result.Add(rect);
                }
            }

            return result;
        }

        /// <summary>
        /// A tiling pattern is a small content stream repeated as a fill; it may contain
        /// images or text, which are copied unchanged. On a page with removed text, such a
        /// pattern could keep the removed information visible under it, so it is refused.
        /// (Patterns made only of vector graphics, and shadings, carry no text or pixels.)
        /// </summary>
        private void CheckPattern(NameToken name, DictionaryToken resources)
        {
            if (plan.EraseAreas.Count == 0)
            {
                return;
            }

            var patterns = PdfObjectWriter.Resolve<DictionaryToken>(
                resources.Data.GetValueOrDefault(NameToken.Pattern.Data),
                scanner
            );
            if (
                patterns is null
                || !patterns.TryGet(name, out var token)
                || PdfObjectWriter.Resolve(token, scanner) is not StreamToken tiling
            )
            {
                // Missing, or a shading pattern (a dictionary): nothing to erase.
                return;
            }

            IReadOnlyList<IGraphicsStateOperation> operations;
            try
            {
                operations = new PageContentParser(
                    ReflectionGraphicsStateOperationFactory.Instance,
                    new StackDepthGuard(256),
                    true
                ).Parse(
                    page.Number,
                    new MemoryInputBytes(PdfObjectWriter.Decode(tiling, scanner)),
                    PdfObjectWriter.SilentLog.Instance
                );
            }
            catch (Exception e) when (e is not (OutOfMemoryException or PdfAnonymizationException))
            {
                throw new PdfAnonymizationException(
                    $"A fill pattern on page {page.Number} cannot be read ({e.GetType().Name}).",
                    e
                );
            }

            if (
                operations.Any(o =>
                    o
                        is InvokeNamedXObject
                            or EndInlineImage
                            or ShowText
                            or ShowTextsWithPositioning
                            or MoveToNextLineShowText
                            or MoveToNextLineShowTextWithSpacing
                )
            )
            {
                throw new PdfAnonymizationException(
                    $"Page {page.Number} is painted with a fill pattern that contains images or text, which cannot be erased safely."
                );
            }
        }

        /// <summary>The corners of an area in user space (where images are placed).</summary>
        private IEnumerable<(double X, double Y)> UserCorners(PdfArea area) =>
            area.Corners().Select(c => plan.DisplayToUser.Apply(c.X, c.Y));

        private void CheckInlineImage(TextGraphicsState state)
        {
            if (plan.EraseAreas.Count == 0)
            {
                return;
            }

            var corners = new[] { (0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0) }
                .Select(c => state.Ctm.Apply(c.Item1, c.Item2))
                .ToList();
            var (minX, maxX) = (corners.Min(c => c.X), corners.Max(c => c.X));
            var (minY, maxY) = (corners.Min(c => c.Y), corners.Max(c => c.Y));
            foreach (var area in plan.EraseAreas)
            {
                var a = UserCorners(area).ToList();
                if (
                    a.Max(c => c.X) >= minX
                    && a.Min(c => c.X) <= maxX
                    && a.Max(c => c.Y) >= minY
                    && a.Min(c => c.Y) <= maxY
                )
                {
                    throw new PdfAnonymizationException(
                        $"Page {page.Number} has an inline image under text that must be removed; such images are not supported."
                    );
                }
            }
        }
    }

    // ---------------------------------------------------------------------------------
    // Verification.
    // ---------------------------------------------------------------------------------

    /// <summary>
    /// The erased codes must be gone: the pages are drawn again and searched. A code that
    /// is not part of an image (drawn as vector graphics) cannot be erased, and is refused.
    /// </summary>
    private static void VerifyCodes(byte[] output, IReadOnlyList<PdfCode> codes)
    {
        if (codes.Count == 0)
        {
            return;
        }

        using var renderer = PdfPageRenderer.Open(output);
        foreach (var page in codes.Select(c => c.Page).Distinct())
        {
            var image = renderer.Render(page, PdfCodes.FindDpi / 72);
            foreach (var (x0, y0, x1, y1) in PdfCodes.FindOnImage(image))
            {
                if (codes.Any(c => c.Overlaps(page, x0, y0, x1, y1)))
                {
                    throw new PdfAnonymizationException(
                        $"A code (QR code or barcode) on page {page} could not be erased: it is not part of an image. Right-click it and choose \"Remove\" to leave it in the PDF."
                    );
                }
            }
        }
    }

    /// <summary>The SHA-256 of the (encoded) data of a stream.</summary>
    private static string Hash(StreamToken stream) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.Data.Span));

    /// <summary>
    /// No image or form that was replaced by a changed copy (an erased image, a form with
    /// removed text) may remain anywhere in the file, even if no page draws it: tools
    /// that extract all images would find it.
    /// </summary>
    private static void VerifyReplacedObjectsAreGone(byte[] output, HashSet<string> replaced)
    {
        if (replaced.Count == 0)
        {
            return;
        }

        using var document = PdfTextReader.Open(output);
        var scanner = document.Structure.TokenScanner;
        foreach (var reference in document.Structure.CrossReferenceTable.ObjectOffsets.Keys)
        {
            if (
                scanner.Get(reference)?.Data is StreamToken stream
                && replaced.Contains(Hash(stream))
            )
            {
                throw new PdfAnonymizationException(
                    "An original image that had to be erased would remain in the PDF; it is not saved."
                );
            }
        }
    }

    private static void Verify(
        byte[] output,
        PdfText source,
        IReadOnlyList<PdfReplacement> replacements,
        Dictionary<int, PagePlan> plans,
        long fontNumber
    )
    {
        using var document = PdfTextReader.Open(output);

        // 1. No original glyph remains in a removed area.
        foreach (var (pageNumber, plan) in plans)
        {
            var page = document.GetPage(pageNumber);
            foreach (var letter in page.Letters)
            {
                if (
                    InAnyArea(letter, plan.RemoveAreas)
                    && letter.FontDetails.FontDictionaryReference?.ObjectNumber != fontNumber
                )
                {
                    throw new PdfAnonymizationException(
                        $"Verification failed: text remains in a removed area on page {pageNumber}. No file was written."
                    );
                }
            }
        }

        var text = PdfTextReader.Read(document).Text;
        var normalized = Normalize(text);
        var expected = Normalize(Expected(source.Text, replacements));

        // 2. Every placeholder is there.
        foreach (var group in replacements.GroupBy(r => r.Placeholder))
        {
            var p = Normalize(group.Key);
            if (Count(normalized, p) < Count(expected, p))
            {
                throw new PdfAnonymizationException(
                    "Verification failed: a placeholder is missing in the anonymized PDF. No file was written."
                );
            }
        }

        // 3. No replaced value can be found any more, neither in the text nor in the raw
        // (decoded) objects of the file, unless it also occurs where it was kept.
        var values = replacements
            .Select(r => source.Text.Substring(r.Start, r.Length))
            .Select(Normalize)
            .Where(v => v.Length >= 2 && !expected.Contains(v, StringComparison.Ordinal))
            .Distinct()
            .ToList();
        if (values.Any(v => normalized.Contains(v, StringComparison.Ordinal)))
        {
            throw new PdfAnonymizationException(
                "Verification failed: a replaced value can still be read in the anonymized PDF. No file was written."
            );
        }

        var raw = values.Where(v => v.Length >= 4).ToList();
        if (raw.Count > 0)
        {
            foreach (var chunk in RawText(document))
            {
                var flat = Normalize(chunk);
                if (raw.Any(v => ContainsValue(flat, v)))
                {
                    throw new PdfAnonymizationException(
                        "Verification failed: a replaced value is still contained in the data of the anonymized PDF. No file was written."
                    );
                }
            }
        }
    }

    /// <summary>
    /// Whether the (normalized) data contains the value. A value without letters (an
    /// amount, a date, a number) only counts where it stands alone: content streams are
    /// full of numbers, and "0.00" is part of "10.0045" without being that amount.
    /// </summary>
    internal static bool ContainsValue(string data, string value)
    {
        if (value.Any(char.IsLetter))
        {
            return data.Contains(value, StringComparison.Ordinal);
        }

        static bool PartOfNumber(char c) => char.IsDigit(c) || c is '.' or ',' or '\'' or '-';

        for (
            var i = data.IndexOf(value, StringComparison.Ordinal);
            i >= 0;
            i = data.IndexOf(value, i + 1, StringComparison.Ordinal)
        )
        {
            var end = i + value.Length;
            if (
                (i == 0 || !PartOfNumber(data[i - 1]))
                && (end == data.Length || !PartOfNumber(data[end]))
            )
            {
                return true;
            }
        }

        return false;
    }

    private static int Count(string haystack, string needle)
    {
        if (needle.Length == 0)
        {
            return 0;
        }

        var count = 0;
        for (
            var i = haystack.IndexOf(needle, StringComparison.Ordinal);
            i >= 0;
            i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)
        )
        {
            count++;
        }

        return count;
    }

    private static string Expected(string text, IReadOnlyList<PdfReplacement> replacements)
    {
        var sb = new StringBuilder();
        var pos = 0;
        foreach (var r in replacements.OrderBy(r => r.Start))
        {
            if (r.Start < pos)
            {
                continue;
            }

            sb.Append(text, pos, r.Start - pos);
            sb.Append(r.Placeholder);
            pos = r.Start + r.Length;
        }

        sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    /// <summary>Lower case without whitespace, for comparisons that ignore layout.</summary>
    internal static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (!char.IsWhiteSpace(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// The decoded content of every stream and every string of the document, read as
    /// Latin-1 and as UTF-16 (big endian), so that plain text in any object is found.
    /// </summary>
    internal static IEnumerable<string> RawText(PdfDocument document)
    {
        var scanner = document.Structure.TokenScanner;
        foreach (var reference in document.Structure.CrossReferenceTable.ObjectOffsets.Keys)
        {
            IToken? token;
            try
            {
                token = scanner.Get(reference)?.Data;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                continue;
            }

            foreach (var s in RawText(token, scanner))
            {
                yield return s;
            }
        }
    }

    private static IEnumerable<string> RawText(IToken? token, IPdfTokenScanner scanner)
    {
        switch (token)
        {
            case StreamToken stream:
                foreach (var s in RawText(stream.StreamDictionary, scanner))
                {
                    yield return s;
                }

                byte[]? data;
                try
                {
                    data = PdfObjectWriter
                        .Decode(
                            stream,
                            scanner,
                            new HashSet<string> { "DCTDecode", "DCT", "JPXDecode", "JBIG2Decode" }
                        )
                        .ToArray();
                }
                catch (PdfAnonymizationException)
                {
                    data = stream.Data.ToArray();
                }

                foreach (var s in Decodings(data))
                {
                    yield return s;
                }

                break;
            case DictionaryToken dictionary:
                foreach (var value in dictionary.Data.Values)
                {
                    foreach (var s in RawText(value, scanner))
                    {
                        yield return s;
                    }
                }

                break;
            case ArrayToken array:
                foreach (var value in array.Data)
                {
                    foreach (var s in RawText(value, scanner))
                    {
                        yield return s;
                    }
                }

                break;
            case StringToken s:
                yield return s.Data;
                foreach (var d in Decodings(s.GetBytes()))
                {
                    yield return d;
                }

                break;
            case HexToken h:
                foreach (var d in Decodings(h.Bytes.ToArray()))
                {
                    yield return d;
                }

                break;
            case NameToken n:
                yield return n.Data;
                break;
        }
    }

    private static IEnumerable<string> Decodings(byte[] data)
    {
        yield return Encoding.Latin1.GetString(data);
        yield return Encoding.UTF8.GetString(data);
        yield return Encoding.BigEndianUnicode.GetString(data);
        if (data.Length > 1)
        {
            yield return Encoding.BigEndianUnicode.GetString(data, 1, data.Length - 1);
        }
    }
}
