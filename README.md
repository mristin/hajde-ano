# Hajde Ano

**Anonymize private case descriptions locally before you paste them into ChatGPT, and restore the names afterwards.
Fully offline.**

Hajde Ano is a desktop application for Windows, macOS and Linux.
It finds names, organizations, addresses, IBANs, case numbers and other private information in texts and PDFs, using a small built-in model together with deterministic patterns.
Nothing needs to be downloaded or installed: unpack the application and start it.
It replaces them with consistent placeholders such as `[PERSON_1]` or `[ORG_2_ABBR]`.
You then send only the reviewed, anonymized texts and PDFs to an online AI service.
In an anonymized PDF, the private information is really removed (not just covered) and the placeholders are written in its place.
When the answer comes back, Hajde Ano puts the original values back in.

No private text, name or mapping ever leaves your computer.

![Review of a PDF invoice: the detections are marked on the original page, next to the anonymized PDF exactly as it will be saved; the QR code of the payment slip is marked green and erased](docs/screenshots/review.png)

*All screenshots show a fictional case (a fee dispute with a music school), made up for this README: a call note as text and an invoice and a reminder as PDFs.*

## How it works

1. **Session.** On start, create a new session in an empty folder, open an existing session folder, or pick one of the recent sessions.
   All cases of the session are stored in that folder.
   A new session can optionally be encrypted with a password, which is then asked for whenever the session is opened.

   ![Start screen: create or open a session, or pick one of the recent sessions](docs/screenshots/sessions.png)

2. **Cases.** Create a case, for example one per client.
   Each case has its own dictionary of entities, so the same person gets the same placeholder in every document of that case.
3. **Input.** A case holds one or more documents: paste or type a text (*Add text*), or open `.pdf`, `.txt` and `.md` files (*Add files…*, several at once).
   Then click *Detect private information*: all documents of the case are checked together, so a name found in one document is anonymized in all of them, with the same placeholder.
   For a PDF, the text is read from the PDF itself (born-digital PDFs and scans with an OCR text layer); scanned pages without a text layer are reported, since they cannot be checked.

   In the example, a call note (`Gesprächsnotiz.txt`), an invoice (`Rechnung RG-2024-5531.pdf`) and a reminder (`Mahnung.pdf`) were opened at once.

   ![Input: the three documents of the case (a text and two PDFs), with the pages of the selected invoice](docs/screenshots/input.png)

4. **Detection** runs completely on your computer:
   * regular expressions for structured data (e-mail, phone, IBAN with checksum, AHV number, dates, amounts, Swiss addresses, debt-collection and court references),
   * the built-in model for contextual information (names, organizations, authorities, courts, nationalities, …): a multilingual token-classification model, trained on thousands of synthetic Swiss case notes in German, French, Italian and English, which checks a page in about a second on an ordinary laptop,
   * the case dictionary, including fuzzy matching of misspelled names,
   * a second model pass over the anonymized text to catch leftovers.

   Every name the model finds is replaced everywhere in the text.
   All replacements are done deterministically by the application, never by the model.
