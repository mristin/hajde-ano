# Hajde Ano — Implementation Brief

> This is the original brief. Document collections and PDF input are designed in the section "Extension: Document Collections and PDF" at the end. The application no longer uses Qwen3 or LLamaSharp: it detects private information with a small model trained for this task and bundled with the application (see [README.md](README.md) and [docs/benchmarks.md](docs/benchmarks.md)).

## Goal

Build a completely offline desktop application that automatically anonymizes private case descriptions before they are sent to ChatGPT or other online AI services.

The application must detect personal names, company names, organizations, addresses, legal identifiers and other sensitive information, and replace them with consistent placeholders.

The user can then copy the anonymized text into ChatGPT to generate letters, summaries, translations, etc. After receiving the response, the user pastes it back into the local application, which restores the original names and other information.

No private information, original text or placeholder mappings must ever leave the local computer.

## Technology Stack

- C# / .NET 10
- Avalonia UI for cross-platform desktop GUI
- LLamaSharp for in-process local LLM inference
- LLamaSharp.Backend.Cpu for native inference libraries
- Qwen3 8B, quantized to Q4_K_M, as the primary model
- Qwen3 4B Q4_K_M as an optional faster alternative
- System.Text.RegularExpressions for deterministic pattern detection
- System.Text.Json for structured LLM output and serialization
- Local storage for case dictionaries and placeholder mappings in a session folder chosen
  by the user, optionally encrypted with a password

The application must run on computers with 16 GB RAM, without a dedicated GPU.

No separate installation of llama.cpp, Ollama, Python or .NET runtime should be required. LLamaSharp must bundle the native inference libraries with the application.

## Model Downloads

Primary model:

Qwen3-8B-Q4_K_M.gguf (~5.03 GB)

Model repository:
https://huggingface.co/Qwen/Qwen3-8B-GGUF

Direct download:
https://huggingface.co/Qwen/Qwen3-8B-GGUF/resolve/main/Qwen3-8B-Q4_K_M.gguf

Optional smaller and faster model:

Qwen3-4B-Q4_K_M.gguf (~2.50 GB)

Model repository:
https://huggingface.co/Qwen/Qwen3-4B-GGUF

Direct download:
https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/main/Qwen3-4B-Q4_K_M.gguf

Optional higher-precision model:

Qwen3-8B-Q5_K_M.gguf (~5.85 GB)

Direct download:
https://huggingface.co/Qwen/Qwen3-8B-GGUF/resolve/main/Qwen3-8B-Q5_K_M.gguf

All these models are distributed under the Apache 2.0 license.

Store models in a local models/ directory. Do not commit model weights to Git. Provide a separate download script for developers.

Verify the exact filenames against the official model repositories when implementing the download script.

## Dependencies

LLamaSharp:

https://github.com/SciSharp/LLamaSharp

https://www.nuget.org/packages/LLamaSharp

CPU backend:

https://www.nuget.org/packages/LLamaSharp.Backend.Cpu

Avalonia:

https://docs.avaloniaui.net/

ZXing.Net (Apache-2.0), to read QR codes and barcodes found on PDF pages (managed code,
no native parts, no network):

https://github.com/micjahn/ZXing.Net

Use LLamaSharp 0.30.0 as the initial candidate version, or a newer compatible stable release. Verify the API and native backend availability before implementation.

## Local LLM Configuration

Start with Qwen3 8B Q4_K_M.

Configuration:

- Context size: 4096 tokens initially
- Optional context size: 8192 tokens
- Temperature: 0 or 0.1
- Disable Qwen3 thinking mode
- CPU inference: GpuLayerCount = 0
- Apple Silicon: try Metal acceleration with GpuLayerCount = 99
- Use constrained JSON generation if supported by LLamaSharp

Use Qwen3's correct chat template and non-thinking mode.

The LLM should NOT rewrite the original text. It should only detect private information and return structured JSON containing the exact sensitive text spans.

Example input:

Anna Müller wohnt in Zürich. Die Stiftung Beispiel hat ihr eine Wohnung vermittelt. Die Verwaltung verlangt CHF 4500 für die Räumung.

Example LLM output:

