"""Markup in plot texts: symbol commands, subscripts and superscripts, converted to Matplotlib math text."""

import re
from functools import lru_cache


_SYMBOLS = frozenset("""
    alpha beta gamma delta epsilon varepsilon zeta eta theta vartheta iota kappa lambda mu nu xi pi rho varrho sigma
    varsigma tau upsilon phi varphi chi psi omega Gamma Delta Theta Lambda Xi Pi Sigma Upsilon Phi Psi Omega
    infty partial nabla int sum prod pm mp times div cdot circ bullet ast leq geq le ge neq ne approx sim equiv
    propto ll gg leftarrow rightarrow uparrow downarrow leftrightarrow Leftarrow Rightarrow forall exists in notin
    cup cap subset supset subseteq supseteq emptyset angle perp parallel ell hbar Re Im aleph prime ldots cdots
    otimes oplus wedge vee surd neg
""".split())
_FONT_COMMANDS = frozenset(("bf", "it", "rm", "sl", "tt"))
_COMMAND = re.compile(r"\\([A-Za-z]+)")
_STYLE = re.compile(r"\\(?:fontsize|fontname|color)(?:\[[^\]]*\])?\{[^}]*\}")


def _group(text, start):
    """The content of the brace group at ``start`` and the position after it, or None."""
    depth = 0
    for position in range(start, len(text)):
        if text[position] == "{":
            depth += 1
        elif text[position] == "}":
            depth -= 1
            if not depth:
                return text[start + 1:position], position + 1
    return None


def _math(text):
    """Math-mode source of plain text that may contain symbol commands and nested scripts."""
    result, position = [], 0
    while position < len(text):
        character = text[position]
        command = _COMMAND.match(text, position)
        if command:
            name = command[1]
            if name in _SYMBOLS:
                result.append(f"\\{name} ")
            elif name not in _FONT_COMMANDS:
                return None
            position = command.end()
        elif character in "^_":
            script = _script(text, position + 1)
            if script is None:
                return None
            result.append(f"{character}{{{script[0]}}}")
            position = script[1]
        elif character in "{}":
            position += 1
        elif character == " ":
            result.append("\\ ")
            position += 1
        elif character in "$%#&":
            result.append("\\" + character)
            position += 1
        else:
            end = position
            while end < len(text) and text[end] not in "\\^_{} $%#&":
                end += 1
            result.append(f"\\mathregular{{{text[position:end]}}}")
            position = end
    return "".join(result)


def _script(text, position):
    if position >= len(text):
        return None
    if text[position] == "{":
        group = _group(text, position)
        if group is None:
            return None
        source = _math(group[0])
        return None if source is None else (source or "\\ ", group[1])
    command = _COMMAND.match(text, position)
    if command:
        return (f"\\{command[1]}", command.end()) if command[1] in _SYMBOLS else None
    if text[position].isspace():
        return None
    source = _math(text[position])
    return None if source is None else (source, position + 1)


def _bare_script_base(text, position):
    """Whether an unbraced script follows a one-letter symbol, so that file_name stays plain text."""
    if not position:
        return False
    before = re.search(r"(\\?[A-Za-z0-9]+|[)\]}])$", text[:position])
    if not before:
        return False
    word = before[1]
    return word in ")]}" or word.startswith("\\") or len(word) == 1 or word.isdigit()


def _convert(text):
    text = _STYLE.sub("", text)
    result, position = [], 0
    while position < len(text):
        character = text[position]
        command = _COMMAND.match(text, position)
        if command and command[1] in _SYMBOLS:
            result.append(f"$\\{command[1]}$")
            position = command.end()
            continue
        if command and command[1] in _FONT_COMMANDS:
            position = command.end()
            if position < len(text) and text[position] == " ":
                position += 1
            continue
        if character == "\\" and position + 1 < len(text) and text[position + 1] in "_^{}\\":
            result.append(text[position + 1])
            position += 2
            continue
        if character in "^_" and position + 1 < len(text) and (
                text[position + 1] == "{" or character == "^" or _bare_script_base(text, position)):
            script = _script(text, position + 1)
            if script is not None:
                source, position = f"{character}{{{script[0]}}}", script[1]
                if position < len(text) and text[position] in "^_" and text[position] != character:
                    second = _script(text, position + 1)
                    if second is not None:
                        source += f"{text[position]}{{{second[0]}}}"
                        position = second[1]
                result.append(f"${source}$")
                continue
        if character in "{}" and ("\\" in text or "^{" in text or "_{" in text):
            position += 1
            continue
        result.append(character)
        position += 1
    return "".join(result)


def _valid(text):
    from matplotlib.mathtext import MathTextParser

    try:
        for line in text.split("\n"):
            if "$" in line:
                MathTextParser("path").parse(line)
    except (ValueError, RuntimeError):
        return False
    return True


@lru_cache(maxsize=512)
def markup(text, interpreter="tex"):
    """Matplotlib text for a label.

    The interpreter 'tex' (default) renders symbol commands such as \\alpha and scripts such as
    x^2 and R_{in}; an unbraced subscript is applied after single letters only. 'latex' passes
    $...$ math through and 'none' shows the text as written.
    """
    kind = str(interpreter or "tex").casefold()
    if kind not in ("tex", "latex", "none"):
        raise ValueError("Interpreter must be 'tex', 'latex' or 'none'")
    if kind == "none":
        return text.replace("$", r"\$")
    if kind == "latex" or text.count("$") >= 2:
        source = text.replace("$$", "$")
        return source if _valid(source) else text.replace("$", r"\$")
    if not any(character in text for character in "\\^_"):
        return text
    source = _convert(text)
    return source if _valid(source) else text.replace("$", r"\$")


def joined(value):
    """Label text; several texts (a list or a cell of texts) become lines."""
    if isinstance(value, str):
        return value
    if isinstance(value, (tuple, list)):
        return "\n".join(joined(item) for item in value)
    import numpy as np

    array = np.asarray(value)
    if array.dtype.kind in "UO":
        return "\n".join(str(item) for item in array.ravel(order="F"))
    if array.size == 1 and array.dtype.kind in "biuf":
        return format(float(array.reshape(-1)[0]), "g")
    return str(value)
