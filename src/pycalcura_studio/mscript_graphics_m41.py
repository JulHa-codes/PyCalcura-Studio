"""Graphics handles in imported scripts: gcf, gca, set, get, findobj, print and commands that draw their result."""

import os

import numpy as np

from .container_types_m26 import CellArray, StructArray
from .plot_handles_m41 import Handle, HandleGroup, is_handle
from .text_chars_m26 import char, char_text


def _text(value):
    return value if isinstance(value, str) else char_text(value)


def plain(value):
    """A property value or query result as script data: text rows, cells of text, row vectors."""
    if isinstance(value, str):
        return char(value)
    if isinstance(value, (list, tuple)):
        if value and all(isinstance(v, str) for v in value):
            return CellArray((len(value), 1), [char(v) for v in value])
        if all(isinstance(v, (int, float, np.number)) for v in value):
            return np.array([[float(v) for v in value]]) if value else np.zeros((0, 0))
    if isinstance(value, (bool, np.bool_)):
        return value
    if isinstance(value, int):
        return float(value)
    return value


_LABELS = {"title": "title", "xlabel": "xlabel", "ylabel": "ylabel", "zlabel": "zlabel", "subtitle": "subtitle"}
_AXES = frozenset(("subplot", "nexttile", "axes", "light", "camlight"))
_REPORT = {
    "line": "Color LineStyle LineWidth Marker MarkerSize XData YData DisplayName Visible Tag",
    "axes": "XLim YLim XScale YScale XTick YTick FontSize LineWidth Box Visible Title XLabel YLabel Children Tag",
    "figure": "Number Name Color Position Units Visible Children CurrentAxes Tag",
    "root": "ScreenSize CurrentFigure Children Units",
    "text": "String FontSize Color Interpreter",
}