5. **Review.** Original and anonymized text appear side by side; with several documents, you choose the document to show, and every decision applies to all documents of the case.
   A PDF is shown as pages: the detected names are marked on the original, and next to it you see the anonymized PDF exactly as it will be saved, with the placeholders marked (switch to *Text* to select something by hand).
   Double-click an entity in the list to jump to its first occurrence, and use ‹ › to go to the previous or next one; *‹ Previous* and *Next ›* above the list go through the entities that still need a decision, and the badge above them shows how many are left (orange; green when all are decided).
   Right-click a mark on a PDF page to *Copy* its text or *Remove* that one occurrence (it then stays as it is there, while the entity's other occurrences keep their decision).
   QR codes, Data Matrix codes and barcodes on the pages are found too (they often hold the address or a customer number) and are erased in the anonymized PDF; they are marked green. Right-click one to *Copy* its content (if it can be read) or *Remove* it to leave it in the PDF.
   The review is saved with the case as you go: when you open the case again (even after a crash), it is back without detecting again.
   To anonymize something that was not found, select it in the text or drag over it on the PDF page (the selection snaps to whole words), choose the category and click *Anonymize selection*.
   Detecting again replaces the review; the app asks first, because decisions reach the case only when you copy or save the anonymized text.
   The colours are the same in the text, on the PDF pages and on the entity cards: green will be anonymized, orange is uncertain and must be decided (choose *Anonymize* or *Keep in clear*, or change the category), and what is kept in clear has no fill.
   You can select any text to anonymize it manually.
   Exporting is only possible after you confirm the review: *Copy anonymized text*, *Save anonymized PDF…* (for a PDF) or *Save all anonymized…* (every document of the case into a folder, with neutral file names such as `document-1-anonymized.pdf`).
   If you click the copy button too early, it tells you what is still missing.
   The screenshot at the top shows the invoice; below is the call note of the same case.
   Jonas Brändli is `[PERSON_1]` in the note, on the invoice, on its payment slip and in the reminder (*5× in 3 doc.*).

   ![Review of a text document: original and anonymized text side by side, with the same placeholders as in the PDFs](docs/screenshots/review-text.png)
6. **Restore.** Paste the AI's answer, or open it as a text, Markdown or Word file (`.docx`).
   Known placeholders are replaced by the original values.
   Unknown or modified placeholders (e.g. `[PERSON 1]`) are reported, never guessed.
   A Word document is restored into a copy that keeps its formatting, including headers, footers and footnotes (*Save restored Word document…*).
   In the example, the AI drafted an objection to the invoice as a Word document (`Einsprache.docx`); the names, the address, the amounts and the IBAN come back, and `[EMAIL 1]`, which the AI changed, is flagged.

   ![Restore: a Word answer of the AI with its placeholders replaced by the original values; a modified placeholder is flagged](docs/screenshots/restore.png)

7. **Entities.** The *Entities* tab lists the dictionary of the case.
   You can correct values, add aliases and other spellings, or add entities by hand, so that they are found in the next documents of the case.

   ![Entities: the dictionary of the case with placeholders, values and aliases](docs/screenshots/entities.png)

Placeholders are stable and human-readable:

| Original | Placeholder |
|---|---|
| Anna Müller | `[PERSON_1]` |
| Anna | `[PERSON_1_FIRST]` |
| Frau Müller | `Frau [PERSON_1_LAST]` |
| Müller (shared by several persons) | `[FAMILY_1]` (flagged for review) |
| Stiftung Beispiel / Beispiel | `[ORG_1]` / `[ORG_1_SHORT]` |
| Sozialversicherungsanstalt (SVA) | `[AGENCY_1]` (`[AGENCY_1_ABBR]`) |
| CHF 4'500.– | `[AMOUNT_1]` |
| Betreibung Nr. 2024-118734 | `Betreibung Nr. [CASE_ID_1]` |

In *strict privacy mode* (the default), indirect identifiers such as dates, amounts, nationalities and places are replaced as well.

## Installation

1. Download the package for your system from the [releases](https://github.com/mristin/hajde-ano/releases):
   * Windows: `HajdeAno-<version>-win-x64.zip` (or `win-arm64`).
     Unzip and run `HajdeAno.exe`.
   * macOS: `HajdeAno-<version>-osx-arm64.zip` (Apple Silicon) or `osx-x64` (Intel).
     Unzip and move `Hajde Ano.app` to *Applications*.
   * Linux: `HajdeAno-<version>-linux-x64.tar.gz`.
     Extract and run `HajdeAno/HajdeAno`.
     To get Hajde Ano with its icon in the application menu and the dock, run `HajdeAno/install-desktop-entry.sh` once (it only writes to your home directory; `--uninstall` removes the entry again).

   The packages are self-contained and include the model: you do **not** need to download a model, nor install .NET or Python.

### macOS notes

The macOS packages are signed with a Developer ID and notarized by Apple, so the app opens without warnings.

macOS 12 or newer is required.

## Hardware

Any computer from the last ten years with 4 GB RAM is enough.
No GPU is required.
The built-in model takes about 120 MB of disk space and less than 400 MB of memory, and checks a page in about a second on a 2016 laptop (see [docs/benchmarks.md](docs/benchmarks.md)).

## Privacy

* No network access at all: no cloud APIs, no telemetry, no update checks, no model downloads, no local HTTP server, no external processes.
* Cases are stored in the session folder you choose: the case name, the mappings between original values and placeholders, and the documents you are working on (texts saved automatically, PDFs copied into the session).
  In an **encrypted session**, each case file and each PDF is encrypted with AES-256-GCM, using a key derived from your password (PBKDF2-HMAC-SHA256, 600 000 iterations); the key is only kept in memory while the session is open.
  In an **unencrypted session**, the cases are plain JSON; choose a folder only you can access, ideally on an encrypted disk (BitLocker, FileVault, LUKS).
* Only *Save as…* writes the text to a file outside the session.
  Deleting a case deletes its files.
* No logging of texts, names or mappings.
* Only the texts and PDFs you approved on the *Review* screen are ever exported (clipboard, or the files you choose).
* An anonymized PDF is rebuilt from the original: the glyphs of a replaced value are deleted from the page content, image pixels under it are painted over in the image data, and metadata, annotations, bookmarks, attachments, form fields, scripts and hidden text alternatives are left out.
  Before it is saved, the result is read again and refused if a replaced value can still be found in it.
  The restored answer contains the original names; it is copied or saved (restored Word document) only when you ask for it.

See [docs/privacy-architecture.md](docs/privacy-architecture.md) for details.

> **PDF limits.** Scanned pages without an OCR text layer cannot be checked; a PDF with such pages is refused for anonymization.
> Text drawn as vector outlines, and text that only appears inside images (e.g. a stamp or a signature), is not seen as text and therefore not checked: look at the anonymized PDF before you share it.
> A PDF whose replaced values lie over images that cannot be edited safely (JBIG2, JPEG 2000, CMYK JPEG, inline images) is refused rather than exported with private information left in.

> **No model can guarantee complete anonymization.**
> Hajde Ano is tuned for recall (it prefers to flag too much over missing a name), but you must always read the anonymized text before you share it.

## Command-line tool

For development and evaluation there is also a CLI (`src/HajdeAno.Cli`).
Use it only with synthetic data:

```sh
dotnet run --project src/HajdeAno.Cli -- extract case.txt
dotnet run --project src/HajdeAno.Cli -- anonymize --save-dictionary case.dict case.txt
dotnet run --project src/HajdeAno.Cli -- anonymize --output-dir out --save-dictionary case.dict note.txt invoice.pdf reminder.pdf
dotnet run --project src/HajdeAno.Cli -- pdf-text letter.pdf
dotnet run --project src/HajdeAno.Cli -- restore --dictionary case.dict answer.txt
dotnet run --project src/HajdeAno.Cli -- evaluate
```

The dictionary file is JSON and maps names to placeholders, so keep it private.

The built-in model is trained with `dev/train_ner.py` on the synthetic cases in `tests/data/training_cases`; see [CONTRIBUTING.md](CONTRIBUTING.md).

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for building from source, tests, the pre-commit script and releases.

## License

MIT, see [LICENSE](LICENSE).
The built-in model is fine-tuned from Multilingual MiniLMv2 (Microsoft) and uses the XLM-RoBERTa tokenizer (Facebook), both MIT-licensed; see [src/HajdeAno.Ner/Model/NOTICE.txt](src/HajdeAno.Ner/Model/NOTICE.txt).
[ONNX Runtime](https://onnxruntime.ai/), [Microsoft.ML.Tokenizers](https://github.com/dotnet/machinelearning), [Avalonia](https://avaloniaui.net/) and [SkiaSharp](https://github.com/mono/SkiaSharp) are MIT-licensed.
[PdfPig](https://github.com/UglyToad/PdfPig), used to read and write PDFs, is licensed under the Apache License 2.0.
[ZXing.Net](https://github.com/micjahn/ZXing.Net), used to read QR codes and barcodes, is licensed under the Apache License 2.0.
[PDFium](https://pdfium.googlesource.com/pdfium/), which draws the PDF pages in the previews, is BSD-3-Clause-licensed; the binaries come from [pdfium-binaries](https://github.com/bblanchon/pdfium-binaries) (Apache License 2.0), in the build without JavaScript.
