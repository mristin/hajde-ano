using System.Text;
using HajdeAno.Core.Storage;

namespace HajdeAno.Core.Tests;

public sealed class SessionTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "hajde-ano-test-" + Guid.NewGuid().ToString("N")
    );

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    // Low iteration count keeps the tests fast; production uses Crypto.DefaultIterations.
    private const int Iterations = 1000;
    private const string Password = "correct horse battery";

    private static CaseFile SampleCase()
    {
        var c = new CaseFile
        {
            Name = "Fall Muster-Testperson",
            Documents =
            [
                new CaseDocument
                {
                    Name = "Entwurf",
                    Kind = DocumentKind.Text,
                    Text = "Entwurf: Zora Blumenthal schreibt an die Vermieterin.",
                },
            ],
        };
        c.Dictionary.Assign("Anna Müller", Category.Person);
        return c;
    }

    [Fact]
    public void Round_trip()
    {
        var session = Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);

        var reopened = Session.Open(_dir);
        var (cases, unreadable) = reopened.LoadAll();
        Assert.Equal(0, unreadable);
        var loaded = Assert.Single(cases);
        Assert.Equal("Fall Muster-Testperson", loaded.Name);
        Assert.Equal("Anna", loaded.Dictionary.Resolve("PERSON_1_FIRST"));
        var document = Assert.Single(loaded.Documents);
        Assert.Equal("Entwurf", document.Name);
        Assert.Equal("Entwurf: Zora Blumenthal schreibt an die Vermieterin.", document.Text);
    }

    [Fact]
    public void Layout_is_a_marker_and_one_json_file_per_case()
    {
        var session = Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);

        Assert.True(Session.IsSession(_dir));
        Assert.Equal(
            new[] { "cases", Session.MarkerFileName },
            Directory
                .EnumerateFileSystemEntries(_dir)
                .Select(Path.GetFileName)
                .Order(StringComparer.Ordinal)
        );
        Assert.Equal(
            c.Id + ".json",
            Path.GetFileName(Assert.Single(Directory.EnumerateFiles(Path.Combine(_dir, "cases"))))
        );
    }

    [Fact]
    public void Name_is_the_folder_name() =>
        Assert.Equal(Path.GetFileName(_dir), Session.Create(_dir).Name);

    [Fact]
    public void A_new_session_needs_an_empty_folder()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "other.txt"), "x");
        Assert.Throws<SessionException>(() => Session.Create(_dir));
    }

    [Fact]
    public void A_session_cannot_be_created_twice()
    {
        Session.Create(_dir);
        Assert.Throws<InvalidOperationException>(() => Session.Create(_dir));
    }

    [Fact]
    public void A_folder_without_a_session_is_rejected()
    {
        Directory.CreateDirectory(_dir);
        Assert.False(Session.IsSession(_dir));
        Assert.Throws<SessionException>(() => Session.Open(_dir));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"version": 99}""")]
    public void A_damaged_session_file_is_reported(string content)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, Session.MarkerFileName), content);
        Assert.Throws<SessionException>(() => Session.Open(_dir));
    }

    [Fact]
    public void Damaged_case_files_are_skipped_and_counted()
    {
        var session = Session.Create(_dir);
        var good = SampleCase();
        session.Save(good);
        var bad = new CaseFile { Name = "Kaputt" };
        session.Save(bad);
        File.WriteAllText(Path.Combine(_dir, "cases", bad.Id + ".json"), "{ not json");

        var (cases, unreadable) = session.LoadAll();
        Assert.Equal(good.Id, Assert.Single(cases).Id);
        Assert.Equal(1, unreadable);
    }

    [Fact]
    public void Saving_updates_revision_and_documents()
    {
        var session = Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);
        Assert.Equal(1, c.Revision);
        c.Documents[0].Text = "Neuer Entwurf";
        session.Save(c);
        Assert.Equal(2, c.Revision);
        Assert.Equal("Neuer Entwurf", session.Load(c.Id).Documents[0].Text);
    }

    [Fact]
    public void Delete_removes_the_case()
    {
        var session = Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);
        Assert.True(session.Contains(c.Id));
        session.Delete(c.Id);
        Assert.False(session.Contains(c.Id));
        Assert.Empty(session.LoadAll().Cases);
        Assert.Throws<FileNotFoundException>(() => session.Load(c.Id));
    }

    [Fact]
    public void Leftover_temporary_files_are_removed_on_open()
    {
        Session.Create(_dir);
        var tmp = Path.Combine(_dir, "cases", "abc.json.tmp");
        File.WriteAllText(tmp, "half");
        Session.Open(_dir);
        Assert.False(File.Exists(tmp));
    }

    [Fact]
    public void Case_ids_cannot_escape_the_folder()
    {
        var session = Session.Create(_dir);
        Assert.Throws<ArgumentException>(() => session.Load("../etc/passwd"));
        Assert.Throws<ArgumentException>(() => session.Save(new CaseFile { Id = "../x" }));
    }

    [Fact]
    public void Encrypted_round_trip()
    {
        using (var session = Session.Create(_dir, Password, Iterations))
        {
            Assert.True(session.IsEncrypted);
            session.Save(SampleCase());
        }

        Assert.True(Session.IsEncryptedSession(_dir));
        using var reopened = Session.Open(_dir, Password);
        var loaded = Assert.Single(reopened.LoadAll().Cases);
        Assert.Equal("Fall Muster-Testperson", loaded.Name);
        Assert.Equal("Anna", loaded.Dictionary.Resolve("PERSON_1_FIRST"));
    }

    [Fact]
    public void Unencrypted_sessions_are_not_reported_as_encrypted()
    {
        Session.Create(_dir).Save(SampleCase());
        Assert.False(Session.IsEncryptedSession(_dir));
        Assert.Throws<SessionException>(() => Session.Open(_dir, Password));
    }

    [Fact]
    public void Wrong_or_missing_password_is_rejected()
    {
        using (Session.Create(_dir, Password, Iterations)) { }
        Assert.Throws<UnauthorizedAccessException>(() => Session.Open(_dir, "wrong password!"));
        Assert.Throws<UnauthorizedAccessException>(() => Session.Open(_dir));
    }

    [Fact]
    public void Short_password_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => Session.Create(_dir, "short", Iterations));
        Assert.False(Session.IsSession(_dir));
    }

    [Fact]
    public void Nothing_private_is_stored_in_plaintext_in_an_encrypted_session()
    {
        using var session = Session.Create(_dir, Password, Iterations);
        var c = SampleCase();
        session.Save(c);
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            foreach (var secret in new[] { "Müller", "Muster-Testperson", "Blumenthal" })
            {
                Assert.True(
                    bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0,
                    $"{secret} found in {Path.GetFileName(file)}"
                );
            }
        }

        Assert.Equal(
            c.Id + ".case",
            Path.GetFileName(Assert.Single(Directory.EnumerateFiles(Path.Combine(_dir, "cases"))))
        );
    }

    [Fact]
    public void Tampered_or_swapped_case_files_are_skipped()
    {
        using var session = Session.Create(_dir, Password, Iterations);
        var a = SampleCase();
        var b = SampleCase();
        session.Save(a);
        session.Save(b);
        var pathA = Path.Combine(_dir, "cases", a.Id + ".case");
        var pathB = Path.Combine(_dir, "cases", b.Id + ".case");

        // Case b replaced by a copy of case a: the id is authenticated.
        File.Copy(pathA, pathB, overwrite: true);
        Assert.Throws<InvalidDataException>(() => session.Load(b.Id));

        // A flipped bit in case a.
        var data = File.ReadAllBytes(pathA);
        data[^1] ^= 1;
        File.WriteAllBytes(pathA, data);
        Assert.Throws<InvalidDataException>(() => session.Load(a.Id));
        Assert.Equal(2, session.LoadAll().Unreadable);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void Damaged_iteration_counts_are_rejected_without_hanging(int iterations)
    {
        using (Session.Create(_dir, Password, Iterations)) { }
        var marker = Path.Combine(_dir, Session.MarkerFileName);
        File.WriteAllText(
            marker,
            File.ReadAllText(marker)
                .Replace(
                    $"\"iterations\": {Iterations}",
                    $"\"iterations\": {iterations}",
                    StringComparison.Ordinal
                )
        );
        Assert.Throws<SessionException>(() => Session.IsEncryptedSession(_dir));
        Assert.Throws<SessionException>(() => Session.Open(_dir, Password));
    }

    [Fact]
    public void A_closed_session_cannot_be_used()
    {
        var session = Session.Create(_dir, Password, Iterations);
        session.Dispose();
        Assert.Throws<ObjectDisposedException>(() => session.Save(SampleCase()));
    }

    [Fact]
    public void The_text_of_earlier_versions_becomes_a_text_document()
    {
        var session = Session.Create(_dir);
        var c = new CaseFile { Name = "Alt", Draft = "Text aus einer alten Version." };
        session.Save(c);

        var loaded = session.Load(c.Id);

        Assert.Null(loaded.Draft);
        var document = Assert.Single(loaded.Documents);
        Assert.Equal(DocumentKind.Text, document.Kind);
        Assert.Equal("Text aus einer alten Version.", document.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stores_the_files_of_documents_next_to_the_case(bool encrypted)
    {
        var session = encrypted ? Session.Create(_dir, Password, Iterations) : Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);
        var pdf = Encoding.Latin1.GetBytes("%PDF-1.7 Zora Blumenthal");

        session.SaveDocumentData(c.Id, "doc1", pdf);

        Assert.Equal(pdf, session.LoadDocumentData(c.Id, "doc1"));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_dir, "cases", c.Id)));
        if (encrypted)
        {
            Assert.EndsWith(".pdf.enc", file, StringComparison.Ordinal);
            Assert.DoesNotContain(
                "Blumenthal",
                Encoding.Latin1.GetString(File.ReadAllBytes(file)),
                StringComparison.Ordinal
            );

            // The file belongs to its case and document: it cannot be swapped.
            File.Copy(file, Path.Combine(_dir, "cases", c.Id, "doc2.pdf.enc"));
            Assert.Throws<InvalidDataException>(() => session.LoadDocumentData(c.Id, "doc2"));
        }
        else
        {
            Assert.EndsWith(".pdf", file, StringComparison.Ordinal);
        }

        session.DeleteDocumentData(c.Id, "doc1");
        Assert.Throws<FileNotFoundException>(() => session.LoadDocumentData(c.Id, "doc1"));
    }

    [Fact]
    public void Deleting_a_case_deletes_the_files_of_its_documents()
    {
        var session = Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);
        session.SaveDocumentData(c.Id, "doc1", [1, 2, 3]);

        session.Delete(c.Id);

        Assert.False(Directory.Exists(Path.Combine(_dir, "cases", c.Id)));
        Assert.False(session.Contains(c.Id));
    }

    [Fact]
    public void Document_ids_cannot_escape_the_session()
    {
        var session = Session.Create(_dir);
        Assert.Throws<ArgumentException>(() => session.SaveDocumentData("case1", "../x", [1]));
        Assert.Throws<ArgumentException>(() => session.LoadDocumentData("../x", "doc"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_saved_review_round_trips(bool encrypted)
    {
        var session = encrypted ? Session.Create(_dir, Password, Iterations) : Session.Create(_dir);
        var c = SampleCase();
        var text = c.Documents[0].Text!;
        var detection = new Detection(10, "Zora Blumenthal", Category.Person, DetectionSource.Llm)
        {
            Placeholder = "[PERSON_2]",
            EntityId = "PERSON_2",
            Status = ReviewStatus.Rejected,
            NeedsReview = true,
            Note = "similar",
        };
        c.Review = new SavedReview
        {
            Dictionary = c.Dictionary.Clone(),
            Preexisting = ["PERSON_1"],
            Exported = true,
            HasUnexportedDecisions = true,
            Documents =
            [
                new SavedReviewDocument
                {
                    DocumentId = c.Documents[0].Id,
                    TextHash = SavedReviewDocument.HashOf(text),
                    Detections = [SavedDetection.From(detection)],
                    Warnings = ["a warning"],
                },
            ],
        };
        session.Save(c);

        var reopened = encrypted ? Session.Open(_dir, Password) : Session.Open(_dir);
        var review = Assert.Single(reopened.LoadAll().Cases).Review!;
        Assert.True(review.Exported);
        Assert.True(review.HasUnexportedDecisions);
        Assert.Equal(["PERSON_1"], review.Preexisting);
        Assert.Equal("Anna", review.Dictionary.Resolve("PERSON_1_FIRST"));
        var document = Assert.Single(review.Documents);
        Assert.Equal(SavedReviewDocument.HashOf(text), document.TextHash);
        Assert.Equal(["a warning"], document.Warnings);
        var d = Assert.Single(document.Detections).ToDetection();
        Assert.Equal(
            (
                10,
                "Zora Blumenthal",
                Category.Person,
                DetectionSource.Llm,
                "[PERSON_2]",
                "PERSON_2",
                ReviewStatus.Rejected,
                true,
                "similar"
            ),
            (
                d.Start,
                d.Text,
                d.Category,
                d.Source,
                d.Placeholder,
                d.EntityId,
                d.Status,
                d.NeedsReview,
                d.Note
            )
        );
        if (encrypted)
        {
            var bytes = File.ReadAllBytes(
                Assert.Single(Directory.GetFiles(Path.Combine(_dir, "cases")))
            );
            Assert.DoesNotContain(
                "Blumenthal",
                Encoding.UTF8.GetString(bytes),
                StringComparison.Ordinal
            );
        }
    }

    [Fact]
    public void An_atomic_write_replaces_the_whole_file_or_nothing()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "file.json");
        AtomicFile.Write(path, "old"u8.ToArray(), ownerOnly: true);
        AtomicFile.Write(path, "new"u8.ToArray(), ownerOnly: true);
        Assert.Equal("new", File.ReadAllText(path));

        // Not allowed to overwrite: fails and leaves the file as it was.
        Assert.Throws<IOException>(() =>
            AtomicFile.Write(path, "other"u8.ToArray(), ownerOnly: false, overwrite: false)
        );
        Assert.Equal("new", File.ReadAllText(path));

        // The target cannot be replaced (it is a folder): fails, nothing is left over.
        // (Windows reports this as an access error, Unix as an I/O error; the app
        // handles both.)
        var folder = Path.Combine(_dir, "folder");
        Directory.CreateDirectory(folder);
        var error = Record.Exception(() =>
            AtomicFile.Write(folder, "x"u8.ToArray(), ownerOnly: true)
        );
        Assert.True(error is IOException or UnauthorizedAccessException, error?.GetType().Name);
        Assert.Equal(["file.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path)
            );
        }
    }

    [Fact]
    public void Temporary_files_of_an_interrupted_save_are_removed_and_the_case_is_intact()
    {
        var session = Session.Create(_dir);
        var c = SampleCase();
        session.Save(c);

        // A save interrupted before the rename leaves a (partial) temporary file only.
        var casePath = Assert.Single(Directory.GetFiles(Path.Combine(_dir, "cases")));
        File.WriteAllText($"{casePath}.0123456789abcdef0123456789abcdef.tmp", "{ \"name\": \"half");

        var reopened = Session.Open(_dir);
        var (cases, unreadable) = reopened.LoadAll();
        Assert.Equal(0, unreadable);
        Assert.Equal("Fall Muster-Testperson", Assert.Single(cases).Name);
        Assert.Equal([casePath], Directory.GetFiles(Path.Combine(_dir, "cases")));
    }
}
