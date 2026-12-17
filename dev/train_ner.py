# ruff: noqa: PLC0415  (torch and transformers load lazily; evaluate needs neither torch nor training code)
"""
Fine-tune a multilingual encoder for token classification on the synthetic cases.

The model tags every token with a BIO label of a category (``B-PERSON``, ``I-PERSON``,
``O``, ...). It is exported to ONNX, quantized to int8 and evaluated with ONNX Runtime,
the same runtime the application uses, so the measured recall and speed are those of
the shipped file.

Requirements (not part of ``dev/requirements.txt``, since they are large)::

    pip install --index-url https://download.pytorch.org/whl/cpu torch
    pip install transformers accelerate onnx onnxruntime sentencepiece protobuf

Typical use::

    python3 dev/train_ner.py train --base FacebookAI/xlm-roberta-base --out models/ner-xlmr
    python3 dev/train_ner.py export --model models/ner-xlmr
    python3 dev/train_ner.py evaluate --model models/ner-xlmr --data tests/data/cases
"""

import argparse
import collections
import json
import pathlib
import random
import sys
import time
from typing import Any, Dict, Iterable, List, Sequence, Tuple

import numpy as np
import numpy.typing as npt

CATEGORIES = [
    "PERSON",
    "FAMILY",
    "ORGANIZATION",
    "ORG_ABBREVIATION",
    "GOVERNMENT_AGENCY",
    "COURT",
    "ADDRESS",
    "CITY",
    "POSTAL_CODE",
    "COUNTRY",
    "NATIONALITY",
    "PHONE",
    "EMAIL",
    "URL",
    "DATE",
    "DATE_OF_BIRTH",
    "AMOUNT",
    "IBAN",
    "CASE_NUMBER",
    "DEBT_COLLECTION_REF",
    "CUSTOMER_NUMBER",
    "SOCIAL_SECURITY_NUMBER",
    "PERMIT_NUMBER",
]

LABELS = ["O"] + [f"{p}-{c}" for c in CATEGORIES for p in ("B", "I")]
LABEL2ID = {label: i for i, label in enumerate(LABELS)}

#: Categories the deterministic patterns do not cover; the model is needed for these.
CONTEXTUAL = {
    "PERSON",
    "FAMILY",
    "ORGANIZATION",
    "ORG_ABBREVIATION",
    "GOVERNMENT_AGENCY",
    "COURT",
    "CITY",
    "COUNTRY",
    "NATIONALITY",
}

MAX_LENGTH = 512
STRIDE = 128

Span = Dict[str, Any]
Document = Tuple[str, str, List[Span]]  # (case name, text, gold spans)


def load_documents(directory: pathlib.Path, pattern: str) -> List[Document]:
    """Load every document of the matching cases with its gold spans."""
    documents: List[Document] = []
    for path in sorted(directory.glob(pattern)):
        case = json.loads(path.read_text(encoding="utf-8"))
        spans = case.get("spans")
        if spans is None:
            continue
        for text, doc_spans in zip(case["documents"], spans, strict=True):
            documents.append((case["name"], text, doc_spans))
    return documents


def case_group(name: str) -> str:
    """Return the name shared by a case and its Swiss-spelling copy."""
    return name[: -len("-ch")] if name.endswith("-ch") else name


def windows(tokenizer: Any, text: str) -> Any:
    """Tokenize ``text`` into overlapping windows with character offsets."""
    return tokenizer(
        text,
        max_length=MAX_LENGTH,
        stride=STRIDE,
        truncation=True,
        return_overflowing_tokens=True,
        return_offsets_mapping=True,
    )


