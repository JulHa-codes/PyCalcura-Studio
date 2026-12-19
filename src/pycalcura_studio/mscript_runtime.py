"""Runtime helpers for Python translated from .m scripts.

Values keep the conventions of the numerical commands: numeric arrays are NumPy arrays with at
least two dimensions (a one-dimensional array counts as a row), character arrays are ``CharArray``,
cells are ``CellArray`` and structures are ``StructArray``. Indexing is one-based and column-major.
"""

import copy as _copy_module
import inspect
from itertools import product
import time
from math import floor, prod

import numpy as np

from .container_types_m26 import CellArray, StructArray, TableArray
from .mscript_graphics_m41 import plain
from .plot_handles_m41 import Handle, HandleGroup, is_handle
from .text_chars_m26 import CharArray, char, char_text


class _Colon:
    """The ``:`` that selects a whole dimension."""

    def __repr__(self):
        return "__mscript_colon"


COLON = _Colon()


class MScriptError(Exception):
    """An error raised by translated code, with an optional identifier."""

    def __init__(self, message, identifier=""):
        super().__init__(message)
        self.message = message
        self.identifier = identifier


def _empty():
    return np.zeros((0, 0))


def _is_empty_matrix(value):
    return isinstance(value, np.ndarray) and not isinstance(value, CellArray) and value.size == 0


def _text(value):
    """Return Python text for a character row or string, or None."""
    if isinstance(value, str):
        return value
    converted = char_text(value)
    return converted if isinstance(converted, str) else None


def _scalar_result(array):
    """Turn a 1x1 numeric result into a NumPy scalar, as arithmetic on scalars gives."""
    if type(array) is np.ndarray and array.size == 1 and array.dtype.kind in "biufc":
        return array.reshape(-1)[0]
    return array


def _matrix(value):
    """View a value as an array with at least two dimensions (a 1-D array is a row)."""
    if isinstance(value, (CellArray, CharArray)):
        return value if value.ndim >= 2 else value.reshape(1, -1)
    if isinstance(value, tuple):
        value = np.array(value, dtype=float)
    array = np.asarray(value)
    if array.ndim == 0:
        return array.reshape(1, 1)
    if array.ndim == 1:
        return array.reshape(1, -1)
    return array


def _numeric(value):
    array = _matrix(value)
    if array.dtype.kind == "U":
        array = np.vectorize(ord, otypes=[float])(array) if array.size else np.zeros(array.shape)
    return array


# ---------------------------------------------------------------- arithmetic

def symbolic_pair(left, right):
    """Both operands as symbolic expressions when one of them is symbolic, else None."""
    import sys

    if "sympy" not in sys.modules:
        return None
    from .symbolic_m33 import _expr, _is_symbolic

    if not (_is_symbolic(left) or _is_symbolic(right)):
        return None
    return _expr(left), _expr(right)


def _operate(operator, left, right):
    """Arithmetic of symbolic expressions and system models with Python operators, or NotImplemented."""
    if hasattr(type(left), "_model_algebra") or hasattr(type(right), "_model_algebra"):
        values = [v if hasattr(type(v), "_model_algebra") or np.size(v) != 1 else np.asarray(v).reshape(-1)[0].item()
                  for v in (left, right)]
        return operator(*values)
    pair = symbolic_pair(left, right)
    return NotImplemented if pair is None else operator(*pair)


def symbolic_arithmetic(name, left, right):
    """``+ - .* ./`` in scripts that use symbolic variables: whole numbers stay exact."""
    import operator

    function = {"+": operator.add, "-": operator.sub, "*": operator.mul, "/": operator.truediv}[name]
    result = _operate(function, left, right)
    if result is not NotImplemented:
        return result
    return rdivide(left, right) if name == "/" else function(left, right)


def _strings(value):
    """Strings as an object array, or None for other values."""
    if isinstance(value, str):
        return np.array(value, dtype=object)
    if isinstance(value, np.ndarray) and not isinstance(value, (CharArray, CellArray)) and value.dtype.kind in "OU" \
            and all(isinstance(v, str) for v in value.ravel()):
        return value.astype(object)
    return None


def plus(left, right):
    """``left + right``, which joins strings with texts and with numbers written as text."""
    from .text_values_m25 import string

    a, b = _strings(left), _strings(right)
    if a is None and b is None:
        return symbolic_arithmetic("+", left, right)
    parts = []
    for value, texts in ((left, a), (right, b)):
        if texts is None:
            if isinstance(value, CellArray):
                value = np.array([_text(v) if _text(v) is not None else string(v) for v in value.ravel()],
                                 dtype=object).reshape(value.shape)
            else:
                value = _text(value) if _text(value) is not None else string(_scalar_result(_matrix(value)))
            texts = np.asarray(value, dtype=object)
        parts.append(texts)
    result = np.asarray(parts[0] + parts[1], dtype=object)
    return result.reshape(-1)[0] if result.size == 1 else result


def mtimes(left, right):
    result = _operate(lambda a, b: a * b, left, right)
    if result is not NotImplemented:
        return result
    a, b = _numeric(left), _numeric(right)
    if a.size == 1 or b.size == 1:
        return _scalar_result(np.multiply(a, b)) if a.ndim == b.ndim == 2 else left * right
    if a.ndim > 2 or b.ndim > 2:
        raise ValueError("Matrix products need two-dimensional operands")
    if a.shape[1] != b.shape[0]:
        raise ValueError(f"Inner matrix dimensions must agree: {a.shape[0]}x{a.shape[1]} * "
                         f"{b.shape[0]}x{b.shape[1]}")
    return _scalar_result(a @ b)


def rdivide(left, right):
    result = _operate(lambda a, b: a / b, left, right)
    if result is not NotImplemented:
        return result
    with np.errstate(divide="ignore", invalid="ignore"):
        if isinstance(left, CharArray) or isinstance(right, CharArray):
            left, right = _numeric(left), _numeric(right)
        result = np.divide(left, right)
    return _scalar_result(result) if isinstance(result, np.ndarray) else result


def ldivide(left, right):
    return rdivide(right, left)


def mldivide(left, right):
    result = _operate(lambda a, b: a ** -1 * b, left, right)
    if result is not NotImplemented:
        return result
    a, b = _numeric(left), _numeric(right)
    if a.size == 1:
        return rdivide(right, a.reshape(-1)[0])
    if a.shape[0] != b.shape[0]:
        raise ValueError("Matrix dimensions must agree for left division")
    if a.shape[0] == a.shape[1]:
        try:
            with np.errstate(all="ignore"):
                if np.linalg.cond(a) < 1 / np.finfo(float).eps:
                    return _scalar_result(np.linalg.solve(a, b))
        except np.linalg.LinAlgError:
            pass
    return _scalar_result(np.linalg.lstsq(a, b, rcond=None)[0])


def mrdivide(left, right):
    result = _operate(lambda a, b: a / b if not hasattr(b, "inv") else a * b.inv(), left, right)
    if result is not NotImplemented:
        return result
    b = _numeric(right)
    if b.size == 1:
        return rdivide(left, b.reshape(-1)[0])
    result = mldivide(b.T, _numeric(left).T)
    return _scalar_result(_matrix(result).T)


def power(base, exponent):
    result = _operate(lambda a, b: a ** b, base, exponent)
    if result is not NotImplemented:
        return result
    if isinstance(base, CharArray) or isinstance(exponent, CharArray):
        base, exponent = _numeric(base), _numeric(exponent)
    base_array, exponent_array = np.asarray(base), np.asarray(exponent)
    real_inputs = not np.iscomplexobj(base_array) and not np.iscomplexobj(exponent_array)
    if real_inputs:
        with np.errstate(invalid="ignore"):
            fractional = np.isfinite(exponent_array) & (np.trunc(exponent_array) != exponent_array)
        if np.any((base_array < 0) & fractional):
            base_array = base_array.astype(complex)
    if base_array.dtype.kind in "biu" and exponent_array.dtype.kind in "biu":
        base_array = base_array.astype(float)
    with np.errstate(divide="ignore", invalid="ignore", over="ignore"):
        result = np.power(base_array, exponent_array)
    if real_inputs:
        missing = np.isnan(base_array) | np.isnan(exponent_array)
        if np.any(missing):
            result = np.where(missing, np.nan, result)
    if isinstance(result, np.ndarray) and result.ndim == 0:
        return result[()]
    return _scalar_result(result)


def mpower(base, exponent):
    result = _operate(lambda a, b: a ** b, base, exponent)
    if result is not NotImplemented:
        return result
    a, e = _numeric(base), _numeric(exponent)
    if a.size == 1 and e.size == 1:
        return power(a.reshape(-1)[0], e.reshape(-1)[0])
    if e.size != 1:
        raise ValueError("Matrix powers need a scalar exponent")
    exponent = e.reshape(-1)[0]
    if a.shape[0] != a.shape[1]:
        raise ValueError("Matrix powers need a square matrix")
    if float(exponent).is_integer():
        try:
            return np.linalg.matrix_power(a, int(exponent))
        except np.linalg.LinAlgError:
            _warn("Matrix is singular to working precision.", "Calcura:singularMatrix")
            return np.full(a.shape, np.inf)
    values, vectors = np.linalg.eig(a)
    return vectors @ np.diag(values.astype(complex) ** exponent) @ np.linalg.inv(vectors)


def transpose(value, conjugate=True):
    if isinstance(value, StructArray):
        return StructArray(value.fields, transpose(value._records, False))
    if isinstance(value, str) or is_handle(value):
        return value
    if symbolic_pair(value, 0) is not None:
        return value.T if hasattr(value, "T") else value
    array = _matrix(value)
    if array.ndim > 2:
        raise ValueError("Transpose needs a two-dimensional array")
    result = array.T.copy()
    if conjugate and np.iscomplexobj(result):
        result = result.conj()
    return result[0, 0] if type(result) is np.ndarray and result.size == 1 else result


