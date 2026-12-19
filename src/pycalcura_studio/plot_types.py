"""Numeric data and artist descriptions for standard graphics commands."""

import re
from dataclasses import dataclass, field

import numpy as np

from .catalog import _integer


# PyCalcura Studio's own look: the line color order and the default colormap are deliberately distinct from other
# products. LINE_COLORS cycles through lines and markers; DEFAULT_COLORMAP is a perceptually ordered
# plum-to-cream map registered with Matplotlib under the name "calcura".
LINE_COLORS = ("#2a6fdb", "#e4572e", "#17a398", "#f3a712", "#7a4fbf", "#c6427a", "#4a5568")
DEFAULT_COLORMAP = "calcura"
_COLORMAP_STOPS = ("#1d1135", "#4b1d5e", "#8a2a6b", "#c9476a", "#ec7f5f", "#f9b97c", "#fdf0c4")


def ensure_colormap():
    """Register the default "calcura" colormap with Matplotlib once and return the colormap registry."""
    from matplotlib import colormaps
    from matplotlib.colors import LinearSegmentedColormap

    if DEFAULT_COLORMAP not in colormaps:
        colormaps.register(LinearSegmentedColormap.from_list(DEFAULT_COLORMAP, _COLORMAP_STOPS, N=256))
    return colormaps


@dataclass
class Artist:
    method: str
    args: tuple
    options: dict = field(default_factory=dict)
    colormapped: bool = False
    visible: bool = True


def numeric(value, label="Plot data", *, complex_ok=False):
    data = np.asarray(value)
    if data.dtype.kind not in ("buifc" if complex_ok else "buif"):
        raise ValueError(f"{label} must be numeric" if complex_ok else f"{label} must be real")
    return data


def vector(value, label="Plot coordinates"):
    data = numeric(value, label)
    if data.ndim > 2 or data.ndim == 2 and 1 not in data.shape and data.shape != (0, 0):
        raise ValueError(f"{label} must be a scalar or vector")
    return data.astype(float, copy=True).reshape(-1)


def scalar(value, label, *, minimum=None, strict=False):
    data = numeric(value, label)
    if data.size != 1 or not np.isfinite(data.item()):
        raise ValueError(f"{label} must be a finite scalar")
    number = float(data.item())
    if minimum is not None and (number < minimum or strict and number == minimum):
        raise ValueError(f"{label} must be {'greater than' if strict else 'at least'} {minimum}")
    return number


def equal_vectors(*values):
    arrays = tuple(vector(value) for value in values)
    if any(a.size != arrays[0].size for a in arrays):
        raise ValueError("Plot vectors must have equal lengths")
    return arrays


def _columns(value):
    array = numeric(value, complex_ok=True)
    if array.ndim > 2:
        raise ValueError("Use real or complex vectors or matrices for line data")
    if array.ndim < 2 or 1 in array.shape or array.shape == (0, 0):
        return array.reshape(-1, 1)
    return array


def line_pairs(x_or_y, y=None):
    if y is None:
        for column in _columns(x_or_y).T:
            if np.iscomplexobj(column):
                yield vector(column.real), vector(column.imag)
            else:
                yield np.arange(1, column.size + 1, dtype=float), vector(column)
        return
    horizontal, vertical = _columns(x_or_y).real, _columns(y).real
    if horizontal.shape[1] == 1 and horizontal.shape[0] != vertical.shape[0]:
        if vertical.shape[1] == horizontal.shape[0] and vertical.shape[1] != 1:
            vertical = vertical.T
    if vertical.shape[1] == 1 and vertical.shape[0] != horizontal.shape[0]:
        if horizontal.shape[1] == vertical.shape[0] and horizontal.shape[1] != 1:
            horizontal = horizontal.T
    if (horizontal.shape[0] != vertical.shape[0]
            or horizontal.shape[1] != vertical.shape[1] and min(horizontal.shape[1], vertical.shape[1]) != 1):
        raise ValueError("Plot vectors must have equal lengths or compatible matrix dimensions")
    horizontal, vertical = np.broadcast_arrays(horizontal, vertical)
    for x, v in zip(horizontal.T, vertical.T):
        yield vector(x), vector(v)


_LINESTYLES = ("-", "--", ":", "-.", "none")
_MARKERS = "o+*.x_|sd^v><ph"
_COLOR_CODES = {
    "b": "#0000ff", "r": "#ff0000", "g": "#00ff00", "c": "#00ffff",
    "m": "#ff00ff", "y": "#ffff00", "k": "#000000", "w": "#ffffff",
}
_COLOR_NAMES = {"blue": "b", "red": "r", "green": "g", "cyan": "c",
                  "magenta": "m", "yellow": "y", "black": "k", "white": "w"}
