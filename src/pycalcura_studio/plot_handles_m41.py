"""Graphics handles: references to figures, axes, labels and chart elements with named properties."""

import numpy as np

from .plot_style_m41 import PROPERTIES, style_item
from .plot_types import LINE_COLORS, Artist, color, scalar, vector


_LIMITS = {"xlim": 0, "ylim": 1, "zlim": 2}
_TEXTS = {"title": "title", "xlabel": "xlabel", "ylabel": "ylabel", "zlabel": "zlabel", "subtitle": "subtitle",
          "label": "colorbar"}
_TYPES = {"plot": "line", "scatter": "scatter", "bar": "bar", "barh": "bar", "stairs": "histogram", "step": "stair",
          "fill_between": "area", "fill": "patch", "_polygons": "patch", "errorbar": "errorbar", "stem": "stem",
          "plot_surface": "surface", "plot_wireframe": "surface", "plot_trisurf": "patch", "contour": "contour",
          "contourf": "contour", "imshow": "image", "pcolormesh": "surface", "text": "text", "quiver": "quiver",
          "axvline": "constantline", "axhline": "constantline", "bar3d": "surface", "pie": "patch"}


def is_handle(value):
    return isinstance(value, (Handle, HandleGroup))


def _plain(value):
    from .plots import _plain_text

    return _plain_text(value)


def _rows(values):
    return np.array([[float(v) for v in values]])


def _rgb(value):
    from matplotlib.colors import to_rgb

    return np.array([to_rgb(value)])