def uminus(value):
    if isinstance(value, (bool, np.bool_)) or (isinstance(value, np.ndarray) and value.dtype == bool):
        return -_numeric(value).astype(float)
    if isinstance(value, CharArray):
        return -_numeric(value)
    return -value


def not_(value):
    if isinstance(value, (bool, np.bool_, int, float, np.number)):
        return not value
    return np.logical_not(_numeric(value))


def and_(left, right):
    return _scalar_result(np.logical_and(_numeric(left), _numeric(right)))


def or_(left, right):
    return _scalar_result(np.logical_or(_numeric(left), _numeric(right)))


def true(value):
    """The truth value of a condition: nonempty with all elements nonzero."""
    if isinstance(value, (bool, np.bool_)):
        return bool(value)
    if isinstance(value, (int, float, np.number)):
        if value != value:
            raise ValueError("NaN cannot be converted to a logical value")
        return value != 0
    if isinstance(value, str):
        return bool(value)
    if isinstance(value, (StructArray, CellArray)) or callable(value):
        raise ValueError("Conditions need numeric or logical values")
    array = _numeric(value)
    if array.size == 0:
        return False
    if np.iscomplexobj(array):
        array = array.real
    if np.any(np.isnan(array)):
        raise ValueError("NaN cannot be converted to a logical value")
    return bool(np.all(array))


def range_(start, step, stop):
    """``start:step:stop`` as a row, with the tolerance used for floating-point steps."""
    if any(getattr(v, "dtype", np.dtype(float)).kind in "mM" for v in (start, stop)):
        return _time_range(start, step, stop)
    a, s, b = (_numeric(v) for v in (start, step, stop))
    if a.size == 0 or s.size == 0 or b.size == 0:
        return np.zeros((1, 0))
    a, s, b = a.reshape(-1)[0], s.reshape(-1)[0], b.reshape(-1)[0]
    if s == 0 or np.isnan(a) or np.isnan(s) or np.isnan(b) or (b - a) / s < 0:
        return np.zeros((1, 0))
    count = floor((b - a) / s * (1 + 2 * np.finfo(float).eps) + 1e-10) + 1
    values = a + s * np.arange(count, dtype=float)
    if count and (s > 0 and values[-1] > b or s < 0 and values[-1] < b):
        values[-1] = b
    return values.reshape(1, -1)


