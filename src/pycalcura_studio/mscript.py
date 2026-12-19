"""Translate .m scripts and function files to editable PyCalcura Studio Python.

The importer parses the whole file (statements, control flow, functions, cells, structures and
indexed assignments) and writes Python that calls the numerical commands directly. Index
operations, assignments and the arithmetic operators whose meaning differs from Python use the
``__mscript_*`` helpers of :mod:`pycalcura_studio.mscript_runtime`. Where possible, each statement
stays on the line of the original source, so that diagnostics and tracebacks point to the same line.
"""

import keyword
import re
from dataclasses import dataclass, field
from functools import lru_cache
from inspect import Parameter, signature
from typing import Optional


class MScriptImportError(ValueError):
    """A conversion diagnostic in the original source (one-based line and column)."""

    def __init__(self, filename, line, column, message):
        self.filename = filename
        self.line = line
        self.column = column
        self.message = message
        super().__init__(f"{filename}:{line}:{column}: {message}")


class MScriptFunctionError(MScriptImportError):
    """The script calls functions that PyCalcura Studio lacks or that the importer cannot translate.

    ``functions`` lists every such name once, in order of first use, as dictionaries with the keys
    ``name``, ``available`` (PyCalcura Studio has a command of that name) and ``lines`` (one-based).
    """

    def __init__(self, filename, line, column, functions):
        self.functions = functions
        super().__init__(filename, line, column, _function_report(functions))


# ======================================================================= tokens

_NUMBER = re.compile(r"(?:0[xX][0-9A-Fa-f]+|(?:[0-9]+(?:\.(?![*/\\^'])[0-9]*)?|\.[0-9]+)(?:[eEdD][+-]?[0-9]+)?)"
                     r"(?:[ij](?![A-Za-z0-9_]))?")
_NAME = re.compile(r"[A-Za-z][A-Za-z0-9_]*")
_OPERATORS = ("==", "~=", "!=", "<=", ">=", "&&", "||", ".*", "./", ".\\", ".^", ".'",
              "+", "-", "*", "/", "\\", "^", "<", ">", "&", "|", "~", "!", "=", ":", ",", ";",
              "(", ")", "[", "]", "{", "}", "@", ".", "'")
_KEYWORDS = frozenset("""
    break case catch classdef continue else elseif end for function global if
    otherwise parfor persistent return spmd switch try while
""".split())
_BLOCK_OPENERS = frozenset(("if", "for", "parfor", "while", "switch", "try", "function", "spmd", "classdef"))
_VALUE_END = frozenset((")", "]", "}", "'", ".'"))
_COMMAND_OPERATORS = ("==", "~=", "<=", ">=", "&&", "||", ".*", "./", ".\\", ".^",
                      "+", "-", "*", "/", "\\", "^", "<", ">", "&", "|", ":", "=")


@dataclass
class _Token:
    kind: str  # num, name, kw, str, dstr, op, nl, cmd, eof
    text: str
    line: int
    col: int  # one-based
    space: bool = False  # whitespace before the token on the same line
    value: object = None
    index_end: bool = False


class _Lexer:
    def __init__(self, source, filename):
        self.filename = filename
        self.lines = source.split("\n")
        self.tokens = []
        self.comments = {}  # line -> (text, standalone)
        self.variables = _assigned_names_by_text(source)

    def error(self, line, column, message):
        raise MScriptImportError(self.filename, line, column, message)

    def run(self):
        stack = []
        self.opened = []
        block = 0
        block_start = 0
        for number, text in enumerate(self.lines, 1):
            stripped = text.strip()
            if stripped in ("%{", "#{"):
                if not block:
                    block_start = (number, text.index(stripped) + 1)
                block += 1
                self.comments[number] = (stripped[1:], True)
                continue
            if block:
                if stripped in ("%}", "#}"):
                    block -= 1
                    self.comments[number] = (stripped[1:], True)
                else:
                    self.comments[number] = (text.strip(), True)
                continue
            continued = self.line(number, text, stack)
            if continued:
                continue
            if stack and stack[-1] in "[{":
                self.add("op", ";", number, len(text) + 1, value="row")
            elif stack:
                continue  # a line break inside parentheses continues the expression
            else:
                self.add("nl", "", number, len(text) + 1)
        if block:
            self.error(*block_start, "Block comment is not closed")
        if stack:
            self.error(*self.opened[-1], f"Missing closing bracket for {stack[-1]!r}")
        self.add("eof", "", len(self.lines) + 1, 1)
        return self.tokens

    def add(self, kind, text, line, col, space=False, value=None, index_end=False):
        token = _Token(kind, text, line, col, space, value, index_end)
        self.tokens.append(token)
        return token

    def _statement_start(self):
        for token in reversed(self.tokens):
            if token.kind == "nl":
                return True
            if token.kind == "op" and token.text in ",;" and token.value != "row":
                return True
            if token.kind == "kw" and token.text in ("else", "try", "otherwise", "end"):
                return True
            return False
        return True

    def line(self, number, text, stack):
        position = 0
        space = False
        first_on_line = True
        while position < len(text):
            character = text[position]
            if character in " \t\f\v\r":
                position += 1
                space = True
                continue
            column = position + 1
            if character == "%":
                comment = text[position + 1:]
                if comment or first_on_line:
                    self.comments[number] = (comment, first_on_line)
                return False
            if text.startswith("...", position):
                rest = text[position + 3:].strip()
                if rest:
                    self.comments[number] = (rest.lstrip("%").strip() if rest.startswith("%") else rest, False)
                return True
            if character == "!" and first_on_line and not stack and not text.startswith("!=", position):
                self.error(number, column, "Shell commands are outside the supported .m subset")
            if not stack and self._statement_start():
                consumed = self.command(number, text, position, space)
                if consumed is not None:
                    position = consumed
                    first_on_line = False
                    space = False
                    continue
            previous = self.tokens[-1] if self.tokens else None
            same_line = previous is not None and previous.line == number and previous.kind not in ("nl", "eof")
            if character == "'":
                transpose = same_line and (
                    previous.kind in ("name", "num", "str", "dstr") or previous.text in _VALUE_END
                    or previous.kind == "kw" and previous.index_end
                ) and not (space and stack and stack[-1] in "[{")
                if transpose:
                    self.add("op", "'", number, column, space)
                    position += 1
                else:
                    position = self.string(number, text, position, "'", space)
                space = False
                first_on_line = False
                continue
            if character == '"':
                position = self.string(number, text, position, '"', space)
                space = False
                first_on_line = False
                continue
            match = _NUMBER.match(text, position)
            if match and (character.isdigit() or character == "." and position + 1 < len(text)
                          and text[position + 1].isdigit()):
                self.add("num", match[0], number, column, space)
                position = match.end()
            elif (match := _NAME.match(text, position)):
                word = match[0]
                if word in _KEYWORDS:
                    in_index = any(bracket in "({" for bracket in stack)
                    self.add("kw", word, number, column, space, index_end=word == "end" and in_index)
                else:
                    self.add("name", word, number, column, space)
                position = match.end()
            else:
                for operator in _OPERATORS:
                    if text.startswith(operator, position):
                        break
                else:
                    self.error(number, column, f"Unexpected character {character!r}")
                if operator == ".'" and not (same_line and (
                        previous.kind in ("name", "num", "str", "dstr") or previous.text in _VALUE_END)):
                    operator = "."
                if operator in ("(", "[", "{"):
                    stack.append(operator)
                    self.opened.append((number, column))
                elif operator in (")", "]", "}"):
                    expected = {")": "(", "]": "[", "}": "{"}[operator]
                    if not stack or stack[-1] != expected:
                        self.error(number, column, f"Unmatched {operator!r}")
                    stack.pop()
                    self.opened.pop()
                self.add("op", operator, number, column, space)
                position += len(operator)
            space = False
            first_on_line = False
        return False

    def string(self, number, text, position, quote, space):
        end = position + 1
        while True:
            end = text.find(quote, end)
            if end < 0:
                self.error(number, position + 1, "Text literal is not closed")
            if text.startswith(quote * 2, end):
                end += 2
                continue
            break
        value = text[position + 1:end].replace(quote * 2, quote)
        self.add("str" if quote == "'" else "dstr", text[position:end + 1], number, position + 1, space, value)
        return end + 1

    def command(self, number, text, position, space):
        """Command syntax such as ``hold on`` or ``format long``: the arguments are words."""
        match = _NAME.match(text, position)
        if not match or match[0] in _KEYWORDS or match[0] in self.variables:
            return None
        after = match.end()
        if after >= len(text) or text[after] not in " \t":
            return None
        start = after
        while start < len(text) and text[start] in " \t":
            start += 1
        if start >= len(text) or text[start] in "=(,;%":
            return None
        for operator in _COMMAND_OPERATORS:
            if text.startswith(operator, start):
                following = start + len(operator)
                if following >= len(text) or text[following] in " \t" or operator == "=":
                    return None
                break
        words, position = [], start
        while position < len(text):
            character = text[position]
            if character in " \t":
                position += 1
                continue
            if character in ",;%":
                break
            if character == "'":
                end = position + 1
                value = []
                while True:
                    found = text.find("'", end)
                    if found < 0:
                        self.error(number, position + 1, "Text literal is not closed")
                    value.append(text[end:found])
                    if text.startswith("''", found):
                        value.append("'")
                        end = found + 2
                        continue
                    break
                words.append("".join(value))
                position = found + 1
                continue
            end = position
            depth = 0
            while end < len(text) and (text[end] not in " \t,;%" or depth and match[0] == "syms"):
                depth += (text[end] == "(") - (text[end] == ")")
                end += 1
            words.append(text[position:end])
            position = end
        self.add("cmd", match[0], number, position + 1 - (position - match.start()), space, words)
        self.tokens[-1].col = match.start() + 1
        return position


def _assigned_names_by_text(source):
    names = set(re.findall(r"(?m)^[ \t]*([A-Za-z][A-Za-z0-9_]*)\s*(?:\([^=]*\)|\{[^=]*\}|\.[A-Za-z][\w.]*)?\s*=(?!=)",
                           source))
    for group in re.findall(r"\[([^\]=]*)\]\s*=(?!=)", source):
        names.update(re.findall(r"[A-Za-z][A-Za-z0-9_]*", group))
    for header in re.findall(r"(?m)^\s*function\b([^\n%]*)", source):
        names.update(re.findall(r"[A-Za-z][A-Za-z0-9_]*", header))
    names.update(re.findall(r"(?m)\bfor\s*\(?\s*([A-Za-z][A-Za-z0-9_]*)\s*=", source))
    return names


# ======================================================================= syntax tree

@dataclass
class _Node:
    line: int
    col: int


@dataclass
class _Num(_Node):
    text: str


@dataclass
class _Str(_Node):
    value: str
    double: bool


@dataclass
class _Name(_Node):
    name: str


@dataclass
class _End(_Node):
    pass


@dataclass
class _Colon(_Node):
    pass


@dataclass
class _Binary(_Node):
    op: str
    left: _Node
    right: _Node


@dataclass
class _Unary(_Node):
    op: str
    operand: _Node


@dataclass
class _Transpose(_Node):
    operand: _Node
    conjugate: bool


@dataclass
class _Range(_Node):
    start: _Node
    step: Optional[_Node]
    stop: _Node


@dataclass
class _Index(_Node):
    target: _Node
    args: list
    brace: bool


@dataclass
class _Field(_Node):
    target: _Node
    name: Optional[str]
    dynamic: Optional[_Node] = None


@dataclass
class _Matrix(_Node):
    rows: list
    cell: bool


@dataclass
class _Anonymous(_Node):
    params: list
    body: _Node


@dataclass
class _Handle(_Node):
    name: str


@dataclass
class _Ignore(_Node):
    pass


@dataclass
class _Stmt:
    line: int
    col: int


@dataclass
class _ExprStmt(_Stmt):
    expr: _Node
    display: bool


@dataclass
class _Assign(_Stmt):
    targets: list
    value: _Node
    display: bool


@dataclass
class _If(_Stmt):
    clauses: list  # (line, condition, body)
    orelse: Optional[list]
    else_line: int
    end_line: int


@dataclass
class _For(_Stmt):
    variable: _Node
    iterable: _Node
    body: list
    end_line: int


@dataclass
class _While(_Stmt):
    condition: _Node
    body: list
    end_line: int


@dataclass
class _Switch(_Stmt):
    subject: _Node
    cases: list  # (line, value, body)
    otherwise: Optional[tuple]  # (line, body)
    end_line: int


@dataclass
class _Try(_Stmt):
    body: list
    catch_line: int
    identifier: Optional[str]
    handler: list
    end_line: int


@dataclass
class _Simple(_Stmt):
    keyword: str  # break, continue, return


@dataclass
class _Declare(_Stmt):
    keyword: str  # global, persistent
    names: list


@dataclass
class _Command(_Stmt):
    name: str
    words: list
    display: bool


@dataclass
class _Function(_Stmt):
    name: str
    params: list
    outputs: list
    body: list
    end_line: int
    functions: list = field(default_factory=list)  # nested functions


# ======================================================================= parser

