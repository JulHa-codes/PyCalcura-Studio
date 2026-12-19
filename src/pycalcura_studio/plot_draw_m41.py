"""Drawing of single chart elements, color limits, lighting and figure annotations with Matplotlib."""

from itertools import cycle

import numpy as np

from .plot_types import DEFAULT_COLORMAP, LINE_COLORS, Artist

HIDDEN = "_hidden"  # label of elements that stay out of the legend
_OPEN_MARKERS = frozenset("x+|_")
_CYCLED = frozenset(("plot", "step", "errorbar", "bar", "barh", "stairs", "fill_between", "bar3d", "_streams"))


class Scene:
    """Shared settings of one axes while its elements are drawn."""

    def __init__(self, panel, defaults, preview):
        from matplotlib.colors import ListedColormap

        from .plot_types import ensure_colormap

        maps = ensure_colormap()
        self.panel, self.defaults, self.preview = panel, defaults, preview
        self.cmap = ListedColormap(panel.cmap) if isinstance(panel.cmap, np.ndarray) \
            else maps[panel.cmap or DEFAULT_COLORMAP]
        self.colors = cycle(panel.colors or LINE_COLORS)
        self.shared = None
        mapped = [i for i in panel.items if isinstance(i, Artist) and i.colormapped and i.visible
                  and "vmin" not in i.options]
        if len(mapped) > 1 and panel.clim is None:
            spans = [span(values(i)) for i in mapped]
            self.shared = min(s[0] for s in spans), max(s[1] for s in spans)

    def limits(self, item):
        """Data values at the ends of the colormap."""
        if self.panel.clim is not None:
            return self.panel.clim
        if "_range" in item.options:
            return item.options["_range"]
        if "vmin" in item.options:
            return item.options["vmin"], item.options["vmax"]
        low, high = self.shared or span(values(item))
        return (low, high) if low < high else (low - 0.5, high + 0.5)

    def markup(self, text, interpreter=None):
        from .plot_text_m41 import markup

        return markup(str(text), interpreter or self.defaults.get("interpreter", "tex"))


def values(item):
    """The numbers of a chart element that the colormap shows."""
    found = item.options.get("_c", item.options.get("c", item.args[-1]))
    return np.asarray(found, dtype=float) if np.asarray(found).dtype.kind in "biuf" else np.zeros(0)


def span(data):
    finite = data[np.isfinite(data)]
    return (float(finite.min()), float(finite.max())) if finite.size else (0.0, 1.0)


def _mappable(scene, item):
    from matplotlib.cm import ScalarMappable
    from matplotlib.colors import Normalize

    low, high = scene.limits(item)
    return ScalarMappable(Normalize(low, high), scene.cmap)


def draw(axes, item, scene):
    """Draw one element; return its Matplotlib object and the source of its color scale, if any."""
    if not item.visible:
        return None, None
    if not isinstance(item, Artist):
        return _series(axes, item, scene), None
    options = item.options.copy()
    text = options.pop("_text", None)
    method = item.method
    if method in _CYCLED and not {"color", "facecolor"} & options.keys():
        options["color"] = next(scene.colors)
    if method in ("plot", "step", "errorbar"):
        _line_defaults(options, scene)
    special = _SPECIAL.get(method)
    if special is not None:
        result, mappable = special(axes, item, options, scene)
    else:
        options.pop("_range", None)
        if item.colormapped:
            options["cmap"] = scene.cmap
            options["vmin"], options["vmax"] = scene.limits(item)
        result = getattr(axes, method)(*item.args, **options)
        mappable = result if item.colormapped else None
    if text:
        _reference_label(axes, item, text, scene)
    if method in ("plot", "fill") and isinstance(result, list):
        result = result[0]
    return result, mappable


def _line_defaults(options, scene):
    for key in ("linewidth", "markersize"):
        if key in scene.defaults:
            options.setdefault(key, scene.defaults[key])


def _series(axes, item, scene):
    x, y = item.x, item.y
    valid = item.finite.copy()
    if axes.get_xscale() == "log":
        valid &= x > 0
    if axes.get_yscale() == "log":
        valid &= y > 0
    options = {"marker": "." if x.size == 1 else None, **item.style}
    if options.get("color") is None:
        options["color"] = next(scene.colors)
    if "markevery" in options:
        options["markevery"] = [k for k in options["markevery"] if 0 <= k < x.size]
    _line_defaults(options, scene)
    return axes.plot(x, y if valid.all() else np.where(valid, y, np.nan), **options)[0]


