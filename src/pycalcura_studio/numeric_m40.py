"""Bin counts with explicit edges, classic quadrature and stiff low-order ODE solvers."""

import numpy as np
from scipy import integrate

from . import numeric_odes_m27 as odes
from .numeric_quad_m27 import integral
from .statistical_learning import _outputs


def histc(x, binranges, dim=None, *, nargout=1):
    """Count values in bins bounded by increasing edges: edges(k) <= x < edges(k+1), with a last bin for x == edges(end).

    Works along the first non-singleton dimension (or dim). The second output
    gives each value's bin number, 0 for values outside all bins.

    Example: histc([1, 2, 2, 3, 5], [0, 2, 4, 6])
    """
    data = np.asarray(x, dtype=float)
    edges = np.asarray(binranges, dtype=float).ravel()
    if edges.size and np.any(np.diff(edges) < 0):
        raise ValueError("Bin edges must be monotonically nondecreasing")
    scalar_input = data.ndim == 0
    data = np.atleast_2d(data) if data.ndim < 2 else data
    if dim is None:
        axis = next((k for k, n in enumerate(data.shape) if n != 1), 0)
    else:
        axis = int(dim) - 1
    index = np.searchsorted(edges, data, side="right")
    if edges.size:
        index[(index == edges.size) & (data != edges[-1])] = 0
    index[np.isnan(data)] = 0
    moved = np.moveaxis(index, axis, 0)
    counts = np.zeros((edges.size, *moved.shape[1:]))
    for k in range(edges.size):
        counts[k] = np.sum(moved == k + 1, axis=0)
    counts = np.moveaxis(counts, 0, axis)
    bins = index.astype(float)
    if scalar_input:
        bins = bins.reshape(())
    return _outputs(nargout, counts, bins)


def quad(fun, a, b, tol=1e-6, trace=None, *args, nargout=1):
    """Integrate a function over [a, b] to an absolute error tolerance (default 1e-6).

    Extra arguments after trace are passed to the function. The second output
    is an estimate of the number of function evaluations.

    Example: quad(lambda x: 1 / (x**3 - 2*x - 5), 0, 2)
    """
    tolerance = 1e-6 if tol is None or np.size(tol) == 0 else float(np.asarray(tol).ravel()[0])
    calls = [0]

    def counted(x):
        calls[0] += 1
        return fun(x, *args) if args else fun(x)

    value = integral(counted if callable(fun) else fun, a, b, AbsTol=tolerance, RelTol=1e-12)
    return _outputs(nargout, value, float(calls[0]))


def _stiff(name, method, fun, tspan, y0, options, nargout):
    settings = odes.odeset({} if options is None else options)
    times = odes._times(tspan)
    initial = odes._state(y0, "initial state", complex_ok=False)
    if nargout not in (1, 2):
        raise ValueError("Use one solution structure or two timestamp/state outputs")
    callback = odes._ode_callback(fun)

    def derivative(t, y):
        return odes._matching(callback(t, y), initial, "derivative")

    t0, tf = times[[0, -1]]
    config = odes._ivp_options(settings, len(initial), abs(tf - t0))
    result = integrate.solve_ivp(derivative, (t0, tf), initial, method=method, dense_output=True, **config)
    if not result.success:
        raise ValueError(result.message)
    x, y = result.t, result.y
    if nargout == 2:
        if times.size > 2:
            return times[:, None], result.sol(times).T
        return x[:, None], y.T
    yp = np.column_stack([derivative(t, value) for t, value in zip(x, y.T)])
    return odes._solution(name, x, y, yp)


def ode23s(odefun, tspan, y0, options=None, *, nargout=2):
    """Solve stiff equations with a one-step implicit Runge–Kutta (Radau IIA) method.

    Returns time and state rows, or one solution structure for deval. Accepts
    RelTol, AbsTol, MaxStep and InitialStep from odeset.

    Example: t, y = ode23s(lambda t, y: -1000*(y - cos(t)), [0, 0.1], 0)
    """
    return _stiff("ode23s", "Radau", odefun, tspan, y0, options, nargout)


def ode23t(odefun, tspan, y0, options=None, *, nargout=2):
    """Solve moderately stiff equations with a variable-order backward differentiation (BDF) method.

    Returns time and state rows, or one solution structure for deval.

    Example: t, y = ode23t(lambda t, y: -50*(y - t), [0, 1], 1)
    """
    return _stiff("ode23t", "BDF", odefun, tspan, y0, options, nargout)


def ode23tb(odefun, tspan, y0, options=None, *, nargout=2):
    """Solve stiff equations with an L-stable implicit Runge–Kutta (Radau IIA) method.

    Returns time and state rows, or one solution structure for deval.

    Example: t, y = ode23tb(lambda t, y: -200*(y - sin(t)), [0, 1], 0)
    """
    return _stiff("ode23tb", "Radau", odefun, tspan, y0, options, nargout)


def numeric_m40_functions():
    return (histc, quad, ode23s, ode23t, ode23tb)
