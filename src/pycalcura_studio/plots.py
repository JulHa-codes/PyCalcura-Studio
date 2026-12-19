"""Figure state, screen-sized previews, and headless PNG rendering."""

from dataclasses import dataclass, field
from functools import wraps
from math import isfinite
from pathlib import Path

import numpy as np

from .catalog import _integer
from .plot_charts_m41 import PlotCharts
from .plot_edit import PlotEditing
from .plot_extras import PlotExtras
from .plot_handles_m41 import Handle, HandleGroup, is_handle, label_style
from .plot_layout import PlotLayout
from .plot_state_m41 import PlotState
from .plot_text_m41 import joined
from .plot_types import Artist, PlotTypes, line_groups, line_style, scalar, switched


@dataclass
class _Series:
    x: np.ndarray
    y: np.ndarray
    finite: np.ndarray
    bounds: tuple[float, float, float, float] | None
    direction: int
    style: dict
    visible: bool = True


@dataclass
class _Axes:
    title: str = ""
    xlabel: str = ""
    ylabel: str = ""
    zlabel: str = ""
    holding: bool = False
    items: list = field(default_factory=list)
    spatial: bool = False
    scales: tuple[str, str] = ("linear", "linear")
    limits: dict = field(default_factory=dict)
    grid: bool | None = None
    minor_grid: bool = False
    visible: bool = True
    tight: bool = False
    aspect: str | None = None
    legend: tuple | None = None
    legend_location: str = "best"
    colorbar: bool = False
    cmap: str | np.ndarray | None = None
    view: tuple | None = None
    ticks: dict = field(default_factory=dict)
    ticklabels: dict = field(default_factory=dict)
    tickangle: dict = field(default_factory=dict)
    box: bool = True
    polar: bool = False
    shading: str | None = None
    chart: str | None = None
    chart_ticks: bool = False
    chart_limits: bool = False
    subtitle: str = ""
    clim: tuple | None = None
    colors: tuple | None = None
    fontsize: float | None = None
    fontname: str | None = None
    linewidth: float | None = None
    twin: object = None                 # axes of the right y-axis
    side: str = "left"
    reversed: frozenset = frozenset()   # dimensions that run backwards
    cell: tuple | None = None           # grid rows, columns and zero-based row and column ranges
    position: tuple | None = None       # free position in figure fractions
    links: dict = field(default_factory=dict)
    data_aspect: tuple | None = None
    box_aspect: tuple | None = None
    ruler_colors: dict = field(default_factory=dict)
    axis_location: dict = field(default_factory=dict)
    background: tuple | None = None
    label_style: dict = field(default_factory=dict)
    tickformat: dict = field(default_factory=dict)
    date_ticks: dict = field(default_factory=dict)
    light: tuple | None = None          # azimuth and elevation in degrees
    lighting: bool = True
    material: float = 0.7
    hidden: bool = False
    colorbar_label: str = ""
    colorbar_options: dict = field(default_factory=dict)
    legend_options: dict = field(default_factory=dict)


# Settings that only the raster renderer draws, with their inactive values.
_RICH_FIELDS = {name: value for name, value in vars(_Axes()).items() if name in (
    "subtitle", "clim", "colors", "fontsize", "fontname", "linewidth", "twin", "reversed", "cell", "position",
    "data_aspect", "box_aspect", "ruler_colors", "axis_location", "background", "label_style", "tickformat",
    "date_ticks", "minor_grid", "tight", "aspect", "legend", "colorbar", "cmap", "ticks", "ticklabels", "tickangle")}


@dataclass
class _Figure:
    revision: int
    layout: tuple[int, int] = (1, 1)
    tiled: bool = False
    panel: int | None = 1
    panels: dict = field(default_factory=lambda: {1: _Axes()})
    heading: str = ""
    heading_x: str = ""
    heading_y: str = ""
    flow: str | None = None             # growing tiled layout: "flow", "vertical" or "horizontal"
    annotations: list = field(default_factory=list)
    background: tuple | None = None
    cmap: str | np.ndarray | None = None
    defaults: dict = field(default_factory=dict)


