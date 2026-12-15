"""
Validate annotated synthetic cases and add character-offset spans to them.

Each case is a JSON file as in ``tests/data/cases/``: ``documents`` and ``expected``
(a list of ``{"text", "type"}``). This script checks that every expected value occurs
in a document as a whole word and that its type is known, then writes ``spans``: per
document, the start, end, text and type of every occurrence. Longer values win over
values they contain (e.g. a court name over its city).

Use ``--check`` to only report problems without writing.
"""

import argparse
import json
import pathlib
import re
import sys
from typing import Dict, List, Sequence, Tuple

TYPES = {
    "PERSON", "FAMILY", "ORGANIZATION", "ORG_ABBREVIATION", "GOVERNMENT_AGENCY",
    "COURT", "ADDRESS", "CITY", "POSTAL_CODE", "COUNTRY", "NATIONALITY", "PHONE", "EMAIL",
    "URL", "DATE", "DATE_OF_BIRTH", "AMOUNT", "IBAN", "CASE_NUMBER", "DEBT_COLLECTION_REF",
    "CUSTOMER_NUMBER", "SOCIAL_SECURITY_NUMBER", "PERMIT_NUMBER", "OTHER",
}  # fmt: skip

_WORD = re.compile(r"\w")


def _is_word(ch: str) -> bool:
    return bool(_WORD.match(ch))


def find_spans(
    document: str, expected: Sequence[Tuple[str, str]]
) -> List[Dict[str, object]]:
    """Locate every annotated value in the document as whole-word character offsets."""
    taken = [False] * len(document)
    spans: List[Dict[str, object]] = []
    for text, kind in sorted(expected, key=lambda e: -len(e[0])):
        start = document.find(text)
        while start != -1:
            end = start + len(text)
            inside_word = (
                start > 0 and _is_word(document[start - 1]) and _is_word(text[0])
            ) or (
                end < len(document) and _is_word(document[end]) and _is_word(text[-1])
            )
            if not inside_word and not any(taken[start:end]):
                for i in range(start, end):
                    taken[i] = True
                spans.append({"start": start, "end": end, "text": text, "type": kind})
            start = document.find(text, start + 1)
    spans.sort(key=lambda sp: int(str(sp["start"])))
    return spans


def process(path: pathlib.Path, write: bool) -> List[str]:
    """Validate one case file, add its spans when writing, and return the problems."""
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exception:
        return [f"{path.name}: invalid JSON: {exception}"]

    if isinstance(data, list):
        # A batch of cases: validate only.
        problems: List[str] = []
        for i, case in enumerate(data):
            label = (
                f"{path.name}[{i}] {case.get('name', '')}"
                if isinstance(case, dict)
                else f"{path.name}[{i}]"
            )
            if not isinstance(case, dict):
                problems.append(f"{label}: not an object")
                continue
            problems.extend(
                p.replace(path.name, label, 1) for p in check_case(case, path.name)[0]
            )
        return problems

    problems, spans = check_case(data, path.name)
    if write and not problems:
        data["spans"] = spans
        path.write_text(
            json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
        )
    return problems


def check_case(
    case: Dict[str, object], label: str
) -> Tuple[List[str], List[List[Dict[str, object]]]]:
    """Validate one case and compute its spans."""
    path_name = label
    problems: List[str] = []
    documents = case.get("documents")
    expected = case.get("expected")
    if (
        not isinstance(documents, list)
        or not documents
        or not all(isinstance(d, str) for d in documents)
    ):
        return [f"{path_name}: 'documents' must be a non-empty list of strings"], []
    if not isinstance(expected, list):
        return [f"{path_name}: 'expected' must be a list"], []

    pairs: List[Tuple[str, str]] = []
    for entry in expected:
        text, kind = entry.get("text", ""), entry.get("type", "")
        if kind not in TYPES:
            problems.append(f"{path_name}: unknown type {kind!r} for {text!r}")
            continue
        if not text or text != text.strip():
            problems.append(f"{path_name}: empty or padded text {text!r}")
            continue
        if (text, kind) in pairs:
            problems.append(f"{path_name}: duplicate {kind} {text!r}")
            continue
        pairs.append((text, kind))

    spans = [find_spans(doc, pairs) for doc in documents]
    found = {
        (str(sp["text"]), str(sp["type"])) for doc_spans in spans for sp in doc_spans
    }
    for text, kind in pairs:
        if (text, kind) not in found:
            where = (
                "not found"
                if not any(text in d for d in documents)
                else "only inside another word or value"
            )
            problems.append(f"{path_name}: {kind} {text!r} {where}")

    texts = [t for t, _ in pairs]
    for text in set(texts):
        kinds = {k for t, k in pairs if t == text}
        if len(kinds) > 1:
            problems.append(f"{path_name}: {text!r} has several types {sorted(kinds)}")

    return problems, spans


def main() -> int:
    """Execute the main routine."""
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "paths", nargs="+", type=pathlib.Path, help="Case files or directories"
    )
    parser.add_argument("--check", action="store_true", help="Only report problems")
    parser.add_argument(
        "--glob",
        default="*.json",
        help="Which files of a directory, e.g. 'test-*.json'",
    )
    args = parser.parse_args()

    files: List[pathlib.Path] = []
    for p in args.paths:
        files.extend(sorted(p.glob(args.glob)) if p.is_dir() else [p])

    problems: List[str] = []
    for f in files:
        problems.extend(process(f, write=not args.check))
    for problem in problems:
        print(problem)
    print(f"{len(files)} files, {len(problems)} problems", file=sys.stderr)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
