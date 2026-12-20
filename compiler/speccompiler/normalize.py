"""Text normalization shared by hashing and parsing (compiler-logic.md, section 2)."""
import hashlib
import json
import re
import unicodedata

_DIACRITICS = re.compile("[\u064B-\u0652\u0670\u0640]")  # harakat, dagger alef, tatweel
_DIGITS = str.maketrans("٠١٢٣٤٥٦٧٨٩۰۱۲۳۴۵۶۷۸۹", "01234567890123456789")
_ALEF = re.compile("[أإآٱ]")
_SPACE = re.compile("[ \t\u00A0\u200e\u200f]+")


def normalize(text: str) -> str:
    """Return a form in which cosmetic edits (spacing, diacritics, alef shapes) vanish."""
    t = unicodedata.normalize("NFC", str(text))
    t = _DIACRITICS.sub("", t)
    t = t.translate(_DIGITS)
    t = _ALEF.sub("ا", t).replace("ى", "ي")
    t = t.replace("\r\n", "\n").replace("\r", "\n")
    lines = [_SPACE.sub(" ", ln).strip() for ln in t.split("\n")]
    return "\n".join(ln for ln in lines if ln)


def H(*parts) -> str:
    """SHA-256 over a length-prefixed encoding, so ('ab','c') != ('a','bc')."""
    h = hashlib.sha256()
    for p in parts:
        b = str(p).encode("utf-8")
        h.update(len(b).to_bytes(8, "big"))
        h.update(b)
    return "sha256:" + h.hexdigest()


def canonical_json(obj) -> str:
    return json.dumps(obj, ensure_ascii=False, sort_keys=True, separators=(",", ":"))


def normalize_tree(obj):
    """Normalize every string inside a YAML-loaded structure."""
    if isinstance(obj, str):
        return normalize(obj)
    if isinstance(obj, list):
        return [normalize_tree(x) for x in obj]
    if isinstance(obj, dict):
        return {normalize(k) if isinstance(k, str) else k: normalize_tree(v) for k, v in obj.items()}
    return obj