def _series(x, y, style):
    finite = np.isfinite(x) & np.isfinite(y)
    bounds = None
    if finite.any():
        bounds = (
            float(np.min(x, where=finite, initial=np.inf)),
            float(np.max(x, where=finite, initial=-np.inf)),
            float(np.min(y, where=finite, initial=np.inf)),
            float(np.max(y, where=finite, initial=-np.inf)),
        )
    direction = 0
    if np.all(x[:-1] <= x[1:]):
        direction = 1
    elif np.all(x[:-1] >= x[1:]):
        direction = -1
    return _Series(x, y, finite, bounds, direction, style)


def _axis_limits(lo, hi):
    if lo != hi:
        return lo, hi
    padding = max(0.5, abs(lo) * 0.05)
    lower, upper = lo - padding, hi + padding
    return lower if isfinite(lower) else lo, upper if isfinite(upper) else hi


def _bounds(series):
    available = [line.bounds for line in series if line.bounds is not None]
    if not available:
        return 0.0, 1.0, 0.0, 1.0
    xmin, xmax, ymin, ymax = zip(*available)
    return (*_axis_limits(min(xmin), max(xmax)), *_axis_limits(min(ymin), max(ymax)))


def _visible(series, lo, hi):
    """Include adjacent endpoints so the renderer can clip intersecting segments."""
    x, y, finite = series.x, series.y, series.finite
    if series.bounds is None or hi < series.bounds[0] or lo > series.bounds[1]:
        return x[:0], y[:0], finite[:0]
    if lo <= series.bounds[0] and hi >= series.bounds[1]:
        return x, y, finite
    if series.direction:
        ascending = x[::series.direction]
        left = max(0, int(np.searchsorted(ascending, lo, side="left")) - 1)
        right = min(x.size, int(np.searchsorted(ascending, hi, side="right")) + 1)
        if series.direction == -1:
            left, right = x.size - right, x.size - left
        return x[left:right], y[left:right], finite[left:right]

    visible = finite & (x >= lo) & (x <= hi)
    intersects = finite[:-1] & finite[1:] & (
        ((x[:-1] <= hi) & (x[1:] >= lo)) | ((x[1:] <= hi) & (x[:-1] >= lo))
    )
    visible[:-1] |= intersects
    visible[1:] |= intersects
    return x, y, visible


def _extrema_offsets(x, y, width, lo, hi, direction):
    """Retain endpoints and extrema in drawing order within each bucket."""
    if direction:
        bounded = np.clip(x, lo, hi)
        span = hi - lo
        if not isfinite(span):
            bounded, lo, span = bounded * 0.5, lo * 0.5, hi * 0.5 - lo * 0.5
        pixels = np.minimum((((bounded - lo) / span) * width).astype(np.intp), width - 1)
        starts = np.r_[0, np.flatnonzero(pixels[1:] != pixels[:-1]) + 1]
    else:
        # Partition the traversal of a non-monotonic line, preserving its point order.
        starts = np.arange(width, dtype=np.intp) * len(x) // width
    ends = np.r_[starts[1:], len(x)]
    offsets = []
    for start, end in zip(starts, ends):
        values = y[start:end]
        offsets.extend(sorted({start, end - 1, start + int(values.argmin()), start + int(values.argmax())}))
    return np.asarray(offsets, dtype=np.intp)


def _preview(series, width, lo, hi):
    x, y, visible = _visible(series, lo, hi)
    indices = np.flatnonzero(visible)
    if not indices.size:
        return []
    if indices.size <= width * 4:
        offsets = np.arange(indices.size, dtype=np.intp)
    else:
        offsets = _extrema_offsets(x[indices], y[indices], width, lo, hi, series.direction)
        spare = (width * 4 - offsets.size) // 2
        if spare:
            distances = np.diff(indices)
            breaks = np.flatnonzero(distances > 1)
            if breaks.size > spare:
                longest = np.argpartition(distances[breaks], -spare)[-spare:]
                breaks = breaks[longest]
            offsets = np.unique(np.concatenate((offsets, breaks, breaks + 1)))
    selected = indices[offsets]
    gaps = np.diff(selected) > np.diff(offsets)
    points = np.column_stack((x[selected], y[selected])).tolist()
    output = [points[0]]
    for has_gap, point in zip(gaps, points[1:]):
        if has_gap:
            output.append(None)
        output.append(point)
    return output


