"""Statistics that skip NaN, classic quadrature names, parabolic equations, Voronoi cells and isosurfaces."""

import numpy as np

from .container_types_m26 import CellArray, _make_struct
from .numeric_quad_m27 import integral, integral2, integral3
from .statistical_learning import _outputs


def call_outputs(function, count, *arguments):
    """Call a callback for several outputs; callbacks that take ``nargout`` receive the count."""
    code = getattr(function, "__code__", None)
    if code is not None and "nargout" in code.co_varnames[:code.co_argcount + code.co_kwonlyargcount]:
        return function(*arguments, nargout=count)
    return function(*arguments)


# ---------------------------------------------------------------- statistics without NaN

def _data(x, dim):
    values = np.asarray(x)
    if values.dtype.kind not in "biufc":
        raise TypeError("Supply numeric data")
    values = values.astype(complex if values.dtype.kind == "c" else float)
    if values.ndim == 0:
        values = values.reshape(1, 1)
    if dim is None or np.size(dim) == 0:
        axis = next((k for k, n in enumerate(values.shape) if n != 1), 0)
    else:
        axis = int(np.asarray(dim).reshape(-1)[0]) - 1
        if axis < 0:
            raise ValueError("The dimension must be a positive integer")
    while axis >= values.ndim:
        values = values[..., None]
    return values, axis


def _shaped(result, x):
    result = np.asarray(result)
    if result.size == 1:
        return result.reshape(-1)[0]
    return result


def _reduced(function, x, dim, keep=True):
    values, axis = _data(x, dim)
    with np.errstate(all="ignore"):
        return _shaped(function(values, axis), x)


def nansum(x, dim=None):
    """Sum the values that are not NaN along a dimension; only NaN gives zero.

    Example: nansum([1, NaN(), 3])
    """
    return _reduced(lambda v, axis: np.nansum(v, axis=axis, keepdims=True), x, dim)


def _count(values, axis):
    return np.sum(~np.isnan(values), axis=axis, keepdims=True)


def _average(values, axis):
    return np.nansum(values, axis=axis, keepdims=True) / _count(values, axis)


def nanmean(x, dim=None):
    """Average the values that are not NaN along a dimension.

    Example: nanmean([[1, 2], [NaN(), 4]])
    """
    return _reduced(_average, x, dim)


def _variance(values, axis, normalization):
    count = _count(values, axis)
    squares = np.nansum(np.abs(values - _average(values, axis)) ** 2, axis=axis, keepdims=True)
    divisor = count if normalization else np.where(count > 1, count - 1, 1)
    return np.where(count > 0, squares / np.where(divisor > 0, divisor, 1), np.nan)


def _normalization(flag):
    flag = 0 if flag is None or np.size(flag) == 0 else np.asarray(flag).reshape(-1)[0]
    if flag not in (0, 1):
        raise ValueError("Normalize with 0 (n - 1 values) or 1 (n values)")
    return bool(flag)


def nanvar(x, w=0, dim=None):
    """Variance of the values that are not NaN; w=1 divides by the count instead of the count minus one.

    Example: nanvar([1, 2, NaN(), 6])
    """
    weight = _normalization(w)
    return _reduced(lambda v, axis: _variance(v, axis, weight), x, dim)


def nanstd(x, flag=0, dim=None):
    """Standard deviation of the values that are not NaN; flag=1 divides by the count.

    Example: nanstd([1, 2, NaN(), 6])
    """
    return np.sqrt(nanvar(x, flag, dim))


def nanmedian(x, dim=None):
    """Median of the values that are not NaN along a dimension.

    Example: nanmedian([5, NaN(), 1, 2])
    """
    def median(values, axis):
        import warnings

        with warnings.catch_warnings():
            warnings.simplefilter("ignore", RuntimeWarning)
            return np.nanmedian(values, axis=axis, keepdims=True)

    return _reduced(median, x, dim)


def _extreme(x, y, dim, nargout, largest):
    if y is not None and np.size(y):
        pick = np.fmax if largest else np.fmin
        return _outputs(nargout, pick(x, y))
    values, axis = _data(x, dim)
    filled = np.where(np.isnan(values), -np.inf if largest else np.inf, values)
    index = (np.argmax if largest else np.argmin)(filled, axis=axis)
    index = np.expand_dims(index, axis)
    found = np.take_along_axis(values, index, axis=axis)
    empty = _count(values, axis) == 0
    found = np.where(empty, np.nan, found)
    return _outputs(nargout, _shaped(found, x), _shaped(index + 1.0, x))


