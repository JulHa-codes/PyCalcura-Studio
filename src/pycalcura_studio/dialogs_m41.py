"""Message, question, input, list and file dialogs, and a progress window.

Windows need the desktop application or a terminal session. Elsewhere, and with the environment
variable PYCALCURA_STUDIO_SILENT, messages are printed and questions return their default answer.
"""

import os
import sys

import numpy as np

from . import gui_host
from .container_types_m26 import CellArray
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char, char_text


_EMPTY = object()


def windows_available():
    """Whether dialogs may open windows."""
    if os.environ.get("PYCALCURA_STUDIO_SILENT"):
        return False
    if gui_host.current() is None:
        try:
            if not sys.stdin.isatty():
                return False
        except (AttributeError, ValueError):
            return False
        if sys.platform.startswith("linux") and not (os.environ.get("DISPLAY") or os.environ.get("WAYLAND_DISPLAY")):
            return False
    try:
        import tkinter  # noqa: F401
    except ImportError:
        return False
    return True


class Dialog:
    """A dialog or progress window; ``valid()`` tells whether it is still open."""

    def __init__(self, window=None, opened=False):
        self._window, self._open = window, opened

    def valid(self):
        if self._window is not None:
            try:
                return bool(self._window.winfo_exists())
            except Exception:
                return False
        return self._open

    def remove(self):
        window, self._window, self._open = self._window, None, False
        if window is not None:
            gui_host._settle(window)
            try:
                window.destroy()
            except Exception:
                pass
            host = gui_host.current()
            if host is not None and not host.running:
                gui_host._activation_policy(1)

    def __repr__(self):
        return f"Dialog({'open' if self.valid() else 'closed'})"


def _lines(value, label="Text"):
    """Texts of a text, a character matrix or a list of texts."""
    from .text_m41 import _texts

    return _texts(value, label) if np.size(value) else [""]


def _message(value):
    return "\n".join(_lines(value, "Message"))


def _title(value):
    return "" if value is None or np.size(value) == 0 else _lines(value, "Title")[0]


# ---------------------------------------------------------------- windows

def _show(build, title):
    """Open a modal window, fill it with ``build(frame, finish)`` and return the finished value."""
    import tkinter
    from tkinter import ttk

    host = gui_host.current()
    parent = host.root if host is not None and host.running else None
    window = tkinter.Toplevel(parent) if parent is not None else tkinter.Tk()
    window.title(title)
    window.resizable(False, False)
    result = [_EMPTY]

    def finish(value=None):
        result[0] = value
        window.destroy()

    frame = ttk.Frame(window, padding=16)
    frame.grid()
    build(frame, finish)
    window.bind("<Escape>", lambda event: window.destroy())
    if parent is not None:
        window.transient(parent)
        window.grab_set()
        parent.wait_window(window)
    else:
        gui_host.run_app(window)
    return None if result[0] is _EMPTY else result[0]


def _buttons(frame, row, choices, default, columns=1):
    """A right-aligned row of buttons; Return presses the default one."""
    from tkinter import ttk

    bar = ttk.Frame(frame)
    bar.grid(row=row, column=0, columnspan=columns, sticky="e", pady=(14, 0))
    for k, (label, action) in enumerate(choices):
        button = ttk.Button(bar, text=label, command=action, default="active" if label == default else "normal")
        button.grid(row=0, column=k, padx=(8 if k else 0, 0))
        if label == default:
            button.focus_set()
            frame.winfo_toplevel().bind("<Return>", lambda event, act=action: act())


_SYMBOLS = {"error": ("✕", "#c62828"), "warn": ("!", "#b26a00"), "help": ("?", "#1565c0"), "quest": ("?", "#1565c0")}


def _text_block(frame, text, icon):
    from tkinter import ttk

    if icon in _SYMBOLS:
        mark, color = _SYMBOLS[icon]
        ttk.Label(frame, text=mark, foreground=color, font=("TkDefaultFont", 26, "bold")).grid(
            row=0, column=0, sticky="n", padx=(0, 14))
    ttk.Label(frame, text=text, wraplength=420, justify="left").grid(row=0, column=1, sticky="w")


