"""Numbered file channels: open, read, scan, write and position files by identifier."""

import codecs
import os
import re
import sys
from dataclasses import dataclass
from math import ceil, inf, isinf

import numpy as np

from .container_types_m26 import CellArray
from .core_values_m27 import _text_scalar
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char, char_text


@dataclass
class _Channel:
    handle: object
    name: str
    permission: str
    machinefmt: str
    encoding: str
    text_mode: bool


_CHANNELS = {}
_PERMISSIONS = {"r": "rb", "w": "wb", "a": "ab", "r+": "r+b", "w+": "w+b", "a+": "a+b"}
_BYTE_ORDERS = {"n": "=", "native": "=", "l": "<", "ieee-le": "<", "b": ">", "ieee-be": ">",
                "ieee-le.l64": "<", "ieee-be.l64": ">", "s": ">", "a": "<"}
_ORDER_NAMES = {"=": "ieee-le" if sys.byteorder == "little" else "ieee-be", "<": "ieee-le", ">": "ieee-be"}
_PRECISIONS = {
    "uchar": "u1", "unsigned char": "u1", "uint8": "u1", "schar": "i1", "signed char": "i1", "int8": "i1",
    "char": "u1", "char*1": "u1", "int16": "i2", "short": "i2", "uint16": "u2", "ushort": "u2",
    "int32": "i4", "int": "i4", "integer*4": "i4", "uint32": "u4", "uint": "u4", "int64": "i8",
    "integer*8": "i8", "uint64": "u8", "single": "f4", "float32": "f4", "float": "f4", "real*4": "f4",
    "double": "f8", "float64": "f8", "real*8": "f8",
}
_OUTPUT_TYPES = {
    "uchar": np.uint8, "uint8": np.uint8, "schar": np.int8, "int8": np.int8, "int16": np.int16,
    "uint16": np.uint16, "int32": np.int32, "uint32": np.uint32, "int64": np.int64, "uint64": np.uint64,
    "single": np.float32, "float32": np.float32, "double": np.float64, "float64": np.float64,
    "short": np.int16, "ushort": np.uint16, "int": np.int32, "uint": np.uint32, "float": np.float32,
    "logical": np.bool_,
}


# ------------------------------------------------------------------ identifiers

def is_identifier(value):
    """True for a real integer scalar that can name a file channel (1, 2 or an open file)."""
    if isinstance(value, (bool, np.bool_, str)) or ischar_like(value):
        return False
    data = np.asarray(value)
    return data.size == 1 and data.dtype.kind in "iuf" and float(data.item()).is_integer()


def ischar_like(value):
    return isinstance(value, CharArray)


def _fid(value):
    if not is_identifier(value):
        raise ValueError("Invalid file identifier. Use fopen to create a valid identifier.")
    return int(np.asarray(value).item())


def _channel(value):
    fid = _fid(value)
    try:
        return _CHANNELS[fid]
    except KeyError:
        raise ValueError("Invalid file identifier. Use fopen to create a valid identifier.") from None


def write_text(fid, text):
    """Write text to standard output (1), standard error (2) or an open channel; return the byte count."""
    number = _fid(fid)
    if number == 1:
        print(text, end="")
        return len(text.encode("utf-8", errors="surrogatepass"))
    if number == 2:
        print(text, end="", file=sys.stderr)
        return len(text.encode("utf-8", errors="surrogatepass"))
    channel = _channel(number)
    if channel.text_mode and os.linesep != "\n":
        text = text.replace("\n", os.linesep)
    data = text.encode(channel.encoding, errors="replace")
    channel.handle.write(data)
    return len(data)


# ------------------------------------------------------------------ open and close

def _permission(value):
    text = _text_scalar(value, "Permission").replace(" ", "")
    text_mode = "t" in text
    key = text.replace("t", "").replace("b", "")
    if key not in _PERMISSIONS:
        raise ValueError("Permission must be r, w, a, r+, w+ or a+, optionally with t or b")
    return key, text_mode