def _time_range(start, step, stop):
    """Points in time or durations in equal steps; a plain number counts days."""
    from .calendar_duration_m27 import CalendarDuration

    start, stop = (np.asarray(v).reshape(-1)[0] for v in (start, stop))
    if isinstance(step, CalendarDuration):
        months, days, time = (np.asarray(step[name]).reshape(-1)[0] for name in ("months", "days", "time"))
        if months:
            sign, values, k = 1 if months > 0 else -1, [], 0
            while True:
                value = np.asarray(_repeated(start, step, k)).reshape(-1)[0]
                if (value - stop) * sign > np.timedelta64(0, "us"):
                    return np.array([values], dtype=start.dtype).reshape(1, -1)
                values.append(value)
                k += 1
        step = np.timedelta64(int(days) * 86_400_000_000, "us") + time
    step = np.asarray(step).reshape(-1)[0]
    if not isinstance(step, np.timedelta64):
        step = np.timedelta64(int(round(float(step) * 86_400_000_000)), "us")
    zero = np.timedelta64(0, "us")
    count = 0 if step == zero or (stop - start) / step < 0 else int((stop - start) // step) + 1
    return (start + np.arange(count) * step).reshape(1, -1)


def _repeated(start, step, count):
    """``start`` plus ``count`` calendar steps, counted from the start so that month ends are kept."""
    from .calendar_duration_m27 import calendarDuration

    parts = [int(np.asarray(step[name]).reshape(-1)[0]) * count for name in ("months", "days")]
    return start + calendarDuration(0, parts[0], parts[1])


def for_range(start, step, stop):
    """Loop values of ``start:step:stop``."""
    return [value.item() for value in range_(start, step, stop).reshape(-1)]


def for_columns(value):
    """Loop values of a ``for`` statement: the columns of the value."""
    if isinstance(value, (int, float, complex, bool, np.number, np.bool_, str)) or callable(value):
        return [value]
    if isinstance(value, StructArray):
        records = value._records.reshape(value._records.shape[0], -1, order="F")
        return [StructArray(value.fields, records[:, [k]]) for k in range(records.shape[1])]
    array = _matrix(value)
    if array.size == 0:
        return []
    columns = array.reshape(array.shape[0], -1, order="F")
    if columns.shape[0] == 1 and not isinstance(array, (CellArray, CharArray)):
        return [item for item in columns[0]]
    return [columns[:, [k]].copy() for k in range(columns.shape[1])]


# ---------------------------------------------------------------- literals

def array(rows):
    result = np.array(rows, dtype=complex if any(isinstance(v, complex) for r in rows for v in r) else float)
    return _scalar_result(result)


def _concat(values, axis):
    given = values
    values = [v for v in values if not (_is_empty_matrix(v) or isinstance(v, HandleGroup) and not len(v))]
    if not values:
        return char("") if any(isinstance(v, CharArray) for v in given) else _empty()
    if any(is_handle(v) for v in values):
        return HandleGroup([item for v in values for item in (v if isinstance(v, HandleGroup) else (v,))])
    if any(hasattr(v, "free_symbols") for v in values):
        import sympy

        from .symbolic_m33 import _expr

        if any(isinstance(v, sympy.core.relational.Relational) or hasattr(v, "dtype") and v.dtype == object
               for v in values):  # equations are collected, not calculated with
            items = []
            for value in values:
                item = np.empty((1, 1), dtype=object)
                item[0, 0] = value
                items.append(value if isinstance(value, np.ndarray) and value.ndim == 2 else item)
            return np.concatenate(items, axis=axis)
        parts = [_expr(v) for v in values]
        parts = [p if isinstance(p, sympy.MatrixBase) else sympy.Matrix([[p]]) for p in parts]
        return (sympy.Matrix.hstack if axis == 1 else sympy.Matrix.vstack)(*parts)
    if all(isinstance(v, Map) for v in values):
        merged = Map()
        for part in values:
            merged.KeyType, merged.ValueType = part.KeyType, part.ValueType
            merged._entries.update(part._entries)
        return merged
    if isinstance(values[0], TableArray):
        return _table_concat(values, axis)
    if any(isinstance(v, StructArray) for v in values):
        parts = [v if isinstance(v, StructArray) else _struct_from(v) for v in values]
        fields = parts[0].fields
        for part in parts[1:]:
            if set(part.fields) != set(fields):
                raise ValueError("Concatenated structures need the same fields")
        records = _concat([part._records for part in parts], axis)
        return StructArray(fields, records)
    if any(isinstance(v, CellArray) for v in values):
        cells = [v if isinstance(v, CellArray) else CellArray((1, 1), [v]) for v in values]
        joined = np.concatenate([_matrix(c) for c in cells], axis=axis)
        return CellArray(joined.shape, joined.ravel(order="F"))
    texts = [isinstance(v, (CharArray, str)) and not isinstance(v, str) for v in values]
    if any(isinstance(v, str) for v in values):
        if all(isinstance(v, str) for v in values):
            return np.array(values, dtype=object).reshape((1, -1) if axis == 1 else (-1, 1))
        values = [v if isinstance(v, str) else (_text(v) if _text(v) is not None else str(v)) for v in values]
        return np.array(values, dtype=object).reshape((1, -1) if axis == 1 else (-1, 1))
    if any(texts):
        parts = []
        for v in values:
            if isinstance(v, CharArray):
                parts.append(_matrix(v))
            else:
                codes = _matrix(v)
                parts.append(np.vectorize(lambda c: chr(int(c)), otypes=["U1"])(codes)
                             if codes.size else np.zeros(codes.shape, dtype="U1"))
        try:
            joined = np.concatenate(parts, axis=axis)
        except ValueError:
            raise ValueError("Dimensions of concatenated text are not consistent") from None
        return joined.view(CharArray)
    arrays = [_matrix(v) for v in values]
    try:
        joined = np.concatenate(arrays, axis=axis)
    except ValueError:
        shapes = ", ".join("x".join(map(str, a.shape)) for a in arrays)
        raise ValueError(f"Dimensions of arrays being concatenated are not consistent ({shapes})") from None
    return joined


def row(value):
    """A one-dimensional result as a row vector."""
    if isinstance(value, np.ndarray) and value.ndim == 1:
        return value.reshape(1, -1)
    return value


def matrix(*rows):
    """A matrix literal: each row is joined horizontally, the rows vertically."""
    joined = [_concat(row, 1) for row in rows]
    result = joined[0] if len(joined) == 1 else _concat(joined, 0)
    return _scalar_result(result)


def cell(*rows):
    """A cell literal: each element becomes one cell, also a nested cell array."""
    built = []
    for row in rows:
        parts = [CellArray((1, 1), [v]) for v in row]
        built.append(_concat(parts, 1) if parts else CellArray((0, 0), []))
    if not built:
        return CellArray((0, 0), [])
    result = built[0] if len(built) == 1 else _concat(built, 0)
    return result if isinstance(result, CellArray) else CellArray((0, 0), [])


def strings(*values):
    return values[0] if len(values) == 1 else np.array(values, dtype=object).reshape(1, -1)


# ---------------------------------------------------------------- indexing

def _positions(sub, length, label="Index"):
    """Zero-based positions for one subscript and whether it was a colon."""
    if sub is COLON:
        return np.arange(length), True
    if isinstance(sub, CharArray) and _text(sub) == ":":
        return np.arange(length), True
    array = np.asarray(sub)
    if array.dtype == bool:
        flat = array.ravel(order="F")
        if flat.size > length and np.any(flat[length:]):
            raise IndexError(f"{label} exceeds the array bounds")
        return np.flatnonzero(flat), False
    if array.dtype.kind not in "biuf":
        raise IndexError("Subscripts must be real positive integers or logicals")
    flat = array.ravel(order="F")
    if flat.size and (np.any(flat != np.floor(flat)) or np.any(flat < 1)):
        raise IndexError("Subscripts must be real positive integers or logicals")
    return flat.astype(np.int64) - 1, False


def _linear_shape(source_shape, sub, count, colon):
    if colon:
        return (count, 1)
    array = np.asarray(sub)
    if array.dtype == bool:
        if len(source_shape) == 2 and source_shape[0] == 1 and np.ndim(sub) >= 1 \
                and (np.ndim(sub) == 1 or np.shape(sub)[0] == 1):
            return (1, count)
        return (1, count) if len(source_shape) == 2 and source_shape[0] == 1 else (count, 1)
    index_shape = _matrix(array).shape if array.ndim else (1, 1)
    is_vector = len(index_shape) == 2 and 1 in index_shape
    source_vector = len(source_shape) == 2 and 1 in source_shape
    if is_vector and source_vector and not (array.ndim == 0):
        return (1, count) if source_shape[0] == 1 else (count, 1)
    return index_shape


def _dims(shape, count):
    """Shape seen through ``count`` subscripts: trailing dimensions fold into the last one."""
    shape = tuple(shape) + (1,) * max(0, count - len(shape))
    if count < len(shape):
        shape = shape[:count - 1] + (prod(shape[count - 1:]),)
    return shape


def _select(array, subs):
    if len(subs) == 1:
        flat = array.reshape(-1, order="F")
        positions, colon = _positions(subs[0], flat.size)
        if positions.size and positions.max() >= flat.size:
            raise IndexError(f"Index exceeds the number of array elements ({flat.size})")
        result = flat[positions]
        return result.reshape(_linear_shape(array.shape, subs[0], positions.size, colon), order="F")
    dims = _dims(array.shape, len(subs))
    view = array.reshape(dims, order="F")
    selected = []
    for k, (sub, length) in enumerate(zip(subs, dims)):
        positions, _ = _positions(sub, length)
        if positions.size and positions.max() >= length:
            raise IndexError(f"Index in position {k + 1} exceeds the array bounds ({length})")
        selected.append(positions)
    result = view[np.ix_(*selected)]
    while result.ndim > 2 and result.shape[-1] == 1:
        result = result.reshape(result.shape[:-1])
    return result


def _struct_from(value):
    if isinstance(value, StructArray):
        return value
    if isinstance(value, dict):
        return StructArray(tuple(value), CellArray((1, 1), [dict(value)]))
    if value is None or _is_empty_matrix(value):
        return StructArray((), CellArray((0, 0), []))
    raise TypeError("Expected a structure")


def index(value, *subs):
    """``value(subs)``: select elements, or call a function handle."""
    if callable(value) and not isinstance(value, (np.ndarray, StructArray)) and not is_handle(value):
        return value(*subs)
    if not subs:
        return value
    if isinstance(value, Handle):
        value = HandleGroup([value])
    if hasattr(value, "free_symbols"):
        return _symbolic_index(value, subs)
    if isinstance(value, (StructArray, dict)):
        struct = _struct_from(value)
        return StructArray(struct.fields, CellArray._from(_select(struct._records, subs)))
    if isinstance(value, str):
        value = np.array([[value]], dtype=object)
        result = _select(value, subs)
        return result[0, 0] if result.size == 1 else result
    if isinstance(value, CellArray):
        return CellArray._from(_select(value, subs))
    if isinstance(value, TableArray):
        return _table_subset(value, subs)
    if isinstance(value, HandleGroup):
        positions, _ = _positions(subs[-1] if len(subs) == 1 or np.size(subs[0]) == 1 and subs[0] is not COLON
                                  else subs[0], len(value))
        if positions.size and positions.max() >= len(value):
            raise IndexError(f"Index {int(positions.max()) + 1} exceeds the {len(value)} graphics handles")
        chosen = [value[int(p)] for p in positions]
        return chosen[0] if len(chosen) == 1 else HandleGroup(chosen)
    if hasattr(value, "__getitem__") and not isinstance(value, (np.ndarray, tuple, list)):
        keys = tuple(_text(s) if _text(s) is not None else s for s in subs)
        return value[keys[0] if len(keys) == 1 else keys]
    array = _matrix(value)
    result = _select(array, subs)
    if isinstance(array, CharArray):
        return result.view(CharArray)
    return _scalar_result(result)


def _symbolic_index(value, subs):
    """An element of a symbolic matrix, or the value of a symbolic function at the given points."""
    from .symbolic_m33 import _expr, symvar

    if hasattr(value, "shape"):
        rows, columns = value.shape
        numbers = [int(np.asarray(s).reshape(-1)[0]) - 1 if s is not COLON else None for s in subs]
        if len(numbers) == 2:
            row, column = (slice(None) if n is None else n for n in numbers)
            return value[row, column]
        return value[numbers[0] % rows, numbers[0] // rows]
    variables = value.args if getattr(value, "is_Function", False) and not hasattr(value, "nargs_") \
        and type(value).__name__ == str(value.func) and all(a.is_Symbol for a in value.args) else symvar(value)
    return value.subs(dict(zip(variables, (_expr(s) for s in subs))))


def _cellarray_from(array):
    result = CellArray(array.shape, array.ravel(order="F"))
    return result


CellArray._from = staticmethod(_cellarray_from)


def braces(value, *subs):
    """``value{subs}`` as a list of values (a comma-separated list)."""
    if isinstance(value, TableArray):
        return [_table_contents(value, subs)]
    if isinstance(value, str) or isinstance(value, np.ndarray) and not isinstance(value, (CellArray, CharArray)) \
            and value.dtype.kind in "OU":  # the characters of strings
        selected = np.array([[value]], dtype=object) if isinstance(value, str) else _matrix(value)
        return [char(str(item)) for item in np.asarray(_select(selected, subs) if subs else selected).ravel(order="F")]
    if not isinstance(value, CellArray):
        raise TypeError("Brace indexing needs a cell array")
    selected = _select(value, subs) if subs else value
    return list(np.asarray(selected).ravel(order="F"))


def brace(value, *subs):
    """``value{subs}`` for one cell."""
    items = braces(value, *subs)
    if len(items) != 1:
        if not items:
            raise IndexError("Brace indexing selected no cell")
        return items[0]
    return items[0]


def end(value, position, count):
    """The value of ``end`` in subscript ``position`` (zero-based) of ``count`` subscripts."""
    if value is None:
        return 0
    if isinstance(value, StructArray):
        shape = value.shape
    elif isinstance(value, HandleGroup):
        shape = (1, len(value))
    elif isinstance(value, (dict, str, Handle)) or callable(value):
        shape = (1, 1)
    elif isinstance(value, TableArray):
        shape = (value.row_count, len(value.names))
    elif isinstance(value, Map):
        shape = (len(value), 1)
    else:
        shape = _matrix(value).shape
    if count == 1:
        return prod(shape)
    return _dims(shape, count)[position]


def _exception_field(error, name):
    if name == "message":
        return char(getattr(error, "message", None) or str(error))
    if name == "identifier":
        return char(getattr(error, "identifier", ""))
    if name == "stack":
        return _stack(error)
    if name in ("cause", "Correction"):
        return CellArray((0, 1), [])
    raise AttributeError(f"Unknown error field {name!r}")


def _stack(error):
    """The script positions an error passed through, innermost first."""
    import os

    package = os.path.dirname(os.path.abspath(__file__))
    records = []
    trace = error.__traceback__
    while trace is not None:
        code = trace.tb_frame.f_code
        if not os.path.abspath(code.co_filename).startswith(package):
            name = code.co_name if code.co_name != "<module>" else \
                os.path.splitext(os.path.basename(code.co_filename))[0]
            records.insert(0, {"file": char(code.co_filename), "name": char(name), "line": float(trace.tb_lineno)})
        trace = trace.tb_next
    return StructArray(("file", "name", "line"), CellArray((len(records), 1), records))


def _report(error):
    """The text of an error with the place where it was raised."""
    stack = _stack(error)._records.ravel(order="F")
    message = _text(_exception_field(error, "message"))
    if not len(stack):
        return char(message)
    return char(f"Error using {_text(stack[0]['name'])} (line {int(stack[0]['line'])})\n{message}")


def _field_name(name):
    text = _text(name)
    if text is None:
        raise TypeError("Dynamic field names must be text")
    return text


def field(value, name):
    """``value.name``."""
    name = _field_name(name)
    if isinstance(value, StructArray):
        if name not in value.fields:
            raise KeyError(f"Reference to a nonexistent field {name!r}")
        if value.size == 0:
            raise IndexError(f"Field {name!r} of an empty structure array")
        return value._records.ravel(order="F")[0][name]
    if isinstance(value, dict):
        if name not in value:
            raise KeyError(f"Reference to a nonexistent field {name!r}")
        return value[name]
    if isinstance(value, BaseException):
        return _exception_field(value, name)
    if isinstance(value, TableArray):
        return _table_field(value, name)
    if is_handle(value):
        return plain(value.get(name))
    if getattr(value, "_mscript_handle", False):
        attribute = getattr(value, name)
        return attribute() if callable(attribute) else attribute
    if isinstance(value, (np.ndarray, np.generic)) and value.dtype.kind in "mM":
        return _time_field(value, name)
    try:
        return value[name]
    except (TypeError, KeyError, IndexError):
        return getattr(value, name)


def _time_field(value, name):
    """Parts of points in time, such as ``t.Year``."""
    if name == "Format":
        return char("default")
    from .catalog import numeric_functions

    parts = {"Year": "year", "Month": "month", "Day": "day", "Hour": "hour", "Minute": "minute", "Second": "second"}
    if value.dtype.kind != "M" or name not in parts:
        raise KeyError(f"Reference to a nonexistent field {name!r}")
    return numeric_functions()[parts[name]](value)


def method(value, name, *arguments, nargout=1):
    """``value.name(arguments)``: a method of an object, or an index into a field."""
    name = _field_name(name)
    if isinstance(value, BaseException):
        if name in ("throw", "rethrow", "throwAsCaller"):
            raise value
        if name == "getReport":
            return _report(value)
    elif is_handle(value):
        pass
    elif not isinstance(value, (StructArray, dict, np.ndarray, TableArray)):
        attribute = getattr(value, name, None)
        if callable(attribute):
            return call(attribute, *arguments, nargout=nargout)
    return call(field(value, name), *arguments, nargout=nargout)


def fields(value, name):
    """``value.name`` of every element of a structure array (a comma-separated list)."""
    name = _field_name(name)
    if isinstance(value, StructArray):
        if name not in value.fields:
            raise KeyError(f"Reference to a nonexistent field {name!r}")
        return [record[name] for record in value._records.ravel(order="F")]
    return [field(value, name)]


# ---------------------------------------------------------------- assignment

def copy(value):
    """A copy that keeps value semantics: later writes do not change the original."""
    if isinstance(value, (int, float, complex, bool, str, np.number, np.bool_)) or value is None:
        return value
    if isinstance(value, CellArray):
        return CellArray(value.shape, (copy(item) for item in value.ravel(order="F")))
    if isinstance(value, StructArray):
        return StructArray(value.fields, CellArray(value.shape, (
            {key: copy(item) for key, item in record.items()} for record in value._records.ravel(order="F"))))
    if isinstance(value, np.ndarray):
        return value.copy()
    if isinstance(value, dict):
        return {key: copy(item) for key, item in value.items()}
    if callable(value) or getattr(value, "_mscript_handle", False) or isinstance(value, TableArray):
        return value
    try:
        return _copy_module.deepcopy(value)
    except Exception:
        return value


def _fill_value(dtype):
    if dtype.kind == "U":
        return "\x00"
    if dtype == object:
        return None
    return 0


def _grow(array, shape):
    """Enlarge an array to at least ``shape``, padding with zeros (empty cells for cells)."""
    target = tuple(max(a, b) for a, b in zip(array.shape + (1,) * (len(shape) - array.ndim), shape))
    if target == array.shape:
        return array
    if isinstance(array, CellArray):
        grown = CellArray(target, (_empty() for _ in range(prod(target))))
    else:
        grown = np.full(target, _fill_value(array.dtype), dtype=array.dtype)
        if isinstance(array, CharArray):
            grown = grown.view(CharArray)
    source = array.reshape(array.shape + (1,) * (len(target) - array.ndim))
    grown[tuple(slice(0, n) for n in source.shape)] = source
    return grown


def _result_dtype(array, value):
    if isinstance(array, CellArray):
        return array.dtype
    value_array = np.asarray(value)
    if array.size == 0 and array.dtype == float and value_array.dtype.kind in "bUc":
        return value_array.dtype
    if array.dtype.kind == "U" and value_array.dtype.kind == "U":
        return array.dtype
    if array.dtype.kind == "U" or value_array.dtype.kind == "U":
        return np.dtype(float) if array.dtype.kind != "U" else array.dtype
    if array.dtype == bool and value_array.dtype != bool:
        return np.result_type(float, value_array.dtype)
    if array.dtype.kind in "iu" and value_array.dtype.kind == "f":
        return array.dtype
    return np.result_type(array.dtype, value_array.dtype)


def _target_array(target, value):
    if target is None:
        if isinstance(value, CharArray):
            return np.zeros((0, 0), dtype="U1").view(CharArray)
        if isinstance(value, CellArray):
            return CellArray((0, 0), [])
        return np.zeros((0, 0), dtype=np.asarray(value).dtype if np.asarray(value).dtype.kind in "bc" else float)
    if isinstance(target, CellArray) or isinstance(target, CharArray):
        return target if target.ndim >= 2 else target.reshape(1, -1)
    return _matrix(target)


def _assign_positions(array, subs):
    """Positions for an assignment, growing the array when they exceed it."""
    if len(subs) == 1:
        count = array.size
        positions, colon = _positions(subs[0], count)
        needed = int(positions.max()) + 1 if positions.size else 0
        if needed > count:
            if array.ndim == 2 and array.shape[0] in (0, 1) and (array.shape[0] == 1 or array.shape[1] == 0):
                array = _grow(array, (1, needed))
            elif array.ndim == 2 and array.shape[1] == 1:
                array = _grow(array, (needed, 1))
            else:
                raise IndexError("A linear index assignment cannot enlarge a matrix")
        return array, (positions,), True
    dims = _dims(array.shape, len(subs))
    selected = []
    for sub, length in zip(subs, dims):
        positions, _ = _positions(sub, length)
        selected.append(positions)
    needed = tuple(max(int(p.max()) + 1 if p.size else 0, n) for p, n in zip(selected, dims))
    if needed != dims:
        if len(subs) < array.ndim and array.size:
            raise IndexError("An assignment cannot enlarge folded dimensions")
        array = _grow(array, needed)
    return array, tuple(selected), False


def _store(array, subs, value, brace=False):
    """Write ``value`` into ``array(subs)``, or into ``array{subs}`` when ``brace``; return the array."""
    array, positions, linear = _assign_positions(array, subs)
    count = prod(p.size for p in positions)
    if isinstance(array, CellArray):
        if isinstance(value, CellArray) and not brace:
            values = list(value.ravel(order="F"))
        else:
            values = [value]
    elif array.dtype.kind in "OU" and not isinstance(array, CharArray) or isinstance(value, str) and not array.size:
        texts = value.ravel(order="F") if isinstance(value, np.ndarray) and not isinstance(value, CharArray) else [value]
        values = np.empty(len(texts), dtype=object)
        values[:] = [_text(v) if _text(v) is not None else v if isinstance(v, str) else str(v) for v in texts]
        array = array.astype(object) if array.dtype.kind != "O" else array
        for position in np.ndindex(*array.shape):
            if not isinstance(array[position], str):  # new elements between the old ones
                array[position] = ""
    else:
        source = value
        if isinstance(source, CharArray) and array.dtype.kind != "U":
            source = _numeric(source)
        values = np.asarray(source)
        if values.dtype == object:
            raise TypeError("Cannot store this value in a numeric array")
        values = values.ravel(order="F")
    if len(values) not in (1, count):
        raise ValueError(f"Assignment of {len(values)} elements into {count} positions")
    if not isinstance(array, CellArray) and array.dtype.kind != "O":
        dtype = _result_dtype(array, values)
        if dtype != array.dtype:
            array = array.astype(dtype)
            if isinstance(value, CharArray) or array.dtype.kind == "U":
                array = array.view(CharArray)
    if linear:
        flat_positions = positions[0]
        coordinates = np.unravel_index(flat_positions, array.shape, order="F")
        if isinstance(array, CellArray):
            for k in range(flat_positions.size):
                array[tuple(c[k] for c in coordinates)] = values[0] if len(values) == 1 else values[k]
        elif flat_positions.size:
            array[coordinates] = values[0] if len(values) == 1 else values
        return array
    dims = _dims(array.shape, len(subs))
    view = array.reshape(dims, order="F")
    shared = np.shares_memory(view, array)
    grid = np.ix_(*positions)
    if isinstance(array, CellArray):
        selected_shape = tuple(p.size for p in positions)
        block = np.empty(selected_shape, dtype=object)
        flat_block = block.reshape(-1, order="F")
        for k in range(count):
            flat_block[k] = values[0] if len(values) == 1 else values[k]
        view[grid] = block
    elif len(values) == 1:
        view[grid] = values[0]
    else:
        view[grid] = np.asarray(values).reshape(tuple(p.size for p in positions), order="F")
    if not shared:
        array = view.reshape(array.shape, order="F")
    return array


def _owned(value):
    """An array that may be written in place: a writeable array with its own data."""
    if isinstance(value, np.ndarray) and value.base is None and value.flags.writeable:
        return value
    if isinstance(value, np.ndarray):
        return value.copy(order="F")
    return value


def _paren_assign(target, subs, value):
    if isinstance(target, HandleGroup) or is_handle(value) and not isinstance(target, (CellArray, StructArray, Map)):
        if isinstance(target, Handle):
            target = HandleGroup([target])
        elif not isinstance(target, HandleGroup):
            size_before = 0 if target is None else np.size(target)
            target = HandleGroup()
            target.items.extend([None] * size_before)
        target.put(int(np.asarray(subs[-1] if np.size(subs[0]) == 1 else subs[0]).reshape(-1)[0]) - 1, value)
        return target
    if hasattr(value, "free_symbols") and hasattr(target, "free_symbols") and not hasattr(target, "shape"):
        return value  # f(t) = expression defines a symbolic function
    if isinstance(target, Map):
        if len(subs) != 1:
            raise IndexError("A map takes one key")
        target[subs[0]] = value
        return target
    if isinstance(target, (StructArray, dict)) or (
            isinstance(value, (StructArray, dict)) and (target is None or _is_empty_matrix(target))):
        struct = _struct_from(target)
        incoming = _struct_from(value)
        fields = struct.fields + tuple(f for f in incoming.fields if f not in struct.fields)
        empty_record = {f: _empty() for f in fields}
        records = struct._records.copy(order="F") if struct.size else CellArray((0, 0), [])
        records = CellArray._from(np.asarray(records))
        records = _store(records, subs, CellArray._from(np.asarray([
            {f: copy(r.get(f, _empty())) for f in fields} for r in incoming._records.ravel(order="F")],
            dtype=object).reshape(incoming.shape, order="F")) if incoming.size != 1 else
            {f: copy(incoming._records.ravel(order="F")[0].get(f, _empty())) for f in fields})
        flat = records.reshape(-1, order="F")
        for k in range(flat.size):
            record = flat[k]
            if record is None or _is_empty_matrix(record):
                flat[k] = dict(empty_record)
            else:
                for f in fields:
                    record.setdefault(f, _empty())
        return StructArray(fields, CellArray._from(np.asarray(records)))
    if isinstance(target, CellArray) and not isinstance(value, CellArray):
        value = CellArray((1, 1), [value])
    if isinstance(target, str):
        target = np.array([[target]], dtype=object)
    array = _owned(_target_array(target, value))
    result = _store(array, subs, value)
    return result


def delete(target, *subs):
    """``target(subs) = []``."""
    if isinstance(target, HandleGroup):
        removed = {int(p) for p in _positions(subs[-1], len(target))[0]}
        return HandleGroup([h for k, h in enumerate(target) if k not in removed])
    if isinstance(target, (StructArray, dict)):
        struct = _struct_from(target)
        return StructArray(struct.fields, delete(struct._records, *subs))
    if isinstance(target, TableArray):
        return _table_delete(target, subs)
    array = _matrix(target)
    if len(subs) == 1:
        flat = array.reshape(-1, order="F")
        positions, colon = _positions(subs[0], flat.size)
        keep = np.ones(flat.size, dtype=bool)
        keep[positions] = False
        remaining = flat[keep]
        if colon:
            shape = (0, 0)
        elif array.ndim == 2 and array.shape[1] == 1 and array.shape[0] != 1:
            shape = (remaining.size, 1)
        else:
            shape = (1, remaining.size)
        result = remaining.reshape(shape, order="F")
    else:
        dims = _dims(array.shape, len(subs))
        view = array.reshape(dims, order="F")
        partial = [k for k, s in enumerate(subs)
                   if not (s is COLON or _positions(s, dims[k])[0].size == dims[k])]
        if len(partial) > 1:
            raise IndexError("A null assignment can have only one non-colon index")
        if not partial:
            result = np.zeros((0,) + dims[1:], dtype=array.dtype)
        else:
            axis = partial[0]
            positions, _ = _positions(subs[axis], dims[axis])
            result = np.delete(view, positions, axis=axis)
    if isinstance(array, CellArray):
        return CellArray._from(np.asarray(result))
    if isinstance(array, CharArray):
        return np.asarray(result).view(CharArray)
    return result


def _set_field(target, name, value):
    if isinstance(target, (np.ndarray, np.generic)) and target.dtype.kind in "mM" and name in ("Format", "TimeZone"):
        return target  # times are always displayed in one format
    if isinstance(target, TableArray):
        return _table_set_field(target, name, value)
    if getattr(target, "_mscript_handle", False):
        target.assign(name, value)
        return target
    struct = _struct_from(target)
    if struct.size == 0:
        struct = StructArray(struct.fields, CellArray((1, 1), [{f: _empty() for f in struct.fields}]))
    if struct.size != 1:
        raise ValueError("Assign the field of one structure element at a time")
    record = dict(struct._records.ravel(order="F")[0])
    record[name] = value
    fields = struct.fields if name in struct.fields else struct.fields + (name,)
    return StructArray(fields, CellArray(struct.shape, [record]))


def _get_existing(container, step):
    """The current value at one step of an assignment path, or None."""
    try:
        if isinstance(step, tuple):
            if container is None:
                return None
            if isinstance(container, (StructArray, dict)):
                struct = _struct_from(container)
                if end(struct, 0, 1) == 0:
                    return None
                return index(struct, *step)
            return index(container, *step)
        if isinstance(step, list):
            if not isinstance(container, CellArray):
                return None
            return brace(container, *step)
        if container is None or _is_empty_matrix(container):
            return None
        if isinstance(container, TableArray) and step == "Properties":
            return _table_properties(container)
        return field(container, step)
    except (IndexError, KeyError, TypeError, AttributeError):
        return None


def set(target, value, *steps):
    """Assign along an index path and return the new value of the root.

    A field step is a name, a parenthesis step is a tuple of subscripts and a brace step is a list
    of subscripts. The root is written in place when it owns its data; nested values are copied.
    """
    step, rest = steps[0], steps[1:]
    if rest:
        current = _get_existing(target, step)
        if isinstance(step, tuple) and isinstance(rest[0], str) and current is not None \
                and isinstance(current, StructArray) and current.size == 0:
            current = None
        value = set(copy(current) if current is not None else None, value, *rest)
    elif not isinstance(step, tuple):
        value = copy(value)
    if isinstance(step, tuple):
        return _paren_assign(target, step, value)
    if isinstance(step, list):
        if isinstance(target, TableArray):
            return _table_brace_assign(target, step, value)
        if target is None or _is_empty_matrix(target):
            target = CellArray((0, 0), [])
        if not isinstance(target, CellArray):
            raise TypeError("Brace assignment needs a cell array")
        array = target if target.base is None else CellArray._from(np.asarray(target).copy())
        return _store(array, step, value, brace=True)
    return _set_field(target, _field_name(step), value)


# ---------------------------------------------------------------- calls and functions

def outputs(result, count):
    """The first ``count`` values of a multi-output result."""
    if not isinstance(result, (tuple, list)):
        if count == 1:
            return result
        raise ValueError(f"The function returned one value but {count} were requested")
    if len(result) < count:
        raise ValueError(f"The function returned {len(result)} values but {count} were requested")
    return tuple(result[:count]) if count > 1 else result[0]


def _accepts_nargout(function):
    code = getattr(function, "__code__", None)
    if code is not None and not hasattr(function, "__wrapped__"):
        return "nargout" in code.co_varnames[:code.co_argcount + code.co_kwonlyargcount]
    try:
        return "nargout" in inspect.signature(function).parameters
    except (TypeError, ValueError):
        return False


def call(function, *arguments, nargout=1):
    """Call a function value with a number of requested outputs."""
    if not callable(function) or isinstance(function, (np.ndarray, StructArray)) or is_handle(function):
        return index(function, *arguments)
    if nargout != 1 and _accepts_nargout(function):
        result = function(*arguments, nargout=nargout)
    else:
        result = function(*arguments)
    if nargout >= 2:
        return outputs(result, int(nargout))
    return result


def _count_check(count, low, high, few, many):
    low_value = float(np.asarray(low).reshape(-1)[0])
    high_value = float(np.asarray(high).reshape(-1)[0])
    if count < low_value:
        raise MScriptError(few, "narginchk:notEnoughInputs" if "input" in few else "nargoutchk:notEnoughOutputs")
    if count > high_value:
        raise MScriptError(many, "narginchk:tooManyInputs" if "input" in many else "nargoutchk:tooManyOutputs")


def narginchk(count, low, high):
    """``narginchk(minArgs, maxArgs)``: raise an error when a function received too few or too many inputs."""
    _count_check(float(count), low, high, "Not enough input arguments.", "Too many input arguments.")


def nargoutchk(count, low, high):
    """``nargoutchk(minArgs, maxArgs)``: raise an error when a function was asked for too few or too many outputs."""
    _count_check(float(count), low, high, "Not enough output arguments.", "Too many output arguments.")


def nargin(*parameters):
    """The number of arguments a translated function received (absent ones are None)."""
    count = len(parameters)
    while count and parameters[count - 1] is None:
        count -= 1
    return float(count)


def varargin(values):
    return CellArray((1, len(values)), [copy(v) for v in values])


def return_(nargout, scope, *names):
    """The outputs of a translated function for ``nargout`` requested values."""
    values = []
    for name in names:
        if name == "varargout" and name is names[-1]:
            extra = scope.get("varargout")
            if isinstance(extra, CellArray):
                values.extend(extra.ravel(order="F"))
            continue
        values.append(scope.get(name))
    if nargout <= 1:
        if not values or values[0] is None:
            if nargout == 1 and names and names[0] != "varargout" and names[0] not in scope:
                return None
            return values[0] if values else None
        return values[0]
    missing = [name for name, value in zip(names, values[:nargout]) if value is None]
    if len(values) < nargout:
        raise ValueError(f"Too many output arguments: {nargout} requested")
    if missing:
        raise ValueError(f"Output argument {missing[0]!r} was not assigned")
    return tuple(values[:nargout])


def case(subject, value):
    """Whether a ``switch`` subject matches a ``case`` value or one of a cell of values."""
    if isinstance(value, CellArray):
        return any(case(subject, item) for item in value.ravel(order="F"))
    subject_text, value_text = _text(subject), _text(value)
    if subject_text is not None or value_text is not None:
        return subject_text is not None and subject_text == value_text
    try:
        a, b = _numeric(subject), _numeric(value)
    except (TypeError, ValueError):
        return False
    return a.size == 1 and b.size == 1 and bool(a.reshape(-1)[0] == b.reshape(-1)[0])


# ---------------------------------------------------------------- display

def _format_number(value):
    if isinstance(value, (bool, np.bool_)):
        return str(int(value))
    if isinstance(value, complex) or np.iscomplexobj(value):
        value = complex(value)
        sign = "+" if value.imag >= 0 else "-"
        return f"{_format_number(value.real)} {sign} {_format_number(abs(value.imag))}i"
    value = float(value)
    if value != value:
        return "NaN"
    if value in (float("inf"), float("-inf")):
        return "Inf" if value > 0 else "-Inf"
    if value.is_integer() and abs(value) < 1e10:
        return str(int(value))
    if 1e-4 <= abs(value) < 1e5:
        return f"{value:.4f}"
    return f"{value:.4e}"


def _time_text(value):
    """A point in time or a duration without a fraction that is zero."""
    if np.isnat(value):
        return "NaT" if value.dtype.kind == "M" else "NaN"
    if value.dtype.kind == "M":
        text = str(value.astype("datetime64[us]")).replace("T", " ")
        return text.rstrip("0").rstrip(".") if "." in text else text
    ticks = int(value.astype("timedelta64[us]").astype(np.int64))
    seconds, fraction = divmod(abs(ticks), 1_000_000)
    text = f"{'-' if ticks < 0 else ''}{seconds // 3600:02d}:{seconds // 60 % 60:02d}:{seconds % 60:02d}"
    return text + (f".{fraction:06d}".rstrip("0") if fraction else "")


def _format(value):
    text = _text(value)
    if text is not None and not isinstance(value, str):
        return f"'{text}'", False
    if isinstance(value, str):
        return f'"{value}"', False
    if isinstance(value, (StructArray, dict)):
        struct = _struct_from(value)
        if struct.size != 1:
            return f"{'x'.join(map(str, struct.shape))} struct array with fields:\n" + "\n".join(
                f"    {name}" for name in struct.fields), True
        record = struct._records.ravel(order="F")[0]
        width = max((len(name) for name in struct.fields), default=0)
        lines = []
        for name in struct.fields:
            item, block = _format(record[name])
            if block:
                item = "[" + "x".join(map(str, np.shape(record[name]))) + " " + type(record[name]).__name__ + "]"
            lines.append(f"    {name.rjust(width)}: {item}")
        return "struct with fields:\n\n" + "\n".join(lines), True
    if isinstance(value, CellArray):
        return _format_cell(value), True
    if isinstance(value, TableArray):
        return _format_table(value), True
    if getattr(value, "_mscript_handle", False):
        return repr(value), False
    if getattr(value, "unscaled_covariance", COLON) is not COLON or getattr(type(value), "_model_algebra", False):
        return str(value), True
    if callable(value):
        return f"@{getattr(value, '__name__', 'function')}", False
    if isinstance(value, (int, float, complex, bool, np.number, np.bool_)) and not isinstance(value, np.timedelta64):
        return _format_number(value), False
    if hasattr(value, "tocoo") and hasattr(value, "nnz"):
        entries = value.tocoo()
        order = np.lexsort((entries.row, entries.col))
        labels = [f"({entries.row[k] + 1},{entries.col[k] + 1})" for k in order]
        width = max(map(len, labels), default=0)
        lines = [f"   {label:<{width}}   {_format_number(entries.data[k])}" for label, k in zip(labels, order)]
        return "\n".join(lines) or f"   All zero sparse: {value.shape[0]}x{value.shape[1]}", True
    if type(value).__module__.startswith("sympy") and not hasattr(value, "shape"):
        return str(value).replace("**", "^"), False
    try:
        array = _matrix(value)
    except Exception:
        return str(value), True
    if array.dtype.kind in "mM":
        texts = [[_time_text(v) for v in row] for row in array] if array.ndim == 2 else [[str(array)]]
        return ("   ".join(texts[0]), False) if array.size == 1 else (
            "\n".join("   " + "   ".join(row) for row in texts), True)
    if array.dtype.kind in "OU" and array.ndim == 2 and all(isinstance(v, str) for v in array.ravel()):
        if isinstance(value, CharArray):
            return "\n".join("    " + "".join(row) for row in np.asarray(array)), True
        if array.size == 1:
            return f'"{array[0, 0]}"', False
        width = max((len(v) for v in array.ravel()), default=0) + 2
        return "\n".join("    " + "    ".join(f'"{v}"'.ljust(width) for v in row) for row in array), True
    if array.dtype.kind not in "biufc":
        return str(value), True
    if array.size == 1:
        return _format_number(array.reshape(-1)[0]), False
    if array.size == 0:
        return "[]" if array.shape == (0, 0) else f"{'x'.join(map(str, array.shape))} empty", False
    if array.ndim > 2:
        return str(array), True
    finite = array[np.isfinite(array)] if not np.iscomplexobj(array) else array.real
    integral = not np.iscomplexobj(array) and np.all(np.equal(np.mod(finite, 1), 0))
    rows = []
    largest = np.max(np.abs(finite[finite != 0]), initial=0)
    if not integral and not np.iscomplexobj(array) and (largest >= 1e5 or 0 < largest < 1e-3):
        texts = [[f"{v:.4e}" if np.isfinite(v) else _format_number(v) for v in row] for row in array]
        width = max(len(cell) for row in texts for cell in row) + 3
        return "\n".join("".join(cell.rjust(width) for cell in row) for row in texts), True
    for row in array:
        if integral:
            cells = [_format_number(v) for v in row]
        else:
            cells = [_format_number(v) if not v or not np.isfinite(v) or np.iscomplexobj(v) else f"{float(v):.4f}"
                     for v in row]
        rows.append(cells)
    width = max(len(cell) for row in rows for cell in row) + 3
    return "\n".join("".join(cell.rjust(width) for cell in row) for row in rows), True


def _brief(value):
    text, block = _format(value)
    if block or "\n" in text:
        shape = np.shape(value) if not isinstance(value, TableArray) else (value.row_count, len(value.names))
        kind = {CellArray: "cell", TableArray: "table", StructArray: "struct"}.get(type(value), "double")
        return "[" + "x".join(map(str, shape)) + " " + kind + "]"
    return text


def _format_cell(value):
    if value.ndim != 2 or value.size == 0 or value.size > 200:
        return "{" + "x".join(map(str, value.shape)) + " cell}"
    rows = [[_brief(item) for item in row] for row in value]
    width = max(len(cell) for row in rows for cell in row)
    return "  {" + "\n   ".join("  ".join(cell.ljust(width) for cell in row) for row in rows) + "}"


def _format_table(table):
    header = [""] + list(table.names) if table.row_names is not None else list(table.names)
    rows = []
    for r in range(table.row_count):
        cells = [] if table.row_names is None else [str(table.row_names[r])]
        for column in table.columns:
            item = column[r]
            if isinstance(column, CellArray):
                item = item.reshape(-1)[0] if np.size(item) == 1 else item
            cells.append(_brief(item))
        rows.append(cells)
    widths = [max([len(header[k])] + [len(row[k]) for row in rows]) for k in range(len(header))]
    line = lambda cells: "    " + "    ".join(c.rjust(w) for c, w in zip(cells, widths))
    rule = "    " + "    ".join("_" * w if h else " " * w for h, w in zip(header, widths))
    return "\n".join([line(header), rule, ""] + [line(row) for row in rows])


def disp(value):
    """Display a value without its name."""
    text = _text(value)
    if text is not None:
        print(text if not isinstance(value, np.ndarray) or value.ndim < 2 or value.shape[0] <= 1
              else "\n".join("".join(row) for row in np.asarray(value)))
        return
    if isinstance(value, np.ndarray) and value.size == 0:
        return
    formatted, _ = _format(value)
    print(formatted)


def show(name, value):
    """Print ``name = value`` like a statement without a semicolon."""
    if value is None:
        return
    text, block = _format(value)
    if block:
        print(f"{name} =\n\n{text}\n")
    else:
        print(f"{name} = {text}")


def echo(value):
    """Display the result of a call statement without a semicolon."""
    if value is not None:
        show("ans", value)


# ---------------------------------------------------------------- language functions

def error_from(identifier, message="", *values):
    """An error object from an identifier, a message format and its values."""
    from .display_m27 import sprintf

    text = _text(message)
    return MScriptError(_text(sprintf(text, *values)) if values else text, _text(identifier) or "")


def error(*arguments):
    if not arguments:
        return None
    first = arguments[0]
    if isinstance(first, (StructArray, dict)):
        struct = _struct_from(first)
        record = struct._records.ravel(order="F")[0] if struct.size else {}
        raise MScriptError(_text(record.get("message", "")) or "", _text(record.get("identifier", "")) or "")
    if isinstance(first, BaseException):
        raise first
    text = _text(first)
    if text is None:
        raise TypeError("error needs a message text")
    identifier = ""
    if len(arguments) > 1 and _is_identifier(text) and _text(arguments[1]) is not None:
        identifier, arguments = text, arguments[1:]
        text = _text(arguments[0])
    if len(arguments) > 1 or identifier:
        from .display_m27 import sprintf

        text = _text(sprintf(text, *arguments[1:]))
    raise MScriptError(text, identifier)


def _is_identifier(text):
    parts = text.split(":")
    return len(parts) >= 2 and all(part and part.replace("_", "a").replace("-", "a").isalnum() for part in parts) \
        and " " not in text


def warning(*arguments):
    if not arguments:
        return None
    text = _text(arguments[0])
    if text is None:
        return None
    if text.lower() in ("on", "off", "query", "error"):
        return None
    identifier = ""
    if len(arguments) > 1 and _is_identifier(text) and ":" in text and _text(arguments[1]) is not None:
        identifier, arguments = text, arguments[1:]
        text = _text(arguments[0])
    if len(arguments) > 1:
        from .display_m27 import sprintf

        text = _text(sprintf(text, *arguments[1:]))
    _warn(text, identifier)
    return None


_LAST_WARNING = ["", ""]


def _warn(message, identifier=""):
    _LAST_WARNING[:] = [message, identifier]
    print(f"Warning: {message}")


def rethrow(error_value):
    if isinstance(error_value, (StructArray, dict)):
        error(error_value)
    raise error_value


def assert_(condition, *message):
    if not true(condition):
        if message:
            error(*message)
        raise MScriptError("Assertion failed.")


_TIMERS = {"start": None}


def tic():
    _TIMERS["start"] = time.perf_counter()
    return None


def toc(start=None):
    reference = _TIMERS["start"] if start is None else start
    if reference is None:
        raise MScriptError("Call tic before toc")
    elapsed = time.perf_counter() - reference
    print(f"Elapsed time is {elapsed:.6f} seconds.")
    return elapsed


def clc():
    return None


def drawnow(*arguments):
    return None


def format_(*arguments):
    return None


def shading(*arguments):
    return None


def pause(seconds=None, *arguments):
    if seconds is not None and _text(seconds) is None:
        value = float(np.asarray(seconds).reshape(-1)[0])
        if 0 < value <= 60:
            time.sleep(value)
    return None


def spread(target, produce, *steps):
    """Assign one output of ``produce(count)`` to each element that the left side selects."""
    last = steps[-1]
    if isinstance(last, list):
        base = target if len(steps) == 1 else _get_existing(target, steps[0])
        shape = tuple(end(base, k, len(last)) for k in range(len(last)))
        chosen = [np.arange(n) if s is COLON else _positions(s, n)[0] for s, n in zip(last, shape)]
        places = [[float(p) + 1 for p in reversed(combination)]
                  for combination in product(*(np.ravel(c) for c in reversed(chosen)))]
        paths = [(*steps[:-1], place) for place in places]
    else:
        if len(steps) == 2 and not isinstance(steps[0], tuple):
            paths = [steps]
        else:
            count = 1 if target is None or _is_empty_matrix(target) else end(target, 0, 1)
            if len(steps) == 2:
                if len(steps[0]) != 1:
                    raise ValueError("Select the elements of a structure array with one index")
                subs = steps[0][0]
                numbers = np.arange(count) if subs is COLON else np.ravel(_positions(subs, count)[0])
            else:
                numbers = np.arange(count)
            paths = [((float(p) + 1,), last) for p in numbers] if count != 1 or len(steps) == 2 else [(last,)]
    if not paths:
        return target
    values = produce(len(paths))
    values = list(values) if isinstance(values, (tuple, list)) else [values]
    if len(values) < len(paths):
        raise ValueError(f"The right side returned {len(values)} values but {len(paths)} were requested")
    for path, value in zip(paths, values):
        target = set(target, value, *path)
    return target


def feval(function, *arguments, nargout=1):
    """Call a function given by a handle or its name, or evaluate a fitted object."""
    text = _text(function)
    if text is not None:
        import builtins

        scope = inspect.currentframe().f_back.f_globals
        try:
            function = scope[text]
        except KeyError:
            function = getattr(builtins, text, None)
        if function is None:
            raise NameError(f"Unknown function {text!r}")
    if not callable(function):
        from .optim_curve_m34 import feval as evaluate

        return evaluate(function, *arguments)
    return call(function, *arguments, nargout=nargout)


def deal(*values, nargout=1):
    if len(values) == 1:
        return values[0] if nargout <= 1 else tuple(copy(values[0]) for _ in range(nargout))
    if nargout > 1 and len(values) != nargout:
        raise ValueError("deal needs one input or one input per output")
    return values[0] if nargout <= 1 else tuple(values)


def class_(value):
    if isinstance(value, CharArray):
        return char("char")
    if isinstance(value, str):
        return char("string")
    if isinstance(value, CellArray):
        return char("cell")
    if isinstance(value, (StructArray, dict)):
        return char("struct")
    if isinstance(value, BaseException):
        return char("MException")
    if isinstance(value, TableArray):
        return char("table")
    if isinstance(value, Map):
        return char("Map")
    if hasattr(value, "free_symbols"):
        return char("sym")
    if is_handle(value) or getattr(value, "_mscript_handle", False):
        return char(value.get("Type") if isinstance(value, Handle) else type(value).__name__)
    if callable(value):
        return char("function_handle")
    if isinstance(value, (bool, np.bool_)):
        return char("logical")
    array = np.asarray(value)
    if array.dtype == bool:
        return char("logical")
    names = {"f8": "double", "f4": "single", "c16": "double", "c8": "single", "i1": "int8", "i2": "int16",
             "i4": "int32", "i8": "int64", "u1": "uint8", "u2": "uint16", "u4": "uint32", "u8": "uint64"}
    if isinstance(value, (int, float, complex)):
        return char("double")
    return char(names.get(f"{array.dtype.kind}{array.dtype.itemsize}", array.dtype.name))


def func2str(function):
    return char(getattr(function, "__mscript_source__", None) or getattr(function, "__name__", "function"))


def str2func(text):
    text = _text(text)
    if text is None:
        raise TypeError("str2func needs text")
    text = text.strip()
    if not text.startswith("@"):
        import builtins

        caller = inspect.currentframe().f_back
        scope = caller.f_globals if caller is not None else {}
        try:
            return scope[text]
        except KeyError:
            if hasattr(builtins, text):
                return getattr(builtins, text)
            raise NameError(f"Unknown function {text!r}") from None
    from .mscript import translate_expression

    caller = inspect.currentframe().f_back
    python = translate_expression(text)
    function = eval(python, caller.f_globals if caller is not None else {})
    function.__mscript_source__ = text
    return function


def isstruct(value):
    return isinstance(value, (StructArray, dict))


def size(value, *dimensions, nargout=1):
    """``size`` with one output per dimension, the last one folding the remaining dimensions."""
    if isinstance(value, (HandleGroup, Handle)):
        value = np.zeros((1, len(value) if isinstance(value, HandleGroup) else 1))
    elif isinstance(value, Map):
        value = np.zeros((len(value), 1))
    shape = value.shape if isinstance(value, StructArray) else (value.row_count, len(value.names)) \
        if isinstance(value, TableArray) else (
        (1, 1) if isinstance(value, (dict, str)) or callable(value) else _matrix(value).shape)
    if dimensions:
        result = tuple(float(shape[int(d) - 1]) if int(d) <= len(shape) else 1.0
                       for d in np.asarray(dimensions, dtype=float).ravel())
        return result[0] if len(result) == 1 else np.array([result])
    if nargout <= 1:
        return np.array([shape], dtype=float)
    folded = _dims(shape, nargout)
    return tuple(float(n) for n in folded)


def stored(scope, name):
    """The value of a global or persistent variable, empty on first use."""
    return scope.get(name, _empty())


def clear_variables(scope, *names, keep=()):
    """Remove all or the matching workspace variables; functions defined by the translated file stay."""
    from fnmatch import fnmatchcase

    kept = [f"{name}_" if name in ("lambda", "print", "char") else name for name in keep]
    for name in [n for n in scope if isinstance(n, str) and n.isidentifier() and not n.startswith("__")]:
        value = scope[name]
        if inspect.isfunction(value) and value.__name__ != "<lambda>":
            continue
        if inspect.ismodule(value) or any(fnmatchcase(name, pattern) for pattern in kept):
            continue
        if names and not any(fnmatchcase(name, pattern) for pattern in names):
            continue
        del scope[name]
        value = None  # objects with a cleanup task end here


def text(value):
    """Python text for a graphics or option argument (character rows become strings)."""
    converted = _text(value)
    return converted if converted is not None else value


def range_of(value, dim=None):
    """The difference between the largest and the smallest element (``range`` of a sample)."""
    array = _numeric(value)
    if dim is None:
        axis = next((k for k, n in enumerate(array.shape) if n != 1), 0)
    else:
        axis = int(np.asarray(dim).reshape(-1)[0]) - 1
    if array.size == 0:
        return np.zeros((0, 0))
    result = np.max(array, axis=axis, keepdims=True) - np.min(array, axis=axis, keepdims=True)
    return _scalar_result(result)


def inputname(names, position):
    """The variable name of an argument of the calling statement, or '' for an expression."""
    k = int(np.asarray(position).reshape(-1)[0]) - 1
    return char(names[k] if 0 <= k < len(names) else "")


# ---------------------------------------------------------------- tables

def _table_properties(table):
    from .text_chars_m26 import char as make_char

    names = CellArray((1, len(table.names)), [make_char(n) for n in table.names])
    rows = CellArray((0, 0), []) if table.row_names is None else CellArray(
        (len(table.row_names), 1), [make_char(n) for n in table.row_names])
    return StructArray(("VariableNames", "RowNames", "Description"),
                       CellArray((1, 1), [{"VariableNames": names, "RowNames": rows,
                                           "Description": make_char("")}]))


def _table_field(table, name):
    if name == "Properties":
        return _table_properties(table)
    if name in table.names:
        column = table.columns[table.names.index(name)]
        return column
    if name in ("Row", "RowNames"):
        return CellArray((0, 0), []) if table.row_names is None else CellArray(
            (len(table.row_names), 1), [char(n) for n in table.row_names])
    raise KeyError(f"The table has no variable {name!r}")


def _text_list(value, label):
    if isinstance(value, CellArray):
        items = [_text(item) for item in value.ravel(order="F")]
    elif _text(value) is not None:
        items = [_text(value)]
    else:
        items = [str(item) for item in np.asarray(value, dtype=object).ravel(order="F")]
    if any(item is None for item in items):
        raise TypeError(f"{label} must be text")
    return items


def _table_set_field(table, name, value):
    from .tables_m26 import _build_table, _column

    if name == "Properties":
        struct = _struct_from(value)
        record = struct._records.ravel(order="F")[0]
        names = _text_list(record.get("VariableNames", table.names), "VariableNames")
        rows = record.get("RowNames")
        row_names = None if rows is None or (isinstance(rows, np.ndarray) and rows.size == 0) \
            else _text_list(rows, "RowNames")
        return _build_table(list(table.columns), table.row_count, names, row_names)
    columns, names = list(table.columns), list(table.names)
    if _is_empty_matrix(value) and name in names and table.row_count:
        keep = [k for k, n in enumerate(names) if n != name]
        return TableArray(tuple(names[k] for k in keep), tuple(columns[k] for k in keep), table.row_count,
                          table.row_names)
    column = _column(value)
    if table.names and column.shape[0] != table.row_count:
        if column.shape[0] == 1 and column.shape[1] == table.row_count:
            column = column.reshape(-1, 1)
        else:
            raise ValueError("A table variable needs one row per table row")
    if name in names:
        columns[names.index(name)] = column
    else:
        columns.append(column)
        names.append(name)
    rows = column.shape[0] if not table.names else table.row_count
    return _build_table(columns, rows, names, table.row_names)


def _is_names(value):
    return isinstance(value, CellArray) or isinstance(value, np.ndarray) and value.dtype == object \
        and all(isinstance(item, str) for item in value.ravel())


def _table_positions(table, subs):
    if len(subs) != 2:
        raise IndexError("Index a table with rows and variables: T(rows, vars)")
    rows_sub, columns_sub = subs
    if table.row_names is not None and (_text(rows_sub) is not None and rows_sub is not COLON
                                        or _is_names(rows_sub)):
        wanted = _text_list(rows_sub, "Row names")
        rows = np.array([table.row_names.index(n) for n in wanted], dtype=np.int64)
    else:
        rows, _ = _positions(rows_sub, table.row_count)
    if columns_sub is not COLON and (_text(columns_sub) is not None or _is_names(columns_sub)):
        wanted = _text_list(columns_sub, "Variable names")
        columns = [table.names.index(n) for n in wanted]
    else:
        positions, _ = _positions(columns_sub, len(table.names))
        columns = [int(p) for p in positions]
    if rows.size and rows.max() >= table.row_count:
        raise IndexError("Row index exceeds the table height")
    return rows, columns


def _table_concat(parts, axis):
    from .tables_m26 import _build_table

    if axis == 1:
        if not all(isinstance(p, TableArray) and p.row_count == parts[0].row_count for p in parts):
            raise ValueError("Tables joined side by side need the same number of rows")
        names = [n for p in parts for n in p.names]
        columns = [c for p in parts for c in p.columns]
        return _build_table(columns, parts[0].row_count, names, parts[0].row_names)
    columns = list(parts[0].columns)
    rows = parts[0].row_count
    for part in parts[1:]:
        if isinstance(part, TableArray):
            if list(part.names) != list(parts[0].names):
                raise ValueError("Tables stacked vertically need the same variable names")
            additions = list(part.columns)
            rows += part.row_count
        elif isinstance(part, CellArray) and part.ndim == 2:
            if part.shape[1] != len(columns):
                raise ValueError("A cell row appended to a table needs one value per variable")
            additions = [CellArray._from(np.asarray(part)[:, [k]]) for k in range(part.shape[1])]
            rows += part.shape[0]
        else:
            raise TypeError("Only tables or cell rows can be stacked below a table")
        for k, addition in enumerate(additions):
            column = columns[k]
            if isinstance(column, CellArray):
                columns[k] = _concat([column, addition if isinstance(addition, CellArray)
                                      else CellArray._from(np.asarray(addition, dtype=object))], 0)
            else:
                items = addition.ravel(order="F") if isinstance(addition, CellArray) else [addition]
                if column.shape[0] == 0 and isinstance(addition, CellArray):
                    columns[k] = addition
                    continue
                if any(_text(item) is not None for item in items):
                    raise TypeError("Text cannot be stored in a numeric table variable")
                values = np.concatenate([_matrix(item).reshape(1, -1) for item in items], axis=0) \
                    if isinstance(addition, CellArray) else _matrix(addition)
                columns[k] = np.concatenate([column, values.astype(np.result_type(column, values))], axis=0)
    return _build_table(columns, rows, list(parts[0].names), None)


def _table_brace_assign(table, subs, value):
    """``T{rows, vars} = value``: write into existing variables, or add one for all rows."""
    if len(subs) != 2:
        raise IndexError("Index a table with rows and variables: T{rows, vars}")
    name = _text(subs[1])
    if name is not None and name not in table.names:
        if subs[0] is not COLON:
            raise IndexError(f"Add the new table variable {name!r} for all rows with T{{:, name}}")
        return _table_set_field(table, name, value)
    rows, columns = _table_positions(table, subs)
    data = _matrix(value) if not isinstance(value, CellArray) else value
    new_columns = list(table.columns)
    for k, c in enumerate(columns):
        column = new_columns[c]
        part = data if len(columns) == 1 else data[:, [k]]
        updated = column.copy() if not isinstance(column, CellArray) else CellArray._from(np.asarray(column).copy())
        width = updated.shape[1] if updated.ndim > 1 else 1
        block = np.asarray(part)
        if block.size == 1:
            updated[rows, :] = block.reshape(-1)[0]
        else:
            updated[rows, :] = block.reshape(rows.size, width, order="F")
        new_columns[c] = updated
    from .tables_m26 import _build_table

    return _build_table(new_columns, table.row_count, list(table.names), table.row_names)


def _table_subset(table, subs):
    rows, columns = _table_positions(table, subs)
    selected = [table.columns[c][rows] for c in columns]
    row_names = None if table.row_names is None else tuple(table.row_names[r] for r in rows)
    return TableArray(tuple(table.names[c] for c in columns), tuple(selected), int(rows.size), row_names)


def _table_delete(table, subs):
    """``T(rows, :) = []`` and ``T(:, variables) = []``."""
    rows, columns = _table_positions(table, subs)
    if len(columns) == len(table.names):
        keep = np.setdiff1d(np.arange(table.row_count), rows)
        return TableArray(table.names, tuple(c[keep] for c in table.columns), int(keep.size),
                          None if table.row_names is None else tuple(table.row_names[r] for r in keep))
    if np.unique(rows).size != table.row_count:
        raise IndexError("Delete whole rows or whole variables of a table")
    keep = [k for k in range(len(table.names)) if k not in {int(c) for c in columns}]
    return TableArray(tuple(table.names[k] for k in keep), tuple(table.columns[k] for k in keep), table.row_count,
                      table.row_names)


def _table_contents(table, subs):
    rows, columns = _table_positions(table, subs)
    parts = [table.columns[c][rows] for c in columns]
    if len(parts) == 1:
        return _scalar_result(parts[0]) if not isinstance(parts[0], CellArray) else parts[0]
    return _scalar_result(np.concatenate(parts, axis=1))


# ---------------------------------------------------------------- maps

class Map:
    """A key-value map with reference semantics (copies share the same entries)."""

    _mscript_handle = True

    def __init__(self, *arguments, **options):
        self._entries = {}
        self.KeyType = char("char")
        self.ValueType = char("any")
        options = {k.lower(): v for k, v in options.items()}
        values = list(arguments)
        named = {"keytype", "valuetype", "uniformvalues"}
        while len(values) >= 2 and _text(values[-2]) is not None and _text(values[-2]).lower() in named:
            options[_text(values[-2]).lower()] = values[-1]
            values = values[:-2]
        if "keytype" in options:
            self.KeyType = char(_text(options["keytype"]))
        if "valuetype" in options:
            self.ValueType = char(_text(options["valuetype"]))
        if values:
            if len(values) != 2:
                raise ValueError("Create a map from keys and values, or from KeyType and ValueType")
            keys, items = values
            key_list = list(keys.ravel(order="F")) if isinstance(keys, CellArray) else (
                [keys] if _text(keys) is not None or np.ndim(keys) == 0 else list(np.ravel(keys, order="F")))
            if isinstance(items, CellArray):
                item_list = list(items.ravel(order="F"))
            elif len(key_list) == 1:
                item_list = [items]
            else:
                item_list = list(np.ravel(items, order="F"))
            if len(key_list) != len(item_list):
                raise ValueError("A map needs one value per key")
            if key_list and _text(key_list[0]) is None:
                self.KeyType = char("double")
            for key, item in zip(key_list, item_list):
                self[key] = item

    def _key(self, key):
        text = _text(key)
        if text is not None:
            return text
        array = np.asarray(key)
        if array.size != 1:
            raise TypeError("Map keys must be text or numeric scalars")
        return float(array.reshape(-1)[0])

    def __getitem__(self, key):
        normalized = self._key(key)
        if normalized not in self._entries:
            raise MScriptError(f"The key {normalized!r} is not in the map")
        return self._entries[normalized]

    def __setitem__(self, key, value):
        self._entries[self._key(key)] = copy(value)

    def __len__(self):
        return len(self._entries)

    def __repr__(self):
        return f"Map with {len(self._entries)} entries"

    @property
    def Count(self):
        return float(len(self._entries))

    def _sorted(self):
        return sorted(self._entries, key=lambda k: (isinstance(k, str), k))

    def keys(self):
        ordered = self._sorted()
        return CellArray((1, len(ordered)), [char(k) if isinstance(k, str) else k for k in ordered])

    def values(self, keys=None):
        if keys is None:
            ordered = self._sorted()
            return CellArray((1, len(ordered)), [self._entries[k] for k in ordered])
        wanted = list(keys.ravel(order="F")) if isinstance(keys, CellArray) else [keys]
        return CellArray((1, len(wanted)), [self[k] for k in wanted])

    def isKey(self, keys):
        if isinstance(keys, CellArray):
            result = np.array([self._key(k) in self._entries for k in keys.ravel(order="F")])
            return result.reshape(keys.shape, order="F")
        return self._key(keys) in self._entries

    def remove(self, keys):
        wanted = list(keys.ravel(order="F")) if isinstance(keys, CellArray) else [keys]
        for key in wanted:
            normalized = self._key(key)
            if normalized not in self._entries:
                raise MScriptError(f"The key {normalized!r} is not in the map")
            del self._entries[normalized]
        return self

    def length(self):
        return float(len(self._entries))


def keys(value):
    return value.keys()


def values(value, wanted=None):
    return value.values(wanted)


def isKey(value, wanted):
    return value.isKey(wanted)


def remove(value, wanted):
    return value.remove(wanted)


# ---------------------------------------------------------------- more language functions

def timeit(function, *arguments):
    """The typical run time of a function in seconds (the median of several runs)."""
    times = []
    for _ in range(5):
        start = time.perf_counter()
        function()
        times.append(time.perf_counter() - start)
    return float(np.median(times))


def display(value, name="ans"):
    show(name, value)


def celldisp(value, name="ans"):
    if not isinstance(value, CellArray):
        raise TypeError("celldisp needs a cell array")
    flat = value.ravel(order="F")
    for k, item in enumerate(flat, 1):
        show(f"{name}{{{k}}}", item)


def lastwarn(*arguments, nargout=1):
    message, identifier = _LAST_WARNING
    if arguments:
        _LAST_WARNING[:] = [_text(arguments[0]) or "", _text(arguments[1]) if len(arguments) > 1 else ""]
    return char(message) if nargout <= 1 else (char(message), char(identifier))


def exist(scope, name, kind=None):
    """``exist``: 1 for a variable, 2 for a file, 7 for a folder, 5 for a built-in command, else 0."""
    import os

    text = _text(name)
    kind = _text(kind) if kind is not None else None
    if text is None:
        raise TypeError("exist needs a name")
    if kind in (None, "var") and text in scope:
        return 1.0
    if kind == "var":
        return 0.0
    if kind in (None, "file") and os.path.isfile(text):
        return 2.0
    if kind in (None, "dir") and os.path.isdir(text):
        return 7.0
    if kind in (None, "file", "builtin"):
        from . import catalog

        if text in catalog.numeric_functions():
            return 5.0
    return 0.0