[
  {"text": "Anna Müller", "type": "PERSON"},
  {"text": "Zürich", "type": "CITY"},
  {"text": "Stiftung Beispiel", "type": "ORGANIZATION"},
  {"text": "CHF 4500", "type": "AMOUNT"}
]

The C# application must validate that each detected span actually occurs in the original text.

Perform all text replacements deterministically in C#, not through the LLM.

## Anonymization Categories

Detect at least the following categories:

- Full personal names
- First names
- Surnames
- Family names
- Company names
- Organization names
- Foundations
- Housing cooperatives
- Organization abbreviations
- Government agencies
- Courts
- Street addresses
- Cities and municipalities
- Postal codes
- Countries
- Nationalities
- Phone numbers
- Email addresses
- Websites and URLs
- Dates
- Dates of birth
- Financial amounts
- Bank account numbers and IBANs
- Legal case numbers
- Debt collection references
- Customer numbers
- Social security numbers
- Immigration permit numbers
- Other identifying information

The primary language is German, particularly Swiss High German. However, personal names may originate from many different languages.

Support spelling mistakes, alternative spellings, abbreviations and names appearing in different forms.

## Anonymization Pipeline

1. Load the original text locally.

2. Run regular expressions to detect structured sensitive information such as email addresses, phone numbers, dates, amounts, IBANs and identifiers.

3. Run Qwen3 locally to detect contextual private information, particularly personal names, organizations, addresses and indirect identifiers.

4. Match detections against the local case dictionary.

5. Merge detections from all sources and resolve overlapping spans.

6. Create consistent placeholders.

7. Replace sensitive spans deterministically.

8. Run a second LLM detection pass on the anonymized text to detect remaining sensitive information.

9. Present the original and anonymized text side by side for human review.

10. Allow the user to manually select additional text to anonymize.

11. Export only the approved anonymized text.

For long documents, split the text into overlapping chunks and reconcile entities across chunks. Do not silently truncate the original document.

## Placeholder System

Use stable, human-readable placeholders.

Examples:

[PERSON_1]
[PERSON_1_FIRST]
[PERSON_1_LAST]
[FAMILY_1]
[ORG_1]
[ORG_1_SHORT]
[ORG_1_ABBR]
[CITY_1]
[ADDRESS_1]
[COUNTRY_1]
[DATE_1]
[AMOUNT_1]
[CASE_ID_1]
[PHONE_1]
[EMAIL_1]

The same entity must receive the same placeholder throughout a case and across multiple documents belonging to that case.

For example:

Anna Müller -> [PERSON_1]
Anna -> [PERSON_1_FIRST]
Frau Müller -> Frau [PERSON_1_LAST]
Stiftung Beispiel -> [ORG_1]
Beispiel -> [ORG_1_SHORT]

Keep family names separate from individual identities, since multiple people can share a surname.

Do not automatically assume that every occurrence of a common word or surname refers to the same entity. Flag ambiguous matches for review.

## Local Case Dictionary

Each case must have its own persistent entity dictionary.

Example:

{
  "PERSON_1": {
    "type": "PERSON",
    "full_name": "Anna Müller",
    "first_name": "Anna",
    "last_name": "Müller",
    "family": "FAMILY_1"
  },
  "ORG_1": {
    "type": "ORGANIZATION",
    "full_name": "Stiftung Beispiel",
    "short_name": "Beispiel"
  }
}

Store this information only locally, in the session folder chosen by the user.

The user should be able to:

- Create a new case
- Open an existing case
- Add or edit entities manually
- Add aliases and abbreviations
- Reuse mappings across documents
- Delete a case and its stored mappings

## Restoration

The user pastes a letter or other text generated by ChatGPT into the application.

The application restores placeholders using the local case dictionary.

Example:

Input:

Sehr geehrte Damen und Herren von [ORG_1],

Hiermit bestreite ich die Forderung von [AMOUNT_1] im Zusammenhang mit der Betreibung [CASE_ID_1].

Freundliche Grüsse
[PERSON_1]

The application replaces all known placeholders with their original values.

Restoration must be deterministic and must not use an LLM.

Detect unknown, malformed or modified placeholders and warn the user rather than guessing their values.

Show the restored text for review before allowing it to be copied.

