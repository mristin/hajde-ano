using System.IO.Compression;
using System.Text;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Logging;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Writer;

namespace HajdeAno.Core.Documents.Pdf;

/// <summary>
/// Write a new PDF from objects of a source PDF. Only objects that are explicitly added,
/// and the objects they refer to, are written: a whitelist. Keys that may carry private
/// information or lead back to parts of the source that must not be copied (the page tree,
/// annotations, actions, metadata, the structure tree) are dropped on the way.
/// </summary>
internal sealed class PdfObjectWriter(IPdfTokenScanner source)
{
    /// <summary>Keys that are never copied, at any depth.</summary>
    private static readonly HashSet<string> DroppedKeys =
    [
        "Parent",
        "P",
        "Annots",
        "AA",
        "A",
        "OpenAction",
        "Metadata",
        "StructParent",
        "StructParents",
        "PieceInfo",
        "LastModified",
        "ActualText",
        "Alt",
        "E",
        "Thumb",
        "B",
        "ID",
        "OPI",
    ];

    /// <summary>Object types that are never copied (replaced by null if referenced).</summary>
    private static readonly HashSet<string> DroppedTypes =
    [
        "Page",
        "Pages",
        "Catalog",
        "Annot",
        "Action",
        "Outlines",
        "Filespec",
        "EmbeddedFile",
        "Metadata",
        "StructTreeRoot",
        "StructElem",
        "Sig",
    ];

    private readonly Dictionary<IndirectReference, int> _copied = [];
    private readonly List<IToken?> _objects = [];
    private readonly Queue<(int Number, IndirectReference Source)> _pending = new();

    /// <summary>
    /// References to objects of the output (as opposed to references into the source),
    /// recognized by identity: they must never be resolved in the source.
    /// </summary>
    private readonly HashSet<IndirectReferenceToken> _outputReferences = new(
        ReferenceEqualityComparer.Instance
    );

    /// <summary>Reserve the number of an object whose content is set later.</summary>
    public IndirectReferenceToken Reserve()
    {
        _objects.Add(null);
        var reference = new IndirectReferenceToken(new IndirectReference(_objects.Count, 0));
        _outputReferences.Add(reference);
        return reference;
    }

    /// <summary>Set the content of a reserved object; source references in it are copied.</summary>
    public void Set(IndirectReferenceToken reserved, IToken token) =>
        _objects[(int)reserved.Data.ObjectNumber - 1] = CopyTop(token);

    /// <summary>
    /// Set the content of a reserved object as it is: it must refer only to objects of the
    /// output.
    /// </summary>
    public void SetRaw(IndirectReferenceToken reserved, IToken token) =>
        _objects[(int)reserved.Data.ObjectNumber - 1] = token;

    /// <summary>Add a new object; source references in it are copied.</summary>
    public IndirectReferenceToken Add(IToken token)
    {
        var reference = Reserve();
        Set(reference, token);
        return reference;
    }

    /// <summary>Copy a token of the source (references are followed and copied, too).</summary>
    public IToken Copy(IToken token)
    {
        switch (token)
        {
            case IndirectReferenceToken r when _outputReferences.Contains(r):
                return r;
            case IndirectReferenceToken r:
                return CopyReference(r.Data);
            case StreamToken s:
                // A stream must be an indirect object.
                return Add(s);
            case DictionaryToken d:
            {
                var data = new Dictionary<NameToken, IToken>();
                foreach (var (key, value) in d.Data)
                {
                    if (!DroppedKeys.Contains(key))
                    {
                        data[NameToken.Create(key)] = Copy(value);
                    }
                }

                return new DictionaryToken(data);
            }
            case ArrayToken a:
                return new ArrayToken(a.Data.Select(Copy).ToList());
            default:
                return token;
        }
    }

    private IToken CopyTop(IToken token)
    {
        if (token is not StreamToken s)
        {
            return Copy(token);
        }

        var dictionary = (DictionaryToken)Copy(s.StreamDictionary);
        dictionary = dictionary
            .Without(NameToken.Length.Data)
            .Without("DL")
            .Without("F")
            .Without("FFilter")
            .Without("FDecodeParms")
            .With(NameToken.Length, new NumericToken(s.Data.Length));
        return new StreamToken(dictionary, s.Data);
    }

    private IToken CopyReference(IndirectReference reference)
    {
        if (_copied.TryGetValue(reference, out var number))
        {
            return Output(number);
        }

        IToken? target;
        try
        {
            target = source.Get(reference)?.Data;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            target = null;
        }

        var dictionary = target switch
        {
            DictionaryToken d => d,
            StreamToken s => s.StreamDictionary,
            _ => null,
        };
        if (
            target is null
            || (
                dictionary is not null
                && dictionary.TryGet(NameToken.Type, out var type)
                && type is NameToken typeName
                && DroppedTypes.Contains(typeName.Data)
            )
        )
        {
            return NullToken.Instance;
        }

        var reserved = Reserve();
        _copied[reference] = (int)reserved.Data.ObjectNumber;
        _pending.Enqueue(((int)reserved.Data.ObjectNumber, reference));
        return reserved;
    }