def nanmax(x, y=None, dim=None, *, nargout=1):
    """Largest value that is not NaN, and its one-based position as second output.

    With two arrays the elements are compared pairwise.

    Example: m, k = nanmax([3, NaN(), 7], nargout=2)
    """
    return _extreme(x, y, dim, nargout, True)


def nanmin(x, y=None, dim=None, *, nargout=1):
    """Smallest value that is not NaN, and its one-based position as second output.

    With two arrays the elements are compared pairwise.

    Example: m, k = nanmin([3, NaN(), 7], nargout=2)
    """
    return _extreme(x, y, dim, nargout, False)


# ---------------------------------------------------------------- quadrature

def _tolerance(tol, default=1e-6):
    return default if tol is None or np.size(tol) == 0 else float(np.asarray(tol).reshape(-1)[0])


def quadl(fun, a, b, tol=None, trace=None, *args):
    """Integrate a function over [a, b] to an absolute tolerance; args are passed to the function.

    Example: quadl(lambda x: x**2, 0, 3)
    """
    function = (lambda x: fun(x, *args)) if args else fun
    return integral(function, a, b, AbsTol=_tolerance(tol), RelTol=1e-10)


def quadv(fun, a, b, tol=None, trace=None, *args):
    """Integrate an array-valued function of a scalar over [a, b].

    Example: quadv(lambda x: array([[x, x**2]]), 0, 1)
    """
    from scipy.integrate import quad_vec

    value, _ = quad_vec(lambda x: np.asarray(fun(x, *args), dtype=float), float(a), float(b),
                        epsabs=_tolerance(tol), epsrel=1e-10)
    return np.asarray(value)[()]


def dblquad(fun, xmin, xmax, ymin, ymax, tol=None):
    """Integrate fun(x, y) over a rectangle.

    Example: dblquad(lambda x, y: x * y, 0, 1, 0, 2)
    """
    return integral2(fun, xmin, xmax, ymin, ymax, AbsTol=_tolerance(tol))


def triplequad(fun, xmin, xmax, ymin, ymax, zmin, zmax, tol=None):
    """Integrate fun(x, y, z) over a box.

    Example: triplequad(lambda x, y, z: x + y + z, 0, 1, 0, 1, 0, 1)
    """
    return integral3(fun, xmin, xmax, ymin, ymax, zmin, zmax, AbsTol=_tolerance(tol))


def optimget(options, name, default=None):
    """Read one option of an options structure; empty and missing options give the default.

    Names are case-insensitive and may be shortened when they stay unique.

    Example: optimget(optimset('TolX', 1e-8), 'TolX')
    """
    if hasattr(options, "_records"):
        options = options._records.ravel(order="F")[0]
    if not isinstance(options, dict):
        raise TypeError("Options must be a structure made by optimset or optimoptions")
    key = str(name).casefold()
    exact = [k for k in options if k.casefold() == key]
    found = exact or [k for k in options if k.casefold().startswith(key)]
    if len(found) > 1:
        raise ValueError(f"The option name {name!r} is ambiguous: {', '.join(found)}")
    value = options[found[0]] if found else None
    if value is None or isinstance(value, np.ndarray) and value.size == 0:
        return np.zeros((0, 0)) if default is None else default
    return value


# ---------------------------------------------------------------- partial differential equation