def fopen(filename, permission="r", machinefmt="n", encoding="UTF-8", *, nargout=1):
    """Open a file and return a numeric identifier for fprintf, fgetl, fread, textscan and fclose.

    Returns -1 and a message when the file cannot be opened. Permissions r, w, a,
    r+, w+ and a+ take an optional t for platform line endings. fopen('all') lists
    open identifiers; fopen(fid) returns the name, permission, byte order and encoding.

    Example: fid = fopen(tempname(), 'w'); fprintf(fid, '%d\\n', [1, 2]); fclose(fid)
    """
    if is_identifier(filename):
        channel = _CHANNELS.get(_fid(filename))
        if channel is None:
            return _outputs(nargout, char(""), char(""), char(""), char(""))
        return _outputs(nargout, char(channel.name), char(channel.permission),
                        char(_ORDER_NAMES[channel.machinefmt]), char(channel.encoding))
    name = _text_scalar(filename, "File name")
    if name.casefold() == "all" and permission == "r" and nargout == 1:
        return np.array([sorted(float(k) for k in _CHANNELS)], dtype=float).reshape(1, -1)
    key, text_mode = _permission(permission)
    order = _BYTE_ORDERS.get(_text_scalar(machinefmt, "Byte order").casefold())
    if order is None:
        raise ValueError("Byte order must be n, l, b, ieee-le or ieee-be")
    encoding_name = _text_scalar(encoding, "Encoding")
    try:
        codecs.lookup(encoding_name)
    except LookupError:
        raise ValueError(f"Unsupported encoding: {encoding_name}") from None
    try:
        handle = open(os.path.expanduser(name), _PERMISSIONS[key])
    except OSError as error:
        return _outputs(nargout, -1.0, char(error.strerror or str(error)))
    fid = 3
    while fid in _CHANNELS:
        fid += 1
    _CHANNELS[fid] = _Channel(handle, os.path.abspath(os.path.expanduser(name)), key + ("t" if text_mode else ""),
                              order, encoding_name, text_mode)
    return _outputs(nargout, float(fid), char(""))


def fclose(fid):
    """Close one open file identifier, or every open file with 'all'; return 0.

    Example: fid = fopen(tempname(), 'w'); fclose(fid)
    """
    if not is_identifier(fid) and _text_scalar(fid, "File identifier").casefold() == "all":
        for channel in list(_CHANNELS.values()):
            channel.handle.close()
        _CHANNELS.clear()
        return 0.0
    number = _fid(fid)
    if number in (0, 1, 2):
        return 0.0
    channel = _channel(number)
    channel.handle.close()
    del _CHANNELS[number]
    return 0.0


def ferror(fid, option=None, *, nargout=1):
    """Return the last error message of an open file identifier (empty when none) and its number.

    Example: fid = fopen(tempname(), 'w'); ferror(fid)
    """
    _channel(fid)
    return _outputs(nargout, char(""), 0.0)


# ------------------------------------------------------------------ position

def feof(fid):
    """Test whether an open file identifier has no more data to read.

    Example: fid = fopen(tempname(), 'w+'); feof(fid)
    """
    handle = _channel(fid).handle
    position = handle.tell()
    at_end = not handle.read(1)
    handle.seek(position)
    return at_end


def ftell(fid):
    """Return the current byte position of an open file identifier, counted from zero.

    Example: fid = fopen(tempname(), 'w'); fprintf(fid, 'abc'); ftell(fid)
    """
    return float(_channel(fid).handle.tell())


def frewind(fid):
    """Move an open file identifier back to the beginning of the file.

    Example: fid = fopen(tempname(), 'w+'); fprintf(fid, 'abc'); frewind(fid); fgetl(fid)
    """
    _channel(fid).handle.seek(0)


