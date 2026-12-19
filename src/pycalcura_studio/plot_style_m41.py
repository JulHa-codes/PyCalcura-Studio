"""Name-value appearance properties shared by chart commands and graphics handles."""

import numpy as np

from .plot_types import _LINESTYLES, _MARKERS, Artist, color, numeric, scalar, vector


PROPERTIES = {name.casefold(): name for name in """
    Color LineWidth LineStyle Marker MarkerSize MarkerFaceColor MarkerEdgeColor MarkerIndices DisplayName
    FaceColor EdgeColor FaceAlpha EdgeAlpha LineColor ShowText SizeData CData AlignVertexCenters MarkerFaceAlpha
    MarkerEdgeAlpha Clipping HandleVisibility Tag UserData FaceLighting EdgeLighting AmbientStrength SpecularStrength
    DiffuseStrength SpecularExponent BackFaceLighting LineJoin AlphaData CDataMapping HitTest PickableParts MeshStyle
    ButtonDownFcn MarkerMode Annotation
""".split()}
_IGNORED = frozenset("""
    alignvertexcenters clipping handlevisibility tag userdata facelighting edgelighting ambientstrength specularstrength
    diffusestrength specularexponent backfacelighting linejoin hittest pickableparts meshstyle buttondownfcn markermode
    annotation cdatamapping
""".split())
_LINES = frozenset(("plot", "step", "errorbar", "axvline", "axhline", "stem", "triplot", "_plot3"))
_FACES = frozenset(("bar", "barh", "stairs", "fill_between", "fill", "bar3d", "_polygons", "plot_surface",
                    "plot_trisurf", "pcolormesh"))


def _paint(value):
    """A color, 'none', or None for automatic and data-driven colors."""
    if isinstance(value, str):
        key = value.casefold()
        if key == "none":
            return "none"
        if key in ("auto", "flat", "interp", "texturemap"):
            return None
    return color(np.ravel(value) if not isinstance(value, str) else value)


def _put(options, key, value):
    if value is None:
        options.pop(key, None)
    else:
        options[key] = value


def marker_options(name, value):
    """Matplotlib line option for a marker property."""
    if name == "MarkerIndices":
        return "markevery", [int(v) - 1 for v in vector(value, name)]
    key = "markerfacecolor" if name == "MarkerFaceColor" else "markeredgecolor"
    return key, _paint(value)


def style_item(item, name, value):
    """Apply one appearance property to a chart element; properties without a meaning there are accepted."""
    key = str(name).casefold()
    if key not in PROPERTIES:
        raise ValueError(f"Unsupported chart property: {name}")
    if key in _IGNORED:
        return
    name = PROPERTIES[key]
    artist = isinstance(item, Artist)
    options = item.options if artist else item.style
    method = item.method if artist else "plot"
    if name == "DisplayName":
        _put(options, "label", str(value) or None)
    elif name == "LineWidth":
        width = scalar(value, name, minimum=0)
        if method in ("contour", "scatter"):
            options["linewidths"] = width
        elif method not in ("imshow", "contourf"):
            options["linewidth"] = width
    elif name == "LineStyle":
        if value not in _LINESTYLES:
            raise ValueError("LineStyle must be '-', '--', ':', '-.' or 'none'")
        if method == "contour":
            options["linestyles"] = "solid" if value == "none" else value
        elif method == "plot_surface" and value == "none":
            options["edgecolor"] = "none"
        elif method in _FACES and value == "none":
            options["linewidth"] = 0
        elif method in _LINES or method in _FACES:
            options["linestyle"] = value
    elif name in ("FaceAlpha", "EdgeAlpha", "AlphaData", "MarkerFaceAlpha", "MarkerEdgeAlpha"):
        if name in ("EdgeAlpha", "MarkerEdgeAlpha") or isinstance(value, str):
            return
        alpha = numeric(value, name).astype(float)
        options["alpha"] = float(alpha) if alpha.size == 1 else np.clip(alpha, 0, 1)
    elif name == "ShowText":
        options["_showtext"] = str(value).casefold() not in ("off", "false", "0", "0.0")
    elif name == "SizeData":
        if method == "scatter":
            options["s"] = vector(value, name)
    elif name == "Marker":
        if not isinstance(value, str) or value not in (*_MARKERS, "none"):
            raise ValueError("Unknown marker")
        if method in _LINES or method == "scatter":
            options["marker"] = "None" if value == "none" else value
    elif name == "MarkerSize":
        if method in _LINES:
            options["markersize"] = scalar(value, name, minimum=0)
    elif method == "scatter":
        _scatter_color(item, options, name, value)
    elif name in ("MarkerFaceColor", "MarkerEdgeColor", "MarkerIndices"):
        if method in _LINES:
            _put(options, *marker_options(name, value))
    elif name == "CData":
        _color_data(item, options, method, value)
    elif name == "LineColor" or name in ("EdgeColor", "Color") and method in ("contour", "contourf"):
        paint = _paint(value)
        if method == "contour" and paint != "none":
            if paint is None:
                options.pop("colors", None)
                item.colormapped = True
            else:
                options["colors"] = [paint]
                item.colormapped = False
    elif name == "FaceColor":
        _face_color(item, options, method, _paint(value))
    elif name == "EdgeColor":
        paint = _paint(value)
        if method == "plot_wireframe":
            _put(options, "color", paint)
        elif method in _FACES:
            _put(options, "edgecolors" if method == "pcolormesh" else "edgecolor", paint)
            if method in ("plot_surface", "plot_trisurf"):
                options["linewidth"] = 0 if paint == "none" else options.get("linewidth") or 0.4
            if method == "pcolormesh" and paint == "none":
                options["_flat"] = True
    elif name == "Color":
        if method in _LINES or method in ("text", "quiver", "plot_wireframe"):
            _put(options, "color", _paint(value))
        elif method in _FACES:
            _face_color(item, options, method, _paint(value))


