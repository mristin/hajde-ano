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

    /// <summary>Anonymize with the replaced detections of a review.</summary>
    public static PdfAnonymizationResult Anonymize(
        ReadOnlyMemory<byte> pdf,
        IEnumerable<Detection> detections
    ) =>
        Anonymize(
            pdf,
            detections
                .Where(d => d.IsReplaced && d.Placeholder is not null)
                .Select(d => new PdfReplacement(d.Start, d.Length, d.Placeholder!))
                .ToList()
        );

    /// <exception cref="PdfAnonymizationException">The PDF cannot be anonymized safely.</exception>
    /// <exception cref="InvalidDataException">The data is not a readable PDF.</exception>
    public static PdfAnonymizationResult Anonymize(
        ReadOnlyMemory<byte> pdf,
        IReadOnlyList<PdfReplacement> replacements
    )
    {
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

        var plans = Plan(document, text, replacements);
        var output = Write(document, plans, out var fontNumber);
        Verify(output, text, replacements, plans, fontNumber);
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
    /// <param name="Room">
    /// Width the placeholder may take, from the start of the value up to the next text
    /// that stays on the line (or the next placeholder), less a word gap; infinite if
    /// nothing follows on the line.
    /// </param>
    private sealed record PlaceholderPlan(
        string Text,
        double X,
        double Y,
        double Angle,
        double Size,
        double Width,
        double Room = double.PositiveInfinity
    );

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
        IReadOnlyList<PdfReplacement> replacements
    )
    {
        var plans = new Dictionary<int, PagePlan>();
        var pages = new Dictionary<int, Page>();
        Page GetPage(int n) => pages.TryGetValue(n, out var p) ? p : pages[n] = document.GetPage(n);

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

                if (first)
                {
                    var (px, py) = frame.ToPage(x0, y);
                    plan.Placeholders.Add(
                        new PlaceholderPlan(r.Placeholder, px, py, angle, size, x1 - x0)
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

            MeasureRoom(page, plan);
        }

        return plans;
    }

    /// <summary>
    /// How much room each placeholder has: a placeholder is often longer than the value
    /// ("Mia" becomes "[PERSON_2_FIRST]"); it may extend over the space after the value,
    /// but must not overlap text that stays, nor the next placeholder, or text extraction
    /// would mix their letters.
    /// </summary>
    private static void MeasureRoom(Page page, PagePlan plan)
    {
        for (var k = 0; k < plan.Placeholders.Count; k++)
        {
            var ph = plan.Placeholders[k];
            var frame = new PdfArea(page.Number, ph.Angle, 0, 0, 0, 0);
            var (x0, y) = frame.ToFrame(ph.X, ph.Y);
            var next = double.PositiveInfinity;

            bool OnLine(double fy) => Math.Abs(fy - y) < 0.5 * ph.Size;
            bool SameDirection(double angle) =>
                Math.Abs(Math.IEEERemainder(angle - ph.Angle, 2 * Math.PI)) < 10 * Math.PI / 180;

            for (var i = 0; i < page.Letters.Count; i++)
            {
                var l = page.Letters[i];
                if (plan.Removed.Contains(i) || !SameDirection(PdfTextReader.AngleOf(l)))
                {
                    continue;
                }

                var (lx, ly) = frame.ToFrame(l.StartBaseLine.X, l.StartBaseLine.Y);
                if (OnLine(ly) && lx > x0 + (0.5 * ph.Width))
                {
                    next = Math.Min(next, lx);
                }
            }

            foreach (var other in plan.Placeholders)
            {
                if (ReferenceEquals(other, ph) || !SameDirection(other.Angle))
                {
                    continue;
                }

                var (ox, oy) = frame.ToFrame(other.X, other.Y);
                if (OnLine(oy) && ox > x0)
                {
                    next = Math.Min(next, ox);
                }
            }

            // Keep a gap that every reader sees as a space between words.
            var room = next - x0 - (0.3 * ph.Size);
            plan.Placeholders[k] = ph with { Room = Math.Max(ph.Width, room) };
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
        );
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
        out long fontNumber
    )
    {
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
            kids.Add(WritePage(document, page, plan, writer, pagesRef, font));
        }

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
        IndirectReferenceToken font
    )
    {
        var scanner = document.Structure.TokenScanner;
        var resources = InheritedResources(page.Dictionary, scanner)
            ?? new DictionaryToken(new Dictionary<NameToken, IToken>());

        var rewriter = new ContentRewriter(page, plan, scanner);
        var (ops, extra) = rewriter.Process(page.Operations, resources, new TextGraphicsState());
        rewriter.CheckAllRemoved();

        using var content = new MemoryStream();
        content.Write("q\n"u8);
        foreach (var op in ops)
        {
            op.Write(content);
        }

        content.Write("\nQ\n"u8);

        resources = WithXObjects(resources, extra, scanner);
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

    private static DictionaryToken WithXObjects(
        DictionaryToken resources,
        Dictionary<string, IToken> extra,
        IPdfTokenScanner scanner
    )
    {
        if (extra.Count == 0)
        {
            return resources;
        }

        var xobjects = PdfObjectWriter.Resolve<DictionaryToken>(
            resources.Data.GetValueOrDefault(NameToken.Xobject.Data),
            scanner
        ) ?? new DictionaryToken(new Dictionary<NameToken, IToken>());
        foreach (var (name, token) in extra)
        {
            xobjects = xobjects.With(name, token);
        }

        return resources.With(NameToken.Xobject, xobjects);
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
        // Placeholders are ASCII; anything else is replaced, never written raw.
        var ascii = new string(
            ph.Text.Select(c => c is >= ' ' and < (char)127 ? c : '?').ToArray()
        );
        // Fit the placeholder: it may use the room after the value (see MeasureRoom). If it
        // is narrower than the value, stretch it a little and spread its letters a little,
        // but never so much that a reader would see gaps between its letters. If it is
        // wider than the room, compress it, and if that is not enough, make it smaller: an
        // overlap with the next word would garble the text for every reader.
        const double MinScale = 60;
        var size = ph.Size;
        var natural = HelveticaWidth(ascii) / 1000 * size;
        double scale;
        if (natural <= 0 || ph.Width <= 0)
        {
            scale = 100;
        }
        else if (natural <= ph.Width)
        {
            scale = Math.Min(ph.Width / natural * 100, 120);
        }
        else if (natural <= ph.Room)
        {
            scale = 100;
        }
        else if (natural * MinScale / 100 <= ph.Room)
        {
            scale = ph.Room / natural * 100;
        }
        else
        {
            scale = MinScale;
            size = ph.Size * ph.Room / (natural * MinScale / 100);
            natural = HelveticaWidth(ascii) / 1000 * size;
        }

        var spacing =
            ascii.Length == 0 || natural * scale / 100 >= ph.Width
                ? 0
                : Math.Clamp((ph.Width - (natural * scale / 100)) / ascii.Length, 0, 0.08 * size);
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
            $"q BT /{fontName} {N(size)} Tf {N(scale)} Tz 0 Tr {N(spacing * 100 / scale)} Tc 0 Tw 0 Ts 0 g {N(tm.A)} {N(tm.B)} {N(tm.C)} {N(tm.D)} {N(tm.E)} {N(tm.F)} Tm ({escaped}) Tj ET Q\n"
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
                        output.Add(InvokeXObject(xobject, resources, state, extra));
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
                WithXObjects(formResources, formExtra, scanner)
            );
            return Rename(op, PdfObjectWriter.FlateStream(dictionary, content.ToArray()), extra);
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
                if (raw.Any(v => flat.Contains(v, StringComparison.Ordinal)))
                {
                    throw new PdfAnonymizationException(
                        "Verification failed: a replaced value is still contained in the data of the anonymized PDF. No file was written."
                    );
                }
            }
        }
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