class _Parser:
    def __init__(self, tokens, filename):
        self.tokens = tokens
        self.filename = filename
        self.position = 0
        self.matrix = False  # parsing elements of [] or {}: whitespace separates elements

    @property
    def token(self):
        return self.tokens[self.position]

    def peek(self, offset=1):
        index = min(self.position + offset, len(self.tokens) - 1)
        return self.tokens[index]

    def advance(self):
        token = self.token
        if token.kind != "eof":
            self.position += 1
        return token

    def at(self, text, kind="op"):
        return self.token.kind == kind and self.token.text == text

    def take(self, text, kind="op"):
        if self.at(text, kind):
            return self.advance()
        return None

    def expect(self, text, kind="op"):
        token = self.take(text, kind)
        if token is None:
            self.error(f"Expected {text!r}")
        return token

    def error(self, message, token=None):
        token = self.token if token is None else token
        raise MScriptImportError(self.filename, token.line, token.col, message)

    # ------------------------------------------------------------ statements

    def parse_file(self):
        """Return (script statements, functions, endless) for the whole file."""
        openers = sum(1 for t in self.tokens if t.kind == "kw" and t.text in _BLOCK_OPENERS)
        ends = sum(1 for t in self.tokens if t.kind == "kw" and t.text == "end" and not t.index_end)
        functions = sum(1 for t in self.tokens if t.kind == "kw" and t.text == "function")
        self.endless = functions and ends == openers - functions
        statements, functions_found = [], []
        while True:
            body, stop = self.block(("function",), top=True)
            statements.extend(body)
            if stop.kind == "eof":
                break
            functions_found.append(self.function())
        return statements, functions_found

    def block(self, enders, top=False):
        statements = []
        while True:
            token = self.token
            if token.kind == "eof":
                if not top and "eof" not in enders:
                    self.error("Missing 'end' for a block")
                return statements, token
            if token.kind == "nl" or token.kind == "op" and token.text in ",;":
                self.advance()
                continue
            if token.kind == "kw" and token.text in enders:
                return statements, token
            statements.append(self.statement())

    def terminator(self):
        """Consume the statement separator and return whether the result is displayed."""
        token = self.token
        if token.kind == "op" and token.text == ";":
            self.advance()
            return False
        if token.kind == "op" and token.text == ",":
            self.advance()
            return True
        if token.kind in ("nl", "eof"):
            return True
        if token.kind == "kw" and token.text in ("end", "else", "elseif", "case", "otherwise", "catch",
                                                   "function"):
            return True
        self.error("Unexpected token after statement")

    def statement(self):
        token = self.token
        if token.kind == "kw":
            handler = getattr(self, f"statement_{token.text}", None)
            if handler is None:
                if token.text in ("classdef", "spmd"):
                    self.error(f"{token.text!r} blocks are outside the supported .m subset")
                self.error(f"Unexpected keyword {token.text!r}")
            return handler()
        if token.kind == "cmd":
            self.advance()
            display = self.terminator()
            return _Command(token.line, token.col, token.text, list(token.value), display)
        if token.kind == "op" and token.text == "[" and self.multiple_assignment():
            return self.multi_assign()
        expression = self.expression()
        if self.at("="):
            self.check_target(expression)
            self.advance()
            value = self.expression()
            display = self.terminator()
            return _Assign(token.line, token.col, [expression], value, display)
        display = self.terminator()
        return _ExprStmt(token.line, token.col, expression, display)

    def check_target(self, node):
        root = node
        while isinstance(root, (_Index, _Field)):
            root = root.target
        if not isinstance(root, _Name):
            self.error("The left side of an assignment must be a variable", self._token_at(node))

    def _token_at(self, node):
        return _Token("op", "", node.line, node.col)

    def multiple_assignment(self):
        depth = 0
        for offset in range(len(self.tokens) - self.position):
            token = self.peek(offset)
            if token.kind in ("nl", "eof"):
                return False
            if token.kind == "op" and token.text in "([{":
                depth += 1
            elif token.kind == "op" and token.text in ")]}":
                depth -= 1
                if depth == 0:
                    following = self.peek(offset + 1)
                    return following.kind == "op" and following.text == "="
        return False

    def multi_assign(self):
        start = self.expect("[")
        targets = []
        saved = self.matrix
        self.matrix = True
        while not self.at("]"):
            if self.take(","):
                continue
            token = self.token
            if token.kind == "op" and token.text in ("~", "!") and self.peek().kind == "op" \
                    and self.peek().text in (",", "]"):
                self.advance()
                targets.append(_Ignore(token.line, token.col))
                continue
            if token.kind != "name":
                self.error("Expected a variable in the output list")
            target = self.postfix(_Name(token.line, token.col, self.advance().text))
            targets.append(target)
        self.matrix = saved
        self.expect("]")
        self.expect("=")
        value = self.expression()
        display = self.terminator()
        node = _Assign(start.line, start.col, targets, value, display)
        node.spread = len(targets) == 1 and (
            isinstance(targets[0], _Field) or isinstance(targets[0], _Index) and targets[0].brace)
        return node

    def body_until(self, enders):
        body, stop = self.block(enders)
        if stop.kind == "eof":
            self.error("Missing 'end' for a block", stop)
        return body, stop

    def statement_if(self):
        start = self.advance()
        clauses = []
        condition = self.expression()
        self.take(",") or self.take(";")
        body, stop = self.body_until(("elseif", "else", "end"))
        clauses.append((start.line, condition, body))
        orelse, else_line = None, 0
        while stop.text == "elseif":
            self.advance()
            condition = self.expression()
            self.take(",") or self.take(";")
            body, next_stop = self.body_until(("elseif", "else", "end"))
            clauses.append((stop.line, condition, body))
            stop = next_stop
        if stop.text == "else":
            self.advance()
            else_line = stop.line
            orelse, stop = self.body_until(("end",))
        end = self.expect("end", "kw")
        return _If(start.line, start.col, clauses, orelse, else_line, end.line)

    def statement_for(self):
        start = self.advance()
        parenthesized = self.take("(")
        if self.token.kind != "name":
            self.error("Expected a loop variable")
        variable = self.postfix(_Name(self.token.line, self.token.col, self.advance().text), assignment=True)
        self.expect("=")
        iterable = self.expression()
        if parenthesized:
            self.expect(")")
        self.take(",") or self.take(";")
        body, _ = self.body_until(("end",))
        end = self.expect("end", "kw")
        return _For(start.line, start.col, variable, iterable, body, end.line)

    statement_parfor = statement_for

    def statement_while(self):
        start = self.advance()
        condition = self.expression()
        self.take(",") or self.take(";")
        body, _ = self.body_until(("end",))
        end = self.expect("end", "kw")
        return _While(start.line, start.col, condition, body, end.line)

    def statement_switch(self):
        start = self.advance()
        subject = self.expression()
        cases, otherwise = [], None
        while True:
            token = self.token
            if token.kind == "nl" or token.kind == "op" and token.text in ",;":
                self.advance()
                continue
            break
        while self.at("case", "kw"):
            case = self.advance()
            value = self.expression()
            self.take(",") or self.take(";")
            body, _ = self.body_until(("case", "otherwise", "end"))
            cases.append((case.line, value, body))
        if self.at("otherwise", "kw"):
            other = self.advance()
            self.take(",") or self.take(";")
            body, _ = self.body_until(("end",))
            otherwise = (other.line, body)
        if not self.at("end", "kw"):
            self.error("Expected 'case', 'otherwise' or 'end' in a switch block")
        end = self.advance()
        return _Switch(start.line, start.col, subject, cases, otherwise, end.line)

    def statement_try(self):
        start = self.advance()
        self.take(",") or self.take(";")
        body, stop = self.body_until(("catch", "end"))
        catch_line, identifier, handler = 0, None, []
        if stop.text == "catch":
            catch = self.advance()
            catch_line = catch.line
            if self.token.kind == "name" and self.token.line == catch.line and (
                    self.peek().kind in ("nl", "eof") or self.peek().kind == "op" and self.peek().text in ",;"):
                identifier = self.advance().text
            self.take(",") or self.take(";")
            handler, _ = self.body_until(("end",))
        end = self.expect("end", "kw")
        return _Try(start.line, start.col, body, catch_line, identifier, handler, end.line)

    def statement_break(self):
        token = self.advance()
        self.terminator()
        return _Simple(token.line, token.col, token.text)

    statement_continue = statement_return = statement_break

    def statement_global(self):
        token = self.advance()
        names = []
        while self.token.kind == "name":
            names.append(self.advance().text)
        if self.token.kind == "cmd":
            names.append(self.token.text)
            names.extend(self.advance().value)
        self.terminator()
        return _Declare(token.line, token.col, token.text, names)

    statement_persistent = statement_global

    def statement_function(self):
        return self.function(nested=True)

    def function(self, nested=False):
        start = self.expect("function", "kw")
        outputs = []
        if self.at("["):
            self.advance()
            while not self.at("]"):
                if self.take(","):
                    continue
                if self.token.kind != "name":
                    self.error("Expected an output name")
                outputs.append(self.advance().text)
            self.advance()
            self.expect("=")
        name_token = self.token
        if name_token.kind == "cmd":
            # "function name" alone on a line can look like command syntax to the lexer.
            self.error("Unexpected text after the function name", name_token)
        if name_token.kind != "name":
            self.error("Expected a function name")
        self.advance()
        if self.at("="):
            outputs = [name_token.text]
            self.advance()
            name_token = self.token
            if name_token.kind != "name":
                self.error("Expected a function name")
            self.advance()
        name = name_token.text
        while self.at("."):
            self.advance()
            if self.token.kind != "name":
                self.error("Expected a function name")
            name += "." + self.advance().text
        params = []
        if self.take("("):
            while not self.at(")"):
                if self.take(","):
                    continue
                token = self.token
                if token.kind == "op" and token.text in ("~", "!"):
                    self.advance()
                    params.append("~")
                elif token.kind == "name":
                    params.append(self.advance().text)
                else:
                    self.error("Expected a parameter name")
            self.advance()
        if "." in name:
            self.error("Class methods are outside the supported .m subset", name_token)
        enders = ("function", "eof") if self.endless else ("end", "function")
        body, functions = [], []
        while True:
            part, stop = self.block(enders)
            body.extend(part)
            if stop.kind == "eof":
                if not self.endless:
                    self.error(f"Missing 'end' for function {name!r}", stop)
                end_line = stop.line
                break
            if stop.text == "function":
                if self.endless:
                    end_line = stop.line
                    break
                functions.append(self.function(nested=True))
                continue
            end_line = self.advance().line
            break
        return _Function(start.line, start.col, name, params, outputs, body, end_line, functions)

    # ------------------------------------------------------------ expressions

    def expression(self):
        return self.binary(0)

    _LEVELS = (("||",), ("&&",), ("|",), ("&",), ("==", "~=", "!=", "<", "<=", ">", ">="))

    def element_boundary(self):
        """Inside [] or {}, a spaced sign before an unspaced operand starts a new element."""
        token = self.token
        if not self.matrix or not token.space:
            return False
        following = self.peek()
        return token.text in ("+", "-") and not following.space and following.kind != "eof"

    def binary(self, level):
        if level == len(self._LEVELS):
            return self.range()
        left = self.binary(level + 1)
        while self.token.kind == "op" and self.token.text in self._LEVELS[level] and not self.element_boundary():
            operator = self.advance()
            right = self.binary(level + 1)
            left = _Binary(operator.line, operator.col, operator.text, left, right)
        return left

    def range(self):
        start = self.additive()
        if not self.at(":") or self.colon_is_argument():
            return start
        colon = self.advance()
        middle = self.additive()
        if self.at(":") and not self.colon_is_argument():
            self.advance()
            stop = self.additive()
            if self.at(":"):
                self.error("A range takes two or three operands")
            return _Range(colon.line, colon.col, start, middle, stop)
        return _Range(colon.line, colon.col, start, None, middle)

    def colon_is_argument(self):
        following = self.peek()
        return following.kind == "op" and following.text in (",", ")", "}") or following.kind == "eof"

    def additive(self):
        left = self.multiplicative()
        while self.token.kind == "op" and self.token.text in ("+", "-") and not self.element_boundary():
            operator = self.advance()
            right = self.multiplicative()
            left = _Binary(operator.line, operator.col, operator.text, left, right)
        return left

    def multiplicative(self):
        left = self.unary()
        while self.token.kind == "op" and self.token.text in ("*", "/", "\\", ".*", "./", ".\\"):
            operator = self.advance()
            right = self.unary()
            left = _Binary(operator.line, operator.col, operator.text, left, right)
        return left

    def unary(self):
        token = self.token
        if token.kind == "op" and token.text in ("-", "+", "~", "!"):
            self.advance()
            operand = self.unary()
            return _Unary(token.line, token.col, "~" if token.text == "!" else token.text, operand)
        return self.power()

    def power(self):
        left = self.postfix(self.primary())
        saw_power = False
        while self.token.kind == "op" and self.token.text in ("^", ".^", "'", ".'"):
            if self.matrix and self.token.space and self.token.text in ("^", ".^") and not self.peek().space:
                break
            operator = self.advance()
            if operator.text in ("'", ".'"):
                left = _Transpose(operator.line, operator.col, left, operator.text == "'")
                saw_power = True
                continue
            signed = self.token.kind == "op" and self.token.text in ("+", "-", "~", "!")
            if signed:
                if saw_power:
                    self.error("Parenthesize chained powers or transposes with a signed exponent", operator)
                sign = self.advance()
                operand = self.postfix(self.primary())
                right = _Unary(sign.line, sign.col, "~" if sign.text == "!" else sign.text, operand)
                if self.token.kind == "op" and self.token.text in ("^", ".^", "'", ".'"):
                    self.error("Parenthesize chained powers or transposes with a signed exponent")
            else:
                right = self.postfix(self.primary())
            saw_power = True
            left = _Binary(operator.line, operator.col, operator.text, left, right)
        return left

    def postfix(self, node, assignment=False):
        while True:
            token = self.token
            if token.kind != "op" or self.matrix and token.space:
                return node
            if token.text == "(" or token.text == "{":
                if assignment and token.text == "(" and False:
                    return node
                self.advance()
                closing = ")" if token.text == "(" else "}"
                args = self.arguments(closing)
                node = _Index(token.line, token.col, node, args, token.text == "{")
            elif token.text == "." and self.peek().kind == "name" and not (self.matrix and self.peek().space):
                self.advance()
                name = self.advance()
                node = _Field(token.line, token.col, node, name.text)
            elif token.text == "." and self.peek().kind == "kw" and not self.peek().space:
                self.advance()
                name = self.advance()
                node = _Field(token.line, token.col, node, name.text)
            elif token.text == "." and self.peek().kind == "op" and self.peek().text == "(":
                self.advance()
                self.advance()
                saved, self.matrix = self.matrix, False
                dynamic = self.expression()
                self.matrix = saved
                self.expect(")")
                node = _Field(token.line, token.col, node, None, dynamic)
            else:
                return node

    def arguments(self, closing):
        saved, self.matrix = self.matrix, False
        args = []
        while True:
            while self.token.kind == "nl":
                self.advance()
            if self.take(closing):
                break
            token = self.token
            if token.kind == "op" and token.text == ":" and self.colon_is_argument():
                self.advance()
                args.append(_Colon(token.line, token.col))
            elif closing == ")" and token.kind == "name" and self.peek().kind == "op" and self.peek().text == "=":
                self.advance()  # name=value is a pair of arguments
                self.advance()
                args.extend((_Str(token.line, token.col, token.text, False), self.expression()))
            else:
                args.append(self.expression())
            if self.take(closing):
                break
            self.expect(",")
        self.matrix = saved
        return args

    def primary(self):
        token = self.token
        if token.kind == "num":
            self.advance()
            return _Num(token.line, token.col, token.text)
        if token.kind in ("str", "dstr"):
            self.advance()
            return _Str(token.line, token.col, token.value, token.kind == "dstr")
        if token.kind == "name":
            self.advance()
            return _Name(token.line, token.col, token.text)
        if token.kind == "kw" and token.text == "end" and token.index_end:
            self.advance()
            return _End(token.line, token.col)
        if token.kind == "op" and token.text == "(":
            self.advance()
            saved, self.matrix = self.matrix, False
            value = self.expression()
            self.matrix = saved
            self.expect(")")
            return value
        if token.kind == "op" and token.text in ("[", "{"):
            return self.matrix_literal()
        if token.kind == "op" and token.text == "@":
            self.advance()
            if self.at("("):
                self.advance()
                params = []
                while not self.at(")"):
                    if self.take(","):
                        continue
                    if self.token.kind == "op" and self.token.text in ("~", "!"):
                        self.advance()
                        params.append("~")
                    elif self.token.kind == "name":
                        params.append(self.advance().text)
                    else:
                        self.error("Expected a parameter name")
                self.advance()
                saved, self.matrix = self.matrix, False
                body = self.expression()
                self.matrix = saved
                return _Anonymous(token.line, token.col, params, body)
            if self.token.kind != "name":
                self.error("Expected a function name after '@'")
            name = self.advance().text
            while self.at(".") and self.peek().kind == "name":
                self.advance()
                name += "." + self.advance().text
            return _Handle(token.line, token.col, name)
        if token.kind == "cmd":
            self.error("Unexpected text")
        if token.kind == "kw":
            self.error(f"Unexpected keyword {token.text!r}")
        if token.kind in ("nl", "eof"):
            self.error("Expression is incomplete")
        self.error("Expected a value")

    def matrix_literal(self):
        opening = self.advance()
        closing = "]" if opening.text == "[" else "}"
        saved, self.matrix = self.matrix, True
        rows, row = [], []
        while True:
            token = self.token
            if token.kind == "op" and token.text == closing:
                self.advance()
                break
            if token.kind == "op" and token.text == ";":
                self.advance()
                if row:
                    rows.append(row)
                row = []
                continue
            if token.kind == "op" and token.text == ",":
                self.advance()
                continue
            if token.kind == "eof":
                self.error("Expected a matrix entry separator or closing ']'")
            if token.kind == "nl":
                self.advance()
                continue
            row.append(self.expression())
            following = self.token
            if following.kind == "op" and following.text in (",", ";", closing):
                continue
            if following.kind == "eof" or following.kind == "nl":
                self.error("Expected a matrix entry separator or closing ']'")
            if not following.space:
                self.error("Expected a matrix entry separator or closing ']'")
        if row:
            rows.append(row)
        self.matrix = saved
        return _Matrix(opening.line, opening.col, rows, closing == "}")