def _reference_label(axes, item, text, scene):
    vertical = item.method == "axvline"
    coordinate = (item.args[0], 0.97) if vertical else (0.03, item.args[0])
    transform = axes.get_xaxis_transform() if vertical else axes.get_yaxis_transform()
    axes.annotate(scene.markup(text), coordinate, xycoords=transform, xytext=(4, -2 if vertical else 3),
                  textcoords="offset points", va="top" if vertical else "bottom", clip_on=True)


# ---------------------------------------------------------------- elements

def _scatter(axes, item, options, scene):
    marker = options.get("marker", "o")
    if options.pop("_auto", False):
        paint = next(scene.colors)
        if options.get("facecolors") == "none":
            options["edgecolors"] = paint
        else:
            options["color"] = paint
    if marker in _OPEN_MARKERS:
        edge = options.pop("edgecolors", None)
        face = options.pop("facecolors", None)
        if "c" not in options and "color" not in options:
            options["color"] = edge if edge is not None else face
    if item.colormapped:
        options["cmap"] = scene.cmap
        options["vmin"], options["vmax"] = scene.limits(item)
        if options.pop("_open", False) and marker not in _OPEN_MARKERS:
            data = options.pop("c")
            options.pop("cmap"), options.pop("vmin"), options.pop("vmax")
            source = _mappable(scene, item)
            return axes.scatter(*item.args, facecolors="none", edgecolors=source.to_rgba(data), **options), source
    options.pop("_open", None)
    result = axes.scatter(*item.args, **options)
    return result, result if item.colormapped else None


def _stem(axes, item, options, scene):
    filled = options.pop("_filled", False)
    paint = options.pop("color", None) or next(scene.colors)
    marker = options.pop("marker", "o")
    style = {key: options.pop(key) for key in ("linestyle", "linewidth") if key in options}
    size = options.pop("markersize", None)
    edge, face = options.pop("markeredgecolor", None), options.pop("markerfacecolor", None)
    label = options.pop("label", None)
    result = axes.stem(*item.args, basefmt=options.get("basefmt", "gray"), bottom=options.get("bottom", 0),
                       label=label)
    result.markerline.set(marker="None" if marker == "none" else marker, color=paint)
    result.stemlines.set(color=paint, **style)
    result.markerline.set_markerfacecolor(face if face is not None else paint if filled else "none")
    if edge is not None:
        result.markerline.set_markeredgecolor(edge)
    if size is not None:
        result.markerline.set_markersize(size)
    return result, None


def _surface(axes, item, options, scene):
    x, y, z = item.args
    rows, columns = z.shape
    options.update(rcount=min(rows, 150) if scene.preview else rows, ccount=min(columns, 150) if scene.preview
                   else columns)
    wire = options.pop("_wire", False)
    if item.method == "plot_wireframe" or wire:
        options.pop("_c", None), options.pop("_range", None), options.pop("facecolor", None)
        edge = options.pop("edgecolor", None)
        if edge is not None and not (isinstance(edge, str) and edge == "none"):
            options["color"] = edge
        return axes.plot_wireframe(x, y, z, **{"color": next(scene.colors), **options}), None
    panel = scene.panel
    if panel.shading == "faceted":
        options.setdefault("edgecolor", "black")
        options.setdefault("linewidth", 0.2)
    elif panel.shading in ("flat", "interp") and "edgecolor" not in options:
        options.update(linewidth=0, antialiased=False)
    colors = options.pop("_c", None)
    options.pop("_range", None)
    lit = panel.light is not None and panel.lighting
    mappable = _mappable(scene, item) if item.colormapped else None
    if colors is None and not lit:
        if mappable is not None:
            options.update(cmap=scene.cmap, vmin=mappable.norm.vmin, vmax=mappable.norm.vmax)
        result = axes.plot_surface(x, y, z, **options)
        return result, result if mappable is not None else None
    if mappable is None:
        from matplotlib.colors import to_rgba

        faces = np.tile(to_rgba(options.pop("color", LINE_COLORS[0])), (*z.shape, 1))
    elif colors is not None and np.ndim(colors) == 3:
        rgb = np.clip(colors, 0, 1)
        faces, mappable = np.concatenate((rgb[:, :, :3], np.ones((*rgb.shape[:2], 1))), axis=-1), None
    else:
        faces = mappable.to_rgba(np.ma.masked_invalid(z if colors is None else colors))
        faces[~np.isfinite(z if colors is None else colors)] = 0
    if lit:
        faces = faces.copy()
        faces[:, :, :3] *= _intensity(x, y, z, panel)[:, :, None]
    if "alpha" in options:
        faces[:, :, 3] = faces[:, :, 3] * options.pop("alpha")
    return axes.plot_surface(x, y, z, facecolors=faces, shade=False, **options), mappable