def label_windows(
    tokenizer: Any, text: str, spans: Sequence[Span]
) -> List[Dict[str, List[int]]]:
    """Return training examples (one per window) with BIO labels for ``text``."""
    char_span = [-1] * len(text)
    for index, sp in enumerate(spans):
        for i in range(int(sp["start"]), int(sp["end"])):
            char_span[i] = index

    encoded = windows(tokenizer, text)
    examples = []
    for w in range(len(encoded["input_ids"])):
        labels = []
        previous = -1
        for token_start, end in encoded["offset_mapping"][w]:
            if token_start == end:
                labels.append(-100)
                previous = -1
                continue
            # NOTE: SentencePiece offsets may include a leading space; use the first
            # non-space character of the token.
            start = token_start
            while start < end - 1 and text[start].isspace():
                start += 1
            index = char_span[start]
            if index < 0:
                labels.append(LABEL2ID["O"])
            else:
                kind = spans[index]["type"]
                prefix = "I" if index == previous else "B"
                labels.append(LABEL2ID[f"{prefix}-{kind}"])
            previous = index
        examples.append(
            {
                "input_ids": encoded["input_ids"][w],
                "attention_mask": encoded["attention_mask"][w],
                "labels": labels,
            }
        )
    return examples


def train(args: argparse.Namespace) -> int:
    """Fine-tune the base model on the training cases and save it to ``--out``."""
    import torch
    from transformers import (
        AutoModelForTokenClassification,
        AutoTokenizer,
        DataCollatorForTokenClassification,
        Trainer,
        TrainingArguments,
    )

    torch.manual_seed(args.seed)
    random.seed(args.seed)

    documents = load_documents(pathlib.Path(args.data), "train-*.json")
    groups = sorted({case_group(name) for name, _, _ in documents})
    random.Random(args.seed).shuffle(groups)
    validation_groups = set(groups[: int(len(groups) * args.validation_share)])
    train_docs = [d for d in documents if case_group(d[0]) not in validation_groups]
    print(
        f"{len(train_docs)} training documents, "
        f"{len(documents) - len(train_docs)} held out for validation",
        file=sys.stderr,
    )

    tokenizer = AutoTokenizer.from_pretrained(args.base)
    examples = []
    for _, text, spans in train_docs:
        examples.extend(label_windows(tokenizer, text, spans))
    print(f"{len(examples)} training windows", file=sys.stderr)

    model = AutoModelForTokenClassification.from_pretrained(
        args.base,
        num_labels=len(LABELS),
        id2label=dict(enumerate(LABELS)),
        label2id=LABEL2ID,
        # NOTE: Some checkpoints are stored in float16, which transformers 5 keeps by
        # default. Float16 matrix products are emulated on most CPUs and make training
        # about 50 times slower.
        dtype=torch.float32,
    )

    out = pathlib.Path(args.out)
    training_args = TrainingArguments(
        output_dir=str(out / "checkpoints"),
        per_device_train_batch_size=args.batch_size,
        gradient_accumulation_steps=args.accumulation,
        learning_rate=args.learning_rate,
        num_train_epochs=args.epochs,
        warmup_steps=0.1,  # NOTE: A float is a share of all steps in transformers 5.
        weight_decay=0.01,
        lr_scheduler_type="linear",
        logging_steps=20,
        # NOTE: Training takes hours on two CPUs, so we keep the latest checkpoint
        # to resume after the laptop is turned off.
        save_strategy="steps",
        save_steps=args.save_steps,
        save_total_limit=1,
        report_to=[],
        seed=args.seed,
        use_cpu=True,
        dataloader_num_workers=0,
    )
    trainer = Trainer(
        model=model,
        args=training_args,
        train_dataset=examples,
        data_collator=DataCollatorForTokenClassification(tokenizer),
    )
    checkpoints = out / "checkpoints"
    resume = checkpoints.is_dir() and any(checkpoints.glob("checkpoint-*"))
    if resume:
        print(f"Resuming from the latest checkpoint in {checkpoints}", file=sys.stderr)
    started = time.monotonic()
    trainer.train(resume_from_checkpoint=True if resume else None)
    print(f"Training took {time.monotonic() - started:.0f} s", file=sys.stderr)

    model.save_pretrained(out)
    tokenizer.save_pretrained(out)
    (out / "validation_groups.json").write_text(
        json.dumps(sorted(validation_groups), indent=2), encoding="utf-8"
    )
    return 0


