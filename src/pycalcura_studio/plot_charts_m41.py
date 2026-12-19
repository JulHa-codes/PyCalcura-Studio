"""Spatial, triangulated, polar, statistical and function charts, plus response plots of systems and filters."""

import numpy as np

from .plot_draw_m41 import HIDDEN
from .plot_extras import _function_values, _is_symbolic, _labels
from .plot_style_m41 import split_style, style_items
from .plot_types import (LINE_COLORS, Artist, _scatter_style, _surface_data, color, equal_vectors, line_style, numeric,
                         scalar, vector)


def _line(*points, **options):
    return Artist("plot", tuple(np.asarray(p, dtype=float).ravel() for p in points), options)


def _interval(value, default, label="Interval"):
    bounds = vector(default if value is None else value, label)
    if bounds.size == 2:
        bounds = np.concatenate((bounds, bounds))
    if bounds.size != 4 or bounds[0] >= bounds[1] or bounds[2] >= bounds[3]:
        raise ValueError(f"{label} must be [min max] or [xmin xmax ymin ymax]")
    return bounds


def _grid_values(function, x, y):
    """Values of a function of two variables, a symbolic expression or expression text on a grid."""
    if isinstance(function, str):
        function = _expression(function)
    if _is_symbolic(function):
        import sympy

        symbols = sorted(function.free_symbols, key=lambda s: s.name)
        if len(symbols) > 2:
            raise ValueError("The expression must have at most two variables")
        while len(symbols) < 2:
            symbols.append(sympy.Symbol("y" if not symbols or symbols[0].name != "y" else "x"))
        evaluate = sympy.lambdify(symbols, function, "numpy")
        with np.errstate(all="ignore"):
            return np.broadcast_to(np.asarray(evaluate(x, y), dtype=float), x.shape).copy()
    if not callable(function):
        raise ValueError("Supply a function such as lambda x, y: x * y")
    with np.errstate(all="ignore"):
        try:
            values = np.asarray(function(x, y), dtype=float)
            if values.shape == x.shape:
                return values
            if values.size == 1:
                return np.full(x.shape, float(values.reshape(-1)[0]))
        except (TypeError, ValueError):
            pass
        return np.vectorize(lambda a, b: float(np.asarray(function(a, b)).reshape(-1)[0]))(x, y)


def _expression(text):
    """A symbolic expression from text such as 'x^2*sin(y)'."""
    from sympy.parsing.sympy_parser import convert_xor, parse_expr, standard_transformations

    allowed = set("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_+-*/^().,=<> \t")
    if not set(text) <= allowed or "__" in text:
        raise ValueError("The function text must be an arithmetic expression")
    source = text.replace(".*", "*").replace("./", "/").replace(".^", "^")
    if "=" in source:
        left, _, right = source.partition("=")
        source = f"({left})-({right.lstrip('=')})"
    return parse_expr(source, transformations=(*standard_transformations, convert_xor))


def _normal_quantiles(count):
    from scipy.stats import norm

    return norm.ppf((np.arange(1, count + 1) - 0.5) / count)


def _groups(values):
    """Group labels of a vector and the positions of each label, in sorted or first-seen order."""
    from .container_types_m26 import CellArray

    if isinstance(values, CellArray):
        from .plots import _plain_text

        values = [_plain_text(v) for v in values.ravel(order="F")]
    array = np.asarray(values)
    if array.dtype.kind in "UO":
        items = [str(v) for v in array.ravel(order="F")]
        names = list(dict.fromkeys(items))
        return names, [np.flatnonzero([v == name for v in items]) for name in names]
    flat = array.ravel(order="F")
    unique = np.unique(flat[~np.isnan(flat)] if flat.dtype.kind == "f" else flat)
    return [format(float(v), "g") for v in unique], [np.flatnonzero(flat == v) for v in unique]