def _notice(message, title, icon, label):
    text, heading = _message(message), _title(title)
    if not windows_available():
        print(f"{label}: {heading}: {text}" if heading else f"{label}: {text}")
        return Dialog()

    def build(frame, finish):
        _text_block(frame, text, icon)
        _buttons(frame, 1, [("OK", finish)], "OK", 2)

    _show(build, heading)
    return Dialog()


# ---------------------------------------------------------------- commands

def msgbox(message, title="", icon="none", *options):
    """Show a message until it is closed. icon is 'none', 'help', 'warn' or 'error'.

    Without the desktop application the message is printed.

    Example: msgbox('Calculation finished', 'Status')
    """
    name = _title(icon) or "none"
    if name not in ("none", "help", "warn", "error"):
        name = "none"  # window modes such as 'modal' may stand here
    return _notice(message, title, name, "Message")


def errordlg(message="This is the default error.", title="Error Dialog", *options):
    """Show an error message until it is closed.

    Example: errordlg('The file is missing', 'Import')
    """
    return _notice(message, title, "error", "Error")


def warndlg(message="This is the default warning.", title="Warning Dialog", *options):
    """Show a warning until it is closed.

    Example: warndlg('The value was rounded')
    """
    return _notice(message, title, "warn", "Warning")


def helpdlg(message="This is the default help.", title="Help Dialog", *options):
    """Show a hint until it is closed.

    Example: helpdlg('Choose two points', 'Selection')
    """
    return _notice(message, title, "help", "Help")


def questdlg(question, title="", *buttons):
    """Ask a question with up to three buttons and return the label of the chosen one.

    The labels come first and the default answer last: questdlg(question, title, 'A', 'B', 'A'). Without
    labels the buttons are Yes, No and Cancel. Closing the window returns an empty text. Without the desktop
    application the default answer is returned.

    Example: questdlg('Save the result?', 'Save', 'Yes', 'No', 'Yes')
    """
    values = [_title(b) for b in buttons if isinstance(b, (str, CharArray))]
    if len(values) > 4:
        raise ValueError("A question has at most three buttons and a default")
    labels, default = (values[:-1], values[-1]) if len(values) > 1 else (["Yes", "No", "Cancel"],
                                                                         values[0] if values else "Yes")
    if default not in labels:
        raise ValueError("The default answer must be one of the button labels")
    text, heading = _message(question), _title(title)
    if not windows_available():
        print(f"Question: {text} -> {default}")
        return char(default)

    def build(frame, finish):
        _text_block(frame, text, "quest")
        _buttons(frame, 1, [(label, lambda value=label: finish(value)) for label in labels], default, 2)

    return char(_show(build, heading) or "")


def inputdlg(prompt, title="Input", dims=1, defaults=None, options=None):
    """Ask for one or more texts and return them as a cell array, or an empty one after Cancel.

    dims gives the number of lines per field, with the width as optional second column. Without the desktop
    application the default answers are returned.

    Example: inputdlg(['Name', 'Value'], 'Parameter', 1, ['gain', '2.5'])
    """
    labels = _lines(prompt, "Prompt")
    answers = _lines(defaults, "Default answers") if defaults is not None and np.size(defaults) else []
    if answers and len(answers) != len(labels):
        raise ValueError("Supply one default answer per prompt")
    answers = answers or [""] * len(labels)
    size = np.atleast_2d(np.asarray(dims, dtype=float))
    if size.shape[0] == 1 and size.shape[1] not in (1, 2):
        size = size.T
    heights = np.resize(size[:, 0], len(labels)).astype(int)
    widths = np.resize(size[:, 1], len(labels)).astype(int) if size.shape[1] > 1 else [42] * len(labels)
    if not windows_available():
        for label, answer in zip(labels, answers):
            print(f"Input: {label} -> {answer}")
        return CellArray((len(labels), 1), [char(a) for a in answers])

    def build(frame, finish):
        import tkinter
        from tkinter import ttk

        fields = []
        for k, (label, answer) in enumerate(zip(labels, answers)):
            ttk.Label(frame, text=label, wraplength=420, justify="left").grid(
                row=2 * k, column=0, sticky="w", pady=(10 if k else 0, 3))
            if heights[k] > 1:
                field = tkinter.Text(frame, height=int(heights[k]), width=max(int(widths[k]), 10))
                field.insert("1.0", answer)
                fields.append(lambda field=field: field.get("1.0", "end-1c"))
            else:
                field = ttk.Entry(frame, width=max(int(widths[k]), 10))
                field.insert(0, answer)
                fields.append(field.get)
            field.grid(row=2 * k + 1, column=0, sticky="we")
            if not k:
                first = field

        def accept():
            finish([read() for read in fields])

        _buttons(frame, 2 * len(labels), [("Cancel", frame.winfo_toplevel().destroy), ("OK", accept)], "OK")
        if (heights > 1).any():
            frame.winfo_toplevel().unbind("<Return>")  # Return starts a new line
        first.focus_set()

    values = _show(build, _title(title))
    return CellArray((0, 0), []) if values is None else CellArray((len(values), 1), [char(v) for v in values])