## GUI

Use Avalonia UI.

Create a simple desktop application with the following screens:

1. Cases

List existing cases, create new cases, open cases and delete cases.

2. Input

Paste original text or open a local TXT or Markdown file.

Button: Detect private information.

3. Review

Display original and anonymized text side by side.

Highlight every detected private entity.

Show a list of detected entities, their categories, aliases and placeholders.

Allow users to approve, reject, edit or add detections.

Allow users to select any text span manually and assign it a placeholder.

Button: Copy anonymized text.

4. Restore

Paste the response received from ChatGPT.

Display the restored text.

Warn about unresolved placeholders.

Button: Copy restored text.

5. Settings

Select the local GGUF model.

Select CPU or GPU inference.

Configure context size.

Configure sensitive information categories.

Configure strict privacy mode, which also replaces dates, amounts, nationalities, locations and other indirect identifiers.

## Offline and Security Requirements

These are mandatory:

- The application must operate without Internet access.
- No cloud APIs.
- No telemetry.
- No analytics.
- No automatic update checks.
- No automatic model downloads during application execution.
- No external inference servers.
- No localhost HTTP server.
- No Ollama process.
- No automatic cloud fallback.
- No network requests during anonymization or restoration.
- No logging of private texts, names or mappings.
- No plaintext sensitive data in temporary files.
- No crash reports containing private information.
- Store persistent case dictionaries and mappings only in the session folder chosen by
  the user. Offer password-derived encryption (AES-256-GCM, PBKDF2) when a session is
  created, and tell the user that unencrypted sessions are stored in plaintext.
- If the model is missing, show a local error instead of downloading anything.
- Only the explicitly approved anonymized text may be exported.

The application should be usable inside an operating-system-level network sandbox.

Separate model downloads and dependency installation from normal application execution.

Do not send real private case descriptions to Claude Code, ChatGPT or any other online service while developing or testing this application. Use synthetic case descriptions instead.

## Distribution

Publish self-contained .NET executables.

Target platforms:

- Windows x64
- macOS ARM64 (Apple Silicon)
- macOS x64 (Intel)

Optionally support Windows ARM64 if compatible native inference binaries are available.

Use the following .NET publish settings:

SelfContained = true
PublishSingleFile = true
IncludeNativeLibrariesForSelfExtract = true
PublishTrimmed = false

Test LLamaSharp native library loading after publishing. If native libraries cannot reliably be loaded from a single-file executable, distribute them alongside the executable.

Keep GGUF model files separate from the executable so that they can be memory-mapped efficiently.

Windows distribution:

HajdeAno/
  HajdeAno.exe
  models/
    Qwen3-8B-Q4_K_M.gguf
  runtimes/win-x64/native/ (llama.cpp libraries)

macOS distribution:

Hajde Ano.app/
  Contents/
    MacOS/
      HajdeAno
      runtimes/osx-arm64/native/ (llama.cpp libraries)
    Resources/
      models/
        Qwen3-8B-Q4_K_M.gguf

The user must not need to install .NET, llama.cpp, Ollama or Python.

Provide a portable ZIP for Windows and a macOS application bundle.

Verify macOS minimum OS requirements, native library compatibility, code signing and notarization requirements. Do not assume older Intel Macs are supported merely because an osx-x64 build exists.

## Hardware Requirements

Target computers with 16 GB RAM.

Expected memory usage for Qwen3 8B Q4_K_M:

- Model weights: approximately 5 GB
- Context and inference buffers: approximately 1–2 GB
- Application overhead: approximately 200–500 MB
- Operating system: approximately 2–4 GB

These are estimates. Measure actual peak memory consumption during testing.

Run one LLM inference operation at a time.

Do not load both the 4B and 8B models simultaneously.

Provide an easy way to switch to Qwen3 4B for slower computers.

CPU inference must work without a dedicated GPU.

## Optional Future Extension: Additional NER

Initially implement the anonymizer using Qwen3, regular expressions and a local case dictionary.

If evaluation shows that Qwen3 misses too many names or organizations, introduce a second independent detector using GLiNER multilingual.

Model:

https://huggingface.co/urchade/gliner_multi-v2.1

