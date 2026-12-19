"""Older text commands, conversions between character arrays and strings, and valid names."""

import keyword
import re

import numpy as np

from .container_types_m26 import CellArray
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char, char_text


_RESERVED = frozenset("""
    break case catch classdef continue else elseif end for function global if otherwise parfor persistent return spmd
    switch try while
""".split()) | frozenset(keyword.kwlist)


def _text(value):
    return value if isinstance(value, str) else char_text(value) if isinstance(value, CharArray) else None


def _texts(value, label="Text"):
    """Text values of a text, a character matrix, a string array or a cell array."""
    text = _text(value)
    if isinstance(text, str):
        return [text]
    if text is not None:
        return [str(row) for row in text.ravel()]
    entries = list(value.ravel(order="F")) if isinstance(value, np.ndarray) else list(value) \
        if isinstance(value, (list, tuple)) else None
    texts = [_text(entry) for entry in entries] if entries is not None else [None]
    if any(not isinstance(entry, str) for entry in texts):
        raise TypeError(f"{label} must be text")
    return texts


def convertStringsToChars(*values, nargout=1):
    """Turn strings into character arrays and string arrays into cells; other values stay as they are.

    Example: convertStringsToChars('abc')
    """
    def convert(value):
        if isinstance(value, str):
            return char(value)
        if isinstance(value, np.ndarray) and not isinstance(value, (CellArray, CharArray)) and value.dtype.kind in "OU" \
                and value.size and all(isinstance(v, str) for v in value.ravel()):
            array = np.atleast_2d(value)
            return CellArray(array.shape, [char(str(v)) for v in array.ravel(order="F")])
        return value

    results = tuple(convert(v) for v in values)
    return results[0] if len(results) == 1 else results


def convertCharsToStrings(*values, nargout=1):
    """Turn character arrays into strings and cells of text into string arrays; other values stay as they are.

    Example: convertCharsToStrings(char('abc'))
    """
    def convert(value):
        if isinstance(value, CharArray):
            text = char_text(value)
            return text if isinstance(text, str) else "".join(np.asarray(value).ravel(order="F"))
        if isinstance(value, CellArray) and value.size and all(_text(v) is not None for v in value.ravel()):
            result = np.empty(value.shape, dtype=object)
            for position in np.ndindex(*value.shape):
                result[position] = _text(value[position])
            return result
        return value

    results = tuple(convert(v) for v in values)
    return results[0] if len(results) == 1 else results


_TIME = re.compile(r"'([^']*)'|y+|M+|d+|e+|H+|h+|m+|s+|S+|a")


def time_texts(value, format=None):
    """Points in time or durations as text; ``format`` uses letters such as yyyy-MM-dd HH:mm:ss."""
    import calendar

    times = np.asarray(value)
    pattern = char_text(format) if isinstance(format, CharArray) else format
    if pattern is not None and not isinstance(pattern, str):
        raise TypeError("The format must be text")

    def duration(item):
        if np.isnat(item):
            return "NaN"
        ticks = abs(int(item.astype("timedelta64[us]").astype(np.int64)))
        sign = "-" if item < np.timedelta64(0, "us") else ""
        seconds = ticks // 1_000_000
        if pattern in ("mm:ss", "m:ss"):
            return f"{sign}{seconds // 60:02d}:{seconds % 60:02d}"
        if pattern in ("hh:mm", "h:mm"):
            return f"{sign}{seconds // 3600:02d}:{seconds // 60 % 60:02d}"
        if pattern in ("s", "m", "h", "d", "y"):
            unit = {"s": ("sec", 1), "m": ("min", 60), "h": ("hr", 3600), "d": ("day", 86400),
                    "y": ("yrs", 31556952)}[pattern]
            return f"{sign}{ticks / 1e6 / unit[1]:.5g} {unit[0]}"
        return f"{sign}{seconds // 3600:02d}:{seconds // 60 % 60:02d}:{seconds % 60:02d}"

    def point(item):
        if np.isnat(item):
            return "NaT"
        t = item.astype("datetime64[us]").item()
        letters = pattern or "dd-MMM-yyyy HH:mm:ss"

        def part(match):
            code = match[0]
            kind, count = code[0], len(code)
            if kind == "'":
                return match[1] or "'"
            if kind == "y":
                return f"{t.year % 100:02d}" if count == 2 else f"{t.year:0{count}d}"
            if kind == "M" and count > 2:
                return calendar.month_abbr[t.month] if count == 3 else calendar.month_name[t.month]
            if kind == "e" or kind == "d" and count > 2:
                return calendar.day_abbr[t.weekday()] if count == 3 else calendar.day_name[t.weekday()]
            if kind == "S":
                return f"{t.microsecond:06d}".ljust(count, "0")[:count]
            if kind == "a":
                return "AM" if t.hour < 12 else "PM"
            number = {"M": t.month, "d": t.day, "H": t.hour, "h": (t.hour - 1) % 12 + 1, "m": t.minute,
                      "s": t.second}[kind]
            return f"{number:0{count}d}"

        return _TIME.sub(part, letters)

    write = point if times.dtype.kind == "M" else duration
    texts = np.empty(times.shape, dtype=object)
    for position in np.ndindex(*times.shape):
        texts[position] = write(np.asarray(times[position])[()])
    return texts[()] if times.ndim else str(texts[()])