_LINE_SPEC = re.compile(r"-\.|--|[-:]|[o+*.x_|sd\^v><phbgrcmykw]")


def color(value):
    """Resolve color names and validate RGB or standard color text."""
    from matplotlib.colors import to_rgba

    if isinstance(value, str):
        key = value.casefold()
        value = _COLOR_CODES.get(_COLOR_NAMES.get(key, key), value)
    return to_rgba(value)


_MARKER_NAMES = {"square": "s", "diamond": "d", "pentagram": "p", "hexagram": "h", "circle": "o", "point": ".",
                 "plus": "+", "star": "*", "asterisk": "*", "cross": "x"}


def line_style(spec=None, **properties):
    result = {}
    if spec is not None:
        if not isinstance(spec, str):
            raise ValueError("LineSpec must be a string")
        if spec.casefold() in _COLOR_NAMES:
            spec = _COLOR_NAMES[spec.casefold()]
        tokens = _LINE_SPEC.findall(spec)
        if "".join(tokens) != spec:
            raise ValueError(f"Invalid LineSpec {spec!r}")
        for token in tokens:
            if token in _COLOR_CODES:
                key, value = "color", _COLOR_CODES[token]
            elif token in _LINESTYLES:
                key, value = "linestyle", token
            else:
                key, value = "marker", token
            if key in result:
                raise ValueError(f"LineSpec repeats {key}")
            result[key] = value
        if "marker" in result and "linestyle" not in result:
            result["linestyle"] = "none"
    for key, value in properties.items():
        if key == "Color":
            result["color"] = color(value)
        elif key == "LineWidth":
            result["linewidth"] = scalar(value, key, minimum=0, strict=True)
        elif key == "MarkerSize":
            result["markersize"] = scalar(value, key, minimum=0)
        elif key == "LineStyle" and value in _LINESTYLES:
            result["linestyle"] = value
        elif key == "Marker" and isinstance(value, str) and (
                value in tuple(_MARKERS) or value == "none" or value in _MARKER_NAMES):
            result["marker"] = _MARKER_NAMES.get(value, value)
        elif key in ("MarkerFaceColor", "MarkerEdgeColor", "MarkerIndices"):
            from .plot_style_m41 import marker_options

            name, option = marker_options(key, value)
            if option is not None:
                result[name] = option
        elif key == "HandleVisibility" and value in ("on", "off", "callback"):
            if value == "off":
                result["label"] = "_hidden"
        elif key in ("Clipping", "Tag", "UserData", "AlignVertexCenters", "LineJoin", "ButtonDownFcn", "HitTest",
                     "PickableParts", "Alpha", "SeriesIndex"):
            continue  # accepted without an effect on the drawing
        elif key == "DisplayName" and isinstance(value, str):
            result["label"] = value
        else:
            raise ValueError(f"Unsupported line property or value: {key}")
    return result


def line_groups(x_or_y, y, extra, properties):
    args = [x_or_y, *(() if y is None else (y,)), *extra]
    if len(args) == 1 or len(args) == 2 and isinstance(args[1], str):
        style = line_style(args[1] if len(args) == 2 else None, **properties)
        return [(x, y, style) for x, y in line_pairs(args[0])]
    groups = []
    while args:
        if len(args) < 2 or isinstance(args[0], str) or isinstance(args[1], str):
            raise ValueError("Supply X, Y pairs with an optional LineSpec after each pair")
        x, v, *args = args
        spec = args.pop(0) if args and isinstance(args[0], str) else None
        style = line_style(spec, **properties)
        groups.extend((a, b, style) for a, b in line_pairs(x, v))
    return groups


def switched(state, current=False):
    if state is None:
        return not current
    if isinstance(state, str) and state.casefold() in ("on", "off"):
        return state.casefold() == "on"
    if isinstance(state, (bool, np.bool_)):
        return bool(state)
    raise ValueError("Use 'on', 'off' or a boolean")


def scatter_arguments(options):
    """Split size, color, 'filled' and LineSpec arguments of scatter commands, which may come in any usual form."""
    size, paint, filled, style, numbers = 36, None, False, {}, 0
    for option in options:
        if isinstance(option, str):
            key = option.casefold()
            if key == "filled":
                filled = True
            elif option == "":
                continue
            elif key in _COLOR_NAMES or key in _COLOR_CODES or key.startswith("#"):
                paint = option
            else:
                try:
                    style = line_style(option)
                except ValueError:
                    paint = option
                    color(option)
        elif option is None:
            numbers += 1
        elif isinstance(option, (bool, np.bool_)):
            filled = filled or bool(option)
        elif numbers == 0:
            size, numbers = (36 if np.size(option) == 0 else option), 1
        else:
            paint = None if np.size(option) == 0 else option
    return size, style.get("color", paint), filled, style.get("marker")