def fseek(fid, offset, origin="bof"):
    """Move an open file identifier by a byte offset from 'bof', 'cof' or 'eof' (or -1, 0, 1); return 0 or -1.

    Example: fid = fopen(tempname(), 'w+'); fprintf(fid, 'abcdef'); fseek(fid, 2, 'bof'); fgetl(fid)
    """
    handle = _channel(fid).handle
    names = {"bof": 0, "cof": 1, "eof": 2, -1: 0, 0: 1, 1: 2}
    key = origin if isinstance(origin, str) else (char_text(origin) if isinstance(origin, CharArray)
                                                  else int(np.asarray(origin).item()))
    if isinstance(key, str):
        key = key.casefold()
    if key not in names:
        raise ValueError("Origin must be 'bof', 'cof', 'eof', -1, 0 or 1")
    target = int(np.asarray(offset).item())
    whence = names[key]
    base = {0: 0, 1: handle.tell(), 2: os.fstat(handle.fileno()).st_size}[whence]
    if base + target < 0:
        return -1.0
    handle.seek(base + target)
    return 0.0


# ------------------------------------------------------------------ lines

def _read_line(fid, limit=None):
    channel = _channel(fid)
    data = channel.handle.readline() if limit is None else channel.handle.readline(limit)
    if not data:
        return None
    return data.decode(channel.encoding, errors="replace")


def fgetl(fid):
    """Read the next line of an open file without its line ending; return -1 at the end of the file.

    Example: fid = fopen(tempname(), 'w+'); fprintf(fid, 'one\\ntwo\\n'); frewind(fid); fgetl(fid)
    """
    line = _read_line(fid)
    if line is None:
        return -1.0
    return char(line.rstrip("\n").rstrip("\r"))


def fgets(fid, nchar=None):
    """Read the next line of an open file including its line ending; return -1 at the end of the file.

    With nchar read at most that many characters.

    Example: fid = fopen(tempname(), 'w+'); fprintf(fid, 'one\\ntwo\\n'); frewind(fid); fgets(fid)
    """
    limit = None if nchar is None else max(int(np.asarray(nchar).item()), 0)
    if limit == 0:
        return char("")
    line = _read_line(fid, limit)
    if line is None:
        return -1.0
    return char(line)


# ------------------------------------------------------------------ binary data

def _precision(spec, default_output_double=True):
    text = _text_scalar(spec, "Precision").strip().casefold()
    keep = text.startswith("*")
    if keep:
        text = text[1:]
    output = None
    if "=>" in text:
        text, output = (part.strip() for part in text.split("=>", 1))
    count = 1
    match = re.fullmatch(r"(\d+)\*(.+)", text)
    if match:
        count, text = int(match[1]), match[2]
    if text not in _PRECISIONS:
        raise ValueError(f"Unsupported precision: {spec}")
    source = _PRECISIONS[text]
    if keep:
        output = "char" if text in ("char", "char*1") else text
    if output is None:
        output = "double" if default_output_double else text
    if output != "char" and output not in _OUTPUT_TYPES:
        raise ValueError(f"Unsupported output class: {output}")
    return source, output, count


def _size_request(size):
    if size is None:
        return None
    if callable(size):
        size = size()
    values = np.asarray(size, dtype=float).ravel()
    if values.size == 1:
        return (inf,) if isinf(values[0]) else (int(values[0]),)
    if values.size == 2 and not isinf(values[0]):
        return int(values[0]), (inf if isinf(values[1]) else int(values[1]))
    raise ValueError("Size must be Inf, a count n, or [m, n] with a finite m")


def _limit(request):
    if request is None or request == (inf,):
        return None
    if len(request) == 1:
        return request[0]
    return None if isinf(request[1]) else request[0] * request[1]


def _shape_result(values, request, pad=0):
    values = np.asarray(values)
    if request is None or len(request) == 1:
        return values.reshape(-1, 1)
    rows = request[0]
    columns = ceil(values.size / rows) if rows else 0
    if not isinf(request[1]):
        columns = min(columns, int(request[1])) if values.size else 0
    filled = np.full(rows * columns, pad, dtype=values.dtype if values.size else float)
    filled[:min(values.size, filled.size)] = values[:filled.size]
    return filled.reshape((rows, columns), order="F")


def _convert(values, output):
    if output == "char":
        return char(values.astype(float).reshape(1, -1)) if values.size else char("")
    kind = _OUTPUT_TYPES[output]
    if np.issubdtype(kind, np.integer) and values.dtype.kind == "f":
        info = np.iinfo(kind)
        values = np.clip(np.round(values), info.min, info.max)
    return values.astype(kind)