def isstr(value):
    """Whether a value is a character array; the older name of ischar.

    Example: isstr(char('a'))
    """
    return isinstance(value, CharArray)


def strmatch(text, texts, option=None):
    """One-based positions of the texts that start with a text, or equal it with the option 'exact'.

    Example: strmatch('ma', ['max', 'min', 'mad'])
    """
    wanted = _texts(text)[0]
    if option is not None and _text(option) != "exact":
        raise ValueError("The option must be 'exact'")
    matrix = isinstance(texts, CharArray)
    entries = [entry.rstrip(" ") if matrix else entry for entry in _texts(texts, "Texts")]
    found = [k + 1.0 for k, entry in enumerate(entries)
             if (entry == (wanted.rstrip(" ") if matrix else wanted) if option is not None else entry.startswith(wanted))]
    return np.array(found).reshape(-1, 1)


def findstr(first, second):
    """One-based positions at which the shorter text occurs in the longer one.

    Example: findstr('abcabc', 'bc')
    """
    first, second = _texts(first)[0], _texts(second)[0]
    long, short = (first, second) if len(first) >= len(second) else (second, first)
    if not short:
        return np.zeros((0, 0))
    found = [k + 1.0 for k in range(len(long) - len(short) + 1) if long.startswith(short, k)]
    return np.array([found]) if found else np.zeros((0, 0))


def strvcat(*values):
    """Stack texts as rows of a character matrix; empty texts are left out.

    Example: strvcat('one', '', 'three')
    """
    rows = []
    for value in values:
        if isinstance(value, np.ndarray) and not isinstance(value, (CharArray, CellArray)) and value.dtype.kind in "biuf":
            value = "".join(chr(int(v)) for v in value.ravel())
        elif isinstance(value, (int, float)):
            value = chr(int(value))
        rows += [row for row in _texts(value) if row]
    return char(*rows) if rows else char("")


def makeValidName(name, *options, nargout=1, ReplacementStyle="underscore", Prefix="x"):
    """Turn texts into valid variable names; the second output tells which ones changed.

    Letters after removed blanks become capital. Other invalid characters become an underscore, or are
    removed with ReplacementStyle 'delete' or written as hexadecimal number with 'hex'.

    Example: makeValidName('my value (1)')
    """
    given = dict(zip((str(_text(o)).casefold() for o in options[::2]), options[1::2]))
    style = _text(given.get("replacementstyle", ReplacementStyle))
    prefix = _text(given.get("prefix", Prefix))
    if style not in ("underscore", "delete", "hex"):
        raise ValueError("ReplacementStyle must be 'underscore', 'delete' or 'hex'")

    def convert(text):
        if re.fullmatch(r"[A-Za-z]\w*", text, re.ASCII) and text not in _RESERVED:
            return text
        if text in _RESERVED:
            return prefix + text[:1].upper() + text[1:]
        result = re.sub(r"\s+(\S?)", lambda m: m[1].upper(), text.strip())
        result = re.sub(r"[^0-9A-Za-z_]", lambda m: {"underscore": "_", "delete": ""}.get(style, f"0x{ord(m[0]):02X}"),
                        result)
        return result if re.match(r"[A-Za-z]", result) else prefix + result

    return _convert_names(name, convert, nargout)


def _convert_names(name, convert, nargout):
    if isinstance(name, CellArray) or isinstance(name, (list, tuple)) or isinstance(name, np.ndarray) \
            and not isinstance(name, CharArray) and name.dtype.kind in "OU":
        texts = _texts(name, "Names")
        shape = name.shape if isinstance(name, np.ndarray) and name.ndim >= 2 else (1, len(texts))
        results = [convert(text) for text in texts]
        changed = np.array([a != b for a, b in zip(texts, results)]).reshape(shape, order="F")
        return _outputs(nargout, CellArray(shape, [char(r) for r in results]), changed)
    text = _texts(name, "Name")[0]
    result = convert(text)
    return _outputs(nargout, result if isinstance(name, str) else char(result), result != text)


def makeUniqueStrings(name, excluded=(), *arguments, nargout=1):
    """Add a number to names until they differ from each other and from the excluded names.

    The second output tells which names changed.

    Example: makeUniqueStrings('a', ['a', 'a_1'])
    """
    taken = set(_texts(excluded, "Excluded names")) if np.size(excluded) else set()

    def convert(text):
        candidate, number = text, 0
        while candidate in taken:
            number += 1
            candidate = f"{text}_{number}"
        taken.add(candidate)
        return candidate

    return _convert_names(name, convert, nargout)


def genvarname(name, excluded=()):
    """A valid variable name from a text that differs from the excluded names.

    Example: genvarname('a b', ['aB'])
    """
    return makeUniqueStrings(makeValidName(name), excluded)


def text_m41_functions():
    return (convertStringsToChars, convertCharsToStrings, isstr, strmatch, findstr, strvcat, makeValidName,
            makeUniqueStrings, genvarname)