# ======================================================================= analysis

def _walk_statements(statements):
    for statement in statements:
        yield statement
        if isinstance(statement, _If):
            for _, _, body in statement.clauses:
                yield from _walk_statements(body)
            if statement.orelse:
                yield from _walk_statements(statement.orelse)
        elif isinstance(statement, (_For, _While)):
            yield from _walk_statements(statement.body)
        elif isinstance(statement, _Switch):
            for _, _, body in statement.cases:
                yield from _walk_statements(body)
            if statement.otherwise:
                yield from _walk_statements(statement.otherwise[1])
        elif isinstance(statement, _Try):
            yield from _walk_statements(statement.body)
            yield from _walk_statements(statement.handler)


_STRING_CALLS = frozenset(("string", "strings", "compose", "join"))


def _string_names(bodies):
    """Names that a script assigns a double-quoted string or a value built from one."""
    names = set()
    while True:
        size = len(names)
        for statement in _walk_statements(bodies):
            if isinstance(statement, _Assign) and len(statement.targets) == 1 \
                    and isinstance(statement.targets[0], _Name) and _is_string(statement.value, names):
                names.add(statement.targets[0].name)
        if len(names) == size:
            return names


def _is_string(node, names):
    if isinstance(node, _Str):
        return node.double
    if isinstance(node, _Name):
        return node.name in names
    if isinstance(node, _Binary):
        return node.op == "+" and (_is_string(node.left, names) or _is_string(node.right, names))
    if isinstance(node, _Matrix):
        return not node.cell and any(_is_string(item, names) for row in node.rows for item in row)
    if isinstance(node, _Index) and not node.brace and isinstance(node.target, _Name):
        return node.target.name in names or node.target.name in _STRING_CALLS
    return False


def _root(node):
    while isinstance(node, (_Index, _Field)):
        node = node.target
    return node


def _assigned(statements):
    names, mutated = set(), set()
    for statement in _walk_statements(statements):
        targets = []
        if isinstance(statement, _Assign):
            targets = statement.targets
        elif isinstance(statement, _For):
            targets = [statement.variable]
        elif isinstance(statement, _Declare):
            names.update(statement.names)
        elif isinstance(statement, _Try) and statement.identifier:
            names.add(statement.identifier)
        names.update(_symbol_names(statement))
        for target in targets:
            root = _root(target)
            if isinstance(root, _Name):
                names.add(root.name)
                if root is not target:
                    mutated.add(root.name)
    return names, mutated


_ASSUMPTIONS = ("real", "positive", "integer", "rational")


def _symbol_words(statement):
    """The words of a ``syms`` statement, or an empty list."""
    if isinstance(statement, _Command) and statement.name == "syms":
        return statement.words
    if isinstance(statement, _ExprStmt) and isinstance(statement.expr, _Index) \
            and isinstance(statement.expr.target, _Name) and statement.expr.target.name == "syms" \
            and all(isinstance(a, _Str) for a in statement.expr.args):
        return [word for a in statement.expr.args for word in a.value.split()]
    return []


def _symbol_names(statement):
    """Variables that a ``syms`` statement creates; ``f(t)`` creates both names."""
    names = set()
    for word in _symbol_words(statement):
        if word not in _ASSUMPTIONS:
            names.update(re.findall(r"[A-Za-z]\w*", word))
    return names


def _expressions(statement):
    if isinstance(statement, _ExprStmt):
        yield statement.expr
    elif isinstance(statement, _Assign):
        yield from statement.targets
        yield statement.value
    elif isinstance(statement, _If):
        for _, condition, _ in statement.clauses:
            yield condition
    elif isinstance(statement, _For):
        yield statement.variable
        yield statement.iterable
    elif isinstance(statement, _While):
        yield statement.condition
    elif isinstance(statement, _Switch):
        yield statement.subject
        for _, value, _ in statement.cases:
            yield value


def _children(node):
    if isinstance(node, _Binary):
        return (node.left, node.right)
    if isinstance(node, (_Unary, _Transpose)):
        return (node.operand,)
    if isinstance(node, _Range):
        return tuple(n for n in (node.start, node.step, node.stop) if n is not None)
    if isinstance(node, _Index):
        return (node.target, *node.args)
    if isinstance(node, _Field):
        return (node.target,) + ((node.dynamic,) if node.dynamic is not None else ())
    if isinstance(node, _Matrix):
        return tuple(item for row in node.rows for item in row)
    if isinstance(node, _Anonymous):
        return (node.body,)
    return ()


def _uses(statements, variables, found, bound=frozenset()):
    """Record names used like functions: (name, line, column, called)."""
    for statement in _walk_statements(statements):
        if isinstance(statement, _Command):
            found.append((statement.name, statement.line, statement.col, True))
            continue
        for expression in _expressions(statement):
            called_name = (isinstance(statement, _ExprStmt) and expression is statement.expr
                           or isinstance(statement, _Assign) and len(statement.targets) > 1
                           and expression is statement.value)
            if called_name and isinstance(expression, _Name) and expression.name not in variables \
                    and expression.name not in bound:
                found.append((expression.name, expression.line, expression.col, True))
                continue
            _expression_uses(expression, variables, found, bound)


def _expression_uses(node, variables, found, bound):
    if isinstance(node, _Name):
        if node.name not in variables and node.name not in bound:
            found.append((node.name, node.line, node.col, False))
        return
    if isinstance(node, _Handle):
        found.append((node.name, node.line, node.col, True))
        return
    if isinstance(node, _Index) and isinstance(node.target, _Name) and node.target.name not in variables \
            and node.target.name not in bound:
        literal = node.brace or any(isinstance(a, (_Str, _Handle, _Anonymous)) for a in node.args)
        found.append((node.target.name, node.target.line, node.target.col, True if literal else "index"))
        for arg in node.args:
            _expression_uses(arg, variables, found, bound)
        return
    if isinstance(node, _Anonymous):
        _expression_uses(node.body, variables, found, bound | set(node.params))
        return
    if isinstance(node, _Index) and isinstance(node.target, _Field):
        dotted = _dotted(node.target)
        root = _root(node)
        if isinstance(root, _Name) and root.name not in variables and root.name not in bound \
                and "." in dotted and dotted != "containers.Map" and _package_function(node.target) is None:
            found.append((dotted, root.line, root.col, True))
            for arg in node.args:
                _expression_uses(arg, variables, found, bound)
            return
    for child in _children(node):
        _expression_uses(child, variables, found, bound)


# ======================================================================= names

from .mscript_calls_m41 import ADAPTED  # noqa: E402
from .mscript_graphics_m41 import AUTOPLOTS  # noqa: E402
from .mscript_text_m41 import TEXT  # noqa: E402
from .plot_style_m41 import PROPERTIES as _STYLE_PROPERTIES  # noqa: E402

_CONSTANTS = {
    "pi": "pi()", "eps": "eps()", "Inf": "Inf()", "inf": "Inf()", "NaN": "NaN()", "nan": "NaN()",
    "i": "1j", "j": "1j", "true": "True", "false": "False",
}
_CONSTANT_CALLS = {"pi", "eps", "Inf", "inf", "NaN", "nan", "true", "false"}
# Language functions that the runtime provides; the value is the generated Python name.
_LANGUAGE = {
    "error": "__mscript_error", "warning": "__mscript_warning", "rethrow": "__mscript_rethrow",
    "assert": "__mscript_assert", "tic": "__mscript_tic", "toc": "__mscript_toc", "clc": "__mscript_clc",
    "drawnow": "__mscript_drawnow", "zoom": "__mscript_drawnow", "pan": "__mscript_drawnow",
    "rotate3d": "__mscript_drawnow", "datacursormode": "__mscript_drawnow", "brush": "__mscript_drawnow",
    "format": "__mscript_format", "pause": "__mscript_pause",
    "deal": "__mscript_deal", "feval": "__mscript_feval", "class": "__mscript_class",
    "func2str": "__mscript_func2str", "str2func": "__mscript_str2func", "isstruct": "__mscript_isstruct",
    "more": "__mscript_format", "beep": "__mscript_clc", "commandwindow": "__mscript_clc",
    "range": "__mscript_range_of", "inputname": "__mscript_inputname", "gca": "__mscript_gca",
    "gcf": "__mscript_gcf", "set": "__mscript_graphics_set", "keys": "__mscript_keys",
    "values": "__mscript_values", "isKey": "__mscript_isKey", "remove": "__mscript_remove",
    "timeit": "__mscript_timeit", "celldisp": "__mscript_celldisp", "lastwarn": "__mscript_lastwarn",
    "exist": "__mscript_exist", "display": "__mscript_display", "disp": "__mscript_disp",
    "narginchk": "__mscript_narginchk", "nargoutchk": "__mscript_nargoutchk",
    "get": "__mscript_graphics_get", "groot": "__mscript_groot", "findobj": "__mscript_findobj",
    "findall": "__mscript_findobj", "ishandle": "__mscript_ishandle", "isgraphics": "__mscript_ishandle",
    "ishghandle": "__mscript_ishandle", "delete": "__mscript_remove_object", "print": "__mscript_print",
    "saveas": "__mscript_save_figure", "savefig": "__mscript_save_figure",
    "parula": "__mscript_default_colors", "allchild": "__mscript_children", "gobjects": "__mscript_gobjects",
    "eval": "__mscript_eval", "evalc": "__mscript_evalc", "evalin": "__mscript_evalin",
    "assignin": "__mscript_assignin", "load": "__mscript_load", "save": "__mscript_save",
    "exit": "__mscript_quit", "quit": "__mscript_quit", "input": "__mscript_input", "type": "__mscript_type",
    **{name: f"__mscript_{name}" for name in """
        setappdata getappdata isappdata rmappdata guidata who whos lasterr mfilename onCleanup inline
        verLessThan license usejava isdeployed ismcc MException inputParser isobject clearvars
    """.split()},
}
# Functions that call the method of their first argument: ``parse(p, ...)`` is ``p.parse(...)``.
_METHODS = frozenset("addRequired addOptional addParameter addParamValue addSwitch parse getReport throw".split())
# Language functions whose result a statement without a semicolon displays.
_LANGUAGE_ECHO = frozenset("""
    feval
    get ishandle isgraphics ishghandle mfilename class func2str exist isKey keys values getappdata isappdata guidata
    verLessThan license usejava isdeployed inline isstruct range lasterr lastwarn findobj toc
""".split())
# Statements that create variables whose names are only known when the script runs.
_DYNAMIC = frozenset("eval evalc evalin assignin".split())
# Another name of a command in this application.
_ALIASES = {"int": "symint", "mat" + "labFunction": "sym2func"}
# Functions in packages, by the name behind the package.
_PACKAGE_FUNCTIONS = {"lang.makeValidName": "makeValidName", "lang.makeUniqueStrings": "makeUniqueStrings",
                      "net.URLEncode": "urlencode"}
_COLORMAP_NAMES = {"parula": "calcura"}
# Commands that return one-dimensional arrays, which scripts treat as row vectors.
_ROW_RESULTS = frozenset({"linspace", "logspace", "randperm", "primes", "histcounts"})
_LANGUAGE_NARGOUT = {"deal", "feval", "lastwarn", "lasterr", "fileattrib"}
# Functions whose first text argument is data: a literal stays a character array there, while
# later literals are options and become Python strings.
_CHAR_FIRST = frozenset("""
    length numel size isempty ndims double single int8 int16 int32 int64 uint8 uint16 uint32 uint64
    logical fliplr flipud flip rot90 ischar isstring upper lower strtrim deblank strsplit strjoin
    regexp regexpi regexprep strrep strfind strtok sprintf num2cell cellstr repmat reshape sort unique
    ismember setdiff union intersect isspace isletter isstrprop abs sum disp strncmp strncmpi
    circshift isrow iscolumn isvector isscalar
""".split())
# Functions whose text arguments are all data.
_CHAR_ALL = frozenset("""struct strcat strvcat horzcat vertcat cat char cell2struct cellstr
    double single int8 int16 int32 int64 uint8 uint16 uint32 uint64""".split())
_UNTRANSLATABLE = frozenset(("keyboard", "dbstop"))
# Property names that graphics commands accept as keywords, by their lower-case form.
_PROPERTY_NAMES = {name.lower(): name for name in """
    FontSize FontWeight FontName FontAngle Location BarWidth BaseValue Alpha Orientation Normalization NumBins BinWidth
    BinEdges BinLimits BinMethod BinCounts DisplayStyle LevelList LevelStep Interpreter HorizontalAlignment
    VerticalAlignment Rotation Visible Units Position Parent BackgroundColor Margin NumColumns TextColor Box
    TileSpacing Padding Labels Notch Whisker Symbol Colors Widths GroupNames Label LabelOrientation
    LabelHorizontalAlignment LabelVerticalAlignment Ticks TickLabels Limits Direction ShowArrowHead AutoScale
    AutoScaleFactor MaxHeadSize Horizontal CapSize Name NumberTitle MenuBar ToolBar Resize WindowStyle
    PaperPosition PaperUnits PaperSize PaperOrientation PaperPositionMode Renderer InvertHardcopy
    DockControls WindowState OuterPosition InnerPosition CloseRequestFcn XLim YLim ZLim XTick YTick
    XTickLabel YTickLabel XScale YScale XGrid YGrid NextPlot DataAspectRatio ColorOrder XAxisLocation YAxisLocation
    XData YData ZData MaximumNumPoints String HeadStyle HeadLength HeadWidth FitBoxToText Resolution ContentType
    Style MarkerSize Edges Vertices Faces FaceVertexCData Jitter XJitter YJitter Title Subtitle TitlePosition
    LineStyleOrder LegendVisible ColorMap TickDir GridLineStyle DisplayNames InitialMagnification Border Reduce
    DisplayRange XLabel YLabel ZLabel
""".split()}
_PROPERTY_NAMES.update(_STYLE_PROPERTIES)
_NO_ECHO = frozenset("""
    disp display fprintf print printf rng clear close clf figure hold grid axis title xlabel ylabel
    zlabel legend subplot colorbar colormap view xlim ylim zlim plot plot3 surf mesh contour contourf
    scatter scatter3 bar barh histogram stairs stem area errorbar semilogx semilogy loglog imagesc
    sgtitle tiledlayout nexttile xline yline exportgraphics savefig saveas cd addpath rmpath
    save load savemat loadmat help syms writetable writematrix mkdir delete set
    text line fill patch pie quiver polarplot polar pcolor surfc meshc contour3 fplot fimplicit imshow image
    syms cla axes annotation light lighting material camlight sgtitle who whos eval evalc evalin assignin setappdata
    heatmap hist shading zticks zticklabels frewind setenv ver copyfile movefile rmdir tic
""".split())
_PYTHON_RESERVED = frozenset(keyword.kwlist) | {"locals", "globals", "print", "char"}