def fread(fid, sizeA=None, precision="uint8", skip=0, machinefmt=None, *, nargout=1):
    """Read binary values from an open file; return them (as double by default) and their count.

    Size Inf or n gives a column, [m, n] fills columns (n may be Inf). Precision
    names the stored type ('int16'), '*int16' keeps it and 'int16=>single'
    converts. machinefmt 'l' or 'b' overrides the byte order given to fopen.

    Example: fid = fopen(tempname(), 'w+'); fwrite(fid, [1, 2, 3], 'int16'); frewind(fid); fread(fid, 3, 'int16')
    """
    channel = _channel(fid)
    source, output, block = _precision(precision)
    order = channel.machinefmt if machinefmt is None else _BYTE_ORDERS.get(
        _text_scalar(machinefmt, "Byte order").casefold())
    if order is None:
        raise ValueError("Byte order must be n, l, b, ieee-le or ieee-be")
    dtype = np.dtype(source).newbyteorder(order) if np.dtype(source).itemsize > 1 else np.dtype(source)
    request = _size_request(sizeA)
    limit = _limit(request)
    gap = int(np.asarray(skip).item())
    handle = channel.handle
    if gap == 0:
        data = handle.read() if limit is None else handle.read(limit * dtype.itemsize)
        usable = len(data) - len(data) % dtype.itemsize
        if usable != len(data):
            handle.seek(usable - len(data), 1)
        values = np.frombuffer(data[:usable], dtype=dtype)
    else:
        items = []
        while limit is None or len(items) < limit:
            chunk = handle.read(block * dtype.itemsize)
            usable = len(chunk) - len(chunk) % dtype.itemsize
            items.extend(np.frombuffer(chunk[:usable], dtype=dtype).tolist())
            if len(chunk) < block * dtype.itemsize:
                break
            handle.seek(gap, 1)
        values = np.asarray(items[:limit] if limit is not None else items, dtype=dtype)
    values = values.astype(dtype.newbyteorder("="))
    count = float(values.size)
    shaped = _shape_result(values.astype(float) if output == "double" else values, request)
    if output == "char":
        result = char(shaped.astype(float)) if shaped.size else char("")
    else:
        result = _convert(shaped, output)
    return _outputs(nargout, result, count)


def fwrite(fid, A, precision="uint8", skip=0, machinefmt=None):
    """Write the elements of an array in column order as binary values; return the number written.

    Integer precisions round and saturate. Text writes its character codes.

    Example: fid = fopen(tempname(), 'w'); fwrite(fid, [1, 2, 3], 'int16'); fclose(fid)
    """
    channel = _channel(fid)
    source, _, _ = _precision(precision, default_output_double=False)
    order = channel.machinefmt if machinefmt is None else _BYTE_ORDERS.get(
        _text_scalar(machinefmt, "Byte order").casefold())
    if order is None:
        raise ValueError("Byte order must be n, l, b, ieee-le or ieee-be")
    if isinstance(A, str):
        values = np.array([ord(c) for c in A], dtype=float)
    elif isinstance(A, CharArray):
        values = np.asarray(A).view("=u4").astype(float).ravel(order="F")
    else:
        values = np.asarray(A)
        if values.dtype.kind not in "biuf":
            raise ValueError("fwrite writes numeric, logical or text data")
        values = values.ravel(order="F").astype(float)
    dtype = np.dtype(source)
    if dtype.kind in "iu":
        info = np.iinfo(dtype)
        values = np.clip(np.round(np.nan_to_num(values)), info.min, info.max)
    data = values.astype(dtype.newbyteorder(order) if dtype.itemsize > 1 else dtype)
    gap = int(np.asarray(skip).item())
    if gap:
        for item in data:
            channel.handle.seek(gap, 1)
            channel.handle.write(item.tobytes())
    else:
        channel.handle.write(data.tobytes())
    return float(data.size)


# ------------------------------------------------------------------ formatted scanning

