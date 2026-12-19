"""Convert between JSON text and session values (structures, cells, arrays, text)."""

import json
import math
import re

import numpy as np

from .container_types_m26 import CellArray, StructArray, TableArray, _make_struct
from .core_values_m27 import _text_scalar
from .text_chars_m26 import CharArray, char, char_text


def _valid_name(name, used):
    text = re.sub(r"[^0-9A-Za-z_]", "_", name)
    if not text or not text[0].isalpha():
        text = "x" + text
    text = text[:63]
    candidate, suffix = text, 1
    while candidate in used:
        candidate = f"{text}_{suffix}"
        suffix += 1
    used.add(candidate)
    return candidate


def _rectangular(values, kind):
    """A numeric or logical N-D array from nested lists of one kind, or None."""
    def scalar_ok(item):
        if kind == "bool":
            return isinstance(item, bool)
        return item is None or (isinstance(item, (int, float)) and not isinstance(item, bool))

    def shape_of(item):
        if isinstance(item, list):
            if not item:
                return None
            shapes = [shape_of(x) for x in item]
            if any(s is None for s in shapes) or len(set(shapes)) != 1:
                return None
            return (len(item), *shapes[0])
        return () if scalar_ok(item) else None

    if shape_of(values) is None:
        return None
    if kind == "bool":
        return np.array(values, dtype=bool)
    return np.array(values, dtype=object).astype(float) if any(_has_none(values)) else np.array(values, dtype=float)


def _has_none(values):
    for item in values:
        if isinstance(item, list):
            yield from _has_none(item)
        else:
            yield item is None


def _decode(value):
    if value is None:
        return np.zeros((0, 0))
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return float(value)
    if isinstance(value, str):
        return char(value)
    if isinstance(value, dict):
        used = set()
        names = [_valid_name(key, used) for key in value]
        return _make_struct((1, 1), tuple(names), [tuple(_decode(v) for v in value.values())])
    if not value:
        return np.zeros((0, 0))
    for kind in ("number", "bool"):
        array = _rectangular(value, kind)
        if array is not None:
            if kind == "number":
                array = np.where(np.equal(array, None), np.nan, array).astype(float) if array.dtype == object else array
            return array.reshape(-1, 1) if array.ndim == 1 else array
    if all(isinstance(item, dict) for item in value):
        keys = list(value[0])
        if all(list(item) == keys or set(item) == set(keys) for item in value):
            used = set()
            names = tuple(_valid_name(key, used) for key in keys)
            rows = [tuple(_decode(item[key]) for key in keys) for item in value]
            return _make_struct((len(value), 1), names, rows)
    return CellArray((len(value), 1), [_decode(item) for item in value])


def jsondecode(text):
    """Decode JSON text into structures, numeric or logical arrays, cell arrays and character rows.

    Objects become structures (keys made into valid field names), arrays of
    numbers become column vectors or matrices (null becomes NaN), arrays of
    objects with the same keys become structure arrays, and others become cells.

    Example: s = jsondecode('{"name": "pump", "rpm": [1200, 1500]}')
    """
    source = char_text(text) if isinstance(text, CharArray) else _text_scalar(text, "JSON text")
    try:
        data = json.loads(source, parse_constant=lambda name: {"NaN": math.nan, "Infinity": math.inf,
                                                                "-Infinity": -math.inf}[name])
    except json.JSONDecodeError as error:
        raise ValueError(f"Invalid JSON text: {error}") from None
    return _decode(data)


def _number(value, convert):
    if isinstance(value, (bool, np.bool_)):
        return "true" if value else "false"
    if isinstance(value, (complex, np.complexfloating)):
        raise ValueError("JSON cannot represent complex numbers")
    number = float(value)
    if math.isnan(number) or math.isinf(number):
        if convert:
            return "null"
        return "NaN" if math.isnan(number) else ("Infinity" if number > 0 else "-Infinity")
    if number.is_integer() and abs(number) < 1e15:
        return str(int(number))
    return format(number, ".15g")


