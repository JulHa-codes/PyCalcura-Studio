"""Language functions of imported scripts that work on the running session: code in texts, saved
variables, argument parsing, errors, prompts and information about the environment."""

import builtins
import contextlib
import fnmatch
import inspect
import io
import os
import sys

import numpy as np

from .container_types_m26 import CellArray, StructArray, TableArray
from .mscript_runtime import (_LAST_WARNING, MScriptError, _matrix, _struct_from, _text, _warn, class_, copy,
                              error_from, size, true)
from .text_chars_m26 import CharArray, char


class ScriptEnd(BaseException):
    """Ends the running script from any depth; the session treats it as a normal end."""


LAST_ERROR = ["", ""]


def _required_text(value, label):
    text = _text(value)
    if text is None:
        raise TypeError(f"{label} must be text")
    return text


def _caller(depth=2):
    """The frame of the translated code that called a helper."""
    return sys._getframe(depth)


def _data(scope):
    return {name: value for name, value in scope.items()
            if isinstance(name, str) and name.isidentifier() and not name.startswith("__")
            and not inspect.ismodule(value)
            and not (inspect.isroutine(value) and getattr(value, "__name__", "") != "<lambda>")}


# ---------------------------------------------------------------- argument parsing

class InputParser:
    """Checks the arguments of a function against a list of required, optional and named inputs."""

    _mscript_handle = True

    def __init__(self):
        self.FunctionName = char("")
        self.CaseSensitive = False
        self.KeepUnmatched = False
        self.PartialMatching = True
        self.StructExpand = True
        self._required, self._optional, self._named = [], [], []
        self._results, self._unmatched, self._defaults = {}, {}, []

    def assign(self, name, value):
        if name not in ("FunctionName", "CaseSensitive", "KeepUnmatched", "PartialMatching", "StructExpand"):
            raise AttributeError(f"The parser has no settable property {name!r}")
        setattr(self, name, value)

    def __repr__(self):
        return f"<input parser with {len(self._required) + len(self._optional) + len(self._named)} inputs>"

    def addRequired(self, name, check=None):
        self._required.append((_required_text(name, "Input name"), None, check))

    def addOptional(self, name, default=None, check=None):
        self._optional.append((_required_text(name, "Input name"), default, check))

    def addParameter(self, name, default=None, check=None, *_):
        self._named.append((_required_text(name, "Input name"), default, check))

    addParamValue = addParameter

    def addSwitch(self, name):
        self._named.append((_required_text(name, "Input name"), False, "switch"))

    @property
    def Parameters(self):
        names = [entry[0] for entry in self._required + self._optional + self._named]
        return CellArray((1, len(names)), [char(n) for n in names])

    @property
    def Results(self):
        names = sorted(self._results, key=str.lower)
        return StructArray(tuple(names), CellArray((1, 1), [{n: self._results[n] for n in names}]))

    @property
    def Unmatched(self):
        return StructArray(tuple(self._unmatched), CellArray((1, 1), [dict(self._unmatched)]))

    @property
    def UsingDefaults(self):
        return CellArray((1, len(self._defaults)), [char(n) for n in self._defaults])

    def _fail(self, message):
        function = _text(self.FunctionName)
        raise MScriptError(f"Error using {function}: {message}" if function else message, "InputParser:invalidInput")

    def _passes(self, value, check):
        if check is None or _text(check) == "" or not callable(check):
            return True
        try:
            result = check(value)
        except Exception:
            return False
        return result is None or true(result)

    def _find(self, name):
        same = (lambda a, b: a == b) if true(self.CaseSensitive) else (lambda a, b: a.lower() == b.lower())
        exact = [entry for entry in self._named if same(entry[0], name)]
        if exact or not true(self.PartialMatching):
            return exact[0] if exact else None
        partial = [entry for entry in self._named if entry[0].lower().startswith(name.lower())] if name else []
        return partial[0] if len(partial) == 1 else None

    def parse(self, *values):
        values = list(values)
        self._results, self._unmatched = {}, {}
        if len(values) < len(self._required):
            self._fail("Not enough input arguments.")
        for name, _, check in self._required:
            value = values.pop(0)
            if not self._passes(value, check):
                self._fail(f"The value of '{name}' is invalid.")
            self._results[name] = value
        for name, default, check in self._optional:
            if not values:
                break
            text = _text(values[0])
            named = text is not None and (self._find(text) is not None or true(self.KeepUnmatched) and len(values) > 1)
            if named and (check is None or not self._passes(values[0], check)):
                break
            if not self._passes(values[0], check):
                if text is not None:
                    break
                self._fail(f"The value of '{name}' is invalid.")
            self._results[name] = values.pop(0)
        pairs = []
        while values:
            first = values.pop(0)
            if isinstance(first, (StructArray, dict)) and true(self.StructExpand):
                pairs += list(_struct_from(first)._records.ravel(order="F")[0].items())
                continue
            name = _text(first)
            if name is None:
                self._fail("Expected a parameter name.")
            entry = self._find(name)
            if entry is not None and entry[2] == "switch":
                pairs.append((name, True))
                continue
            if not values:
                self._fail(f"No value was given for '{name}'.")
            pairs.append((name, values.pop(0)))
        for name, value in pairs:
            entry = self._find(name)
            if entry is None:
                if not true(self.KeepUnmatched):
                    self._fail(f"'{name}' is not a recognized parameter.")
                self._unmatched[name] = value
                continue
            if entry[2] != "switch" and not self._passes(value, entry[2]):
                self._fail(f"The value of '{entry[0]}' is invalid.")
            self._results[entry[0]] = value
        self._defaults = []
        for name, default, _ in self._optional + self._named:
            if name not in self._results:
                self._results[name] = default
                self._defaults.append(name)