def _views(views):
    """Validate per-panel view limits sent by the desktop."""
    if views is None:
        return {}
    if not isinstance(views, dict):
        raise ValueError("Views must map panel numbers to limits")
    result = {}
    for key, limits in views.items():
        panel = _integer(int(key), 1, "Panel")
        if not isinstance(limits, (list, tuple)) or len(limits) != 4:
            raise ValueError("Each view needs [xmin, xmax, ymin, ymax]")
        pairs = []
        for lo, hi in (limits[:2], limits[2:]):
            if lo is None or hi is None:
                pairs.append(None)
                continue
            lo, hi = scalar(lo, "View limit"), scalar(hi, "View limit")
            if lo >= hi:
                raise ValueError("View limits must increase")
            pairs.append((lo, hi))
        result[panel] = tuple(pairs)
    return result


class PlotStore(PlotTypes, PlotExtras, PlotCharts, PlotState, PlotLayout, PlotEditing):
    """A session's independent collection of figures."""

    def __init__(self):
        self._figures = {}
        self._active = None
        self._next_id = 1
        self._revision = 0
        self._focus = 0
        self.defaults = {}

    def commands(self):
        """Return commands bound to this session's figure collection."""
        functions = (
            self.figure, self.plot, self.hold, self.xlabel, self.ylabel, self.title, self.close, self.savefig,
            self.scatter, self.bar, self.barh, self.histogram, self.stairs, self.stem, self.errorbar, self.area,
            self.semilogx, self.semilogy, self.loglog, self.subplot, self.tiledlayout, self.nexttile,
            self.grid, self.legend, self.xlim, self.ylim, self.zlim, self.axis, self.clf, self.sgtitle,
            self.plot3, self.scatter3, self.surf, self.mesh, self.contour, self.contourf, self.imagesc,
            self.colorbar, self.colormap, self.zlabel, self.view, self.xline, self.yline, self.exportgraphics,
            self.xticks, self.yticks, self.xticklabels, self.yticklabels, self.xtickangle, self.ytickangle,
            self.box, self.rectangle,
            self.text, self.line, self.fill, self.patch, self.pie, self.quiver, self.polarplot, self.polar,
            self.pcolor, self.surfc, self.meshc, self.contour3, self.fplot, self.fimplicit, self.imshow,
            self.image, self.heatmap, self.hist, self.zticks, self.zticklabels, self.shading,
            self.axes, self.cla, self.ishold, self.subtitle, self.clim, self.caxis, self.colororder, self.daspect,
            self.pbaspect, self.linkaxes, self.yyaxis, self.plotyy, self.hidden, self.alpha, self.light,
            self.camlight, self.lighting, self.material, self.datetick, self.xtickformat, self.ytickformat,
            self.clabel, self.annotation, self.animatedline, self.addpoints, self.clearpoints, self.getpoints,
            self.getframe, self.saveas,
            self.stem3, self.comet, self.comet3, self.fplot3, self.quiver3, self.fill3, self.waterfall, self.meshz,
            self.ribbon, self.surfl, self.surfnorm, self.slice, self.bar3, self.bar3h, self.histogram2,
            self.trisurf, self.trimesh, self.triplot, self.voronoi, self.spy, self.viscircles,
            self.polarhistogram, self.rose, self.polarscatter, self.compass, self.feather, self.streamline,
            self.streamslice, self.boxplot, self.boxchart, self.swarmchart, self.bubblechart, self.gscatter,
            self.plotmatrix, self.scatterhist, self.stackedplot, self.histfit, self.qqplot, self.normplot,
            self.cdfplot, self.pareto, self.dendrogram, self.fsurf, self.fmesh, self.fcontour, self.ezplot,
            self.ezsurf, self.ezmesh, self.ezcontour, self.stepplot, self.impulseplot, self.lsimplot, self.bodeplot,
            self.marginplot, self.nyquistplot, self.pzplot, self.zplane, self.rlocusplot, self.freqzplot,
        )
        return {function.__name__: _text_arguments(self, function) for function in functions}

    def list_figures(self):
        """List open figures and their current revisions."""
        return [{"id": number, "revision": figure.revision} for number, figure in self._figures.items()]

    def figure(self, number=None, **properties):
        """Create a new figure or select a figure by its positive integer number.

        Accepts Name, Color (background) and Position [left, bottom, width, height] in pixels, whose
        size sets the proportions of exported images.

        Example: figure(2)
        """
        number = self._next_id if number is None else _integer(number, 1, "Figure number")
        if number not in self._figures:
            self._revision += 1
            self._figures[number] = _Figure(self._revision, defaults=self.defaults)
            self._next_id = max(self._next_id, number + 1)
        self._active = number
        if properties:
            handle = Handle(self, "figure", self._figures[number])
            for name, value in properties.items():
                handle.assign(name, value)
        return number

    def _current(self):
        if self._active is None:
            self.figure()
        return self._figures[self._active]

    def _lookup(self, number):
        try:
            return self._figures[number]
        except KeyError:
            raise ValueError(f"Figure {number} is not open") from None

    def _changed(self, figure):
        self._revision += 1
        figure.revision = self._revision

    def _axes(self):
        """The axes that plot commands use; after yyaxis('right') its right side."""
        axes = self._shared_axes()
        return axes.twin if axes.side == "right" and axes.twin is not None else axes

    def _shared_axes(self):
        """The current axes with the settings that both y-axes have in common."""
        figure = self._current()
        if figure.panel is None:
            self._select_panel(1)
        return figure.panels[figure.panel]

    def _select_panel(self, index, *, replace=False, cell=None):
        figure = self._current()
        if index not in figure.panels or replace:
            figure.panels[index] = _Axes(cell=cell, cmap=figure.cmap)
            self._changed(figure)
        figure.panel = index

    def _change_layout(self, dimensions, tiled, *, fresh=False):
        figure = self._current()
        if fresh or tiled or figure.tiled or figure.layout != dimensions:
            figure.panels.clear()
            figure.panel = None
            figure.layout = dimensions
            figure.tiled = tiled
            figure.flow = None
            self._changed(figure)

    def _clear_figure(self, number):
        old = self._figures.get(number)
        figure = _Figure(0, defaults=self.defaults)
        if old is not None and "data" in vars(old):
            vars(figure)["data"] = {k: v for k, v in vars(old)["data"].items() if k in ("name", "position")}
        figure.background = old.background if old is not None else None
        self._figures[number] = figure
        self._changed(figure)

    def _add(self, items, *, spatial=False, scales=None, overlay=False, polar=False):
        figure = self._current()
        axes, base = self._axes(), self._shared_axes()
        append = base.holding or overlay
        if append and axes.items and axes.spatial != spatial:
            if not self._lift(axes, items, spatial):
                raise ValueError("Use separate axes for 2-D and 3-D graphics")
            spatial = True
        if append and axes.items and axes.polar != polar:
            raise ValueError("Use separate axes for polar and Cartesian graphics")
        picture = any(isinstance(i, Artist) and i.method == "imshow" and i.options.get("origin") == "upper"
                      for i in items)
        if not append or not axes.items and picture:
            axes.reversed = frozenset((1,)) if picture else frozenset()
        if not append:
            axes.items.clear()
            axes.legend_options.pop("items", None)
            if axes.chart is not None:
                # pie, imshow and heatmap configure their axes; a replacing plot starts plain again.
                axes.visible, axes.aspect, axes.chart = True, None, None
                if axes.chart_ticks:
                    axes.ticks.clear()
                    axes.ticklabels.clear()
                    axes.colorbar = False
                    axes.chart_ticks = False
                if axes.chart_limits:
                    axes.limits.clear()
                    axes.chart_limits = False
        axes.items.extend(items)
        axes.spatial = spatial
        axes.polar = polar
        if scales is not None or not append:
            axes.scales = scales or ("linear", "linear")
            for i, scale in enumerate(axes.scales):
                if scale == "log" and i in axes.limits and axes.limits[i][0] <= 0:
                    del axes.limits[i]
            if base is not axes:
                base.scales = (axes.scales[0], base.scales[1])
        self._changed(figure)

    @staticmethod
    def _lift(axes, items, spatial):
        """Move 2-D lines and points to height zero so that they can share axes with spatial graphics."""
        flat = axes.items if spatial else items
        if any(isinstance(i, Artist) and (i.method not in ("plot", "scatter") or len(i.args) != 2) for i in flat):
            return False
        for position, item in enumerate(flat):
            if isinstance(item, Artist):
                item.args = (*item.args, np.zeros(np.shape(item.args[0])))
            else:
                flat[position] = Artist("plot", (item.x, item.y, np.zeros(item.x.size)), dict(item.style))
        return True

    def _plot(self, x_or_y, y, series, properties, scales=None):
        (x_or_y, y, *series), dates = _plain_dates((x_or_y, y, *series))
        lines = [_series(x, v, style) for x, v, style in line_groups(x_or_y, y, series, properties)]
        if scales is not None and any(line.x.size for line in lines):
            if not any(np.any(line.finite & ((line.x > 0) if scales[0] == "log" else True)
                              & ((line.y > 0) if scales[1] == "log" else True)) for line in lines):
                raise ValueError("Logarithmic plots require a positive coordinate on each log axis")
        self._add(lines, scales=scales)
        axes = self._shared_axes()
        for dim in (0, 1):
            if dim in dates:
                axes.date_ticks.setdefault(dim, "auto")
            elif not axes.holding and axes.date_ticks.get(dim) == "auto":
                del axes.date_ticks[dim]

    def plot(self, x_or_y, y=None, *series, **properties):
        """Plot lines with one series per matrix column, optional LineSpec and styling.

        Use plot(y), plot(x, y), or repeated x/y pairs. Implicit indices begin
        at one. A complex y alone plots imaginary parts against real parts.
        A result of fit draws its curve, with the data as points in plot(f, x, y).

        Example: plot([1, 2, 3], [2, 5, 4], '--or', LineWidth=1.5)
        """
        if getattr(x_or_y, "unscaled_covariance", self) is not self:
            self._plot_fit(x_or_y, [v for v in (y, *series) if v is not None], properties)
            return
        self._plot(x_or_y, y, series, properties)

    def _plot_fit(self, curve, arguments, properties):
        """Draw a fitted curve or surface, with its data when given."""
        from .text_chars_m26 import char_text

        arguments = [v if not isinstance(char_text(v), str) else char_text(v) for v in arguments]
        styles = [v for v in arguments if isinstance(v, str)]
        data = [np.asarray(v, dtype=float) for v in arguments if not isinstance(v, str)]
        if len(getattr(curve.model, "independent", ("x",))) == 2:
            points = np.atleast_2d(data[0]) if data else np.array([[-1., -1.], [1., 1.]])
            axis = [np.linspace(points[:, k].min(), points[:, k].max(), 31) for k in (0, 1)]
            gx, gy = np.meshgrid(*axis)
            self.surf(gx, gy, curve(gx, gy), FaceAlpha=0.6)
            if len(data) > 1:
                held = self.ishold()
                self.hold("on")
                self.scatter3(points[:, 0], points[:, 1], data[1].ravel(), 20, "k", "filled")
                if not held:
                    self.hold("off")
            return
        if data and len(data) < 2:
            raise ValueError("Supply x and y of the data")
        if data:
            low, high = float(data[0].min()), float(data[0].max())
            margin = 0.02 * (high - low)
            low, high = low - margin, high + margin
        else:
            low, high = (self._axes().xlim if self._axes().items and self._axes().xlim else (-5.0, 5.0))
        x = np.linspace(low, high, 501)
        line = styles[0] if styles and (len(styles) > 1 or not data) else "r-"
        if data:
            marker = styles[-1] if styles else "b."
            self._plot(data[0].ravel(), data[1].ravel(), (marker, x, curve(x), line), properties)
            self.legend("Data", "Fit")
        else:
            self._plot(x, curve(x), (line,), properties)

    def rectangle(self, *, Position=(0, 0, 1, 1), Curvature=0, **properties):
        """Draw a rectangle [x, y, width, height] on the current axes; Curvature rounds its corners.

        A curvature of 1 in both directions draws an ellipse. The rectangle is added to the
        axes without replacing their contents.

        Example: rectangle(Position=[0, 0, 2, 1], Curvature=[1, 1])
        """
        values = np.asarray(Position, dtype=float).reshape(-1)
        if values.size != 4 or not np.all(np.isfinite(values)) or values[2] < 0 or values[3] < 0:
            raise ValueError("Position must be [x, y, width, height] with a nonnegative size")
        bends = np.asarray(Curvature, dtype=float).reshape(-1)
        if bends.size not in (1, 2) or np.any((bends < 0) | (bends > 1)):
            raise ValueError("Curvature must be one or two values between 0 and 1")
        if bends.size == 1:
            bends = np.repeat(bends, 2)
        x0, y0, width, height = values
        rx, ry = bends[0] * width / 2, bends[1] * height / 2
        corners = ((x0 + width - rx, y0 + height - ry, 0.0), (x0 + rx, y0 + height - ry, 0.5 * np.pi),
                   (x0 + rx, y0 + ry, np.pi), (x0 + width - rx, y0 + ry, 1.5 * np.pi))
        angles = np.linspace(0, np.pi / 2, 17)
        x = np.concatenate([cx + rx * np.cos(start + angles) for cx, _, start in corners])
        y = np.concatenate([cy + ry * np.sin(start + angles) for _, cy, start in corners])
        x, y = np.append(x, x[0]), np.append(y, y[0])
        color = properties.pop("EdgeColor", None)
        if color is not None and "Color" not in properties:
            properties["Color"] = color
        properties.setdefault("Color", "k")
        properties.pop("FaceColor", None)
        self._add([_series(x, y, line_style(None, **properties))], overlay=True)

    def semilogx(self, x_or_y, y=None, *series, **properties):
        """Plot lines with a base-10 logarithmic horizontal axis.

        Example: semilogx([1, 10, 100], [0, 1, 2])
        """
        self._plot(x_or_y, y, series, properties, ("log", "linear"))

    def semilogy(self, x_or_y, y=None, *series, **properties):
        """Plot lines with a base-10 logarithmic vertical axis.

        Example: semilogy([0, 1, 2], [1, 10, 100])
        """
        self._plot(x_or_y, y, series, properties, ("linear", "log"))

    def loglog(self, x_or_y, y=None, *series, **properties):
        """Plot lines with two base-10 logarithmic axes.

        Example: loglog([1, 10, 100], [1, 100, 10000])
        """
        self._plot(x_or_y, y, series, properties, ("log", "log"))

    def hold(self, state=None):
        """Control whether the next plot adds a line. Call without arguments to toggle.

        Example: hold('on')
        """
        axes = self._shared_axes()
        if state == "all":
            state = "on"
        axes.holding = not axes.holding if state is None else switched(state)
        if axes.twin is not None:
            axes.twin.holding = axes.holding

    def _label(self, attribute, label, properties=None):
        text = joined(label)
        axes = self._axes() if attribute == "ylabel" else self._shared_axes()
        options = label_style(properties or {})
        if getattr(axes, attribute) != text or options:
            setattr(axes, attribute, text)
            if options:
                axes.label_style.setdefault(attribute, {}).update(options)
            self._changed(self._current())

    def xlabel(self, label, **properties):
        """Set the current figure's horizontal axis label.

        Labels accept FontSize, FontWeight, Color, Interpreter and Rotation. Symbols such as \\alpha, powers x^2 and
        subscripts x_{1} are drawn as math text.

        Example: xlabel('Time (s)')
        """
        self._label("xlabel", label, properties)

    def ylabel(self, label, **properties):
        """Set the current figure's vertical axis label.

        Example: ylabel('Amplitude')
        """
        self._label("ylabel", label, properties)

    def title(self, label, subtitle=None, **properties):
        """Set the current figure's title, with an optional second line.

        Accepts FontSize, FontWeight, Color and Interpreter; a list of texts gives several lines.

        Example: title('Signal')
        """
        self._label("title", label, properties)
        if subtitle is not None:
            self._label("subtitle", subtitle)

    def zlabel(self, label, **properties):
        """Set the current spatial axes' depth label.

        Example: surf(peaks(20)); zlabel('Height')
        """
        self._label("zlabel", label, properties)

    def close(self, figure=None, *options):
        """Close the current figure, a numbered figure, or all figures with 'all'.

        Example: close(2)
        """
        if isinstance(figure, str) and figure.casefold() == "all":
            self._figures.clear()
            self._active = None
            return
        if hasattr(figure, "remove"):
            figure.remove()  # a progress window
            return
        if options and figure == "force":
            figure = options[0]
        number = self._active if figure is None else _integer(figure, 1, "Figure number")
        self._figures.pop(number, None)
        if number == self._active:
            self._active = next(reversed(self._figures), None)

    @staticmethod
    def _native(figure):
        axes = figure.panels.get(1)
        return (axes is not None and figure.layout == (1, 1) and len(figure.panels) == 1 and not figure.tiled
                and not figure.heading and not figure.annotations and not figure.defaults and figure.background is None
                and axes.visible and not axes.spatial and not axes.polar and axes.scales == ("linear", "linear")
                and axes.box and all(getattr(axes, name) == value if not isinstance(getattr(axes, name), np.ndarray)
                                     else False for name, value in _RICH_FIELDS.items())
                and not any(mark in text for text in (axes.title, axes.xlabel, axes.ylabel) for mark in "\\^_$\n")
                and all(isinstance(line, _Series) and not line.style and line.visible for line in axes.items))

    @staticmethod
    def _native_limits(axes):
        lo, hi, ymin, ymax = _bounds(axes.items)
        return tuple(axes.limits.get(i, pair) for i, pair in enumerate(((lo, hi), (ymin, ymax), (0., 1.))))

    def _current_limits(self):
        canvas = self._current()
        panel = self._axes()
        if self._native(canvas):
            return self._native_limits(panel)
        from .plot_render import render

        fig, axes = render(canvas, dpi=96)
        fig.canvas.draw()
        current = axes[canvas.panel]
        return (current.get_xlim(), current.get_ylim(),
                current.get_zlim() if panel.spatial else panel.limits.get(2, (0., 1.)))

    def preview(self, figure, width, xmin=None, xmax=None, height=None, views=None):
        """Return a JSON-safe, pixel-bounded view of a figure.

        views maps panel numbers to [xmin, xmax, ymin, ymax]; null entries keep
        the automatic limit. The result lists each axes' normalized position
        and limits so the desktop can map pointer positions to data values.
        """
        figure = _integer(figure, 1, "Figure number")
        canvas = self._lookup(figure)
        width = min(_integer(width, 1, "Pixel width"), 4096)
        views = _views(views)
        if not self._native(canvas):
            from .plot_render import raster_preview

            height = max(1, int(width * 0.63)) if height is None else _integer(height, 1, "Pixel height")
            return raster_preview(canvas, figure, width, height, xmin, xmax, views)
        panel = canvas.panels[1]
        (lo, hi), (ymin, ymax), _ = self._native_limits(panel)
        view = views.get(1, (None, None))
        if view[0] is not None:
            lo, hi = view[0]
        if view[1] is not None:
            ymin, ymax = view[1]
        lo = lo if xmin is None else scalar(xmin, "xmin")
        hi = hi if xmax is None else scalar(xmax, "xmax")
        if not isfinite(lo) or not isfinite(hi) or lo >= hi:
            raise ValueError("Plot limits must be finite with xmin below xmax")
        return {"figure": figure, "title": panel.title, "xlabel": panel.xlabel,
                "ylabel": panel.ylabel, "xmin": lo, "xmax": hi, "ymin": ymin, "ymax": ymax,
                "grid": True if panel.grid is None else panel.grid,
                "series": [_preview(line, width, lo, hi) for line in panel.items]}

    def savefig(self, filename, figure=None):
        """Save a figure as a PNG using the original plot data.

        The figure number may also come first, as in savefig(1, 'signal.png').

        Example: plot([1, 3, 2]); savefig('signal.png')
        """
        if not isinstance(filename, (str, Path)) and isinstance(figure, (str, Path)):
            filename, figure = figure, filename
        self._export(filename, figure, 150, None, {"png"})

    def exportgraphics(self, figure, filename, *, Resolution=150, BackgroundColor=None, ContentType=None):
        """Export a numbered figure to PNG, PDF, SVG, JPEG, TIFF or EPS using the original data.

        Example: exportgraphics(figure(1), 'figure.svg')
        """
        return self._export(filename, figure, Resolution, BackgroundColor,
                            {"png", "pdf", "svg", "jpg", "jpeg", "tif", "tiff", "eps"})

    def _export(self, filename, figure, resolution, background, formats):
        from matplotlib import rc_context
        from .plot_render import render
        from .plot_types import color

        number = self._active if figure is None else _integer(scalar(figure, "Figure"), 1, "Figure")
        canvas = self._lookup(number)
        dpi = scalar(resolution, "Resolution", minimum=0, strict=True)
        destination = Path(filename)
        if not destination.suffix:
            destination = destination.with_suffix(".png")
        suffix = destination.suffix[1:].casefold()
        if suffix not in formats:
            raise ValueError(f"Choose a supported output format: {', '.join(sorted(formats))}")
        transparent = isinstance(background, str) and background.casefold() == "none"
        face = "white" if background is None or transparent else color(background)
        with rc_context({"path.simplify": False, "axes.formatter.use_locale": False}):
            image, _ = render(canvas, size=self._export_size(canvas), dpi=dpi, background=face)
            paint = "none" if transparent else image.get_facecolor()
            image.savefig(destination, format=suffix, dpi=dpi, transparent=transparent, facecolor=paint)

    @staticmethod
    def _export_size(canvas):
        """Image size in inches: the default, or the proportions of a chosen figure position."""
        position = vars(canvas).get("data", {}).get("position")
        if position is None or np.size(position) != 4:
            return 8, 5
        width, height = np.ravel(np.asarray(position, dtype=float))[2:]
        if not (width > 0 and height > 0):
            return 8, 5
        if width <= 1.5 and height <= 1.5:
            width, height = width * 1440, height * 900
        scale = 1 / 70
        return float(np.clip(width * scale, 2, 40)), float(np.clip(height * scale, 2, 40))


