# Contributing

Thank you for helping to improve Hajde Ano!

> **Never use real case descriptions while developing or testing,** neither in this
> repository nor in conversations with online services (ChatGPT, Claude, …). Only use
> synthetic data such as the cases in `tests/data/cases/`. Files like `example-case.txt`
> are git-ignored for a reason.

## Repository layout

```
src/
  HajdeAno.Core/     Detection (regex, LLM orchestration, merging), placeholders,
                     case dictionary, restoration, session storage, evaluation
  HajdeAno.Ner/      The built-in detection model (ONNX Runtime) and its files
                     in Model/ (model.onnx in Git LFS)
  HajdeAno.App/      Avalonia desktop application (MVVM)
  HajdeAno.Cli/      Developer CLI: extract, anonymize, restore, evaluate
tests/
  HajdeAno.Core.Tests/  Unit tests (no model needed)
  HajdeAno.Ner.Tests/   Tests of the built-in model and its span logic
  data/cases/           Synthetic, annotated case descriptions (test set)
  data/training_cases/  Synthetic, annotated cases for training a detector
dev/
  continuous_integration/  precommit.py, check_offline.py, ruff.toml
  screenshots/             Headless renderer for the README screenshots
  assets/                  Icon generator
  build.py                 Build, test and run with all telemetry turned off
  dotnet_env.py            The telemetry opt-outs shared by all dev scripts
  publish.py               Publish and package for Windows, macOS and Linux
  make_screenshots.py      Render and optimize the README screenshots
  add_spans.py             Validate annotated cases and add character-offset spans
  augment_swiss_spelling.py  Add copies with names in Swiss spelling
  train_ner.py             Train, export and evaluate the built-in model
docs/                      Privacy architecture, benchmarks, screenshots
```

See [DESIGN.md](DESIGN.md) for the original requirements.

## Prerequisites

