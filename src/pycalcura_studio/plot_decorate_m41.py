"""Axes furniture: labels, legends, color scales, ticks, rulers, aspect ratios and subplot placement."""

from math import lcm

import numpy as np

from .plot_types import Artist

_WITHOUT_LEGEND = frozenset(("contour", "contourf", "imshow", "plot_surface", "plot_wireframe", "text", "pcolormesh",
                             "pie", "plot_trisurf", "_boxes"))
_OUTSIDE = {"eastoutside": ("center left", (1.02, 0.5)), "westoutside": ("center right", (-0.12, 0.5)),
            "northoutside": ("lower center", (0.5, 1.02)), "southoutside": ("upper center", (0.5, -0.12)),
            "northeastoutside": ("upper left", (1.02, 1.0)), "southeastoutside": ("lower left", (1.02, 0.0)),
            "northwestoutside": ("upper right", (-0.12, 1.0)), "southwestoutside": ("lower right", (-0.12, 0.0)),
            "bestoutside": ("upper left", (1.02, 1.0))}


def place(figure, canvas, number, panel, projection):
    """Create the Matplotlib axes of one panel at its grid cell or free position."""
    if panel.position is not None:
        return figure.add_axes(panel.position, projection=projection)
    if all(p.cell is None for p in canvas.panels.values()):
        return figure.add_subplot(*canvas.layout, number, projection=projection)
    grids = {canvas.layout if p.cell is None else p.cell[:2] for p in canvas.panels.values() if p.position is None}
    rows, columns = lcm(*(g[0] for g in grids)), lcm(*(g[1] for g in grids))
    cell = cell_of(canvas, number)
    if rows * columns > 2500:
        rows, columns = cell[:2]
    spec = getattr(figure, "_pycalcura_studio_grid", {})
    if (rows, columns) not in spec:
        spec[rows, columns] = figure.add_gridspec(rows, columns)
        figure._pycalcura_studio_grid = spec
    high, wide = rows // cell[0], columns // cell[1]
    return figure.add_subplot(spec[rows, columns][cell[2] * high:cell[3] * high, cell[4] * wide:cell[5] * wide],
                              projection=projection)


def cell_of(canvas, number):
    """(rows, columns, first row, end row, first column, end column) of a panel, zero-based."""
    panel = canvas.panels[number]
    if panel.cell is not None:
        return panel.cell
    rows, columns = canvas.layout
    row, column = divmod(number - 1, columns)
    return rows, columns, row, row + 1, column, column + 1


def link(canvas, panels, views, horizontal):
    """Give axes with linked limits a common range."""
    groups = {}
    for number, panel in canvas.panels.items():
        for dim, group in panel.links.items():
            groups.setdefault((dim, group), []).append(number)
    for (dim, _), members in groups.items():
        if len(members) < 2:
            continue
        name = "xyz"[dim]
        members = [n for n in members if dim < 2 or canvas.panels[n].spatial]
        pairs = [getattr(panels[n], f"get_{name}lim")() for n in members]
        chosen = next(((views or {}).get(n, (None, None))[dim] for n in members
                       if dim < 2 and (views or {}).get(n, (None, None))[dim] is not None), None)
        if chosen is None and dim == 0 and horizontal is not None and 1 in members:
            chosen = horizontal
        if chosen is None:
            chosen = next((canvas.panels[n].limits[dim] for n in members if dim in canvas.panels[n].limits), None)
        if chosen is None:
            used = [p for n, p in zip(members, pairs) if canvas.panels[n].items] or pairs
            chosen = min(min(p) for p in used), max(max(p) for p in used)
        for number, pair in zip(members, pairs):
            getattr(panels[number], f"set_{name}lim")(*sorted(chosen, reverse=pair[0] > pair[1]))


def label_text(scene, panel, attribute, text):
    style = dict(panel.label_style.get(attribute, {}))
    content = scene.markup(text, style.pop("interpreter", None))
    style.pop("backgroundcolor", None)
    return content, style


def labels(axes, panel, scene, *, shared=True):
    size = panel.fontsize or scene.defaults.get("fontsize")
    names = ("title", "xlabel", "ylabel", "zlabel") if shared else ("ylabel",)
    for name in names:
        if name == "zlabel" and not panel.spatial:
            continue
        text = getattr(panel, name)
        content, style = label_text(scene, panel, name, text)
        if size is not None:
            style.setdefault("fontsize", size * 1.1)
        if panel.fontname:
            style.setdefault("fontname", panel.fontname)
        if name == "title":
            if panel.subtitle:
                second, _ = label_text(scene, panel, "subtitle", panel.subtitle)
                content = f"{content}\n{second}" if content else second
            location = style.pop("ha", "center")
            axes.set_title(content, loc=location, **{k: v for k, v in style.items() if k != "va"})
        else:
            style.pop("ha", None), style.pop("va", None)
            dim = "xyz".index(name[0])
            if dim in panel.ruler_colors:
                style.setdefault("color", panel.ruler_colors[dim])
            getattr(axes, f"set_{name}")(content, **style)