def _scatter_color(item, options, name, value):
    if name == "CData":
        from .plot_types import _scatter_style

        mapped_options, mapped = _scatter_style(36, value, True, item.args[0].size, "")
        for key in ("c", "color", "facecolors", "edgecolors"):
            options.pop(key, None)
        options.update({k: v for k, v in mapped_options.items() if k in ("c", "color")})
        item.colormapped = mapped
        return
    paint = _paint(value)
    if name in ("MarkerFaceColor", "FaceColor"):
        options.pop("color", None)
        if paint is not None:
            options.pop("c", None)
            item.colormapped = False
            options["facecolors"] = paint
    elif name in ("MarkerEdgeColor", "EdgeColor"):
        existing = options.pop("color", None)
        if existing is not None:
            options["facecolors"] = existing
        _put(options, "edgecolors", paint)
    elif name == "Color" and paint is not None:
        options.pop("c", None)
        item.colormapped = False
        options["edgecolors"] = paint
        if not (isinstance(options.get("facecolors"), str) and options["facecolors"] == "none"):
            options["facecolors"] = paint


def _face_color(item, options, method, paint):
    if method in ("plot_surface", "plot_trisurf"):
        if paint is None:
            options.pop("color", None)
            item.colormapped = True
        elif paint == "none":
            options["_wire"] = True
        else:
            options["color"] = paint
            item.colormapped = False
        return
    if method == "bar3d":
        _put(options, "color", paint)
    elif method == "_polygons":
        _put(options, "facecolor", paint)
    elif method in _FACES and method != "pcolormesh":
        _put(options, "facecolor", paint)


def _color_data(item, options, method, value):
    data = numeric(value, "Color data").astype(float, copy=True)
    if method in ("imshow", "pcolormesh"):
        if data.shape[:2] != np.shape(item.args[-1])[:2]:
            raise ValueError("Color data must keep the size of the image")
        item.args = (*item.args[:-1], data)
    elif method == "plot_surface":
        if data.shape[:2] != np.shape(item.args[-1]):
            raise ValueError("Color data must match the size of Z")
        options["_c"] = data
    elif method in ("bar", "barh") and data.shape[-1] == 3:
        options["color"] = np.clip(data.reshape(-1, 3), 0, 1)


def style_items(items, properties):
    for name, value in properties.items():
        for item in items:
            style_item(item, name, value)
    return items


def split_style(arguments):
    """Separate a trailing LineSpec from positional chart data."""
    if arguments and isinstance(arguments[-1], str):
        return list(arguments[:-1]), arguments[-1]
    return list(arguments), None