def graphics_functions(plots):
    """The graphics helpers of generated code, bound to one session's figures."""
    root = Handle(plots, "root")
    storage = {}

    def gcf():
        return Handle(plots, "figure", plots._current())

    def gca():
        return plots._axes_handle()

    def groot():
        return root

    def resolve(value):
        """Handles for a handle, a figure number, 0 for the root, or an array of these."""
        if is_handle(value) or hasattr(value, "assign") and getattr(value, "_mscript_handle", False):
            return value
        if isinstance(value, CellArray) or isinstance(value, (list, tuple)):
            return HandleGroup([resolve(v) for v in np.ravel(value, order="F")])
        array = np.asarray(value)
        if array.dtype == object:
            return HandleGroup([resolve(v) for v in array.ravel(order="F") if v is not None])
        if array.dtype.kind not in "biuf" or _text(value) is not None:
            raise TypeError("A graphics handle is required")
        found = [root if n == 0 else Handle(plots, "figure", plots._lookup(int(n))) for n in array.ravel(order="F")]
        return found[0] if len(found) == 1 else HandleGroup(found)

    def owner(arguments, properties):
        """The figure and axes that a drawing command uses."""
        target = properties.get("Parent")
        if target is None and arguments and is_handle(arguments[0]) and len(arguments[0] if isinstance(
                arguments[0], HandleGroup) else (1,)):
            target = arguments[0][0] if isinstance(arguments[0], HandleGroup) else arguments[0]
        if isinstance(target, Handle) and target.kind in ("axes", "figure", "layout"):
            figure = target.figure
            return figure, target.axes if target.axes is not None else figure.panels.get(figure.panel), target
        return None, None, None

    def elements(figure):
        for axes in figure.panels.values():
            for side in (axes, axes.twin):
                if side is not None:
                    for item in side.items:
                        yield side, item

    def graphics(command, *arguments, **properties):
        """Run a graphics command and return the handle of what it made, or the value that it reports."""
        name = getattr(command, "__name__", "")
        figure, axes, target = owner(arguments, properties)
        known = None
        if name not in ("figure",) and (figure is not None or plots._figures):
            known = {id(item) for _, item in elements(figure or plots._current())}
        result = command(*arguments, **properties)
        if is_handle(result):
            return result
        if name == "figure":
            return gcf()
        if name == "tiledlayout":
            return Handle(plots, "layout", figure or plots._current())
        if figure is None:
            if result is not None and not plots._figures:
                return plain(result)
            figure = plots._current()
        if axes is None or name in _AXES:
            axes = plots._axes() if figure is plots._current() else figure.panels[figure.panel]
        if name in _AXES:
            return Handle(plots, "axes", figure, axes)
        if name in _LABELS:
            if target is not None and target.kind == "layout":
                return Handle(plots, "text", figure, None, None, "heading")
            base = plots._base_axes(figure, axes) if name != "ylabel" else axes
            return Handle(plots, "text", figure, base, None, _LABELS[name])
        if name == "sgtitle":
            return Handle(plots, "text", figure, None, None, "heading")
        if name in ("colorbar", "legend"):
            return Handle(plots, name, figure, plots._base_axes(figure, axes))
        if name == "annotation":
            return Handle(plots, "annotation", figure, None, figure.annotations[-1])
        if result is not None:
            return plain(result)
        drawn = [Handle(plots, "item", figure, a, item) for a, item in elements(figure)
                 if known is None or id(item) not in known]
        return drawn[0] if len(drawn) == 1 else HandleGroup(drawn)

    def graphics_call(command, count, *arguments, **properties):
        """Several outputs of a graphics command."""
        name = getattr(command, "__name__", "")
        if name in ("contour", "contourf", "contour3"):
            from .plot_types import _contour_matrix

            handle = graphics(command, *arguments, **properties)
            item = handle.items[0].item if isinstance(handle, HandleGroup) else handle.item
            return _contour_matrix(*item.args, item.options.get("levels")), handle
        if name == "plotyy":
            command(*arguments, **properties)
            figure = plots._current()
            left = figure.panels[figure.panel]
            sides = [Handle(plots, "axes", figure, a) for a in (left, left.twin)]
            lines = [HandleGroup([Handle(plots, "item", figure, a, i) for i in a.items]) for a in (left, left.twin)]
            lines = [g[0] if len(g) == 1 else g for g in lines]
            return (HandleGroup(sides), *lines)[:count]
        if name == "legend":
            handle = graphics(command, *arguments, **properties)
            items = HandleGroup([Handle(plots, "item", handle.figure, handle.axes, i) for i in handle.axes.items])
            return (handle, items, items, handle.get("String"))[:count]
        result = command(*arguments, **properties)
        if isinstance(result, (tuple, list)) and len(result) >= count:
            return tuple(result[:count])
        raise ValueError(f"{name} returns one value, but {count} were requested")

    # ------------------------------------------------------------ properties

    def pairs_of(arguments):
        result, values = [], list(arguments)
        while values:
            first = values.pop(0)
            if isinstance(first, (StructArray, dict)):
                record = first if isinstance(first, dict) else first._records.ravel(order="F")[0]
                result += list(record.items())
                continue
            if not values:
                raise ValueError("set needs property name and value pairs")
            value = values.pop(0)
            if isinstance(first, CellArray):
                names = [_text(n) for n in first.ravel(order="F")]
                result += list(zip(names, value.ravel(order="F") if isinstance(value, CellArray) else [value]))
                continue
            name = _text(first)
            if name is None:
                raise TypeError("Property names must be text")
            result.append((name, value))
        return result

    def graphics_set(handle, *arguments):
        target = resolve(handle)
        ignored = []
        changes = pairs_of(arguments)
        for name, value in changes:
            if target.assign(name, value) is False:
                ignored.append(name)
        if ignored:
            print(f"Warning: set ignored the unsupported properties {', '.join(ignored)}")

    def graphics_get(handle, name=None):
        target = resolve(handle)
        if name is None:
            names = _REPORT.get(target.get("Type"), "Type Visible Tag").split()
            return StructArray(tuple(names), CellArray((1, 1), [{n: plain(target.get(n)) for n in names}]))
        if isinstance(name, CellArray):
            names = [_text(n) for n in name.ravel(order="F")]
            return CellArray((1, len(names)), [plain(target.get(n)) for n in names])
        return plain(target.get(_text(name)))

    def ishandle(value, kind=None):
        def check(entry):
            if entry is None:
                return False
            if is_handle(entry) or hasattr(entry, "valid"):
                return bool(entry.valid()) and (kind is None or entry.get("Type") == _text(kind))
            array = np.asarray(entry)
            return bool(array.dtype.kind in "iuf" and array.size == 1
                        and (float(array.reshape(-1)[0]) in plots._figures or float(array.reshape(-1)[0]) == 0))

        if isinstance(value, HandleGroup):
            return np.array([[check(h) for h in value]]) if len(value) != 1 else check(value[0])
        array = np.asarray(value) if not is_handle(value) else None
        if array is not None and array.size != 1 and array.dtype.kind in "biufO":
            return np.array([check(v) for v in array.ravel()], dtype=bool).reshape(array.shape)
        return check(value)

    def findobj(*arguments):
        """Objects below the given handles (default: all figures) whose properties match."""
        values = list(arguments)
        starts = [root]
        if values and _text(values[0]) is None:
            found = resolve(values.pop(0))
            starts = list(found) if isinstance(found, HandleGroup) else [found]
        if values and _text(values[0]) == "flat":
            values.pop(0)
        wanted = []
        while values:
            name = _text(values.pop(0))
            if name in ("-depth",):
                values.pop(0)
            elif name == "-property":
                wanted.append((_text(values.pop(0)), None))
            elif name not in ("-and", "-or", "-not") and values:
                wanted.append((name, values.pop(0)))
        found = []

        def visit(handle):
            if all(matches(handle, *pair) for pair in wanted) and handle not in found:
                found.append(handle)
            if handle.kind in ("root", "figure", "axes"):
                for child in handle.get("Children"):
                    visit(child)

        for start in starts:
            visit(start)
        return found[0] if len(found) == 1 else HandleGroup(found)

    def matches(handle, name, value):
        try:
            current = plain(handle.get(name))
        except (AttributeError, ValueError):
            return False
        if value is None:
            return True
        first, second = _text(current), _text(value)
        if first is not None or second is not None:
            return first is not None and second is not None and first.casefold() == second.casefold()
        try:
            return bool(np.array_equal(current, value))
        except (TypeError, ValueError):
            return False

    def remove_object(*arguments):
        """``delete``: remove graphics objects, or files when the arguments are names."""
        if arguments and _text(arguments[0]) is not None:
            from .system_m40 import delete

            delete(*arguments)
            return
        for value in arguments:
            if value is None or np.size(value) == 0 and not is_handle(value):
                continue
            target = resolve(value) if not hasattr(value, "remove") else value
            target.remove()

    # ------------------------------------------------------------ files

    def print_(*arguments):
        """``print``: write the current or a given figure; options start with a hyphen."""
        figure, filename, kind, resolution = None, None, None, 150
        for value in arguments:
            text = _text(value)
            if text is None:
                figure = resolve(value)
                figure = figure.number()
            elif text.startswith("-d"):
                kind = text[2:].casefold()
            elif text.startswith("-r") and text[2:].isdigit():
                resolution = max(int(text[2:]), 72)
            elif text.startswith("-f") and text[2:].isdigit():
                figure = int(text[2:])
            elif not text.startswith("-"):
                filename = text
        if filename is None:
            print("Warning: print needs a file name; printing on paper is not available")
            return
        base = "".join(c for c in (kind or "") if not c.isdigit())
        suffix = {"jpeg": "jpg", "epsc": "eps", "pngn": "png", "tiffn": "tiff", "psc": "eps", "ps": "eps"}.get(base, base)
        known = ("png", "pdf", "svg", "jpg", "jpeg", "tif", "tiff", "eps")
        if kind is not None and suffix not in known:
            raise ValueError(f"print does not support the format {kind!r}; use png, pdf, svg, jpeg, tiff or eps")
        extension = os.path.splitext(filename)[1][1:].casefold()
        if extension not in known:
            filename += "." + (suffix or "pdf")
        plots._export(filename, figure, resolution, None, set(known))

    def save_figure(*arguments):
        """``saveas`` and ``savefig``; the binary figure format becomes a PNG image with a notice."""
        figure, texts = None, []
        for value in arguments:
            text = _text(value)
            if text is None:
                target = resolve(value)
                target = target[0] if isinstance(target, HandleGroup) else target
                figure = target.number()
            elif text != "compact":
                texts.append(text)
        if not texts:
            texts = ["Untitled.png"]
        filename, kind = texts[0], texts[1] if len(texts) > 1 else None
        stem, extension = os.path.splitext(filename)
        if (kind or extension[1:] or "fig").casefold() in ("fig", "m", "mfig"):
            print(f"Warning: the figure is saved as image {stem}.png because figure files cannot be written")
            filename, kind = stem + ".png", None
        plots.saveas(figure if figure is not None else plots._active, filename, kind)

    # ------------------------------------------------------------ data kept with objects

    def store(handle):
        target = resolve(handle)
        if target is root:
            return storage
        target.check()
        return target.data().setdefault("appdata", {})

    def setappdata(handle, name, value):
        store(handle)[_text(name)] = value

    def getappdata(handle, name=None):
        values = store(handle)
        if name is None:
            return StructArray(tuple(values), CellArray((1, 1), [dict(values)]))
        return values.get(_text(name), np.zeros((0, 0)))

    def isappdata(handle, name):
        return _text(name) in store(handle)

    def rmappdata(handle, name):
        store(handle).pop(_text(name), None)

    def guidata(handle, *value):
        target = resolve(handle)
        figure = target if target.kind in ("figure", "root") else Handle(plots, "figure", target.figure)
        if value:
            store(figure)["guidata"] = value[0]
            return None
        return store(figure).get("guidata", np.zeros((0, 0)))

    def default_colors(count=256):
        from .plot_types import DEFAULT_COLORMAP, ensure_colormap

        size = int(np.asarray(count).reshape(-1)[0])
        return np.asarray(ensure_colormap()[DEFAULT_COLORMAP](np.linspace(0, 1, size)))[:, :3] if size else \
            np.zeros((0, 3))

    def gobjects(*size):
        dims = [int(v) for value in size for v in np.ravel(value)] or [0]
        group = HandleGroup()
        group.items.extend([None] * int(np.prod(dims if len(dims) > 1 else dims * 2)))
        return group

    # ------------------------------------------------------------ commands that draw without outputs

    def autoplot(name, function, *arguments, **options):
        """A numerical command called as a statement: draw what it computes."""
        return _AUTOPLOTS[name](plots, function, *arguments, **options)

    return {"gca": gca, "gcf": gcf, "groot": groot, "graphics": graphics, "graphics_call": graphics_call,
            "graphics_set": graphics_set, "graphics_get": graphics_get, "ishandle": ishandle, "findobj": findobj,
            "remove_object": remove_object, "print": print_, "save_figure": save_figure, "setappdata": setappdata,
            "getappdata": getappdata, "isappdata": isappdata, "rmappdata": rmappdata, "guidata": guidata,
            "default_colors": default_colors, "gobjects": gobjects, "autoplot": autoplot}


