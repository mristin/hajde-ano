using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HajdeAno.Core.Storage;

/// <summary>The format of a document of a case.</summary>
public enum DocumentKind
{
    /// <summary>Plain text (pasted, or a text or Markdown file).</summary>
    Text,

    /// <summary>A PDF; its bytes are stored next to the case file.</summary>
    Pdf,
}

/// <summary>A document of a case (see DESIGN.md, "Document Collections").</summary>
public sealed class CaseDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Name shown to the user (e.g. the file name). Never used for exports.</summary>
    public string Name { get; set; } = "";

    public DocumentKind Kind { get; set; }

    /// <summary>The text of a text document; null for a PDF (its text is read from it).</summary>
    public string? Text { get; set; }
}

/// <summary>A case (header plus dictionary), stored as a JSON file in the session folder.</summary>
public sealed class CaseFile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "";

    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset Modified { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Incremented on every save.</summary>
    public long Revision { get; set; }

    /// <summary>Number of documents anonymized within this case (no content is stored).</summary>
    public int DocumentCount { get; set; }

    /// <summary>
    /// The single input text of earlier versions. Read for compatibility only: it is
    /// turned into a text document when the case is loaded.
    /// </summary>
    public string? Draft { get; set; }

    /// <summary>The documents of the case, in the order the user added them.</summary>
    public List<CaseDocument> Documents { get; set; } = [];

    public CaseDictionary Dictionary { get; set; } = new();

    /// <summary>
    /// The review in progress (saved automatically), so that it survives closing the
    /// program; null if there is none. Holds the same kind of data as the dictionary.
    /// </summary>
    public SavedReview? Review { get; set; }
}

/// <summary>A review in progress: the detections and decisions of each document.</summary>
public sealed class SavedReview
{
    /// <summary>The dictionary of the review (the case dictionary plus what it found).</summary>
    public CaseDictionary Dictionary { get; set; } = new();

    /// <summary>Ids of the entities that were in the case dictionary before the review.</summary>
    public List<string> Preexisting { get; set; } = [];

    /// <summary>Whether the review was exported at least once (counted in the case).</summary>
    public bool Exported { get; set; }

    /// <summary>Whether there are decisions that were not exported yet.</summary>
    public bool HasUnexportedDecisions { get; set; }

    public List<SavedReviewDocument> Documents { get; set; } = [];
}

/// <summary>The detections of one document of a review.</summary>
public sealed class SavedReviewDocument
{
    public string DocumentId { get; set; } = "";

    /// <summary>
    /// SHA-256 of the text the detections refer to: if the document changed since, the
    /// review no longer fits it and is not restored.
    /// </summary>
    public string TextHash { get; set; } = "";

    public List<SavedDetection> Detections { get; set; } = [];

    /// <summary>The codes (QR codes, barcodes) of a PDF that are erased.</summary>
    public List<HajdeAno.Core.Documents.PdfCode> Codes { get; set; } = [];