def _nested(array, convert):
    if array.ndim == 1:
        return "[" + ",".join(_scalar(v, convert) for v in array) + "]"
    return "[" + ",".join(_nested(array[i], convert) for i in range(array.shape[0])) + "]"


def _scalar(value, convert):
    if isinstance(value, np.generic):
        value = value.item()
    if isinstance(value, str):
        return json.dumps(value, ensure_ascii=False)
    return _number(value, convert)


def _array(array, convert):
    if array.size == 0:
        return "[]"
    if array.size == 1:
        return _scalar(array.reshape(-1)[0], convert)
    if array.ndim == 2 and 1 in array.shape:
        return _nested(array.reshape(-1), convert)
    return _nested(array, convert)


def _encode(value, convert):
    if value is None:
        return "null"
    if isinstance(value, CharArray):
        text = char_text(value)
        if isinstance(text, np.ndarray):
            return "[" + ",".join(json.dumps(str(row), ensure_ascii=False) for row in text.ravel()) + "]"
        return json.dumps(text, ensure_ascii=False)
    if isinstance(value, str):
        return json.dumps(value, ensure_ascii=False)
    if isinstance(value, StructArray):
        records = value._records.ravel(order="F")
        objects = [_encode(dict(record), convert) for record in records]
        if value.size == 1:
            return objects[0]
        return "[" + ",".join(objects) + "]"
    if isinstance(value, dict):
        return "{" + ",".join(f"{json.dumps(str(k), ensure_ascii=False)}:{_encode(v, convert)}"
                              for k, v in value.items()) + "}"
    if isinstance(value, TableArray):
        rows = []
        for row in range(value.row_count):
            record = {}
            for name, column in zip(value.names, value.columns):
                cell = np.asarray(column, dtype=object)[row] if not isinstance(column, StructArray) else column[row, 0]
                record[name] = cell[0] if isinstance(cell, np.ndarray) and cell.size == 1 else cell
            rows.append(_encode(record, convert))
        return "[" + ",".join(rows) + "]"
    if isinstance(value, CellArray):
        items = np.asarray(value, dtype=object)
        if items.ndim == 2 and 1 not in items.shape:
            return "[" + ",".join("[" + ",".join(_encode(v, convert) for v in row) + "]" for row in items) + "]"
        return "[" + ",".join(_encode(v, convert) for v in items.ravel(order="F")) + "]"
    if hasattr(value, "_entries") and hasattr(value, "KeyType"):
        return _encode(dict(value._entries), convert)
    if isinstance(value, (list, tuple)):
        return "[" + ",".join(_encode(v, convert) for v in value) + "]"
    if isinstance(value, (bool, int, float, complex, np.generic)):
        return _scalar(value, convert)
    if isinstance(value, np.ndarray):
        if value.dtype.kind == "U":
            return _array(value, convert)
        if value.dtype.kind == "O":
            return _encode(CellArray(value.shape, list(value.ravel(order="F"))), convert)
        if value.dtype.kind not in "biuf":
            raise ValueError("JSON cannot represent complex numbers")
        return _array(value, convert)
    return json.dumps(str(value), ensure_ascii=False)


def jsonencode(value, *, PrettyPrint=False, ConvertInfAndNaN=True):
    """Encode a structure, array, cell array, table, map or text as JSON text.

    Scalars become numbers, vectors become arrays and matrices nested arrays of
    rows. NaN and Inf become null unless ConvertInfAndNaN is false. PrettyPrint
    indents the result.

    Example: jsonencode(struct('name', 'pump', 'rpm', [1200, 1500]))
    """
    text = _encode(value, bool(ConvertInfAndNaN))
    if PrettyPrint:
        text = json.dumps(json.loads(text, parse_constant=lambda name: name), indent=2, ensure_ascii=False)
    return char(text)


def json_m40_functions():
    return (jsondecode, jsonencode)