def pdepe(m, pdefun, icfun, bcfun, xmesh, tspan, options=None):
    """Solve a system of parabolic equations in one space variable and time.

    pdefun(x, t, u, dudx) returns c, f and s of c*u_t = x^-m * d/dx(x^m * f) + s, icfun(x) the starting
    values and bcfun(xl, ul, xr, ur, t) the values pl, ql, pr, qr of p + q*f = 0 at both ends. m is 0 for
    a slab, 1 for a cylinder and 2 for a sphere. The result has one row per time and one column per
    position, with a page per equation. RelTol and AbsTol come from odeset.

    Example: u = pdepe(0, lambda x, t, u, ux: (1, ux, 0), lambda x: sin(pi()*x), lambda xl, ul, xr, ur, t: (ul, 0, ur, 0), linspace(0, 1, 15), [0, 0.05, 0.1])
    """
    from scipy.integrate import solve_ivp
    from scipy.sparse import diags

    m = int(np.asarray(m).reshape(-1)[0])
    x, t = (np.asarray(v, dtype=float).ravel() for v in (xmesh, tspan))
    if m not in (0, 1, 2):
        raise ValueError("The symmetry m must be 0, 1 or 2")
    if x.size < 3 or np.any(np.diff(x) <= 0) or m and x[0] < 0:
        raise ValueError("xmesh needs at least three increasing positions, not negative for m > 0")
    if t.size < 3 or np.any(np.diff(t) <= 0):
        raise ValueError("tspan needs at least three increasing times")
    settings = options or {}
    start = np.column_stack([np.ravel(np.asarray(icfun(v), dtype=float)) for v in x])
    count, nodes = start.shape

    def present(u):
        return float(u[0]) if count == 1 else u.reshape(-1, 1)

    def coefficients(position, time, u, slope):
        values = call_outputs(pdefun, 3, float(position), float(time), present(u), present(slope))
        return [np.resize(np.ravel(np.asarray(v, dtype=float)), count) for v in values]

    def boundary(time, left, right):
        values = call_outputs(bcfun, 4, float(x[0]), present(left), float(x[-1]), present(right), float(time))
        return [np.resize(np.ravel(np.asarray(v, dtype=float)), count) for v in values]

    middle = (x[:-1] + x[1:]) / 2
    weight = middle ** m
    powers = np.concatenate(([x[0]], middle, [x[-1]])) ** (m + 1) / (m + 1)
    volume = np.diff(powers)
    center_left = m > 0 and x[0] == 0
    _, left_q, _, right_q = boundary(t[0], start[:, 0], start[:, -1])
    fixed_left = (left_q == 0) & (not center_left)
    fixed_right = right_q == 0

    def settle(time, u):
        """Solve the boundary conditions that fix a value."""
        for end, fixed, place in ((0, fixed_left, 0), (-1, fixed_right, 2)):
            if not fixed.any():
                continue
            for _ in range(8):
                def residual(value):
                    ends = [u[:, 0].copy(), u[:, -1].copy()]
                    ends[end] = value
                    return boundary(time, *ends)[place][fixed]

                value = u[:, end].copy()
                base = residual(value)
                if np.max(np.abs(base)) < 1e-12:
                    break
                slots = np.flatnonzero(fixed)
                matrix = np.empty((slots.size, slots.size))
                for k, slot in enumerate(slots):
                    step = 1e-7 * max(1, abs(value[slot]))
                    moved = value.copy()
                    moved[slot] += step
                    matrix[:, k] = (residual(moved) - base) / step
                value[slots] -= np.linalg.solve(matrix, base)
                u[:, end] = value
        return u

    def derivative(time, flat):
        u = settle(time, flat.reshape((count, nodes), order="F").copy())
        slopes = np.diff(u, axis=1) / np.diff(x)
        flux = np.column_stack([coefficients(middle[k], time, (u[:, k] + u[:, k + 1]) / 2, slopes[:, k])[1]
                                for k in range(nodes - 1)])
        pl, ql, pr, qr = boundary(time, u[:, 0], u[:, -1])
        first = np.where(ql != 0, -pl / np.where(ql != 0, ql, 1), 0) * (x[0] ** m if not center_left else 0)
        last = np.where(qr != 0, -pr / np.where(qr != 0, qr, 1), 0) * x[-1] ** m
        flows = np.column_stack((first, flux * weight, last))
        inner = np.column_stack((slopes[:, 0], (slopes[:, :-1] + slopes[:, 1:]) / 2, slopes[:, -1]))
        rate = np.empty((count, nodes))
        for k in range(nodes):
            c, _, s = coefficients(x[k], time, u[:, k], inner[:, k])
            if np.any(c <= 0):
                raise ValueError("The coefficient c must be positive")
            rate[:, k] = ((flows[:, k + 1] - flows[:, k]) / volume[k] + s) / c
        rate[fixed_left, 0] = 0
        rate[fixed_right, -1] = 0
        return rate.ravel(order="F")

    size = count * nodes
    reach = min(2 * count, size)
    pattern = diags([np.ones(size - abs(k)) for k in range(1 - reach, reach)], range(1 - reach, reach))
    solution = solve_ivp(derivative, (t[0], t[-1]), settle(t[0], start.copy()).ravel(order="F"), method="BDF", t_eval=t,
                         jac_sparsity=pattern, rtol=float(settings.get("RelTol") or 1e-5),
                         atol=float(np.ravel(settings.get("AbsTol") or 1e-7)[0]))
    if not solution.success:
        raise RuntimeError(f"pdepe stopped early: {solution.message}")
    result = np.empty((t.size, nodes, count))
    for k, time in enumerate(t):
        result[k] = settle(time, solution.y[:, k].reshape((count, nodes), order="F").copy()).T
    return result[:, :, 0] if count == 1 else result