def aspect(axes, panel):
    if panel.spatial:
        if panel.data_aspect is not None:
            spans = [abs(np.subtract(*getattr(axes, f"get_{d}lim")())) for d in "xyz"]
            axes.set_box_aspect([s / r for s, r in zip(spans, panel.data_aspect)])
        elif panel.box_aspect is not None:
            axes.set_box_aspect(panel.box_aspect)
        elif panel.aspect in ("equal", "image"):
            axes.set_aspect("equal")
        elif panel.aspect == "square":
            axes.set_box_aspect((1, 1, 1))
    elif panel.polar:
        return
    elif panel.data_aspect is not None:
        axes.set_aspect(panel.data_aspect[0] / panel.data_aspect[1], adjustable="box")
    elif panel.box_aspect is not None:
        axes.set_box_aspect(panel.box_aspect[1] / panel.box_aspect[0])
    elif panel.aspect in ("equal", "image"):
        axes.set_aspect("equal", adjustable="box")
    elif panel.aspect == "square":
        axes.set_box_aspect(1)


def rulers(axes, panel, scene, *, right=False):
    """Fonts, colors, line widths and positions of the axis lines."""
    size = panel.fontsize or scene.defaults.get("fontsize")
    dims = (1,) if right else (0, 1, 2) if panel.spatial else (0, 1)
    for dim in dims:
        name = "xyz"[dim]
        options = {} if size is None else {"labelsize": size}
        paint = panel.ruler_colors.get(dim)
        if paint is not None:
            options["colors"] = paint
            if not panel.spatial and not panel.polar:
                for side in (("bottom", "top") if dim == 0 else ("right",) if right else ("left",)):
                    axes.spines[side].set_color(paint)
        if panel.linewidth is not None and not panel.spatial:
            options["width"] = panel.linewidth
        if options:
            axes.tick_params(axis=name, **options)
        if panel.fontname:
            for label in getattr(axes, f"get_{name}ticklabels")():
                label.set_fontname(panel.fontname)
    if right or panel.polar or panel.spatial:
        return
    if panel.linewidth is not None:
        for spine in axes.spines.values():
            spine.set_linewidth(panel.linewidth)
    if panel.background is not None:
        axes.set_facecolor(panel.background)
    horizontal, vertical = panel.axis_location.get(0), panel.axis_location.get(1)
    if horizontal == "top":
        axes.xaxis.tick_top()
        axes.xaxis.set_label_position("top")
    if vertical == "right":
        axes.yaxis.tick_right()
        axes.yaxis.set_label_position("right")
    if "origin" in (horizontal, vertical):
        axes.spines["top"].set_visible(False)
        axes.spines["right"].set_visible(False)
        if horizontal == "origin":
            axes.spines["bottom"].set_position("zero")
        if vertical == "origin":
            axes.spines["left"].set_position("zero")


def ticks(axes, panel, *, dims=None):
    from matplotlib.ticker import FixedLocator, FuncFormatter

    axes_list = (axes.xaxis, axes.yaxis, axes.zaxis) if panel.spatial else (axes.xaxis, axes.yaxis)
    for dim, axis in enumerate(axes_list):
        if dims is not None and dim not in dims:
            continue
        positions = panel.ticks.get(dim)
        names = panel.ticklabels.get(dim)
        if positions is not None:
            axis.set_major_locator(FixedLocator(positions))
        if dim in panel.date_ticks:
            _date_axis(axis, panel.date_ticks[dim], positions is None)
        elif dim in panel.tickformat:
            axis.set_major_formatter(FuncFormatter(_formatter(panel.tickformat[dim])))
        if names is not None:
            if positions is None:
                low, high = sorted(axis.get_view_interval())
                positions = [v for v in axis.get_ticklocs() if low - 1e-12 <= v <= high + 1e-12]
            shown = [names[k % len(names)] if len(names) else "" for k in range(len(positions))] \
                if panel.ticks.get(dim) is None else list(names)
            count = min(len(positions), len(shown))
            axis.set_major_locator(FixedLocator(list(positions)[:count]))
            axis.set_ticklabels([_tick_text(v) for v in shown[:count]])
        angle = panel.tickangle.get(dim)
        if angle is not None:
            for label in axis.get_ticklabels():
                label.set_rotation(angle)
                if dim == 0 and angle % 180:
                    label.set_horizontalalignment("right")


def _tick_text(text):
    from .plot_text_m41 import markup

    return markup(str(text))