# ---------------------------------------------------------------- automatic charts

def _options(arguments):
    """Arguments of a model command with text as Python text."""
    return [_text(a) if _text(a) is not None else a for a in arguments]


def _command(name):
    return lambda plots, function, *arguments, **options: getattr(plots, name)(*_options(arguments), **options)


def _surface(plots, function, *arguments, **options):
    result = function(*arguments, **({"return_grid": True} if function.__name__ == "peaks" else {}))
    plots.surf(*result[:3])
    if function.__name__ != "peaks":
        plots.axis("equal")


def _freqz(plots, function, *arguments, **options):
    h, w = function(*arguments, **options)[:2]
    rate = float(np.asarray(arguments[3]).reshape(-1)[0]) if len(arguments) > 3 and np.size(arguments[3]) == 1 else None
    plots.freqzplot(h, w, rate)


def _impz(plots, function, *arguments, **options):
    h, t = function(*arguments, **options)[:2]
    plots.stem(np.ravel(t), np.ravel(h), filled=True)
    plots.title("Impulse response")
    plots.xlabel("n (samples)")
    plots.ylabel("Amplitude")


def _spectrum(plots, function, *arguments, **options):
    power, frequency = function(*arguments, **options)[:2]
    with np.errstate(divide="ignore"):
        level = 10 * np.log10(np.asarray(power, dtype=float))
    level = level.reshape(np.size(frequency), -1)
    rate = len(arguments) > (4 if function.__name__ == "pwelch" else 3)
    x = np.ravel(frequency) if rate else np.ravel(frequency) / np.pi
    plots.plot(x, np.where(np.isfinite(level), level, np.nan))
    plots.grid("on")
    plots.title("Power spectral density")
    plots.xlabel("Frequency (Hz)" if rate else "Normalized frequency (\\times\\pi rad/sample)")
    plots.ylabel("Power/frequency (dB/Hz)" if rate else "Power/frequency (dB/(rad/sample))")