# ---------------------------------------------------------------- geometry

def voronoin(X, options=None):
    """Voronoi vertices and the one-based vertex indices of each point's cell in two or more dimensions.

    The first vertex is the point at infinity, which belongs to unbounded cells.

    Example: V, C = voronoin([[0, 0], [2, 0], [0, 2], [2, 2], [1, 1]])
    """
    from scipy.spatial import Voronoi

    points = np.asarray(X, dtype=float)
    if points.ndim != 2 or points.shape[1] < 2:
        raise ValueError("Supply one point per row with two or more coordinates")
    diagram = Voronoi(points)
    vertices = np.vstack((np.full((1, points.shape[1]), np.inf), diagram.vertices))
    cells = [np.array([[float(v + 2) if v >= 0 else 1.0 for v in diagram.regions[region]]])
             for region in diagram.point_region]
    return vertices, CellArray((len(cells), 1), cells)


def tsearch(x, y, T, xi, yi):
    """One-based number of the triangle that contains each query point, NaN outside of all triangles.

    Example: tsearch([0, 1, 0, 1], [0, 0, 1, 1], [[1, 2, 3], [2, 4, 3]], 0.9, 0.8)
    """
    px, py = (np.asarray(v, dtype=float).ravel() for v in (x, y))
    triangles = np.asarray(T, dtype=float).astype(int) - 1
    qx, qy = np.broadcast_arrays(np.asarray(xi, dtype=float), np.asarray(yi, dtype=float))
    if triangles.ndim != 2 or triangles.shape[1] != 3 or triangles.size and (
            triangles.min() < 0 or triangles.max() >= px.size):
        raise ValueError("T must hold three valid point numbers per row")
    result = np.full(qx.size, np.nan)
    a, b, c = (np.stack((px[triangles[:, k]], py[triangles[:, k]]), axis=1) for k in range(3))
    u, v = b - a, c - a
    area = u[:, 0] * v[:, 1] - u[:, 1] * v[:, 0]
    with np.errstate(divide="ignore", invalid="ignore"):
        for k, (px_, py_) in enumerate(zip(qx.ravel(), qy.ravel())):
            w = np.array([px_, py_]) - a
            s = (w[:, 0] * v[:, 1] - w[:, 1] * v[:, 0]) / area
            t = (u[:, 0] * w[:, 1] - u[:, 1] * w[:, 0]) / area
            inside = np.flatnonzero((s >= -1e-12) & (t >= -1e-12) & (s + t <= 1 + 1e-12))
            if inside.size:
                result[k] = inside[0] + 1
    return result.reshape(qx.shape)[()]


