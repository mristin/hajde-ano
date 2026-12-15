# ruff: noqa: RUF001, RUF002  (the respelling table needs these characters)
"""
Augment annotated cases with person names written as a Swiss person would write them.

Swiss writers usually drop diacritics that are not on their keyboard: "Brkljačić"
becomes "Brkljacic", "Đinh Thị Thanh Hương" becomes "Dinh Thi Thanh Huong", "Kılıç"
becomes "Kilic", "Lâm" becomes "Lam". Only the letters with their own key on the Swiss
keyboard (ä ö ü é è à ç) are kept.

For every case whose PERSON or FAMILY values contain other characters, this script
writes a copy ``<name>-ch.json`` next to it, where those values are respelled in all
documents and in ``expected``. Run ``dev/add_spans.py`` afterwards to add the spans.
"""

import argparse
import json
import pathlib
import sys
import unicodedata
from typing import Dict, List, Optional, Tuple

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))

from add_spans import find_spans

NAME_TYPES = {"PERSON", "FAMILY"}

# Letters with their own key on the Swiss keyboard.
KEEP = set("äöüÄÖÜéèàçÉÈÀÇ")

SPECIAL = {
    "đ": "d", "Đ": "D", "ł": "l", "Ł": "L", "ß": "ss", "ı": "i", "ø": "o", "Ø": "O",
    "æ": "ae", "Æ": "Ae", "œ": "oe", "Œ": "Oe", "ð": "d", "þ": "th",
    "ʼ": "'", "’": "'", "ʻ": "'",
}  # fmt: skip


def swiss_spelling(text: str) -> str:
    """Respell the text without the diacritics a Swiss writer would drop."""
    out: List[str] = []
    for ch in text:
        if ch in KEEP or ch.isascii():
            out.append(ch)
        elif ch in SPECIAL:
            out.append(SPECIAL[ch])
        else:
            decomposed = unicodedata.normalize("NFD", ch)
            out.append("".join(c for c in decomposed if not unicodedata.combining(c)))
    return "".join(out)


def augment(case: Dict[str, object]) -> Optional[Dict[str, object]]:
    """Return the respelled copy of the case, or None if no name changes."""
    documents = case["documents"]
    expected = case["expected"]
    assert isinstance(documents, list) and isinstance(expected, list)

    pairs: List[Tuple[str, str]] = [(str(e["text"]), str(e["type"])) for e in expected]
    mapping = {t: swiss_spelling(t) for t, k in pairs if k in NAME_TYPES}
    if all(t == s for t, s in mapping.items()):
        return None

    new_documents: List[str] = []
    for doc in documents:
        pieces: List[str] = []
        last = 0
        for span in find_spans(str(doc), pairs):
            start, end = int(str(span["start"])), int(str(span["end"]))
            text, kind = str(span["text"]), str(span["type"])
            pieces.append(str(doc)[last:start])
            pieces.append(mapping[text] if kind in NAME_TYPES else text)
            last = end
        pieces.append(str(doc)[last:])
        new_documents.append("".join(pieces))

    new_expected: List[Dict[str, str]] = []
    seen = set()
    for text, kind in pairs:
        value = mapping[text] if kind in NAME_TYPES else text
        if (value, kind) not in seen:
            seen.add((value, kind))
            new_expected.append({"text": value, "type": kind})

    return {
        "name": f"{case['name']}-ch",
        "description": f"{case['description']} Names respelled without non-Swiss diacritics.",
        "documents": new_documents,
        "expected": new_expected,
    }


def main() -> int:
    """Execute the main routine."""
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "dirs", nargs="+", type=pathlib.Path, help="Directories with case files"
    )
    parser.add_argument(
        "--glob",
        default="*.json",
        help="Which case files to augment, e.g. 'test-*.json'",
    )
    args = parser.parse_args()

    for directory in args.dirs:
        for old in directory.glob("*-ch.json"):
            old.unlink()
        written = 0
        for path in sorted(directory.glob(args.glob)):
            if path.name.endswith("-ch.json"):
                continue
            case = json.loads(path.read_text(encoding="utf-8"))
            copy = augment(case)
            if copy is not None:
                out = directory / f"{copy['name']}.json"
                out.write_text(
                    json.dumps(copy, ensure_ascii=False, indent=2) + "\n",
                    encoding="utf-8",
                )
                written += 1
        print(f"{directory}: {written} respelled copies")
    return 0


if __name__ == "__main__":
    sys.exit(main())