def _scatter_style(size, c, filled, length, name):
    sizes = vector(size, "Marker size")
    if sizes.size not in (1, length) or np.any(~np.isfinite(sizes) | (sizes < 0)):
        raise ValueError("Marker sizes must be finite, nonnegative and scalar or one per point")
    if filled == "filled":
        filled = True
    if not isinstance(filled, (bool, np.bool_)):
        raise ValueError("filled must be true, false or 'filled'")
    if not isinstance(name, str):
        raise ValueError("DisplayName must be text")
    options = {"s": sizes[0] if sizes.size == 1 else sizes, "label": name or None}
    mapped = False
    if c is None or isinstance(c, str):
        if c is not None:
            options["color"] = color(c)
        else:
            options["_auto"] = True
        if not filled:
            options["facecolors"] = "none"
            options["edgecolors"] = options.pop("color", LINE_COLORS[0])
    else:
        data = numeric(c, "Marker colors").astype(float, copy=True)
        if not np.isfinite(data).all():
            raise ValueError("Marker colors must be finite")
        if data.shape in ((1, 3), (length, 3)) or data.shape == (3,) and length != 3:
            if np.any((data < 0) | (data > 1)):
                raise ValueError("RGB colors must lie between zero and one")
            if filled:
                options["color"] = data.reshape(-1, 3)
            else:
                options.update(facecolors="none", edgecolors=data.reshape(-1, 3))
        elif data.size == length and (data.ndim == 1 or data.ndim == 2 and 1 in data.shape):
            options["c"] = data.ravel()
            options["_open"] = not filled
            mapped = True
        else:
            raise ValueError("Supply one RGB color, RGB rows or one color value per point")
    return options, mapped


def _surface_data(arguments):
    if len(arguments) not in (1, 3):
        raise ValueError("Supply Z or X, Y, Z")
    z = numeric(arguments[-1], "Z").astype(float, copy=True)
    if z.ndim != 2 or min(z.shape) < 2:
        raise ValueError("Z must be a matrix with at least two rows and two columns")
    if len(arguments) == 1:
        x, y = np.meshgrid(np.arange(1, z.shape[1] + 1), np.arange(1, z.shape[0] + 1))
    else:
        x, y = (numeric(a, name).astype(float, copy=True) for a, name in zip(arguments, ("X", "Y")))
        if x.shape != z.shape or y.shape != z.shape:
            if x.ndim > 2 or y.ndim > 2 or x.size != z.shape[1] or y.size != z.shape[0]:
                raise ValueError("X and Y must match Z or define its column and row coordinates")
            x, y = np.meshgrid(vector(x), vector(y))
        if not np.isfinite(x).all() or not np.isfinite(y).all():
            raise ValueError("X and Y coordinates must be finite")
    return x, y, z


def _grid_centers(value, length):
    centers = vector(value, "Image coordinates")
    if centers.size not in (2, length) or not centers.size or not np.isfinite(centers).all():
        raise ValueError("Use image coordinate endpoints or one center per pixel")
    if length == 1:
        if centers[0] != centers[-1]:
            raise ValueError("A single pixel requires a single coordinate")
        return centers[0] - 0.5, centers[0] + 0.5
    step = (centers[-1] - centers[0]) / (length - 1)
    if not step:
        raise ValueError("Image endpoints must be distinct")
    return centers[0] - step / 2, centers[-1] + step / 2