_SCAN_DIRECTIVE = re.compile(r"%(\*?)(\d*)(?:[lh]{0,2})([diuoxXfeEgGncs]|\[\^?\]?[^\]]*\])")
_FLOAT = r"[+-]?(?:inf(?:inity)?|nan|(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)"
_INTEGER = r"[+-]?\d+"
_SCAN_ESCAPES = {"n": "\n", "t": "\t", "r": "\r", "\\": "\\", "a": "\a", "b": "\b", "f": "\f", "v": "\v"}


def _scan_tokens(spec):
    spec = re.sub(r"\\([ntr\\abfv])", lambda m: _SCAN_ESCAPES[m[1]], spec)
    tokens = []
    cursor = 0
    for match in _SCAN_DIRECTIVE.finditer(spec):
        _literal_tokens(spec[cursor:match.start()], tokens)
        skip, width, kind = match.groups()
        tokens.append(("conv", kind, int(width) if width else None, bool(skip)))
        cursor = match.end()
    _literal_tokens(spec[cursor:], tokens)
    return tokens


def _literal_tokens(text, tokens):
    for piece in re.findall(r"\s+|%%|[^\s%]+|%", text):
        if piece.isspace():
            tokens.append(("space",))
        elif piece in ("%%", "%"):
            tokens.append(("literal", "%"))
        else:
            tokens.append(("literal", piece))


def _skip_space(text, position):
    while position < len(text) and text[position].isspace():
        position += 1
    return position


def _set_pattern(kind):
    body = kind[1:-1]
    negate = body.startswith("^")
    if negate:
        body = body[1:]
    return re.compile("[" + ("^" if negate else "") + re.escape(body).replace(r"\-", "-") + "]")


def _scan(text, spec, limit=None):
    """Apply a scan format repeatedly; return the values, whether all are text, the stop position and an error."""
    tokens = _scan_tokens(spec)
    conversions = [t for t in tokens if t[0] == "conv" and not t[3]]
    all_text = bool(conversions) and all(t[1] == "s" or t[1] == "c" or t[1].startswith("[") for t in conversions)
    values = []
    position = 0
    message = ""
    if not any(t[0] == "conv" for t in tokens):
        return values, all_text, position, message
    while position < len(text):
        start = position
        for token in tokens:
            if limit is not None and len(values) >= limit:
                return values, all_text, position, message
            if token[0] == "space":
                position = _skip_space(text, position)
                continue
            if token[0] == "literal":
                if text.startswith(token[1], position):
                    position += len(token[1])
                    continue
                return values, all_text, position, "Matching failure in format."
            _, kind, width, skip = token
            if kind == "c":
                count = width or 1
                piece = text[position:position + count]
                if not piece:
                    return values, all_text, position, message
                position += len(piece)
                if not skip:
                    values.extend((ord(c), True) for c in piece)
                continue
            if not kind.startswith("["):
                position = _skip_space(text, position)
            if position >= len(text):
                return values, all_text, position, message
            window = text[position:] if width is None else text[position:position + width]
            if kind == "s":
                piece = re.match(r"\S+", window)
            elif kind.startswith("["):
                piece = re.match(_set_pattern(kind).pattern + "+", window)
            elif kind in ("d", "i", "u"):
                piece = re.match(_FLOAT, window, re.I)
            elif kind == "x" or kind == "X":
                piece = re.match(r"[+-]?(?:0[xX])?[0-9a-fA-F]+", window)
            elif kind == "o":
                piece = re.match(r"[+-]?[0-7]+", window)
            else:
                piece = re.match(_FLOAT, window, re.I)
            if piece is None or not piece.group():
                return values, all_text, position, "Matching failure in format."
            token_text = piece.group()
            position += len(token_text)
            if skip:
                continue
            if kind == "s" or kind.startswith("["):
                values.extend((ord(c), True) for c in token_text)
            elif kind in ("x", "X"):
                values.append((float(int(token_text, 16)), False))
            elif kind == "o":
                values.append((float(int(token_text, 8)), False))
            else:
                values.append((float(token_text), False))
        if position == start:
            break
    return values, all_text, position, message