    /// <summary>Warnings of the detection (without private content).</summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>The hash of a text as stored in <see cref="TextHash"/>.</summary>
    public static string HashOf(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>A stored <see cref="Detection"/>.</summary>
public sealed class SavedDetection
{
    public int Start { get; set; }

    public string Text { get; set; } = "";

    public Category Category { get; set; }

    public DetectionSource Source { get; set; }

    public bool NeedsReview { get; set; }

    public string? Note { get; set; }

    public string? Placeholder { get; set; }

    public string? EntityId { get; set; }

    public ReviewStatus Status { get; set; }

    public static SavedDetection From(Detection d) =>
        new()
        {
            Start = d.Start,
            Text = d.Text,
            Category = d.Category,
            Source = d.Source,
            NeedsReview = d.NeedsReview,
            Note = d.Note,
            Placeholder = d.Placeholder,
            EntityId = d.EntityId,
            Status = d.Status,
        };

    public Detection ToDetection() =>
        new(Start, Text, Category, Source)
        {
            NeedsReview = NeedsReview,
            Note = Note,
            Placeholder = Placeholder,
            EntityId = EntityId,
            Status = Status,
        };
}

/// <summary>The folder is not a Hajde Ano session or the session file is damaged.</summary>
public sealed class SessionException(string message, Exception? inner = null)
    : IOException(message, inner);

/// <summary>Result of loading all cases.</summary>
/// <param name="Cases">The readable cases, most recently modified first.</param>
/// <param name="Unreadable">Case files that could not be read (damaged).</param>
public sealed record LoadedCases(List<CaseFile> Cases, int Unreadable);

/// <summary>
/// A folder chosen by the user in which the cases are stored, optionally encrypted with a
/// password.
/// </summary>
/// <remarks>
/// <para>Layout of the session folder:</para>
/// <list type="bullet">
/// <item><c>hajde-ano-session.json</c>: marks the folder as a session. For an encrypted
/// session it also holds the salt, the iteration count and an encrypted password check
/// (no private data).</item>
/// <item><c>cases/&lt;id&gt;.json</c>: one plain JSON file per case (unencrypted session), or
/// <c>cases/&lt;id&gt;.case</c>: one AES-256-GCM encrypted file per case (encrypted
/// session). The id is random and reveals nothing.</item>
/// <item><c>cases/&lt;id&gt;/&lt;document id&gt;.pdf</c> (or <c>.pdf.enc</c>, encrypted
/// like the case file): the original PDFs of the case.</item>
/// </list>
/// <para>Writes go to a temporary file which is then renamed, so a crash never leaves a
/// half-written file. In an encrypted session, only ciphertext is ever written.</para>
/// </remarks>
public sealed class Session : IDisposable
{
    public const string MarkerFileName = "hajde-ano-session.json";
    private const string CasesDirName = "cases";
    private const string PlainExtension = ".json";
    private const string EncryptedExtension = ".case";
    private const string PlainDataExtension = ".pdf";
    private const string EncryptedDataExtension = ".pdf.enc";
    private const string Kdf = "PBKDF2-HMAC-SHA256";
    private const int CurrentVersion = 1;
    private const int MinPasswordLength = 8;
    private static readonly byte[] Verifier = "hajde-ano session verifier v1"u8.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
    };

    /// <summary>Key of the case files; null for an unencrypted session.</summary>
    private byte[]? _casesKey;
    private bool _disposed;

    private Session(string directory, byte[]? casesKey)
    {
        Directory = Path.GetFullPath(directory);
        _casesKey = casesKey;
    }

    /// <summary>Folder of the session.</summary>
    public string Directory { get; }

    /// <summary>Name shown to the user: the name of the folder.</summary>
    public string Name => NameOf(Directory);

    /// <summary>Whether the cases are encrypted with a password.</summary>
    public bool IsEncrypted => _casesKey is not null;

    private string CasesDir => Path.Combine(Directory, CasesDirName);

    private string CaseExtension => IsEncrypted ? EncryptedExtension : PlainExtension;

    private sealed class Marker
    {
        public int Version { get; set; } = CurrentVersion;

        /// <summary>Present only for encrypted sessions.</summary>
        public EncryptionHeader? Encryption { get; set; }
    }

    private sealed class EncryptionHeader
    {
        public string Kdf { get; set; } = Session.Kdf;

        public int Iterations { get; set; }

        public string Salt { get; set; } = "";

        public string Check { get; set; } = "";
    }

    /// <summary>Name of the session in <paramref name="directory"/> (its folder name).</summary>
    public static string NameOf(string directory)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    /// <summary>Whether <paramref name="directory"/> holds a session.</summary>
    public static bool IsSession(string directory) =>
        File.Exists(Path.Combine(directory, MarkerFileName));

    /// <summary>
    /// Whether the session in <paramref name="directory"/> is encrypted, i.e. needs a
    /// password to open. Throws <see cref="SessionException"/> if it is not a valid session.
    /// </summary>
    public static bool IsEncryptedSession(string directory) =>
        ReadMarker(directory).Encryption is not null;

    /// <summary>
    /// Create a new session in <paramref name="directory"/>, which must not exist yet or be
    /// empty (so that the cases do not get mixed with other files). If a
    /// <paramref name="password"/> is given, the cases are encrypted with a key derived
    /// from it.
    /// </summary>
    public static Session Create(
        string directory,
        string? password = null,
        int iterations = Crypto.DefaultIterations
    )
    {
        if (IsSession(directory))
        {
            throw new InvalidOperationException("The folder already holds a session");
        }

        if (
            System.IO.Directory.Exists(directory)
            && System.IO.Directory.EnumerateFileSystemEntries(directory).Any()
        )
        {
            throw new SessionException(
                "The folder is not empty. Choose an empty folder for a new session"
            );
        }

        if (password is not null && password.Length < MinPasswordLength)
        {
            throw new ArgumentException(
                $"The password must have at least {MinPasswordLength} characters"
            );
        }

        var marker = new Marker();
        byte[]? casesKey = null;
        if (password is not null)
        {
            var salt = Crypto.RandomBytes(Crypto.SaltSize);
            var key = Crypto.DeriveKey(password, salt, iterations);
            try
            {
                marker.Encryption = new EncryptionHeader
                {
                    Iterations = iterations,
                    Salt = Convert.ToBase64String(salt),
                    Check = Convert.ToBase64String(Crypto.Encrypt(CheckKey(key), Verifier)),
                };
                casesKey = Crypto.DeriveSubKey(key, "hajde-ano session cases");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        var session = new Session(directory, casesKey);
        CreatePrivateDirectory(session.Directory);
        CreatePrivateDirectory(session.CasesDir);
        AtomicWrite(
            Path.Combine(session.Directory, MarkerFileName),
            JsonSerializer.SerializeToUtf8Bytes(marker, JsonOptions)
        );
        return session;
    }

    /// <summary>
    /// Open an existing session. Throws <see cref="SessionException"/> if the folder is not
    /// a session, is damaged or was created by a newer version, and
    /// <see cref="UnauthorizedAccessException"/> if the session is encrypted and the
    /// password is missing or wrong.
    /// </summary>
    public static Session Open(string directory, string? password = null)
    {
        var marker = ReadMarker(directory);
        byte[]? casesKey = null;
        if (marker.Encryption is { } enc)
        {
            if (password is null)
            {
                throw new UnauthorizedAccessException("The session is encrypted");
            }

            byte[] salt,
                check;
            try
            {
                salt = Convert.FromBase64String(enc.Salt);
                check = Convert.FromBase64String(enc.Check);
            }
            catch (FormatException e)
            {
                throw new SessionException("The session file is damaged", e);
            }

            if (salt.Length != Crypto.SaltSize || check.Length > 1024)
            {
                throw new SessionException("The session file is damaged");
            }

            var key = Crypto.DeriveKey(password, salt, enc.Iterations);
            try
            {
                byte[] verifier;
                try
                {
                    verifier = Crypto.Decrypt(CheckKey(key), check);
                }
                catch (CryptographicException)
                {
                    throw new UnauthorizedAccessException("Wrong password");
                }

                if (!verifier.AsSpan().SequenceEqual(Verifier))
                {
                    throw new UnauthorizedAccessException("Wrong password");
                }

                casesKey = Crypto.DeriveSubKey(key, "hajde-ano session cases");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        else if (password is not null)
        {
            throw new SessionException("The session is not encrypted");
        }

        var session = new Session(directory, casesKey);
        CreatePrivateDirectory(session.CasesDir);
        session.CleanUp();
        return session;
    }

    private static byte[] CheckKey(byte[] key) =>
        Crypto.DeriveSubKey(key, "hajde-ano session check");

    private static Marker ReadMarker(string directory)
    {
        var path = Path.Combine(directory, MarkerFileName);
        if (!File.Exists(path))
        {
            throw new SessionException("The folder is not a Hajde Ano session");
        }

        if (new FileInfo(path).Length > 64 * 1024)
        {
            throw new SessionException("The session file is damaged");
        }

        Marker marker;
        try
        {
            marker = JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(path), JsonOptions)
                ?? throw new SessionException("The session file is empty");
        }
        catch (JsonException e)
        {
            throw new SessionException("The session file is damaged", e);
        }

        if (marker.Version is < 1 or > CurrentVersion)
        {
            throw new SessionException("The session was created by a newer or unknown version");
        }

        if (marker.Encryption is { } enc)
        {
            if (enc.Kdf != Kdf)
            {
                throw new SessionException("Unknown key derivation function");
            }

            // Bounded, so that a damaged or manipulated file cannot make opening hang.
            if (enc.Iterations is < Crypto.MinIterations or > Crypto.MaxIterations)
            {
                throw new SessionException("Invalid iteration count");
            }
        }

        return marker;
    }

    private static void CheckId(string id)
    {
        if (id.Length == 0 || id.Length > 64 || !id.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("Invalid case id", nameof(id));
        }
    }

    private string CasePath(string id)
    {
        CheckId(id);
        return Path.Combine(CasesDir, id + CaseExtension);
    }

    private byte[] CasesKey =>
        _disposed ? throw new ObjectDisposedException(nameof(Session)) : _casesKey!;

    /// <summary>Whether the case is part of the session.</summary>
    public bool Contains(string id) => File.Exists(CasePath(id));

    /// <summary>Save the case (atomically; encrypted in an encrypted session).</summary>
    public void Save(CaseFile caseFile)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CheckId(caseFile.Id);
        caseFile.Modified = DateTimeOffset.UtcNow;
        caseFile.Revision++;
        var json = JsonSerializer.SerializeToUtf8Bytes(caseFile, JsonOptions);
        if (!IsEncrypted)
        {
            AtomicWrite(CasePath(caseFile.Id), json);
            return;
        }

        try
        {
            AtomicWrite(
                CasePath(caseFile.Id),
                Crypto.Encrypt(CasesKey, json, Encoding.ASCII.GetBytes(caseFile.Id))
            );
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    /// <summary>
    /// Load a case. Throws <see cref="FileNotFoundException"/> if it does not exist and
    /// <see cref="InvalidDataException"/> if the file is damaged or was tampered with.
    /// </summary>
    public CaseFile Load(string id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var path = CasePath(id);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The case does not exist");
        }

        var data = File.ReadAllBytes(path);
        if (IsEncrypted)
        {
            try
            {
                // The id is authenticated, so that case files cannot be swapped.
                data = Crypto.Decrypt(CasesKey, data, Encoding.ASCII.GetBytes(id));
            }
            catch (CryptographicException e)
            {
                throw new InvalidDataException("The case file is damaged", e);
            }
        }

        CaseFile? caseFile;
        try
        {
            caseFile = JsonSerializer.Deserialize<CaseFile>(data, JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Invalid case file", e);
        }
        finally
        {
            if (IsEncrypted)
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }

        if (caseFile is null || caseFile.Id != id)
        {
            throw new InvalidDataException("Invalid case file");
        }

        // Earlier versions had a single input text.
        if (caseFile.Draft is not null)
        {
            if (caseFile.Documents.Count == 0)
            {
                caseFile.Documents.Add(
                    new CaseDocument
                    {
                        Name = "Text",
                        Kind = DocumentKind.Text,
                        Text = caseFile.Draft,
                    }
                );
            }

            caseFile.Draft = null;
        }

        foreach (var document in caseFile.Documents)
        {
            CheckId(document.Id);
        }

        return caseFile;
    }

    /// <summary>Load all cases. Unreadable files are skipped and counted.</summary>
    public LoadedCases LoadAll()
    {
        var cases = new List<CaseFile>();
        var unreadable = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(CasesDir, "*" + CaseExtension))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            try
            {
                cases.Add(Load(id));
            }
            catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException)
            {
                unreadable++;
            }
        }

        cases.Sort((a, b) => b.Modified.CompareTo(a.Modified));
        return new LoadedCases(cases, unreadable);
    }

    /// <summary>Delete a case and the files of its documents.</summary>
    public void Delete(string id)
    {
        File.Delete(CasePath(id));
        var data = DataDir(id);
        if (System.IO.Directory.Exists(data))
        {
            System.IO.Directory.Delete(data, recursive: true);
        }
    }

    private string DataDir(string caseId)
    {
        CheckId(caseId);
        return Path.Combine(CasesDir, caseId);
    }

    private string DataPath(string caseId, string documentId)
    {
        CheckId(documentId);
        return Path.Combine(
            DataDir(caseId),
            documentId + (IsEncrypted ? EncryptedDataExtension : PlainDataExtension)
        );
    }

    private static byte[] DataAssociatedData(string caseId, string documentId) =>
        Encoding.ASCII.GetBytes(caseId + "/" + documentId);

    /// <summary>
    /// Store the original file of a document of a case (atomically; encrypted in an
    /// encrypted session).
    /// </summary>
    public void SaveDocumentData(string caseId, string documentId, byte[] data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var path = DataPath(caseId, documentId);
        CreatePrivateDirectory(DataDir(caseId));
        AtomicWrite(
            path,
            IsEncrypted
                ? Crypto.Encrypt(CasesKey, data, DataAssociatedData(caseId, documentId))
                : data
        );
    }

    /// <summary>
    /// Load the original file of a document. Throws <see cref="FileNotFoundException"/> if
    /// it does not exist and <see cref="InvalidDataException"/> if it is damaged.
    /// </summary>
    public byte[] LoadDocumentData(string caseId, string documentId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var path = DataPath(caseId, documentId);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("The file of the document is missing");
        }

        var data = File.ReadAllBytes(path);
        if (!IsEncrypted)
        {
            return data;
        }

        try
        {
            return Crypto.Decrypt(CasesKey, data, DataAssociatedData(caseId, documentId));
        }
        catch (CryptographicException e)
        {
            throw new InvalidDataException("The file of the document is damaged", e);
        }
    }

    /// <summary>Delete the original file of a document (if there is one).</summary>
    public void DeleteDocumentData(string caseId, string documentId)
    {
        var path = DataPath(caseId, documentId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>Remove temporary files of interrupted writes.</summary>
    private void CleanUp()
    {
        foreach (
            var path in System
                .IO.Directory.EnumerateFiles(
                    CasesDir,
                    "*" + AtomicFile.TemporarySuffix,
                    SearchOption.AllDirectories
                )
                .Concat(
                    System.IO.Directory.EnumerateFiles(Directory, "*" + AtomicFile.TemporarySuffix)
                )
        )
        {
            File.Delete(path);
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(path);
        }
        else
        {
            System.IO.Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
    }

    /// <summary>
    /// Write atomically (see <see cref="AtomicFile"/>), readable by the user only (on Linux
    /// and macOS).
    /// </summary>
    private static void AtomicWrite(string path, byte[] data) =>
        AtomicFile.Write(path, data, ownerOnly: true);

    /// <summary>Forget the key (zeroed in memory).</summary>
    public void Dispose()
    {
        if (_casesKey is not null)
        {
            CryptographicOperations.ZeroMemory(_casesKey);
        }

        _disposed = true;
    }
}