Repository:

https://github.com/urchade/GLiNER

For C# integration, investigate exporting the model to ONNX and running it using Microsoft.ML.OnnxRuntime.

https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime

Do not require Python in the final deployed application. Python may be used during development to export the model.

This extension is optional. First establish a working Qwen3-based baseline.

## Testing

Create synthetic German and Swiss German legal and administrative case descriptions.

Include:

- Unusual foreign names
- Full names and surnames
- Multiple people sharing a surname
- Company abbreviations
- Names with spelling mistakes
- Swiss addresses
- Foundations and housing cooperatives
- Debt collection references
- Court references
- Dates and financial amounts
- Multi-document cases
- Long documents
- Ambiguous words
- Unicode characters

Test at least:

1. Detection recall for each sensitive information category.
2. False negatives, particularly missed people and organizations.
3. Consistency of placeholders across multiple documents.
4. Exact round-trip restoration.
5. Handling of overlapping text spans.
6. Handling of invalid LLM JSON.
7. Handling of hallucinated entities.
8. Handling of unknown placeholders.
9. Memory consumption on 16 GB RAM.
10. Inference speed on CPU.
11. Windows self-contained publishing.
12. macOS self-contained publishing.
13. Network isolation.
14. Absence of sensitive information in logs and temporary files.

Prioritize detection recall over precision. It is preferable to flag an extra word for manual review than to expose a private name.

An LLM cannot guarantee complete anonymization. Human review must always remain available and should be required before export.

## Implementation Order

Phase 1:

Create a minimal C# console application using LLamaSharp.

Download Qwen3 8B Q4_K_M and run it locally.

Confirm that structured entity extraction works with German text on a 16 GB RAM computer.

Measure inference speed and peak memory usage.

Phase 2:

Implement regex detection, entity merging, consistent placeholders and deterministic restoration.

Create comprehensive unit tests.

Phase 3:

Implement persistent case dictionaries.

Implement the second detection pass.

Phase 4:

Implement the Avalonia desktop GUI.

Phase 5:

Publish and test self-contained Windows and macOS applications.

Phase 6:

Evaluate anonymization quality on synthetic cases and compare Qwen3 8B with Qwen3 4B.

Add GLiNER only if necessary.

## Deliverables

- Complete C# source code
- Avalonia desktop application
- Model download script
- README with setup instructions
- Unit and integration tests
- Synthetic test cases
- Windows and macOS publishing scripts
- Documentation of the privacy architecture
- Benchmark results for memory consumption, speed and detection accuracy

Start with Phase 1. Create the project, download the official Qwen3 8B GGUF model, implement local inference through LLamaSharp, and demonstrate structured extraction of private entities from a fictional German case description.

Make sure the implementation actually compiles and runs. Do not proceed to the GUI until the local inference and entity extraction work correctly.

---

# Extension: Document Collections and PDF

> Status: design, agreed before implementation. This section supersedes the brief above
> where they differ (single text input, TXT/Markdown only).

## Goal

This is a major change of the workflow:

```
collection of texts and PDFs ─► mapping (placeholder ↔ original value, per case)
                             ─► anonymized texts and anonymized PDFs  (sent to ChatGPT)
answer from ChatGPT (any text, or .docx) ─► mapping applied ─► restored text / .docx
```

The input is no longer a single text but a collection; the output of anonymization is
one anonymized document per input document; restoration applies the same mapping to
other documents, namely what ChatGPT generated.

A case usually consists of several documents: some texts (pasted or `.txt`/`.md`) and
some PDFs (born-digital or scanned and OCRed). The user wants to send **all of them**
anonymized to ChatGPT and to restore the answer afterwards:

1. The user adds the documents of a case: texts and PDFs, any number of each.
2. Private information is detected on the **whole collection** at once, so the same
   entity gets the same placeholder in every document, and an entity found in one
   document is also replaced in all the others.
3. Every document is anonymized in its own format:
   * a text becomes the anonymized text with placeholders (as today);
   * a PDF becomes an **anonymized PDF**, in which the original text is **really
     removed** and the placeholder is written in its place. Blacking out, covering the
     text with a box, or writing the placeholder over the original is not acceptable:
     the original glyphs must be gone from the file, and in scans the original pixels
     must be gone from the image.
   In addition, the text of a PDF can be copied as an anonymized text.