def _python_name(name):
    return name + "_" if name in _PYTHON_RESERVED else name


def _number(text):
    """Untyped numeric literals are doubles, even without a decimal point."""
    imaginary = text.endswith(("i", "j"))
    digits = text[:-1] if imaginary else text
    if digits[:2].lower() == "0x":
        digits = f"{float(int(digits, 16))!r}"
    digits = digits.replace("d", "e").replace("D", "e")
    if digits.isdecimal():
        digits += ".0"
    elif digits.endswith("."):
        digits += "0"
    return digits + "j" if imaginary else digits


@lru_cache(maxsize=1)
def _catalog_signatures():
    from . import catalog, data_import
    from .plots import PlotStore

    functions = {**catalog.numeric_functions(), **data_import.commands()}
    graphics = PlotStore().commands()
    functions.update(graphics)
    return functions, frozenset(graphics)


def _signature_of(name):
    functions, _ = _catalog_signatures()
    function = functions.get(name)
    if function is None:
        return None
    try:
        return signature(function)
    except (TypeError, ValueError):
        return None


def _is_graphics(name):
    return name in _catalog_signatures()[1]


# ======================================================================= units

@dataclass
class _Unit:
    filename: str
    statements: list
    functions: list
    script: bool
    names: dict = field(default_factory=dict)  # function name -> Python name
    primary: Optional[str] = None
    known: frozenset = frozenset()  # variables that exist before the script runs
    comments: dict = field(default_factory=dict)


class _Requested(int):
    """A number of outputs that generated code reads from its ``nargout`` argument."""

    def __format__(self, specification):
        return "nargout"

    __str__ = __repr__ = lambda self: "nargout"


def node_words_only(names):
    """Whether ``clear`` names only loaded code, which this application does not need to clear."""
    return bool(names) and all(n in ("functions", "classes", "mex", "import", "java", "figures") for n in names)


@lru_cache(maxsize=None)
def _needs_arguments(name):
    declared = _signature_of(name)
    return declared is not None and any(
        p.default is Parameter.empty and p.kind in (Parameter.POSITIONAL_ONLY, Parameter.POSITIONAL_OR_KEYWORD)
        for p in declared.parameters.values())


def _package_function(node):
    if not isinstance(node, _Field) or node.name is None:
        return None
    return _PACKAGE_FUNCTIONS.get(_dotted(node).partition(".")[2])


def _is_dynamic(statements):
    """Whether the statements create variables whose names are only known at run time."""
    for statement in _walk_statements(statements):
        if isinstance(statement, _Command) and statement.name in ("load", "eval"):
            return True
        if isinstance(statement, _ExprStmt):
            target = statement.expr.target if isinstance(statement.expr, _Index) else statement.expr
            if isinstance(target, _Name) and target.name == "load":
                return True
        if any(_mentions_expression(e, name) for e in _expressions(statement) for name in _DYNAMIC):
            return True
    return False


def _handle_variables(statements):
    """Variables that only ever hold function handles."""
    handles, others = set(), set()
    for statement in _walk_statements(statements):
        if isinstance(statement, _Assign):
            for target in statement.targets:
                if isinstance(target, _Name):
                    single = len(statement.targets) == 1 and isinstance(statement.value, (_Anonymous, _Handle))
                    (handles if single else others).add(target.name)
    return handles - others


def _literal_eval(node):
    """The texts of ``eval('...')`` with literal arguments, or None."""
    if isinstance(node, _Index) and not node.brace and isinstance(node.target, _Name) and node.target.name == "eval" \
            and 1 <= len(node.args) <= 2 and all(isinstance(a, _Str) for a in node.args):
        return [a.value for a in node.args]
    return None


def _relocate(value, line):
    """Move a parsed part to one source line."""
    if isinstance(value, list):
        return [_relocate(item, line) for item in value]
    if isinstance(value, tuple):
        return tuple(line if k == 0 and type(item) is int else _relocate(item, line) for k, item in enumerate(value))
    if isinstance(value, _Node):
        for name in value.__dataclass_fields__:
            current = getattr(value, name)
            if name in ("line", "end_line", "else_line", "catch_line"):
                setattr(value, name, line)
            elif isinstance(current, (list, tuple, _Node)):
                setattr(value, name, _relocate(current, line))
    return value


def _parse_text(text, filename, line):
    """Statements of text that runs at ``line``, or None when it is not valid on its own."""
    try:
        statements, functions = _Parser(_Lexer(text, filename).run(), filename).parse_file()
    except (MScriptImportError, RecursionError):
        return None
    return None if functions else _relocate(statements, line)


def _rewrite(statements, change):
    """Replace statements in all nested blocks; ``change`` returns a list of statements or None."""
    result = []
    for statement in statements:
        if isinstance(statement, _If):
            statement.clauses = [(line, condition, _rewrite(body, change)) for line, condition, body in statement.clauses]
            statement.orelse = _rewrite(statement.orelse, change) if statement.orelse is not None else None
        elif isinstance(statement, (_For, _While)):
            statement.body = _rewrite(statement.body, change)
        elif isinstance(statement, _Switch):
            statement.cases = [(line, value, _rewrite(body, change)) for line, value, body in statement.cases]
            if statement.otherwise is not None:
                statement.otherwise = (statement.otherwise[0], _rewrite(statement.otherwise[1], change))
        elif isinstance(statement, _Try):
            statement.body = _rewrite(statement.body, change)
            statement.handler = _rewrite(statement.handler, change)
        replacement = change(statement)
        result.extend([statement] if replacement is None else replacement)
    return result


def _inline_eval(statement, filename):
    """Code in literal ``eval`` texts takes part in the translation like any other code."""
    line = statement.line
    if isinstance(statement, _ExprStmt):
        texts = _literal_eval(statement.expr)
        if texts is None:
            return None
        bodies = [_parse_text(text, filename, line) for text in texts]
        if None in bodies:
            return None
        return bodies[0] if len(bodies) == 1 else [
            _Try(line, statement.col, bodies[0], line, None, bodies[1], line)]
    if isinstance(statement, _Assign):
        texts = _literal_eval(statement.value)
        if texts is not None and len(texts) == 1:
            body = _parse_text(f"__mscript_value = {texts[0].strip().rstrip(';')};".replace("__mscript_value", "x"),
                               filename, line)
            if body is not None and len(body) == 1 and isinstance(body[0], _Assign):
                statement.value = body[0].value
    return None


_PRECEDENCE = {"||": 1, "&&": 2, "|": 3, "&": 4, "==": 5, "~=": 5, "!=": 5, "<": 5, "<=": 5, ">": 5, ">=": 5, "+": 7,
               "-": 7, "*": 8, "/": 8, "\\": 8, ".*": 8, "./": 8, ".\\": 8, "^": 10, ".^": 10}


def _unparse(node, outer=0):
    """Source text of an expression, as ``func2str`` shows it."""
    if isinstance(node, _Num):
        return node.text
    if isinstance(node, _Str):
        quote = '"' if node.double else "'"
        return quote + node.value.replace(quote, quote * 2) + quote
    if isinstance(node, _Name):
        return node.name
    if isinstance(node, _End):
        return "end"
    if isinstance(node, _Colon):
        return ":"
    if isinstance(node, _Binary):
        level = _PRECEDENCE.get(node.op, 1)
        text = _unparse(node.left, level) + node.op + _unparse(node.right, level + 1)
    elif isinstance(node, _Unary):
        level, text = 9, node.op + _unparse(node.operand, 9)
    elif isinstance(node, _Transpose):
        level, text = 10, _unparse(node.operand, 10) + ("'" if node.conjugate else ".'")
    elif isinstance(node, _Range):
        level = 6
        text = ":".join(_unparse(n, 7) for n in (node.start, node.step, node.stop) if n is not None)
    elif isinstance(node, _Index):
        left, right = "{}" if node.brace else "()"
        return _unparse(node.target, 11) + left + ",".join(map(_unparse, node.args)) + right
    elif isinstance(node, _Field):
        return _unparse(node.target, 11) + "." + (node.name if node.dynamic is None else f"({_unparse(node.dynamic)})")
    elif isinstance(node, _Matrix):
        left, right = "{}" if node.cell else "[]"
        return left + ";".join(",".join(map(_unparse, row)) for row in node.rows) + right
    elif isinstance(node, _Anonymous):
        level, text = 0, f"@({','.join(node.params)}){_unparse(node.body)}"
    elif isinstance(node, _Handle):
        return "@" + node.name
    else:
        return "..."
    return f"({text})" if level < outer else text


def _parse(source, filename, known=frozenset()):
    normalized = source.removeprefix("﻿").replace("\r\n", "\n").replace("\r", "\n")
    for number, line in enumerate(normalized.split("\n"), 1):
        if "\x00" in line:
            raise MScriptImportError(filename, number, line.index("\x00") + 1, "Unexpected NUL character")
    from .mscript_arguments_m41 import ArgumentsError, expand

    try:
        normalized = expand(normalized)
    except ArgumentsError as error:
        raise MScriptImportError(filename, error.line, 1, str(error)) from None
    lexer = _Lexer(normalized, filename)
    lexer.variables |= known
    tokens = lexer.run()
    parser = _Parser(tokens, filename)
    try:
        statements, functions = parser.parse_file()
    except RecursionError:
        raise MScriptImportError(filename, parser.token.line, parser.token.col,
                                 "Expression is nested too deeply") from None
    statements = _rewrite(statements, lambda s: _inline_eval(s, filename))
    for function in _all_functions(functions):
        function.body = _rewrite(function.body, lambda s: _inline_eval(s, filename))
    significant = [s for s in statements]
    script = bool(significant) or not functions
    unit = _Unit(filename, statements, functions, script, comments=lexer.comments, known=frozenset(known))
    return unit, lexer.comments, len(normalized.split("\n"))


def _all_functions(functions):
    for function in functions:
        yield function
        yield from _all_functions(function.functions)


# ======================================================================= generator

@dataclass
class _Entry:
    line: int
    depth: int
    text: str
    kind: str  # simple, header, pass


class _Scope:
    def __init__(self, generator, unit, function=None, parent=None):
        self.generator = generator
        self.unit = unit
        self.function = function
        self.parent = parent
        if function is not None:
            names, mutated = _assigned(function.body)
            params = [p for p in function.params if p != "~"]
            self.variables = names | set(params) | set(function.outputs)
            self.mutated = mutated
            self.params = params
            self.persistent = {name for s in _walk_statements(function.body)
                               if isinstance(s, _Declare) and s.keyword == "persistent" for name in s.names}
            self.globals = {name for s in _walk_statements(function.body)
                            if isinstance(s, _Declare) and s.keyword == "global" for name in s.names}
        else:
            names, mutated = _assigned(unit.statements)
            self.variables = names
            self.mutated = mutated
            self.params = []
            self.persistent = set()
            self.globals = set()
        statements = function.body if function is not None else unit.statements
        self.dynamic = parent.dynamic if parent is not None else _is_dynamic(statements)
        self.handles = parent.handles if parent is not None else _handle_variables(statements)
        if function is None:
            self.variables |= unit.known
        if parent is not None:
            self.variables |= parent.variables
        self.switches = 0

    def python(self, name):
        if name in self.persistent:
            return f"__mscript_persistent_{self.function.name}_{name}"
        return _python_name(name)