def listdlg(*pairs, nargout=2, **options):
    """Choose entries of a list; returns the one-based positions and whether OK was pressed.

    Options: ListString (the entries), SelectionMode ('multiple' or 'single'), PromptString, Name,
    InitialValue, ListSize, OKString and CancelString. Without the desktop application the initial value is
    returned.

    Example: k, ok = listdlg(ListString=['red', 'green'], SelectionMode='single')
    """
    given = {str(_title(k)).casefold(): v for k, v in zip(pairs[::2], pairs[1::2])}
    given.update({k.casefold(): v for k, v in options.items()})
    known = {"liststring", "selectionmode", "promptstring", "name", "initialvalue", "listsize", "okstring",
             "cancelstring", "uh", "fus", "ffs"}
    if given.keys() - known:
        raise ValueError(f"Unknown option: {', '.join(sorted(given.keys() - known))}")
    if "liststring" not in given:
        raise ValueError("ListString is required")
    entries = _lines(given["liststring"], "List")
    single = _title(given.get("selectionmode", "multiple")).casefold() == "single"
    start = [int(v) for v in np.ravel(given.get("initialvalue", 1))]
    if any(not 1 <= v <= len(entries) for v in start):
        raise ValueError("The initial value lies outside the list")
    accept_label, cancel_label = _title(given.get("okstring", "OK")), _title(given.get("cancelstring", "Cancel"))

    def answer(found):
        if found is None:
            return _outputs(nargout, np.zeros((0, 0)), False)
        values = np.array([found], dtype=float)
        return _outputs(nargout, values.item() if values.size == 1 else values, True)

    if not windows_available():
        print(f"List: {', '.join(entries[v - 1] for v in start)}")
        return answer(start)

    def build(frame, finish):
        import tkinter
        from tkinter import ttk

        if "promptstring" in given:
            ttk.Label(frame, text=_message(given["promptstring"]), wraplength=420, justify="left").grid(
                row=0, column=0, columnspan=2, sticky="w", pady=(0, 6))
        width, height = np.ravel(given.get("listsize", (260, 300)))
        box = tkinter.Listbox(frame, selectmode="browse" if single else "extended", exportselection=False,
                              width=max(12, int(width / 7)), height=max(3, min(int(height / 18), 30)))
        bar = ttk.Scrollbar(frame, command=box.yview)
        box.configure(yscrollcommand=bar.set)
        for entry in entries:
            box.insert("end", entry)
        for value in start[:1] if single else start:
            box.selection_set(value - 1)
        box.see(start[0] - 1 if start else 0)
        box.grid(row=1, column=0, sticky="nsew")
        bar.grid(row=1, column=1, sticky="ns")

        def accept(event=None):
            if box.curselection():
                finish([k + 1 for k in box.curselection()])

        box.bind("<Double-Button-1>", accept)
        _buttons(frame, 2, [(cancel_label, frame.winfo_toplevel().destroy), (accept_label, accept)], accept_label, 2)
        box.focus_set()

    return answer(_show(build, _title(given.get("name", ""))))


def ask_text(prompt):
    """One line of text from a window, or None without windows or after Cancel."""
    if not windows_available():
        return None
    values = inputdlg([str(prompt).strip() or "Input"], "Input")
    return char_text(values[0, 0]) if values.size else None