4. The mapping placeholder → original value is stored in the case dictionary, as today.
   It is applied to whatever ChatGPT generates: a text or a Word document (`.docx`).
   Restoring into a PDF is not needed.

## Decoupling input, anonymization and output

The pipeline is split into three independent stages, connected only by plain text and
character offsets:

```
input readers            anonymization (unchanged core)       output writers
─────────────            ──────────────────────────────       ──────────────
text  ─┐                                                   ┌─ anonymized text   (any document)
       ├─► DocumentText ─► detections on the text ──────────┼─ anonymized PDF    (PDF documents)
PDF   ─┘   (text + map      placeholders from the           └─ (later: others)
            back to source)  case dictionary
                                                restore:   text / .docx answer ─► original values
```

* **Input reader**: turns a source document into a `DocumentText`: the plain text
  that detection works on, plus a map from every character of that text back to where
  it came from in the source (for a PDF: page and glyph, or "synthetic" for spaces and
  line breaks that the reader inserted). The text reader is the identity.
* **Anonymization** (`Anonymizer`, `CaseDictionary`, detectors) works only on text
  and knows nothing about formats. Its result per document is a list of detections
  (start, length, placeholder) on that document's text.
* **Output writer**: takes the source document, its `DocumentText` and the reviewed
  detections, and produces the anonymized document in its format. The writers do not
  detect anything; they only carry out the replacements decided on the text. A
  writer that cannot replace a span safely fails the whole document; it never writes a
  partially anonymized file.
* **Restore** is unchanged: it applies the case dictionary to an answer (text or
  `.docx`). It does not depend on how the documents were read.

Adding another input format (e.g. `.docx` as input) or another output (e.g. PDF with
redaction boxes) later means adding a reader or a writer; the core stays unchanged.

## Collection analysis

`Anonymizer.AnalyzeCollectionAsync(documents, dictionary, …)` runs on all documents of
the case with **one** working copy of the case dictionary:

1. For every document: patterns, the model (first pass), the case dictionary and fuzzy
   matching, as for a single text today. Candidates are resolved and placeholders are
   assigned in the shared working dictionary, document by document in the order the
   user added them (so numbering follows the order of the documents and, within a
   document, reading order).
2. **Propagation**: once all documents are analyzed, the dictionary (now containing the
   entities of all documents) is matched against every document again. A name the
   model found only in the second document is therefore replaced in the first one, too.
3. Second model pass over every anonymized text, as today.
4. The result holds one `AnalysisResult` per document plus the shared working
   dictionary.

Review decisions apply to the collection: approving, keeping or recategorizing an
entity changes it in every document. The entity list in the review shows the
occurrences per document. The confirmation ("I have reviewed the anonymized text")
covers all documents; exporting is allowed only when nothing is pending in any
document. On export the mappings are committed to the case dictionary once.

## PDF input: reading the text

Library: **PdfPig** (Apache-2.0, pure managed code) parses the PDF and gives every glyph
with its Unicode value, font, size, position (baseline start and end, bounding box),
rendering mode (including invisible OCR text, mode 3) and the sequence number of the
content-stream operation that drew it.

Text extraction does not rely on the order of the glyphs in the file. OCR engines
(Tesseract/OCRmyPDF, ABBYY, scanner software) write the text layer word by word, often
without spaces, with each word positioned on its own, and sometimes in an arbitrary
order. The reader therefore reconstructs the text from the geometry:

1. **Orientation.** Glyphs are grouped by the direction of their baseline (0°, 90°,
   180°, 270° and arbitrary angles of skewed scans). Each group is rotated into an
   upright frame, so rotated pages and rotated text are handled the same way.
2. **Lines.** Glyphs whose vertical extents (in the upright frame) overlap
   substantially, relative to the smaller glyph height, belong to the same line
   candidate. A line candidate is split where there is a horizontal gap much wider
   than the typical character width (separate columns, or label/value pairs in
   forms), so text from two columns is never merged into one line. Superscripts and
   small slanted baselines of scans are tolerated.
