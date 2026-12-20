"""Phrase tables. English and Arabic sentences reduce to one token stream.

Arabic phrases are written in normalized form (no diacritics, plain alef).
Both tables are applied together, so mixed sentences need no language switch.
"""
import re

from .normalize import normalize

EN = {
    "WHEN": ["when the", "when"],
    "IF": ["if", "while", "where"],
    "SHALL": ["then the system shall", "the system shall"],
    "THEN": ["then"],
    "GIVEN": ["given"],
    "SET": ["set"],
    "TO": ["to"],
    "NOTIFY": ["notify"],
    "CREATE": ["create an", "create a", "create"],
    "INCREASE": ["increase"],
    "DECREASE": ["decrease", "reduce"],
    "BY": ["by"],
    "DEDUCT": ["deduct", "subtract"],
    "FROM": ["from"],
    "ADD": ["add"],
    "AND": ["and"],
    "OR": ["or"],
    "IN": ["is one of"],
    "NE": ["is not"],
    "GE": ["is at least"],
    "GT": ["is greater than"],
    "LE": ["is at most"],
    "LT": ["is less than"],
    "NOTIFIED": ["is notified"],
    "ACTOR_IS": ["the actor is", "actor is"],
    "EQ": ["is"],
}

AR = {
    "WHEN": ["عندما يقوم", "عندما تقوم", "عند قيام", "عندما", "عند"],
    "IF": ["اذا كان", "اذا كانت", "في حال كان", "في حال كانت", "في حال", "اذا", "طالما", "حيث"],
    "SHALL": ["فيجب على النظام", "يجب على النظام"],
    "THEN": ["فان", "اذن", "عندئذ"],
    "GIVEN": ["بفرض ان", "بافتراض ان", "علما بان", "بفرض", "بافتراض"],
    "SET": ["تعيين", "ضبط", "جعل"],
    "TO": ["الى"],
    "NOTIFY": ["اشعار", "ابلاغ", "تنبيه"],
    "CREATE": ["انشاء"],
    "INCREASE": ["زيادة"],
    "DECREASE": ["تقليل", "انقاص"],
    "BY": ["بمقدار"],
    "DEDUCT": ["خصم", "طرح"],
    "FROM": ["من"],
    "ADD": ["اضافة"],
    "AND": ["و"],
    "OR": ["او"],
    "IN": ["احد القيم", "احدى القيم", "واحد من", "ضمن"],
    "NE": ["لا يساوي", "لا تساوي", "ليس", "ليست"],
    "GE": ["اكبر من او يساوي", "اكبر من او تساوي", "لا يقل عن", "لا تقل عن"],
    "GT": ["اكبر من", "يزيد عن", "تزيد عن", "يتجاوز", "تتجاوز"],
    "LE": ["اقل من او يساوي", "اقل من او تساوي", "لا يزيد عن", "لا تزيد عن", "لا يتجاوز", "لا تتجاوز"],
    "LT": ["اقل من", "يقل عن", "تقل عن"],
    "NOTIFIED": ["يتم اشعار", "تم اشعار", "يتم ابلاغ", "تم ابلاغ"],
    "ACTOR_IS": ["الفاعل هو", "المستخدم هو", "المنفذ هو"],
    "EQ": ["يساوي", "تساوي", "هو", "هي", "يكون", "تكون"],
}

# Words with no meaning for the grammar: articles and detached Arabic particles.
DROP = {"a", "an", "the", "ب", "ل", "ف", "قد"}

PHRASES = []  # (tuple of words, token), longest first
for table in (EN, AR):
    for tok, phrases in table.items():
        for p in phrases:
            PHRASES.append((tuple(normalize(p).split()), tok))
PHRASES.sort(key=lambda x: -len(x[0]))
MAX_LEN = max(len(p) for p, _ in PHRASES)
_AR_FIRST = {normalize(p).split()[0] for phrases in AR.values() for p in phrases}

_NUM = re.compile(r"^-?\d+(\.\d+)?$")


def split_words(text: str):
    t = re.sub(r"([،,;؛])", r" \1 ", text)
    t = re.sub(r"\.(?=\s|$)", " . ", t)  # sentence stop, not the dot in Entity.attr
    out = []
    for w in t.split():
        # Arabic "and" is written attached to the next word: وإشعار -> و + اشعار
        if len(w) > 1 and w[0] == "و" and w[1:] in _AR_FIRST:
            out += ["و", w[1:]]
        else:
            out.append(w)
    return out


def lex(text: str):
    """Text (already normalized, aliases applied) -> list of (kind, value)."""
    words = split_words(text)
    toks, i = [], 0
    while i < len(words):
        w = words[i]
        if w in (",", "،", ";", "؛"):
            toks.append(("P", "COMMA")); i += 1; continue
        if w == ".":
            toks.append(("P", "DOT")); i += 1; continue
        hit = None
        for n in range(min(MAX_LEN, len(words) - i), 0, -1):
            cand = tuple(x.lower() for x in words[i:i + n])
            for phrase, tok in PHRASES:
                if len(phrase) == n and phrase == cand:
                    hit = (tok, n); break
            if hit:
                break
        if hit:
            toks.append(("KW", hit[0])); i += hit[1]; continue
        if w.lower() in DROP:
            i += 1; continue
        if _NUM.match(w):
            toks.append(("NUM", float(w) if "." in w else int(w)))
        else:
            toks.append(("NAME", w))
        i += 1
    return toks
