"""Text commands of imported scripts: character vectors and cells of them in, the same kinds out."""

import numpy as np

from .container_types_m26 import CellArray, StructArray
from .text_chars_m26 import CharArray, char, char_text


TEXT = frozenset("""
    upper lower strtrim strip deblank reverse strrep strcat strsplit strjoin regexp regexpi regexprep regexptranslate
    strfind strtok strjust sprintf fileparts fullfile datestr contains startsWith endsWith strlength str2double
    replace erase extractAfter extractBefore extractBetween insertAfter insertBefore split splitlines join count
    matches validatestring strcmp strcmpi strncmp strncmpi pad replaceBetween eraseBetween
    fileread fgetl fgets pwd tempname tempdir getenv version computer date latex textscan which
    coeffnames argnames indepnames dependnames probnames formula category urlencode jsonencode str2num compose isstrprop
""".split())
# All text arguments decide between strings and character vectors, not only the first.
_ANY_STRING = frozenset(("strcat", "fullfile", "join"))


def _is_string(value):
    return isinstance(value, str) or isinstance(value, np.ndarray) and not isinstance(value, (CharArray, CellArray)) \
        and value.dtype.kind in "OU" and value.size > 0 and all(isinstance(v, str) for v in value.ravel())


def plain(value):
    """Character vectors as text and cells of them as arrays of text."""
    if isinstance(value, CharArray):
        text = char_text(value)
        return text if isinstance(text, str) else text
    if isinstance(value, CellArray) and all(isinstance(v, (str, CharArray)) for v in value.ravel()):
        result = np.empty(value.shape, dtype=object)
        for position in np.ndindex(*value.shape):
            item = plain(value[position])
            result[position] = item if isinstance(item, str) else "\n".join(item.ravel())
        return result
    return value


def typed(value):
    """Texts as character vectors, arrays of them as cells; containers are converted inside."""
    if isinstance(value, str):
        return char(value) if value else np.zeros((0, 0), dtype="U1").view(CharArray)
    if isinstance(value, CharArray):
        return value
    if isinstance(value, CellArray):
        return CellArray(value.shape, [_cell_item(v) for v in value.ravel(order="F")])
    if isinstance(value, StructArray):
        records = [{k: typed(v) for k, v in record.items()} for record in value._records.ravel(order="F")]
        return StructArray(value.fields, CellArray(value.shape, records))
    if isinstance(value, dict):
        fields = {k: typed(_single(v)) for k, v in value.items()}
        return StructArray(tuple(fields), CellArray((1, 1), [fields]))
    if isinstance(value, np.ndarray) and value.dtype.kind in "OU":
        array = value.reshape(1, -1) if value.ndim < 2 else value
        return CellArray(array.shape, [_cell_item(v) for v in array.ravel(order="F")])
    if isinstance(value, list):
        return CellArray((1, len(value)), [_cell_item(v) for v in value])
    return value


def _single(value):
    """Named tokens of one match are texts instead of cells with one entry."""
    return value[0, 0] if isinstance(value, CellArray) and value.size == 1 else value


def _cell_item(value):
    if isinstance(value, list) and all(isinstance(v, (int, float, np.number)) for v in value):
        return np.array([value], dtype=float) if value else np.zeros((1, 0))
    if isinstance(value, np.ndarray) and not isinstance(value, (CharArray, CellArray)) and value.ndim == 1 \
            and value.dtype.kind in "biuf":
        return value.reshape(1, -1).astype(float)
    return typed(value)


def apply(function, nargout, *arguments, **options):
    """Call a text command with the text kinds of a script."""
    name = function.__name__
    strings = any(_is_string(a) for a in (arguments if name in _ANY_STRING else arguments[:1]))
    values = []
    for value in arguments:
        if name == "strcat" and isinstance(value, CharArray):
            value = plain(value)
            value = value.rstrip() if isinstance(value, str) else value
        elif isinstance(value, np.ndarray) and not isinstance(value, (CharArray, CellArray)) and value.size == 0 \
                and name not in ("sprintf",) and value.dtype.kind in "biuf" and name != "jsonencode":
            value = ""  # an empty matrix stands for an empty text
        else:
            value = plain(value)
        values.append(value)
    if name == "sprintf":
        values[1:] = [a if isinstance(a, np.ndarray) and not isinstance(a, CellArray) else v
                      for a, v in zip(arguments[1:], values[1:])]
    from .mscript_runtime import _accepts_nargout

    if nargout >= 2 and _accepts_nargout(function):
        options["nargout"] = nargout
    result = function(*values, **options)
    if nargout >= 2 or name in ("fileparts", "strtok") and isinstance(result, tuple):
        if not isinstance(result, (tuple, list)):
            raise ValueError(f"{name} returned one value but {nargout} were requested")
        if len(result) < nargout:
            raise ValueError(f"{name} returned {len(result)} values but {nargout} were requested")
        result = tuple(result[:max(nargout, 1)])
        result = tuple(result if strings else (typed(v) for v in result))
        return result if nargout >= 2 else result[0]
    if strings and _is_string(result) and not isinstance(result, str) and result.size == 1:
        return result.reshape(-1)[0]
    if strings and not isinstance(result, dict):
        return result
    return typed(result)
