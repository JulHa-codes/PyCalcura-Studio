"""Sorting, set operations and membership for texts, and sorting tables by variables."""

import numpy as np

from .container_types_m26 import CellArray, TableArray
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char, char_text


class Texts:
    """Texts of a string, a string array, a cell array or a character vector with their container kind."""

    def __init__(self, value):
        self.kind = "cell" if isinstance(value, CellArray) else "char" if isinstance(value, CharArray) else "text"
        if self.kind == "char":
            text = char_text(value)
            self.values = [text] if isinstance(text, str) else [str(v).rstrip() for v in text.ravel()]
            self.shape = (len(self.values), 1) if len(self.values) != 1 else (1, 1)
        elif isinstance(value, str):
            self.values, self.shape = [value], ()
        else:
            array = np.asarray(value, dtype=object) if not isinstance(value, np.ndarray) else value
            self.values = [v if isinstance(v, str) else char_text(v) for v in array.ravel(order="F")]
            self.shape = array.shape
        self.characters = self.kind == "cell" and any(
            isinstance(v, CharArray) for v in np.asarray(value, dtype=object).ravel())

    @property
    def row(self):
        return len(self.shape) < 2 or self.shape[0] == 1 and len(self.values) != 1 or not self.shape

    def build(self, values, shape):
        """Texts in the container of this operand."""
        if self.kind == "cell":
            shape = (1, *shape) if len(shape) == 1 else shape
            return CellArray(shape, [char(v) if self.characters else v for v in values])
        if self.kind == "char":
            return CellArray((len(values), 1) if len(shape) == 1 else shape, [char(v) for v in values])
        array = np.empty(len(values), dtype=object)
        array[:] = values
        return array.reshape(shape, order="F")


def is_text(value):
    """Whether a value is a text or a nonempty collection of texts; a character matrix alone is not."""
    if isinstance(value, str):
        return True
    if isinstance(value, CharArray):
        return False
    if isinstance(value, CellArray) or isinstance(value, np.ndarray) and value.dtype.kind in "OU":
        return value.size > 0 and all(isinstance(v, (str, CharArray)) for v in value.ravel())
    return isinstance(value, (list, tuple)) and bool(value) and all(isinstance(v, (str, CharArray)) for v in value)


def any_text(*values):
    """Whether a set operation works on texts; empty operands and character vectors follow the other one."""
    return any(is_text(v) for v in values) and all(
        is_text(v) or isinstance(v, CharArray) or np.size(v) == 0 for v in values)


def _operand(value):
    if np.size(value) == 0 and not isinstance(value, str):
        return Texts(CellArray((0, 0), []) if isinstance(value, CellArray) else np.empty((0, 0), dtype=object))
    return Texts(value)


def _column(numbers):
    return np.asarray(numbers, dtype=float).reshape(-1, 1) if len(numbers) else np.zeros((0, 1))


def _line(operand, count):
    return (count,) if len(operand.shape) == 1 else (1, count) if operand.row else (count, 1)


def sort_texts(value, descending, nargout):
    data = Texts(value)
    if len(data.shape) > 1 and min(data.shape) > 1:
        raise ValueError("Sort one row or column of texts at a time")
    order = sorted(range(len(data.values)), key=lambda k: data.values[k], reverse=descending)
    if descending:  # equal texts keep their order
        order = sorted(range(len(data.values)), key=lambda k: data.values[k])
        groups = {}
        for k in order:
            groups.setdefault(data.values[k], []).append(k)
        order = [k for text in sorted(groups, reverse=True) for k in groups[text]]
    shape = data.shape or (1,)
    result = data.build([data.values[k] for k in order], shape)
    if isinstance(value, str):
        result = value
    return _outputs(nargout, result, np.asarray(order, dtype=float).reshape(shape, order="F") + 1)


def unique_texts(value, stable, last, nargout):
    data = Texts(value)
    places = {}
    for k, text in enumerate(data.values):
        if last or text not in places:
            places[text] = k if last or text not in places else places[text]
    names = list(dict.fromkeys(data.values)) if stable else sorted(places)
    number = {text: k + 1.0 for k, text in enumerate(names)}
    result = value if isinstance(value, str) else data.build(names, _line(data, len(names)))
    return _outputs(nargout, result, _column([places[n] + 1 for n in names]), _column([number[v] for v in data.values]))


