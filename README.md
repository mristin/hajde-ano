# Hajde Ano

**Anonymize private case descriptions locally before you paste them into ChatGPT, and restore the names afterwards.
Fully offline.**

Hajde Ano is a desktop application for Windows, macOS and Linux.
It finds names, organizations, addresses, IBANs, case numbers and other private information in texts, using a small built-in model together with deterministic patterns.
Nothing needs to be downloaded or installed: unpack the application and start it.
It replaces them with consistent placeholders such as `[PERSON_1]` or `[ORG_2_ABBR]`.
You then send only the reviewed, anonymized text to an online AI service.
When the answer comes back, Hajde Ano puts the original values back in.

No private text, name or mapping ever leaves your computer.

![Review: original and anonymized text side by side, with every detection highlighted](docs/screenshots/review.png)

## How it works

1. **Session.** On start, create a new session in an empty folder, open an existing session folder, or pick one of the recent sessions.
   All cases of the session are stored in that folder.
   A new session can optionally be encrypted with a password, which is then asked for whenever the session is opened.

   ![Start screen: create or open a session, or pick one of the recent sessions](docs/screenshots/sessions.png)

2. **Cases.** Create a case, for example one per client.
   Each case has its own dictionary of entities, so the same person gets the same placeholder in every document of that case.
3. **Input.** Paste the text or open a `.txt`/`.md` file, then click *Detect private information*.

   ![Input: the text of the case, with the local model shown below it](docs/screenshots/input.png)

4. **Detection** runs completely on your computer:
   * regular expressions for structured data (e-mail, phone, IBAN with checksum, AHV number, dates, amounts, Swiss addresses, debt-collection and court references),
   * the built-in model for contextual information (names, organizations, authorities, courts, nationalities, …): a multilingual token-classification model, trained on thousands of synthetic Swiss case notes in German, French, Italian and English, which checks a page in about a second on an ordinary laptop,
   * the case dictionary, including fuzzy matching of misspelled names,
   * a second model pass over the anonymized text to catch leftovers.

   Every name the model finds is replaced everywhere in the text.
   All replacements are done deterministically by the application, never by the model.
5. **Review.** Original and anonymized text appear side by side.
   Uncertain detections are highlighted in orange and must be decided: anonymize, keep, or change the category.
   You can select any text to anonymize it manually.
   Copying is only possible after you confirm the review.
   If you click the copy button too early, it tells you what is still missing.
   (See the screenshot at the top.)
6. **Restore.** Paste the AI's answer, or open it as a text, Markdown or Word file (`.docx`).
   Known placeholders are replaced by the original values.
   Unknown or modified placeholders (e.g. `[PERSON 1]`) are reported, never guessed.
   A Word document is restored into a copy that keeps its formatting, including headers, footers and footnotes.

   ![Restore: placeholders in the AI's answer are replaced by the original values; modified placeholders are flagged](docs/screenshots/restore.png)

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
* Cases are stored in the session folder you choose: the case name, the mappings between original values and placeholders, and the text you are working on (saved automatically).
  In an **encrypted session**, each case file is encrypted with AES-256-GCM, using a key derived from your password (PBKDF2-HMAC-SHA256, 600 000 iterations); the key is only kept in memory while the session is open.
  In an **unencrypted session**, the cases are plain JSON; choose a folder only you can access, ideally on an encrypted disk (BitLocker, FileVault, LUKS).
* Only *Save as…* writes the text to a file outside the session.
  Deleting a case deletes its file.
* No logging of texts, names or mappings.
* Only the text you approved on the *Review* screen is ever exported (clipboard).
  The restored answer contains the original names; it is copied or saved (restored Word document) only when you ask for it.

See [docs/privacy-architecture.md](docs/privacy-architecture.md) for details.

> **No model can guarantee complete anonymization.**
> Hajde Ano is tuned for recall (it prefers to flag too much over missing a name), but you must always read the anonymized text before you share it.

## Command-line tool

For development and evaluation there is also a CLI (`src/HajdeAno.Cli`).
Use it only with synthetic data:

```sh
dotnet run --project src/HajdeAno.Cli -- extract case.txt
dotnet run --project src/HajdeAno.Cli -- anonymize --save-dictionary case.dict case.txt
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
[ONNX Runtime](https://onnxruntime.ai/), [Microsoft.ML.Tokenizers](https://github.com/dotnet/machinelearning) and [Avalonia](https://avaloniaui.net/) are MIT-licensed.