class _Generator:
    def __init__(self, units, filename, available, comments):
        self.units = units
        self.filename = filename
        self.available = available
        self.comments = comments
        self.entries = []
        self.signatures = {}
        self.notes = []
        self.functions = {}  # Python name -> _Function, for every translated function
        self.short_calls = set()
        self.keeps_source = self.mentioned("func2str")
        self.notes_errors = self.mentioned("lasterr") or self.mentioned("lasterror")
        self.uses_ans = self.mentioned("ans")
        self.string_names = _string_names([s for unit in units for body in (
            unit.statements, *(f.body for f in _all_functions(unit.functions))) for s in body])
        self.symbolic = any(self.mentioned(name) for name in ("syms", "sym", "str2sym", "symfun"))

    def mentioned(self, name):
        return any(_mentions(statement, name) for unit in self.units
                   for body in [unit.statements, *(f.body for f in _all_functions(unit.functions))]
                   for statement in body)

    def error(self, node, message, unit=None):
        filename = (unit or self.current_unit).filename
        raise MScriptImportError(filename, node.line, node.col, message)

    # ------------------------------------------------------------ entries

    def emit(self, line, depth, text, kind="simple"):
        if self.notes and kind == "simple":
            text += f"  # Not supported, left out: {', '.join(self.notes)}"
            self.notes = []
        self.entries.append(_Entry(line, depth, text, kind))

    # ------------------------------------------------------------ functions and names

    def callee(self, scope, name):
        """How a non-variable name is called: (kind, python name)."""
        unit = scope.unit
        if name in unit.names:
            return "local", unit.names[name]
        for other in self.units:
            if other.primary == name:
                return "local", other.names[name]
        if name == "size":
            return "size", "size"
        if name in _METHODS:
            return "method", name
        if name in _LANGUAGE:
            return "language", _LANGUAGE[name]
        if name in _ALIASES and _ALIASES[name] in self.available:
            return "catalog", _ALIASES[name]
        if name in _CONSTANT_CALLS:
            return "catalog", name if name not in ("inf", "nan") else {"inf": "Inf", "nan": "NaN"}[name]
        if name in self.available:
            return "catalog", name
        return None, name

    def local_function(self, python):
        return self.functions.get(python)

    # ------------------------------------------------------------ expressions

    def text(self, node, as_str):
        return repr(node.value) if node.double or as_str else f"char({node.value!r})"

    def expression(self, node, scope, *, as_str=False, ends=None, listed=False):
        """Python source for an expression. ``ends`` holds (target, position, count) for ``end``."""
        method = getattr(self, "expr_" + type(node).__name__.lstrip("_"))
        return method(node, scope, as_str=as_str, ends=ends, listed=listed)

    def expr_Num(self, node, scope, **_):
        return _number(node.text)

    def expr_Str(self, node, scope, as_str=False, **_):
        if not node.double and not as_str and "char" in scope.variables:
            return f"__mscript_char({node.value!r})"
        return self.text(node, as_str)

    def expr_Name(self, node, scope, **_):
        name = node.name
        if name in scope.variables:
            return scope.python(name)
        if name in ("i", "j"):
            return "1j"
        if name in _CONSTANTS and name in ("true", "false"):
            return _CONSTANTS[name]
        kind, python = self.callee(scope, name)
        if kind is None:
            if name in ("nargin", "nargout") and scope.function is not None:
                if name == "nargin":
                    scope.uses_nargin = True
                    return "nargin"
                scope.uses_nargout = True
                return "nargout"
            if scope.dynamic:
                return f"__mscript_variable({name!r})"
            self.error(node, f"Unknown variable {name!r}; define it before using it")
        if kind == "catalog" and scope.dynamic and name not in _CONSTANT_CALLS and _needs_arguments(name):
            return f"__mscript_variable({name!r})"
        return self.call(node, scope, name, [], 1)

    def expr_End(self, node, scope, ends=None, **_):
        if not ends:
            self.error(node, "'end' is only valid inside an index")
        target, position, count = ends
        return f"__mscript_end({target}, {position}, {count})"

    def expr_Colon(self, node, scope, **_):
        return "__mscript_colon"

    def expr_Ignore(self, node, scope, **_):
        self.error(node, "'~' is only valid in an output list")

    def operand(self, node, scope, ends):
        return self.expression(node, scope, ends=ends)

    @staticmethod
    def is_number(node, nonzero=False):
        if isinstance(node, _Unary) and node.op in "+-":
            node = node.operand
        if not isinstance(node, _Num):
            return False
        if nonzero:
            try:
                return complex(_number(node.text)) != 0
            except ValueError:
                return False
        return True

    def expr_Binary(self, node, scope, ends=None, **_):
        op = node.op
        if op in ("&&", "||"):
            return self.condition(node, scope, ends)
        left = self.operand(node.left, scope, ends)
        right = self.operand(node.right, scope, ends)
        if self.symbolic and op in ("+", "-", ".*", "./", "/"):
            return f"__mscript_symbolic({op[-1]!r}, {left}, {right})"
        if op == "+" and _is_string(node, self.string_names) and not (
                isinstance(node.left, _Str) and isinstance(node.right, _Str)):
            return f"__mscript_plus({left}, {right})"
        if op in ("+", "-"):
            return f"({left} {op} {right})"
        if op == ".*":
            return f"({left} * {right})"
        if op == "*":
            if self.is_number(node.left) or self.is_number(node.right):
                return f"({left} * {right})"
            return f"__mscript_mtimes({left}, {right})"
        if op in ("/", "./"):
            if self.is_number(node.right, nonzero=True):
                return f"({left} / {right})"
            return f"__mscript_{'mrdivide' if op == '/' else 'rdivide'}({left}, {right})"
        if op == "\\":
            return f"__mscript_mldivide({left}, {right})"
        if op == ".\\":
            return f"__mscript_ldivide({left}, {right})"
        if op == "^":
            return f"__mscript_mpower({left}, {right})"
        if op == ".^":
            return f"__mscript_power({left}, {right})"
        if op == "==" and self.symbolic:
            return f"__mscript_eq({left}, {right})"
        if op in ("==", "<", "<=", ">", ">="):
            return f"({left} {op} {right})"
        if op in ("~=", "!="):
            return f"({left} != {right})"
        if op == "&":
            return f"__mscript_and({left}, {right})"
        if op == "|":
            return f"__mscript_or({left}, {right})"
        self.error(node, f"Unsupported operator {op!r}")

    def condition(self, node, scope, ends=None):
        """A Python truth value for ``if``, ``while``, ``&&`` and ``||``."""
        if isinstance(node, _Binary) and node.op in ("&&", "||"):
            word = "and" if node.op == "&&" else "or"
            return f"({self.condition(node.left, scope, ends)} {word} {self.condition(node.right, scope, ends)})"
        if isinstance(node, _Unary) and node.op == "~":
            return f"(not {self.condition(node.operand, scope, ends)})"
        return f"__mscript_true({self.expression(node, scope, ends=ends)})"

    def expr_Unary(self, node, scope, ends=None, **_):
        operand = self.operand(node.operand, scope, ends)
        if node.op == "+":
            return operand
        if node.op == "-":
            if isinstance(node.operand, _Num):
                return f"(-{operand})"
            if isinstance(node.operand, _Binary) and node.operand.op in (
                    "==", "~=", "!=", "<", "<=", ">", ">=", "&", "|", "&&", "||") \
                    or isinstance(node.operand, _Unary) and node.operand.op == "~":
                return f"__mscript_uminus({operand})"
            return f"(-{operand})"
        return f"__mscript_not({operand})"

    def expr_Transpose(self, node, scope, ends=None, **_):
        operand = self.operand(node.operand, scope, ends)
        return f"__mscript_transpose({operand})" if node.conjugate else f"__mscript_transpose({operand}, False)"

    def expr_Range(self, node, scope, ends=None, **_):
        start = self.operand(node.start, scope, ends)
        step = "1.0" if node.step is None else self.operand(node.step, scope, ends)
        stop = self.operand(node.stop, scope, ends)
        return f"__mscript_range({start}, {step}, {stop})"

    def expr_Matrix(self, node, scope, ends=None, **_):
        if not node.rows:
            return "__mscript_cell()" if node.cell else "__mscript_matrix()"
        if not node.cell and all(self.is_number(item) for row in node.rows for item in row) \
                and len({len(row) for row in node.rows}) == 1:
            rows = ", ".join("[" + ", ".join(self.expression(item, scope) for item in row) + "]"
                             for row in node.rows)
            return f"__mscript_array([{rows}])"
        rows = ", ".join("[" + ", ".join(self.expression(item, scope, ends=ends, listed=True) for item in row) + "]"
                         for row in node.rows)
        return f"__mscript_{'cell' if node.cell else 'matrix'}({rows})"

    def expr_Anonymous(self, node, scope, **_):
        inner = _Scope(self, scope.unit, None, scope)
        inner.variables = scope.variables | {p for p in node.params if p != "~"}
        inner.mutated = set()
        inner.persistent = scope.persistent
        inner.function = scope.function
        params = []
        for k, param in enumerate(node.params):
            params.append(f"__mscript_unused{k}" if param == "~" else _python_name(param))
        body, passes = self.forwarding_body(node.body, inner)
        if passes:
            variadic = params and params[-1] == "varargin"
            params += ["nargout=1"] if variadic else ["*", "nargout=1"]
        if "varargin" in params:
            body = f"(lambda varargin: {body})(__mscript_varargin(varargin))"
            params[params.index("varargin")] = "*varargin"
        source = f"(lambda {', '.join(params)}: {body})" if params else f"(lambda: {body})"
        if self.keeps_source:
            return f"__mscript_function({source}, {_unparse(node)!r})"
        return source

    def forwarding_body(self, node, scope):
        """The body of an anonymous function, and whether it passes on the number of requested outputs."""
        if isinstance(node, _Index) and not node.brace and isinstance(node.target, _Name):
            name = node.target.name
            if name in scope.variables:
                if any(isinstance(a, (_Colon, _Range, _End)) for a in node.args) or not self.holds_function(name, scope):
                    return self.expression(node, scope), False
                args = self.index_args(node, scope, scope.python(name), None)
                return f"__mscript_call({', '.join([scope.python(name), *args])}, nargout=nargout)", True
            kind, python = self.callee(scope, name)
            declared = _signature_of(name) if kind == "catalog" else None
            function = self.local_function(python) if kind == "local" else None
            if name in _LANGUAGE_NARGOUT and kind == "language" or kind == "catalog" and declared is not None \
                    and "nargout" in declared.parameters and not _is_graphics(name) \
                    or function is not None and _takes_nargout(function):
                return self.call(node.target, scope, name, node.args, _Requested(2)), True
        return self.expression(node, scope), False

    def holds_function(self, name, scope):
        """Whether a variable is assigned a function handle in the surrounding code."""
        return name in scope.handles

    def expr_Handle(self, node, scope, **_):
        if node.name in scope.variables:
            return scope.python(node.name)
        kind, python = self.callee(scope, node.name)
        if kind is None:
            self.error(node, f"Unknown function {node.name!r}")
        if kind == "method":
            return f"(lambda __mscript_object, *__mscript_values: " \
                   f"__mscript_method(__mscript_object, {node.name!r}, *__mscript_values))"
        if kind == "size":
            return "__mscript_size"
        if node.name in ("inf", "nan"):
            return python
        return python

    def index_args(self, node, scope, target, ends_outer):
        count = len(node.args)
        parts = []
        for position, arg in enumerate(node.args):
            parts.append(self.expression(arg, scope, ends=(target, position, count)))
        return parts

    def expr_Index(self, node, scope, ends=None, listed=False, **_):
        target_node = node.target
        if _is_package(target_node, scope, "containers", "Map"):
            sources = self.arguments(node.args, scope, as_str=False, ends=ends)
            return f"__mscript_Map({', '.join(sources)})"
        if isinstance(target_node, _Name) and target_node.name not in scope.variables:
            if scope.dynamic and self.callee(scope, target_node.name)[0] is None \
                    and not (target_node.name in ("nargin", "nargout") and scope.function is not None):
                pass
            elif node.brace:
                self.error(node, f"Unknown variable {target_node.name!r}; define it before using it")
            else:
                return self.call(target_node, scope, target_node.name, node.args, 1, ends=ends)
        package = _package_function(target_node) if not node.brace else None
        if package is not None and _root(target_node).name not in scope.variables:
            return self.call(target_node, scope, package, node.args, 1, ends=ends)
        if isinstance(target_node, _Field) and not node.brace:
            return self.method(node, scope, ends)
        target = self.expression(target_node, scope, ends=ends)
        args = self.index_args(node, scope, target, ends)
        if node.brace:
            if listed and any(isinstance(a, (_Colon, _Range)) for a in node.args):
                return f"*__mscript_braces({', '.join([target, *args])})"
            return f"__mscript_brace({', '.join([target, *args])})"
        return f"__mscript_index({', '.join([target, *args])})"

    def method(self, node, scope, ends, nargout=1):
        """``value.name(arguments)``: a method call, or an index into a field."""
        field_node = node.target
        owner = self.expression(field_node.target, scope, ends=ends)
        name = repr(field_node.name) if field_node.dynamic is None \
            else self.expression(field_node.dynamic, scope, ends=ends)
        target = f"__mscript_field({owner}, {name})"
        args = []
        for position, arg in enumerate(node.args):
            args.append(self.expression(arg, scope, ends=(target, position, len(node.args)),
                                        listed=isinstance(arg, _Index) and arg.brace))
        requested = [f"nargout={nargout}"] if nargout != 1 else []
        return f"__mscript_method({', '.join([owner, name, *args, *requested])})"

    def expr_Field(self, node, scope, ends=None, listed=False, **_):
        if _is_package(node, scope, "containers", "Map"):
            return "__mscript_Map()"
        target = self.expression(node.target, scope, ends=ends)
        name = repr(node.name) if node.dynamic is None else self.expression(node.dynamic, scope, ends=ends)
        if listed:
            return f"*__mscript_fields({target}, {name})"
        return f"__mscript_field({target}, {name})"

    # ------------------------------------------------------------ calls

    def arguments(self, args, scope, *, as_str, ends):
        """Argument sources; comma-separated lists (``c{:}``) expand with a star."""
        return [self.expression(arg, scope, as_str=as_str and isinstance(arg, _Str), ends=ends,
                                listed=isinstance(arg, _Index) and arg.brace)
                for arg in args]

    def call(self, node, scope, name, args, nargout, ends=None):
        kind, python = self.callee(scope, name)
        if kind is None:
            if name in ("nargin", "nargout") and scope.function is not None and not args:
                return self.expr_Name(node, scope)
            if name in ("nargin", "nargout") and len(args) == 1:
                return f"__mscript_count_arguments({name!r}, {self.expression(args[0], scope)})"
            self.error(node, f"Unknown function {name!r}")
        if any(isinstance(a, _Colon) for a in args):
            self.error(node, f"':' is not a valid argument of {name!r}")
        if kind == "local":
            function = self.local_function(python)
            sources = self.arguments(args, scope, as_str=False, ends=ends)
            if function is not None and nargout != 1 and _takes_nargout(function):
                sources.append(f"nargout={nargout}")
            if function is not None and _uses_inputname(function):
                names = [repr(a.name) if isinstance(a, _Name) and a.name in scope.variables else "''"
                         for a in args]
                sources.append(f"__mscript_names=({', '.join(names)}{',' if len(names) == 1 else ''})")
            result = f"{python}({', '.join(sources)})"
            if nargout >= 2 and function is not None and not _takes_nargout(function):
                return f"__mscript_outputs({result}, {nargout})"
            return result
        if kind == "size":
            sources = self.arguments(args, scope, as_str=False, ends=ends)
            if nargout >= 2:
                return f"__mscript_size({', '.join(sources)}, nargout={nargout})"
            return f"__mscript_size({', '.join(sources)})"
        if kind == "method":
            sources = self.arguments(args, scope, as_str=False, ends=ends)
            if not sources:
                self.error(node, f"{name!r} needs an object")
            requested = [f"nargout={nargout}"] if nargout >= 2 else []
            return f"__mscript_method({', '.join([sources[0], repr(name), *sources[1:], *requested])})"
        if kind == "language":
            sources = self.arguments(args, scope, as_str=name in ("set",), ends=ends)
            if name == "inputname":
                if scope.function is None:
                    self.error(node, "'inputname' is only valid in a function")
                sources.insert(0, "__mscript_names")
            elif name == "exist":
                sources.insert(0, "locals()")
            elif name in ("narginchk", "nargoutchk"):
                if scope.function is None:
                    self.error(node, f"'{name}' is only valid in a function")
                if name == "narginchk":
                    scope.uses_nargin = True
                    sources.insert(0, "nargin")
                else:
                    scope.uses_nargout = True
                    sources.insert(0, "nargout")
            elif name in ("eval", "load"):
                sources.insert(0, str(nargout))
            elif name in ("who", "whos"):
                sources.insert(0, "locals()")
            elif name == "mfilename":
                sources.insert(0, "globals().get('__file__', '')")
            elif name == "evalin":
                sources.insert(0, str(nargout))
            elif name in ("display", "celldisp") and len(args) == 1:
                label = args[0].name if isinstance(args[0], _Name) else "ans"
                sources.append(repr(label))
            if name in _LANGUAGE_NARGOUT and nargout != 1:
                sources.append(f"nargout={nargout}")
            result = f"{python}({', '.join(sources)})"
            if nargout >= 2 and name not in _LANGUAGE_NARGOUT and name not in ("eval", "evalin"):
                return f"__mscript_outputs({result}, {nargout})"
            return result
        # A command of the session.
        if name in _CONSTANT_CALLS and not args:
            return _CONSTANTS[name]
        graphics = _is_graphics(name)
        if name == "colormap":
            args = [_Str(a.line, a.col, _COLORMAP_NAMES.get(a.value, a.value), a.double) if isinstance(a, _Str) else a
                    for a in args]
        name = python if name in _ALIASES else name
        if name in _CHAR_ALL or name in TEXT:
            sources = self.arguments(args, scope, as_str=False, ends=ends)
        elif name in _CHAR_FIRST:
            sources = self.arguments(args[:1], scope, as_str=False, ends=ends) \
                + self.arguments(args[1:], scope, as_str=True, ends=ends)
        else:
            sources = self.arguments(args, scope, as_str=True, ends=ends)
        declared = _signature_of(name)
        keywords = []
        if declared is not None:
            # An empty [] for an optional parameter means "use the default".
            positional = [p for p in declared.parameters.values()
                          if p.kind in (Parameter.POSITIONAL_ONLY, Parameter.POSITIONAL_OR_KEYWORD)]
            for k, a in enumerate(args):
                if k and k < len(positional) and positional[k].default is None and isinstance(a, _Matrix) \
                        and not a.cell and not any(a.rows):
                    sources[k] = "None"
            sources, keywords = self.keyword_arguments(args, sources, declared, graphics, name)
        counted = declared is not None and "nargout" in declared.parameters
        if name in TEXT and not graphics:
            return f"__mscript_text({', '.join([python, str(nargout), *sources, *keywords])})"
        if name in ADAPTED and not graphics:
            return f"__mscript_adapt({', '.join([python, str(nargout), *self.arguments(args, scope, as_str=False, ends=ends)])})"
        if nargout >= 2 and not counted and name != "peaks" and declared is not None and any(
                p.startswith("return_") for p in declared.parameters):
            return f"__mscript_request({', '.join([python, str(nargout), *sources, *keywords])})"
        if graphics and nargout == 1 and not counted:
            return f"__mscript_graphics({', '.join([python, *sources, *keywords])})"
        if name == "peaks" and nargout >= 2:
            keywords.append("return_grid=True")
        if graphics and nargout >= 2 and (not counted or name in ("contour", "contourf", "contour3")):
            return f"__mscript_graphics_call({', '.join([python, str(nargout), *sources, *keywords])})"
        if not graphics and nargout == 0 and name in AUTOPLOTS:
            return f"__mscript_autoplot({', '.join([repr(name), python, *sources, *keywords])})"
        if declared is not None and "nargout" in declared.parameters:
            if nargout >= 2 or declared.parameters["nargout"].default not in (1, None, Parameter.empty):
                keywords.append(f"nargout={nargout if nargout or graphics else 1}")
            result = f"{python}({', '.join(sources + keywords)})"
        else:
            result = f"{python}({', '.join(sources + keywords)})"
            if nargout >= 2:
                result = f"__mscript_outputs({result}, {nargout})"
        if name in _ROW_RESULTS and nargout == 1:
            result = f"__mscript_row({result})"
        return result

    def keyword_arguments(self, args, sources, declared, graphics, declared_name=""):
        """Turn trailing ``'Name', value`` pairs into keyword arguments when the command takes them."""
        parameters = declared.parameters
        keyword_only = {n.lower(): n for n, p in parameters.items() if p.kind == Parameter.KEYWORD_ONLY}
        variadic = any(p.kind == Parameter.VAR_KEYWORD for p in parameters.values())
        required = sum(1 for p in parameters.values()
                       if p.kind in (Parameter.POSITIONAL_ONLY, Parameter.POSITIONAL_OR_KEYWORD)
                       and p.default is Parameter.empty)
        keywords = []
        count = len(args)
        while count - 2 >= required:
            key = args[count - 2]
            if not isinstance(key, _Str) or not key.value.isidentifier():
                break
            lowered = key.value.lower()
            prefixed = [n for n in keyword_only if len(lowered) >= 3 and n.startswith(lowered)]
            if lowered in keyword_only:
                python = keyword_only[lowered]
            elif len(prefixed) == 1 and not graphics:
                python = keyword_only[prefixed[0]]
            elif variadic and graphics and lowered in _PROPERTY_NAMES:
                python = _PROPERTY_NAMES[lowered]
            elif graphics and key.value[:1].isupper() and len(key.value) > 1 and (
                    lowered in _PROPERTY_NAMES or variadic and declared_name != "legend"):
                # A property this command does not support: leave it out and say so in a comment.
                self.notes.append(key.value)
                count -= 2
                continue
            else:
                break
            value = sources[count - 1]
            default = parameters[python].default if python in parameters else None
            if graphics and lowered == "parent":
                value = sources[count - 1]
            elif isinstance(default, bool) and value in ("0.0", "1.0"):
                value = str(value == "1.0")
            keywords.insert(0, f"{python}={value}")
            count -= 2
        return sources[:count], keywords

    # ------------------------------------------------------------ assignment

    def path(self, node, scope):
        """(root name, steps) of an assignment target; steps are Python sources."""
        steps = []
        while isinstance(node, (_Index, _Field)):
            steps.append(node)
            node = node.target
        steps.reverse()
        return node, steps

    def assignment(self, target, value, scope, *, defined):
        """Python statement that assigns ``value`` (Python source) to a target node."""
        root, steps = self.path(target, scope)
        if not isinstance(root, _Name):
            self.error(target, "The left side of an assignment must be a variable")
        name = scope.python(root.name)
        if not steps:
            return f"{name} = {value}"
        current = name if root.name in defined else f"locals().get({name!r})"
        sources = []
        partial = current
        for step in steps:
            if isinstance(step, _Field):
                source = repr(step.name) if step.dynamic is None else self.expression(step.dynamic, scope)
                sources.append(source)
                partial = f"__mscript_field({partial}, {source})"
            else:
                args = []
                for position, arg in enumerate(step.args):
                    args.append(self.expression(arg, scope, ends=(partial, position, len(step.args))))
                if step.brace:
                    sources.append("[" + ", ".join(args) + "]")
                    partial = f"__mscript_brace({', '.join([partial, *args])})"
                else:
                    sources.append("(" + ", ".join(args) + ("," if len(args) == 1 else "") + ")")
                    partial = f"__mscript_index({', '.join([partial, *args])})"
        last = steps[-1]
        if isinstance(last, _Index) and not last.brace and isinstance(value, _EmptyDelete):
            if len(steps) == 1:
                args = sources[0][1:-1].rstrip(",")
                return f"{name} = __mscript_delete({current}, {args})"
            self.error(target, "Deleting elements of a nested value is outside the supported .m subset")
        if isinstance(value, _EmptyDelete):
            value = "__mscript_matrix()"
        return f"{name} = __mscript_set({current}, {value}, {', '.join(sources)})"

    # ------------------------------------------------------------ statements

    def block(self, statements, scope, depth, defined, end_line):
        """Emit a block body; add ``pass`` when it has no statement."""
        start = len(self.entries)
        for statement in statements:
            self.statement(statement, scope, depth, defined)
        if not any(entry.kind != "comment" for entry in self.entries[start:]):
            self.emit(end_line, depth, "pass", "pass")

    def statement(self, node, scope, depth, defined):
        method = getattr(self, "stmt_" + type(node).__name__.lstrip("_"))
        method(node, scope, depth, defined)

    def stmt_ExprStmt(self, node, scope, depth, defined):
        expression = node.expr
        if isinstance(expression, _Name) and expression.name in scope.variables:
            if node.display:
                self.emit(node.line, depth, f"__mscript_show({expression.name!r}, {scope.python(expression.name)})")
            return
        called = None
        if isinstance(expression, _Name) and expression.name not in scope.variables \
                and expression.name not in _CONSTANTS:
            called = expression.name
            source = self.call(expression, scope, called, [], 0)
        elif isinstance(expression, _Index) and isinstance(expression.target, _Name) \
                and expression.target.name not in scope.variables and not expression.brace:
            called = expression.target.name
            source = self.call(expression.target, scope, called, expression.args, 0)
        if called is not None:
            words = _symbol_words(node)
            if words:
                self.symbols(node, words, scope, depth, defined)
                return
            if called in ("clear", "clearvars") and all(
                    isinstance(a, _Str) for a in getattr(expression, "args", ())):
                self.clear(node, [a.value for a in getattr(expression, "args", ())], scope, depth)
                return
            kind, python = self.callee(scope, called)
            function = self.local_function(python) if kind == "local" else None
            valued = kind == "local" and function is not None and bool(function.outputs) or (
                kind in ("catalog", "size") or kind == "language" and called in _LANGUAGE_ECHO) \
                and called not in _NO_ECHO and not _is_graphics(called) and called not in AUTOPLOTS
            if valued and self.uses_ans and scope.function is None:
                scope.variables.add("ans")
                defined.add("ans")
                source = f"ans = {source}" + ("; __mscript_show('ans', ans)" if node.display else "")
            elif valued and node.display:
                source = f"__mscript_echo({source})"
            self.emit(node.line, depth, source)
            return
        source = self.expression(expression, scope)
        if node.display:
            self.emit(node.line, depth, f"ans = {source}; __mscript_show('ans', ans)")
            scope.variables.add("ans")
            defined.add("ans")
        else:
            self.emit(node.line, depth, f"ans = {source}")
            scope.variables.add("ans")
            defined.add("ans")

    def symbols(self, node, words, scope, depth, defined):
        """``syms x y f(t) real``: one assignment per new variable."""
        assumptions = [repr(word) for word in words if word in _ASSUMPTIONS]
        created, parts = set(), []
        for word in words:
            if word in _ASSUMPTIONS:
                continue
            names = re.findall(r"[A-Za-z]\w*", word)
            if not names:
                self.error(node, f"'syms' needs variable names, not {word!r}")
            plain = names[1:] if "(" in word else names
            for name in plain:
                if name not in created:
                    parts.append(f"{scope.python(name)} = __mscript_symbol({', '.join([repr(name), *assumptions])})")
                    created.add(name)
            if "(" in word:
                parts.append(f"{scope.python(names[0])} = __mscript_symfun({', '.join(map(repr, names))})")
                created.add(names[0])
        defined.update(created)
        self.emit(node.line, depth, "; ".join(parts))

    def clear(self, node, words, scope, depth):
        words = [w for w in words if w not in ("all", "variables", "-all", "global", "-global", "-v", "-vars")] \
            if words else words
        kept = words[words.index("-except") + 1:] if "-except" in words else []
        names = words[:words.index("-except")] if "-except" in words else words
        if node_words_only(names):
            return
        if scope.function is not None:
            if names:
                self.emit(node.line, depth, f"__mscript_clear_local({', '.join(map(repr, names))})")
            return
        sources = ["globals()", *map(repr, names)]
        if kept:
            sources.append(f"keep=({', '.join(map(repr, kept))},)")
        self.emit(node.line, depth, f"__mscript_clear({', '.join(sources)})")

    def needs_copy(self, target, value, scope):
        root = _root(target)
        if not isinstance(root, _Name) or root is not target:
            return False
        fresh = (_Num, _Str, _Matrix, _Binary, _Unary, _Range, _Anonymous, _Handle)
        if isinstance(value, _Name):
            return value.name in scope.variables and (
                value.name in scope.mutated or root.name in scope.mutated)
        if isinstance(value, fresh):
            return False
        if isinstance(value, _Transpose):
            return False
        return root.name in scope.mutated

    def spread(self, node, scope, depth, defined):
        """``[s.a] = f(...)`` and ``[c{1:3}] = f(...)``: as many outputs as elements on the left."""
        target, value = node.targets[0], node.value
        root, steps = self.path(target, scope)
        if not isinstance(root, _Name) or len(steps) > 2 or any(
                isinstance(s, _Field) and s.dynamic is not None for s in steps):
            return False
        if isinstance(value, _Index) and value.brace or isinstance(value, _Field):
            source = f"lambda __mscript_count: [{self.expression(value, scope, listed=True)}]"
        elif isinstance(value, _Index) and isinstance(value.target, _Name) \
                and value.target.name not in scope.variables:
            handle = self.expression(_Handle(value.line, value.col, value.target.name), scope)
            args = self.arguments(value.args, scope, as_str=False, ends=None)
            source = f"lambda __mscript_count: __mscript_call({', '.join([handle, *args])}, nargout=__mscript_count)"
        else:
            return False
        name = scope.python(root.name)
        current = name if root.name in defined else f"locals().get({name!r})"
        path = []
        for step in steps:
            if isinstance(step, _Field):
                path.append(repr(step.name))
            else:
                args = ", ".join(self.expression(arg, scope, ends=(current, k, len(step.args)))
                                 for k, arg in enumerate(step.args))
                path.append(f"[{args}]" if step.brace else f"({args},)")
        defined.add(root.name)
        result = f"{name} = __mscript_spread({current}, {source}, {', '.join(path)})"
        if node.display:
            result += f"; __mscript_show({root.name!r}, {name})"
        self.emit(node.line, depth, result)
        return True

    def stmt_Assign(self, node, scope, depth, defined):
        if getattr(node, "spread", False) and self.spread(node, scope, depth, defined):
            return
        if len(node.targets) == 1:
            target = node.targets[0]
            if isinstance(node.value, _Matrix) and not node.value.rows and not node.value.cell \
                    and isinstance(target, _Index) and not target.brace:
                value = _EmptyDelete()
            else:
                value = self.expression(node.value, scope)
                if self.needs_copy(target, node.value, scope):
                    value = f"__mscript_copy({value})"
            source = self.assignment(target, value, scope, defined=defined)
            root = _root(target)
            defined.add(root.name)
            if node.display:
                source += f"; __mscript_show({root.name!r}, {scope.python(root.name)})"
            self.emit(node.line, depth, source)
            return
        count = len(node.targets)
        value_node = node.value
        if isinstance(value_node, _Index) and isinstance(value_node.target, _Name) \
                and value_node.target.name not in scope.variables and not value_node.brace:
            value = self.call(value_node.target, scope, value_node.target.name, value_node.args, count)
        elif isinstance(value_node, _Name) and value_node.name not in scope.variables:
            value = self.call(value_node, scope, value_node.name, [], count)
        elif isinstance(value_node, _Index) and not value_node.brace and _package_function(value_node.target) \
                and _root(value_node).name not in scope.variables:
            value = self.call(value_node.target, scope, _package_function(value_node.target), value_node.args, count)
        elif isinstance(value_node, _Index) and not value_node.brace and isinstance(value_node.target, _Field):
            value = self.method(value_node, scope, None, count)
        elif isinstance(value_node, _Index) and not value_node.brace:
            target = self.expression(value_node.target, scope)
            args = self.index_args(value_node, scope, target, None)
            value = f"__mscript_call({', '.join([target, *args])}, nargout={count})"
        elif isinstance(value_node, _Index) and value_node.brace:
            target = self.expression(value_node.target, scope)
            args = self.index_args(value_node, scope, target, None)
            value = f"__mscript_outputs(__mscript_braces({', '.join([target, *args])}), {count})"
        elif isinstance(value_node, _Field):
            value = f"__mscript_outputs([{self.expression(value_node, scope, listed=True)}], {count})"
        else:
            self.error(node.value, "A multiple assignment needs a function call on the right side")
        simple = all(isinstance(t, (_Name, _Ignore)) for t in node.targets)
        names = [t.name if isinstance(t, _Name) else None for t in node.targets]
        if simple:
            pythons = [scope.python(n) if n is not None else "_" for n in names]
            if len(set(p for p in pythons if p != "_")) == len([p for p in pythons if p != "_"]):
                pythons = [p if p != "_" else f"__mscript_ignored{k}" for k, p in enumerate(pythons)]
                parts = [f"{', '.join(pythons)} = {value}"]
                for target in node.targets:
                    if isinstance(target, _Name) and target.name in scope.mutated:
                        python = scope.python(target.name)
                        parts.append(f"{python} = __mscript_copy({python})")
                for name in names:
                    if name is not None:
                        defined.add(name)
                if node.display:
                    parts += [f"__mscript_show({n!r}, {scope.python(n)})" for n in names if n is not None]
                self.emit(node.line, depth, "; ".join(parts))
                return
        parts = [f"__mscript_values = {value}"]
        for k, target in enumerate(node.targets):
            if isinstance(target, _Ignore):
                continue
            parts.append(self.assignment(target, f"__mscript_values[{k}]", scope, defined=defined))
            defined.add(_root(target).name)
        if node.display:
            parts += [f"__mscript_show({_root(t).name!r}, {scope.python(_root(t).name)})"
                      for t in node.targets if not isinstance(t, _Ignore)]
        self.emit(node.line, depth, "; ".join(parts))

    def stmt_Command(self, node, scope, depth, defined):
        name, words = node.name, list(node.words)
        if name in ("clear", "clearvars"):
            self.clear(node, words, scope, depth)
            return
        if name == "syms":
            self.symbols(node, words, scope, depth, defined)
            return
        if name == "colormap":
            words = [_COLORMAP_NAMES.get(word, word) for word in words]
        kind, python = self.callee(scope, name)
        if kind is None:
            self.error(node, f"Unknown function {name!r}")
        if kind == "local":
            sources = [f"char({word!r})" for word in words]
        else:
            sources = [repr(word) for word in words]
        if name in ("load", "eval"):
            sources.insert(0, "0")
        elif name in ("who", "whos"):
            sources.insert(0, "locals()")
        self.emit(node.line, depth, f"{python}({', '.join(sources)})")

    def stmt_If(self, node, scope, depth, defined):
        for k, (line, condition, body) in enumerate(node.clauses):
            word = "if" if k == 0 else "elif"
            self.emit(line, depth, f"{word} {self.condition(condition, scope)}:", "header")
            next_line = node.clauses[k + 1][0] if k + 1 < len(node.clauses) else (
                node.else_line if node.orelse is not None else node.end_line)
            self.block(body, scope, depth + 1, set(defined), next_line)
        if node.orelse is not None:
            self.emit(node.else_line, depth, "else:", "header")
            self.block(node.orelse, scope, depth + 1, set(defined), node.end_line)

    def stmt_For(self, node, scope, depth, defined):
        iterable = node.iterable
        if isinstance(iterable, _Range):
            start = self.expression(iterable.start, scope)
            step = "1.0" if iterable.step is None else self.expression(iterable.step, scope)
            stop = self.expression(iterable.stop, scope)
            values = f"__mscript_for_range({start}, {step}, {stop})"
        else:
            values = f"__mscript_for_columns({self.expression(iterable, scope)})"
        variable = node.variable
        if isinstance(variable, _Name):
            self.emit(node.line, depth, f"for {scope.python(variable.name)} in {values}:", "header")
            inner = set(defined) | {variable.name}
        else:
            self.emit(node.line, depth, f"for __mscript_item in {values}:", "header")
            inner = set(defined)
            self.emit(node.line, depth + 1, self.assignment(variable, "__mscript_item", scope, defined=inner))
        self.block(node.body, scope, depth + 1, inner, node.end_line)

    def stmt_While(self, node, scope, depth, defined):
        self.emit(node.line, depth, f"while {self.condition(node.condition, scope)}:", "header")
        self.block(node.body, scope, depth + 1, set(defined), node.end_line)

    def stmt_Switch(self, node, scope, depth, defined):
        scope.switches += 1
        subject = f"__mscript_switch{scope.switches}"
        self.emit(node.line, depth, f"{subject} = {self.expression(node.subject, scope)}")
        for k, (line, value, body) in enumerate(node.cases):
            word = "if" if k == 0 else "elif"
            self.emit(line, depth, f"{word} __mscript_case({subject}, {self.expression(value, scope)}):", "header")
            following = node.cases[k + 1][0] if k + 1 < len(node.cases) else (
                node.otherwise[0] if node.otherwise else node.end_line)
            self.block(body, scope, depth + 1, set(defined), following)
        if node.otherwise is not None:
            line, body = node.otherwise
            if node.cases:
                self.emit(line, depth, "else:", "header")
                self.block(body, scope, depth + 1, set(defined), node.end_line)
            else:
                self.emit(line, depth, "if True:", "header")
                self.block(body, scope, depth + 1, set(defined), node.end_line)

    def stmt_Try(self, node, scope, depth, defined):
        self.emit(node.line, depth, "try:", "header")
        self.block(node.body, scope, depth + 1, set(defined), node.catch_line or node.end_line)
        if node.identifier:
            name = scope.python(node.identifier)
            self.emit(node.catch_line, depth, f"except Exception as {name}:", "header")
        else:
            self.emit(node.catch_line or node.end_line, depth, "except Exception:", "header")
        inner = set(defined) | ({node.identifier} if node.identifier else set())
        if self.notes_errors:
            self.emit(node.catch_line or node.end_line, depth + 1, "__mscript_caught()")
        self.block(node.handler, scope, depth + 1, inner, node.end_line)

    def stmt_Simple(self, node, scope, depth, defined):
        if node.keyword != "return":
            self.emit(node.line, depth, node.keyword)
            return
        if scope.function is None:
            self.emit(node.line, depth, "__mscript_quit()")
            return
        self.emit(node.line, depth, self.return_statement(scope))

    def stmt_Declare(self, node, scope, depth, defined):
        if node.keyword == "global":
            names = [scope.python(n) for n in node.names]
            if scope.function is None:
                self.emit(node.line, depth, "; ".join(
                    f"{n} = __mscript_stored(globals(), {n!r})" for n in names))
                defined.update(node.names)
                return
            parts = ["global " + ", ".join(names)]
            parts += [f"{n} = __mscript_stored(globals(), {n!r})" for n in names]
            self.emit(node.line, depth, "; ".join(parts))
            defined.update(node.names)
            return
        if scope.function is None:
            self.error(node, "'persistent' is only valid in a function")
        names = [scope.python(n) for n in node.names]
        parts = ["global " + ", ".join(names)]
        parts += [f"{n} = __mscript_stored(globals(), {n!r})" for n in names]
        self.emit(node.line, depth, "; ".join(parts))
        defined.update(node.names)

    def stmt_Function(self, node, scope, depth, defined):
        # Nested functions are generated with the other functions of the file.
        return

    # ------------------------------------------------------------ functions

    def return_statement(self, scope):
        function = scope.function
        outputs = function.outputs
        if not outputs:
            return "return"
        if len(outputs) == 1 and outputs[0] != "varargout" and not _takes_nargout(function):
            name = outputs[0]
            return f"return {scope.python(name)}" if name in scope.definitely_assigned_outputs \
                else f"return locals().get({scope.python(name)!r})"
        names = ", ".join(repr(scope.python(o)) if o != "varargout" else "'varargout'" for o in outputs)
        return f"return __mscript_return(nargout, locals(), {names})"

    def function(self, node, unit, python, depth=0):
        scope = _Scope(self, unit, node)
        scope.uses_nargin = any(_mentions(s, "nargin") or _mentions(s, "narginchk") for s in node.body)
        scope.uses_nargout = any(_mentions(s, "nargout") for s in node.body)
        defaults = scope.uses_nargin or any(_mentions(s, "exist") for s in node.body) or python in self.short_calls
        params = []
        for k, param in enumerate(node.params):
            if param == "varargin" and k == len(node.params) - 1:
                params.append("*varargin")
                continue
            name = f"__mscript_unused{k}" if param == "~" else scope.python(param)
            params.append(f"{name}=None" if defaults else name)
        keywords = []
        if _takes_nargout(node):
            keywords.append("nargout=1")
        if _uses_inputname(node):
            keywords.append("__mscript_names=()")
        if keywords:
            if "*varargin" not in params:
                params.append("*")
            params.extend(keywords)
        self.emit(node.line, depth, f"def {python}({', '.join(params)}):", "header")
        prologue = []
        if "varargin" in node.params:
            prologue.append("varargin = __mscript_varargin(varargin)")
        if scope.uses_nargin:
            named = [scope.python(p) for p in node.params if p not in ("~", "varargin")]
            extra = " + len(varargin)" if "varargin" in node.params else ""
            prologue.append(f"nargin = __mscript_nargin({', '.join(named)}){extra}")
        for param in node.params:
            if param in scope.mutated and param != "varargin":
                prologue.append(f"{scope.python(param)} = __mscript_copy({scope.python(param)})")
        top_level, _ = _assigned_top(node.body)
        scope.definitely_assigned_outputs = top_level
        defined = {p for p in node.params if p != "~"}
        body_start = len(self.entries)
        if prologue:
            self.emit(node.line + 1, depth + 1, "; ".join(prologue))
        for statement in node.body:
            self.statement(statement, scope, depth + 1, defined)
        if node.outputs:
            self.emit(node.end_line, depth + 1, self.return_statement(scope))
        elif not any(entry.kind != "comment" for entry in self.entries[body_start:]):
            self.emit(node.end_line, depth + 1, "pass", "pass")
        return scope

    # ------------------------------------------------------------ layout

    def layout(self, entries, comments, first_line=1, total_lines=None):
        """Place entries on output lines, keeping source lines where possible."""
        lines = {}  # output line -> (depth, [texts], kind)
        placed_from = {}  # source line -> output line
        current = first_line - 1
        pending = sorted(comments.items())
        comment_index = 0

        def flush(until, depth):
            nonlocal current, comment_index
            while comment_index < len(pending) and pending[comment_index][0] <= until:
                line, (text, standalone) = pending[comment_index]
                comment_index += 1
                if line in placed_from and not standalone:
                    out = placed_from[line]
                    entry = lines[out]
                    entry[1].append(f"  #{text}")
                    continue
                target = max(line, current + 1)
                lines[target] = [depth, [f"#{text}"], "comment"]
                current = target

        for entry in entries:
            flush(entry.line - 1, entry.depth)
            previous = lines.get(current)
            joinable = (entry.kind == "simple" and previous is not None and previous[2] == "simple"
                        and previous[0] == entry.depth and entry.line <= current
                        and not any(part.startswith("  #") for part in previous[1]))
            if joinable:
                previous[1].append("; " + entry.text)
                placed_from.setdefault(entry.line, current)
            else:
                target = max(entry.line, current + 1)
                lines[target] = [entry.depth, [entry.text], entry.kind]
                placed_from.setdefault(entry.line, target)
                current = target
            flush(entry.line, entry.depth)
        last_depth = lines[current][0] if current in lines else 0
        flush(float("inf"), last_depth)
        if total_lines is not None:
            current = max(current, total_lines)
        output = []
        for number in range(first_line, current + 1):
            item = lines.get(number)
            if item is None:
                output.append("")
            else:
                depth, parts, _ = item
                output.append("    " * depth + "".join(parts))
        return output