# ---------------------------------------------------------------- files

def _file_types(specification):
    """(description, patterns) pairs and a default name from a filter specification."""
    if specification is None or np.size(specification) == 0:
        return [], ""
    if isinstance(specification, (str, CharArray)):
        rows = [[_title(specification)]]
    else:
        array = np.asarray(specification, dtype=object) if not isinstance(specification, np.ndarray) else specification
        rows = array.reshape(-1, 1) if array.ndim < 2 else array
        if rows.shape[0] == 1 and rows.shape[1] > 1 and not (
                rows.shape[1] == 2 and "*" not in _title(rows[0, 1])):
            rows = rows.T
        rows = [[_title(v) for v in row] for row in rows]
    types, name = [], ""
    for row in rows:
        patterns = [p.strip() for p in row[0].split(";") if p.strip()]
        if any("*" in p for p in patterns):
            folder = os.path.dirname(patterns[0])
            patterns = [os.path.basename(p) for p in patterns]
            types.append((row[1] if len(row) > 1 else ", ".join(patterns), patterns))
            name = name or (folder + os.sep if folder else "")
        elif patterns:
            name = row[0]
            extension = os.path.splitext(row[0])[1]
            if extension and len(rows) == 1:
                types.append((f"*{extension}", [f"*{extension}"]))
    return types, name


def _file_window(function, **options):
    """Run a native file dialog below a hidden window."""
    import tkinter

    host = gui_host.current()
    running = host is not None and host.running
    root = host.root if running else tkinter.Tk()
    try:
        if not running:
            root.withdraw()
            gui_host._activation_policy(0)
            gui_host._settle(root)
        return function(parent=root, **options)
    finally:
        if not running:
            gui_host._settle(root)
            root.destroy()
            if host is not None:
                gui_host._activation_policy(1)


def _file_dialog(kind, filters, title, default, multiple):
    types, name = _file_types(filters)
    default = _title(default) if default is not None else ""
    if not windows_available():
        print(f"{title}: no window is available")
        return None, types
    from tkinter import filedialog

    folder, file = os.path.split(os.path.expanduser(default or name))
    if default and os.path.isdir(os.path.expanduser(default)):
        folder, file = os.path.expanduser(default), ""
    options = {"title": title, "initialdir": folder or os.getcwd(), "initialfile": file}
    shown = [(label, [p if p != "*.*" else "*" for p in patterns]) for label, patterns in types]
    if shown:
        options["filetypes"] = shown + ([] if any("*" in p for _, p in shown) else [("All files", ["*"])])
    if kind == "put":
        first = shown[0][1][0] if shown else ""
        if first.startswith("*.") and first.count("*") == 1:
            options["defaultextension"] = first[1:]
        return _file_window(filedialog.asksaveasfilename, **options), types
    return _file_window(filedialog.askopenfilenames if multiple else filedialog.askopenfilename, **options), types


def _file_result(chosen, types, nargout):
    paths = [chosen] if isinstance(chosen, str) else list(chosen or ())
    if not paths or not paths[0]:
        return _outputs(nargout, 0.0, 0.0, 0.0)
    names = [os.path.basename(p) for p in paths]
    from fnmatch import fnmatch

    place = next((k + 1.0 for k, (_, patterns) in enumerate(types)
                  if any(p == "*.*" or fnmatch(names[0].casefold(), p.casefold()) for p in patterns)), 1.0)
    files = char(names[0]) if len(names) == 1 else CellArray((1, len(names)), [char(n) for n in names])
    return _outputs(nargout, files, char(os.path.dirname(os.path.abspath(paths[0])) + os.sep), place)


def uigetfile(filters=None, title="Select a file", default=None, *options, nargout=2, MultiSelect="off"):
    """Choose a file to open; returns its name, its folder and the number of the matching filter.

    filters is a pattern such as '*.csv' or a two-column cell array of patterns and descriptions.
    MultiSelect 'on' allows several files. Cancel, and a session without windows, returns zeros.

    Example: name, folder = uigetfile('*.csv', 'Select data')
    """
    values = [title, default, *options]
    for k, value in enumerate(values):  # the option may follow directly after the filter
        if isinstance(value, (str, CharArray)) and _title(value).casefold() == "multiselect":
            MultiSelect = values[k + 1]
            values = values[:k] + [None, None]
            break
    title, default = values[0], values[1]
    multiple = _title(MultiSelect).casefold() == "on"
    chosen, types = _file_dialog("get", filters, _title(title) or "Select a file", default, multiple)
    return _file_result(chosen, types, nargout)


