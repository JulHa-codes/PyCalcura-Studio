"""Matplotlib backend shared by rich desktop previews and file exports."""

import base64
from io import BytesIO
from math import isfinite

from . import plot_decorate_m41 as decorate
from .plot_draw_m41 import Scene, annotate, draw
from .plot_types import scalar


def _limited(axes, name, limits, logarithmic):
    if limits is None:
        return
    if logarithmic and limits[0] <= 0:
        if limits[1] <= 0:
            raise ValueError("Logarithmic plot limits must be positive")
        limits = min(getattr(axes, f"get_{name}lim")()[0], limits[1] / 10), limits[1]
    axis = getattr(axes, f"{name}axis")
    getattr(axes, f"set_{name}lim")(*sorted(limits, reverse=axis.get_inverted()))


def _fill(axes, panel, scene, xlimits, ylimits):
    """Draw the chart elements of one axes and set its limits."""
    axes.set(xscale=panel.scales[0], yscale=panel.scales[1])
    drawn, mappable = [], None
    for item in panel.items:
        handle, source = draw(axes, item, scene)
        drawn.append((item, handle))
        mappable = source if source is not None else mappable
    if panel.spatial:
        azimuth, elevation = panel.view or (-37.5, 30.)
        axes.view_init(azim=azimuth, elev=elevation)
    if panel.tight:
        axes.margins(0)
    if not panel.polar:
        for dim, name in enumerate("xyz" if panel.spatial else "xy"):
            getattr(axes, f"{name}axis").set_inverted(dim in panel.reversed)
        _limited(axes, "x", xlimits if xlimits is not None else panel.limits.get(0), panel.scales[0] == "log")
    elif 0 in panel.limits:
        axes.set_xlim(*panel.limits[0])
    if panel.polar:
        if 1 in panel.limits:
            axes.set_ylim(*panel.limits[1])
    else:
        _limited(axes, "y", ylimits if ylimits is not None else panel.limits.get(1), panel.scales[1] == "log")
    if panel.spatial and 2 in panel.limits:
        _limited(axes, "z", panel.limits[2], False)
    return drawn, mappable


def _finish(figure, axes, panel, scene, drawn, mappable, right):
    """Add labels, ticks, grid, legend and color scale after all limits are known."""
    decorate.labels(axes, panel, scene)
    decorate.aspect(axes, panel)
    axes.grid(bool(panel.grid))
    if panel.minor_grid and not panel.spatial:
        axes.minorticks_on()
        axes.grid(True, which="minor", alpha=0.35)
    decorate.ticks(axes, panel)
    decorate.rulers(axes, panel, scene)
    if not panel.box and not panel.spatial and not panel.polar:
        axes.spines["top"].set_visible(False)
        axes.spines["right"].set_visible(False)
    if not panel.visible:
        axes.set_axis_off()
        axes.title.set_visible(True)
    if right is not None:
        twin, twin_scene, twin_drawn = right
        decorate.labels(twin, panel.twin, twin_scene, shared=False)
        decorate.ticks(twin, panel.twin, dims=(1,))
        decorate.rulers(twin, panel.twin, twin_scene, right=True)
        drawn = [*drawn, *twin_drawn]
    decorate.legend(axes, panel, drawn, scene)
    if panel.colorbar:
        decorate.color_scale(figure, axes, panel, mappable, scene)