def _scan_result(values, all_text, request):
    limit = _limit(request)
    if limit is not None:
        values = values[:limit]
    if all_text:
        return char("".join(chr(int(v)) for v, _ in values)) if request is None or len(request) == 1 \
            else char(_shape_result(np.array([v for v, _ in values], dtype=float), request, pad=0).astype(float))
    numbers = np.array([v for v, _ in values], dtype=float)
    if not numbers.size and (request is None or len(request) == 1):
        return np.zeros((0, 1)) if request is None else np.zeros((0, 1))
    return _shape_result(numbers, request)


def sscanf(text, formatSpec, sizeA=None, *, nargout=1):
    """Read formatted values from text; return the values, their count, an error message and the next index.

    The format repeats until the text ends or no longer matches. Numbers fill a
    column (or [m, n] columns); a format of only %s or %c returns text.

    Example: sscanf('3 4.5 6', '%f')
    """
    source = char_text(text) if isinstance(text, CharArray) else _text_scalar(text, "Text")
    if isinstance(source, np.ndarray):
        source = "".join(np.asarray(source).ravel(order="F"))
    values, all_text, position, message = _scan(source, _text_scalar(formatSpec, "Format"),
                                                _limit(_size_request(sizeA)))
    request = _size_request(sizeA)
    result = _scan_result(values, all_text, request)
    count = float(min(len(values), _limit(request) or len(values)))
    return _outputs(nargout, result, count, char(message), float(position + 1))


def fscanf(fid, formatSpec, sizeA=None, *, nargout=1):
    """Read formatted values from an open file from its current position; return the values and their count.

    The format repeats until the data ends or no longer matches. Numbers fill a
    column (or [m, n] columns); a format of only %s or %c returns text.

    Example: fid = fopen(tempname(), 'w+'); fprintf(fid, '1 2 3'); frewind(fid); fscanf(fid, '%d')
    """
    channel = _channel(fid)
    start = channel.handle.tell()
    data = channel.handle.read().decode(channel.encoding, errors="replace")
    request = _size_request(sizeA)
    values, all_text, position, message = _scan(data, _text_scalar(formatSpec, "Format"), _limit(request))
    channel.handle.seek(start + len(data[:position].encode(channel.encoding, errors="replace")))
    result = _scan_result(values, all_text, request)
    count = float(min(len(values), _limit(request) or len(values)))
    return _outputs(nargout, result, count, char(message))


# ------------------------------------------------------------------ textscan

_TEXTSCAN_DIRECTIVE = re.compile(
    r"%(\*?)(\d*)(?:\.\d+)?(d8|d16|d32|d64|u8|u16|u32|u64|f32|f64|[dufnsqc]|\[\^?\]?[^\]]*\])")
_INTEGER_CLASSES = {"d": np.int32, "d8": np.int8, "d16": np.int16, "d32": np.int32, "d64": np.int64,
                    "u": np.uint32, "u8": np.uint8, "u16": np.uint16, "u32": np.uint32, "u64": np.uint64}
_FLOAT_CLASSES = {"f": np.float64, "f64": np.float64, "n": np.float64, "f32": np.float32}


def _textscan_format(spec):
    spec = re.sub(r"\\([ntr\\])", lambda m: _SCAN_ESCAPES[m[1]], spec)
    items = []
    cursor = 0
    for match in _TEXTSCAN_DIRECTIVE.finditer(spec):
        literal = spec[cursor:match.start()].strip()
        if literal:
            items.append(("literal", literal))
        skip, width, kind = match.groups()
        items.append(("conv", kind, int(width) if width else None, bool(skip)))
        cursor = match.end()
    literal = spec[cursor:].strip()
    if literal:
        items.append(("literal", literal))
    if not any(item[0] == "conv" for item in items):
        raise ValueError("The format needs at least one conversion such as %f or %s")
    return items


def _text_list(value, label):
    if value is None:
        return []
    if isinstance(value, CharArray):
        value = char_text(value)
    if isinstance(value, str):
        return [value]
    if isinstance(value, (CellArray, list, tuple, np.ndarray)):
        return [char_text(v) if isinstance(v, CharArray) else str(v) for v in np.asarray(value, dtype=object).ravel()]
    raise ValueError(f"{label} must be text or a cell array of text")