class _EmptyDelete:
    """The ``[]`` of a deletion such as ``x(2) = []``."""


def _is_package(node, scope, package, name):
    return isinstance(node, _Field) and node.name == name and isinstance(node.target, _Name) \
        and node.target.name == package and package not in scope.variables


def _dotted(node):
    parts = []
    while isinstance(node, _Field) and node.name is not None:
        parts.append(node.name)
        node = node.target
    if isinstance(node, _Name):
        parts.append(node.name)
    return ".".join(reversed(parts))


def _takes_nargout(function):
    return len(function.outputs) > 1 or "varargout" in function.outputs or any(
        _mentions(s, "nargout") or _mentions(s, "nargoutchk") for s in function.body)


def _uses_inputname(function):
    return any(_mentions(s, "inputname") for s in function.body)


def _mentions(statement, name):
    for item in _walk_statements([statement]):
        if isinstance(item, _Command) and item.name == name:
            return True
        for expression in _expressions(item):
            if _mentions_expression(expression, name):
                return True
    return False


def _mentions_expression(node, name):
    if isinstance(node, _Name) and node.name == name:
        return True
    return any(_mentions_expression(child, name) for child in _children(node))


def _assigned_top(statements):
    names = set()
    for statement in statements:
        if isinstance(statement, _Assign):
            for target in statement.targets:
                root = _root(target)
                if isinstance(root, _Name):
                    names.add(root.name)
    return names, None