def _plain_dates(values):
    """Dates as serial day numbers and durations as seconds; also return the positions (x 0, y 1) of dates."""
    from .calendar_types_m25 import EPOCH_SERIAL_DAY, US_DAY, US_SECOND, temporal_array

    result, dates, position = [], set(), 0
    for value in values:
        if isinstance(value, str) or value is None:
            position = 0 if isinstance(value, str) else position
            result.append(value)
            continue
        array = temporal_array(value) if not isinstance(value, (dict, list, tuple)) or value else None
        if array is not None:
            ticks = array.astype("datetime64[us]" if array.dtype.kind == "M" else "timedelta64[us]")
            missing = np.isnat(ticks)
            number = ticks.astype(np.int64) / (US_DAY if array.dtype.kind == "M" else US_SECOND)
            if array.dtype.kind == "M":
                number = number + EPOCH_SERIAL_DAY
                dates.add(position % 2)
            value = np.where(missing, np.nan, number)
        result.append(value)
        position += 1
    if len(values) > 1 and values[1] is None and dates == {0}:
        dates = {1}
    return result, dates


def _plain_text(value):
    """Python text for a character row, and a tuple of texts for a cell array of text."""
    from .container_types_m26 import CellArray
    from .text_chars_m26 import char_text

    if is_handle(value):
        return value
    if isinstance(value, CellArray):
        items = [_plain_text(item) for item in value.ravel(order="F")]
        return tuple(items) if all(isinstance(item, (str, tuple)) for item in items) else value
    text = char_text(value)
    return text if isinstance(text, str) else value