def uiputfile(filters=None, title="Save file", default=None, *, nargout=2):
    """Choose a name for saving; returns the file name, its folder and the number of the matching filter.

    Nothing is written. Cancel, and a session without windows, returns zeros.

    Example: name, folder = uiputfile('*.csv', 'Save data', 'result.csv')
    """
    chosen, types = _file_dialog("put", filters, _title(title) or "Save file", default, False)
    return _file_result(chosen, types, nargout)


def uigetdir(start=None, title="Select a folder"):
    """Choose a folder and return its path, or zero after Cancel and in a session without windows.

    Example: folder = uigetdir()
    """
    if not windows_available():
        print(f"{_title(title)}: no window is available")
        return 0.0
    from tkinter import filedialog

    first = os.path.expanduser(_title(start)) if start is not None else ""
    chosen = _file_window(filedialog.askdirectory, title=_title(title), initialdir=first or os.getcwd())
    return char(chosen) if chosen else 0.0


# ---------------------------------------------------------------- progress

class ProgressWindow(Dialog):
    """A window with a message and a progress bar."""

    def __init__(self, fraction, message, title):
        super().__init__(opened=True)
        self.fraction, self.message = fraction, message
        self._label = self._bar = None
        if windows_available():
            import tkinter
            from tkinter import ttk

            host = gui_host.current()
            running = host is not None and host.running
            window = tkinter.Toplevel(host.root) if running else tkinter.Tk()
            window.title(title)
            window.resizable(False, False)
            frame = ttk.Frame(window, padding=16)
            frame.grid()
            self._label = ttk.Label(frame, wraplength=360, justify="left")
            self._label.grid(sticky="w", pady=(0, 8))
            self._bar = ttk.Progressbar(frame, length=360, maximum=1.0)
            self._bar.grid()
            self._window = window
            if not running:
                gui_host._activation_policy(0)
                gui_host._bring_to_front(window)
        self.change(fraction, message)

    def change(self, fraction, message=None):
        self.fraction = fraction
        if message is not None:
            self.message = message
        if self._window is not None:
            if not self.valid():
                raise ValueError("The progress window was closed")
            self._label.configure(text=self.message)
            self._bar.configure(value=fraction)
            self._window.update()


_PROGRESS = []


def waitbar(fraction, target="", *values, Name="Progress"):
    """Show progress between 0 and 1; the returned handle updates the window.

    Use h = waitbar(0, 'Text') to open it, waitbar(0.5, h) or waitbar(0.5, h, 'New text') to update it and
    close(h) to remove it.

    Example: h = waitbar(0, 'Please wait'); waitbar(0.5, h, 'Half done'); close(h)
    """
    amount = float(np.asarray(fraction).reshape(-1)[0])
    if not np.isfinite(amount):
        raise ValueError("Progress must be a finite number")
    amount = min(max(amount, 0.0), 1.0)
    _PROGRESS[:] = [window for window in _PROGRESS if window.valid()]
    if isinstance(target, Dialog):
        if not isinstance(target, ProgressWindow) or not target.valid():
            raise ValueError("The progress window was closed")
        target.change(amount, _message(values[0]) if values else None)
        return target
    text = _message(target) if np.size(target) else ""
    if not text and not values and _PROGRESS:
        _PROGRESS[-1].change(amount)
        return _PROGRESS[-1]
    options = {_title(k).casefold(): v for k, v in zip(values[::2], values[1::2]) if isinstance(k, (str, CharArray))}
    window = ProgressWindow(amount, text, _title(options.get("name", Name)))
    _PROGRESS.append(window)
    return window


def dialogs_m41_functions():
    return (msgbox, errordlg, warndlg, helpdlg, questdlg, inputdlg, listdlg, uigetfile, uiputfile, uigetdir, waitbar)
