"""Annotations, polygons, pie, vector-field, polar, pseudocolor, image and function plots."""

import numpy as np

from .catalog import _integer
from .plot_types import (DEFAULT_COLORMAP, LINE_COLORS, Artist, _grid_centers, _surface_data, color,
                         ensure_colormap, line_style, numeric, scalar, vector)


_HORIZONTAL = {"left": "left", "center": "center", "right": "right"}
_VERTICAL = {"middle": "center", "top": "top", "bottom": "bottom", "baseline": "baseline", "cap": "top"}


def _text_options(FontSize, Color, HorizontalAlignment, VerticalAlignment, Rotation, FontWeight):
    horizontal = _HORIZONTAL.get(str(HorizontalAlignment).casefold())
    vertical = _VERTICAL.get(str(VerticalAlignment).casefold())
    if horizontal is None or vertical is None:
        raise ValueError("Alignment must be left/center/right and middle/top/bottom/baseline/cap")
    options = {"ha": horizontal, "va": vertical, "rotation": scalar(Rotation, "Rotation"), "clip_on": True}
    if FontSize is not None:
        options["fontsize"] = scalar(FontSize, "FontSize", minimum=0, strict=True)
    if Color is not None:
        options["color"] = color(Color)
    if FontWeight is not None:
        if str(FontWeight).casefold() not in ("normal", "bold"):
            raise ValueError("FontWeight must be 'normal' or 'bold'")
        options["fontweight"] = str(FontWeight).casefold()
    return options


def _labels(value, count):
    if isinstance(value, str):
        return [value] * count
    if isinstance(value, (tuple, list)):
        items = [str(v) for v in value]
        if len(items) == 1:
            return items * count
        if len(items) != count:
            raise ValueError("Supply one text or one text per point")
        return items
    numbers = np.asarray(value)
    if numbers.dtype.kind in "biuf":
        return [format(float(v), "g") for v in numbers.ravel()] * (count if numbers.size == 1 else 1)
    raise ValueError("Text must be a string, a cell array of strings or numbers")


def _polygon_color(c, count, index, values):
    if c is None:
        return LINE_COLORS[index % len(LINE_COLORS)]
    if isinstance(c, str):
        return color(c)
    data = numeric(c, "Color").astype(float)
    if data.size == 3 and count != 3 or data.shape in ((1, 3), (3,)):
        if np.any((data < 0) | (data > 1)):
            raise ValueError("RGB colors must lie between zero and one")
        return tuple(data.ravel()) + (1.0,)
    flat = data.ravel() if data.ndim < 2 or 1 in data.shape else data.mean(axis=0)
    if flat.size not in (1, count):
        raise ValueError("Supply a color name, an RGB triple or one color value per polygon")
    value = flat[0] if flat.size == 1 else flat[index]
    low, high = (values.min(), values.max()) if values.size else (0, 1)
    position = 0.5 if high == low else (value - low) / (high - low)
    return tuple(ensure_colormap()[DEFAULT_COLORMAP](float(position)))


def _function_values(function, points):
    """Evaluate a callable or symbolic expression at many points, vectorized where possible."""
    try:
        import sympy

        if isinstance(function, sympy.Basic):
            symbols = sorted(function.free_symbols, key=lambda s: s.name)
            if len(symbols) > 1:
                raise ValueError("A symbolic expression for this plot must have one variable")
            callable_ = sympy.lambdify(symbols or [sympy.Symbol("x")], function, "numpy")
            with np.errstate(all="ignore"):
                return np.broadcast_to(np.asarray(callable_(points), dtype=float), points.shape).copy()
    except ImportError:
        pass
    if not callable(function):
        raise ValueError("Supply a function such as lambda x: sin(x)")
    with np.errstate(all="ignore"):
        try:
            values = np.asarray(function(points), dtype=float)
            if values.shape == points.shape:
                return values
        except (TypeError, ValueError, IndexError, ZeroDivisionError):
            pass
        return np.array([_point_value(function, p) for p in points], dtype=float)


def _point_value(function, point):
    try:
        return float(np.real(np.asarray(function(point))).reshape(-1)[0])
    except (ZeroDivisionError, ValueError, OverflowError):
        return np.nan


