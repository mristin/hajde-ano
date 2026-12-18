# Privacy architecture

This document describes how Hajde Ano keeps private case data on the local computer.

## Data flow

```mermaid
flowchart LR
    subgraph local["This computer (offline)"]
        direction LR
        orig["Original texts and PDFs<br/>(memory; documents<br/>in the session)"]
        regex["Regex detector"]
        llm["Built-in model<br/>ONNX Runtime<br/>(in-process)"]
        dict[("Case dictionary<br/>session folder,<br/>optionally AES-256-GCM")]
        merge["Merge spans"]
        ph["Assign placeholders"]
        anon["Anonymized texts<br/>and PDFs"]
        second["Second model pass"]
        review{{"Human review"}}
        restore["Deterministic<br/>restoration"]
        review2{{"Review"}}

        orig --> regex & llm & dict
        regex --> merge
        llm --> merge
        dict --> merge
        merge --> ph --> anon
        anon --> second -->|leftovers| merge
        ph <-->|read / extend| dict
        anon --> review
        dict --> restore --> review2
    end

    review -->|approved text only| cb1["Clipboard / chosen files"]
    cb1 -.->|user pastes| ai(["Online AI service"])
    ai -.->|answer with placeholders| restore
    review2 --> cb2["Clipboard"]
```

* The **original documents** of a case are kept in memory and in the session folder
  (encrypted if the session is): texts are autosaved in the case file, PDFs are copied
  next to it. The text of a PDF is read from the PDF itself and never stored separately.
* All documents of a case are **analyzed together** with one case dictionary, so a name
  found in one document is replaced in all of them with the same placeholder.
* **Copy** in the right-click menu of a PDF page copies original text (a name) to the
  clipboard, on request only; only *Copy anonymized text* is meant for ChatGPT.
* **QR codes and barcodes** on PDF pages are found and read in-process (ZXing.Net, no
  network) and erased in the anonymized PDF unless the user removes them from the list.
  Their content is kept in the review (in the case file) only to offer *Copy*.
* **PDF previews** are drawn in-process by PDFium (the build without JavaScript), from
  memory: no file is written for them, and the drawn pages are kept in memory only while
  they are visible. The anonymized PDF shown in the review is made in memory as well.
* The **built-in model** runs in-process through ONNX Runtime. There is no server,
  no localhost port and no external process. The model only reports which words are
  private; the application performs all replacements itself.
* The **anonymized texts and PDFs** reach the clipboard or the files the user chooses
  only after the user confirmed the review and resolved every uncertain detection.
  Exported files get neutral names (`document-1-anonymized.pdf`), since the names of the
  original files often contain names of persons. Existing files are never overwritten
  by *Save all anonymized…*.
* An **anonymized PDF** is a new file built from the original, entirely in memory:
  * the glyphs of every replaced value are deleted from the content streams (including
    form XObjects); the remaining glyphs keep their exact positions;
  * image pixels under a replaced value are painted white in the image data itself;
    images that cannot be edited safely (JBIG2, JPEG 2000, CMYK JPEG, inline images)
    make the export fail instead;
  * the placeholders are written as visible text in place of the values;
  * only the pages and what they need are copied (whitelist): document information,
    XMP metadata, annotations, form fields, bookmarks, attachments, scripts, structure
    trees, hidden text alternatives (`/ActualText`, `/Alt`) and objects of earlier
    revisions are left out;
  * before the file is returned, it is read again: every placeholder must be present,
    no original glyph may remain in a replaced area, and no replaced value may be
    readable in the extracted text or in any decoded stream or string (unless the
    reviewer kept the same value in clear elsewhere).
* **Restoration** is a deterministic dictionary lookup. Unknown or modified
  placeholders are reported and left unchanged.

## What is stored, and how

| Data | Location | Protection |
|---|---|---|
| Case name, entity dictionary (original values ↔ placeholders), terms marked as not sensitive, the list of documents with the texts of the text documents, the review in progress (the detected values, the decisions and the content of the QR codes and barcodes found) | Encrypted session: `<session folder>/cases/<case id>.case` | AES-256-GCM with a key derived from the password. The case id is authenticated as associated data, so case files can't be swapped. The file name is the random case id and reveals nothing |
| The same | Unencrypted session: `<session folder>/cases/<case id>.json` | **None** (plain JSON) |
| The original PDFs of a case | Encrypted session: `<session folder>/cases/<case id>/<document id>.pdf.enc` | AES-256-GCM with the same key; case id and document id are authenticated as associated data. The file names are random ids |
| The same | Unencrypted session: `<session folder>/cases/<case id>/<document id>.pdf` | **None** |
| Session marker (format version; for encrypted sessions also salt, iteration count and an encrypted password check) | `<session folder>/hajde-ano-session.json` | Contains no private data. Validated when opening (bounded iteration count, salt size), so a damaged file is reported instead of crashing or hanging |
| Settings (model path, context size, categories) and the list of recent session folders | `<data dir>/settings.json` | The folder names of the sessions are visible here |
| Anonymized documents, AI answers, restored texts | Nowhere | Kept in memory only, until the user exports them |