def _intensity(x, y, z, panel):
    """Brightness of each surface vertex for the light direction of the axes."""
    points = [(a - np.nanmin(a)) / (np.ptp(a[np.isfinite(a)]) or 1.0) for a in (x, y, z)]
    along = np.stack([np.gradient(a, axis=1) for a in points], axis=-1)
    across = np.stack([np.gradient(a, axis=0) for a in points], axis=-1)
    normal = np.cross(along, across)
    length = np.linalg.norm(normal, axis=-1, keepdims=True)
    normal = np.nan_to_num(normal / np.where(length > 0, length, 1))
    azimuth, elevation = np.radians(panel.light)
    light = np.array([np.cos(elevation) * np.cos(azimuth), np.cos(elevation) * np.sin(azimuth), np.sin(elevation)])
    shine = np.abs(normal @ light)
    return 1 - panel.material + panel.material * shine


def _trisurf(axes, item, options, scene):
    if options.pop("_wire", False):
        faces = tuple(np.column_stack([np.asarray(a)[f] for a in item.args]) for f in options["triangles"])
        edges = {"facecolor": "none", "edgecolor": options.get("edgecolor", "black"),
                 "linewidth": options.get("linewidth", 0.5)}
        return _polygons(axes, Artist("_polygons", (faces,), edges), edges, scene)
    if item.colormapped:
        options["cmap"] = scene.cmap
        options["vmin"], options["vmax"] = scene.limits(item)
        options.pop("color", None)
    if scene.panel.shading in ("flat", "interp"):
        options.update(edgecolor="none", linewidth=0, antialiased=False)
    result = axes.plot_trisurf(*item.args, **options)
    return result, result if item.colormapped else None


def _polygons(axes, item, options, scene):
    from mpl_toolkits.mplot3d.art3d import Poly3DCollection

    data = options.pop("c", None)
    label = options.pop("label", None)
    options.pop("_range", None)
    faces = item.args[0]
    if scene.panel.light is None or not scene.panel.lighting:
        lit = None
    else:
        azimuth, elevation = np.radians(scene.panel.light)
        lit = np.array([np.cos(elevation) * np.cos(azimuth), np.cos(elevation) * np.sin(azimuth), np.sin(elevation)])
    mappable = None
    if data is not None and item.colormapped:
        mappable = _mappable(scene, item)
        options["facecolor"] = mappable.to_rgba(np.asarray(data, dtype=float))
    if lit is not None and len(faces) and len(faces[0]) >= 3 and all(len(f) == len(faces[0]) for f in faces[:1]):
        from matplotlib.colors import to_rgba_array

        corners = np.array([f[:3] for f in faces], dtype=float)
        normal = np.cross(corners[:, 1] - corners[:, 0], corners[:, 2] - corners[:, 0])
        length = np.linalg.norm(normal, axis=1, keepdims=True)
        shine = np.abs(normal / np.where(length > 0, length, 1) @ lit)
        paint = np.broadcast_to(to_rgba_array(options.get("facecolor", LINE_COLORS[0])), (len(faces), 4)).copy()
        paint[:, :3] *= (1 - scene.panel.material + scene.panel.material * shine)[:, None]
        options["facecolor"] = paint
    collection = Poly3DCollection(list(faces), **options)
    if label:
        collection.set_label(label)
    axes.add_collection3d(collection, autolim=False)
    if len(faces):
        points = np.concatenate(faces)
        axes.auto_scale_xyz(points[:, 0], points[:, 1], points[:, 2], had_data=len(axes.collections) > 1)
    return collection, mappable


def _pcolormesh(axes, item, options, scene):
    x, y, c = item.args
    flat = options.pop("_flat", False)
    shading = scene.panel.shading
    if item.colormapped:
        options["cmap"] = scene.cmap
        options["vmin"], options["vmax"] = scene.limits(item)
    options.pop("_range", None)
    if shading == "interp" and not flat:
        options.pop("edgecolors", None), options.pop("linewidth", None)
        result = axes.pcolormesh(x, y, c, shading="gouraud", **options)
    else:
        if shading != "flat" and not flat:
            options = {"edgecolors": "black", "linewidth": 0.3, **options}
        result = axes.pcolormesh(x, y, c[:-1, :-1], shading="flat", **options)
    return result, result if item.colormapped else None