class Cleanup:
    """Runs a function when the object is cleared or goes out of scope."""

    _mscript_handle = True

    def __init__(self, task):
        if not callable(task):
            raise TypeError("onCleanup needs a function handle")
        self.task = task

    def assign(self, name, value):
        raise AttributeError("The cleanup object has no settable properties")

    def __repr__(self):
        return "<cleanup task>"

    def __del__(self):
        task, self.task = getattr(self, "task", None), None
        if task is not None and not sys.is_finalizing():
            try:
                task()
            except Exception as error:
                print(f"Warning: the cleanup task failed: {error}")


# ---------------------------------------------------------------- session functions

def _clip(name):
    from .mscript import _python_name

    return _python_name(name)


def language_functions(session):
    """The helpers of generated code that need the session; ``session`` may be None for plain translation."""

    def functions():
        return session.functions if session is not None else {}

    def scope_of(frame):
        return frame.f_locals

    def run_text(text, frame, nargout=0):
        from .mscript import translate

        local, shared = scope_of(frame), frame.f_globals
        visible = {**_data(shared), **_data(local)} if local is not shared else _data(shared)
        routines = {name for name, value in shared.items() if inspect.isroutine(value)}
        names = [f"mscriptResult{k + 1}" for k in range(nargout)]
        source = text
        if nargout:
            source = f"[{','.join(names)}] = {text.strip().rstrip(';,')};" if nargout > 1 \
                else f"{names[0]} = {text.strip().rstrip(';,')};"
        available = functions().keys() | routines if functions() else None
        code = compile(translate(source, "<eval>", available=available, known=visible), "<eval>", "exec",
                       dont_inherit=True)
        if local is shared:
            exec(code, shared)
            results = [shared.pop(n) for n in names]
        else:
            if session is not None:
                from .session import _Namespace

                merged = _Namespace(session, "<eval>")
            else:
                merged = {}
            merged.update(shared)
            merged.update(local)
            before = dict(merged)
            try:
                exec(code, merged)
            finally:
                for name, value in merged.items():
                    if not name.startswith("__") and name not in names and (
                            name not in before or before[name] is not value):
                        local[name] = value
            results = [merged[n] for n in names]
        return None if not results else results[0] if len(results) == 1 else tuple(results)

    def eval_(nargout, text, fallback=None):
        frame = _caller()
        source = _required_text(text, "Code")
        if fallback is None:
            return run_text(source, frame, nargout)
        try:
            return run_text(source, frame, nargout)
        except Exception as error:
            remember(error)
            return run_text(_required_text(fallback, "Code"), frame, nargout)

    def evalc(text, fallback=None):
        frame = _caller()
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            try:
                run_text(_required_text(text, "Code"), frame)
            except Exception as error:
                if fallback is None:
                    raise
                remember(error)
                run_text(_required_text(fallback, "Code"), frame)
        return char(output.getvalue())

    def workspace_frame(where, frame):
        where = _required_text(where, "Workspace")
        if where not in ("base", "caller"):
            raise ValueError("The workspace must be 'base' or 'caller'")
        if where == "base":
            while frame.f_back is not None and frame.f_locals is not frame.f_globals:
                frame = frame.f_back
            return frame
        back = frame.f_back
        shared = frame.f_globals
        while back is not None and back.f_globals is not shared:
            back = back.f_back
        return back if back is not None else frame

    def evalin(nargout, where, text):
        return run_text(_required_text(text, "Code"), workspace_frame(where, _caller()), nargout)

    def assignin(where, name, value):
        name = _required_text(name, "Variable name")
        if not name.isidentifier():
            raise ValueError(f"Invalid variable name {name!r}")
        scope_of(workspace_frame(where, _caller()))[_clip(name)] = copy(value)

    def variable(name):
        """A variable that ``eval``, ``load`` or ``assignin`` created."""
        python = _clip(name)
        frame = _caller()
        shared = frame.f_globals
        while frame is not None:
            if frame.f_globals is shared and python in frame.f_locals:
                return frame.f_locals[python]
            if frame.f_globals is shared and frame.f_code.co_name not in ("<lambda>", "<genexpr>"):
                break
            frame = frame.f_back
        try:
            return shared[python]
        except KeyError:
            raise MScriptError(f"Undefined function or variable '{name}'.", "Calcura:undefinedName") from None

    # ------------------------------------------------------------ files

    def locate(name, must_exist=True):
        path = os.path.expanduser(name)
        candidates = [path] if os.path.splitext(path)[1] else [path + ".mat", path]
        folders = [os.getcwd(), *(str(p) for p in session.search_paths)] if session is not None else [os.getcwd()]
        for folder in folders:
            for candidate in candidates:
                full = os.path.join(folder, candidate)
                if os.path.isfile(full):
                    return full
        if must_exist:
            raise FileNotFoundError(f"File {name!r} was not found")
        return os.path.join(os.getcwd(), candidates[0])

    def load(nargout, *arguments):
        from .mat_exchange_m41 import load_file

        texts = [_required_text(a, "Argument") for a in arguments]
        options = [t for t in texts if t.startswith("-")]
        names = [t for t in texts if not t.startswith("-")]
        path = locate(names[0] if names else "workspace.mat")
        patterns = names[1:] if "-regexp" in options else ()
        selected = () if patterns else names[1:]
        values = load_file(path, selected, patterns=patterns, text=True if "-ascii" in options else None)
        if nargout:
            if len(values) == 1 and not path.lower().endswith((".mat", ".pkworkspace")) and not selected:
                return next(iter(values.values()))
            return StructArray(tuple(values), CellArray((1, 1), [values]))
        scope = scope_of(_caller())
        for name, value in values.items():
            scope[_clip(name)] = value
        return None

    def save(*arguments):
        from .mat_exchange_m41 import save_file, struct_variables

        texts = [_required_text(a, "Argument") for a in arguments]
        options = {t.lower() for t in texts if t.startswith("-")}
        names = [t for t in texts if not t.startswith("-")]
        path = names.pop(0) if names else "workspace.mat"
        scope = _data(scope_of(_caller()))
        if "-struct" in options:
            if not names:
                raise ValueError("save needs the name of a structure after -struct")
            values = struct_variables(scope[_clip(names.pop(0))])
            if names:
                values = {name: values[name] for name in names}
        elif names:
            values = {}
            for name in names:
                matches = fnmatch.filter(scope, _clip(name)) if any(c in name for c in "*?") else [_clip(name)]
                for match in matches:
                    if match not in scope:
                        raise MScriptError(f"Variable '{name}' not found.", "Calcura:undefinedName")
                    values[match] = scope[match]
        else:
            values = scope
        path = os.path.expanduser(path)
        if not os.path.splitext(path)[1] and "-ascii" not in options:
            path += ".mat"
        save_file(os.path.abspath(path), values, append="-append" in options, text="-ascii" in options)

    def type_(name):
        """Print a text file."""
        name = _required_text(name, "File name")
        path = name if os.path.isfile(name) or os.path.splitext(name)[1] else name + ".m"
        if not os.path.isfile(path) and name in functions():
            print(f"'{name}' is a built-in command.")
            return
        with open(path, encoding="utf-8", errors="replace") as stream:
            print("\n" + stream.read())

    # ------------------------------------------------------------ prompts

    def input_(prompt="", kind=None):
        """Ask for a value; the answer is evaluated unless the second argument is 's'."""
        prompt = _text(prompt) or ""
        frame = _caller()
        while True:
            answer = ask(prompt)
            if kind is not None:
                return char(answer)
            if not answer.strip():
                return np.zeros((0, 0))
            try:
                return run_text(answer, frame, 1)
            except ScriptEnd:
                raise
            except Exception as error:
                print(f"Error: {error}")

    def ask(prompt):
        try:
            return builtins.input(prompt)
        except (EOFError, RuntimeError):
            from .dialogs_m41 import ask_text

            answer = ask_text(prompt)
            if answer is None:
                raise MScriptError("input needs an interactive session") from None
            return answer

    # ------------------------------------------------------------ errors

    def remember(error):
        LAST_ERROR[:] = [str(getattr(error, "message", None) or error), getattr(error, "identifier", "")]

    def caught():
        error = sys.exception()
        if error is not None:
            remember(error)

    def lasterr(*values, nargout=1):
        previous = tuple(LAST_ERROR)
        if values:
            LAST_ERROR[:] = [_text(values[0]) or "", _text(values[1]) or "" if len(values) > 1 else ""]
        return (char(previous[0]), char(previous[1])) if nargout >= 2 else char(previous[0])

    def make_exception(identifier, message="", *values):
        return error_from(identifier, message, *values)

    # ------------------------------------------------------------ workspace reports

    def selected(scope, names):
        data = _data(scope)
        patterns = [_required_text(n, "Variable name") for n in names]
        return {name: data[name] for name in sorted(data)
                if not patterns or any(fnmatch.fnmatchcase(name, p) for p in patterns)}

    def who(scope, *names):
        found = list(selected(scope, names))
        if found:
            print("\nYour variables are:\n\n" + "  ".join(found) + "\n")

    def whos(scope, *names):
        rows = [("Name", "Size", "Bytes", "Class")]
        for name, value in selected(scope, names).items():
            shape = "x".join(str(int(n)) for n in np.ravel(size(value)))
            rows.append((name, shape, str(_bytes(value)), _text(class_(value))))
        if len(rows) == 1:
            return
        widths = [max(len(row[k]) for row in rows) for k in range(4)]
        for k, row in enumerate(rows):
            print(f"  {row[0].ljust(widths[0])}    {row[1].rjust(widths[1])}    {row[2].rjust(widths[2])}    {row[3]}")
            if k == 0:
                print()
        print()

    # ------------------------------------------------------------ functions as values

    def inline(expression, *names):
        """A function of the variables in an expression."""
        import re

        text = _required_text(expression, "Expression")
        if len(names) == 1 and _text(names[0]) is None:
            count = int(np.asarray(names[0]).reshape(-1)[0])
            parameters = ["x", *(f"P{k + 1}" for k in range(count))]
        elif names:
            parameters = [_required_text(n, "Argument name") for n in names]
        else:
            found = re.findall(r"(?<![\w.])([A-Za-z]\w*)\b(?!\s*\()", text)
            parameters = sorted(set(found) - {"i", "j", "pi", "Inf", "NaN", "eps", "e"}) or ["x"]
        from .mscript import translate_expression

        source = f"@({','.join(parameters)}) {text}"
        function = eval(translate_expression(source), _caller().f_globals)
        function.__mscript_source__ = source
        return function

    def count_arguments(kind, function):
        """``nargin(f)`` and ``nargout(f)``: negative when the count is open."""
        name = _text(function)
        if name is not None:
            frame = _caller()
            function = frame.f_globals.get(_clip(name)) or functions().get(name)
            if function is None:
                raise MScriptError(f"Undefined function '{name}'.", "Calcura:undefinedName")
        parameters = inspect.signature(function).parameters.values()
        if kind == "nargout":
            return -1.0 if any(p.name == "nargout" for p in parameters) else 1.0
        fixed = sum(p.kind in (p.POSITIONAL_ONLY, p.POSITIONAL_OR_KEYWORD) for p in parameters)
        return -float(fixed + 1) if any(p.kind == p.VAR_POSITIONAL for p in parameters) else float(fixed)

    def keep_source(function, source):
        with contextlib.suppress(AttributeError):
            function.__mscript_source__ = source
        return function

    # ------------------------------------------------------------ environment

    def mfilename(file, option=None):
        stem = os.path.splitext(file)[0] if file and not file.startswith("<") else ""
        if option is None:
            return char(os.path.basename(stem))
        if _text(option) == "fullpath":
            return char(os.path.abspath(stem) if stem else "")
        return char("")

    def quit_(*_):
        raise ScriptEnd

    def license_(*arguments):
        return char("PyCalcura Studio") if not arguments else True

    def clear_local(*names):
        scope = scope_of(_caller())
        for name in names:
            value = scope.get(_clip(name))
            if isinstance(value, Cleanup):
                value.__del__()

    def clearvars(*names):
        raise MScriptError("clearvars takes literal variable names")

    # ------------------------------------------------------------ symbolic

    def symbol(name, *assumptions):
        from .symbolic_m33 import sym

        return sym(name, *assumptions)

    def symbolic_function(name, *variables):
        from .symbolic_m33 import sym, symfun

        return symfun(name, *(sym(v) for v in variables))

    def equal(left, right):
        from .mscript_runtime import symbolic_pair

        pair = symbolic_pair(left, right)
        if pair is None:
            return left == right
        import sympy

        return sympy.Eq(*pair, evaluate=False)

    false = lambda *_: False
    return {
        "eval": eval_, "evalc": evalc, "evalin": evalin, "assignin": assignin, "variable": variable, "load": load,
        "save": save, "type": type_, "input": input_, "caught": caught, "lasterr": lasterr,
        "MException": make_exception, "who": who, "whos": whos, "inline": inline,
        "count_arguments": count_arguments, "function": keep_source, "mfilename": mfilename, "quit": quit_,
        "license": license_, "verLessThan": false, "usejava": false, "isdeployed": false, "ismcc": false,
        "isobject": false, "inputParser": InputParser, "onCleanup": Cleanup, "clear_local": clear_local,
        "clearvars": clearvars, "symbol": symbol, "symfun": symbolic_function, "eq": equal,
    }


def _bytes(value):
    if isinstance(value, CharArray):
        return int(value.size) * 2
    if isinstance(value, CellArray):
        return sum(_bytes(item) for item in value.ravel())
    if isinstance(value, StructArray):
        return sum(_bytes(item) for record in value._records.ravel() for item in record.values())
    if isinstance(value, TableArray):
        return sum(_bytes(column) for column in value.columns)
    if isinstance(value, (bool, np.bool_)):
        return 1
    if isinstance(value, (int, float)):
        return 8
    if isinstance(value, str):
        return len(value) * 2
    if callable(value) or getattr(value, "_mscript_handle", False):
        return 8
    if hasattr(value, "data") and hasattr(value, "indices"):
        return int(value.data.nbytes + value.indices.nbytes + value.indptr.nbytes)
    try:
        return int(_matrix(value).nbytes)
    except Exception:
        return 0