def _formatter(pattern):
    grouped = "%," in pattern
    plain = pattern.replace("%,", "%")

    def show(value, _=None):
        try:
            if grouped:
                import re

                return re.sub(r"%(\.?\d*)([dfge])", lambda m: format(value, f",{m[1] or '.0'}f"), plain, count=1)
            return plain % value
        except (TypeError, ValueError):
            return format(value, "g")

    return show


def _date_axis(axis, form, automatic):
    """Ticks at calendar positions for serial date numbers."""
    from matplotlib.dates import AutoDateLocator, num2date
    from matplotlib.ticker import FuncFormatter, Locator

    from .calendar_m25 import datestr
    from .calendar_types_m25 import EPOCH_SERIAL_DAY

    class Dates(Locator):
        def __call__(self):
            low, high = sorted(axis.get_view_interval())
            low, high = max(low, 367), min(high, 3652059)
            if not low < high:
                return []
            found = AutoDateLocator(minticks=3, maxticks=8).tick_values(
                num2date(low - EPOCH_SERIAL_DAY), num2date(high - EPOCH_SERIAL_DAY))
            return np.asarray(found) + EPOCH_SERIAL_DAY

    if automatic:
        axis.set_major_locator(Dates())

    def show(value, _=None):
        pattern = form
        if pattern == "auto":
            low, high = sorted(axis.get_view_interval())
            days = high - low
            pattern = ("yyyy" if days > 1500 else "mmm yyyy" if days > 90 else "dd-mmm" if days > 3
                       else "HH:MM" if days > 0.005 else "HH:MM:SS")
        try:
            return str(datestr(float(value), pattern if isinstance(pattern, str) else int(np.ravel(pattern)[0])))
        except (TypeError, ValueError, OverflowError):
            return ""

    axis.set_major_formatter(FuncFormatter(show))


def legend(axes, panel, drawn, scene):
    """Draw the legend for (item, handle) pairs in drawing order."""
    from .plot_draw_m41 import HIDDEN

    entries = []
    for item, handle in drawn:
        if handle is None or isinstance(item, Artist) and item.method in _WITHOUT_LEGEND:
            continue
        name = handle.get_label() if hasattr(handle, "get_label") else None
        if name == HIDDEN:
            continue
        entries.append((item, handle, str(name) if name and not str(name).startswith("_") else f"data{len(entries) + 1}"))
    options = panel.legend_options
    if panel.legend is None or not entries or options.get("visible") is False:
        return
    chosen = options.get("items")
    if chosen is not None:
        entries = [e for wanted in chosen for e in entries if e[0] is wanted]
    names = panel.legend or tuple(label for _, _, label in entries)
    style = {"loc": panel.legend_location}
    outside = _OUTSIDE.get(options.get("outside"))
    if outside is not None:
        style["loc"], style["bbox_to_anchor"] = outside
        style["borderaxespad"] = 0.0
    if "fontsize" in options:
        style["fontsize"] = options["fontsize"]
    count = min(len(entries), len(names))
    if not count:
        return
    if options.get("orientation") == "horizontal":
        style["ncols"] = count
    if "columns" in options:
        style["ncols"] = options["columns"]
    if options.get("title"):
        style["title"] = scene.markup(options["title"])
    axes.legend([_proxy(h) for _, h, _ in entries[:count]],
                [scene.markup(n, options.get("interpreter")) for n in names[:count]],
                frameon=options.get("box", True), **style)


def _proxy(handle):
    """A simple stand-in for spatial collections, which legends cannot draw."""
    from matplotlib.patches import Patch
    from mpl_toolkits.mplot3d.art3d import Poly3DCollection

    if isinstance(handle, Poly3DCollection):
        faces = handle.get_facecolor()
        return Patch(facecolor=faces[0] if len(faces) else "none", edgecolor="black")
    return handle


def color_scale(figure, axes, panel, mappable, scene):
    from matplotlib.cm import ScalarMappable
    from matplotlib.colors import Normalize

    if mappable is None:
        mappable = ScalarMappable(Normalize(*(panel.clim or (0, 1))), scene.cmap)
    options = panel.colorbar_options
    side = options.get("location", "eastoutside").removesuffix("outside")
    bar = figure.colorbar(mappable, ax=axes, location={"east": "right", "west": "left", "north": "top",
                                                       "south": "bottom"}[side])
    if "ticks" in options:
        bar.set_ticks(options["ticks"])
    if "ticklabels" in options:
        positions = list(bar.get_ticks())
        count = min(len(positions), len(options["ticklabels"]))
        bar.set_ticks(positions[:count], labels=[_tick_text(v) for v in options["ticklabels"][:count]])
    if panel.colorbar_label:
        content, style = label_text(scene, panel, "colorbar", panel.colorbar_label)
        bar.set_label(content, **{k: v for k, v in style.items() if k not in ("ha", "va", "rotation")})
    if panel.fontsize or scene.defaults.get("fontsize"):
        bar.ax.tick_params(labelsize=panel.fontsize or scene.defaults["fontsize"])