def _strip_comments(text, style):
    markers = _text_list(style, "CommentStyle")
    if not markers:
        return text
    if len(markers) == 1:
        return re.sub(re.escape(markers[0]) + r"[^\r\n]*", "", text)
    if len(markers) == 2:
        return re.sub(re.escape(markers[0]) + r".*?" + re.escape(markers[1]), "", text, flags=re.S)
    raise ValueError("CommentStyle takes one marker or a pair of block markers")


def _split_fields(line, delimiters, whitespace, merge, quoted):
    if not delimiters:
        if quoted:
            return [m.group() for m in re.finditer(r'"(?:[^"]|"")*"|[^\s"]+', line)]
        pattern = "[" + re.escape(whitespace or " \t") + "]+"
        return [field for field in re.split(pattern, line) if field]
    pattern = "|".join(re.escape(d) for d in sorted(delimiters, key=len, reverse=True))
    if quoted:
        fields, current, inside, i = [], "", False, 0
        while i < len(line):
            if line[i] == '"':
                inside = not inside
                current += line[i]
                i += 1
                continue
            found = None if inside else re.match(pattern, line[i:])
            if found:
                fields.append(current)
                current = ""
                i += len(found.group())
            else:
                current += line[i]
                i += 1
        fields.append(current)
    else:
        fields = re.split(pattern, line)
    strip = whitespace if whitespace is not None else " \b\t"
    fields = [field.strip(strip) for field in fields]
    if merge:
        fields = [field for field in fields if field]
    elif fields and fields[-1] == "" and len(fields) > 1:
        fields = fields[:-1]
    return fields


def _parse_number(text, kind):
    match = re.match(_FLOAT, text, re.I)
    if match is None:
        return None, text
    value = float(match.group())
    return value, text[match.end():]