class PlotExtras:
    """Further chart and annotation commands bound by PlotStore to the current axes."""

    def _overlay_state(self):
        axes = self._axes()
        return (axes.spatial, axes.polar) if axes.items else (False, False)

    def text(self, x, y, z_or_text, text=None, *, FontSize=None, Color=None, HorizontalAlignment="left",
             VerticalAlignment="middle", Rotation=0, FontWeight=None, Interpreter=None):
        """Place text at data coordinates; vectors of positions place one text per point.

        Use text(x, y, txt) or text(x, y, z, txt) in 3-D axes. Text is added to the axes
        without replacing their contents.

        Example: plot([0, 1, 2], [0, 1, 0]); text(1, 1, 'peak', VerticalAlignment='bottom')
        """
        spatial_text = text is not None
        content = text if spatial_text else z_or_text
        xs, ys = vector(x, "Text x"), vector(y, "Text y")
        zs = vector(z_or_text, "Text z") if spatial_text else None
        labels = _labels(content, xs.size)
        if ys.size != xs.size or (zs is not None and zs.size != xs.size) or len(labels) != xs.size:
            raise ValueError("Text positions and texts must have equal counts")
        options = _text_options(FontSize, Color, HorizontalAlignment, VerticalAlignment, Rotation, FontWeight)
        spatial, polar = self._overlay_state()
        spatial = spatial or spatial_text
        items = []
        for k, label in enumerate(labels):
            position = (xs[k], ys[k], zs[k] if zs is not None else 0.0) if spatial else (xs[k], ys[k])
            items.append(Artist("text", (*position, label), dict(options)))
        self._add(items, spatial=spatial, polar=polar, overlay=True)

    def line(self, x, y, z=None, **properties):
        """Draw lines from coordinate vectors or matrix columns without replacing the axes contents.

        Accepts Color, LineWidth, LineStyle, Marker, MarkerSize and DisplayName.

        Example: plot([0, 4], [0, 4]); line([0, 4], [4, 0], Color='r', LineStyle='--')
        """
        from .plot_types import line_pairs
        from .plots import _series

        style = line_style(None, **properties)
        spatial, polar = self._overlay_state()
        if z is not None:
            points = [vector(v, "Line coordinates") for v in (x, y, z)]
            if any(p.size != points[0].size for p in points):
                raise ValueError("Line coordinate vectors must have equal lengths")
            self._add([Artist("plot", tuple(points), style)], spatial=True, overlay=True)
            return
        if spatial or polar:
            items = [Artist("plot", (a, b, np.zeros_like(a)) if spatial else (a, b), style)
                     for a, b in line_pairs(x, y)]
            self._add(items, spatial=spatial, polar=polar, overlay=True)
            return
        self._add([_series(a, b, style) for a, b in line_pairs(x, y)], overlay=True)

    def _polygons(self, arguments, properties, overlay):
        args = list(arguments)
        groups = []
        while args:
            if len(args) < 3:
                raise ValueError("Supply X, Y and a color for each polygon set")
            x, y, c, *args = args
            groups.append((numeric(x, "X").astype(float), numeric(y, "Y").astype(float), c))
        options = {}
        for key, value in properties.items():
            if key == "FaceColor":
                options["facecolor"] = "none" if str(value).casefold() == "none" else color(value)
            elif key == "EdgeColor":
                options["edgecolor"] = "none" if str(value).casefold() == "none" else color(value)
            elif key == "FaceAlpha":
                options["alpha"] = scalar(value, key, minimum=0)
            elif key == "LineWidth":
                options["linewidth"] = scalar(value, key, minimum=0)
            elif key == "LineStyle":
                options["linestyle"] = value
            elif key == "DisplayName":
                options["label"] = str(value)
            else:
                raise ValueError(f"Unsupported polygon property: {key}")
        items = []
        index = 0
        for x, y, c in groups:
            xs = x.reshape(-1, 1) if x.ndim < 2 or 1 in x.shape else x
            ys = y.reshape(-1, 1) if y.ndim < 2 or 1 in y.shape else y
            if xs.shape != ys.shape:
                raise ValueError("X and Y must have the same size")
            values = np.asarray(c, dtype=float).ravel() if not isinstance(c, str) and np.asarray(c).dtype.kind in "biuf" \
                else np.zeros(0)
            for column in range(xs.shape[1]):
                face = _polygon_color(c, xs.shape[1], column, values)
                style = {"facecolor": face, "edgecolor": "black", "linewidth": 0.5, **options}
                items.append(Artist("fill", (xs[:, column], ys[:, column]), style))
                index += 1
        spatial, polar = self._overlay_state() if overlay else (False, False)
        self._add(items, spatial=spatial, polar=polar, overlay=overlay)

    def fill(self, *arguments, **properties):
        """Fill 2-D polygons given by X, Y and a color; matrix columns give one polygon each.

        The color is a name, an RGB triple or one value per polygon mapped through the colormap.
        Accepts FaceColor, EdgeColor, FaceAlpha, LineWidth and DisplayName.

        Example: fill([0, 1, 0.5], [0, 0, 1], 'r')
        """
        self._polygons(arguments, properties, overlay=False)

    def patch(self, *arguments, Faces=None, Vertices=None, **properties):
        """Add filled polygons to the axes without replacing their contents.

        Use patch(X, Y, C) like fill, or patch(Faces=F, Vertices=V, FaceColor=c) with 1-based
        vertex indices per face row (NaN ends a shorter face). Vertices with three columns draw in space and
        FaceVertexCData colors faces by numbers or RGB rows. A structure with the fields faces and vertices,
        as returned by isosurface, works as well, and patch(X, Y, Z, C) draws polygons in space.

        Example: patch([0, 1, 1, 0], [0, 0, 1, 1], 'g', FaceAlpha=0.5)
        """
        from .container_types_m26 import StructArray

        if len(arguments) == 1 and isinstance(arguments[0], (dict, StructArray)):
            record = arguments[0] if isinstance(arguments[0], dict) else arguments[0]._records.ravel()[0]
            fields = {str(k).casefold(): v for k, v in record.items()}
            if "faces" not in fields or "vertices" not in fields:
                raise ValueError("The structure needs the fields faces and vertices")
            Faces, Vertices, arguments = fields["faces"], fields["vertices"], ()
            if "facevertexcdata" in fields and np.size(fields["facevertexcdata"]):
                properties.setdefault("FaceVertexCData", fields["facevertexcdata"])
        if Faces is not None or Vertices is not None:
            if Faces is None or Vertices is None or arguments:
                raise ValueError("Supply both Faces and Vertices")
            if np.ndim(Vertices) == 2 and np.shape(Vertices)[1] == 3 or "FaceVertexCData" in properties:
                self._faces(Faces, Vertices, properties)
                return
            faces = np.atleast_2d(numeric(Faces, "Faces").astype(float))
            vertices = numeric(Vertices, "Vertices").astype(float)
            if vertices.ndim != 2 or vertices.shape[1] < 2:
                raise ValueError("Vertices must have two or three columns")
            face_color = properties.pop("FaceColor", None)
            for row in faces:
                index = row[np.isfinite(row)].astype(int) - 1
                if index.size and (index.min() < 0 or index.max() >= vertices.shape[0]):
                    raise ValueError("Face indices must refer to existing vertices")
                polygon = vertices[index]
                self._polygons((polygon[:, 0], polygon[:, 1], face_color if face_color is not None else "b"),
                               properties, overlay=True)
            return
        if len(arguments) == 4:
            x, y, z = (numeric(v, "Coordinates").astype(float) for v in arguments[:3])
            x, y, z = (v.reshape(-1, 1) if v.ndim < 2 or 1 in v.shape else v for v in (x, y, z))
            if not x.shape == y.shape == z.shape:
                raise ValueError("X, Y and Z must have the same size")
            faces = np.arange(1., x.size + 1).reshape(x.shape, order="F").T
            c = arguments[3]
            if isinstance(c, str) or np.size(c) == 3 and x.shape[1] != 3:
                properties.setdefault("FaceColor", c)
            else:
                values = numeric(c, "Color").astype(float)
                properties["FaceVertexCData"] = values.reshape(-1, 1) if values.size == x.shape[1] else \
                    values.reshape(x.shape, order="F").mean(axis=0).reshape(-1, 1) if values.size == x.size else values
            self._faces(faces, np.column_stack([v.ravel(order="F") for v in (x, y, z)]), properties)
            return
        self._polygons(arguments, properties, overlay=True)

    def _faces(self, faces, vertices, properties):
        """Polygons between vertices in the plane or in space, with one color or colors by value."""
        faces = np.atleast_2d(numeric(faces, "Faces").astype(float))
        vertices = numeric(vertices, "Vertices").astype(float)
        if vertices.ndim != 2 or vertices.shape[1] not in (2, 3):
            raise ValueError("Vertices must have two or three columns")
        used = faces[np.isfinite(faces)]
        if used.size and (used.min() < 1 or used.max() > len(vertices)):
            raise ValueError("Face indices must refer to existing vertices")
        options = dict(properties)
        data = options.pop("FaceVertexCData", None)
        face, edge = options.pop("FaceColor", None), options.pop("EdgeColor", "k")
        alpha = options.pop("FaceAlpha", None)
        style = {"linewidth": scalar(options.pop("LineWidth", 0.5), "LineWidth", minimum=0),
                 "edgecolor": "none" if str(edge).casefold() == "none" else color(edge) if isinstance(edge, str) and
                 str(edge).casefold() not in ("flat", "interp") or not isinstance(edge, str) else "black"}
        if options.pop("LineStyle", "-") == "none":
            style["edgecolor"] = "none"
        if "DisplayName" in options:
            style["label"] = str(options.pop("DisplayName"))
        for ignored in ("FaceLighting", "EdgeLighting", "AmbientStrength", "DiffuseStrength", "SpecularStrength",
                        "SpecularExponent", "BackFaceLighting", "EdgeAlpha", "CDataMapping"):
            options.pop(ignored, None)
        if options:
            raise ValueError(f"Unsupported polygon property: {next(iter(options))}")
        if alpha is not None and not isinstance(alpha, str):
            style["alpha"] = scalar(alpha, "FaceAlpha", minimum=0)
        named = isinstance(face, str) and face.casefold() in ("flat", "interp")
        if face is not None and not named:
            style["facecolor"] = "none" if str(face).casefold() == "none" else color(face)
        elif data is not None:
            values = numeric(data, "FaceVertexCData").astype(float)
            values = values.reshape(-1, 1) if values.ndim < 2 or values.shape[0] == 1 and values.shape[1] != 3 else values
            if len(values) == len(vertices) and len(values) != len(faces):
                index = np.where(np.isfinite(faces), faces, 1).astype(int) - 1
                weight = np.isfinite(faces)[:, :, None]
                values = (values[index] * weight).sum(axis=1) / weight.sum(axis=1)
            if len(values) == 1:
                values = np.repeat(values, len(faces), axis=0)
            if len(values) != len(faces) or values.shape[1] not in (1, 3):
                raise ValueError("FaceVertexCData needs one row per face or vertex")
            if values.shape[1] == 1:
                low, high = np.nanmin(values), np.nanmax(values)
                share = (values[:, 0] - low) / (high - low) if high > low else np.full(len(values), 0.5)
                style["facecolor"] = [tuple(c) for c in ensure_colormap()[DEFAULT_COLORMAP](share)]
            else:
                style["facecolor"] = [tuple(c) for c in np.clip(values, 0, 1)]
        else:
            style["facecolor"] = LINE_COLORS[0]
        spatial = vertices.shape[1] == 3
        if not spatial:
            fills = style["facecolor"]
            _, polar = self._overlay_state()
            items = []
            for k, row in enumerate(faces):
                polygon = vertices[row[np.isfinite(row)].astype(int) - 1]
                single = {**style, "facecolor": fills[k] if isinstance(fills, list) else fills}
                items.append(Artist("fill", (polygon[:, 0], polygon[:, 1]), single))
            self._add(items, spatial=False, polar=polar, overlay=True)
            return
        polygons = tuple(vertices[row[np.isfinite(row)].astype(int) - 1] for row in faces)
        self._overlay_state()
        self._add([Artist("_polygons", (polygons,), style)], spatial=True, overlay=True)

    def pie(self, x, explode=None, labels=None):
        """Draw a pie chart of nonnegative values; a total below one draws a partial pie.

        explode offsets slices with nonzero entries; labels replaces the percentages.

        Example: pie([3, 2, 5], [0, 1, 0])
        """
        values = vector(x, "Pie data")
        if np.any(values < 0) or not np.isfinite(values).all():
            raise ValueError("Pie data must be finite and nonnegative")
        total = values.sum()
        if total <= 0:
            raise ValueError("Pie data must have a positive sum")
        if isinstance(explode, (str, tuple, list)) and labels is None and \
                (isinstance(explode, str) or all(isinstance(v, str) for v in explode)):
            explode, labels = None, explode
        share = values / total if total > 1 else values
        if labels is None:
            names = [f"{round(100 * v):g}%" for v in share]
        else:
            names = _labels(labels, values.size)
        offsets = np.zeros(values.size) if explode is None else (vector(explode, "Explode") != 0) * 0.1
        if offsets.size != values.size:
            raise ValueError("Supply one explode entry per slice")
        options = {"explode": offsets, "labels": names, "startangle": 90, "counterclock": False,
                   "normalize": bool(total > 1), "colors": [LINE_COLORS[k % len(LINE_COLORS)]
                                                            for k in range(values.size)],
                   "wedgeprops": {"edgecolor": "black", "linewidth": 0.5}}
        self._add([Artist("pie", (values,), options)])
        axes = self._axes()
        axes.aspect, axes.visible, axes.chart = "equal", False, "pie"
        self._changed(self._current())

    def quiver(self, *arguments, **properties):
        """Draw a vector field of arrows (U, V) at positions (X, Y); arrows scale to the grid spacing.

        Use quiver(U, V) or quiver(X, Y, U, V), an optional scale factor (0 turns
        scaling off) and an optional LineSpec color.

        Example: X, Y = meshgrid(linspace(-2, 2, 5)); quiver(X, Y, -Y, X)
        """
        args = list(arguments)
        spec = args.pop() if args and isinstance(args[-1], str) else None
        factor = 1.0
        if len(args) in (3, 5):
            factor = scalar(args.pop(), "Scale", minimum=0)
        if len(args) == 2:
            u, v = (numeric(a, "Vector").astype(float) for a in args)
            rows, columns = np.atleast_2d(u).shape
            x, y = np.meshgrid(np.arange(1, columns + 1), np.arange(1, rows + 1))
        elif len(args) == 4:
            x, y, u, v = (numeric(a, "Vector").astype(float) for a in args)
        else:
            raise ValueError("Use quiver(U, V) or quiver(X, Y, U, V)")
        u, v = np.atleast_2d(u), np.atleast_2d(v)
        if u.shape != v.shape:
            raise ValueError("U and V must have the same size")
        if np.size(x) != u.size or np.size(y) != u.size:
            if np.size(x) == u.shape[1] and np.size(y) == u.shape[0]:
                x, y = np.meshgrid(vector(x), vector(y))
            else:
                raise ValueError("X and Y must match U and V or give their column and row positions")
        x, y, u, v = (np.ravel(a) for a in (x, y, u, v))
        style = line_style(spec, **properties)
        lengths = np.hypot(u, v)
        multiplier = 1.0
        if factor and lengths.size and np.nanmax(lengths) > 0:
            span_x = np.ptp(x) if x.size > 1 else 1.0
            span_y = np.ptp(y) if y.size > 1 else 1.0
            count = max(x.size, 1)
            spacing = np.sqrt(max(span_x, 1e-12) * max(span_y, 1e-12) / count) if count > 1 else 1.0
            multiplier = factor * 0.9 * spacing / np.nanmax(lengths)
        options = {"angles": "xy", "scale_units": "xy", "scale": 1 / multiplier if multiplier else 1.0,
                   "color": style.get("color", LINE_COLORS[0]), "width": 0.004}
        if "label" in style:
            options["label"] = style["label"]
        self._add([Artist("quiver", (x, y, u, v), options)])

    def polarplot(self, theta, rho=None, LineSpec=None, **properties):
        """Plot radius against angle in radians on polar axes.

        Use polarplot(rho) for angles at equal steps, or polarplot(theta, rho, LineSpec).

        Example: t = linspace(0, 2*pi(), 200); polarplot(t, 1 + cos(t))
        """
        if isinstance(rho, str) and LineSpec is None:
            rho, LineSpec = None, rho
        if rho is None:
            radius = vector(theta, "Radius")
            angle = np.linspace(0, 2 * np.pi, radius.size, endpoint=False) if radius.size else radius
        else:
            angle, radius = vector(theta, "Angle"), vector(rho, "Radius")
            if angle.size != radius.size:
                raise ValueError("Angle and radius vectors must have equal lengths")
        self._add([Artist("plot", (angle, radius), line_style(LineSpec, **properties))], polar=True)

    def polar(self, theta, rho=None, LineSpec=None, **properties):
        """Plot radius against angle in radians on polar axes (same as polarplot).

        Example: t = linspace(0, 2*pi(), 100); polar(t, sin(2*t))
        """
        self.polarplot(theta, rho, LineSpec, **properties)

    def pcolor(self, *coordinates):
        """Draw a pseudocolor grid of cells; each cell takes the color of its lower-left vertex value.

        Use pcolor(C) or pcolor(X, Y, C). shading('interp') blends the colors.

        Example: pcolor(peaks(20)); colorbar()
        """
        self._add([Artist("pcolormesh", _surface_data(coordinates), {}, colormapped=True)])

    def _with_contours(self, method, coordinates, options):
        x, y, z = _surface_data(coordinates)
        floor = float(np.nanmin(z))
        self._add([Artist(method, (x, y, z), options, colormapped=method == "plot_surface"),
                   Artist("contour", (x, y, z), {"zdir": "z", "offset": floor}, colormapped=True)], spatial=True)

    def surfc(self, *coordinates):
        """Draw a colored 3-D surface with a contour plot beneath it.

        Example: surfc(peaks(25))
        """
        self._with_contours("plot_surface", coordinates, {})

    def meshc(self, *coordinates):
        """Draw a wireframe surface with a contour plot beneath it.

        Example: meshc(peaks(20))
        """
        self._with_contours("plot_wireframe", coordinates, {"linewidth": 0.65})

    def contour3(self, *coordinates, levels=None):
        """Draw contour lines of Z at their heights in 3-D axes, with an optional level count or list.

        Example: contour3(peaks(30), 15)
        """
        if len(coordinates) in (2, 4) and levels is None:
            *coordinates, levels = coordinates
        options = {}
        if levels is not None:
            if np.ndim(levels) == 0 or np.size(levels) == 1:
                options["levels"] = _integer(scalar(levels, "Level count"), 1, "Level count")
            else:
                options["levels"] = vector(levels, "Contour levels")
        self._add([Artist("contour", _surface_data(coordinates), options, True)], spatial=True)

    def fplot(self, function, limits=None, LineSpec=None, *more, **properties):
        """Plot a function of one variable over an interval (default [-5, 5]).

        Accepts a Python function or a symbolic expression. fplot(xf, yf, [tmin, tmax])
        plots a parametric curve.

        Example: fplot(lambda x: sin(x) / x, [-10, 10])
        """
        from .plots import _series

        if callable(limits) or _is_symbolic(limits):
            interval, spec = (-5, 5), None
            for item in (LineSpec, *more):
                if isinstance(item, str):
                    spec = item
                elif item is not None:
                    interval = item
            bounds = vector(interval, "Interval")
            if bounds.size != 2 or not bounds[0] < bounds[1]:
                raise ValueError("The interval must be two increasing values")
            t = np.linspace(bounds[0], bounds[1], 1001)
            x, y = _function_values(function, t), _function_values(limits, t)
        else:
            spec = LineSpec
            if isinstance(limits, str):
                limits, spec = None, limits
            bounds = vector((-5, 5) if limits is None else limits, "Interval")
            if bounds.size != 2 or not bounds[0] < bounds[1]:
                raise ValueError("The interval must be two increasing values")
            x = np.linspace(bounds[0], bounds[1], 1001)
            y = _function_values(function, x)
        y = np.where(np.isfinite(y), y, np.nan)
        self._add([_series(x, y, line_style(spec, **properties))])

    def fimplicit(self, function, limits=(-5, 5), LineSpec=None, **properties):
        """Plot the curve f(x, y) = 0 of a function of two variables over [xmin xmax ymin ymax].

        Example: fimplicit(lambda x, y: x**2 + y**2 - 4)
        """
        if isinstance(limits, str) and LineSpec is None:
            limits, LineSpec = (-5, 5), limits
        bounds = vector(limits, "Interval")
        if bounds.size == 2:
            bounds = np.concatenate((bounds, bounds))
        if bounds.size != 4 or bounds[0] >= bounds[1] or bounds[2] >= bounds[3]:
            raise ValueError("Limits must be [min max] or [xmin xmax ymin ymax]")
        x, y = np.meshgrid(np.linspace(bounds[0], bounds[1], 301), np.linspace(bounds[2], bounds[3], 301))
        if _is_symbolic(function):
            import sympy

            symbols = sorted(function.free_symbols, key=lambda s: s.name)
            evaluate = sympy.lambdify(symbols, function, "numpy")
            values = np.broadcast_to(np.asarray(evaluate(x, y), dtype=float), x.shape)
        else:
            try:
                values = np.asarray(function(x, y), dtype=float)
                if values.shape != x.shape:
                    raise ValueError
            except (TypeError, ValueError):
                values = np.vectorize(lambda a, b: float(function(a, b)))(x, y)
        style = line_style(LineSpec, **properties)
        options = {"levels": [0.0], "colors": [style.get("color", LINE_COLORS[0])],
                   "linewidths": style.get("linewidth", 1.5)}
        self._add([Artist("contour", (x, y, values), options)])

    def imshow(self, image, display_range=None, *, Colormap=None):
        """Show a grayscale, binary, RGB or indexed image with square pixels and no axes.

        Grayscale doubles span [0, 1] and integers their type range; display_range sets
        [low high] and [] the data range. imshow(X, map) shows an indexed image.
        A file name reads the image first.

        Example: imshow(rand(64, 64))
        """
        if isinstance(image, str):
            from .file_io_m33 import imread

            image = imread(image)
        data = np.asarray(image)
        if data.dtype.kind not in "biuf" or data.ndim not in (2, 3) or data.ndim == 3 and data.shape[2] not in (3, 4):
            raise ValueError("An image is an M-by-N or M-by-N-by-3 numeric or logical array")
        options = {"interpolation": "nearest", "origin": "upper", "aspect": "equal"}
        mapped = False
        if display_range is not None and np.ndim(display_range) == 2 and np.shape(display_range)[1] == 3 \
                and np.shape(display_range)[0] > 1 and data.ndim == 2:
            table = np.asarray(display_range, dtype=float)
            index = data.astype(int) if data.dtype.kind in "iu" else data.astype(int) - 1
            data = table[np.clip(index, 0, table.shape[0] - 1)]
        elif data.ndim == 3:
            if data.dtype.kind == "f":
                data = np.clip(data, 0, 1)
            elif data.dtype != np.uint8:
                data = data.astype(float) / np.iinfo(data.dtype).max if data.dtype.kind in "iu" else data.astype(float)
        else:
            if data.dtype.kind == "b":
                low, high = 0, 1
            elif data.dtype.kind in "iu":
                info = np.iinfo(data.dtype)
                low, high = info.min, info.max
            else:
                low, high = 0.0, 1.0
            if display_range is not None:
                bounds = vector(display_range, "Display range")
                if bounds.size == 0:
                    finite = data[np.isfinite(data)] if data.dtype.kind == "f" else data
                    low, high = (float(finite.min()), float(finite.max())) if finite.size else (0, 1)
                elif bounds.size == 2 and bounds[0] < bounds[1]:
                    low, high = bounds
                else:
                    raise ValueError("The display range is [low high] with low < high, or []")
            options.update(vmin=float(low), vmax=float(high))
            if Colormap is not None:
                mapped = True
                self.colormap(Colormap)
            else:
                options["cmap"] = "gray"
        self._add([Artist("imshow", (data.astype(float) if data.dtype.kind == "b" else data,), options, mapped)])
        axes = self._axes()
        axes.visible, axes.aspect, axes.chart = False, "image", "imshow"
        self._changed(self._current())

    def image(self, *coordinates):
        """Display an RGB image or a matrix of colormap indices (1 is the first color).

        Use image(C) or image(x, y, C) with pixel-center coordinates.

        Example: image(magic(8)); colormap('turbo')
        """
        if len(coordinates) not in (1, 3):
            raise ValueError("Supply C or x, y, C")
        data = numeric(coordinates[-1], "Image data")
        if data.ndim not in (2, 3) or not data.size:
            raise ValueError("Image data must be a nonempty matrix or an M-by-N-by-3 array")
        rows, columns = data.shape[:2]
        x = (0.5, columns + 0.5) if len(coordinates) == 1 else _grid_centers(coordinates[0], columns)
        y = (0.5, rows + 0.5) if len(coordinates) == 1 else _grid_centers(coordinates[1], rows)
        options = {"origin": "upper", "extent": (*x, y[1], y[0]), "aspect": "auto", "interpolation": "nearest"}
        if data.ndim == 3:
            rgb = data.astype(float) / 255 if data.dtype == np.uint8 else np.clip(data.astype(float), 0, 1)
            self._add([Artist("imshow", (rgb,), options)])
            return
        cmap = self._axes().cmap
        length = len(cmap) if isinstance(cmap, np.ndarray) else 256
        options.update(vmin=0.5, vmax=length + 0.5)
        self._add([Artist("imshow", (data.astype(float),), options, True)])

    def heatmap(self, *arguments, Title=None, XLabel=None, YLabel=None, CellLabelFormat="%.3g",
                ColorbarVisible=True):
        """Draw a heat map of a matrix with a value label in each cell.

        Use heatmap(C) or heatmap(xvalues, yvalues, C) with labels for the columns and rows.

        Example: heatmap(['a', 'b'], ['r1', 'r2', 'r3'], [[1, 2], [3, 4], [5, 6]])
        """
        if len(arguments) == 1:
            data = numeric(arguments[0], "Color data").astype(float)
            xlabels = ylabels = None
        elif len(arguments) == 3:
            data = numeric(arguments[2], "Color data").astype(float)
            xlabels = _labels(arguments[0], data.shape[1] if data.ndim == 2 else 1)
            ylabels = _labels(arguments[1], data.shape[0] if data.ndim == 2 else 1)
        else:
            raise ValueError("Use heatmap(C) or heatmap(xvalues, yvalues, C)")
        if data.ndim != 2 or not data.size:
            raise ValueError("Color data must be a nonempty matrix")
        rows, columns = data.shape
        finite = data[np.isfinite(data)]
        low, high = (finite.min(), finite.max()) if finite.size else (0, 1)
        items = [Artist("imshow", (data,), {"origin": "upper", "aspect": "auto", "interpolation": "nearest",
                                            "extent": (0.5, columns + 0.5, rows + 0.5, 0.5)}, True)]
        middle = (low + high) / 2
        for r in range(rows):
            for c in range(columns):
                value = data[r, c]
                if not np.isfinite(value):
                    continue
                label = CellLabelFormat % value if CellLabelFormat else ""
                shade = "white" if value < middle else "black"
                items.append(Artist("text", (c + 1, r + 1, label), {"ha": "center", "va": "center",
                                                                    "color": shade, "fontsize": 8}))
        self._add(items)
        axes = self._axes()
        axes.ticks[0] = tuple(float(v) for v in range(1, columns + 1))
        axes.ticks[1] = tuple(float(v) for v in range(1, rows + 1))
        axes.ticklabels[0] = tuple(xlabels) if xlabels else tuple(str(v) for v in range(1, columns + 1))
        axes.ticklabels[1] = tuple(ylabels) if ylabels else tuple(str(v) for v in range(1, rows + 1))
        axes.colorbar = bool(ColorbarVisible)
        axes.grid = False
        axes.chart, axes.chart_ticks = "heatmap", True
        if Title is not None:
            axes.title = str(Title)
        if XLabel is not None:
            axes.xlabel = str(XLabel)
        if YLabel is not None:
            axes.ylabel = str(YLabel)
        self._changed(self._current())

    def hist(self, data, bins=10, *, nargout=0):
        """Count values in equally spaced bins (or around given centers) and draw a bar chart.

        Without outputs the bars are drawn. With outputs (nargout=1 or 2) return the
        counts and bin centers instead. Matrix columns are counted separately.

        Example: hist(randn(1000, 1), 20)
        """
        values = numeric(data, "Data").astype(float)
        matrix = values.reshape(-1, 1) if values.ndim < 2 or 1 in values.shape else values
        given = numeric(bins, "Bins").astype(float).ravel()
        finite = matrix[np.isfinite(matrix)]
        if given.size == 1:
            count = _integer(scalar(given, "Bin count"), 1, "Bin count")
            low, high = (finite.min(), finite.max()) if finite.size else (0.0, 1.0)
            if low == high:
                low, high = low - 0.5, high + 0.5
            edges = np.linspace(low, high, count + 1)
            centers = (edges[:-1] + edges[1:]) / 2
        else:
            centers = np.sort(given)
            middle = (centers[:-1] + centers[1:]) / 2
            edges = np.concatenate(([-np.inf], middle, [np.inf]))
        counts = np.zeros((centers.size, matrix.shape[1]))
        for column in range(matrix.shape[1]):
            sample = matrix[:, column]
            sample = sample[np.isfinite(sample)]
            index = np.clip(np.searchsorted(edges, sample, side="right") - 1, 0, centers.size - 1)
            counts[:, column] = np.bincount(index, minlength=centers.size)
        vector_input = matrix.shape[1] == 1
        if nargout:
            result = counts.T if vector_input else counts
            return result if nargout == 1 else (result, centers.reshape(1, -1))
        width = float(np.min(np.diff(centers))) if centers.size > 1 else 1.0
        groups = matrix.shape[1]
        items = []
        for column in range(groups):
            step = width * 0.8 / groups if groups > 1 else width
            offset = step * (column - (groups - 1) / 2) if groups > 1 else 0.0
            items.append(Artist("bar", (centers + offset, counts[:, column]),
                                {"width": step, "edgecolor": "black", "linewidth": 0.5}))
        self._add(items)
        return None

    def zticks(self, ticks=None):
        """Set or query z-axis tick positions of 3-D axes; 'auto' restores automatic ticks.

        Example: surf(peaks(20)); zticks([-5, 0, 5])
        """
        from .plot_edit import _ticks

        return self._tick_command("ticks", 2, ticks, "Z ticks", _ticks)

    def zticklabels(self, labels=None):
        """Set or query the text of the z-axis tick labels; 'auto' restores numbers.

        Example: surf(peaks(20)); zticks([-5, 0, 5]); zticklabels(['low', 'mid', 'high'])
        """
        from .plot_edit import _labels as tick_labels

        return self._tick_command("ticklabels", 2, labels, "Z tick labels", tick_labels)

    def shading(self, mode="faceted"):
        """Set how surfaces and pseudocolor grids are colored: 'faceted' (edges), 'flat' or 'interp'.

        Example: surf(peaks(25)); shading('interp')
        """
        key = str(mode).casefold()
        if key not in ("faceted", "flat", "interp"):
            raise ValueError("Shading must be 'faceted', 'flat' or 'interp'")
        self._axes().shading = key
        self._changed(self._current())


def _is_symbolic(value):
    try:
        import sympy
    except ImportError:
        return False
    return isinstance(value, sympy.Basic)