def export(args: argparse.Namespace) -> int:
    """Export the trained model to ONNX and quantize it to int8."""
    import torch
    from onnxruntime.quantization import QuantType, quant_pre_process, quantize_dynamic
    from transformers import AutoModelForTokenClassification

    directory = pathlib.Path(args.model)
    model = AutoModelForTokenClassification.from_pretrained(
        directory, dtype=torch.float32
    )
    model.eval()
    model.config.return_dict = False

    dummy = torch.ones((1, 16), dtype=torch.long)
    fp32 = directory / "model.fp32.onnx"
    torch.onnx.export(
        model,
        (dummy, dummy),
        str(fp32),
        input_names=["input_ids", "attention_mask"],
        output_names=["logits"],
        dynamic_axes={
            "input_ids": {0: "batch", 1: "sequence"},
            "attention_mask": {0: "batch", 1: "sequence"},
            "logits": {0: "batch", 1: "sequence"},
        },
        opset_version=17,
        dynamo=False,
    )
    prepared = directory / "model.prep.onnx"
    quant_pre_process(str(fp32), str(prepared), skip_symbolic_shape=True)
    quantize_dynamic(
        str(prepared),
        str(directory / "model.onnx"),
        weight_type=QuantType.QInt8,
        per_channel=True,
    )
    prepared.unlink()
    if not args.keep_fp32:
        fp32.unlink()
    size = (directory / "model.onnx").stat().st_size / 2**20
    print(f"Wrote {directory / 'model.onnx'} ({size:.0f} MiB)", file=sys.stderr)
    return 0


class OnnxTagger:
    """Run the quantized ONNX model over whole documents."""

    def __init__(self, directory: pathlib.Path, threads: int) -> None:
        """Load the tokenizer and the quantized model from ``directory``."""
        import onnxruntime
        from transformers import AutoTokenizer

        self.tokenizer = AutoTokenizer.from_pretrained(directory)
        options = onnxruntime.SessionOptions()
        options.intra_op_num_threads = threads
        self.session = onnxruntime.InferenceSession(
            str(directory / "model.onnx"), options, providers=["CPUExecutionProvider"]
        )

    def char_probabilities(
        self, text: str
    ) -> Tuple[npt.NDArray[Any], npt.NDArray[Any], npt.NDArray[Any]]:
        """
        Compute per-character predictions for ``text``.

        Return, per character, the probability of not being ``O``, the most likely
        category (index into ``CATEGORIES``, -1 for characters outside any token) and
        whether the token is more likely the beginning (``B-``) than a continuation.
        """
        encoded = windows(self.tokenizer, text)
        entity = np.zeros(len(text), dtype=np.float32)
        kind = np.full(len(text), -1, dtype=np.int32)
        begins = np.zeros(len(text), dtype=bool)
        for w in range(len(encoded["input_ids"])):
            ids = np.array([encoded["input_ids"][w]], dtype=np.int64)
            mask = np.array([encoded["attention_mask"][w]], dtype=np.int64)
            logits = self.session.run(
                ["logits"], {"input_ids": ids, "attention_mask": mask}
            )[0][0]
            probabilities = np.exp(logits - logits.max(axis=-1, keepdims=True))
            probabilities /= probabilities.sum(axis=-1, keepdims=True)
            # Sum B and I per category.
            bio = probabilities[:, 1:].reshape(len(logits), len(CATEGORIES), 2)
            per_category = bio.sum(-1)
            begin = bio[:, :, 0].sum(-1) > bio[:, :, 1].sum(-1)
            for (token_start, end), p_category, b in zip(
                encoded["offset_mapping"][w], per_category, begin, strict=True
            ):
                if token_start == end:
                    continue
                start = token_start
                while start < end - 1 and text[start].isspace():
                    start += 1
                p_entity = float(p_category.sum())
                # NOTE: Overlapping windows: keep the more confident prediction.
                if p_entity >= entity[start:end].max(initial=0.0):
                    entity[start:end] = p_entity
                    kind[start:end] = int(p_category.argmax())
                    begins[start:end] = False
                    begins[start] = b
        return entity, kind, begins