class PlotTypes:
    """Chart constructors bound by PlotStore to the current axes."""

    def _scatter(self, points, s, c, filled, more, name, properties, spatial):
        from .plot_style_m41 import style_items

        size, paint, full, marker = scatter_arguments((s, c, filled, *more))
        options, mapped = _scatter_style(size, paint, full, points[0].size, name)
        if marker not in (None, "none"):
            options["marker"] = marker
            if marker == "." and options.get("facecolors") == "none":
                options["facecolors"] = options["edgecolors"]
        if {"MarkerFaceColor", "MarkerEdgeColor", "Color", "CData"} & properties.keys():
            options.pop("_auto", None)
        self._add(style_items([Artist("scatter", points, options, mapped)], properties), spatial=spatial)

    def scatter(self, x, y, s=36, c=None, filled=False, *more, DisplayName="", **properties):
        """Plot paired vectors with optional marker areas and colors.

        Further arguments may be 'filled' and a marker such as 'x' or 'r*'. Accepts MarkerFaceColor,
        MarkerEdgeColor, MarkerFaceAlpha, LineWidth and Marker.

        Example: scatter([1, 2, 3], [4, 2, 5], 48, 'blue', 'filled')
        """
        from .plots import _plain_dates

        (x, y), dates = _plain_dates((x, y))
        self._scatter(equal_vectors(*_paired(x, y)), s, c, filled, more, DisplayName, properties, False)
        for dim in dates:
            self._shared_axes().date_ticks.setdefault(dim, "auto")

    def scatter3(self, x, y, z, s=36, c=None, filled=False, *more, DisplayName="", **properties):
        """Plot spatial points with optional marker areas and colors.

        Accepts the same marker arguments and properties as scatter.

        Example: scatter3([1, 2, 3], [0, 2, 0], [2, 5, 1], 48, 'blue', 'filled')
        """
        self._scatter(equal_vectors(*_paired(x, y, z)), s, c, filled, more, DisplayName, properties, True)

    def plot3(self, x, y, z, LineSpec=None, *more, **properties):
        """Plot real vectors or matrix columns as spatial lines, with optional line styling.

        Several X, Y, Z groups may follow each other, each with its own LineSpec.

        Example: t = linspace(0, 8, 120); plot3(cos(t), sin(t), t, '--b')
        """
        args = [x, y, z, *(() if LineSpec is None and not more else (LineSpec,)), *more]
        items = []
        while args:
            if len(args) < 3 or any(isinstance(a, str) for a in args[:3]):
                raise ValueError("Supply X, Y, Z groups with an optional LineSpec after each group")
            points = [numeric(a).astype(float) for a in args[:3]]
            del args[:3]
            spec = args.pop(0) if args and (args[0] is None or isinstance(args[0], str)) else None
            style = line_style(spec, **properties)
            if any(p.ndim == 2 and 1 not in p.shape for p in points):
                count = next(p.shape[0] for p in points if p.ndim == 2 and 1 not in p.shape)
                points = [p if p.ndim == 2 and 1 not in p.shape else p.reshape(-1, 1) for p in points]
                if any(p.shape[0] != count for p in points):
                    raise ValueError("Plot vectors must have equal lengths")
                columns = np.broadcast_arrays(*points)
                items += [Artist("plot", tuple(c[:, k].copy() for c in columns), dict(style))
                          for k in range(columns[0].shape[1])]
            else:
                items.append(Artist("plot", equal_vectors(*points), style))
        self._add(items, spatial=True)

    def _bars(self, arguments, width, properties, horizontal):
        from .plot_style_m41 import style_items

        args, layout, paint = list(arguments), "grouped", None
        texts = [a for a in args if isinstance(a, str)]
        args = [a for a in args if not isinstance(a, str)]
        for option in texts:
            if option in ("grouped", "stacked", "hist", "histc"):
                layout = option
            else:
                paint = color(option)
        names = None
        if len(args) > 1:
            args[0], names = _categories(args[0])
        if len(args) > 1 and np.size(args[-1]) == 1 and (len(args) == 3 or np.size(args[0]) > 1):
            width = args.pop()
        if len(args) not in (1, 2):
            raise ValueError("Use bar(y), bar(x, y) or bar(x, y, width)")
        base = scalar(properties.pop("BaseValue", 0), "BaseValue")
        width = properties.pop("BarWidth", width)
        layout = properties.pop("BarLayout", layout)
        if str(properties.pop("Horizontal", "off")).casefold() in ("on", "true", "1"):
            horizontal = True
        if len(args) == 2 and np.size(args[0]) == 1 and np.ndim(args[1]) == 2 and np.shape(args[1])[0] == 1:
            args[1] = np.asarray(args[1])  # one group of several bars
            position = float(np.ravel(args[0])[0])
            pairs = [(np.array([position]), np.array([float(v)])) for v in args[1].ravel()]
        else:
            pairs = list(line_pairs(*args))
        proportion = 1.0 if layout in ("hist", "histc") else scalar(width, "Bar width", minimum=0, strict=True)
        stacked = layout == "stacked"
        groups = 1 if stacked else len(pairs)
        above = below = 0.0
        items = []
        for i, (x, data) in enumerate(pairs):
            ordered = np.sort(x)
            if not np.isfinite(x).all() or np.any(np.diff(ordered) == 0):
                raise ValueError("Bar positions must be finite and distinct")
            spacing = float(np.min(np.diff(ordered))) if x.size > 1 else 1.
            step = spacing * proportion / groups
            centered = x if stacked else x + step * (i - (groups - 1) / 2)
            if layout == "histc":
                centered = centered + spacing / 2
            name, dimension = ("barh", "height") if horizontal else ("bar", "width")
            options = {dimension: step}
            if stacked:
                values = np.nan_to_num(data)
                start = np.where(values >= 0, above, below) + base
                above, below = above + np.maximum(values, 0), below + np.minimum(values, 0)
                options["left" if horizontal else "bottom"] = start
            elif base:
                data = data - base
                options["left" if horizontal else "bottom"] = base
            if paint is not None:
                options["facecolor"] = paint
            items.append(Artist(name, (centered, data), options))
        if str(properties.get("FaceColor", "")) == "flat" and "CData" not in properties:
            properties = {k: v for k, v in properties.items() if k != "FaceColor"}
        labels = properties.pop("DisplayName", None)
        if labels is not None:
            for item, label in zip(items, [labels] * len(items) if isinstance(labels, str) else labels):
                item.options["label"] = str(label)
        self._add(style_items(items, properties))
        if names is not None:
            axes, dim = self._shared_axes(), 1 if horizontal else 0
            axes.ticks[dim] = tuple(float(v) for v in range(1, len(names) + 1))
            axes.ticklabels[dim] = tuple(names)
            axes.chart, axes.chart_ticks = "bar", True

    def bar(self, x_or_y, y=None, *options, width=0.8, **properties):
        """Draw vertical bars, grouping matrix columns at each position.

        Options are a bar width, 'stacked', and a color; accepts FaceColor, EdgeColor, FaceAlpha,
        LineWidth, BarWidth, BaseValue and DisplayName. Names instead of x values label the bars.

        Example: bar([1, 2, 3], [[3, 4], [2, 1], [5, 6]])
        """
        self._bars([x_or_y, *(() if y is None else (y,)), *options], width, properties, False)

    def barh(self, x_or_y, y=None, *options, width=0.8, **properties):
        """Draw horizontal bars, grouping matrix columns at each position.

        Accepts the same options and properties as bar.

        Example: barh([4, 2, 5])
        """
        self._bars([x_or_y, *(() if y is None else (y,)), *options], width, properties, True)

    def histogram(self, data, bins="auto", *, Normalization="count", BinWidth=None, BinEdges=None, NumBins=None,
                  BinLimits=None, DisplayStyle="bar", Orientation="vertical", BinMethod=None, **properties):
        """Plot a histogram with a bin count, explicit edges or automatic bins.

        Use count, probability, percentage, pdf, countdensity, cumcount or cdf. BinWidth, BinLimits,
        DisplayStyle='stairs' and the bar properties FaceColor, EdgeColor and FaceAlpha are optional.
        Texts and categories are counted by name.

        Example: histogram([1, 1, 2, 3, 5, 5], 4, Normalization='probability')
        """
        from .plot_style_m41 import style_items

        positions, names = _categories(data)
        if names is not None:
            counts = np.bincount(np.asarray(positions, dtype=int), minlength=len(names) + 1)[1:].astype(float)
            if Normalization in ("probability", "pdf", "percentage"):
                counts *= (100 if Normalization == "percentage" else 1) / max(counts.sum(), 1)
            self._bars([tuple(names), counts], 0.9, properties, Orientation == "horizontal")
            return
        values = numeric(data).astype(float, copy=False).ravel()
        total = values.size
        values = values[np.isfinite(values)]
        bins = BinEdges if BinEdges is not None else NumBins if NumBins is not None else bins
        if BinLimits is not None:
            low, high = vector(BinLimits, "BinLimits")
            values = values[(values >= low) & (values <= high)]
        if BinWidth is not None:
            step = scalar(BinWidth, "BinWidth", minimum=0, strict=True)
            low, high = (low, high) if BinLimits is not None else (
                (values.min(), values.max()) if values.size else (0., 1.))
            start = low if BinLimits is not None else np.floor(low / step) * step
            bins = start + step * np.arange(max(1, int(np.ceil((high - start) / step - 1e-9))) + 1)
            if bins[-1] <= high and BinLimits is None:
                bins = np.append(bins, bins[-1] + step)
        if not isinstance(bins, str):
            given = numeric(bins, "Bins")
            bins = _integer(scalar(given, "Bin count"), 1, "Bin count") if given.size == 1 else vector(given)
            if isinstance(bins, np.ndarray) and (bins.size < 2 or np.isnan(bins).any() or np.any(np.diff(bins) <= 0)):
                raise ValueError("Bin edges must be finite and strictly increasing")
            if isinstance(bins, np.ndarray) and np.isinf(bins).any():
                inner = bins[np.isfinite(bins)]
                step = float(np.min(np.diff(inner))) if inner.size > 1 else 1.0
                bins = bins.copy()
                bins[0] = min(inner[0] - step, values.min(initial=inner[0])) if np.isinf(bins[0]) else bins[0]
                bins[-1] = max(inner[-1] + step, values.max(initial=inner[-1])) if np.isinf(bins[-1]) else bins[-1]
        counts, edges = np.histogram(values, bins, range=None if BinLimits is None else (low, high))
        if Normalization not in ("count", "probability", "percentage", "pdf", "countdensity", "cumcount", "cdf"):
            raise ValueError("Unsupported histogram normalization")
        if Normalization in ("cumcount", "cdf"):
            counts = counts.cumsum()
        if total and Normalization in ("probability", "percentage", "pdf", "cdf"):
            counts = counts / total
            if Normalization == "percentage":
                counts *= 100
        if Normalization in ("pdf", "countdensity"):
            counts = counts / np.diff(edges)
        options = {"fill": DisplayStyle != "stairs", "alpha": 0.8}
        if Orientation == "horizontal":
            options["orientation"] = "horizontal"
        self._add(style_items([Artist("stairs", (counts, edges), options)], properties))

    def stairs(self, x_or_y, y=None, LineSpec=None, **properties):
        """Draw a right-continuous stairstep plot from vectors or matrix columns.

        Example: stairs([0, 1, 3], [0, 2, 1], '--r')
        """
        if isinstance(y, str) and LineSpec is None:
            y, LineSpec = None, y
        style = line_style(LineSpec, **properties)
        self._add([Artist("step", (x, v), {"where": "post", **style}) for x, v in line_pairs(x_or_y, y)])

    def stem(self, x_or_y, y=None, *options, filled=False, BaseValue=0, **properties):
        """Draw discrete samples as stems from zero, with optional filled markers.

        Options are 'filled' and a LineSpec; accepts the properties of plot and BaseValue.

        Example: stem([1, 2, 4], [0, 3, 2], filled=True)
        """
        if isinstance(y, str):
            y, options = None, (y, *options)
        spec = None
        for option in options:
            if option == "filled":
                filled = True
            else:
                spec = option
        if not isinstance(filled, (bool, np.bool_)):
            raise ValueError("filled must be a boolean")
        style = line_style(spec, **properties)
        if style.get("linestyle") == "none" and "LineStyle" not in properties:
            del style["linestyle"]
        self._add([Artist("stem", (x, v), {"basefmt": "gray", "_filled": bool(filled), **style,
                                           **({"bottom": scalar(BaseValue, "BaseValue")} if BaseValue else {})})
                   for x, v in line_pairs(x_or_y, y)])

    def errorbar(self, x_or_y, y_or_error, error=None, positive=None, *more, LineSpec=None, CapSize=3, **properties):
        """Plot symmetric or asymmetric vertical errors around data points.

        Use errorbar(y, e), errorbar(x, y, e), or errorbar(x, y, lo, hi), followed by 'horizontal' or
        'both' for other directions and by a LineSpec.

        Example: errorbar([1, 2, 3], [4, 5, 3], [0.3, 0.4, 0.2], LineSpec='o-')
        """
        args = [a for a in (x_or_y, y_or_error, error, positive, *more) if a is not None]
        direction = "vertical"
        while args and isinstance(args[-1], str):
            word = args.pop()
            if word in ("horizontal", "vertical", "both"):
                direction = word
            else:
                LineSpec = word
        if len(args) == 2:
            v, lower = vector(args[0]), vector(args[1], "Error sizes")
            x, upper = np.arange(1, v.size + 1), lower
            sizes = [lower]
        elif len(args) in (3, 4, 6):
            x, v = equal_vectors(args[0], args[1])
            sizes = [vector(a, "Error sizes") for a in args[2:]]
        else:
            raise ValueError("Use errorbar(y, e), errorbar(x, y, e) or errorbar(x, y, lo, hi)")
        if any(e.size not in (0, 1, v.size) or np.any(e < 0) for e in sizes):
            raise ValueError("Supply nonnegative scalar or per-point error sizes")
        sizes = [np.broadcast_to(e if e.size else np.zeros(1), v.shape) for e in sizes]
        extents = [sizes[0] if len(sizes) == 1 else np.vstack(sizes[:2])]
        extents.append(np.vstack(sizes[2:]) if len(sizes) == 4 else extents[0])
        options = {"capsize": scalar(CapSize, "CapSize", minimum=0), **line_style(LineSpec, **properties)}
        if direction in ("vertical", "both") or len(sizes) == 4:
            options["yerr"] = extents[0]
        if direction in ("horizontal", "both") or len(sizes) == 4:
            options["xerr"] = extents[1]
        self._add([Artist("errorbar", (x, v), options)])

    def area(self, x_or_y, y=None, base=None, *, BaseValue=0, **properties):
        """Fill to a baseline for vectors or stack the columns of a matrix.

        Accepts FaceColor, FaceAlpha, EdgeColor, LineWidth and DisplayName.

        Example: area([1, 2, 4], [[1, 2], [3, 1], [2, 1]])
        """
        from .plot_style_m41 import style_items

        if y is not None and base is None and np.size(y) == 1 and np.size(x_or_y) > 1:
            y, base = None, y
        base = scalar(BaseValue if base is None else base, "BaseValue")
        pairs = list(line_pairs(x_or_y, y))
        if pairs and any(not np.array_equal(pairs[0][0], x, equal_nan=True) for x, _ in pairs):
            raise ValueError("Stacked areas require common x coordinates")
        items = []
        for x, v in pairs:
            upper = base + v
            items.append(Artist("fill_between", (x, base, upper)))
            base = upper
        self._add(style_items(items, properties))

    @staticmethod
    def _surface_items(method, coordinates, properties, options=None):
        """Surface elements for Z, (Z, C), (X, Y, Z) or (X, Y, Z, C) with appearance properties."""
        from .plot_style_m41 import style_items

        args, colors = list(coordinates), None
        if args and isinstance(args[-1], str):
            args.pop()
        if len(args) in (2, 4):
            colors = args.pop()
        item = Artist(method, _surface_data(args), dict(options or {}), colormapped=method == "plot_surface")
        if colors is not None:
            if method == "plot_surface":
                style_items([item], {"CData": colors})
        properties = {k: v for k, v in properties.items() if not (k == "CData" and method != "plot_surface")}
        return style_items([item], properties)

    def surf(self, *coordinates, **properties):
        """Draw a colored 3-D surface from Z or from X, Y, Z, with optional color data C as last argument.

        Accepts EdgeColor, FaceColor, FaceAlpha, LineStyle and LineWidth.

        Example: surf(peaks(25))
        """
        self._add(self._surface_items("plot_surface", coordinates, properties), spatial=True)

    def mesh(self, *coordinates, **properties):
        """Draw a wireframe surface from Z or from X, Y, Z.

        Accepts EdgeColor, LineWidth and LineStyle.

        Example: mesh(peaks(20))
        """
        self._add(self._surface_items("plot_wireframe", coordinates, properties, {"linewidth": 0.65}), spatial=True)

    def _contours(self, arguments, levels, filled, properties, nargout):
        from .plot_style_m41 import split_style, style_items

        arguments, spec = split_style(arguments)
        if len(arguments) in (2, 4) and levels is None:
            *arguments, levels = arguments
        levels = properties.pop("LevelList", levels)
        step = properties.pop("LevelStep", None)
        opts = {}
        data = _surface_data(arguments)
        if step is not None:
            step = scalar(step, "LevelStep", minimum=0, strict=True)
            low, high = np.nanmin(data[2]), np.nanmax(data[2])
            levels = np.arange(np.ceil(low / step), np.floor(high / step) + 1) * step
        if levels is not None and np.size(levels):
            if np.ndim(levels) == 0 or np.shape(levels) in ((1, 1), (1,)):
                opts["levels"] = _integer(scalar(levels, "Level count"), 1, "Level count")
            else:
                values = vector(levels, "Contour levels")
                if values.size == 2 and values[0] == values[1] and not filled:
                    values = values[:1]
                if (values.size < (2 if filled else 1) or not np.isfinite(values).all()
                        or np.any(np.diff(values) <= 0)):
                    raise ValueError("Contour levels must be finite and strictly increasing")
                opts["levels"] = values
        item = Artist("contourf" if filled else "contour", data, opts, True)
        style = line_style(spec)
        given = {name: style[key] for key, name in (("color", "LineColor"), ("linestyle", "LineStyle")) if key in style}
        fill = str(properties.pop("Fill", "")).casefold()
        if fill == "on":
            item.method = "contourf"
        if filled and (style.get("color") or "LineColor" in properties or "EdgeColor" in properties):
            edge = style.get("color", properties.pop("LineColor", properties.pop("EdgeColor", None)))
            if not (isinstance(edge, str) and edge == "none"):
                opts["_lines"] = color(edge)
            given = {}
        self._add(style_items([item], {**given, **properties}))
        if nargout:
            return _contour_matrix(*data, opts.get("levels"))
        return None

    def contour(self, *coordinates, levels=None, nargout=0, **properties):
        """Draw contour lines for Z or X, Y, Z with optional levels.

        A level count or list and a LineSpec may follow the data; accepts LineColor, LineWidth and
        ShowText='on'. With nargout=1 the contour matrix is returned.

        Example: contour(peaks(25), levels=[-2, 0, 2])
        """
        return self._contours(coordinates, levels, False, properties, nargout)

    def contourf(self, *coordinates, levels=None, nargout=0, **properties):
        """Fill the bands between contour levels in a gridded surface.

        Accepts the same arguments as contour; LineColor adds lines between the bands.

        Example: contourf(peaks(25), 10)
        """
        return self._contours(coordinates, levels, True, properties, nargout)

    def imagesc(self, *coordinates, limits=None, **properties):
        """Display a matrix with scaled colors and optional pixel coordinates.

        Use imagesc(C), imagesc(C, limits), imagesc(x, y, C), or imagesc(x, y, C, limits).

        Example: imagesc([[0, 1], [2, 3]]); colorbar()
        """
        from .plot_style_m41 import style_items

        if len(coordinates) in (2, 4) and limits is None:
            coordinates, limits = coordinates[:-1], coordinates[-1]
        place = properties.pop("XData", None), properties.pop("YData", None)
        coordinates = coordinates or (properties.pop("CData", None),)
        if len(coordinates) == 1 and None not in [p if p is None else 0 for p in place]:
            coordinates = (*place, *coordinates)
        if len(coordinates) not in (1, 3):
            raise ValueError("Supply C or x, y, C")
        if np.ndim(coordinates[-1]) == 3:
            self.image(*coordinates)
            return
        data = np.atleast_2d(numeric(coordinates[-1], "Image data")).astype(float, copy=True)
        if data.ndim != 2 or not data.size:
            raise ValueError("Image data must be a nonempty matrix")
        rows, columns = data.shape
        x = (0.5, columns + 0.5) if len(coordinates) == 1 else _grid_centers(_ends(coordinates[0]), columns)
        y = (0.5, rows + 0.5) if len(coordinates) == 1 else _grid_centers(_ends(coordinates[1]), rows)
        options = {"origin": "upper", "extent": (*x, y[1], y[0]), "aspect": "auto", "interpolation": "nearest"}
        if limits is not None:
            bounds = vector(limits, "Color limits")
            if bounds.size != 2 or not np.isfinite(bounds).all() or bounds[0] >= bounds[1]:
                raise ValueError("Color limits must be two finite increasing values")
            options.update(vmin=bounds[0], vmax=bounds[1])
        self._add(style_items([Artist("imshow", (data,), options, True)], properties))