def render(canvas, *, size=(8, 5), dpi=150, background="white", preview=False, xlimits=None, views=None):
    """Build a figure with the same configuration for GUI previews and exports."""
    from matplotlib.backends.backend_agg import FigureCanvasAgg
    from matplotlib.figure import Figure

    if canvas.background is not None and background == "white":
        background = canvas.background
    figure = Figure(figsize=size, dpi=dpi, facecolor=background, layout="constrained")
    FigureCanvasAgg(figure)
    panels, states = {}, {}
    for number, panel in sorted(canvas.panels.items()):
        projection = "3d" if panel.spatial else ("polar" if panel.polar else "rectilinear")
        axes = decorate.place(figure, canvas, number, panel, projection)
        scene = Scene(panel, canvas.defaults, preview)
        view = (views or {}).get(number, (None, None))
        xlim = view[0] if view[0] is not None else (xlimits if number == 1 else None)
        right = None
        if panel.twin is not None and not panel.spatial and not panel.polar:
            # Both sides share x, so the right side is filled before the limits of the left side are set.
            twin = axes.twinx()
            twin_scene = Scene(panel.twin, canvas.defaults, preview)
            twin.set_xscale(panel.scales[0])
            panel.twin.scales = (panel.scales[0], panel.twin.scales[1])
            right = twin, twin_scene, _fill(twin, panel.twin, twin_scene, None, None)[0]
        drawn, mappable = _fill(axes, panel, scene, xlim, view[1])
        axes._pycalcura_studio_handles = [handle for _, handle in drawn]
        panels[number] = axes
        states[number] = scene, drawn, mappable, right
    decorate.link(canvas, panels, views, xlimits)
    for number, axes in panels.items():
        scene, drawn, mappable, right = states[number]
        _finish(figure, axes, canvas.panels[number], scene, drawn, mappable, right)
    for text, writer in ((canvas.heading, figure.suptitle), (canvas.heading_x, figure.supxlabel),
                         (canvas.heading_y, figure.supylabel)):
        if text:
            from .plot_text_m41 import markup

            writer(markup(text, canvas.defaults.get("interpreter", "tex")))
    annotate(figure, canvas.annotations, canvas.defaults)
    return figure, panels


def raster_preview(canvas, number, width, height, xmin, xmax, views=None):
    """Rasterize one viewport and report the position and limits of every axes."""
    max_scale = min(1., 1440 / width, 1080 / height)
    width = max(160, round(width * max_scale))
    height = max(140, round(height * max_scale))
    panel = canvas.panels.get(1)
    zoomable = (canvas.layout == (1, 1) and panel is not None and not panel.spatial and not panel.polar
                and panel.visible)
    limits = None
    if xmin is not None or xmax is not None:
        if not zoomable:
            raise ValueError("Horizontal zoom requires a single visible 2-D axes")
        limits = scalar(xmin, "xmin"), scalar(xmax, "xmax")
        if limits[0] >= limits[1]:
            raise ValueError("Plot limits must be finite with xmin below xmax")
    for key, (xlim, ylim) in (views or {}).items():
        target = canvas.panels.get(key)
        if target is None or target.spatial or target.polar:
            raise ValueError(f"Panel {key} is not a 2-D axes")
        for scale, pair in zip(target.scales, (xlim, ylim)):
            if pair is not None and scale == "log" and pair[0] <= 0:
                raise ValueError("Logarithmic plot limits must be positive")
    dpi = max(80., width / 7.2)
    figure, panels = render(canvas, size=(width / dpi, height / dpi), dpi=dpi, preview=True,
                            xlimits=limits, views=views)
    target = BytesIO()
    figure.canvas.print_png(target)
    active = canvas.panels.get(canvas.panel)
    title = canvas.heading or (active.title if active is not None else "")
    result = {"figure": number, "title": title, "png": base64.b64encode(target.getvalue()).decode("ascii")}
    geometry = []
    for key, axes in panels.items():
        source = canvas.panels[key]
        if not source.visible:
            continue
        entry = {"panel": key, "rect": [float(v) for v in axes.get_position().bounds],
                 "spatial": source.spatial or source.polar}
        if not source.spatial and not source.polar:
            lo, hi = axes.get_xlim()
            bottom, top = axes.get_ylim()
            if not all(isfinite(v) for v in (lo, hi, bottom, top)):
                continue
            entry.update(xlim=[float(lo), float(hi)], ylim=[float(bottom), float(top)],
                         xlog=source.scales[0] == "log", ylog=source.scales[1] == "log")
        geometry.append(entry)
    result["axes"] = geometry
    if zoomable:
        axes = panels[1]
        lo, hi = axes.get_xlim()
        if isfinite(lo) and isfinite(hi) and lo < hi:
            result["zoom"] = {
                "xmin": float(lo), "xmax": float(hi), "log": panel.scales[0] == "log",
                "rect": list(axes.get_position().bounds),
            }
    return result