# ======================================================================= translation

_SUPPORTED_FUNCTIONS = frozenset(_LANGUAGE) | _METHODS | _CONSTANT_CALLS | {"size"}
# Session commands that exist only as methods of a running session (see Session.commands).
_SESSION_COMMANDS = frozenset("""
    clear cd pwd addpath rmpath path genpath which save load savemat loadmat help syms who whos
""".split())


def _plural(count, word):
    return f"{count} {word}" + ("" if count == 1 else "s")


def _line_list(lines):
    shown = ", ".join(map(str, lines[:8])) + (", …" if len(lines) > 8 else "")
    return ("line " if len(lines) == 1 else "lines ") + shown


def _entries(entries, limit=15):
    shown = [f"  • {entry['name']} ({_line_list(entry['lines'])})" for entry in entries[:limit]]
    if len(entries) > limit:
        shown.append(f"  • … and {len(entries) - limit} more")
    return shown


def _function_report(functions):
    missing = [entry for entry in functions if not entry["available"]]
    untranslated = [entry for entry in functions if entry["available"]]
    parts = []
    if missing:
        parts.append(f"The script uses {_plural(len(missing), 'function')} that PyCalcura Studio does not provide "
                     "and that the script does not define:")
        parts += _entries(missing)
    if untranslated:
        parts.append(f"{_plural(len(untranslated), 'function').capitalize()} "
                     f"{'exists' if len(untranslated) == 1 else 'exist'} in PyCalcura Studio "
                     "but cannot be translated from .m code yet:")
        parts += _entries(untranslated)
    advice = []
    if missing:
        advice.append("Replace the missing functions with available commands (search them in Help), "
                      "or, if they are your own functions from other files, place their .m files next to "
                      "the script or provide them as Python functions.")
    if untranslated:
        advice.append("Remove the untranslatable calls before importing and add them to the generated "
                      "Python afterwards, where every PyCalcura Studio command can be called directly.")
    return "\n".join(parts + [" ".join(advice)])