3. **Words.** Within a line, glyphs are sorted by their position along the baseline;
   a space is inserted where the gap between two glyphs exceeds a fraction of the
   font size (or where the PDF has an explicit space glyph). Duplicate glyphs (some
   generators draw bold text twice, slightly offset) are dropped.
4. **Blocks and reading order.** Lines are grouped into blocks (columns, paragraphs)
   by proximity and alignment; blocks are ordered top-to-bottom, left-to-right, with
   columns read one after another.
5. **Text.** Lines are joined with `\n`, blocks with a blank line, pages with a
   blank line as well (`\n\n`). Every character of the text keeps a reference to
   its glyph; inserted spaces and line breaks are marked as synthetic.

Hyphenated line breaks (`Mül-` / `ler`) are kept as they are in the text; the dictionary
and fuzzy matching still find the parts, and the user can mark them manually.

A page that contains images but no text at all is a **scan without OCR**: its content
cannot be checked. The reader reports it, and the anonymized PDF is refused for that
document until the user runs OCR (Hajde Ano does not do OCR itself). Text that exists only
in images next to an OCR layer (stamps, signatures, handwriting, logos) cannot be found
either; the review shows a permanent warning for PDFs that contain images.

## PDF output: the anonymized PDF

Library: **PdfPig** again, for reading and for writing: its object model (tokens),
content-stream parser and token writer are public. The writer is our own small
serializer on top of them, so that we decide exactly which objects end up in the output
(see step 4). **SkiaSharp** (MIT, already shipped with the application through Avalonia)
decodes and encodes JPEG images. (PDFsharp was considered; its current versions are
AGPL-licensed.) All processing happens in memory; only the final file is written, to the
path the user chose.

For every replaced detection of a PDF document, the writer collects the glyphs of the
span (from the character map) and, per line, the area they occupy. Then, per page:

1. **Remove the glyphs from the content streams.** The content stream of the page (and
   of every form XObject it uses) is parsed into operations. Every text-showing
   operation (`Tj`, `TJ`, `'`, `"`) is matched with the glyphs PdfPig reports for it
   (by sequence number), and its string is split into character codes using the
   font's own code lengths (one or two bytes, or per the CMap of composite fonts).
   The codes of removed glyphs are deleted and replaced by an equivalent positioning
   number in a `TJ` array, so that every remaining glyph stays exactly where it was.
   A form XObject that needs changes is copied for that page, so other pages that use
   it are not affected. If the codes and glyphs do not match one to one, the document
   is refused (never left partially anonymized).
2. **Erase the pixels in images.** For every image drawn on the page (image XObjects and
   inline images) the writer computes where the image lies on the page (from the
   transformation matrix at the time it is drawn) and erases each removed area, padded
   slightly, in the image's own pixels: white for gray, RGB and CMYK images, "not
   painted" for stencil masks, the entry closest to white for indexed images; the
   corresponding area of a soft mask is cleared, too. The image is then re-encoded
   (Flate for lossless images, JPEG for JPEG images). Supported encodings: uncompressed,
   Flate, LZW, RunLength, ASCII hex/85, CCITT fax and JPEG (DCT). An image in another
   encoding (JBIG2, JPEG 2000) that overlaps a removed area makes the document fail
   with a clear message; it is never left as it is.
   The erased copy replaces the original in the page's resources: the resources of
   the written page (and of changed forms) keep only the images and forms that its
   content still draws, so the original is not stored in the file (a page draws the
   copy, but tools that extract all images would find an original left in the
   resources). After writing, the anonymizer checks that no original image or form that
   was replaced is anywhere in the output, unless another page still draws it unchanged.
3. **Write the placeholder.** For each removed span, the placeholder is drawn as normal,
   visible black text where the span started on its line: Helvetica (a standard PDF font,
   no embedding needed; placeholders are ASCII), the font size of the removed text. A
   placeholder is often longer than the value ("Mia" becomes "[PERSON_2_FIRST]"): it may
   use the space after the value up to the next text that stays on the line or the next
   placeholder (less a word gap), but never into the gutter before another column;
   adjacent values share their room (placeholders one after another); a placeholder
   shorter than its value is stretched over it (a gap would read as a space or a column
   break); if the room is not enough, it is compressed horizontally (down to 60 %) and
   then made smaller. It never overlaps other text: overlapping
   letters would garble the extracted text, and the check that every placeholder is in
   the output would refuse the file. A
   span that continues on another line gets its placeholder on the first line; the
   rest is removed. The placeholder is visible even when the original was invisible
   OCR text, because the original pixels underneath are gone and ChatGPT must be able to
   read it, either as text or from the image.
