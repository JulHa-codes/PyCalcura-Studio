"""Axes state commands: color limits, second y-axis, linked axes, lighting, annotations and free axes."""

from contextlib import contextmanager

import numpy as np

from .plot_handles_m41 import Handle, HandleGroup, is_handle
from .plot_text_m41 import joined
from .plot_types import Artist, color, line_style, numeric, scalar, switched, vector


def _ratio(value, label):
    ratio = vector(value, label)
    if ratio.size != 3 or not np.all(np.isfinite(ratio) & (ratio > 0)):
        raise ValueError(f"{label} must be three positive numbers")
    return tuple(float(v) for v in ratio)


class PlotState:
    """Commands that configure the current axes; bound by PlotStore."""

    # ------------------------------------------------------------ focus

    @contextmanager
    def _focused(self, handle):
        """Run commands in the axes or figure of a handle and return to the current axes afterwards."""
        handle.check()
        active = self._active
        previous = self._figures.get(active)
        number = handle.number()
        figure = handle.figure
        panel = figure.panel
        base = self._base_axes(figure, handle.axes) if handle.axes is not None else None
        side = base.side if base is not None else None
        self._active = number
        self._focus += 1
        if base is not None:
            figure.panel = next(k for k, a in figure.panels.items() if a is base)
            base.side = "right" if handle.axes is base.twin else "left"
        try:
            yield
        finally:
            self._focus -= 1
            if base is not None:
                base.side = side
                if panel in figure.panels:
                    figure.panel = panel
            if previous is not None and active in self._figures:
                self._active = active

    @staticmethod
    def _base_axes(figure, axes):
        return next(a for a in figure.panels.values() if a is axes or a.twin is axes)

    def _select_axes(self, handle):
        handle.check()
        figure = handle.figure
        self._active = handle.number()
        base = self._base_axes(figure, handle.axes)
        base.side = "right" if handle.axes is base.twin else "left"
        figure.panel = next(k for k, a in figure.panels.items() if a is base)

    def _axes_handle(self):
        axes = self._axes()
        return Handle(self, "axes", self._current(), axes)

    def _targets(self, value):
        """Axes named by handles, by subplot numbers of the current figure, or 'all'."""
        if isinstance(value, Handle):
            return [(value.figure, value.axes)]
        if isinstance(value, HandleGroup):
            return [(h.figure, h.axes) for h in value]
        figure = self._current()
        if isinstance(value, str):
            if value.casefold() != "all":
                raise ValueError("Use axes handles, subplot numbers or 'all'")
            return [(figure, axes) for axes in figure.panels.values()]
        numbers = [int(n) for n in vector(value, "Subplot numbers")]
        if any(n not in figure.panels for n in numbers):
            raise ValueError("The current figure has no axes with that number")
        return [(figure, figure.panels[n]) for n in numbers]

    # ------------------------------------------------------------ axes

    def axes(self, target=None, *, Position=None):
        """Create axes at a Position [left, bottom, width, height] in figure fractions, or select a subplot by number.

        Example: plot([1, 3, 2]); axes(Position=[0.6, 0.6, 0.25, 0.25]); plot([2, 1, 3])
        """
        from .plots import _Axes

        if target is not None and not isinstance(target, str):
            if is_handle(target):
                self._select_axes(target)
            else:
                _, axes = self._targets(target)[0]
                self._select_axes(Handle(self, "axes", self._current(), axes))
            return
        figure = self._current()
        if Position is None:
            if figure.panels and any(axes.items for axes in figure.panels.values()):
                figure.panels[max(figure.panels) + 1] = _Axes(position=(0.13, 0.11, 0.775, 0.815))
                figure.panel = max(figure.panels)
            else:
                self._axes()
        else:
            rectangle = vector(Position, "Position")
            if rectangle.size != 4 or not np.isfinite(rectangle).all() or np.any(rectangle[2:] <= 0):
                raise ValueError("Position must be [left, bottom, width, height] with a positive size")
            if len(figure.panels) == 1 and not next(iter(figure.panels.values())).items \
                    and figure.panels.get(1) is not None and figure.panels[1].position is None and not figure.tiled:
                figure.panels.clear()
            number = max(figure.panels, default=0) + 1
            figure.panels[number] = _Axes(position=tuple(float(v) for v in rectangle))
            figure.panel = number
        self._changed(figure)

    def cla(self, option=None):
        """Remove all graphics from the current axes; 'reset' also restores labels and settings.

        Example: plot([1, 3, 2]); cla()
        """
        from .plots import _Axes

        if option not in (None, "reset"):
            raise ValueError("Use cla() or cla('reset')")
        axes = self._axes()
        if option == "reset":
            fresh = _Axes(cell=axes.cell, position=axes.position)
            vars(axes).update(vars(fresh))
        else:
            axes.items.clear()
            axes.legend = None
        self._changed(self._current())

    def ishold(self):
        """Return whether new graphics are added to the current axes (hold is on).

        Example: hold('on'); ishold()
        """
        return bool(self._figures and self._shared_axes().holding)

    def subtitle(self, label, **properties):
        """Set a second title line below the title of the current axes.

        Example: plot([1, 3, 2]); title('Signal'); subtitle('channel 1')
        """
        self._label("subtitle", label, properties)

    def clim(self, limits=None, high=None):
        """Set or query the data values mapped to the ends of the colormap; 'auto' restores the data range.

        Example: imagesc([[0, 1], [2, 3]]); clim([0, 2]); colorbar()
        """
        axes = self._axes()
        if limits is None:
            if axes.clim is not None:
                return list(axes.clim)
            values = [np.asarray(i.options.get("_c", i.options.get("c", i.args[-1])), dtype=float)
                      for i in axes.items if isinstance(i, Artist) and i.colormapped]
            finite = [v[np.isfinite(v)] for v in values]
            finite = [v for v in finite if v.size]
            return [float(min(v.min() for v in finite)), float(max(v.max() for v in finite))] if finite else [0., 1.]
        if isinstance(limits, str):
            if limits not in ("auto", "manual"):
                raise ValueError("Use 'auto', 'manual' or two increasing limits")
            axes.clim = None if limits == "auto" else tuple(self.clim())
        else:
            pair = vector(limits if high is None else [limits, high], "Color limits")
            if pair.size != 2 or not np.isfinite(pair).all() or pair[0] >= pair[1]:
                raise ValueError("Color limits must be two finite increasing values")
            axes.clim = (float(pair[0]), float(pair[1]))
        self._changed(self._current())

    def caxis(self, limits=None, high=None):
        """Set or query the color limits of the current axes (earlier name of clim).

        Example: imagesc([[0, 1], [2, 3]]); caxis([0, 2])
        """
        return self.clim(limits, high)

    def colororder(self, colors=None):
        """Set the colors that successive lines use, as RGB rows or color names, or query them.

        Example: colororder([[0.8, 0.1, 0.1], [0.1, 0.4, 0.8]]); plot([[1, 3], [2, 2], [3, 1]])
        """
        from matplotlib.colors import to_hex, to_rgb

        from .plot_types import LINE_COLORS

        axes = self._axes()
        if colors is None:
            return np.array([to_rgb(c) for c in axes.colors or LINE_COLORS])
        if isinstance(colors, str):
            colors = None if colors == "default" else [colors]
        if colors is None:
            axes.colors = None
        else:
            rows = colors if isinstance(colors, (tuple, list)) and all(isinstance(c, str) for c in colors) \
                else np.atleast_2d(numeric(colors, "Colors").astype(float))
            chosen = tuple(to_hex(color(c)) for c in rows)
            if not chosen:
                raise ValueError("Supply at least one color")
            for panel in self._current().panels.values():
                panel.colors = chosen
        self._changed(self._current())

    def daspect(self, ratio=None):
        """Set or query the relative lengths of data units along x, y and z; 'auto' restores free scaling.

        Example: plot([0, 4], [0, 1]); daspect([1, 1, 1])
        """
        axes = self._axes()
        if ratio is None:
            return list(axes.data_aspect or (1., 1., 1.))
        axes.data_aspect = None if isinstance(ratio, str) and ratio == "auto" else _ratio(ratio, "The aspect ratio")
        self._changed(self._current())

    def pbaspect(self, ratio=None):
        """Set or query the relative side lengths of the axes box; 'auto' restores the default shape.

        Example: plot([1, 3, 2]); pbaspect([2, 1, 1])
        """
        axes = self._axes()
        if ratio is None:
            return list(axes.box_aspect or (1., 1., 1.))
        axes.box_aspect = None if isinstance(ratio, str) and ratio == "auto" else _ratio(ratio, "The box ratio")
        self._changed(self._current())

    def linkaxes(self, axes="all", option="xy"):
        """Give several subplots common limits: option 'x', 'y', 'xy' or 'off'.

        Pass subplot numbers of the current figure, axes handles or 'all'.

        Example: subplot(2, 1, 1); plot([1, 5]); subplot(2, 1, 2); plot([1, 2, 3]); linkaxes([1, 2], 'x')
        """
        if option not in ("x", "y", "z", "xy", "xz", "yz", "xyz", "off"):
            raise ValueError("Use 'x', 'y', 'xy' or 'off'")
        targets = self._targets(axes)
        self._revision += 1
        group = self._revision
        for figure, target in targets:
            for dim, letter in enumerate("xyz"):
                if option == "off":
                    target.links.pop(dim, None)
                elif letter in option:
                    target.links[dim] = group
            self._changed(figure)

    def yyaxis(self, side):
        """Select the 'left' or 'right' y-axis; following plot and label commands use that side.

        Example: yyaxis('left'); plot([1, 3, 2]); yyaxis('right'); plot([10, 5, 20]); ylabel('rate')
        """
        from .plots import _Axes

        if side not in ("left", "right"):
            raise ValueError("Use 'left' or 'right'")
        figure = self._current()
        if figure.panel is None:
            self._select_panel(1)
        axes = figure.panels[figure.panel]
        if axes.spatial or axes.polar:
            raise ValueError("A second y-axis needs 2-D Cartesian axes")
        if axes.twin is None:
            from .plot_types import LINE_COLORS

            axes.twin = _Axes(holding=axes.holding)
            order = axes.colors or LINE_COLORS
            if not any(axes.items):
                axes.colors = (order[0],)
                axes.ruler_colors[1] = order[0]
            axes.twin.colors = (order[1 % len(order)],)
            axes.twin.ruler_colors[1] = order[1 % len(order)]
        axes.side = side
        self._changed(figure)

    def plotyy(self, x1, y1, x2, y2):
        """Plot two data sets against a left and a right y-axis.

        Example: x = linspace(0, 6, 50); plotyy(x, sin(x), x, exp(x))
        """
        axes = self._axes()
        axes.twin, axes.side = None, "left"
        axes.items.clear()
        self.yyaxis("left")
        self.plot(x1, y1)
        self.yyaxis("right")
        self.plot(x2, y2)
        self.yyaxis("left")

    def hidden(self, state=None):
        """Hide or show the lines behind mesh surfaces with 'on' (hide), 'off' or toggle.

        Example: mesh(peaks(20)); hidden('off')
        """
        axes = self._axes()
        axes.hidden = switched(state, axes.hidden)
        self._changed(self._current())

    def alpha(self, value):
        """Set the transparency of all surfaces, images and filled shapes in the current axes (0 to 1).

        Example: surf(peaks(20)); alpha(0.6)
        """
        from .plot_style_m41 import style_item

        amount = scalar(value, "Transparency", minimum=0)
        for item in self._axes().items:
            if isinstance(item, Artist) and item.method not in ("text", "plot"):
                style_item(item, "FaceAlpha", min(amount, 1))
        self._changed(self._current())

    # ------------------------------------------------------------ light

    def light(self, *, Position=(1, 0, 1), Color=None, Style=None):
        """Add a light source in the direction Position, which shades surfaces.

        Example: surf(peaks(30)); shading('interp'); light(Position=[1, -1, 2])
        """
        direction = vector(Position, "Position")
        if direction.size != 3 or not np.any(direction):
            raise ValueError("Position must be a nonzero [x, y, z] direction")
        axes = self._axes()
        axes.light = (float(np.degrees(np.arctan2(direction[1], direction[0]))),
                      float(np.degrees(np.arctan2(direction[2], np.hypot(*direction[:2])))))
        self._changed(self._current())

    def camlight(self, position="right", elevation=None, style=None):
        """Light surfaces from beside the viewer: 'right', 'left', 'headlight' or angles in degrees.

        Example: surf(peaks(30)); shading('interp'); camlight('left')
        """
        axes = self._axes()
        azimuth, height = axes.view or (-37.5, 30.)
        if isinstance(position, str):
            offsets = {"right": (30, 30), "left": (-30, 30), "headlight": (0, 0), "infinite": (30, 30),
                       "local": (30, 30)}
            if position not in offsets:
                raise ValueError("Use 'right', 'left', 'headlight' or two angles")
            shift, lift = offsets[position]
        else:
            shift = scalar(position, "Azimuth")
            lift = 0. if elevation is None or isinstance(elevation, str) else scalar(elevation, "Elevation")
        axes.light = (azimuth - 90 + shift, height + lift)
        self._changed(self._current())

    def lighting(self, method="flat"):
        """Choose how light shades surfaces: 'flat', 'gouraud', 'phong', or 'none' to turn lights off.

        All shading methods use one light per surface cell.

        Example: surf(peaks(30)); camlight(); lighting('gouraud')
        """
        if method not in ("flat", "gouraud", "phong", "none"):
            raise ValueError("Use 'flat', 'gouraud', 'phong' or 'none'")
        axes = self._axes()
        axes.lighting = method != "none"
        self._changed(self._current())

    def material(self, kind="default"):
        """Set how strongly lit surfaces contrast: 'shiny', 'dull', 'metal' or 'default'.

        Example: surf(peaks(30)); camlight(); material('dull')
        """
        strengths = {"default": 0.7, "shiny": 0.85, "dull": 0.5, "metal": 0.95}
        if isinstance(kind, str) and kind not in strengths:
            raise ValueError("Use 'shiny', 'dull', 'metal' or 'default'")
        axes = self._axes()
        axes.material = strengths.get(kind, 0.7) if isinstance(kind, str) else 0.7
        self._changed(self._current())

    # ------------------------------------------------------------ ticks

    def datetick(self, axis="x", dateformat=None, *options):
        """Label an axis of serial date numbers with dates, optionally in a format such as 'dd.mm.yyyy'.

        Example: t = datenum(2024, 1, 1) + linspace(0, 60, 61); plot(t, t % 7); datetick('x', 'dd.mm')
        """
        if not isinstance(axis, str) or axis not in ("x", "y", "z"):
            options = (dateformat, *options) if dateformat is not None else options
            axis, dateformat = "x", axis
        if isinstance(dateformat, str) and dateformat in ("keeplimits", "keepticks"):
            dateformat = None
        axes = self._axes() if axis == "y" else self._shared_axes()
        axes.date_ticks["xyz".index(axis)] = dateformat if dateformat is not None else "auto"
        self._changed(self._current())

    def _tickformat(self, dim, text):
        axes = self._axes() if dim == 1 else self._shared_axes()
        if text is None:
            return axes.tickformat.get(dim, "%g")
        if text == "auto":
            axes.tickformat.pop(dim, None)
        else:
            presets = {"usd": "$%,.2f", "eur": "\N{EURO SIGN}%,.2f", "percentage": "%g%%", "degrees": "%g\N{DEGREE SIGN}"}
            axes.tickformat[dim] = presets.get(text, str(text))
        self._changed(self._current())

    def xtickformat(self, format=None):
        """Set the number format of the x-axis tick labels, for example '%.2f' or 'percentage'.

        Example: plot([0.1, 0.25, 0.2]); xtickformat('%.1f')
        """
        return self._tickformat(0, format)

    def ytickformat(self, format=None):
        """Set the number format of the y-axis tick labels, for example '%.2f' or 'percentage'.

        Example: plot([10, 25, 20]); ytickformat('percentage')
        """
        return self._tickformat(1, format)

    def clabel(self, contours=None, handle=None, *levels, **properties):
        """Write the level values on the contour lines of the current axes.

        Example: contour(peaks(30)); clabel()
        """
        for item in self._axes().items:
            if isinstance(item, Artist) and item.method in ("contour", "contourf"):
                item.options["_showtext"] = True
        self._changed(self._current())

    # ------------------------------------------------------------ annotations

    def annotation(self, kind, *position, String=None, FontSize=None, Color=None, EdgeColor=None, FaceColor=None,
                   BackgroundColor=None, LineWidth=None, LineStyle="-", HorizontalAlignment="left",
                   VerticalAlignment="top", FitBoxToText=None, Interpreter="tex", FontWeight=None):
        """Draw an annotation in figure fractions: 'line', 'arrow', 'doublearrow', 'textarrow', 'textbox',
        'rectangle' or 'ellipse'.

        Lines and arrows take two x values and two y values, the shapes take [x, y, width, height].

        Example: plot([1, 3, 2]); annotation('textarrow', [0.3, 0.5], [0.6, 0.85], String='peak')
        """
        lines = ("line", "arrow", "doublearrow", "textarrow")
        shapes = ("textbox", "rectangle", "ellipse")
        if kind not in lines + shapes:
            raise ValueError("Unknown annotation type")
        if kind in lines:
            if len(position) == 0:
                position = ([0.3, 0.4], [0.3, 0.4])
            x, y = (vector(v, "Annotation position") for v in position)
            if x.size != 2 or y.size != 2:
                raise ValueError("Supply two x values and two y values")
            place = (float(x[0]), float(y[0]), float(x[1]), float(y[1]))
        else:
            place = tuple(float(v) for v in vector(position[0] if position else [0.3, 0.3, 0.1, 0.1], "Position"))
            if len(place) != 4:
                raise ValueError("Supply [x, y, width, height]")
        paint = None if Color is None else color(Color)
        edge = "none" if EdgeColor == "none" else color(EdgeColor) if EdgeColor is not None else paint or (0, 0, 0, 1)
        fill = BackgroundColor if BackgroundColor is not None else FaceColor
        self._current().annotations.append({
            "kind": kind, "place": place, "text": "" if String is None else joined(String),
            "fontsize": None if FontSize is None else scalar(FontSize, "FontSize", minimum=0, strict=True),
            "color": paint or (0, 0, 0, 1), "edge": edge, "bold": FontWeight == "bold",
            "fill": None if fill is None or isinstance(fill, str) and fill == "none" else color(fill),
            "width": 0.8 if LineWidth is None else scalar(LineWidth, "LineWidth", minimum=0),
            "style": LineStyle, "ha": HorizontalAlignment, "interpreter": Interpreter,
            "va": {"middle": "center", "cap": "top"}.get(VerticalAlignment, VerticalAlignment)})
        self._changed(self._current())

    # ------------------------------------------------------------ animation and files

    def animatedline(self, x=None, y=None, **properties):
        """Start a line that grows with addpoints; returns the line.

        Example: h = animatedline(Color='r'); [addpoints(h, k, k**2) for k in range(5)]
        """
        from .plots import _series

        xs = vector([] if x is None else x, "Line data")
        ys = vector([] if y is None else y, "Line data")
        options = {k: v for k, v in properties.items() if k != "MaximumNumPoints"}
        item = _series(xs, ys, line_style(None, **options))
        spatial, polar = self._overlay_state()
        if spatial or polar:
            raise ValueError("An animated line needs 2-D Cartesian axes")
        self._add([item], overlay=True)
        return Handle(self, "item", self._current(), self._axes(), item)

    def addpoints(self, line, x, y):
        """Append points to a line created with animatedline.

        Example: h = animatedline(); addpoints(h, [1, 2, 3], [2, 1, 4])
        """
        from .plot_handles_m41 import replace_data

        item = self._animated(line)
        xs, ys = vector(x, "Line data"), vector(y, "Line data")
        if xs.size != ys.size:
            raise ValueError("Supply equal numbers of x and y values")
        replace_data(item, {"xdata": np.append(item.x, xs), "ydata": np.append(item.y, ys)})
        self._changed(line.figure)

    def clearpoints(self, line):
        """Remove all points of an animated line.

        Example: h = animatedline([1, 2], [3, 4]); clearpoints(h)
        """
        from .plot_handles_m41 import replace_data

        replace_data(self._animated(line), {"xdata": [], "ydata": []})
        self._changed(line.figure)

    def getpoints(self, line):
        """Return the x and y values of an animated line as row vectors.

        Example: h = animatedline([1, 2], [3, 4]); x, y = getpoints(h)
        """
        item = self._animated(line)
        return item.x.reshape(1, -1).copy(), item.y.reshape(1, -1).copy()

    @staticmethod
    def _animated(line):
        if not isinstance(line, Handle) or line.kind != "item" or isinstance(line.item, Artist):
            raise ValueError("Supply the line returned by animatedline")
        line.check()
        return line.item

    def getframe(self, figure=None):
        """Capture a figure as a structure with the image in cdata (height x width x 3, uint8) and a colormap.

        Example: plot([1, 3, 2]); frame = getframe()
        """
        from matplotlib.backends.backend_agg import FigureCanvasAgg

        from .container_types_m26 import CellArray, StructArray
        from .plot_render import render

        canvas = self._current() if figure is None else self._lookup(int(scalar(figure, "Figure")))
        image, _ = render(canvas, size=(5.6, 4.2), dpi=100)
        renderer = image.canvas if isinstance(image.canvas, FigureCanvasAgg) else FigureCanvasAgg(image)
        renderer.draw()
        pixels = np.asarray(renderer.buffer_rgba())[:, :, :3].copy()
        return StructArray(("cdata", "colormap"), CellArray((1, 1), [{"cdata": pixels, "colormap": np.zeros((0, 0))}]))

    def saveas(self, figure, filename, format=None):
        """Save a figure by number in the format of the file name: PNG, PDF, SVG, JPEG, TIFF or EPS.

        Example: f = figure(); plot([1, 3, 2]); saveas(f, 'signal.png')
        """
        from pathlib import Path

        target = Path(str(filename))
        kinds = {"png": "png", "pdf": "pdf", "svg": "svg", "jpg": "jpg", "jpeg": "jpg", "tif": "tiff", "tiff": "tiff",
                 "eps": "eps", "epsc": "eps"}
        wanted = kinds.get(str(format or target.suffix[1:] or "png").casefold())
        if wanted is None:
            raise ValueError("Choose PNG, PDF, SVG, JPEG, TIFF or EPS as output format")
        if format is not None and kinds.get(target.suffix[1:].casefold()) != wanted:
            target = target.with_name(target.name + "." + wanted)
        self._export(target, figure, 150, None, set(kinds) | set(kinds.values()))
