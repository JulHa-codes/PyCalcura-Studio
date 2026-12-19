"""Reading and writing variables of every common class in MAT files, and numeric text files.

Structures, cells, texts and sparse matrices are converted to the containers of this application.
Files are written in Level 5 format. The strict numeric exchange is in ``matfiles``.
"""

import io
import os
import re
import tempfile

import numpy as np

from .container_types_m26 import CellArray, StructArray
from .matfiles import MatFileError
from .text_chars_m26 import CharArray, char, char_text


_SPECIAL = frozenset(("__header__", "__version__", "__globals__", "__function_workspace__", "None"))


def _restore(value, typed):
    """One loaded value; ``typed`` is the same value read with its declared class."""
    import scipy.sparse as sparse

    if sparse.issparse(value):
        return sparse.csc_array(value)
    if not isinstance(value, np.ndarray):
        return char(value) if isinstance(value, str) else value
    if type(value).__name__.removeprefix("Mat" + "lab") in ("Opaque", "Function"):
        raise MatFileError("objects and function handles cannot be read")
    if value.dtype.names is not None:
        names = value.dtype.names
        records = []
        for k in range(value.size):
            record, other = value.ravel(order="F")[k], typed.ravel(order="F")[k]
            records.append({name: _restore(record[name], other[name]) for name in names})
        shape = value.shape if value.ndim >= 2 else (1, value.size)
        return StructArray(tuple(names), CellArray(shape, records))
    if value.dtype == object:
        items = [_restore(a, b) for a, b in zip(value.ravel(order="F"), typed.ravel(order="F"))]
        return CellArray(value.shape if value.ndim >= 2 else (1, value.size), items)
    if value.dtype.kind in "US":
        rows = [str(row) for row in value.ravel()]
        return char(*rows) if rows else char("")
    if value.dtype.kind == "c":
        return value.astype(complex) if value.dtype != np.complex64 or typed.dtype != np.float32 else value
    result = typed if typed.dtype.kind in "biuf" else value
    return np.array(result, order="F")


def read_mat(path, names=()):
    """Read all or the named variables of a MAT file."""
    from scipy.io import loadmat
    from scipy.io.matlab import MatReadError, matfile_version

    with open(path, "rb") as stream:
        try:
            version, _ = matfile_version(stream)
            if version == 2:
                raise MatFileError("MAT files in version 7.3 (HDF5) format are unsupported; save them with -v7")
            selected = list(names) or None
            loaded = []
            for typed in (False, True):
                stream.seek(0)
                loaded.append(loadmat(stream, variable_names=selected, mat_dtype=typed, squeeze_me=False,
                                      chars_as_strings=True))
        except (MatReadError, ValueError, TypeError, IndexError) as error:
            if isinstance(error, MatFileError):
                raise
            raise MatFileError(f"Cannot read MAT file {str(path)!r}: {error}") from error
    result = {}
    for name, value in loaded[0].items():
        if name in _SPECIAL:
            continue
        try:
            result[name] = _restore(value, loaded[1][name])
        except MatFileError as error:
            print(f"Warning: {name} was not loaded: {error}")
    for name in names:
        if name not in result:
            print(f"Warning: Variable '{name}' not found.")
    return result


def _portable(value):
    """A value in the form that the MAT writer expects."""
    import scipy.sparse as sparse

    if value is None:
        return np.zeros((0, 0))
    if isinstance(value, str):
        return value
    if isinstance(value, CharArray):
        text = char_text(value)
        if isinstance(text, str):
            return text
        return np.array(["".join(row) for row in np.asarray(value)], dtype="U")
    if isinstance(value, CellArray):
        result = np.empty(value.shape if value.ndim >= 2 else (1, value.size), dtype=object)
        flat = [_portable(item) for item in value.ravel(order="F")]
        for k, position in enumerate(np.ndindex(*result.shape[::-1])):
            result[position[::-1]] = flat[k]
        return result
    if isinstance(value, dict):
        value = StructArray(tuple(value), CellArray((1, 1), [dict(value)]))
    if isinstance(value, StructArray):
        records = value._records
        result = np.empty(records.shape, dtype=[(name, object) for name in value.fields])
        for position in np.ndindex(*records.shape):
            for name in value.fields:
                result[name][position] = _portable(records[position][name])
        return result
    if sparse.issparse(value):
        return sparse.csc_matrix(value)
    array = np.asarray(value)
    if array.dtype == object and all(isinstance(v, str) for v in array.ravel()):
        return array.reshape(1, -1) if array.ndim < 2 else array
    if array.dtype.kind not in "biufc":
        raise MatFileError(f"values of type {type(value).__name__} cannot be stored")
    return np.atleast_2d(array)