The **session folder** is chosen by the user when creating or opening a session, and
encryption is chosen when the session is created. Files and folders of a session are
created readable by the user only (mode 0600/0700 on Linux and macOS).

* In an **encrypted session**, one can still see, without the password, how many cases
  exist, their sizes and when they were last changed.
* In an **unencrypted session**, anyone who can read the folder can read the names and
  their placeholders. Choose a folder only you can access, ideally on a disk with
  full-disk encryption (BitLocker, FileVault, LUKS).

Either way, keep in mind that cloud-synced folders (OneDrive, iCloud Drive, Dropbox)
upload the case files.

### Key management (encrypted sessions)

The key is derived from the session password with PBKDF2-HMAC-SHA256 (600 000
iterations, 128-bit random salt); independent sub-keys for the password check and the
case files are derived with HKDF-SHA256. The key exists only in memory while the session
is open and is zeroed when the session is closed or the application exits. A lost
password cannot be recovered, and the cases are lost with it. The password cannot be
changed or removed later; create a new session for that.

The data directory is the per-user application data folder, e.g. `%APPDATA%\HajdeAno`
on Windows or `~/.config/HajdeAno` on Linux. Both paths are shown in *Settings*. The
data directory can be overridden with `HAJDE_ANO_DATA_DIR`.

### Writes and autosave

Every write goes to a temporary file in the same folder, which is flushed to the disk and
then renamed over the old file. A crash or power loss therefore leaves either the old or
the new file, never a mix. In an encrypted session, the temporary files contain only
ciphertext. Leftover temporary files are removed when the session is opened.

The texts and the review of a case are saved automatically at most every 5 seconds, and
only if they changed (5 seconds after the first unsaved change); nothing is written while
nothing changes. A case file is a few kilobytes up to some hundreds of kilobytes (with a
review of long documents), so this is negligible for the disk: a 200 KB case saved every
5 seconds during 8 hours of continuous work is about 1 GB a day, while SSDs are rated for hundreds of terabytes written.

**Deletion.** Deleting a case deletes its file. Copies may remain in free disk blocks,
file system snapshots, backups or the sync history of cloud folders.

## Offline guarantees

* The application contains no networking code. `dev/continuous_integration/check_offline.py`
  (run by the pre-commit script and in CI) fails if `src/` mentions HTTP clients,
  sockets, DNS, process spawning, telemetry or logging frameworks.
* The detection model is part of the installation (`ner/`). The application never
  downloads anything.
* ONNX Runtime telemetry (Windows) is turned off when the model is loaded.
* ONNX Runtime logs only errors, and never the text.
* Errors in the user interface are caught and shown with their type only. An unhandled
  exception elsewhere ends the program with a one-line message naming only the
  exception *type*; the program exits instead of aborting, so the runtime prints no
  details and no core dump is written. There is no crash reporter.
* .NET itself sends no runtime telemetry. The .NET *SDK* and Avalonia's build services
  have build-time telemetry, which only matters on developer machines; it is disabled
  in `Directory.Build.targets`, by all dev scripts and in CI (see CONTRIBUTING.md).
* The developer CLI writes the dictionary (names ↔ placeholders) as plain JSON, and only
  when asked to with `--save-dictionary`.

To verify network isolation yourself, run the application with networking disabled,
e.g. `unshare -rn ./HajdeAno` on Linux or under a firewall rule that blocks the
executable on Windows and macOS. All features keep working.

## Remaining risks

* **Detection is probabilistic.** The model can miss names, especially rare ones or
  ones in unusual contexts. Mitigations: deterministic patterns, the case dictionary
  with fuzzy matching, a second pass over the anonymized text, recall-oriented prompts,
  and mandatory human review.
* **Clipboard.** Copied text is visible to other applications and to clipboard history
  tools (e.g. Windows clipboard history), and clipboard sync can carry it to other
  devices. Only approved anonymized text and restored text are copied, at the user's
  explicit request. Restored text contains the original names.
* **Unencrypted sessions.** The session folder holds the original names and the text of
  each case in plain JSON. Encrypt the session, or protect the folder with file
  permissions and full-disk encryption.
* **Rollback.** Even in an encrypted session, an older copy of a case file (from a
  backup, or put back by someone with access to the folder) is accepted. Deleting a case
  deletes its file, but copies left behind (free disk blocks, snapshots, backups) can
  still be decrypted with the password.
* **PDF content that is not text.** Text drawn as vector outlines and text inside images
  (stamps, signatures, letterheads) is not recognized, and a scanned page without an OCR
  text layer cannot be checked at all (a PDF with such a page is refused). Look at
  every anonymized PDF before sharing it.
* **Save as.** *Save as…* on the input screen exports the original text to a file you
  choose, outside the session. Likewise, *Save restored Word document…* writes the
  restored answer, with the original names.
* **Swap and memory dumps.** Text in memory can be paged out by the operating system.
  Use full-disk encryption.
* **Indirect identifiers.** Even without names, a combination of details (rare
  diagnosis, small village, unusual events) can identify a person. Strict privacy mode
  replaces dates, amounts, nationalities and places, but the user remains responsible
  for the final text.