4. **Remove other places where private information hides.** The output is built from
   a whitelist rather than by deleting known hiding places: a new catalog and page tree,
   and per page only what is needed to draw it (media box, crop box, rotation,
   resources, contents) plus the objects these refer to. Everything else of the source is
   never copied, in particular: the document information
   dictionary and the XMP metadata, all annotations (comments, links, form fields) and
   the interactive form, outlines (bookmarks), named destinations, embedded files,
   JavaScript and actions, the structure tree (tagged PDF, which may repeat the text as
   `/ActualText` or `/Alt`), `/ActualText`, `/Alt` and `/E` in marked content,
   page thumbnails, page piece info and page labels. The document is written completely
   anew: previous revisions (incremental updates) and objects no longer used are not
   copied. The output is not encrypted.
5. **Verify.** Before the file is written, the result is checked with an independent
   reader pass: the output is opened again with PdfPig and
   * no original value of a replaced detection occurs in the extracted text, nor
     (case- and whitespace-insensitive) in any decompressed stream or string of the file;
   * every expected placeholder occurs in the extracted text, at its position;
   * no glyph remains in a removed area.
   If any check fails, nothing is written and the user gets an error.

Known limitations, stated in the README: text drawn as vector outlines (no glyphs) and
text in images that the OCR layer does not cover are not detected; vertical writing is
not supported; JBIG2 and JPEG 2000 images under a removed area are refused.

**Vertical text in OCR layers.** OCR often fails on text printed upwards (e.g. a code
along the edge of the page) and stores it as a column of short horizontal pieces. A
replaced value that is such a piece (narrow, other short pieces stacked right above or
below, no room for a horizontal placeholder before the edge of the page) gets an upright
placeholder running upwards, as wide as the column, limited to the column and to the next
text in it. Printed text that the OCR did not see at all is not in the text layer and
cannot be found.

**QR codes and barcodes.** Codes on a page often hold the address or a customer number,
and on a scan they are pixels, not text. The pages are drawn (PDFium, 150 dpi, without
annotations) and searched without decoding (`CodeFinder`): a 2D code is a compact block of
dense black-and-white texture without a blank row or column (text has blank rows between
its lines) and with enough changes per row (a solid box has hardly any); a barcode is a
block of parallel bars. The search runs with cells of 1.4 mm and, for codes with large
modules, 2.8 mm; a find with the large cells only counts if it can be decoded (logos are
dense too). Each code is then decoded from a 300 dpi crop (ZXing.Net) for *Copy*; codes on
scans are often too damaged, and are erased all the same. The codes are erased like the
pixels under replaced text, and the anonymized PDF is searched again: a code that is
still there (drawn as vector graphics, not an image) is refused, and the user can leave
it in the PDF (*Remove*).

## Storage

The documents of a case are stored in the session folder, next to the case file:

* `cases/<id>.json` / `.case`: the case as today; `Draft` is replaced by a list of
  documents (id, display name, kind, order; for a text document its text). Old case
  files with a `draft` are migrated to a single text document.
* `cases/<id>/<document-id>.pdf` (unencrypted session) or `.pdf.enc` (encrypted session,
  AES-256-GCM with the case key, like the case file): the original PDF. Deleting a
  document or the case deletes its files.

The extracted text of a PDF is not stored; it is recomputed from the PDF.

The **review in progress** is saved in the case file as well (`review`): the review's
dictionary, the ids of the entities that existed before it, whether it was exported,
and per document its id, the SHA-256 of the text the detections refer to, the
detections with their decisions, and the warnings. It is saved at most every 5 seconds
when it changed (5 seconds after the first unsaved change), right after a detection, when the case is switched, and when the session or the
program is closed. Opening a case restores it, so that nothing has to be detected again;
if a document changed since (another hash, another list of documents), the review does
not fit any more and the user is asked to detect again.