def isosurface(*arguments, nargout=1):
    """Triangles of the surface on which volume data has one value, as a structure with vertices and faces.

    Use isosurface(X, Y, Z, V, value) with coordinates from meshgrid or isosurface(V, value). Without a
    value the middle of the data range is used. patch draws the structure. Two outputs return faces and
    vertices separately.

    Example: a = linspace(-1, 1, 9); x, y, z = meshgrid(a, a, a); s = isosurface(x, y, z, x**2 + y**2 + z**2, 0.5)
    """
    values = [np.asarray(a, dtype=float) for a in arguments if not isinstance(a, str)]
    if len(values) not in (1, 2, 4, 5):
        raise ValueError("Use isosurface(X, Y, Z, V, value) or isosurface(V, value)")
    volume = values[3] if len(values) >= 4 else values[0]
    if volume.ndim != 3 or min(volume.shape) < 2:
        raise ValueError("V must be a three-dimensional array")
    level = values[-1] if len(values) in (2, 5) else np.nan
    if np.size(level) != 1:
        raise ValueError("The surface value must be a scalar")
    level = float(np.ravel(level)[0])
    finite = volume[np.isfinite(volume)]
    if np.isnan(level):
        level = (finite.min() + finite.max()) / 2 if finite.size else 0.0
    rows, columns, pages = volume.shape
    if len(values) >= 4:
        grids = []
        for grid, size, axis in zip(values[:3], (columns, rows, pages), (1, 0, 2)):
            if grid.size == size and grid.shape != volume.shape:
                shape = [1, 1, 1]
                shape[axis] = size
                grid = np.broadcast_to(grid.reshape(shape), volume.shape)
            if grid.shape != volume.shape:
                raise ValueError("The coordinates must match the size of V")
            grids.append(grid)
    else:
        y, x, z = np.meshgrid(np.arange(1., rows + 1), np.arange(1., columns + 1), np.arange(1., pages + 1), indexing="ij")
        grids = [x, y, z]
    points = np.stack([g.ravel() for g in grids], axis=1)
    data = volume.ravel()
    number = np.arange(data.size).reshape(volume.shape)
    corner = [number[i:rows - 1 + i, j:columns - 1 + j, k:pages - 1 + k].ravel()
              for i in (0, 1) for j in (0, 1) for k in (0, 1)]
    pieces = np.concatenate([np.stack([corner[c] for c in piece], axis=1) for piece in (
        (0, 1, 3, 7), (0, 1, 5, 7), (0, 2, 3, 7), (0, 2, 6, 7), (0, 4, 5, 7), (0, 4, 6, 7))])
    levels = data[pieces]
    pieces = pieces[np.isfinite(levels).all(axis=1)]
    inside = data[pieces] > level
    order = np.argsort(~inside, axis=1, kind="stable")
    pieces = np.take_along_axis(pieces, order, axis=1)
    count = inside.sum(axis=1)
    edges = []  # triangles as three pairs of grid points
    one, two, three = (pieces[count == k] for k in (1, 2, 3))
    edges.append(np.stack([one[:, [0, k]] for k in (1, 2, 3)], axis=1))
    edges.append(np.stack([three[:, [k, 3]] for k in (0, 1, 2)], axis=1))
    edges.append(np.stack([two[:, [0, 2]], two[:, [0, 3]], two[:, [1, 2]]], axis=1))
    edges.append(np.stack([two[:, [0, 3]], two[:, [1, 2]], two[:, [1, 3]]], axis=1))
    origins = np.concatenate((one, three, two, two))
    amounts = np.concatenate([np.full(len(one), 1), np.full(len(three), 3), np.full(2 * len(two), 2)])
    triangles = np.concatenate(edges)
    if not len(triangles):
        vertices, faces = np.zeros((0, 3)), np.zeros((0, 3))
    else:
        flat = np.sort(triangles.reshape(-1, 2), axis=1)
        unique, index = np.unique(flat, axis=0, return_inverse=True)
        low, high = data[unique[:, 0]], data[unique[:, 1]]
        share = ((level - low) / (high - low))[:, None]
        vertices = points[unique[:, 0]] * (1 - share) + points[unique[:, 1]] * share
        faces = index.reshape(-1, 3)
        a, b, c = (vertices[faces[:, k]] for k in range(3))
        normal = np.cross(b - a, c - a)
        mask = np.arange(4) < amounts[:, None]
        corners = points[origins]
        outward = (corners * ~mask[:, :, None]).sum(axis=1) / (4 - amounts)[:, None] \
            - (corners * mask[:, :, None]).sum(axis=1) / amounts[:, None]
        wrong = np.einsum("ij,ij->i", normal, outward) < 0
        faces[wrong] = faces[wrong][:, ::-1]
        kept = (faces[:, 0] != faces[:, 1]) & (faces[:, 1] != faces[:, 2]) & (faces[:, 0] != faces[:, 2])
        faces = faces[kept] + 1.0
    if nargout == 2:
        return faces, vertices
    return _make_struct((1, 1), ("vertices", "faces"), [(vertices, faces)])


def hanning(n, sampling="symmetric"):
    """A column of Hann window weights without the zeros at both ends; 'periodic' omits the last sample.

    Example: hanning(5)
    """
    count = int(np.asarray(n).reshape(-1)[0])
    if count < 0:
        raise ValueError("The window length must not be negative")
    if sampling not in ("symmetric", "periodic"):
        raise ValueError("Sampling must be 'symmetric' or 'periodic'")
    if sampling == "periodic":
        return (0.5 * (1 - np.cos(2 * np.pi * np.arange(count) / max(count, 1)))).reshape(-1, 1)
    return (0.5 * (1 - np.cos(2 * np.pi * np.arange(1, count + 1) / (count + 1)))).reshape(-1, 1)


def numeric_m41_functions():
    return (pdepe, optimget, quadl, quadv, dblquad, triplequad)


def statistics_m41_functions():
    return (nansum, nanmean, nanmedian, nanstd, nanvar, nanmax, nanmin)


def geometry_m41_functions():
    return (voronoin, tsearch, isosurface)