* [.NET SDK 10](https://dotnet.microsoft.com/download) (see `global.json`)
* Python 3.10+ for the development scripts:
  `python3 -m pip install -r dev/requirements.txt`
* [Git LFS](https://git-lfs.com/) for the built-in model and the images. After cloning, run
  `git lfs install && git lfs pull`.

## Build and run

```sh
python3 dev/build.py build
python3 dev/build.py run
```

The built-in model needs no download.

### No telemetry, also not while building

Avalonia pulls in `Avalonia.BuildServices`, which sends anonymous **build** statistics to
Avalonia's servers unless `AVALONIA_TELEMETRY_OPTOUT=1` is set; the .NET SDK has its own
telemetry (`DOTNET_CLI_TELEMETRY_OPTOUT=1`). Neither is part of the application, but we
turn both off everywhere, so that it can never be forgotten:

* `Directory.Build.targets` replaces Avalonia's `AvaloniaStats` target with an empty one,
  so that **every** build (command line, IDE, CI) skips it, even without the environment
  variable. `check-offline` fails if this override is removed.
* `dev/build.py` (build, test, run, cli or any other `dotnet` command), `precommit.py`,
  `publish.py` and `make_screenshots.py` set both opt-outs (`dev/dotnet_env.py`), and so
  do the GitHub workflows.

Prefer `python3 dev/build.py ...` over calling `dotnet` directly. If you do call `dotnet`
yourself (or use an IDE), export the variables in your shell profile as well:

```sh
export DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1
```

Set `HAJDE_ANO_DATA_DIR` to use a separate settings folder (and list of recent sessions)
during development. Sessions themselves live in whatever folder you pick in the app.

## Pre-commit checks

Run all checks before committing:

```sh
python3 dev/continuous_integration/precommit.py
```

To let the tools fix what they can:

```sh
python3 dev/continuous_integration/precommit.py --overwrite
```

The steps (select them with `--select` or skip them with `--skip`):

| Step | C# | Python |
|---|---|---|
| `reformat-csharp` / `reformat-python` | [CSharpier](https://csharpier.com/) (dotnet local tool) | [black](https://black.readthedocs.io/) |
| `lint-csharp` / `lint-python` | Roslyn analyzers and code style in the build (`-warnaserror`); with `--overwrite`, `dotnet format` applies fixes first | [ruff](https://docs.astral.sh/ruff/) (`--fix` with `--overwrite`) |
| `mypy` | | mypy `--strict` |
| `check-offline` | Fails if `src/` uses network, process, telemetry or logging APIs | |
| `test` | `dotnet test` (unit tests and tests with the built-in model) | |

### Is there a fast linter for C#?

There is no single standalone tool like ruff for C#. The fastest setup we found:

* **Formatting: CSharpier.** It's opinionated and very fast (about 1–2 s for the whole
  repository), similar to black.
* **Linting: the Roslyn analyzers that ship with the .NET SDK,** enabled via
  `AnalysisLevel` and `EnforceCodeStyleInBuild` in `Directory.Build.props` and tuned in
  `.editorconfig`. They run as part of an incremental `dotnet build`, so linting costs
  only a few seconds beyond the build itself.
* `dotnet format` can apply many fixes automatically, but it reloads the whole solution
  and is slow, so the pre-commit script only runs it with `--overwrite`.
* JetBrains InspectCode and SonarAnalyzer are more thorough but considerably slower.

## Tests

```sh
python3 dev/build.py test
```

* `HajdeAno.Core.Tests` cover regex detection, overlapping spans, placeholder
  consistency across documents, exact round-trip restoration, invalid and truncated LLM
  JSON, hallucinated entities, unknown and malformed placeholders, chunking of long
  documents, restoring Word documents (placeholders split over formatting runs,
  headers, footers, notes, title), session storage (layout, empty-folder check, damaged
  session and case files, deletion, leftover temporary files; for encrypted sessions:
  wrong and missing passwords, no plaintext on disk, tampered and swapped case files,
  bounded iteration counts) and
  the synthetic cases with an oracle detector.
* `HajdeAno.Ner.Tests` run the built-in model through ONNX Runtime (native loading,
  tokenization offsets, windows over long texts) and test its span logic.
* `HajdeAno.App.Tests` drive the real window and view models headlessly (Avalonia
  Headless): the session picker creates, opens and lists sessions (refusing non-empty
  and non-session folders, marking moved ones, checking new passwords, asking for the
  password of an encrypted session), an encrypted session keeps no plaintext on disk, the text survives closing and
  restarting the program, each case keeps its
  own text, deleting a case deletes its text, New/Open ask before replacing text,
  autosave only writes changed text, a detection result can never end up in another
  case, selecting text with the mouse and clicking "Anonymize selection" works,
  clicking the disabled copy button explains why, and answers are restored from Word
  and text files.

### Evaluating detection quality

```sh
python3 dev/build.py cli --configuration Release -- evaluate --report report.md
```

This measures recall per category of the built-in model on `tests/data/cases/`, plus run time and peak memory.
Add `--patterns-only` to evaluate the patterns alone.
Add new synthetic cases as JSON files there. Each `expected` entry must occur verbatim in
a document (a unit test checks this). Record notable results in
[docs/benchmarks.md](docs/benchmarks.md).

Besides the six hand-picked cases, `tests/data/cases/` holds 2000 test cases (`test-*.json`): 1000 mostly in German and French, 500 in English (`test-en-*`) and 500 in Spanish (`test-es-*`).
`tests/data/training_cases/` holds 5000 training cases (`train-*.json`), among them 1000 in English (`train-en-*`) and 1000 in Spanish (`train-es-*`).
Each case was written individually, not from templates.
They are labour-law and tenancy disputes in gastronomy, logistics and cleaning, written as advice notes, letters, court submissions, e-mails and chats, mostly in German and partly in French.
The training groups `f` to `j` also cover social insurance, temporary staffing agencies, debt collection and court procedures, and migration permits tied to the job.
The groups `k` to `o` cover accidents and illness, maternity, harassment, apprentices, construction, seasonal, care and domestic work, couriers, working time, holidays, dismissal, references, and tenancy deposits, defects, evictions and service charges, with more families, couples, French and Italian.
The English and Spanish cases are written by or for people who do not speak a Swiss national language; they keep Swiss names of authorities, courts and places, and cover the same topics plus rental disputes, discrimination, naturalisation and employer insolvency.
No person and no invented company appears in both sets, so the test set measures generalization rather than memorization.
For every case with foreign diacritics in a name, a copy `*-ch.json` has the names written as a Swiss person would write them (e.g. "Brkljacic" for "Brkljačić").

Annotation conventions: amounts only with a currency, no bare years or bare month names, FAMILY is the surname alone, without "Familie", "Ehepaar", "Eheleute", "Brüder", "Schwestern", "famille", "family", "familia" or "matrimonio", all-capital short names are ORG_ABBREVIATION, conciliation authorities (Schlichtungsbehörde, autorité de conciliation) are GOVERNMENT_AGENCY.
Every case also has `spans`: per document, the character offsets and type of each annotated value, for training token-level models.
After editing cases, validate them and refresh the spans and the Swiss-spelling copies:

```sh
python3 dev/augment_swiss_spelling.py --glob 'test-*.json' tests/data/cases
python3 dev/augment_swiss_spelling.py --glob 'train-*.json' tests/data/training_cases
python3 dev/add_spans.py --glob 'test-*.json' tests/data/cases
python3 dev/add_spans.py --glob 'train-*.json' tests/data/training_cases
```

The default `evaluate` runs on all of `tests/data/cases/`.
It takes a few minutes; use `--data` with a smaller folder for quick runs.

### Training the built-in model

`dev/train_ner.py` fine-tunes the multilingual encoder on the training cases, exports it to ONNX and quantizes it to int8.
It needs PyTorch, Transformers and ONNX Runtime, which are not part of `dev/requirements.txt` since they are large.
Install them in a separate virtual environment, with the CPU build of PyTorch.
ONNX Runtime 1.23.2, the version the application also uses, has no packages for Python 3.14, so use Python 3.12 (here with [uv](https://docs.astral.sh/uv/)):

```sh
uv venv --seed --python 3.12 ~/.cache/hajde-ano/venv
. ~/.cache/hajde-ano/venv/bin/activate
pip install --index-url https://download.pytorch.org/whl/cpu torch==2.14.1
pip install transformers==5.20.2 accelerate onnx onnxruntime==1.23.2 sentencepiece protobuf
```

Keep the virtual environment out of `/tmp`, which a reboot clears.
The training cases are plain JSON files, so a clone without Git LFS is enough for training.

Training runs on the CPU and takes a few hours (about 7 s per step on two cores of a laptop, 4335 steps for 5000 cases and 5 epochs):

```sh
python3 dev/train_ner.py train --base nreimers/mMiniLMv2-L12-H384-distilled-from-XLMR-Large --out models/ner --epochs 5 --learning-rate 1e-4
python3 dev/train_ner.py export --model models/ner
```

The training saves a checkpoint to `models/ner/checkpoints/` every 100 steps (`--save-steps`).
If the training is interrupted, run the same `train` command again and it resumes from the latest checkpoint.
A checkpoint takes about 1.4 GB, and while the next one is saved there are briefly two of them, so keep about 3 GB free.
Delete `models/ner/checkpoints/` to start from scratch.
Once the model is exported, the checkpoints are no longer needed; delete them as well.

To keep a laptop usable while it trains, pin the training to two cores at the lowest priority:

```sh
OMP_NUM_THREADS=2 MKL_NUM_THREADS=2 taskset -c 0,2 nice -n 19 python3 dev/train_ner.py train ...
```

Only `models/ner/model.onnx` (about 113 MB) is needed afterwards, so you can train on another machine and copy that file back.

Evaluate the model per language with the model alone (without patterns and second pass) and compare it with the current model:

```sh
python3 dev/train_ner.py evaluate --model models/ner --glob 'test-en-*.json' --thresholds 0.15
python3 dev/train_ner.py evaluate --model models/ner --glob 'test-es-*.json' --thresholds 0.15
python3 dev/train_ner.py evaluate --model models/ner --glob 'test-[a-e]-*.json' --thresholds 0.15
```

The current model (trained on 5000 cases) reaches, with the model alone:

| Test cases | Recall, all | Recall, contextual | False flags |
|---|---:|---:|---:|
| English (`test-en-*`) | 99.16 % | 98.99 % | 1.50 % |
| Spanish (`test-es-*`) | 99.33 % | 99.16 % | 1.69 % |
| German and French (`test-[a-e]-*`) | 98.93 % | 98.52 % | 1.44 % |

If the new model is better, replace the built-in one:

```sh
cp models/ner/model.onnx src/HajdeAno.Ner/Model/model.onnx
```

Then run `evaluate` of the CLI, which uses the same model through the C# pipeline, and record the result in [docs/benchmarks.md](docs/benchmarks.md).

## Screenshots

```sh
python3 dev/make_screenshots.py
```

This renders the real views headlessly (Avalonia + Skia) with the fictional case
`tests/data/cases/06-musikschule.json` and a scripted detector. It needs no model. The
other documents of the case (an invoice with a QR payment slip and a reminder as PDFs,
and the AI's answer as a Word document) are generated by
`dev/screenshots/SyntheticDocuments.cs`; never use real documents for screenshots. The
images are quantized to keep them small and are stored with Git LFS.

## Publishing

```sh
python3 dev/publish.py --rid win-x64 osx-arm64 linux-x64 --version 1.2.3 --self-test
```

* Publishes self-contained, single-file executables (`PublishSingleFile`,
  `IncludeNativeLibrariesForSelfExtract`, no trimming).
* The model files stay next to the executable in `ner/` (in `Contents/Resources/ner/`
  of the macOS bundle), outside the single-file bundle.
* `--self-test` runs the *published* executable with the built-in model. This verifies
  that the native libraries load from the package.
* macOS bundles (`Hajde Ano.app`) are ad-hoc signed when built on macOS. The release
  workflow then signs them with the Developer ID and notarizes them (see the job
  `notarize`).

### Releases

Create a release on GitHub (e.g. tag `v0.1.0`). The
[release workflow](.github/workflows/release.yml) builds, tests and self-tests the
packages for Linux (x64), Windows (x64, ARM64) and macOS (ARM64, x64) and attaches them to
the release, including the built-in model.

## Coding guidelines

* No network, telemetry, logging, crash reporting or plaintext temporary files in `src/`
  (enforced by `check-offline`). Never put private text into exception messages or UI
  error messages. Unexpected errors show only their type; the crash handler in
  `Program.cs` exits without printing details or writing a core dump.
* Case data, mappings and drafts are written only through `Session` (atomic, into the
  session folder the user chose, encrypted if the session is). Never write them anywhere
  else.
* Keep all text replacement deterministic and in C#. The model only *reports* spans.
* Prefer recall over precision. Uncertain detections are flagged for review, not
  dropped.