def combine_texts(a, b, operation, stable, nargout):
    first, second = _operand(a), _operand(b)
    left, right = {}, {}
    for k, text in enumerate(first.values):
        left.setdefault(text, k + 1)
    for k, text in enumerate(second.values):
        right.setdefault(text, k + 1)
    if operation == "union":
        names = [*left, *(t for t in right if t not in left)]
    elif operation == "intersect":
        names = [t for t in left if t in right]
    elif operation == "setdiff":
        names = [t for t in left if t not in right]
    else:
        names = [t for t in left if t not in right] + [t for t in right if t not in left]
    if not stable:
        names.sort()
    model = first if first.values or operation == "setdiff" else second
    if "cell" in (first.kind, second.kind) and model.kind != "cell":
        model = second if second.kind == "cell" else first
        model.characters = model.characters or first.kind == "char"
    rows = (first.row or not first.values) and (operation == "setdiff" or second.row or not second.values)
    shape = (len(names),) if rows and max(len(first.shape), len(second.shape)) == 1 else \
        (1, len(names)) if rows else (len(names), 1)
    result = model.build(names, shape)
    from_left = [left[t] for t in names if t in left]
    if operation in ("setdiff",):
        return _outputs(nargout, result, _column(from_left))
    from_right = [right[t] for t in names if t in right and (operation == "intersect" or t not in left)]
    return _outputs(nargout, result, _column(from_left), _column(from_right))


def member_texts(a, b, nargout):
    first, second = _operand(a), _operand(b)
    places = {}
    for k, text in enumerate(second.values):
        places.setdefault(text, k + 1)
    found = np.array([places.get(text, 0) for text in first.values], dtype=float)
    if first.kind == "char" or isinstance(a, str):
        place = found[0] if found.size else 0.0
        return _outputs(nargout, bool(place), float(place))
    found = found.reshape(first.shape, order="F")
    return _outputs(nargout, found > 0, found)


def member_characters(a, b, nargout):
    """Membership of single characters."""
    codes = [np.asarray(v).view(np.ndarray) for v in (a, b)]
    places = {}
    for k, letter in enumerate(codes[1].ravel(order="F")):
        places.setdefault(letter, k + 1)
    found = np.array([places.get(v, 0) for v in codes[0].ravel(order="F")], dtype=float).reshape(
        codes[0].shape, order="F")
    return _outputs(nargout, (found > 0) if found.size != 1 else bool(found.item()),
                    found if found.size != 1 else found.item())


# ---------------------------------------------------------------- tables

def _ranks(column):
    """Sortable ranks of one table variable; missing values come last."""
    values = np.asarray(column)
    if values.ndim > 1 and values.shape[1] > 1:
        raise ValueError("Sort by variables with one column")
    flat = values.ravel(order="F")
    if flat.dtype.kind in "OU":
        texts = Texts(column if isinstance(column, CellArray) else flat).values
        if any(not isinstance(t, str) for t in texts):
            raise TypeError("Sort by numeric, text or time variables")
        order = {text: k for k, text in enumerate(sorted(set(texts)))}
        return np.array([order[t] for t in texts], dtype=float)
    missing = np.isnat(flat) if flat.dtype.kind in "mM" else np.isnan(flat) if flat.dtype.kind in "fc" \
        else np.zeros(flat.size, bool)
    _, ranks = np.unique(flat, return_inverse=True)
    return np.where(missing, np.nan, ranks.astype(float))


def sort_table(table, columns, direction, nargout):
    """Rows of a table in the order of one or more variables."""
    names = list(table.names)
    descending = []
    if columns is None:
        chosen = list(range(len(names)))
    elif is_text(columns) or isinstance(columns, CharArray):
        wanted = Texts(columns).values
        if len(wanted) == 1 and wanted[0] in ("ascend", "descend") and direction is None:
            direction, wanted = wanted[0], names
        unknown = [n for n in wanted if n not in names]
        if unknown:
            raise ValueError(f"Unknown table variable {unknown[0]!r}")
        chosen = [names.index(n) for n in wanted]
    else:
        numbers = np.ravel(np.asarray(columns, dtype=float)).astype(int)
        if np.any(numbers == 0) or np.any(abs(numbers) > len(names)):
            raise ValueError("Variable numbers lie outside the table")
        chosen, descending = list(abs(numbers) - 1), list(numbers < 0)
    if direction is not None:
        words = Texts(direction).values
        if any(w not in ("ascend", "descend") for w in words) or len(words) not in (1, len(chosen)):
            raise ValueError("Directions must be 'ascend' or 'descend'")
        descending = [w == "descend" for w in (words * len(chosen) if len(words) == 1 else words)]
    descending = descending or [False] * len(chosen)
    keys = []
    for k, down in zip(chosen, descending):
        ranks = _ranks(table.columns[k])
        keys += [np.isnan(ranks), np.nan_to_num(-ranks if down else ranks)]
    order = np.lexsort(keys[::-1]) if keys and table.row_count else np.arange(table.row_count)
    rows = table.row_names
    result = TableArray(table.names, tuple(column[order] if np.ndim(column) == 1 else column[order, :]
                                           for column in table.columns), table.row_count,
                        None if rows is None else tuple(rows[k] for k in order))
    return _outputs(nargout, result, _column(order + 1))