def _spectrogram(plots, function, *arguments, **options):
    texts = [_text(a) for a in arguments if _text(a) is not None]
    numbers = [a for a in arguments if _text(a) is None]
    s, f, t = function(*numbers, **options)[:3]
    with np.errstate(divide="ignore"):
        level = 20 * np.log10(np.maximum(np.abs(np.asarray(s)), 1e-12))
    f, t = np.ravel(f), np.ravel(t)
    if "yaxis" in texts:
        plots.imagesc(t, f, level)
        plots.axis("xy")
        plots.xlabel("Time (s)")
        plots.ylabel("Frequency (Hz)")
    else:
        plots.imagesc(f, t, level.T)
        plots.axis("xy")
        plots.xlabel("Frequency (Hz)")
        plots.ylabel("Time (s)")
    plots.colorbar()


def _imhist(plots, function, *arguments, **options):
    counts, levels = function(*arguments, **options)[:2]
    plots.bar(np.ravel(levels), np.ravel(counts), width=1.0)


def _ecdf(plots, function, *arguments, **options):
    f, x = function(*arguments, **options)[:2]
    plots.stairs(np.ravel(x), np.ravel(f))
    plots.xlabel("x")
    plots.ylabel("F(x)")


def _silhouette(plots, function, *arguments, **options):
    result = function(*arguments, **options)
    values = np.ravel(result[0] if isinstance(result, tuple) else result)
    groups = np.ravel(arguments[1])
    order = np.lexsort((values, groups))
    plots.barh(np.arange(1, values.size + 1), values[order], width=1.0)
    plots.xlabel("Silhouette value")
    plots.ylabel("Cluster")


def _findpeaks(plots, function, *arguments, **options):
    y = np.ravel(arguments[0])
    x = np.arange(1., y.size + 1)
    if len(arguments) > 1:
        x = np.ravel(arguments[1]) if np.size(arguments[1]) == y.size else np.arange(y.size) / float(
            np.ravel(arguments[1])[0])
    peaks, places = function(*arguments, **options, return_locs=True)
    plots.plot(x, y, np.ravel(places), np.ravel(peaks), "v")
    plots.grid("on")


_AUTOPLOTS = {
    "step": _command("stepplot"), "impulse": _command("impulseplot"), "bode": _command("bodeplot"),
    "margin": _command("marginplot"), "nyquist": _command("nyquistplot"), "pzmap": _command("pzplot"),
    "rlocus": _command("rlocusplot"), "lsim": _command("lsimplot"), "peaks": _surface, "sphere": _surface,
    "cylinder": _surface, "freqz": _freqz, "impz": _impz, "periodogram": _spectrum, "pwelch": _spectrum,
    "spectrogram": _spectrogram, "imhist": _imhist, "ecdf": _ecdf, "silhouette": _silhouette,
    "findpeaks": _findpeaks,
}
AUTOPLOTS = frozenset(_AUTOPLOTS)