def _default_available():
    from . import catalog, data_import
    from .model_api import ModelRegistry
    from .plots import PlotStore
    from .studio_api import StudioRegistry

    return frozenset(catalog.numeric_functions()) | PlotStore().commands().keys() \
        | data_import.commands().keys() | ModelRegistry().commands().keys() \
        | StudioRegistry().commands().keys() | _SESSION_COMMANDS


def _unit_uses(unit):
    """(name, line, column, called) of every name used like a function in a unit."""
    found = []
    if unit.statements:
        variables, _ = _assigned(unit.statements)
        _uses(unit.statements, variables | unit.known, found)
        if _is_dynamic(unit.statements):
            found = [(n, line, column, called is True) for n, line, column, called in found]
    for function in _all_functions(unit.functions):
        names, _ = _assigned(function.body)
        variables = names | {p for p in function.params} | set(function.outputs) | {"nargin", "nargout"}
        inner = []
        _uses(function.body, variables, inner)
        if _is_dynamic(function.body):
            inner = [(n, line, column, called is True) for n, line, column, called in inner]
        found += inner
    return found


def file_resolver(path):
    """A resolver for .m files in the folder of ``path`` (used to import a script's own functions)."""
    from pathlib import Path

    folder = Path(path).resolve().parent

    def resolve(name):
        if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]*", name):
            return None
        candidate = folder / f"{name}.m"
        if candidate.is_file():
            return str(candidate), candidate.read_text(encoding="utf-8-sig")
        return None

    return resolve


def _inline_scripts(unit, resolve, available, seen):
    """Insert script files that a statement names, such as ``settings;`` or ``run('settings.m')``."""
    def change(statement, variables):
        name = None
        if isinstance(statement, _ExprStmt) and isinstance(statement.expr, _Name):
            name = statement.expr.name
        elif isinstance(statement, _Command) and statement.name == "run" and len(statement.words) == 1:
            name = statement.words[0]
        elif isinstance(statement, _ExprStmt) and isinstance(statement.expr, _Index) \
                and isinstance(statement.expr.target, _Name) and statement.expr.target.name == "run" \
                and len(statement.expr.args) == 1 and isinstance(statement.expr.args[0], _Str):
            name = statement.expr.args[0].value
        if name is None or name in variables or name in unit.names:
            return None
        name = name.removesuffix(".m")
        found = resolve(name)
        if found is None:
            return None
        if name in seen:
            raise MScriptImportError(unit.filename, statement.line, statement.col, f"Script {name!r} runs itself")
        other, _, _ = _parse(found[1], found[0])
        if not other.statements or other.functions:
            return None
        _inline_scripts(other, resolve, available, seen | {name})
        return _relocate(other.statements, statement.line)

    variables, _ = _assigned(unit.statements)
    unit.statements = _rewrite(unit.statements, lambda s: change(s, variables | unit.known))
    for function in _all_functions(unit.functions):
        names, _ = _assigned(function.body)
        names |= set(function.params) | set(function.outputs)
        function.body = _rewrite(function.body, lambda s: change(s, names))


def translate(source: str, filename: str = "<m-script>", available=None, resolve=None, known=()) -> str:
    """Convert an .m script or function file to Python for a PyCalcura Studio session.

    ``available`` is the collection of command names of the target session; by default the commands
    of a new session. ``resolve(name)`` may return ``(filename, source)`` of an .m function file that
    the script calls (for example a file in the same folder); such files are translated too. Before
    any code is generated, every function call is checked, and all missing functions are listed in
    one diagnostic. ``known`` names variables that exist before the script runs.
    """
    if not isinstance(source, str):
        raise TypeError(".m source must be text")
    if available is None:
        available = _default_available()
    available = frozenset(available)
    unit, comments, total = _parse(source, filename, frozenset(known))
    _name_unit(unit, None)
    if resolve is not None:
        _inline_scripts(unit, resolve, available, frozenset())
    units = [unit]
    taken = {python for python in unit.names.values()}

    # Collect the functions of other files that the script calls, with their own calls.
    queue = [unit]
    missing = {}
    resolved = {}
    while queue:
        current = queue.pop(0)
        for name, line, column, called in _unit_uses(current):
            if name in current.names or name in resolved:
                continue
            if any(other.primary == name for other in units):
                continue
            if resolve is not None and (name not in _SUPPORTED_FUNCTIONS or name == "size"):
                found = resolve(name) if name not in ("i", "j") else None
                if found is not None:
                    other_name, other_source = found
                    other, other_comments, _ = _parse(other_source, other_name)
                    if other.functions and not other.statements:
                        _name_unit(other, name, taken)
                        units.append(other)
                        resolved[name] = other
                        queue.append(other)
                        continue
            if name in _SUPPORTED_FUNCTIONS or _ALIASES.get(name) in available or name in available and name not in _UNTRANSLATABLE:
                continue
            if name in ("i", "j", "nargin", "nargout") :
                continue
            if not called and name not in available:
                continue  # left to the "Unknown variable" diagnostic
            entry = missing.setdefault(name, {"name": name, "available": name in available, "lines": [],
                                              "first": (current.filename, line, column)})
            if current is unit and line not in entry["lines"]:
                entry["lines"].append(line)
    if missing:
        functions = []
        for entry in missing.values():
            if not entry["lines"]:
                entry["lines"] = [entry["first"][1]]
            functions.append({"name": entry["name"], "available": entry["available"], "lines": entry["lines"]})
        first = min(missing.values(), key=lambda e: (e["first"][0] != filename, e["first"][1], e["first"][2]))
        raise MScriptFunctionError(first["first"][0], first["first"][1], first["first"][2], functions)

    generator = _Generator(units, filename, available, comments)
    for each in units:
        for function in _all_functions(each.functions):
            generator.functions[each.names[function.name]] = function
    _short_calls(generator, units)

    output = []
    hoisted = []
    for other in units:
        functions = list(_all_functions(other.functions))
        if not functions:
            continue
        hoisted.append((other, functions))
    if unit.statements and any(functions for _, functions in hoisted):
        # Python defines functions when it runs their definitions: place them before the script.
        for other, functions in hoisted:
            generator.current_unit = other
            for function in functions:
                generator.entries = []
                generator.function(function, other, other.names[function.name])
                function_lines = generator.layout(generator.entries, _function_comments(other, function),
                                                  function.line, None)
                text = [line for line in function_lines]
                while text and not text[0].strip():
                    text.pop(0)
                origin = "" if other is unit else f" from {_basename(other.filename)}"
                output.append(f"# Function {function.name}{origin} (line {function.line})")
                output.extend(text)
                output.append("")
        generator.current_unit = unit
        generator.entries = []
        scope = _Scope(generator, unit)
        defined = set()
        for statement in unit.statements:
            generator.statement(statement, scope, 0, defined)
        script_comments = {line: value for line, value in comments.items()
                           if not any(f.line <= line <= f.end_line for f in _all_functions(unit.functions))}
        output.append("# Script")
        offset = len(output)
        body = generator.layout(_shift(generator.entries, offset), _shift_comments(script_comments, offset),
                               offset + 1, None)
        output.extend(body)
        python = "\n".join(output).rstrip("\n") + "\n"
    else:
        generator.current_unit = unit
        generator.entries = []
        scope = _Scope(generator, unit)
        defined = set()
        for statement in unit.statements:
            generator.statement(statement, scope, 0, defined)
        for function in _all_functions(unit.functions):
            generator.function(function, unit, unit.names[function.name])
        lines = generator.layout(generator.entries, comments, 1, total)
        for other, functions in hoisted:
            if other is unit:
                continue
            generator.current_unit = other
            for function in functions:
                generator.entries = []
                generator.function(function, other, other.names[function.name])
                function_lines = generator.layout(generator.entries, _function_comments(other, function),
                                                  function.line, None)
                while function_lines and not function_lines[0].strip():
                    function_lines.pop(0)
                lines += ["", f"# Function {function.name} from {_basename(other.filename)} (line {function.line})"]
                lines += function_lines
        if not unit.statements and unit.functions:
            primary = unit.functions[0]
            if not [p for p in primary.params if p != "varargin"]:
                lines += ["", f"{unit.names[primary.name]}()  # Run the primary function"]
        python = "\n".join(lines)
        if source.endswith(("\n", "\r")) and not python.endswith("\n"):
            python += "\n"
        while python.endswith("\n\n") and not source.endswith(("\n\n", "\r\n\r\n")):
            python = python[:-1]
    python = _neutralize_encoding(python)
    try:
        compile(python, filename, "exec", dont_inherit=True)
    except (SyntaxError, RecursionError) as error:
        number = getattr(error, "lineno", None) or 1
        message = "Expression is too complex to translate" if isinstance(error, RecursionError) \
            else f"Translation produced invalid Python ({error.msg})"
        raise MScriptImportError(filename, number, 1, message) from None
    return python


def _function_comments(unit, function):
    nested = [f for f in _all_functions(function.functions)]
    return {line: value for line, value in unit.comments.items()
            if function.line <= line <= function.end_line
            and not any(n.line <= line <= n.end_line for n in nested)}


def _neutralize_encoding(python):
    lines = python.split("\n")
    for k in range(min(2, len(lines))):
        if lines[k].lstrip().startswith("#"):
            lines[k] = re.sub(r"coding(?=[:=])", "Coding", lines[k])
    return "\n".join(lines)


def _shift(entries, offset):
    return [_Entry(e.line + offset, e.depth, e.text, e.kind) for e in entries]


def _shift_comments(comments, offset):
    return {line + offset: value for line, value in comments.items()}


def _basename(filename):
    return filename.replace("\\", "/").rsplit("/", 1)[-1]


def _name_unit(unit, primary, taken=None):
    """Assign Python names to the functions of a unit; private ones of other files get a prefix."""
    functions = list(_all_functions(unit.functions))
    if primary is not None and functions:
        unit.primary = primary
        unit.names[functions[0].name] = _python_name(primary)
        unit.names[primary] = _python_name(primary)
        rest = functions[1:]
    else:
        rest = functions
        if functions and not unit.statements:
            unit.primary = functions[0].name
    for function in rest:
        python = _python_name(function.name)
        if taken is not None and python in taken:
            python = f"{_python_name(primary or 'local')}_{function.name}"
        unit.names.setdefault(function.name, python)
    if taken is not None:
        taken.update(unit.names.values())


def _short_calls(generator, units):
    """Functions that some call site invokes with fewer arguments than parameters."""
    counts = {}
    for unit in units:
        for function in _all_functions(unit.functions):
            counts[unit.names[function.name]] = len([p for p in function.params if p != "varargin"])
    for unit in units:
        bodies = [unit.statements] + [f.body for f in _all_functions(unit.functions)]
        for body in bodies:
            for statement in _walk_statements(body):
                for expression in _expressions(statement):
                    _short_call_nodes(expression, unit, counts, generator.short_calls)


def _short_call_nodes(node, unit, counts, found):
    if isinstance(node, _Index) and isinstance(node.target, _Name):
        python = unit.names.get(node.target.name)
        if python in counts and len(node.args) < counts[python]:
            found.add(python)
        for arg in node.args:
            _short_call_nodes(arg, unit, counts, found)
        return
    if isinstance(node, _Name):
        python = unit.names.get(node.name)
        if python in counts and counts[python] > 0:
            found.add(python)
    elif isinstance(node, _Handle):
        python = unit.names.get(node.name)
        if python in counts:
            found.add(python)
    for child in _children(node):
        _short_call_nodes(child, unit, counts, found)


def translate_expression(source):
    """Translate one .m expression (used by ``str2func`` at run time)."""
    unit, _, _ = _parse(f"mscriptExpression = {source};", "<expression>")
    generator = _Generator([unit], "<expression>", _default_available(), {})
    generator.current_unit = unit
    generator.short_calls = set()
    scope = _Scope(generator, unit)
    statement = unit.statements[0]
    return generator.expression(statement.value, scope)


# ======================================================================= runtime aliases

def runtime_functions(plots, session=None):
    """Return the reserved aliases used by generated code in a PyCalcura Studio session."""
    from . import mscript_graphics_m41 as graphics
    from . import mscript_language_m41 as language
    from . import mscript_runtime as runtime
    from .text_chars_m26 import char

    names = {
        "index": runtime.index, "brace": runtime.brace, "braces": runtime.braces, "field": runtime.field,
        "fields": runtime.fields, "end": runtime.end, "colon": runtime.COLON, "set": runtime.set,
        "delete": runtime.delete, "range": runtime.range_, "for_range": runtime.for_range,
        "for_columns": runtime.for_columns, "array": runtime.array, "matrix": runtime.matrix,
        "cell": runtime.cell, "char": char, "mtimes": runtime.mtimes, "mrdivide": runtime.mrdivide,
        "mldivide": runtime.mldivide, "rdivide": runtime.rdivide, "ldivide": runtime.ldivide,
        "power": runtime.power, "mpower": runtime.mpower, "transpose": runtime.transpose,
        "uminus": runtime.uminus, "not": runtime.not_, "and": runtime.and_, "or": runtime.or_,
        "true": runtime.true, "copy": runtime.copy, "outputs": runtime.outputs, "call": runtime.call,
        "nargin": runtime.nargin, "varargin": runtime.varargin, "return": runtime.return_,
        "case": runtime.case, "show": runtime.show, "echo": runtime.echo, "error": runtime.error,
        "warning": runtime.warning, "rethrow": runtime.rethrow, "assert": runtime.assert_,
        "tic": runtime.tic, "toc": runtime.toc, "clc": runtime.clc, "drawnow": runtime.drawnow,
        "format": runtime.format_, "shading": runtime.shading, "pause": runtime.pause,
        "deal": runtime.deal, "class": runtime.class_, "func2str": runtime.func2str,
        "str2func": runtime.str2func, "isstruct": runtime.isstruct, "size": runtime.size,
        "stored": runtime.stored, "clear": runtime.clear_variables, "float": float,
        "range_of": runtime.range_of, "inputname": runtime.inputname, "Map": runtime.Map,
        "keys": runtime.keys, "values": runtime.values, "isKey": runtime.isKey, "remove": runtime.remove,
        "timeit": runtime.timeit, "celldisp": runtime.celldisp, "lastwarn": runtime.lastwarn,
        "exist": runtime.exist, "display": runtime.display, "disp": runtime.disp, "row": runtime.row,
        "narginchk": runtime.narginchk, "nargoutchk": runtime.nargoutchk,
    }
    from . import mscript_calls_m41 as calls, mscript_text_m41 as text_commands

    names.update(adapt=calls.adapt, request=calls.request, text=text_commands.apply, spread=runtime.spread,
                 feval=runtime.feval)
    names.update(plus=runtime.plus)
    names.update(symbolic=runtime.symbolic_arithmetic, method=runtime.method, children=lambda handle: runtime.field(handle, "Children"))
    names.update(language.language_functions(session))
    names.update(graphics.graphics_functions(plots))
    return {f"__mscript_{name}": function for name, function in names.items()}