def _contour(axes, item, options, scene):
    labels = options.pop("_showtext", False)
    edge = options.pop("_lines", None)
    options.pop("label", None)
    if item.colormapped:
        options["cmap"] = scene.cmap
        options["vmin"], options["vmax"] = scene.limits(item)
    result = getattr(axes, item.method)(*item.args, **options)
    lines = result
    if item.method == "contourf" and (edge is not None or labels) and not scene.panel.spatial:
        lines = axes.contour(*item.args, levels=result.levels, colors=[edge or "black"], linewidths=0.6)
    if labels and not scene.panel.spatial and len(lines.levels):
        axes.clabel(lines, inline=True, fontsize=8)
    return result, result if item.colormapped else None


def _text(axes, item, options, scene):
    interpreter = options.pop("_interpreter", None)
    units = options.pop("_units", "data")
    options.pop("label", None)
    if "fontsize" in scene.defaults:
        options.setdefault("fontsize", scene.defaults["fontsize"])
    content = scene.markup(item.args[-1], interpreter)
    if units == "normalized":
        writer = axes.text2D if scene.panel.spatial else axes.text
        return writer(*item.args[:2], content, transform=axes.transAxes, **{**options, "clip_on": False}), None
    return axes.text(*item.args[:-1], content, **options), None


def _boxes(axes, item, options, scene):
    samples = item.args[0]
    paint = options["color"]
    line = {"color": paint}
    outliers = {"marker": options["sym"] or "None", "markeredgecolor": LINE_COLORS[1], "markersize": 5}
    result = axes.boxplot(list(samples), widths=options["widths"], whis=options["whis"], notch=options["notch"],
                          orientation="horizontal" if options["flip"] else "vertical", manage_ticks=False,
                          showfliers=bool(options["sym"]), boxprops=line, whiskerprops=line, capprops=line,
                          medianprops={"color": LINE_COLORS[1]}, flierprops=outliers)
    return (result["boxes"] or [None])[0], None


def _streams(axes, item, options, scene):
    return axes.streamplot(*item.args, **options).lines, None


def _bar3d(axes, item, options, scene):
    label = options.pop("label", None)
    result = axes.bar3d(*item.args, **options)
    if label:
        result.set_label(label)
    return result, None


_SPECIAL = {"scatter": _scatter, "stem": _stem, "plot_surface": _surface, "plot_wireframe": _surface,
            "plot_trisurf": _trisurf, "_polygons": _polygons, "pcolormesh": _pcolormesh, "contour": _contour,
            "contourf": _contour, "text": _text, "_boxes": _boxes, "_streams": _streams, "bar3d": _bar3d}


# ---------------------------------------------------------------- figure annotations

def annotate(figure, notes, defaults):
    """Draw lines, arrows, shapes and text boxes in figure fractions."""
    from matplotlib.lines import Line2D
    from matplotlib.patches import Ellipse, FancyArrowPatch, Rectangle

    from .plot_text_m41 import markup

    for note in notes:
        kind, place = note["kind"], note["place"]
        shared = {"transform": figure.transFigure, "linewidth": note["width"], "linestyle": note["style"]}
        artists = []
        if kind == "line":
            artists.append(Line2D([place[0], place[2]], [place[1], place[3]], color=note["color"], **shared))
        elif kind in ("arrow", "doublearrow", "textarrow"):
            artists.append(FancyArrowPatch(place[:2], place[2:], color=note["color"], mutation_scale=12,
                                           shrinkA=0, shrinkB=0, arrowstyle="<|-|>" if kind == "doublearrow" else "-|>",
                                           **shared))
        else:
            style = {"edgecolor": note["edge"], "facecolor": note["fill"] or "none", **shared}
            if kind == "ellipse":
                artists.append(Ellipse((place[0] + place[2] / 2, place[1] + place[3] / 2), place[2], place[3], **style))
            else:
                artists.append(Rectangle(place[:2], place[2], place[3], **style))
        for artist in artists:
            artist.set_in_layout(False)
            figure.add_artist(artist)
        if not note["text"]:
            continue
        options = {"color": note["color"], "fontweight": "bold" if note["bold"] else "normal",
                   "fontsize": note["fontsize"] or defaults.get("fontsize", 10)}
        content = markup(note["text"], note["interpreter"])
        if kind in ("arrow", "doublearrow", "textarrow", "line"):
            left = place[2] >= place[0]
            label = figure.text(place[0], place[1], content, ha="right" if left else "left", va="center", **options)
        else:
            x = {"left": place[0] + 0.008, "center": place[0] + place[2] / 2}.get(note["ha"], place[0] + place[2] - 0.008)
            y = {"top": place[1] + place[3] - 0.008, "center": place[1] + place[3] / 2}.get(note["va"], place[1] + 0.008)
            label = figure.text(x, y, content, ha=note["ha"], va=note["va"], **options)
        label.set_in_layout(False)