Every file is written **atomically** (`AtomicFile`): into a temporary file with a unique
name next to the target, flushed to the disk, then renamed over the target. A crash, a
full disk or a second window leaves the old or the new file, never a mix. Left-over
temporary files are removed when the session is opened. The same goes for the settings
and the exports (an export into a folder never overwrites a file).

## GUI

* **Input** becomes the list of documents of the case: *Add text* (paste or type),
  *Add files…* (several at once: `.txt`, `.md`, `.pdf`), remove, reorder. Selecting a
  text document shows its editable text; selecting a PDF shows its extracted text,
  read-only, with the number of pages and warnings (pages without text, images). The
  button *Detect private information* runs on all documents.
* **Review** shows a document selector above the side-by-side view and one shared
  entity list. A PDF is shown as pages, drawn with PDFium (in memory, in-process, the
  build without JavaScript): the detections are marked on the original in the colours of
  the text, and the other side shows the anonymized PDF exactly as it would be saved
  (made again in the background after each decision), with its placeholders marked. A
  switch shows the text instead (for selecting by hand). Double-clicking an entity jumps
  to its first occurrence; ‹ › go to the previous/next one from the cursor; clicking a
  mark on a page shows its entity in the list. Entity cards use the colours of the marks
  (green: will be anonymized; orange: undecided; no fill: kept in clear); the decision is
  a pair of radio buttons, *Anonymize* and *Keep in clear*, neither chosen while it is
  open. *‹ Previous* / *Next ›* select the previous/next undecided entity from the
  selected one (wrapping) and show it. A right-click on the original pages offers *Copy*
  (the marked or selected text, to the clipboard) and *Remove* (that one occurrence of a
  mark leaves its document: orthogonal to the decision about the entity). Text can be selected on the original pages by dragging (it
  snaps to whole words) and anonymized like a selection in the text. Detecting again
  replaces the review, so it asks first (decisions reach the case only on export).
* While a detection runs, the documents of the case cannot change (no adding, removing,
  moving or typing; no switching or deleting the case): the detection works on the texts
  as they were when it started, and its result must match the case. Export after the confirmation: *Copy anonymized text* (the selected
  document), *Save anonymized PDF…* (the selected PDF document) and *Save all
  anonymized…* (a folder: every text as `.txt`, every PDF as `.pdf`, with neutral names
  such as `document-1-anonymized.pdf`, since original file names often contain names;
  if a file exists already, nothing is written and the user is asked to choose another
  folder). The decisions are committed to the case at the first export of a review.
* **Restore** is unchanged (text and `.docx`).

## CLI

* `pdf-text FILE.pdf`: print the reconstructed text with line structure (for checking
  the reader on synthetic PDFs).
* `anonymize … FILE…`: accepts several files (text and PDF) as one collection;
  `--output-dir DIR` writes every anonymized document there (texts as `.txt`, PDFs as
  `.pdf`).

## Testing

Synthetic PDFs are generated by the tests (no real documents), covering: born-digital
text with simple and composite (two-byte) fonts, kerning in `TJ` arrays, character and
word spacing, horizontal scaling, rotated pages and text, two columns, form XObjects
used on several pages, and OCR-like documents (a scanned image with an invisible text
layer positioned word by word, without spaces and in shuffled order; gray, RGB, bitonal
CCITT and JPEG images).

Every anonymized-PDF test checks that the **original text is really gone and the
placeholder is really there**, not merely painted over:

* the original values occur nowhere in the output: not in the extracted text, not in
  any decompressed stream, string or metadata of the file;
* the extracted text contains the placeholders where the values were;
* the glyphs that were not replaced are still at their original positions;
* in scans, the pixels of the removed areas are white in the decoded output image, and
  pixels outside them are unchanged;
* metadata, annotations, outlines, attachments and the structure tree are gone.

Reader tests check the line reconstruction: shuffled word order, missing spaces,
columns, rotations, skewed baselines and duplicated glyphs. Collection tests check that
an entity found in one document gets the same placeholder in all of them and is
replaced in a document where the model alone missed it.