    private IndirectReferenceToken Output(int number)
    {
        var reference = new IndirectReferenceToken(new IndirectReference(number, 0));
        _outputReferences.Add(reference);
        return reference;
    }

    /// <summary>Write the document with the given catalog object.</summary>
    public byte[] Write(IndirectReferenceToken catalog)
    {
        // Copy referenced objects breadth-first (no deep recursion on long chains).
        while (_pending.TryDequeue(out var item))
        {
            IToken token;
            try
            {
                token = source.Get(item.Source)?.Data ?? NullToken.Instance;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                token = NullToken.Instance;
            }

            _objects[item.Number - 1] = CopyTop(token);
        }

        using var output = new MemoryStream();
        output.Write(Header);
        var offsets = new Dictionary<IndirectReference, long>();
        var writer = TokenWriter.Instance;
        for (var i = 0; i < _objects.Count; i++)
        {
            var token = _objects[i] ?? NullToken.Instance;
            using var body = new MemoryStream();
            writer.WriteToken(token, body);
            offsets[new IndirectReference(i + 1, 0)] = output.Position;
            writer.WriteObject(i + 1, 0, body.ToArray(), output);
        }

        writer.WriteCrossReferenceTable(offsets, catalog.Data, output, null, null);
        return output.ToArray();
    }

    private static readonly byte[] Header = Encoding.Latin1.GetBytes(
        "%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n"
    );

    /// <summary>A stream compressed with Flate.</summary>
    public static StreamToken FlateStream(DictionaryToken dictionary, ReadOnlySpan<byte> data)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        var bytes = compressed.ToArray();
        var d = dictionary
            .Without(NameToken.Filter.Data)
            .Without(NameToken.DecodeParms.Data)
            .Without(NameToken.Length.Data)
            .With(NameToken.Filter, NameToken.FlateDecode)
            .With(NameToken.Length, new NumericToken(bytes.Length));
        return new StreamToken(d, bytes);
    }

    /// <summary>The names of the filters of a stream.</summary>
    public static List<NameToken> FilterNames(DictionaryToken dictionary, IPdfTokenScanner scanner)
    {
        if (!dictionary.TryGet(NameToken.Filter, out var filter))
        {
            return [];
        }

        filter = Resolve(filter, scanner);
        return filter switch
        {
            NameToken n => [n],
            ArrayToken a => a.Data.Select(t => Resolve(t, scanner)).OfType<NameToken>().ToList(),
            _ => [],
        };
    }

    /// <summary>
    /// Decode a stream, applying its filters up to (not including) the first filter
    /// that is in <paramref name="stopAt"/>.
    /// </summary>
    /// <exception cref="PdfAnonymizationException">A filter is not supported.</exception>
    public static Memory<byte> Decode(
        StreamToken stream,
        IPdfTokenScanner scanner,
        ISet<string>? stopAt = null
    )
    {
        var names = FilterNames(stream.StreamDictionary, scanner);
        var data = stream.Data;
        var filters = DefaultFilterProvider.Instance.GetNamedFilters(names);
        for (var i = 0; i < filters.Count; i++)
        {
            if (stopAt is not null && stopAt.Contains(names[i].Data))
            {
                break;
            }

            if (!filters[i].IsSupported)
            {
                throw new PdfAnonymizationException(
                    $"The PDF uses a compression that is not supported ({names[i].Data})."
                );
            }

            try
            {
                data = filters[i]
                    .Decode(data, stream.StreamDictionary, DefaultFilterProvider.Instance, i);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or PdfAnonymizationException))
            {
                throw new PdfAnonymizationException(
                    $"A stream of the PDF cannot be decoded ({names[i].Data}).",
                    e
                );
            }
        }

        return data;
    }

    public static IToken Resolve(IToken token, IPdfTokenScanner scanner)
    {
        if (token is not IndirectReferenceToken r)
        {
            return token;
        }

        try
        {
            return scanner.Get(r.Data)?.Data ?? NullToken.Instance;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return NullToken.Instance;
        }
    }

    public static T? Resolve<T>(IToken? token, IPdfTokenScanner scanner)
        where T : class, IToken =>
        token is null ? null
        : DirectObjectFinder.TryGet(token, scanner, out T? result) ? result
        : null;

    /// <summary>A log that discards everything (messages may quote private content).</summary>
    public sealed class SilentLog : ILog
    {
        public static readonly SilentLog Instance = new();

        public void Debug(string message) { }

        public void Debug(string message, Exception ex) { }

        public void Warn(string message) { }

        public void Error(string message) { }

        public void Error(string message, Exception ex) { }
    }
}