def detect(
    text: str,
    entity: npt.NDArray[Any],
    kind: npt.NDArray[Any],
    begins: npt.NDArray[Any],
    threshold: float,
) -> List[Tuple[int, int, str]]:
    """
    Turn per-character probabilities into spans.

    Tagged tokens separated only by spaces or tabs form one span if the right token is a
    continuation (of any category). Spans are extended to whole words, since the
    application replaces whole words.
    """
    marked = entity >= threshold
    spans: List[Tuple[int, int, str]] = []
    i = 0
    n = len(text)
    while i < n:
        if not marked[i] or text[i].isspace():
            i += 1
            continue
        start = i
        while start > 0 and text[start - 1].isalnum():
            start -= 1
        end = i
        while end < n:
            if marked[end] and not text[end].isspace():
                end += 1
                continue
            j = end
            while j < n and text[j] in " \t":
                j += 1
            # NOTE: The model sometimes switches category inside a name (B-COURT, then
            # I-GOVERNMENT_AGENCY), so any continuation extends the span.
            if j > end and j < n and marked[j] and not begins[j]:
                end = j
                continue
            break
        while end < n and text[end].isalnum():
            end += 1
        # Drop trailing punctuation only if the model did not tag it ("CHF 380.-" keeps ".-").
        while end > start and not text[end - 1].isalnum() and not marked[end - 1]:
            end -= 1
        votes = collections.Counter(int(k) for k in kind[start:end] if k >= 0)
        category = CATEGORIES[votes.most_common(1)[0][0]] if votes else "OTHER"
        if end > start:
            spans.append((start, end, category))
        i = max(end, i + 1)
    return spans


def evaluate(args: argparse.Namespace) -> int:
    """Report recall and false flags of the ONNX model on the test documents."""
    directory = pathlib.Path(args.model)
    tagger = OnnxTagger(directory, args.threads)
    documents = load_documents(pathlib.Path(args.data), args.glob)
    if args.validation:
        groups = set(json.loads((directory / "validation_groups.json").read_text()))
        documents = [d for d in documents if case_group(d[0]) in groups]
    if args.limit:
        documents = documents[: args.limit]

    started = time.monotonic()
    predictions = []
    for _, text, _ in documents:
        predictions.append(tagger.char_probabilities(text))
    elapsed = time.monotonic() - started
    characters = sum(len(text) for _, text, _ in documents)

    report: Dict[str, Any] = {
        "model": str(directory),
        "size_mib": round((directory / "model.onnx").stat().st_size / 2**20, 1),
        "documents": len(documents),
        "characters": characters,
        "seconds": round(elapsed, 1),
        "ms_per_1000_chars": round(1000 * elapsed / characters * 1000, 1),
        "thresholds": {},
    }
    for threshold in args.thresholds:
        totals: Dict[str, List[int]] = collections.defaultdict(lambda: [0, 0])
        flagged_chars = 0
        false_chars = 0
        missed = []
        for (name, text, gold), (entity, kind, begins) in zip(
            documents, predictions, strict=True
        ):
            detected = detect(text, entity, kind, begins, threshold)
            covered = np.zeros(len(text), dtype=bool)
            for start, end, _ in detected:
                covered[start:end] = True
            gold_mask = np.zeros(len(text), dtype=bool)
            by_entity: Dict[Tuple[str, str], List[Tuple[int, int]]] = (
                collections.defaultdict(list)
            )
            for sp in gold:
                s, e = int(sp["start"]), int(sp["end"])
                gold_mask[s:e] = True
                by_entity[(str(sp["type"]), str(sp["text"]))].append((s, e))
            for (category, value), occurrences in by_entity.items():
                ok = all(covered[s:e].all() for s, e in occurrences)
                totals[category][0] += ok
                totals[category][1] += 1
                if not ok:
                    missed.append(f"{name}: {category} {value!r}")
            word_chars = np.array([not c.isspace() for c in text])
            flagged_chars += int((covered & word_chars).sum())
            false_chars += int((covered & word_chars & ~gold_mask).sum())

        def recall(
            categories: Iterable[str], totals: Dict[str, List[int]] = totals
        ) -> float:
            categories = list(categories)
            c = sum(totals[k][0] for k in categories if k in totals)
            t = sum(totals[k][1] for k in categories if k in totals)
            return round(100 * c / t, 2) if t else 100.0

        report["thresholds"][str(threshold)] = {
            "recall_all": recall(totals.keys()),
            "recall_contextual": recall(CONTEXTUAL),
            "false_flag_share": round(100 * false_chars / max(flagged_chars, 1), 2),
            "per_category": {
                k: f"{round(100 * v[0] / v[1], 1)} ({v[0]}/{v[1]})"
                for k, v in sorted(totals.items())
            },
            "missed_sample": missed[:40],
        }
    text = json.dumps(report, indent=2, ensure_ascii=False)
    print(text)
    if args.report:
        pathlib.Path(args.report).write_text(text, encoding="utf-8")
    return 0