_FIGURE_COMMANDS = frozenset(("figure", "close", "clf", "savefig", "exportgraphics", "saveas", "getframe"))
_LAYOUT_TEXTS = {"title": "heading", "xlabel": "heading_x", "ylabel": "heading_y"}


def _text_arguments(store, function):
    """Accept text objects, and graphics handles that name the target axes or figure, in every command."""
    name = function.__name__

    def plain(value):
        if is_handle(value) and name in _FIGURE_COMMANDS:
            handle = value[0] if isinstance(value, HandleGroup) else value
            handle.check()
            return handle.number()
        return _plain_text(value)

    def run(arguments, properties):
        target = properties.pop("Parent", None)
        if target is None and arguments and isinstance(arguments[0], HandleGroup) and len(arguments[0]) == 1 \
                and arguments[0][0].kind == "axes" and name not in ("linkaxes", "legend"):
            arguments = (arguments[0][0], *arguments[1:])
        if target is None and arguments and isinstance(arguments[0], Handle) and name != "linkaxes":
            first = arguments[0]
            if first.kind == "layout" and name in _LAYOUT_TEXTS and len(arguments) > 1:
                setattr(first.figure, _LAYOUT_TEXTS[name], joined(arguments[1]))
                store._changed(first.figure)
                return None
            if first.kind == "axes" and name != "axes" or first.kind in ("figure", "layout") \
                    and name not in _FIGURE_COMMANDS:
                target, arguments = first, arguments[1:]
        if isinstance(target, Handle) and target.kind in ("axes", "figure", "layout"):
            with store._focused(target):
                return function(*arguments, **properties)
        return function(*arguments, **properties)

    @wraps(function)
    def command(*arguments, **properties):
        return run(tuple(map(plain, arguments)), {key: plain(value) for key, value in properties.items()})

    return command