def textscan(source, formatSpec="%f", N=None, *, Delimiter=None, HeaderLines=0, CommentStyle=None,
             MultipleDelimsAsOne=False, Whitespace=" \b\t", EndOfLine=None, EmptyValue=np.nan,
             TreatAsEmpty=None, CollectOutput=False, ReturnOnError=True, nargout=1):
    """Read delimited or whitespace-separated columns from text or an open file into a 1-by-K cell array.

    Conversions: %f, %f32, %n, %d (int32), %d8 to %d64, %u to %u64, %s, %q
    (quoted text), %c and %[...]; %* skips a field and literal text is matched.
    N repeats the format at most N times. Empty fields become EmptyValue.

    Example: textscan('a,1\\nb,2', '%s %f', Delimiter=',')
    """
    fid = None
    if is_identifier(source):
        fid = source
        channel = _channel(fid)
        start = channel.handle.tell()
        content = channel.handle.read().decode(channel.encoding, errors="replace")
    else:
        content = char_text(source) if isinstance(source, CharArray) else _text_scalar(source, "Text")
        if isinstance(content, np.ndarray):
            content = "\n".join(str(row) for row in content.ravel())
    items = _textscan_format(_text_scalar(formatSpec, "Format"))
    delimiters = [d.replace("\\t", "\t") for d in _text_list(Delimiter, "Delimiter")]
    empty_tokens = set(_text_list(TreatAsEmpty, "TreatAsEmpty"))
    repetitions = None if N is None or isinf(float(np.asarray(N).item())) else int(np.asarray(N).item())
    lines = re.split(r"\r\n|\n|\r", content)
    consumed_lines = int(np.asarray(HeaderLines).item())
    lines = lines[consumed_lines:]
    body = _strip_comments("\n".join(lines), CommentStyle).split("\n")
    quoted = any(item[0] == "conv" and item[1] == "q" for item in items)
    stream = []
    for line_number, line in enumerate(body):
        if not line.strip(Whitespace if Whitespace is not None else " \t") and not delimiters:
            continue
        if not line.strip() and delimiters:
            continue
        for field in _split_fields(line, delimiters, Whitespace, bool(MultipleDelimsAsOne), quoted):
            stream.append((field, line_number))
    conversions = [item for item in items if item[0] == "conv" and not item[3]]
    columns = [[] for _ in conversions]
    index = 0
    remainder = None
    cycles = 0
    last_line = -1
    stopped = False
    while index < len(stream) and (repetitions is None or cycles < repetitions):
        output = 0
        for item in items:
            if index >= len(stream) and remainder is None:
                stopped = True
                break
            field = remainder if remainder is not None else stream[index][0]
            if item[0] == "literal":
                if field.startswith(item[1]):
                    field = field[len(item[1]):]
                    if field:
                        remainder = field
                    else:
                        remainder = None
                        last_line = stream[index][1]
                        index += 1
                    continue
                stopped = True
                break
            _, kind, width, skip = item
            if width is not None and kind in ("s", "c") and len(field) > width:
                piece, rest = field[:width], field[width:]
            elif kind in _INTEGER_CLASSES or kind in _FLOAT_CLASSES:
                if field in empty_tokens or field == "":
                    piece, rest = None, ""
                else:
                    piece, rest = _parse_number(field, kind)
                    if piece is None:
                        if not ReturnOnError:
                            raise ValueError(f"Mismatch between file and format near {field!r}")
                        stopped = True
                        break
            elif kind == "q":
                piece, rest = (field[1:-1].replace('""', '"') if len(field) > 1 and field[0] == field[-1] == '"'
                               else field), ""
            elif kind == "c":
                piece, rest = field[:1], field[1:]
            elif kind.startswith("["):
                found = re.match(_set_pattern(kind).pattern + "*", field)
                piece, rest = found.group(), field[found.end():]
            else:
                piece, rest = field, ""
            if rest:
                remainder = rest
            else:
                remainder = None
                last_line = stream[index][1]
                index += 1
            if skip:
                continue
            columns[output].append(piece)
            output += 1
        if stopped:
            break
        cycles += 1
    cells = []
    for item, values in zip(conversions, columns):
        kind = item[1]
        if kind in _INTEGER_CLASSES:
            target = _INTEGER_CLASSES[kind]
            info = np.iinfo(target)
            filler = 0 if np.isnan(float(EmptyValue)) else float(EmptyValue)
            numbers = [filler if v is None else min(max(round(v), info.min), info.max) for v in values]
            cells.append(np.array(numbers, dtype=target).reshape(-1, 1))
        elif kind in _FLOAT_CLASSES:
            numbers = [float(EmptyValue) if v is None else v for v in values]
            cells.append(np.array(numbers, dtype=_FLOAT_CLASSES[kind]).reshape(-1, 1))
        elif kind == "c":
            cells.append(char("".join(values)).reshape(-1, 1).view(CharArray) if values else char(""))
        else:
            cells.append(CellArray((len(values), 1), [char(v) for v in values]))
    if CollectOutput:
        merged = []
        for cell in cells:
            if merged and isinstance(cell, np.ndarray) and not isinstance(cell, (CellArray, CharArray)) \
                    and isinstance(merged[-1], np.ndarray) and not isinstance(merged[-1], (CellArray, CharArray)) \
                    and merged[-1].dtype == cell.dtype and merged[-1].shape[0] == cell.shape[0]:
                merged[-1] = np.hstack((merged[-1], cell))
            elif merged and isinstance(cell, CellArray) and isinstance(merged[-1], CellArray) \
                    and merged[-1].shape[0] == cell.shape[0]:
                combined = np.concatenate((np.asarray(merged[-1]), np.asarray(cell)), axis=1)
                merged[-1] = CellArray(combined.shape, list(combined.ravel(order="F")))
            else:
                merged.append(cell)
        cells = merged
    position = len(content)
    if fid is not None:
        if repetitions is not None and index < len(stream):
            keep = consumed_lines + last_line + 1
            text_before = "\n".join(re.split(r"\r\n|\n|\r", content)[:keep]) + ("\n" if keep else "")
            position = len(text_before)
        channel = _channel(fid)
        channel.handle.seek(start + len(content[:position].encode(channel.encoding, errors="replace")))
    result = CellArray((1, len(cells)), cells)
    return _outputs(nargout, result, float(position))


def file_channels_m40_functions():
    return (fopen, fclose, fgetl, fgets, feof, ftell, frewind, fseek, ferror, fread, fwrite,
            fscanf, sscanf, textscan)