def dump(args: argparse.Namespace) -> int:
    """
    Write the detected entities of every document as ``{document: [{text, type}]}``.

    The C# evaluation can replay this file through the full pipeline (patterns, case
    dictionary, placeholders) without a C# implementation of the tokenizer.
    """
    tagger = OnnxTagger(pathlib.Path(args.model), args.threads)
    result: Dict[str, List[Dict[str, str]]] = {}
    for _, text, _ in load_documents(pathlib.Path(args.data), args.glob):
        entity, kind, begins = tagger.char_probabilities(text)
        seen = set()
        entities = []
        for start, end, category in detect(text, entity, kind, begins, args.threshold):
            key = (text[start:end], category)
            if key not in seen:
                seen.add(key)
                entities.append({"text": key[0], "type": key[1]})
        result[text] = entities
    pathlib.Path(args.out).write_text(
        json.dumps(result, ensure_ascii=False), encoding="utf-8"
    )
    return 0


def main() -> int:
    """Parse the command line and run the selected subcommand."""
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    sub = parser.add_subparsers(dest="command", required=True)

    p = sub.add_parser("train", help="fine-tune a base model on the training cases")
    p.add_argument("--base", required=True, help="Hugging Face model id or path")
    p.add_argument("--out", required=True)
    p.add_argument("--data", default="tests/data/training_cases")
    p.add_argument("--epochs", type=float, default=4)
    p.add_argument("--learning-rate", type=float, default=5e-5)
    p.add_argument("--batch-size", type=int, default=8)
    p.add_argument("--accumulation", type=int, default=1)
    p.add_argument("--validation-share", type=float, default=0.1)
    p.add_argument("--seed", type=int, default=13)
    p.add_argument(
        "--save-steps",
        type=int,
        default=100,
        help="Save a checkpoint every this many steps; training resumes from it",
    )

    p = sub.add_parser("export", help="export to ONNX and quantize to int8")
    p.add_argument("--model", required=True)
    p.add_argument("--keep-fp32", action="store_true")

    p = sub.add_parser("evaluate", help="measure recall with the quantized ONNX model")
    p.add_argument("--model", required=True)
    p.add_argument("--data", default="tests/data/cases")
    p.add_argument("--glob", default="*.json")
    p.add_argument(
        "--validation", action="store_true", help="only the held-out training cases"
    )
    p.add_argument("--limit", type=int, default=0)
    p.add_argument("--threads", type=int, default=2)
    p.add_argument(
        "--thresholds", type=float, nargs="+", default=[0.5, 0.3, 0.15, 0.05]
    )
    p.add_argument("--report")

    p = sub.add_parser("dump", help="write the detected entities per document as JSON")
    p.add_argument("--model", required=True)
    p.add_argument("--data", default="tests/data/cases")
    p.add_argument("--glob", default="*.json")
    p.add_argument("--threshold", type=float, default=0.3)
    p.add_argument("--threads", type=int, default=2)
    p.add_argument("--out", required=True)

    args = parser.parse_args()
    commands = {"train": train, "export": export, "evaluate": evaluate, "dump": dump}
    return commands[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
