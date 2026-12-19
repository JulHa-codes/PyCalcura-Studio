"""Argument blocks of functions, rewritten as ordinary statements on the same lines before parsing."""

import re


_BLOCK = re.compile(r"\s*arguments\s*(?:\(\s*(\w+)\s*\))?\s*;?\s*(?:%.*)?$")
_HEADER = re.compile(r"\s*function\b[^%]*")
_ENTRY = re.compile(r"\s*([A-Za-z]\w*(?:\.[A-Za-z]\w*)?)\s*(\([^()]*\))?\s*([A-Za-z][\w.]*)?\s*")
# Classes whose conversion changes the value of an argument.
_CLASSES = frozenset("""string char single double logical int8 int16 int32 int64 uint8 uint16 uint32 uint64""".split())


class ArgumentsError(ValueError):
    """An unsupported entry, with its one-based line."""

    def __init__(self, line, message):
        super().__init__(message)
        self.line = line


def expand(source):
    """Replace argument blocks; every line keeps its number."""
    if "arguments" not in source:
        return source
    lines = source.split("\n")
    position = 0
    header = None  # lines of the last function header, while only blank lines and blocks follow it
    while position < len(lines):
        line = lines[position]
        if _HEADER.match(line):
            first = position
            while lines[position].split("%")[0].rstrip().endswith("...") and position + 1 < len(lines):
                position += 1
            header = (first, position)
        elif header is not None and (match := _BLOCK.match(line)):
            position = _block(lines, header, position, match[1])
        elif line.strip() and not line.lstrip().startswith("%"):
            header = None
        position += 1
    return "\n".join(lines)


def _block(lines, header, start, kind):
    """Rewrite the block that begins at line ``start``; return the position of its last line."""
    stop = start + 1
    while stop < len(lines) and not re.match(r"\s*end\b", lines[stop]):
        stop += 1
    if stop == len(lines):
        raise ArgumentsError(start + 1, "Missing 'end' of the arguments block")
    if kind not in (None, "Input", "Output"):
        raise ArgumentsError(start + 1, f"Arguments blocks of kind {kind} are not supported")
    lines[start] = ""
    entries = []
    for k in range(start + 1, stop):
        if kind != "Output":
            entries.append((k, _without_comment(lines[k])))
        lines[k] = ""
    lines[stop] = re.sub(r"^\s*end\b[\s;]*", "", lines[stop])
    if kind == "Output":
        return stop
    text = "\n".join(lines[header[0]:header[1] + 1])
    found = re.search(r"\(([^()]*)\)\s*(?:[;%].*)?$", text.split("%")[0].rstrip(";, \t"))
    names = [name.strip() for name in re.sub(r"\.\.\.[^\n]*\n", "", found[1]).split(",")] if found else []
    options, pending = {}, ""
    for k, entry in entries:
        pending += entry
        if pending.rstrip().endswith("..."):
            pending = pending.rstrip()[:-3]
            continue
        if pending.strip():
            lines[k] = _entry(pending, k + 1, names, options)
        pending = ""
    for name, defaults in options.items():
        # Name-value arguments arrive as trailing pairs.
        if names[-1:] != [name]:
            raise ArgumentsError(start + 1, "Name-value arguments must be the last argument")
        replaced = text[:found.start(1)] + re.sub(rf"\b{name}\b(?=\s*$)", "varargin", found[1]) + text[found.end(1):]
        lines[header[0]:header[1] + 1] = replaced.split("\n")
        loop = f"{name}Index"
        lines[start] = f"{name} = struct();"
        lines[stop] = (f"for {loop} = 1:2:numel(varargin), {name}.(char(varargin{{{loop}}})) = varargin{{{loop} + 1}}; "
                       f"end; {' '.join(defaults)} {lines[stop]}")
    return stop


def _without_comment(line):
    """A line without its comment; quotes after a name or a bracket are transposes."""
    quote, previous = None, ""
    for k, letter in enumerate(line):
        if quote:
            quote = None if letter == quote else quote
        elif letter == '"' or letter == "'" and not re.match(r"[\w)\]}.']", previous):
            quote = letter
        elif letter == "%":
            return line[:k]
        previous = letter
    return line


def _entry(text, number, names, options):
    """Statements for one argument: its default, the conversion to its class and its checks."""
    match = _ENTRY.match(text)
    if not match:
        raise ArgumentsError(number, "Expected an argument name in the arguments block")
    name, _, kind = match.groups()
    rest = text[match.end():].strip()
    checks = ""
    if rest.startswith("{"):
        depth = 0
        for k, letter in enumerate(rest):
            depth += (letter == "{") - (letter == "}")
            if depth == 0:
                checks, rest = rest[1:k], rest[k + 1:].strip()
                break
    default = None
    if rest.startswith("="):
        default = rest[1:].strip().rstrip(";")
    elif rest:
        raise ArgumentsError(number, f"Unexpected text {rest!r} in the arguments block")
    statements = []
    after = ([f"{name} = {kind}({name});"] if kind in _CLASSES else []) + [
        f"{check};" if "(" in check else f"{check}({name});" for check in _split(checks)]
    if "." in name:
        owner, field = name.split(".")
        defaults = options.setdefault(owner, [])
        if default is not None:
            defaults.append(f"if ~isfield({owner}, '{field}'), {name} = {default}; end;")
            defaults.extend(after)
        elif after:
            defaults.append(f"if isfield({owner}, '{field}'), {' '.join(after)} end;")
        return ""
    if name not in names:
        if name == "varargin":
            return ""
        raise ArgumentsError(number, f"{name} is not an argument of the function")
    if default is not None:
        statements.append(f"if nargin < {names.index(name) + 1}, {name} = {default}; end;")
    return " ".join(statements + after)


def _split(text):
    """Validators separated by commas outside brackets."""
    parts, depth, current = [], 0, ""
    for letter in text:
        depth += (letter in "([{") - (letter in ")]}")
        if letter == "," and depth == 0:
            parts.append(current)
            current = ""
        else:
            current += letter
    return [part.strip() for part in [*parts, current] if part.strip()]