def write_mat(path, variables, *, append=False):
    """Write variables to a Level 5 MAT file; values without a MAT form are skipped with a warning."""
    from scipy.io import savemat

    if append and os.path.exists(path):
        variables = {**read_mat(path), **variables}
    portable = {}
    for name, value in variables.items():
        try:
            portable[name] = _portable(value)
        except (MatFileError, TypeError, ValueError) as error:
            print(f"Warning: {name} was not saved: {error}")
    folder = os.path.dirname(os.path.abspath(path))
    descriptor, temporary = tempfile.mkstemp(prefix=".pycalcura-studio-", dir=folder)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            savemat(stream, portable, format="5", long_field_names=True, do_compression=True)
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def struct_variables(value):
    """The fields of a 1x1 structure as variables."""
    if isinstance(value, dict):
        return dict(value)
    if not isinstance(value, StructArray) or value.size != 1:
        raise TypeError("-struct needs a structure with one element")
    return dict(value._records.ravel(order="F")[0])


def read_text(path):
    """A numeric text file as a matrix; columns are separated by spaces, tabs, commas or semicolons."""
    with open(path, encoding="utf-8-sig") as stream:
        rows = [re.sub(r"[,;\t]", " ", line.split("%")[0].split("#")[0]).split() for line in stream]
    rows = [row for row in rows if row]
    if len({len(row) for row in rows}) > 1:
        raise ValueError(f"{os.path.basename(path)} has rows of different length")
    try:
        return np.array([[float(v.replace("d", "e").replace("D", "e")) if v.lower() != "inf" else np.inf
                          for v in row] for row in rows], dtype=float).reshape(len(rows), -1)
    except ValueError:
        raise ValueError(f"{os.path.basename(path)} is neither a MAT file nor a numeric text file") from None


def _is_mat(path):
    with open(path, "rb") as stream:
        head = stream.read(128)
    return len(head) >= 128 and head[126:128] in (b"IM", b"MI") or head[:8] == b"\x89HDF\r\n\x1a\n"


def load_file(path, names=(), *, patterns=(), text=None):
    """Variables of a MAT file, a workspace file or a numeric text file."""
    import zipfile

    if text is None:
        text = not str(path).lower().endswith(".mat") and not _is_mat(path) and not zipfile.is_zipfile(path)
    if text:
        stem = re.sub(r"\W", "_", os.path.splitext(os.path.basename(path))[0])
        return {stem if stem[:1].isalpha() else "X" + stem: read_text(path)}
    if zipfile.is_zipfile(path):
        from .workspace import load_workspace

        values = load_workspace(path)
        return {name: values[name] for name in names} if names else values
    values = read_mat(path, tuple(names))
    if patterns:
        values = {name: value for name, value in values.items() if any(re.search(p, name) for p in patterns)}
    return values


def save_file(path, variables, *, append=False, text=False):
    """Write variables to a MAT file, a workspace file or a numeric text file."""
    if text:
        output = io.StringIO()
        for value in variables.values():
            np.savetxt(output, np.atleast_2d(np.asarray(value, dtype=float)), fmt="%16.7e", delimiter="")
        with open(path, "a" if append else "w", encoding="utf-8") as stream:
            stream.write(output.getvalue())
        return
    if str(path).lower().endswith(".pkworkspace"):
        from .workspace import save_workspace

        save_workspace(path, variables)
        return
    write_mat(path, variables, append=append)
