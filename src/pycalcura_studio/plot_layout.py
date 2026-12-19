"""Axes configuration and subplot layout for session graphics."""

import numpy as np

from .catalog import _integer
from .plot_handles_m41 import Handle, HandleGroup, label_style
from .plot_types import Artist, line_style, scalar, switched, vector


def _index(value, label):
    return _integer(scalar(value, label), 1, label)


def _limits(values, count):
    points = vector(values, "Axis limits")
    if points.size != count or not np.isfinite(points).all() or np.any(points[::2] >= points[1::2]):
        raise ValueError(f"Supply {count} finite axis limits in increasing pairs")
    return [tuple(pair) for pair in points.reshape(-1, 2)]


def _overlap(first, second):
    """Whether two (rows, columns, r0, r1, c0, c1) grid cells share any area."""
    def edges(cell):
        rows, columns, r0, r1, c0, c1 = cell
        return r0 / rows, r1 / rows, c0 / columns, c1 / columns

    a, b = edges(first), edges(second)
    return (min(a[1], b[1]) - max(a[0], b[0]) > 1e-9) and (min(a[3], b[3]) - max(a[2], b[2]) > 1e-9)


_LOCATIONS = {
    "north": "upper center", "south": "lower center", "east": "center right", "west": "center left",
    "northeast": "upper right", "northwest": "upper left", "southeast": "lower right",
    "southwest": "lower left", "best": "best",
}