class Handle:
    """One graphics object. Properties are read and written by name, for example handle.Color."""

    _mscript_handle = True
    __array_ufunc__ = None

    def __init__(self, store, kind, figure=None, axes=None, item=None, name=""):
        object.__setattr__(self, "_state", (store, kind, figure, axes, item, name))

    store = property(lambda self: self._state[0])
    kind = property(lambda self: self._state[1])
    figure = property(lambda self: self._state[2])
    axes = property(lambda self: self._state[3])
    item = property(lambda self: self._state[4])
    name = property(lambda self: self._state[5])

    def _key(self):
        target = {"figure": self.figure, "axes": self.axes, "item": self.item}.get(self.kind)
        return self.kind, id(target if target is not None else self.axes or self.figure), self.name

    def __eq__(self, other):
        if not isinstance(other, Handle):
            return False
        return self._key() == other._key()

    def __hash__(self):
        return hash(self._key())

    def __bool__(self):
        return self.valid()

    def __repr__(self):
        return f"<{self.get('Type') if self.valid() else 'deleted'} handle>"

    def __getattr__(self, name):
        if name.startswith("_"):
            raise AttributeError(name)
        return self.get(name)

    def __setattr__(self, name, value):
        self.assign(name, value)

    # ------------------------------------------------------------ state

    def number(self):
        for number, figure in self.store._figures.items():
            if figure is self.figure:
                return number
        return None

    def valid(self):
        if self.kind == "root":
            return True
        if self.number() is None:
            return False
        if self.kind in ("figure", "layout") or self.name == "heading":
            return True
        if self.kind == "annotation":
            return any(self.item is note for note in self.figure.annotations)
        if not any(self.axes is a or self.axes is a.twin for a in self.figure.panels.values()):
            return False
        return self.item is None or any(self.item is i for i in self.axes.items)

    def check(self):
        if not self.valid():
            raise ValueError("The graphics object was deleted")

    def changed(self):
        self.store._changed(self.figure)

    def data(self):
        """Free-form values stored with the object (Tag, UserData, application data)."""
        if self.kind == "annotation":
            return self.item.setdefault("data", {})
        target = next((t for t in (self.item, self.axes, self.figure) if t is not None), None)
        if target is None:
            return vars(self.store).setdefault("root_data", {})
        return vars(target).setdefault("data", {})

    def remove(self):
        if not self.valid():
            return
        if self.kind == "figure":
            self.store.close(self.number())
        elif self.kind == "item":
            self.axes.items[:] = [i for i in self.axes.items if i is not self.item]
            self.changed()
        elif self.kind == "axes":
            for key, axes in list(self.figure.panels.items()):
                if axes is self.axes:
                    del self.figure.panels[key]
                    if self.figure.panel == key:
                        self.figure.panel = next(iter(self.figure.panels), None)
                elif axes.twin is self.axes:
                    axes.twin, axes.side = None, "left"
            self.changed()
        elif self.kind == "legend":
            self.axes.legend = None
            self.changed()
        elif self.kind == "colorbar":
            self.axes.colorbar = False
            self.changed()
        elif self.kind == "text":
            self.assign("String", "")
        elif self.kind == "annotation":
            self.figure.annotations[:] = [n for n in self.figure.annotations if n is not self.item]
            self.changed()

    # ------------------------------------------------------------ properties

    def get(self, name):
        key = str(name).casefold()
        self.check()
        if key in ("type", "beingdeleted"):
            return {"item": _TYPES.get(getattr(self.item, "method", "plot"), "graphics"), "root": "root"}.get(
                self.kind, self.kind) if key == "type" else "off"
        if key == "parent":
            return (Handle(self.store, "axes", self.figure, self.axes) if self.axes is not None and self.kind != "axes"
                    else Handle(self.store, "figure", self.figure) if self.kind == "axes" else Handle(self.store, "root"))
        method = getattr(type(self), f"_get_{self.kind}", None)
        result = method(self, key) if method else None
        if result is None:
            data = self.data()
            if key in data:
                return data[key]
            if key in ("tag", "userdata"):
                return "" if key == "tag" else np.zeros((0, 0))
            raise AttributeError(f"The {self.kind} handle has no property {name!r}")
        return result

    def assign(self, name, value):
        """Set a property and return whether it changes the drawing; unknown ones are only stored."""
        key = str(name).casefold()
        self.check()
        if is_handle(value) and key not in ("userdata", "currentaxes", "parent"):
            return True  # handle.Title.String = ... writes the same label handle back
        if key not in ("userdata",):
            value = _plain(value)
        method = getattr(type(self), f"_set_{self.kind}", None)
        known = bool(method and method(self, key, value))
        if known:
            if self.figure is not None:
                self.changed()
        else:
            self.data()[key] = value
        return known or key in ("tag", "userdata")

    # root --------------------------------------------------------------

    def _get_root(self, key):
        if key == "screensize":
            return _rows((1, 1, 1440, 900))
        if key == "currentfigure":
            active = self.store._active
            return np.zeros((0, 0)) if active is None else Handle(self.store, "figure", self.store._figures[active])
        if key == "children":
            return HandleGroup(Handle(self.store, "figure", f) for f in reversed(self.store._figures.values()))
        if key == "units":
            return "pixels"
        return None

    def _set_root(self, key, value):
        if key == "currentfigure" and is_handle(value):
            self.store.figure(value.number())
            return True
        names = {"defaultlinelinewidth": "linewidth", "defaultaxesfontsize": "fontsize",
                 "defaulttextfontsize": "fontsize", "defaultlinemarkersize": "markersize",
                 "defaulttextinterpreter": "interpreter", "defaultaxesfontname": "fontname"}
        if key in names:
            self.store.defaults[names[key]] = value if isinstance(value, str) else scalar(value, "Default value")
            return True
        return key.startswith("default")

    # figure ------------------------------------------------------------

    def _get_figure(self, key):
        data = self.data()
        if key == "number":
            return float(self.number())
        if key == "currentaxes":
            axes = self.figure.panels.get(self.figure.panel)
            return np.zeros((0, 0)) if axes is None else Handle(self.store, "axes", self.figure, axes)
        if key == "children":
            return HandleGroup(Handle(self.store, "axes", self.figure, a)
                               for _, a in sorted(self.figure.panels.items(), reverse=True))
        if key == "color":
            return _rgb(self.figure.background or "white")
        if key in ("position", "outerposition", "innerposition"):
            return data.get(key, _rows((100, 100, 560, 420)))
        return {"name": data.get("name", ""), "visible": data.get("visible", "on"),
                "units": data.get("units", "pixels")}.get(key)

    def _set_figure(self, key, value):
        if key == "color":
            self.figure.background = None if isinstance(value, str) and value == "none" else color(
                value if isinstance(value, str) else np.ravel(value))
            return True
        if key == "currentaxes" and is_handle(value):
            self.store._select_axes(value)
            return True
        self.data()[key] = value
        return key in ("name", "position", "units", "numbertitle", "visible", "outerposition", "windowstyle",
                       "windowstate", "menubar", "toolbar", "renderer", "paperposition", "papersize", "paperunits",
                       "paperpositionmode", "doublebuffer", "innerposition", "colormap", "resize", "paperorientation",
                       "inverthardcopy", "closerequestfcn")

    # layout ------------------------------------------------------------

    def _get_layout(self, key):
        if key == "title":
            return Handle(self.store, "text", self.figure, None, None, "heading")
        if key == "gridsize":
            return _rows(self.figure.layout)
        return None

    def _set_layout(self, key, value):
        return key in ("tilespacing", "padding")

    # axes --------------------------------------------------------------

    def _numeric_limits(self, dim):
        with self.store._focused(self):
            return _rows(self.store._current_limits()[dim])

    def _get_axes(self, key):
        axes = self.axes
        if key in _TEXTS and key != "label":
            return Handle(self.store, "text", self.figure, axes, None, _TEXTS[key])
        if key in _LIMITS:
            return self._numeric_limits(_LIMITS[key])
        if key in ("xaxis", "yaxis", "zaxis"):
            return Handle(self.store, "ruler", self.figure, axes, None, key[0])
        if key in ("xscale", "yscale"):
            return axes.scales["xy".index(key[0])]
        if key in ("xdir", "ydir", "zdir"):
            return "reverse" if "xyz".index(key[0]) in axes.reversed else "normal"
        if key in ("xtick", "ytick", "ztick", "xticklabel", "yticklabel", "zticklabel"):
            with self.store._focused(self):
                value = getattr(self.store, key + "s")()
            if key.endswith("tick"):
                return _rows(value)
            from .container_types_m26 import CellArray
            from .text_chars_m26 import char

            return CellArray((len(value), 1), [char(v) for v in value])
        if key in ("xcolor", "ycolor"):
            return _rgb(axes.ruler_colors.get("xy".index(key[0]), "black"))
        if key == "children":
            return HandleGroup(Handle(self.store, "item", self.figure, axes, i) for i in reversed(axes.items))
        if key == "colororder":
            from matplotlib.colors import to_rgb

            return np.array([to_rgb(c) for c in axes.colors or LINE_COLORS])
        if key == "clim":
            with self.store._focused(self):
                return _rows(self.store.clim())
        if key == "view":
            return _rows(axes.view or ((-37.5, 30) if axes.spatial else (0, 90)))
        if key == "legend":
            return Handle(self.store, "legend", self.figure, axes) if axes.legend is not None else np.zeros((0, 0))
        if key in ("position", "innerposition", "outerposition"):
            return _rows(axes.position or self.data().get("position", np.array([0.13, 0.11, 0.775, 0.815])).ravel())
        return {"fontsize": float(axes.fontsize or 10), "fontname": axes.fontname or "sans-serif",
                "linewidth": float(axes.linewidth or 0.8), "box": "on" if axes.box else "off",
                "visible": "on" if axes.visible else "off", "xgrid": "on" if axes.grid else "off",
                "ygrid": "on" if axes.grid else "off", "nextplot": "add" if axes.holding else "replace",
                "color": _rgb(axes.background or "white"), "units": "normalized",
                "xticklabelrotation": float(axes.tickangle.get(0, 0)),
                "yticklabelrotation": float(axes.tickangle.get(1, 0)),
                "currentpoint": np.zeros((2, 3)), "dataaspectratio": _rows(axes.data_aspect or (1, 1, 1)),
                "xaxislocation": axes.axis_location.get(0, "bottom"),
                "yaxislocation": axes.axis_location.get(1, "left")}.get(key)

    def _set_axes(self, key, value):
        axes, store = self.axes, self.store
        if key in _TEXTS and key != "label":
            return Handle(store, "text", self.figure, axes, None, _TEXTS[key])._set_text("string", value)
        with store._focused(self):
            if key in _LIMITS:
                getattr(store, key)(np.ravel(value) if not isinstance(value, str) else value)
            elif key in ("xlimmode", "ylimmode", "zlimmode"):
                getattr(store, key[:4])(value)
            elif key in ("xtick", "ytick", "ztick"):
                getattr(store, key + "s")(value)
            elif key in ("xticklabel", "yticklabel", "zticklabel"):
                getattr(store, key + "s")(value)
            elif key in ("xticklabelrotation", "yticklabelrotation"):
                getattr(store, key[0] + "tickangle")(value)
            elif key in ("clim", "colormap", "box", "view", "colororder"):
                if key == "view":
                    store.view(*np.ravel(value))
                else:
                    getattr(store, key)(value)
            elif key == "dataaspectratio":
                store.daspect(value)
            elif key == "plotboxaspectratio":
                store.pbaspect(value)
            elif key in ("xgrid", "ygrid", "zgrid"):
                store.grid(value)
            elif key in ("xminorgrid", "yminorgrid"):
                axes.minor_grid = value != "off"
            else:
                return self._set_axes_state(key, value)
        return True

    def _set_axes_state(self, key, value):
        axes = self.axes
        if key in ("xscale", "yscale"):
            if value not in ("log", "linear"):
                raise ValueError(f"{key} must be 'log' or 'linear'")
            scales = list(axes.scales)
            scales["xy".index(key[0])] = value
            axes.scales = tuple(scales)
        elif key in ("xdir", "ydir", "zdir"):
            if value not in ("normal", "reverse"):
                raise ValueError("The axis direction must be 'normal' or 'reverse'")
            dim = "xyz".index(key[0])
            axes.reversed = axes.reversed - {dim} if value == "normal" else axes.reversed | {dim}
        elif key == "fontsize":
            axes.fontsize = scalar(value, "FontSize", minimum=0, strict=True)
        elif key == "fontname":
            axes.fontname = str(value)
        elif key == "linewidth":
            axes.linewidth = scalar(value, "LineWidth", minimum=0)
        elif key == "visible":
            axes.visible = value != "off"
        elif key == "nextplot":
            axes.holding = value in ("add", "replacechildren")
        elif key == "color":
            axes.background = None if isinstance(value, str) and value == "none" else color(
                value if isinstance(value, str) else np.ravel(value))
        elif key in ("xcolor", "ycolor"):
            axes.ruler_colors["xy".index(key[0])] = color(value if isinstance(value, str) else np.ravel(value))
        elif key in ("xaxislocation", "yaxislocation"):
            if value not in ("bottom", "top", "left", "right", "origin"):
                raise ValueError("Unknown axis location")
            axes.axis_location["xy".index(key[0])] = value
        elif key == "position":
            rectangle = vector(value, "Position")
            if rectangle.size != 4:
                raise ValueError("Position must be [left, bottom, width, height]")
            axes.position = tuple(rectangle) if np.all(np.abs(rectangle) <= 1.5) else axes.position
        else:
            return key in ("fontweight", "ticklength", "tickdir", "layer", "gridlinestyle", "gridalpha", "units",
                           "outerposition", "ticklabelinterpreter", "activepositionproperty", "looseinset",
                           "gridcolor", "fontunits", "minorgridlinestyle", "titlefontsizemultiplier")
        return True

    # axis rulers -------------------------------------------------------

    def _get_ruler(self, key):
        axes = Handle(self.store, "axes", self.figure, self.axes)
        names = {"limits": "lim", "tickvalues": "tick", "ticklabels": "ticklabel", "scale": "scale", "label": "label",
                 "color": "color", "direction": "dir"}
        return axes.get(self.name + names[key]) if key in names else axes.get(key) if key == "fontsize" else None

    def _set_ruler(self, key, value):
        axes = Handle(self.store, "axes", self.figure, self.axes)
        names = {"limits": "lim", "tickvalues": "tick", "ticklabels": "ticklabel", "scale": "scale", "color": "color",
                 "direction": "dir", "ticklabelrotation": "ticklabelrotation"}
        if key in names:
            return axes._set_axes(self.name + names[key], value)
        if key == "fontsize":
            return axes._set_axes(key, value)
        if key in ("ticklabelformat", "exponent"):
            if key == "ticklabelformat":
                self.axes.tickformat["xyz".index(self.name)] = str(value)
            return key == "ticklabelformat"
        return False

    # labels ------------------------------------------------------------

    def _get_text(self, key):
        if self.name == "heading":
            return self.figure.heading if key == "string" else None
        style = self.axes.label_style.get(self.name, {})
        if key == "string":
            return self.axes.colorbar_label if self.name == "colorbar" else getattr(self.axes, self.name)
        if key == "color":
            return _rgb(style.get("color", "black"))
        return {"fontsize": float(style.get("fontsize", 11)), "fontweight": style.get("fontweight", "normal"),
                "interpreter": style.get("interpreter", "tex"), "rotation": float(style.get("rotation", 0)),
                "visible": "on"}.get(key)

    def _set_text(self, key, value):
        from .plot_text_m41 import joined

        if self.name == "heading":
            if key == "string":
                self.figure.heading = joined(value)
            return key == "string"
        if key == "string":
            attribute = "colorbar_label" if self.name == "colorbar" else self.name
            setattr(self.axes, attribute, joined(value))
            return True
        options = label_style({key: value})
        self.axes.label_style.setdefault(self.name, {}).update(options)
        return bool(options)

    # color scale and legend ---------------------------------------------

    def _get_colorbar(self, key):
        if key in ("label", "title"):
            return Handle(self.store, "text", self.figure, self.axes, None, "colorbar")
        if key == "limits":
            return Handle(self.store, "axes", self.figure, self.axes).get("CLim")
        if key in ("ticks", "ticklabels"):
            return self.axes.colorbar_options.get(key)
        return {"location": self.axes.colorbar_options.get("location", "eastoutside")}.get(key)

    def _set_colorbar(self, key, value):
        if key == "limits":
            return Handle(self.store, "axes", self.figure, self.axes)._set_axes("clim", value)
        if key == "ticks":
            self.axes.colorbar_options["ticks"] = [float(v) for v in vector(value, "Ticks")]
        elif key == "ticklabels":
            items = value if isinstance(value, (tuple, list)) else [value]
            self.axes.colorbar_options["ticklabels"] = [str(v) for v in items]
        elif key == "location":
            with self.store._focused(self):
                self.store.colorbar(value)
        else:
            return key in ("fontsize", "position", "visible", "ticklabelinterpreter", "box", "units")
        return True

    def _get_legend(self, key):
        if key == "string":
            from .container_types_m26 import CellArray
            from .text_chars_m26 import char

            names = self.axes.legend or ()
            return CellArray((1, len(names)), [char(n) for n in names])
        return {"location": self.axes.legend_options.get("location", "northeast"), "visible": "on"}.get(key)

    def _set_legend(self, key, value):
        names = {"location": "Location", "fontsize": "FontSize", "interpreter": "Interpreter",
                 "orientation": "Orientation", "numcolumns": "NumColumns", "box": "Box"}
        if key == "string":
            self.axes.legend = tuple(value) if isinstance(value, (tuple, list)) else (str(value),)
        elif key == "visible":
            self.axes.legend_options["visible"] = value != "off"
        elif key in names:
            self.store._legend_options(self.axes, {names[key]: value})
        else:
            return key in ("position", "units", "autoupdate", "title")
        return True

    # chart elements ----------------------------------------------------

    def _get_item(self, key):
        item = self.item
        artist = isinstance(item, Artist)
        options = item.options if artist else item.style
        args = item.args if artist else (item.x, item.y)
        method = item.method if artist else "plot"
        if key == "visible":
            return "on" if item.visible else "off"
        if key in ("xdata", "ydata", "zdata"):
            dim = "xyz".index(key[0])
            if method == "bar" or method == "barh" or dim < len(args):
                value = np.asarray(args[dim])
                return value.reshape(1, -1) if value.ndim < 2 else value.copy()
            return np.zeros((0, 0))
        if key in ("udata", "vdata") and method == "quiver":
            return np.asarray(args[len(args) // 2 + "uv".index(key[0])]).reshape(1, -1)
        if key == "cdata" and method in ("imshow", "pcolormesh"):
            return np.asarray(args[-1]).copy()
        if method in ("bar", "barh"):
            values = np.asarray(args[1], dtype=float)
            if key in ("xendpoints", "yendpoints"):
                base = np.asarray(options.get("bottom", options.get("left", 0.0)))
                return _rows(args[0] if (key[0] == "x") == (method == "bar") else values + base)
            if key == "cdata":
                paint = options.get("color", options.get("facecolor", LINE_COLORS[0]))
                from matplotlib.colors import to_rgba_array

                return np.broadcast_to(to_rgba_array(paint)[:, :3], (values.size, 3)).copy()
            if key == "barwidth":
                return 0.8
        if key in ("values", "binedges", "bincounts", "numbins", "binwidth") and method == "stairs":
            counts, edges = args
            return {"values": _rows(counts), "bincounts": _rows(counts), "binedges": _rows(edges),
                    "numbins": float(len(counts)), "binwidth": float(edges[1] - edges[0])}[key]
        if key == "string" and method == "text":
            return args[-1]
        if key in ("levellist", "levels") and method in ("contour", "contourf"):
            return _rows(np.atleast_1d(options.get("levels", [])))
        if key == "displayname":
            return options.get("label") or ""
        if key in ("color", "facecolor", "edgecolor"):
            found = options.get(key)
            if found is None and key != "edgecolor":
                lines = [i for i in self.axes.items if not isinstance(i, Artist) or i.method == method]
                order = self.axes.colors or LINE_COLORS
                index = next((k for k, i in enumerate(lines) if i is item), 0)
                found = order[index % len(order)]
            return "none" if found is None or isinstance(found, str) and found == "none" else _rgb(found)
        if key in ("linewidth", "markersize", "facealpha"):
            return float(options.get("alpha" if key == "facealpha" else key,
                                     {"linewidth": 1.5, "markersize": 6, "facealpha": 1}[key]))
        if key in ("linestyle", "marker"):
            return options.get(key) or ("-" if key == "linestyle" else "none")
        return None

    def _set_item(self, key, value):
        item = self.item
        if key == "visible":
            item.visible = value != "off" if isinstance(value, str) else bool(value)
            return True
        if key in ("xdata", "ydata", "zdata", "udata", "vdata"):
            replace_data(item, {key: value})
            return True
        if isinstance(item, Artist) and item.method == "text":
            return self._set_text_item(item, key, value)
        if key in ("shading", "facelighting"):
            return True
        if key == "facecolor" and isinstance(value, str) and value == "flat" and isinstance(item, Artist) \
                and item.method in ("bar", "barh"):
            return True
        if isinstance(item, Artist) and item.method == "stairs" and key in ("numbins", "binwidth", "binedges"):
            return False
        if key == "levellist" and isinstance(item, Artist) and item.method in ("contour", "contourf"):
            item.options["levels"] = vector(value, "Contour levels")
            return True
        if key in ("barwidth",) and isinstance(item, Artist) and item.method in ("bar", "barh"):
            return True
        if key in PROPERTIES:
            style_item(item, PROPERTIES[key], value)
            return True
        return False

    @staticmethod
    def _set_text_item(item, key, value):
        if key == "string":
            from .plot_text_m41 import joined

            item.args = (*item.args[:-1], joined(value))
            return True
        if key == "position":
            points = vector(value, "Position")
            count = len(item.args) - 1
            item.args = (*(float(v) for v in points[:count]), item.args[-1])
            return True
        options = label_style({key: value})
        interpreter = options.pop("interpreter", None)
        if interpreter is not None:
            item.options["_interpreter"] = interpreter
        item.options.update(options)
        return bool(options) or interpreter is not None

    # annotations -------------------------------------------------------

    def _get_annotation(self, key):
        note = self.item
        if key in ("color", "edgecolor"):
            return _rgb(note["color" if key == "color" else "edge"])
        if key == "position":
            return _rows(note["place"])
        return {"string": note["text"], "fontsize": float(note["fontsize"] or 10), "linewidth": float(note["width"]),
                "linestyle": note["style"], "visible": "on"}.get(key)

    def _set_annotation(self, key, value):
        from .plot_text_m41 import joined

        note = self.item
        if key == "string":
            note["text"] = joined(value)
        elif key == "position":
            note["place"] = tuple(float(v) for v in vector(value, "Position"))
        elif key in ("color", "edgecolor"):
            note["color" if key == "color" else "edge"] = color(value if isinstance(value, str) else np.ravel(value))
        elif key in ("backgroundcolor", "facecolor"):
            note["fill"] = None if isinstance(value, str) and value == "none" else color(
                value if isinstance(value, str) else np.ravel(value))
        elif key in ("fontsize", "linewidth"):
            note["fontsize" if key == "fontsize" else "width"] = scalar(value, key)
        elif key == "linestyle":
            note["style"] = value
        else:
            return key in ("fittobox", "fitboxtotext", "units", "headstyle", "headlength", "headwidth", "fontname")
        return True


def replace_data(item, changes):
    """New coordinates of a chart element; only the final call checks matching sizes."""
    from .plots import _series

    if not isinstance(item, Artist):
        pending = vars(item).setdefault("pending", {"xdata": item.x, "ydata": item.y})
        for key, value in changes.items():
            if key in ("xdata", "ydata"):
                pending[key] = vector(value, "Line data")
        x, y = pending["xdata"], pending["ydata"]
        if x.size != y.size and "ydata" in changes and "xdata" not in changes and item.x.size == item.y.size \
                and np.array_equal(item.x, np.arange(1, item.x.size + 1)):
            x = pending["xdata"] = np.arange(1, y.size + 1, dtype=float)
        if x.size == y.size:
            fresh = _series(x, y, item.style)
            for name in ("x", "y", "finite", "bounds", "direction"):
                setattr(item, name, getattr(fresh, name))
            vars(item).pop("pending", None)
        return
    args = list(vars(item).setdefault("pending", list(item.args)))
    for key, value in changes.items():
        data = np.asarray(value, dtype=float)
        if key in ("udata", "vdata"):
            if item.method == "quiver":
                args[len(args) // 2 + "uv".index(key[0])] = data.ravel()
            continue
        dim = "xyz".index(key[0])
        if dim >= len(args):
            continue
        old = np.asarray(args[dim])
        if item.method in ("plot_surface", "plot_wireframe", "contour", "contourf", "pcolormesh") and data.ndim < 2:
            size = np.asarray(args[-1]).shape
            data = np.broadcast_to(data if dim == 0 else data.reshape(-1, 1), size)
        args[dim] = data if old.ndim > 1 else data.ravel()
    sizes = {np.shape(a) for a in args if isinstance(a, np.ndarray)}
    if len(sizes) <= 1 or item.method in ("fill_between", "stairs"):
        item.args = tuple(args)
        vars(item).pop("pending", None)
    else:
        vars(item)["pending"] = args


_LABEL_PROPERTIES = frozenset(("fontsize", "fontweight", "color", "interpreter", "rotation", "fontname", "fontangle",
                               "horizontalalignment", "verticalalignment", "backgroundcolor", "edgecolor"))


def label_style(properties):
    """Matplotlib text options of label properties; layout details without an equivalent are skipped."""
    options = {}
    for name, value in properties.items():
        key = str(name).casefold()
        if key == "fontsize":
            options["fontsize"] = scalar(value, name, minimum=0, strict=True)
        elif key == "fontweight":
            options["fontweight"] = "bold" if str(value).casefold() in ("bold", "demi") else "normal"
        elif key == "fontangle":
            options["fontstyle"] = "italic" if str(value).casefold() in ("italic", "oblique") else "normal"
        elif key == "color":
            options["color"] = color(value if isinstance(value, str) else np.ravel(value))
        elif key == "interpreter":
            if str(value).casefold() not in ("tex", "latex", "none"):
                raise ValueError("Interpreter must be 'tex', 'latex' or 'none'")
            options["interpreter"] = str(value).casefold()
        elif key == "rotation":
            options["rotation"] = scalar(value, name)
        elif key == "horizontalalignment" and value in ("left", "center", "right"):
            options["ha"] = value
        elif key == "verticalalignment":
            options["va"] = {"middle": "center", "cap": "top"}.get(value, value)
        elif key == "backgroundcolor" and value != "none":
            options["backgroundcolor"] = color(value if isinstance(value, str) else np.ravel(value))
        elif key not in _LABEL_PROPERTIES and key not in ("units", "position", "visible", "fontunits", "margin",
                                                           "linewidth", "tag", "userdata", "clipping", "linestyle"):
            raise ValueError(f"Unsupported text property: {name}")
    return options


class HandleGroup:
    """A list of graphics handles, as returned by commands that draw several objects."""

    _mscript_handle = True
    __array_ufunc__ = None

    def __init__(self, items=()):
        self.__dict__["items"] = []
        for item in items:
            self.items.extend(item.items if isinstance(item, HandleGroup) else [item])

    def __len__(self):
        return len(self.items)

    def __iter__(self):
        return iter(self.items)

    def __getitem__(self, position):
        found = self.items[position]
        return HandleGroup(found) if isinstance(position, slice) else found

    def __repr__(self):
        return f"<{len(self.items)} graphics handles>"

    def __getattr__(self, name):
        if name.startswith("_") or name == "shape" or not self.items:
            raise AttributeError(name)
        return self.items[0].get(name)

    def __setattr__(self, name, value):
        self.assign(name, value)

    def get(self, name):
        from .container_types_m26 import CellArray

        values = [h.get(name) for h in self.items if h is not None]
        return values[0] if len(values) == 1 else CellArray((len(values), 1), values)

    def assign(self, name, value):
        return all([h.assign(name, value) for h in self.items if h is not None])

    def valid(self):
        return all(h is not None and h.valid() for h in self.items)

    def remove(self):
        for handle in self.items:
            if handle is not None:
                handle.remove()

    def put(self, position, handle):
        position = int(position)
        while len(self.items) <= position:
            self.items.append(None)
        self.items[position] = handle