class PlotCharts:
    """Chart commands bound by PlotStore to the current axes."""

    # ------------------------------------------------------------ points and lines in space

    def stem3(self, *arguments, **properties):
        """Draw stems from the xy-plane to points in space; use stem3(Z) or stem3(X, Y, Z, 'filled').

        Example: t = linspace(0, 6, 30); stem3(cos(t), sin(t), t)
        """
        args = list(arguments)
        filled, spec = False, None
        while args and isinstance(args[-1], str):
            word = args.pop()
            if word == "filled":
                filled = True
            else:
                spec = word
        if len(args) not in (1, 3):
            raise ValueError("Supply Z or X, Y, Z")
        if len(args) == 1:
            z = np.atleast_2d(numeric(args[0], "Z").astype(float))
            x, y = np.meshgrid(np.arange(1., z.shape[1] + 1), np.arange(1., z.shape[0] + 1))
        else:
            x, y, z = (numeric(a, "Stem data").astype(float) for a in args)
            if x.size != z.size and x.size * y.size == z.size:
                x, y = np.meshgrid(x.ravel(), y.ravel())
        x, y, z = equal_vectors(*(np.ravel(a) for a in (x, y, z)))
        style = line_style(spec, **properties)
        paint = style.get("color", LINE_COLORS[0])
        stems = _line(np.column_stack((x, x, np.full(x.size, np.nan))),
                      np.column_stack((y, y, np.full(x.size, np.nan))),
                      np.column_stack((np.zeros(x.size), z, np.full(x.size, np.nan))), color=paint,
                      linewidth=style.get("linewidth", 1.0))
        heads = {"color": paint, "linestyle": "none", "marker": style.get("marker", "o"),
                 "markersize": style.get("markersize", 5), "markerfacecolor": paint if filled else "none"}
        self._add([stems, _line(x, y, z, **heads)], spatial=True)

    def comet(self, x_or_y, y=None, tail=None):
        """Draw the path of a point with its final position marked (the finished picture, not an animation).

        Example: t = linspace(0, 6, 100); comet(cos(t), sin(t))
        """
        from .plot_types import line_pairs
        from .plots import _series

        items = []
        for a, b in line_pairs(x_or_y, y):
            items += [_series(a, b, {"color": LINE_COLORS[0]}),
                      _series(a[-1:], b[-1:], {"color": LINE_COLORS[1], "marker": "o"})]
        self._add(items)

    def comet3(self, x, y, z, tail=None):
        """Draw the spatial path of a point with its final position marked.

        Example: t = linspace(0, 12, 200); comet3(cos(t), sin(t), t)
        """
        a, b, c = equal_vectors(x, y, z)
        self._add([_line(a, b, c, color=LINE_COLORS[0]),
                   _line(a[-1:], b[-1:], c[-1:], color=LINE_COLORS[1], marker="o")], spatial=True)

    def fplot3(self, xt, yt, zt, interval=(-5, 5), LineSpec=None, **properties):
        """Plot a space curve given by three functions of one parameter.

        Example: fplot3(sin, cos, lambda t: t, [0, 12])
        """
        if isinstance(interval, str) and LineSpec is None:
            interval, LineSpec = (-5, 5), interval
        bounds = vector(interval, "Interval")
        if bounds.size != 2 or bounds[0] >= bounds[1]:
            raise ValueError("The interval must be two increasing values")
        t = np.linspace(bounds[0], bounds[1], 601)
        points = [_function_values(f, t) for f in (xt, yt, zt)]
        self._add([Artist("plot", tuple(points), line_style(LineSpec, **properties))], spatial=True)

    def quiver3(self, *arguments, **properties):
        """Draw arrows (U, V, W) at points in space; an extra number scales them and 0 turns scaling off.

        Example: quiver3([0, 1], [0, 0], [0, 0], [0, 1], [1, 0], [1, 1])
        """
        args, spec = split_style(arguments)
        factor = scalar(args.pop(), "Scale", minimum=0) if len(args) in (5, 7) else 1.0
        if len(args) == 4:
            z = np.atleast_2d(numeric(args[0], "Z").astype(float))
            x, y = np.meshgrid(np.arange(1., z.shape[1] + 1), np.arange(1., z.shape[0] + 1))
            args = [x, y, *args]
        if len(args) != 6:
            raise ValueError("Use quiver3(Z, U, V, W) or quiver3(X, Y, Z, U, V, W)")
        x, y, z, u, v, w = equal_vectors(*(np.ravel(numeric(a, "Vector").astype(float)) for a in args))
        style = line_style(spec, **properties)
        lengths = np.sqrt(u**2 + v**2 + w**2)
        longest = np.nanmax(lengths) if lengths.size else 0
        multiplier = 1.0
        if factor and x.size > 1 and longest > 0:
            spans = [max(np.ptp(a), 1e-12) for a in (x, y, z) if np.ptp(a) > 0] or [1.0]
            spacing = float(np.prod(spans) / x.size) ** (1 / len(spans))
            multiplier = factor * 0.9 * spacing / longest
        options = {"color": style.get("color", LINE_COLORS[0]), "length": multiplier, "arrow_length_ratio": 0.25}
        ends = [np.concatenate((p, p + multiplier * d)) for p, d in ((x, u), (y, v), (z, w))]
        self._add([Artist("quiver", (x, y, z, u, v, w), options),
                   _line(*ends, linestyle="none", label=HIDDEN, color=options["color"])], spatial=True)

    # ------------------------------------------------------------ surfaces

    def fill3(self, *arguments, **properties):
        """Fill polygons in space given by X, Y, Z and a color; matrix columns give one polygon each.

        Example: fill3([0, 1, 1], [0, 0, 1], [0, 1, 0], 'r')
        """
        args = list(arguments)
        if len(args) < 4 or len(args) % 4:
            raise ValueError("Supply X, Y, Z and a color for each polygon set")
        items = []
        for k in range(0, len(args), 4):
            x, y, z = (numeric(a, "Polygon").astype(float) for a in args[k:k + 3])
            x, y, z = (a.reshape(-1, 1) if a.ndim < 2 or 1 in a.shape else a for a in (x, y, z))
            if not x.shape == y.shape == z.shape:
                raise ValueError("X, Y and Z must have the same size")
            faces = tuple(np.column_stack((x[:, c], y[:, c], z[:, c])) for c in range(x.shape[1]))
            items.append(self._polygon_set(faces, args[k + 3]))
        self._add(style_items(items, properties), spatial=True)

    @staticmethod
    def _polygon_set(faces, paint):
        options = {"edgecolor": "black", "linewidth": 0.5}
        numbers = None if isinstance(paint, str) else np.asarray(paint, dtype=float)
        if numbers is None or numbers.size == 3 and len(faces) != 3 and np.all((numbers >= 0) & (numbers <= 1)):
            return Artist("_polygons", (faces,), {**options, "facecolor": color(paint if numbers is None else
                                                                               numbers.ravel())})
        values = numbers.reshape(len(faces), -1).mean(axis=1) if numbers.size % max(len(faces), 1) == 0 \
            and numbers.size > 1 else np.full(len(faces), float(numbers.reshape(-1)[0]))
        return Artist("_polygons", (faces,), {**options, "c": values}, True)

    def waterfall(self, *coordinates):
        """Draw the rows of a surface as separate profiles that drop to a base line.

        Example: waterfall(peaks(25))
        """
        x, y, z = _surface_data(coordinates)
        base = float(np.nanmin(z))
        faces = tuple(np.column_stack((np.r_[x[r, 0], x[r], x[r, -1]], np.full(z.shape[1] + 2, y[r, 0]),
                                       np.r_[base, z[r], base])) for r in range(z.shape[0]))
        self._add([Artist("_polygons", (faces,), {"facecolor": "white", "edgecolor": LINE_COLORS[0],
                                                  "linewidth": 0.8})], spatial=True)

    def meshz(self, *coordinates):
        """Draw a wireframe surface with a curtain down to its lowest value.

        Example: meshz(peaks(20))
        """
        x, y, z = _surface_data(coordinates)
        base = float(np.nanmin(z))
        pad = lambda a, edge: np.pad(a, 1, mode="edge") if edge else np.pad(a, 1, constant_values=base)
        self._add([Artist("plot_wireframe", (pad(x, True), pad(y, True), pad(z, False)), {"linewidth": 0.65})],
                  spatial=True)

    def ribbon(self, *arguments):
        """Draw matrix columns as ribbons in space; use ribbon(Z), ribbon(Y, Z) and an optional width.

        Example: ribbon(peaks(20)[:, 0:5])
        """
        args = [numeric(a, "Ribbon data").astype(float) for a in arguments]
        width = 0.75
        if len(args) == 3 or len(args) == 2 and args[1].size == 1 and args[0].size > 1:
            width = float(args.pop().reshape(-1)[0])
        if len(args) not in (1, 2):
            raise ValueError("Use ribbon(Z), ribbon(Y, Z) or ribbon(Y, Z, width)")
        z = args[-1].reshape(-1, 1) if args[-1].ndim < 2 or 1 in args[-1].shape else args[-1]
        y = np.arange(1., z.shape[0] + 1) if len(args) == 1 else args[0]
        y = np.broadcast_to(y.reshape(-1, 1), z.shape) if y.size == z.shape[0] else y
        if y.shape != z.shape:
            raise ValueError("Y must match the rows of Z")
        items = []
        for c in range(z.shape[1]):
            sides = np.array([c + 1 - width / 2, c + 1 + width / 2])
            item = Artist("plot_surface", (np.tile(sides, (z.shape[0], 1)), np.column_stack((y[:, c], y[:, c])),
                                           np.column_stack((z[:, c], z[:, c]))), colormapped=True)
            item.options["_c"] = np.full((z.shape[0], 2), c + 1.0)
            item.options["_range"] = (1.0, max(float(z.shape[1]), 2.0))
            items.append(item)
        self._add(items, spatial=True)

    def surfl(self, *coordinates):
        """Draw a surface shaded by a light from the side.

        Example: surfl(peaks(30)); shading('interp')
        """
        self._add([Artist("plot_surface", _surface_data(coordinates), colormapped=True)], spatial=True)
        self.camlight()

    def surfnorm(self, *coordinates):
        """Draw a surface with its normal vectors.

        Example: surfnorm(peaks(12))
        """
        x, y, z = _surface_data(coordinates)
        along, across = [np.gradient(a, axis=1) for a in (x, y, z)], [np.gradient(a, axis=0) for a in (x, y, z)]
        normal = np.cross(np.stack(along, -1), np.stack(across, -1))
        length = np.linalg.norm(normal, axis=-1, keepdims=True)
        normal = normal / np.where(length == 0, 1, length)
        size = float(np.mean([np.ptp(x), np.ptp(y)]) / max(z.shape))
        self._add([Artist("plot_surface", (x, y, z), colormapped=True),
                   Artist("quiver", tuple(a.ravel() for a in (x, y, z, *np.moveaxis(normal, -1, 0))),
                          {"color": "#c0392b", "length": size, "arrow_length_ratio": 0.2})], spatial=True)

    def slice(self, *arguments):
        """Draw slice planes through volume data V at given x, y and z positions.

        Use slice(V, xs, ys, zs) or slice(X, Y, Z, V, xs, ys, zs); [] skips a direction.

        Example: X, Y, Z = meshgrid(linspace(-1, 1, 15), linspace(-1, 1, 15), linspace(-1, 1, 15)); slice(X, Y, Z, X**2 + Y**2 + Z**2, 0, 0, 0)
        """
        from scipy.interpolate import RegularGridInterpolator

        args = list(arguments)
        if len(args) == 4:
            volume = numeric(args[0], "Volume").astype(float)
            axes = [np.arange(1., volume.shape[d] + 1) for d in (1, 0, 2)]
        elif len(args) == 7:
            volume = numeric(args[3], "Volume").astype(float)
            axes = []
            for a, take in zip(args[:3], ((0, slice(None), 0), (slice(None), 0, 0), (0, 0, slice(None)))):
                a = numeric(a, "Grid").astype(float)
                axes.append(a[take] if a.ndim == 3 else a.ravel())
        else:
            raise ValueError("Use slice(V, xs, ys, zs) or slice(X, Y, Z, V, xs, ys, zs)")
        if volume.ndim != 3 or volume.shape != (axes[1].size, axes[0].size, axes[2].size):
            raise ValueError("The volume must match the grid")
        sample = RegularGridInterpolator((axes[1], axes[0], axes[2]), volume, bounds_error=False, fill_value=np.nan)
        items = []
        finite = volume[np.isfinite(volume)]
        for dim, positions in enumerate(args[-3:]):
            for position in vector(positions, "Slice positions"):
                first, second = (axes[k] for k in range(3) if k != dim)
                a, b = np.meshgrid(first, second)
                fixed = np.full(a.shape, position)
                planes = [a, b]
                planes.insert(dim, fixed)
                item = Artist("plot_surface", tuple(planes), colormapped=True)
                item.options["_c"] = sample(np.stack((planes[1], planes[0], planes[2]), axis=-1))
                item.options["_range"] = (float(finite.min()), float(finite.max())) if finite.size else (0., 1.)
                items.append(item)
        if not items:
            raise ValueError("Supply at least one slice position")
        self._add(items, spatial=True)

    def bar3(self, *arguments, **properties):
        """Draw the values of a matrix as upright blocks; columns become neighboring series.

        Example: bar3([[3, 1, 2], [2, 4, 1]])
        """
        self._blocks(arguments, properties, horizontal=False)

    def bar3h(self, *arguments, **properties):
        """Draw the values of a matrix as blocks along the y-axis.

        Example: bar3h([[3, 1, 2], [2, 4, 1]])
        """
        self._blocks(arguments, properties, horizontal=True)

    def _blocks(self, arguments, properties, horizontal):
        args = [a for a in arguments if not isinstance(a, str)]
        width = scalar(args.pop(), "Bar width") if len(args) > 1 and np.size(args[-1]) == 1 else 0.8
        values = numeric(args[-1], "Bar data").astype(float)
        values = values.reshape(-1, 1) if values.ndim < 2 or 1 in values.shape else values
        rows = vector(args[0]) if len(args) == 2 else np.arange(1., values.shape[0] + 1)
        items = []
        for c in range(values.shape[1]):
            x, y = np.full(values.shape[0], c + 1 - width / 2), rows - width / 2
            height, zero = values[:, c], np.zeros(values.shape[0])
            place = (x, zero, y, width, height, width) if horizontal else (x, y, zero, width, width, height)
            items.append(Artist("bar3d", place, {"color": LINE_COLORS[c % len(LINE_COLORS)], "edgecolor": "black",
                                                 "linewidth": 0.4}))
        self._add(style_items(items, properties), spatial=True)

    def histogram2(self, x, y, bins=10, *more, Normalization="count", DisplayStyle="bar3", FaceColor=None):
        """Count value pairs in a grid of bins and draw them as blocks, or as colored tiles with DisplayStyle='tile'.

        Example: histogram2(randn(500, 1), randn(500, 1), [12, 12], DisplayStyle='tile')
        """
        a, b = equal_vectors(x, y)
        keep = np.isfinite(a) & np.isfinite(b)
        if more:
            edges = [vector(v, "Bins") for v in (bins, more[0])]
            edges = [e if e.size > 1 else int(e[0]) for e in edges]
        else:
            edges = [int(v) for v in np.broadcast_to(vector(bins, "Bins"), 2)]
        counts, ex, ey = np.histogram2d(a[keep], b[keep], bins=edges)
        if Normalization == "probability":
            counts = counts / max(keep.sum(), 1)
        elif Normalization == "pdf":
            counts = counts / max(keep.sum(), 1) / np.outer(np.diff(ex), np.diff(ey))
        elif Normalization != "count":
            raise ValueError("Use 'count', 'probability' or 'pdf'")
        if DisplayStyle == "tile":
            gx, gy = np.meshgrid(ex, ey)
            padded = np.full(gx.shape, np.nan)
            padded[:-1, :-1] = np.where(counts.T > 0, counts.T, np.nan)
            self._add([Artist("pcolormesh", (gx, gy, padded), {"_flat": True}, True)])
            return
        if DisplayStyle != "bar3":
            raise ValueError("DisplayStyle must be 'bar3' or 'tile'")
        i, j = np.nonzero(counts)
        paint = LINE_COLORS[0] if FaceColor in (None, "flat", "auto") else color(FaceColor)
        self._add([Artist("bar3d", (ex[i], ey[j], np.zeros(i.size), np.diff(ex)[i], np.diff(ey)[j], counts[i, j]),
                          {"color": paint, "edgecolor": "black", "linewidth": 0.3})], spatial=True)

    # ------------------------------------------------------------ triangulations

    @staticmethod
    def _triangles(triangulation, count):
        faces = numeric(triangulation, "Triangles").astype(int)
        if faces.ndim != 2 or faces.shape[1] != 3 or faces.size and (faces.min() < 1 or faces.max() > count):
            raise ValueError("Triangles must be rows of three 1-based point numbers")
        return faces - 1

    def trisurf(self, triangles, x, y=None, z=None, c=None, **properties):
        """Draw a colored surface of triangles between scattered points.

        Example: x, y = rand(30, 1), rand(30, 1); trisurf(delaunay(x, y), x, y, x * y)
        """
        points = equal_vectors(x, y, z)
        faces = self._triangles(triangles, points[0].size)
        item = Artist("plot_trisurf", points, {"triangles": faces, "linewidth": 0.2, "edgecolor": "black"}, True)
        self._add(style_items([item], properties), spatial=True)

    def trimesh(self, triangles, x, y, z=None, **properties):
        """Draw the edges of a triangulated surface, or a flat mesh when z is omitted.

        Example: x, y = rand(30, 1), rand(30, 1); trimesh(delaunay(x, y), x, y, x * y)
        """
        if z is None:
            self.triplot(triangles, x, y, **properties)
            return
        points = equal_vectors(x, y, z)
        faces = self._triangles(triangles, points[0].size)
        item = Artist("_polygons", (tuple(np.column_stack([p[f] for p in points]) for f in faces),),
                      {"facecolor": "white", "edgecolor": LINE_COLORS[0], "linewidth": 0.7})
        self._add(style_items([item], properties), spatial=True)

    def triplot(self, triangles, x, y, LineSpec=None, **properties):
        """Draw the edges of a triangulation of points in the plane.

        Example: x, y = rand(20, 1), rand(20, 1); triplot(delaunay(x, y), x, y)
        """
        a, b = equal_vectors(x, y)
        faces = self._triangles(triangles, a.size)
        edges = np.unique(np.sort(np.vstack((faces[:, :2], faces[:, 1:], faces[:, ::2])), axis=1), axis=0)
        gap = np.full(len(edges), np.nan)
        from .plots import _series

        style = line_style(LineSpec, **properties)
        self._add([_series(np.column_stack((a[edges], gap)).ravel(), np.column_stack((b[edges], gap)).ravel(),
                           {"color": LINE_COLORS[0], "linewidth": 0.9, **style})])

    def voronoi(self, x, y, LineSpec=None, *, nargout=0):
        """Draw the Voronoi cells of points in the plane, or return the edge coordinates with nargout=2.

        Example: voronoi(rand(12, 1), rand(12, 1))
        """
        from scipy.spatial import Voronoi

        from .plots import _series

        a, b = equal_vectors(x, y)
        diagram = Voronoi(np.column_stack((a, b)))
        center = np.array([a.mean(), b.mean()])
        reach = 2 * max(np.ptp(a), np.ptp(b), 1e-12)
        segments = []
        for (p, q), ridge in zip(diagram.ridge_points, diagram.ridge_vertices):
            if -1 not in ridge:
                segments.append(diagram.vertices[ridge])
                continue
            start = diagram.vertices[max(ridge)]
            tangent = diagram.points[q] - diagram.points[p]
            normal = np.array([-tangent[1], tangent[0]]) / np.linalg.norm(tangent)
            middle = diagram.points[[p, q]].mean(axis=0)
            direction = np.sign((middle - center) @ normal) * normal
            segments.append(np.vstack((start, start + direction * reach)))
        edges = np.array(segments)
        if nargout:
            return edges[:, :, 0].T, edges[:, :, 1].T
        gap = np.full(len(edges), np.nan)
        self._add([_series(a, b, {"linestyle": "none", "marker": ".", "color": LINE_COLORS[1]}),
                   _series(np.column_stack((edges[:, :, 0], gap)).ravel(), np.column_stack((edges[:, :, 1], gap)).ravel(),
                           {"color": LINE_COLORS[0], **line_style(LineSpec)})])
        axes = self._axes()
        margin = 0.1
        for dim, points in enumerate((a, b)):
            span = np.ptp(points) or 1.0
            axes.limits[dim] = (float(points.min() - margin * span), float(points.max() + margin * span))
        return None

    def spy(self, matrix, LineSpec=None, *more, **properties):
        """Mark the nonzero entries of a matrix.

        Example: spy([[1, 0, 2], [0, 3, 0], [4, 0, 5]])
        """
        from scipy.sparse import issparse

        from .plots import _series

        source = getattr(matrix, "toscipy", lambda: matrix)()
        data = source.tocoo() if issparse(source) else np.asarray(source)
        rows, columns = (data.row[data.data != 0], data.col[data.data != 0]) if issparse(source) else np.nonzero(data)
        spec = LineSpec if isinstance(LineSpec, str) else next((m for m in more if isinstance(m, str)), None)
        style = {"linestyle": "none", "marker": ".", "color": LINE_COLORS[0], **line_style(spec, **properties)}
        if style["linestyle"] != "none":
            style["linestyle"] = "none"
        self._add([_series(columns + 1.0, rows + 1.0, style)])
        axes = self._axes()
        height, width = data.shape
        axes.limits[0], axes.limits[1] = (0.0, width + 1.0), (0.0, height + 1.0)
        axes.reversed = axes.reversed | {1}
        axes.aspect, axes.xlabel = "equal", f"nz = {rows.size}"
        self._changed(self._current())

    def viscircles(self, centers, radii, **properties):
        """Draw circles with given centers (rows of x, y) and radii on the current axes.

        Example: viscircles([[5, 5], [12, 8]], [3, 2])
        """
        from .plots import _series

        points = np.atleast_2d(numeric(centers, "Centers").astype(float))
        sizes = np.broadcast_to(vector(radii, "Radii"), (points.shape[0],))
        if points.shape[1] != 2:
            raise ValueError("Centers must be rows of x and y")
        if "EdgeColor" in properties:
            properties["Color"] = properties.pop("EdgeColor")
        properties.pop("EnhanceVisibility", None)
        style = {"color": "#ff0000", "linewidth": 2.0, **line_style(None, **properties)}
        t = np.linspace(0, 2 * np.pi, 181)
        self._add([_series(x + r * np.cos(t), y + r * np.sin(t), style) for (x, y), r in zip(points, sizes)],
                  overlay=True)

    # ------------------------------------------------------------ polar and flow

    def polarhistogram(self, theta, bins=None, **properties):
        """Count angles in radians in equal sectors (or between given edges) and draw them on polar axes.

        Example: polarhistogram(2 * pi() * rand(200, 1), 18)
        """
        angles = np.mod(vector(theta, "Angles"), 2 * np.pi)
        given = properties.pop("BinEdges", None)
        bins = given if given is not None else bins
        if bins is None:
            bins = max(6, int(np.ceil(np.sqrt(angles.size))))
        edges = vector(bins, "Bins")
        edges = np.linspace(0, 2 * np.pi, int(edges[0]) + 1) if edges.size == 1 else edges
        counts, edges = np.histogram(angles, edges)
        item = Artist("bar", (edges[:-1], counts.astype(float)), {
            "width": np.diff(edges), "align": "edge", "facecolor": LINE_COLORS[0], "alpha": 0.6, "edgecolor": "black",
            "linewidth": 0.5})
        self._add(style_items([item], properties), polar=True)

    def rose(self, theta, bins=20):
        """Draw an angle histogram on polar axes (the same chart as polarhistogram with 20 sectors).

        Example: rose(2 * pi() * rand(200, 1))
        """
        self.polarhistogram(theta, bins)

    def polarscatter(self, theta, rho, s=36, c=None, filled=False, **properties):
        """Draw markers at angles in radians and radii on polar axes.

        Example: polarscatter(linspace(0, 6, 20), linspace(1, 3, 20))
        """
        points = equal_vectors(theta, rho)
        options, mapped = _scatter_style(s, c, filled, points[0].size, "")
        self._add(style_items([Artist("scatter", points, options, mapped)], properties), polar=True)

    def compass(self, u, v=None, LineSpec=None):
        """Draw arrows from the origin for the vectors (u, v) or complex numbers on polar axes.

        Example: compass([1, 2, -1], [2, 0, 1])
        """
        if isinstance(v, str):
            v, LineSpec = None, v
        vectors = np.asarray(u).ravel() if v is None else np.asarray(u, dtype=float).ravel() + 1j * np.ravel(v)
        style = {"color": LINE_COLORS[0], **line_style(LineSpec)}
        items = []
        for z in vectors:
            angle, length = float(np.angle(z)), float(np.abs(z))
            items.append(_line([angle, angle], [0, length], **style))
            heads = z + length * 0.12 * np.exp(1j * (angle + np.array([2.7, 0, -2.7])))
            heads[1] = z
            items.append(_line(np.angle(heads), np.abs(heads), **style))
        self._add(items, polar=True)

    def feather(self, u, v=None, LineSpec=None):
        """Draw vectors (u, v) or complex numbers as arrows starting at equally spaced points on a line.

        Example: feather([1, 2, 1], [2, 1, -1])
        """
        if isinstance(v, str):
            v, LineSpec = None, v
        z = np.asarray(u).ravel() if v is None else np.asarray(u, dtype=float).ravel() + 1j * np.ravel(v)
        start = np.arange(1., z.size + 1)
        self._add([Artist("quiver", (start, np.zeros(z.size), z.real, z.imag),
                          {"angles": "xy", "scale_units": "xy", "scale": 1.0, "width": 0.004,
                           "color": line_style(LineSpec).get("color", LINE_COLORS[0])}),
                   _line([1, z.size], [0, 0], color="black", linewidth=0.8),
                   _line(start + z.real, z.imag, linestyle="none", label=HIDDEN)])

    def streamline(self, *arguments, **properties):
        """Draw stream lines of a 2-D vector field from given start points.

        Use streamline(X, Y, U, V, startx, starty) or omit the grid X, Y.

        Example: X, Y = meshgrid(linspace(0, 3, 20), linspace(0, 3, 20)); streamline(X, Y, X, -Y, [0.2, 0.4], [3, 3])
        """
        from scipy.integrate import solve_ivp
        from scipy.interpolate import RegularGridInterpolator

        from .plots import _series

        args = [a for a in arguments if not isinstance(a, (list, tuple)) or len(a)]
        if len(args) in (5, 7):
            args.pop()
        if len(args) == 4:
            rows, columns = np.shape(args[0])
            args = [*np.meshgrid(np.arange(1., columns + 1), np.arange(1., rows + 1)), *args]
        if len(args) != 6:
            raise ValueError("Use streamline(X, Y, U, V, startx, starty)")
        x, y, u, v = (numeric(a, "Vector field").astype(float) for a in args[:4])
        gx, gy = (x[0] if x.ndim == 2 else x.ravel()), (y[:, 0] if y.ndim == 2 else y.ravel())
        field = RegularGridInterpolator((gy, gx), np.stack((u, v), axis=-1), bounds_error=False, fill_value=0.0)
        size = np.hypot(np.ptp(gx), np.ptp(gy))

        def direction(_, p):
            flow = field((p[1], p[0]))
            return flow / max(np.hypot(*flow), 1e-12) if np.hypot(*flow) > 1e-12 else np.zeros(2)

        inside = lambda _, p: min(p[0] - gx[0], gx[-1] - p[0], p[1] - gy[0], gy[-1] - p[1]) + 1e-9 * size
        inside.terminal = True
        style = {"color": LINE_COLORS[0], **line_style(None, **properties)}
        items = []
        for start in zip(*equal_vectors(args[4], args[5])):
            path = solve_ivp(direction, (0, 2 * size), start, events=inside, max_step=size / 100)
            items.append(_series(path.y[0], path.y[1], dict(style)))
        self._add(items, overlay=True)

    def streamslice(self, *arguments):
        """Draw evenly spread stream lines with arrows for a 2-D vector field.

        Example: X, Y = meshgrid(linspace(-2, 2, 20), linspace(-2, 2, 20)); streamslice(X, Y, -Y, X)
        """
        args = [numeric(a, "Vector field").astype(float) for a in arguments]
        density = float(args.pop().reshape(-1)[0]) if len(args) in (3, 5) else 1.0
        if len(args) == 2:
            rows, columns = args[0].shape
            args = [*np.meshgrid(np.arange(1., columns + 1), np.arange(1., rows + 1)), *args]
        if len(args) != 4:
            raise ValueError("Use streamslice(X, Y, U, V) or streamslice(U, V)")
        x, y, u, v = args
        gx = np.linspace(x.min(), x.max(), u.shape[1])
        gy = np.linspace(y.min(), y.max(), u.shape[0])
        self._add([Artist("_streams", (gx, gy, u, v), {"density": density, "color": LINE_COLORS[0],
                                                       "linewidth": 0.9})])

    # ------------------------------------------------------------ statistics

    def boxplot(self, data, groups=None, *, Labels=None, Notch="off", Orientation="vertical", Symbol="+",
                Whisker=1.5, Widths=0.5, Colors=None):
        """Draw a box for each matrix column or group: quartiles, median, whiskers and outliers.

        Example: boxplot(randn(50, 3), Labels=['A', 'B', 'C'])
        """
        values = numeric(data, "Data").astype(float)
        if groups is not None:
            names, positions = _groups(groups)
            flat = values.ravel(order="F")
            if sum(p.size for p in positions) > flat.size:
                raise ValueError("Supply one group label per value")
            samples = [flat[p] for p in positions]
        else:
            matrix = values.reshape(-1, 1) if values.ndim < 2 or 1 in values.shape else values
            samples = list(matrix.T)
            names = [str(k + 1) for k in range(len(samples))]
        if Labels is not None:
            names = _labels(Labels, len(samples))
        flip = str(Orientation).casefold() == "horizontal"
        self._add([Artist("_boxes", (tuple(s[np.isfinite(s)] for s in samples),), {
            "widths": Widths, "whis": scalar(Whisker, "Whisker", minimum=0), "flip": flip,
            "notch": str(Notch).casefold() in ("on", "true", "1"), "sym": Symbol,
            "color": LINE_COLORS[0] if Colors is None else color(Colors)})])
        axes = self._axes()
        dim = 1 if flip else 0
        axes.ticks[dim] = tuple(float(k + 1) for k in range(len(samples)))
        axes.ticklabels[dim] = tuple(names)
        axes.limits[dim] = (0.5, len(samples) + 0.5)
        axes.chart, axes.chart_ticks, axes.chart_limits = "boxplot", True, True
        self._changed(self._current())

    def boxchart(self, *arguments, Notch="off", Orientation="vertical", BoxFaceColor=None):
        """Draw box charts of matrix columns, or of values grouped by a vector: boxchart(groups, values).

        Example: boxchart(randn(50, 3))
        """
        if len(arguments) == 2:
            self.boxplot(arguments[1], arguments[0], Notch=Notch, Orientation=Orientation, Symbol="o",
                         Colors=BoxFaceColor)
        elif len(arguments) == 1:
            self.boxplot(arguments[0], Notch=Notch, Orientation=Orientation, Symbol="o", Colors=BoxFaceColor)
        else:
            raise ValueError("Use boxchart(values) or boxchart(groups, values)")

    def swarmchart(self, x, y, s=36, c=None, filled=False):
        """Draw points at category positions, spread sideways so that they do not overlap.

        Example: swarmchart([1] * 40 + [2] * 40, randn(80, 1))
        """
        a, b = equal_vectors(x, y)
        shifted = a.copy()
        for position in np.unique(a):
            members = np.flatnonzero(a == position)
            order = members[np.argsort(b[members], kind="stable")]
            size = max(np.ptp(b) / 40, 1e-12)
            bins = np.floor((b[order] - b.min()) / size).astype(int)
            for number in np.unique(bins):
                row = order[bins == number]
                shifted[row] += (np.arange(row.size) - (row.size - 1) / 2) * min(0.06, 0.8 / max(row.size, 1))
        self.scatter(shifted, b, s, c, filled)

    def bubblechart(self, x, y, sizes, c=None, **properties):
        """Draw bubbles whose areas show a third variable.

        Example: bubblechart([1, 2, 3], [2, 1, 3], [10, 40, 25])
        """
        a, b, values = equal_vectors(x, y, sizes)
        if np.any(values < 0):
            raise ValueError("Bubble sizes must be nonnegative")
        areas = 40 + 1500 * values / max(float(values.max(initial=0)), 1e-12)
        options, mapped = _scatter_style(areas, c, True, a.size, "")
        options.setdefault("alpha", 0.6)
        self._add(style_items([Artist("scatter", (a, b), options, mapped)], properties))

    def gscatter(self, x, y, group, colors=None, symbols=None, size=None, legend="on", xname=None, yname=None):
        """Draw a scatter plot with one color per group and a legend.

        Example: gscatter([1, 2, 3, 4], [2, 1, 4, 3], ['a', 'a', 'b', 'b'])
        """
        from .plots import _series

        a, b = equal_vectors(x, y)
        names, positions = _groups(group)
        if sum(p.size for p in positions) > a.size:
            raise ValueError("Supply one group label per point")
        chosen = list(colors) if isinstance(colors, str) else None
        marks = list(symbols) if isinstance(symbols, str) and symbols else ["."]
        items = []
        for k, (name, rows) in enumerate(zip(names, positions)):
            paint = color(chosen[k % len(chosen)]) if chosen else LINE_COLORS[k % len(LINE_COLORS)]
            items.append(_series(a[rows], b[rows], {
                "color": paint, "marker": marks[k % len(marks)], "linestyle": "none", "label": name,
                "markersize": 10 if size is None else float(np.ravel(size)[k % np.size(size)])}))
        self._add(items)
        axes = self._axes()
        if legend != "off":
            axes.legend = ()
        axes.xlabel, axes.ylabel = xname or axes.xlabel, yname or axes.ylabel
        self._changed(self._current())

    def plotmatrix(self, x, y=None, LineSpec=None):
        """Draw scatter plots of all column pairs in a grid, with histograms on the diagonal.

        Example: plotmatrix(randn(100, 3))
        """
        from .plots import _series

        a = np.atleast_2d(numeric(x, "Data").astype(float))
        b = a if y is None or isinstance(y, str) else np.atleast_2d(numeric(y, "Data").astype(float))
        if a.shape[0] != b.shape[0]:
            raise ValueError("Both matrices need the same number of rows")
        spec = y if isinstance(y, str) else LineSpec
        style = {"linestyle": "none", "marker": ".", "markersize": 4, "color": LINE_COLORS[0], **line_style(spec)}
        rows, columns = b.shape[1], a.shape[1]
        self._change_layout((rows, columns), tiled=False, fresh=True)
        for r in range(rows):
            for c in range(columns):
                self._select_panel(r * columns + c + 1)
                if b is a and r == c:
                    self.histogram(a[:, c])
                else:
                    self._add([_series(a[:, c].copy(), b[:, r].copy(), dict(style))])

    def scatterhist(self, x, y, bins=None):
        """Draw a scatter plot with histograms of both variables along its edges.

        Example: scatterhist(randn(200, 1), randn(200, 1))
        """
        a, b = equal_vectors(x, y)
        count = int(scalar(bins, "Bin count")) if bins is not None else max(5, int(np.sqrt(a.size)))
        self._change_layout((4, 4), tiled=False, fresh=True)
        self.subplot(4, 4, [1, 2, 3])
        self.histogram(a, count)
        self.subplot(4, 4, [8, 12, 16])
        counts, edges = np.histogram(b[np.isfinite(b)], count)
        self._add([Artist("barh", ((edges[:-1] + edges[1:]) / 2, counts.astype(float)),
                          {"height": np.diff(edges), "alpha": 0.8})])
        self.subplot(4, 4, [5, 6, 7, 9, 10, 11, 13, 14, 15])
        self.scatter(a, b)

    def stackedplot(self, data, variables=None):
        """Plot the columns of a matrix or the numeric variables of a table below each other with a common x-axis.

        Example: stackedplot([[1, 10], [3, 20], [2, 15]])
        """
        from .plots import _series
        from .tables_m26 import TableArray

        if isinstance(data, TableArray):
            names = [str(n) for n in (data.names if variables is None else _labels(variables, np.size(variables)))]
            columns = [np.asarray(data[n]) for n in names]
            pairs = [(n, c) for n, c in zip(names, columns) if c.dtype.kind in "biuf" and c.size]
            names, columns = [n for n, _ in pairs], [c.ravel(order="F") for _, c in pairs]
        else:
            matrix = numeric(data, "Data").astype(float)
            matrix = matrix.reshape(-1, 1) if matrix.ndim < 2 or 1 in matrix.shape else matrix
            columns, names = list(matrix.T), [f"Column {k + 1}" for k in range(matrix.shape[1])]
        if not columns:
            raise ValueError("Stacked plots need numeric data")
        self._change_layout((len(columns), 1), tiled=False, fresh=True)
        for k, (name, column) in enumerate(zip(names, columns)):
            self._select_panel(k + 1)
            y = column.astype(float)
            self._add([_series(np.arange(1., y.size + 1), y, {})])
            self.ylabel(name, Interpreter="none")
        self.linkaxes("all", "x")

    def histfit(self, data, bins=None, distribution="normal"):
        """Draw a histogram with a fitted normal, exponential, lognormal or gamma density scaled to the counts.

        Example: histfit(randn(300, 1))
        """
        from scipy import stats

        from .plots import _series

        values = vector(data, "Data")
        values = values[np.isfinite(values)]
        count = int(np.ceil(np.sqrt(values.size))) if bins is None or np.size(bins) == 0 else int(scalar(bins, "Bins"))
        counts, edges = np.histogram(values, count)
        families = {"normal": stats.norm, "exponential": stats.expon, "lognormal": stats.lognorm, "gamma": stats.gamma}
        if distribution not in families:
            raise ValueError("Use 'normal', 'exponential', 'lognormal' or 'gamma'")
        family = families[distribution]
        parameters = family.fit(values) if distribution == "normal" else family.fit(values, floc=0)
        if distribution == "normal" and values.size > 1:
            parameters = (values.mean(), values.std(ddof=1))
        width = edges[1] - edges[0]
        x = np.linspace(edges[0] - width, edges[-1] + width, 200)
        if distribution != "normal":
            x = x[x > 0]
        self._add([Artist("bar", ((edges[:-1] + edges[1:]) / 2, counts.astype(float)),
                          {"width": np.diff(edges), "alpha": 0.7, "edgecolor": "black", "linewidth": 0.4}),
                   _series(x, family.pdf(x, *parameters) * values.size * width, {"color": "#ff0000", "linewidth": 2})])

    def _quantile_plot(self, theory, sample, labels):
        from .plots import _series

        q = np.percentile(sample, [25, 75])
        t = np.interp(q, sample, theory) if sample[0] < sample[-1] else np.array([0., 1.])
        slope = (q[1] - q[0]) / (t[1] - t[0]) if t[1] != t[0] else 0.0
        ends = np.array([theory[0], theory[-1]])
        self._add([_series(theory, sample, {"linestyle": "none", "marker": "+", "color": LINE_COLORS[0]}),
                   _series(ends, q[0] + slope * (ends - t[0]), {"color": "#ff0000", "linestyle": "-."})])
        axes = self._axes()
        axes.xlabel, axes.ylabel = labels
        self._changed(self._current())

    def qqplot(self, x, y=None):
        """Plot sample quantiles against normal quantiles, or against the quantiles of a second sample.

        Example: qqplot(randn(100, 1))
        """
        sample = np.sort(vector(x, "Sample"))
        sample = sample[np.isfinite(sample)]
        if sample.size < 2:
            raise ValueError("The sample needs at least two values")
        if y is None:
            self._quantile_plot(_normal_quantiles(sample.size), sample,
                                ("Standard normal quantiles", "Quantiles of the sample"))
            return
        other = vector(y, "Sample")
        other = other[np.isfinite(other)]
        levels = (np.arange(1, min(sample.size, other.size) + 1) - 0.5) / min(sample.size, other.size)
        self._quantile_plot(np.quantile(sample, levels, method="hazen"), np.quantile(other, levels, method="hazen"),
                            ("Quantiles of x", "Quantiles of y"))

    def normplot(self, x):
        """Draw a normal probability plot: samples from a normal distribution lie on a straight line.

        Example: normplot(randn(100, 1))
        """
        from scipy.stats import norm

        from .plots import _series

        sample = np.sort(vector(x, "Sample"))
        sample = sample[np.isfinite(sample)]
        if sample.size < 2:
            raise ValueError("The sample needs at least two values")
        theory = _normal_quantiles(sample.size)
        q, t = np.percentile(sample, [25, 75]), norm.ppf([0.25, 0.75])
        slope = (t[1] - t[0]) / (q[1] - q[0]) if q[1] > q[0] else 0.0
        ends = np.array([sample[0], sample[-1]])
        self._add([_series(sample, theory, {"linestyle": "none", "marker": "+", "color": LINE_COLORS[0]}),
                   _series(ends, t[0] + slope * (ends - q[0]), {"color": "#ff0000", "linestyle": "-."})])
        axes = self._axes()
        levels = [p for p in (0.001, 0.003, 0.01, 0.02, 0.05, 0.1, 0.25, 0.5, 0.75, 0.9, 0.95, 0.98, 0.99, 0.997, 0.999)
                  if theory[0] - 0.5 <= norm.ppf(p) <= theory[-1] + 0.5]
        axes.ticks[1] = tuple(float(norm.ppf(p)) for p in levels)
        axes.ticklabels[1] = tuple(f"{p:g}" for p in levels)
        axes.xlabel, axes.ylabel, axes.grid = "Data", "Probability", True
        axes.chart, axes.chart_ticks = "probability", True
        self._changed(self._current())

    def cdfplot(self, x):
        """Draw the empirical cumulative distribution of a sample as a step line.

        Example: cdfplot(randn(100, 1))
        """
        sample = np.sort(vector(x, "Sample"))
        sample = sample[np.isfinite(sample)]
        if not sample.size:
            raise ValueError("The sample must not be empty")
        values, counts = np.unique(sample, return_counts=True)
        levels = np.cumsum(counts) / sample.size
        pad = 0.05 * (np.ptp(values) or 1.0)
        self._add([Artist("step", (np.r_[values[0] - pad, values, values[-1] + pad], np.r_[0, levels, 1]),
                          {"where": "post"})])
        axes = self._axes()
        axes.title, axes.xlabel, axes.ylabel, axes.grid = "Empirical distribution", "x", "F(x)", True
        self._changed(self._current())

    def pareto(self, y, names=None):
        """Draw values as bars in descending order with their cumulative sum.

        Example: pareto([12, 5, 30, 8], ['a', 'b', 'c', 'd'])
        """
        from .plots import _series

        values = vector(y, "Values")
        if np.any(values < 0) or not values.size:
            raise ValueError("Pareto data must be nonnegative")
        labels = [str(k + 1) for k in range(values.size)] if names is None else _labels(names, values.size)
        order = np.argsort(-values, kind="stable")
        cumulative = np.cumsum(values[order])
        keep = max(1, min(10, int(np.searchsorted(cumulative, 0.95 * cumulative[-1]) + 1)))
        x = np.arange(1., keep + 1)
        self._add([Artist("bar", (x, values[order][:keep]), {"width": 0.8}), _series(x, cumulative[:keep], {})])
        axes = self._axes()
        axes.ticks[0], axes.ticklabels[0] = tuple(x), tuple(labels[k] for k in order[:keep])
        axes.limits[1] = (0.0, float(cumulative[-1]) or 1.0)
        axes.chart, axes.chart_ticks, axes.chart_limits = "pareto", True, True
        self._changed(self._current())

    def dendrogram(self, tree, leaves=30, *, Labels=None, Orientation="top", ColorThreshold=None):
        """Draw the cluster tree returned by linkage; leaves limits the number of lower nodes (0 shows all).

        Example: dendrogram(linkage([[1, 1], [1.2, 1], [4, 4], [4.2, 4.1]]))
        """
        from scipy.cluster import hierarchy

        from .plots import _series

        merges = np.atleast_2d(numeric(tree, "Cluster tree").astype(float))
        if merges.shape[1] != 3:
            raise ValueError("Supply the three-column tree returned by linkage")
        count = merges.shape[0] + 1
        sizes = np.ones(2 * count - 1)
        for k, (a, b, _) in enumerate(merges):
            sizes[count + k] = sizes[int(a) - 1] + sizes[int(b) - 1]
        full = np.column_stack((merges[:, :2] - 1, merges[:, 2], sizes[count:]))
        limit = int(scalar(leaves, "Leaf count", minimum=0))
        threshold = 0 if ColorThreshold is None else (0.7 * merges[:, 2].max() if isinstance(ColorThreshold, str)
                                                      else scalar(ColorThreshold, "ColorThreshold"))
        plan = hierarchy.dendrogram(full, no_plot=True, color_threshold=threshold,
                                    **({"truncate_mode": "lastp", "p": limit} if 0 < limit < count else {}))
        names = None if Labels is None else _labels(Labels, count)
        sideways = Orientation in ("left", "right")
        palette = {}
        items = []
        for x, y, shade in zip(plan["icoord"], plan["dcoord"], plan["color_list"]):
            x = (np.asarray(x) + 5) / 10
            paint = palette.setdefault(shade, LINE_COLORS[len(palette) % len(LINE_COLORS)])
            items.append(_series(*((np.asarray(y, float), x) if sideways else (x, np.asarray(y, float))), {"color": paint}))
        self._add(items)
        axes = self._axes()
        dim = 1 if sideways else 0
        positions = np.arange(1., len(plan["ivl"]) + 1)
        leaves_text = [(names[int(v)] if names else str(int(v) + 1)) if v.isdigit() else v for v in plan["ivl"]]
        axes.ticks[dim], axes.ticklabels[dim] = tuple(positions), tuple(leaves_text)
        axes.limits[dim] = (0.0, len(positions) + 1.0)
        axes.chart, axes.chart_ticks, axes.chart_limits = "dendrogram", True, True
        self._changed(self._current())

    # ------------------------------------------------------------ functions

    def _function_grid(self, function, limits, count):
        bounds = _interval(limits, (-5, 5))
        x, y = np.meshgrid(np.linspace(bounds[0], bounds[1], count), np.linspace(bounds[2], bounds[3], count))
        return x, y, _grid_values(function, x, y)

    def fsurf(self, function, limits=None, **properties):
        """Draw the surface of a function of two variables over [min max] or [xmin xmax ymin ymax].

        Example: fsurf(lambda x, y: sin(x) * cos(y))
        """
        item = Artist("plot_surface", self._function_grid(function, limits, 60), colormapped=True)
        self._add(style_items([item], properties), spatial=True)

    def fmesh(self, function, limits=None, **properties):
        """Draw the wireframe of a function of two variables.

        Example: fmesh(lambda x, y: x * y, [-2, 2])
        """
        item = Artist("plot_wireframe", self._function_grid(function, limits, 40), {"linewidth": 0.65})
        self._add(style_items([item], properties), spatial=True)

    def fcontour(self, function, limits=None, *, Fill="off", LevelList=None, **properties):
        """Draw contour lines of a function of two variables; Fill='on' colors the bands between them.

        Example: fcontour(lambda x, y: x**2 - y**2, [-3, 3])
        """
        options = {} if LevelList is None else {"levels": vector(LevelList, "Contour levels")}
        kind = "contourf" if str(Fill).casefold() in ("on", "true", "1") else "contour"
        item = Artist(kind, self._function_grid(function, limits, 151), options, True)
        self._add(style_items([item], properties))

    def ezplot(self, function, limits=None, *more):
        """Plot a function of one variable, or the curve f(x, y) = 0, over [-2*pi, 2*pi] by default.

        Accepts a function, a symbolic expression or text such as 'x^2 - 1' or 'x^2 + y^2 = 4'.

        Example: ezplot('sin(x)/x')
        """
        import inspect

        label = function if isinstance(function, str) else None
        if isinstance(function, str):
            function = _expression(function)
        if _is_symbolic(function):
            variables = len(function.free_symbols)
            label = label or str(function)
        else:
            try:
                variables = len([p for p in inspect.signature(function).parameters.values()
                                 if p.default is p.empty and p.kind in (p.POSITIONAL_ONLY, p.POSITIONAL_OR_KEYWORD)])
            except (TypeError, ValueError):
                variables = 1
        bounds = (-2 * np.pi, 2 * np.pi) if limits is None else limits
        if variables >= 2:
            self.fimplicit(function, bounds)
        else:
            self.fplot(function, vector(bounds, "Interval")[:2])
        axes = self._axes()
        axes.xlabel = "x"
        axes.title = label or axes.title
        self._changed(self._current())

    def ezsurf(self, function, limits=None):
        """Draw the surface of a function, symbolic expression or expression text over [-2*pi, 2*pi].

        Example: ezsurf('x*exp(-x^2-y^2)', [-2, 2])
        """
        self.fsurf(function, (-2 * np.pi, 2 * np.pi) if limits is None else limits)

    def ezmesh(self, function, limits=None):
        """Draw the wireframe of a function, symbolic expression or expression text over [-2*pi, 2*pi].

        Example: ezmesh('x*y', [-2, 2])
        """
        self.fmesh(function, (-2 * np.pi, 2 * np.pi) if limits is None else limits)

    def ezcontour(self, function, limits=None):
        """Draw contour lines of a function, symbolic expression or expression text over [-2*pi, 2*pi].

        Example: ezcontour('x^2-y^2', [-2, 2])
        """
        self.fcontour(function, (-2 * np.pi, 2 * np.pi) if limits is None else limits)

    # ------------------------------------------------------------ systems and filters

    def _panels(self, count):
        self._change_layout((count, 1), tiled=False, fresh=True)

    def _response(self, systems, compute, title, xlabel, ylabel):
        """Overlay one response per model; LineSpec texts after a model style it."""
        from .plots import _series

        items, pending = [], []
        for argument in systems:
            if isinstance(argument, str):
                if not pending:
                    raise ValueError("A LineSpec follows a model")
                pending[-1][1] = argument
            else:
                pending.append([argument, None])
        if not pending:
            raise ValueError("Supply at least one model")
        for model, spec in pending:
            y, t = compute(model)
            for column in np.asarray(np.real(y), dtype=float).reshape(np.size(t), -1).T:
                items.append(_series(np.asarray(t, dtype=float).ravel(), column.copy(), line_style(spec)))
        self._add(items)
        axes = self._axes()
        axes.title, axes.xlabel, axes.ylabel = title, xlabel, ylabel
        self._changed(self._current())

    @staticmethod
    def _split_time(arguments):
        args = list(arguments)
        time = None
        if len(args) > 1 and not isinstance(args[-1], str) and isinstance(args[-1], (int, float, np.ndarray, np.generic,
                                                                                      list, tuple, range)):
            time = args.pop()
            time = float(np.ravel(time)[0]) if np.size(time) == 1 else np.ravel(time).astype(float)
        return args, time

    def stepplot(self, *systems):
        """Plot the unit step response of one or more models, with an optional end time or time vector.

        Example: stepplot(tf(1, [1, 0.5, 1]), 20)
        """
        from .control import step

        models, time = self._split_time(systems)
        self._response(models, lambda m: step(m, time), "Step response", "Time (s)", "Amplitude")

    def impulseplot(self, *systems):
        """Plot the impulse response of one or more models, with an optional end time or time vector.

        Example: impulseplot(tf(1, [1, 0.5, 1]), 20)
        """
        from .linear_systems import impulse

        models, time = self._split_time(systems)
        self._response(models, lambda m: impulse(m, time), "Impulse response", "Time (s)", "Amplitude")

    def lsimplot(self, system, u, t, x0=None):
        """Plot the response of a model to an input signal together with the input.

        Example: t = linspace(0, 10, 200); lsimplot(tf(1, [1, 1]), sin(t), t)
        """
        from .linear_systems import lsim
        from .plots import _series

        times = vector(t, "Time")
        signal = np.asarray(u, dtype=float)
        signal = signal.reshape(times.size, -1) if signal.ndim < 2 or 1 in signal.shape else signal
        y, response_times = lsim(system, u, t, x0)[:2]
        items = [_series(times, column.copy(), {"color": "#9aa0a6"}) for column in signal.T]
        items += [_series(np.ravel(response_times).astype(float), column.copy(), {"color": LINE_COLORS[0]})
                  for column in np.asarray(np.real(y)).reshape(np.size(response_times), -1).T]
        self._add(items)
        axes = self._axes()
        axes.title, axes.xlabel, axes.ylabel = "Simulated response", "Time (s)", "Amplitude"
        self._changed(self._current())

    def _bode(self, models, w, margins=False):
        from .linear_systems import bode
        from .plots import _series

        styles, curves = [], []
        for argument in models:
            if isinstance(argument, str):
                styles[-1] = argument
            else:
                styles.append(None)
                curves.append(argument)
        results = []
        for model in curves:
            magnitude, phase, frequency = bode(model, w)
            frequency = np.ravel(frequency).astype(float)
            results.append((np.ravel(np.asarray(magnitude, float)), np.ravel(np.asarray(phase, float)), frequency))
        self._panels(2)
        for panel, label in ((1, "Magnitude (dB)"), (2, "Phase (deg)")):
            self._select_panel(panel)
            items = []
            for k, (magnitude, phase, frequency) in enumerate(results):
                with np.errstate(divide="ignore"):
                    values = 20 * np.log10(magnitude) if panel == 1 else phase
                keep = np.isfinite(values) & (frequency > 0)
                items.append(_series(frequency[keep], values[keep],
                                     {"color": LINE_COLORS[k % len(LINE_COLORS)], **line_style(styles[k])}))
            self._add(items, scales=("log", "linear"))
            axes = self._axes()
            axes.ylabel, axes.grid = label, True
        axes.xlabel = "Frequency (rad/s)"
        self._current().heading = "Bode diagram"
        self.linkaxes("all", "x")
        return results

    def bodeplot(self, *systems):
        """Draw magnitude in decibels and phase in degrees over frequency for one or more models.

        Example: bodeplot(tf(1, [1, 0.5, 1]))
        """
        models, w = self._split_time(systems)
        if w is not None and np.size(w) == 1:
            raise ValueError("Supply at least two frequencies")
        self._bode(models, w)

    def marginplot(self, system):
        """Draw a Bode diagram with the gain and phase margins marked.

        Example: marginplot(tf(4, [1, 3, 3, 1]))
        """
        from .control_response import margin

        gain, phase, gain_frequency, phase_frequency = (float(np.real(np.ravel(v)[0])) for v in margin(system))
        self._bode([system], None)
        dash = {"linestyle": ":", "color": "#555555", "label": HIDDEN}
        for panel, level in ((1, 0.0), (2, -180.0)):
            self._select_panel(panel)
            self._add([Artist("axhline", (level,), dict(dash))], overlay=True)
            for frequency in (gain_frequency, phase_frequency):
                if np.isfinite(frequency) and frequency > 0:
                    self._add([Artist("axvline", (frequency,), dict(dash))], overlay=True)
        decibels = 20 * np.log10(gain) if gain > 0 else -np.inf
        self._current().heading = (f"Gain margin {decibels:.3g} dB at {gain_frequency:.3g} rad/s\n"
                                   f"Phase margin {phase:.3g}\N{DEGREE SIGN} at {phase_frequency:.3g} rad/s")
        self._changed(self._current())

    def nyquistplot(self, *systems):
        """Draw the frequency response of one or more models in the complex plane, with the point -1 marked.

        Example: nyquistplot(tf(4, [1, 3, 3, 1]))
        """
        from .control_response import nyquist
        from .plots import _series

        models, w = self._split_time(systems)
        items, count = [], 0
        for model in models:
            if isinstance(model, str):
                style = line_style(model)
                for item in items[-2:]:
                    item.style.update(style)
                continue
            real, imaginary = (np.ravel(v).astype(float) for v in nyquist(model, w)[:2])
            keep = np.isfinite(real) & np.isfinite(imaginary) & (np.hypot(real, imaginary) < 1e6)
            paint = LINE_COLORS[count % len(LINE_COLORS)]
            count += 1
            items += [_series(real[keep], imaginary[keep], {"color": paint}),
                      _series(real[keep], -imaginary[keep], {"color": paint, "linestyle": "--"})]
        self._add([*items, _line([-1], [0], color="#ff0000", marker="+", markersize=9, linestyle="none")])
        axes = self._axes()
        axes.title, axes.xlabel, axes.ylabel, axes.grid = "Nyquist diagram", "Real axis", "Imaginary axis", True
        self._changed(self._current())

    def _complex_plane(self, zeros, poles, circle):
        items = []
        if circle:
            t = np.linspace(0, 2 * np.pi, 201)
            items.append(_line(np.cos(t), np.sin(t), color="#777777", linestyle=":", linewidth=1.0))
        zeros, poles = np.ravel(zeros).astype(complex), np.ravel(poles).astype(complex)
        if zeros.size:
            items.append(_line(zeros.real, zeros.imag, color=LINE_COLORS[0], linestyle="none", marker="o",
                               markerfacecolor="none", markersize=8, label="Zeros"))
        if poles.size:
            items.append(_line(poles.real, poles.imag, color=LINE_COLORS[1], linestyle="none", marker="x",
                               markersize=8, label="Poles"))
        items += [Artist("axhline", (0.0,), {"color": "#777777", "linewidth": 0.7, "linestyle": ":", "label": HIDDEN}),
                  Artist("axvline", (0.0,), {"color": "#777777", "linewidth": 0.7, "linestyle": ":", "label": HIDDEN})]
        return items

    def pzplot(self, *systems):
        """Mark the poles (x) and zeros (o) of one or more models in the complex plane.

        Example: pzplot(tf([1, 2], [1, 0.5, 1]))
        """
        from .control_response import pzmap

        items = []
        for model in systems:
            if isinstance(model, str):
                continue
            poles, zeros = pzmap(model)[:2]
            items += self._complex_plane(zeros, poles, bool(getattr(model, "Ts", 0)))
        self._add(items)
        axes = self._axes()
        axes.title, axes.xlabel, axes.ylabel = "Poles and zeros", "Real axis", "Imaginary axis"
        self._changed(self._current())

    def zplane(self, zeros, poles=None):
        """Mark zeros and poles of a digital filter with the unit circle.

        Row vectors are filter coefficients b and a; column vectors are zeros and poles.

        Example: zplane([1, 2, 1], [1, -0.5, 0.25])
        """
        first = np.asarray(zeros)
        second = np.asarray([1.0] if poles is None else poles)
        columns = first.ndim == 2 and first.shape[1] == 1 and first.size > 1 \
            or second.ndim == 2 and second.shape[1] == 1 and second.size > 1
        if columns:
            z, p = first.ravel(), (np.zeros(0) if poles is None else second.ravel())
        else:
            b, a = (np.trim_zeros(v.ravel().astype(complex), "f") for v in (first, second))
            if not a.size:
                raise ValueError("The denominator must not be zero")
            z = np.concatenate((np.roots(b), np.zeros(max(a.size - b.size, 0))))
            p = np.concatenate((np.roots(a), np.zeros(max(b.size - a.size, 0))))
        self._add(self._complex_plane(z, p, True))
        axes = self._axes()
        axes.aspect, axes.xlabel, axes.ylabel = "equal", "Real part", "Imaginary part"
        self._changed(self._current())

    def rlocusplot(self, system, gains=None):
        """Draw the closed-loop poles of a model for increasing feedback gain.

        Example: rlocusplot(tf(1, [1, 3, 2, 0]))
        """
        from .control_m28 import rlocus
        from .control_response import pzmap
        from .plots import _series

        roots = np.asarray(rlocus(system, gains, nargout=1))
        poles, zeros = pzmap(system)[:2]
        if roots.ndim == 2 and roots.shape[0] > roots.shape[1] and roots.shape[1] == np.size(poles):
            roots = roots.T
        items = [_series(branch.real.astype(float), branch.imag.astype(float),
                         {"color": LINE_COLORS[k % len(LINE_COLORS)]}) for k, branch in enumerate(roots)]
        self._add(items + self._complex_plane(zeros, poles, bool(getattr(system, "Ts", 0))))
        points = np.concatenate((np.ravel(poles), np.ravel(zeros))).astype(complex)
        reach = max(1.0, 2.5 * float(np.max(np.abs(points), initial=0)))
        axes = self._axes()
        axes.limits[0], axes.limits[1] = (-reach, reach), (-reach, reach)
        axes.title, axes.xlabel, axes.ylabel = "Root locus", "Real axis", "Imaginary axis"
        axes.chart, axes.chart_limits = "rlocus", True
        self._changed(self._current())

    def freqzplot(self, response, frequency, fs=None):
        """Draw magnitude and unwrapped phase of a digital frequency response.

        Example: h, w = freqz([1, 1], 1); freqzplot(h, w)
        """
        from .plots import _series

        h = np.ravel(response).astype(complex)
        w = np.ravel(frequency).astype(float)
        if h.size != w.size:
            raise ValueError("The response needs one value per frequency")
        hertz = fs is not None
        x = w if hertz else w / np.pi
        with np.errstate(divide="ignore"):
            magnitude = 20 * np.log10(np.abs(h))
        self._panels(2)
        for panel, values, label in ((1, magnitude, "Magnitude (dB)"),
                                     (2, np.degrees(np.unwrap(np.angle(h))), "Phase (deg)")):
            self._select_panel(panel)
            self._add([_series(x, np.where(np.isfinite(values), values, np.nan), {})])
            axes = self._axes()
            axes.ylabel, axes.grid = label, True
            axes.xlabel = "Frequency (Hz)" if hertz else "Normalized frequency (\\times\\pi rad/sample)"
        self._changed(self._current())