class PlotLayout:
    """Subplot arrangement, labels, axes limits, and guide commands."""

    def subplot(self, rows, columns=None, position=None, option=None):
        """Select one numbered subplot in a fixed grid, counting across rows.

        Several positions, as in subplot(2, 2, [1, 2]), give axes that span these cells, and subplot(221)
        is short for subplot(2, 2, 1). Axes of other grids stay where the new axes do not cover them.
        Use 'replace' to clear the selected axes.

        Example: subplot(2, 1, 2); plot([3, 1, 2])
        """
        from .plot_decorate_m41 import cell_of

        if isinstance(rows, str) and rows.isdecimal():
            rows = int(rows)
        if columns is None and position is None:
            code = _index(rows, "Subplot code")
            if not 111 <= code <= 999 or "0" in str(code):
                raise ValueError("Use subplot(rows, columns, position) or a three-digit code")
            rows, columns, position = (int(digit) for digit in str(code))
        if columns is None or position is None:
            raise ValueError("Use subplot(rows, columns, position)")
        layout = _index(rows, "Rows"), _index(columns, "Columns")
        cells = [_index(p, "Subplot position") for p in vector(position, "Subplot position")]
        if not cells or max(cells) > layout[0] * layout[1] or option not in (None, "replace", "align"):
            raise ValueError("Choose a position within the subplot grid and optional 'replace' or 'align'")
        down, across = zip(*(divmod(c - 1, layout[1]) for c in cells))
        wanted = (*layout, min(down), max(down) + 1, min(across), max(across) + 1)
        single = (wanted[3] - wanted[2]) * (wanted[5] - wanted[4]) == 1
        figure = self._current()
        if figure.tiled:
            self._change_layout(layout, tiled=False)
        placed = {k: cell_of(figure, k) for k, p in figure.panels.items() if p.position is None}
        index = next((k for k, cell in placed.items() if cell == wanted), None)
        if index is None:
            covered = [k for k, cell in placed.items() if _overlap(cell, wanted)]
            for key in covered:
                del figure.panels[key]
            if len(covered) == len(placed):
                figure.layout = layout
            count = figure.layout[0] * figure.layout[1]
            index = min(cells) if figure.layout == layout else max([count, *figure.panels]) + 1
            self._select_panel(index, cell=None if single and figure.layout == layout else wanted)
        else:
            self._select_panel(index, replace=option == "replace", cell=figure.panels[index].cell)
        return index

    def tiledlayout(self, rows="flow", columns=None, *, TileSpacing=None, Padding=None, TileIndexing=None):
        """Start a fresh tiled layout in the current figure: a fixed size, or 'flow' to grow with each tile.

        'vertical' and 'horizontal' stack the tiles in one column or row.

        Example: tiledlayout(1, 2); nexttile(); plot([1, 3, 2])
        """
        if isinstance(rows, str):
            if rows not in ("flow", "vertical", "horizontal") or columns is not None:
                raise ValueError("Use a number of rows and columns, 'flow', 'vertical' or 'horizontal'")
            self._change_layout((1, 1), tiled=True)
            self._current().flow = rows
            return
        if columns is None:
            raise ValueError("Supply the number of rows and columns")
        self._change_layout((_index(rows, "Rows"), _index(columns, "Columns")), tiled=True)

    def nexttile(self, position=None, span=None):
        """Select a numbered tile or the next unused tile in the current layout.

        nexttile([2, 1]) takes the next free block of two rows and one column, nexttile(3, [1, 2])
        places a block at tile 3.

        Example: tiledlayout(1, 2); nexttile(2); scatter([1, 2], [2, 1])
        """
        from .plot_decorate_m41 import cell_of

        figure = self._current()
        if not figure.tiled:
            if any(panel.items for panel in figure.panels.values()):
                raise ValueError("Create a tiledlayout before calling nexttile")
            self.tiledlayout("flow")
        if position is not None and np.size(position) == 2:
            position, span = None, position
        size = (1, 1) if span is None else tuple(_index(v, "Tile span") for v in vector(span, "Tile span"))
        if len(size) != 2:
            raise ValueError("A tile span is [rows, columns]")
        if figure.flow is not None:
            return self._flow_tile(figure, position)
        rows, columns = figure.layout
        if position is not None:
            index = _index(position, "Tile")
            if index <= rows * columns and index in figure.panels and size == (1, 1):
                self._select_panel(index)
                return index
            candidates = [index]
        else:
            candidates = range(1, rows * columns + 1)
        taken = [cell_of(figure, k) for k, p in figure.panels.items() if p.position is None]
        for index in candidates:
            row, column = divmod(index - 1, columns)
            cell = (rows, columns, row, row + size[0], column, column + size[1])
            if cell[3] > rows or cell[5] > columns:
                continue
            if position is None and any(_overlap(cell, other) for other in taken):
                continue
            for key in [k for k in figure.panels if k != index and _overlap(cell, cell_of(figure, k))]:
                del figure.panels[key]
            self._select_panel(index, cell=None if size == (1, 1) else cell)
            return index
        raise ValueError("Tile lies outside the current layout or the layout is full")

    def _flow_tile(self, figure, position):
        index = len(figure.panels) + 1 if position is None else _index(position, "Tile")
        if index > len(figure.panels) + 1:
            raise ValueError("Tile lies outside the current layout")
        count = max(index, len(figure.panels))
        if figure.flow == "flow":
            columns = int(np.ceil(np.sqrt(count)))
            figure.layout = int(np.ceil(count / columns)), columns
        else:
            figure.layout = (count, 1) if figure.flow == "vertical" else (1, count)
        self._select_panel(index)
        return index

    def sgtitle(self, label, **properties):
        """Set a title across all axes in the current figure.

        Example: sgtitle('Comparison of two signals')
        """
        figure = self._current()
        from .plot_text_m41 import joined

        label_style(properties)
        value = joined(label)
        if figure.heading != value:
            figure.heading = value
            self._changed(figure)

    def clf(self, figure=None):
        """Clear a figure while keeping its number and window.

        Example: figure(1); plot([1, 3]); clf(1)
        """
        number = self._active if figure is None else _index(figure, "Figure number")
        if number is not None:
            self._lookup(number)
            self._clear_figure(number)

    def grid(self, state=None):
        """Toggle axes grid lines or set them with 'on', 'off', or 'minor'.

        Example: grid('on')
        """
        axes = self._shared_axes()
        if isinstance(state, str) and state.casefold() == "minor":
            axes.minor_grid = not axes.minor_grid
        else:
            axes.grid = switched(state, axes.grid)
            if not axes.grid:
                axes.minor_grid = False
        self._changed(self._current())

    def legend(self, *labels, Location=None, **properties):
        """Show labels for the current axes, or use 'off' to hide the legend.

        Use literal labels, a list of labels, or DisplayName set on chart series. Location is 'best' or a
        direction such as 'northeast' or 'southoutside'. Further properties are Orientation='horizontal',
        NumColumns, FontSize, Box='off', Interpreter and Title.

        Example: plot([3, 2, 4], DisplayName='Sample'); legend(Location='northeast')
        """
        axes = self._shared_axes()
        targets, names = self._legend_arguments(labels)
        for name in ("BoxFace", "Position", "AutoUpdate", "EdgeColor", "Color", "TextColor", "FontName", "FontWeight",
                     "Units", "Visible", "String", "ItemTokenSize", "LineWidth"):
            given = properties.pop(name, None)
            if name == "String" and given is not None:
                names = tuple(given) if isinstance(given, (list, tuple)) else (given,)
        if len(names) == 1 and targets is None and names[0] in ("off", "hide", "boxoff", "boxon", "toggle", "show"):
            word = names[0]
            if word in ("boxoff", "boxon"):
                axes.legend_options["box"] = word == "boxon"
                axes.legend = axes.legend if axes.legend is not None else ()
            else:
                shown = axes.legend is None if word == "toggle" else word == "show"
                axes.legend = (axes.legend or ()) if shown else None
        else:
            axes.legend = names
            axes.legend_options.pop("items", None)
            if targets is not None:
                axes.legend_options["items"] = targets
        self._legend_options(axes, {"Location": Location or ("best" if not axes.legend_options else None),
                                    **properties})
        self._changed(self._current())

    @staticmethod
    def _legend_arguments(arguments):
        """(elements or None, label texts) of legend arguments."""
        args = list(arguments)
        targets = None
        if args and isinstance(args[0], (Handle, HandleGroup)):
            targets = []
            while args and isinstance(args[0], (Handle, HandleGroup)):
                found = args.pop(0)
                targets += [h.item for h in (found if isinstance(found, HandleGroup) else [found])
                            if h is not None and h.item is not None]
        names = []
        for item in args:
            if isinstance(item, (list, tuple, np.ndarray)):
                names += list(item)
            else:
                names.append(item)
        if any(not isinstance(item, str) for item in names):
            raise ValueError("Legend labels must be text")
        return targets, tuple(names)

    @staticmethod
    def _legend_options(axes, properties):
        options = axes.legend_options
        for name, value in properties.items():
            if value is None:
                continue
            if name == "Location":
                key = value.casefold() if isinstance(value, str) else ""
                if key in _LOCATIONS:
                    axes.legend_location = _LOCATIONS[key]
                    options.pop("outside", None)
                elif key.endswith("outside") and key.removesuffix("outside") in _LOCATIONS:
                    options["outside"] = key
                elif key != "none":
                    raise ValueError("Use 'best' or a cardinal legend Location, optionally with 'outside'")
                if key != "best":
                    options["location"] = key
            elif name == "FontSize":
                options["fontsize"] = scalar(value, name, minimum=0, strict=True)
            elif name == "Orientation":
                if value not in ("horizontal", "vertical"):
                    raise ValueError("Orientation must be 'horizontal' or 'vertical'")
                options["orientation"] = value
            elif name == "NumColumns":
                options["columns"] = _index(value, name)
            elif name == "Box":
                options["box"] = switched(value)
            elif name == "Interpreter":
                options["interpreter"] = label_style({name: value})["interpreter"]
            elif name == "Title":
                options["title"] = str(value)
            else:
                raise ValueError(f"Unsupported legend property: {name}")

    def _dimension_limit(self, dim, limits, high=None):
        canvas = self._axes() if dim == 1 else self._shared_axes()
        if limits is None:
            return list(self._current_limits()[dim])
        if isinstance(limits, str):
            if limits in ("auto", "tight", "tickaligned", "padded"):
                canvas.limits.pop(dim, None)
            elif limits == "manual":
                canvas.limits[dim] = self._current_limits()[dim]
            else:
                raise ValueError("Use 'auto', 'manual', or a pair of numeric limits")
        else:
            from .plots import _plain_dates

            values = vector(_plain_dates((limits if high is None else [limits, high],))[0][0], "Axis limits")
            if values.size == 2 and np.isinf(values).any() and not np.isnan(values).any():
                canvas.limits.pop(dim, None)  # an infinite end keeps the automatic limit
                values = np.where(np.isinf(values), self._current_limits()[dim], values)
            pair, = _limits(values, 2)
            if dim < 2 and canvas.scales[dim] == "log" and pair[0] <= 0:
                raise ValueError("Logarithmic limits must be positive")
            canvas.limits[dim] = pair
        self._changed(self._current())

    def xlim(self, limits=None, high=None):
        """Set or query horizontal limits, with 'auto' and 'manual' modes.

        Example: xlim([0, 5])
        """
        return self._dimension_limit(0, limits, high)

    def ylim(self, limits=None, high=None):
        """Set or query vertical limits, with 'auto' and 'manual' modes.

        Example: ylim([-1, 1])
        """
        return self._dimension_limit(1, limits, high)

    def zlim(self, limits=None, high=None):
        """Set or query the depth-axis limits of a spatial plot.

        Example: surf(peaks(20)); zlim([-8, 10])
        """
        return self._dimension_limit(2, limits, high)

    def axis(self, *modes):
        """Set limits, visibility or aspect ratio, or query current limits.

        Modes include auto, manual, tight, equal, square, image, normal, ij, xy, on and off; several
        modes may be given together.

        Example: plot([0, 1], [0, 1]); axis('equal')
        """
        if not modes or len(modes) == 1 and modes[0] is None:
            count = 3 if self._shared_axes().spatial else 2
            return [bound for pair in self._current_limits()[:count] for bound in pair]
        for mode in modes:
            self._axis_mode(mode)
        self._changed(self._current())

    def _axis_mode(self, mode):
        canvas = self._shared_axes()
        count = 3 if canvas.spatial else 2
        if not isinstance(mode, str):
            values = vector(mode, "Axis limits")
            if values.size in (6, 8) and count == 2:
                count = 3
            elif values.size == 4:
                count = 2
            if np.isinf(values).any():
                current = np.ravel(self._current_limits()[:count])
                values = np.where(np.isinf(values[:current.size]), current, values[:current.size])
            pairs = _limits(values[:count * 2], count * 2)
            if any(scale == "log" and pair[0] <= 0 for scale, pair in zip(canvas.scales, pairs)):
                raise ValueError("Logarithmic limits must be positive")
            canvas.limits.update(enumerate(pairs))
            return
        mode = mode.casefold()
        if mode in ("on", "off"):
            canvas.visible = mode == "on"
        elif mode in ("equal", "image", "square", "normal", "fill"):
            canvas.aspect = None if mode in ("normal", "fill") else mode
            canvas.data_aspect = canvas.box_aspect = None
            if mode == "image":
                canvas.tight = True
                canvas.limits.clear()
        elif mode in ("auto", "tight", "padded", "tickaligned"):
            canvas.limits.clear()
            canvas.tight = mode == "tight"
        elif mode == "manual":
            canvas.limits.update(enumerate(self._current_limits()[:count]))
        elif mode == "ij":
            canvas.reversed = canvas.reversed | {1}
        elif mode == "xy":
            canvas.reversed = canvas.reversed - {1}
        elif mode != "vis3d":
            raise ValueError("Unknown axis mode")

    def view(self, azimuth=None, elevation=None):
        """Set the spatial viewing angles in degrees, or use view(2) / view(3).

        Example: surf(peaks(20)); view(45, 30)
        """
        if azimuth is not None and elevation is None and np.size(azimuth) in (2, 3):
            direction = vector(azimuth, "View")
            if direction.size == 3:
                direction = (np.degrees(np.arctan2(direction[1], direction[0])) + 90,
                             np.degrees(np.arctan2(direction[2], np.hypot(*direction[:2]))))
            azimuth, elevation = float(direction[0]), float(direction[1])
        if azimuth is None and elevation is None:
            return list(self._axes().view or (-37.5, 30.))
        if elevation is None:
            value = scalar(azimuth, "View")
            if value not in (2, 3):
                raise ValueError("Supply view(2), view(3), or both angles")
            angles = (0., 90.) if value == 2 else (-37.5, 30.)
        else:
            angles = scalar(azimuth, "Azimuth"), scalar(elevation, "Elevation")
        self._axes().view = angles
        self._changed(self._current())

    def colormap(self, colors=None):
        """Set a named colormap or an N-by-3 RGB table, or query RGB samples.

        The map applies to all axes of the figure, or to one axes given as first argument.
        The default map is PyCalcura Studio's own plum-to-cream 'calcura'; colormap('default') restores it.

        Example: imagesc([[0, 1], [2, 3]]); colormap('turbo')
        """
        from .plot_types import DEFAULT_COLORMAP, ensure_colormap

        colormaps = ensure_colormap()
        canvas = self._shared_axes()
        if colors is None:
            if isinstance(canvas.cmap, np.ndarray):
                return canvas.cmap.copy()
            return colormaps[canvas.cmap or DEFAULT_COLORMAP](np.linspace(0, 1, 256))[:, :3]
        if isinstance(colors, str) and colors.casefold() == "default":
            colors = None
        elif isinstance(colors, str):
            if colors not in colormaps:
                from . import colors_m27

                table = getattr(colors_m27, colors, None) if not colors.startswith("_") else None
                if not callable(table) or getattr(table, "__module__", "") != colors_m27.__name__:
                    raise ValueError(f"Unknown colormap {colors!r}")
                colors = np.asarray(table(256), dtype=float)
        else:
            from .plot_types import numeric

            colors = numeric(colors, "Colormap").astype(float, copy=True)
            if (colors.ndim != 2 or colors.shape[1] != 3 or not colors.shape[0]
                    or not np.all(np.isfinite(colors) & (colors >= 0) & (colors <= 1))):
                raise ValueError("Colormap must contain RGB rows between zero and one")
        if self._focus:
            canvas.cmap = colors
            vars(canvas)["own_cmap"] = True
        else:
            figure = self._current()
            figure.cmap = colors
            for panel in figure.panels.values():
                if not vars(panel).get("own_cmap"):
                    panel.cmap = colors
        self._changed(self._current())

    def colorbar(self, state="on", *, Location=None, Ticks=None, TickLabels=None, Label=None, **properties):
        """Show or hide the color scale for the last color-mapped artist.

        The first argument may name a side such as 'southoutside'. Ticks, TickLabels and Label set the scale's
        annotations.

        Example: imagesc([[1, 2], [3, 4]]); colorbar()
        """
        axes = self._shared_axes()
        sides = ("east", "west", "north", "south")
        if isinstance(state, str) and state.casefold().removesuffix("outside") in sides:
            state, Location = "on", state
        if isinstance(state, str) and state.casefold() in ("hide", "delete"):
            state = "off"
        axes.colorbar = switched(state, False)
        if Location is not None:
            if not isinstance(Location, str) or Location.casefold().removesuffix("outside") not in sides:
                raise ValueError("Use a side such as 'eastoutside' or 'south'")
            axes.colorbar_options["location"] = Location.casefold()
        if Ticks is not None:
            axes.colorbar_options["ticks"] = [float(v) for v in vector(Ticks, "Ticks")]
        if TickLabels is not None:
            from .plot_edit import _labels

            axes.colorbar_options["ticklabels"] = list(_labels(TickLabels, "Tick labels") or ())
        if Label is not None:
            axes.colorbar_label = str(Label)
        for name in properties:
            if name not in ("FontSize", "Direction", "AxisLocation", "Position", "Units", "Limits", "LineWidth"):
                raise ValueError(f"Unsupported color scale property: {name}")
        self._changed(self._current())

    def _constant_lines(self, dim, value, spec, label, props):
        values = vector(value, "Reference positions")
        if not np.isfinite(values).all() or label is not None and not isinstance(label, str):
            raise ValueError("Reference positions must be finite and the optional label must be text")
        for name in ("LabelHorizontalAlignment", "LabelVerticalAlignment", "LabelOrientation", "FontSize", "Alpha",
                     "Interpreter", "FontWeight", "Layer"):
            props.pop(name, None)
        label = props.pop("Label", label)
        style = line_style(spec, **props)
        style.setdefault("color", "#262626")
        self._add([Artist(dim, (v,), {**style, "_text": label}) for v in values], overlay=True)

    def xline(self, x, LineSpec=None, label=None, **properties):
        """Add vertical reference lines to the active 2-D axes.

        Example: plot([1, 3, 2]); xline(2, '--r', 'Event')
        """
        self._constant_lines("axvline", x, LineSpec, label, properties)

    def yline(self, y, LineSpec=None, label=None, **properties):
        """Add horizontal reference lines to the active 2-D axes.

        Example: plot([1, 3, 2]); yline(2, ':k', 'Limit')
        """
        self._constant_lines("axhline", y, LineSpec, label, properties)