def _ends(value):
    """Pixel-center coordinates reduced to their end points, also from a coordinate grid."""
    data = numeric(value, "Image coordinates").astype(float)
    if data.ndim == 2 and 1 not in data.shape and data.size:
        data = data[0] if data[0, 0] != data[0, -1] else data[:, 0]
    flat = data.ravel()
    return flat if flat.size <= 2 else flat[[0, -1]]


def _paired(*coordinates):
    """Coordinates of equal size as vectors; matrices contribute their elements in column order."""
    arrays = [numeric(c) for c in coordinates]
    if any(a.ndim > 1 and 1 not in a.shape for a in arrays) and len({a.shape for a in arrays}) == 1:
        return [a.ravel(order="F") for a in arrays]
    return arrays


def _categories(value):
    """(positions from 1, names) of category or text data, or (value, None) for numbers."""
    from .container_types_m26 import CellArray

    if isinstance(value, dict) and value.get("type") == "categorical":
        codes = np.asarray(value["codes"]).ravel()
        return codes[codes > 0].astype(float), [str(n) for n in value["categories"]]
    if isinstance(value, CellArray):
        from .plots import _plain_text

        value = _plain_text(value)
    if isinstance(value, (tuple, list)) and value and all(isinstance(v, str) for v in value):
        names = list(dict.fromkeys(value))
        return np.array([names.index(v) + 1.0 for v in value]), names
    if isinstance(value, np.ndarray) and value.dtype.kind == "U":
        return _categories(value.ravel(order="F").tolist())
    return value, None


def _contour_matrix(x, y, z, levels=None):
    """Contour lines as a two-row matrix: a column [level; count] followed by the points of each line."""
    from matplotlib.ticker import MaxNLocator

    from contourpy import contour_generator

    if levels is None or np.ndim(levels) == 0:
        count = 7 if levels is None else int(levels)
        low, high = float(np.nanmin(z)), float(np.nanmax(z))
        levels = [v for v in MaxNLocator(count + 1).tick_values(low, high) if low < v < high]
    generator = contour_generator(x, y, np.ma.masked_invalid(z))
    columns = []
    for level in np.atleast_1d(levels):
        for line in generator.lines(float(level)):
            columns += [np.array([[float(level)], [float(len(line))]]), np.asarray(line, dtype=float).T]
    return np.concatenate(columns, axis=1) if columns else np.zeros((2, 0))
