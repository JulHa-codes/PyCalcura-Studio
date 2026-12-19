"""Continuous-time single-input, single-output transfer functions."""

from dataclasses import dataclass
from math import copysign, inf

import numpy as np

from .control_algebra_m41 import ModelAlgebra, TransferText
from .text_chars_m26 import char_text


def _vector(value, label, *, kinds="iufc", allow_empty=False):
    values = np.asarray(value)
    valid_shape = values.ndim < 2 or (values.ndim == 2 and 1 in values.shape)
    valid_shape = valid_shape or (allow_empty and values.shape == (0, 0))
    if not valid_shape or values.dtype.kind not in kinds or (not allow_empty and not values.size):
        raise ValueError(f"{label} must be a numeric scalar or vector")
    return values.reshape(-1)


def _coefficients(value, label):
    values = _vector(value, label)
    with np.errstate(over="ignore", invalid="ignore"):
        values = values.astype(np.complex128 if np.iscomplexobj(values) else np.float64, copy=False)
    if not np.all(np.isfinite(values)):
        raise ValueError(f"{label} coefficients must be finite")
    trimmed = np.trim_zeros(values, trim="f")
    return tuple((trimmed if trimmed.size else values[:1]).tolist())


@dataclass(frozen=True, slots=True)
class TransferFunction(TransferText, ModelAlgebra):
    """Coefficients of a continuous-time SISO rational function, highest powers first."""

    numerator: tuple[float | complex, ...]
    denominator: tuple[float | complex, ...]

    def __post_init__(self):
        numerator = _coefficients(self.numerator, "Numerator")
        denominator = _coefficients(self.denominator, "Denominator")
        if denominator[0] == 0:
            raise ValueError("Denominator must have a nonzero coefficient")
        object.__setattr__(self, "numerator", numerator)
        object.__setattr__(self, "denominator", denominator)


def tf(numerator, denominator=None, Ts=0):
    """Create a continuous-time SISO transfer function from descending-power coefficients.

    Pass one scalar for a static gain. Coefficients can be real or complex.
    Models are immutable and expose the numerator and denominator as tuples.
    tf('s') is the variable s: models and numbers combine with + - * / and
    powers, as in 1/(s**2 + 2*s + 1). A positive sample time Ts gives a
    discrete-time state-space model of the proper function in z.

    Example: sys = tf([1, 2], [1, 3, 2])
    """
    if hasattr(type(numerator), "_model_algebra") and denominator is None:
        return _model(numerator)
    text = numerator if isinstance(numerator, str) else char_text(numerator)
    if isinstance(text, str):
        if text not in ("s", "p") or denominator is not None:
            raise ValueError("Use tf('s') for the continuous-time variable")
        return TransferFunction([1, 0], 1)
    if np.size(Ts) != 1 or not np.isreal(Ts) or not np.isfinite(Ts) or float(np.real(Ts)) < 0:
        raise ValueError("Ts must be zero or a positive sample time")
    if denominator is not None and Ts:
        from .linear_systems import ss

        model = ss(TransferFunction(numerator, denominator))
        return ss(model.A, model.B, model.C, model.D, float(np.real(Ts)))
    if denominator is None:
        if np.size(numerator) != 1:
            raise ValueError("Supply a denominator or a scalar static gain")
        denominator = 1
    return TransferFunction(numerator, denominator)


def _transfer(sys):
    """The transfer function of a continuous-time state-space model with one input and output."""
    from .system_design import tfdata

    numerator, denominator = tfdata(sys, "v")
    numerator = np.ravel(numerator)
    size = np.max(np.abs(numerator), initial=0)
    numerator = np.where(np.abs(numerator) <= 1e-13 * size, 0, numerator)
    return TransferFunction(numerator, np.ravel(denominator))


def _model(sys):
    from .linear_systems import StateSpace

    if isinstance(sys, StateSpace) and not sys.Ts and sys.D.shape == (1, 1):
        return _transfer(sys)
    if not isinstance(sys, TransferFunction):
        raise TypeError("sys must be a continuous-time SISO model created with tf")
    return sys


def pole(sys):
    """Return the denominator roots of a continuous-time SISO model as a column vector.

    Roots count multiplicity. The coefficient model keeps common factors.

    Example: p = pole(tf(1, [1, 3, 2]))
    """
    return np.roots(_model(sys).denominator).reshape(-1, 1)


def zero(sys, *, return_gain=False):
    """Return the numerator roots as a column vector and optionally the zero-pole gain.

    The zero-pole gain is the ratio of the leading coefficients. With
    return_gain=True, the result is (zeros, gain).

    Example: z, gain = zero(tf([4, 8], [2, 5, 3]), return_gain=True)
    """
    sys = _model(sys)
    if not isinstance(return_gain, (bool, np.bool_)):
        raise ValueError("return_gain must be boolean")
    roots = np.roots(sys.numerator).reshape(-1, 1)
    return (roots, sys.numerator[0] / sys.denominator[0]) if return_gain else roots


def dcgain(sys):
    """Return the continuous-time DC gain at s=0, using the limit along positive real s.

    Common powers of s cancel at the origin. An uncancelled pole there gives
    infinite gain.

    Example: k = dcgain(tf(2, [1, 4]))
    """
    sys = _model(sys)
    numerator = np.trim_zeros(sys.numerator, trim="b")
    denominator = np.trim_zeros(sys.denominator, trim="b")
    zeros_at_origin = len(sys.numerator) - len(numerator)
    poles_at_origin = len(sys.denominator) - len(denominator)
    complex_model = np.iscomplexobj(sys.numerator) or np.iscomplexobj(sys.denominator)
    if len(numerator) == 0 or zeros_at_origin > poles_at_origin:
        return 0j if complex_model else 0.0

    gain = numerator[-1] / denominator[-1]
    if poles_at_origin == zeros_at_origin:
        return gain
    if complex_model:
        return complex(copysign(inf, gain.real) if gain.real else 0.0,
                       copysign(inf, gain.imag) if gain.imag else 0.0)
    return copysign(inf, gain)


def evalfr(sys, x):
    """Evaluate a continuous-time SISO transfer function at one finite point in the s-plane.

    Use x=1j*w for the response at angular frequency w.

    Example: h = evalfr(tf(1, [1, 2, 1]), 0.1j)
    """
    sys = _model(sys)
    point = _vector(x, "Evaluation point")
    if point.size != 1 or not np.isfinite(point[0]):
        raise ValueError("Evaluation point must be one finite real or complex number")
    point = point[0]
    if point == 0:
        return dcgain(sys)
    with np.errstate(divide="ignore", invalid="ignore", over="ignore"):
        return np.polyval(sys.numerator, point) / np.polyval(sys.denominator, point)


def _step_times(t):
    if t is None:
        return None
    supplied = _vector(t, "Time", kinds="iuf", allow_empty=True)
    with np.errstate(over="ignore", invalid="ignore"):
        times = supplied.astype(np.float64, copy=False)
    if not times.size:
        return None
    if not np.all(np.isfinite(times)):
        raise ValueError("Time values must be finite")
    start = float(times[0]) if times.size > 1 else 0.0
    stop = float(times[-1])
    duration = stop - start
    if duration <= 0 or not np.isfinite(duration) or np.any(times[1:] <= times[:-1]):
        raise ValueError("Time must specify a finite, strictly increasing interval")
    if times.size <= 2:
        return np.linspace(start, stop, 100)

    # Allow rounding of a uniform grid in the original floating-point dtype.
    epsilon = np.finfo(supplied.dtype if supplied.dtype.kind == "f" else np.float64).eps
    epsilon = max(epsilon, np.finfo(np.float64).eps)
    grid = np.linspace(start, stop, times.size)
    tolerance = 4 * epsilon * max(abs(start), abs(stop))
    if np.any(np.abs(times - grid) > tolerance):
        raise ValueError("Time samples must be evenly spaced")
    return times


def _discrete_step(sys, t):
    """Step response of a discrete-time state-space model at its sample times."""
    if t is None:
        radius = np.max(np.abs(np.linalg.eigvals(sys.A)), initial=0)
        count = int(np.clip(np.ceil(np.log(1e-3) / np.log(radius)), 10, 1000)) if 0 < radius < 1 else 100
    else:
        times = np.asarray(t, dtype=float).ravel()
        if not times.size or times[-1] < 0:
            raise ValueError("Supply a positive stop time")
        count = int(round(times[-1] / sys.Ts))
    state = np.zeros((sys.A.shape[0], sys.D.shape[1]))
    response = np.empty((count + 1, *sys.D.shape))
    for k in range(count + 1):
        response[k] = sys.C @ state + sys.D
        state = sys.A @ state + sys.B
    times = (np.arange(count + 1) * sys.Ts).reshape(-1, 1)
    return (response.reshape(-1, 1) if sys.D.shape == (1, 1) else response), times


def step(sys, t=None):
    """Return the zero-state unit step response (y, t) of a proper continuous-time SISO model.

    Both outputs are column vectors. t can specify a positive stop time,
    a start/stop pair or an evenly spaced vector of sample times. A time
    interval uses 100 points. When omitted, SciPy selects the response interval.
    The step is applied at the first returned time. Discrete-time state-space models return
    their values at the sample times.

    Example: y, t = step(tf(1, [1, 1]), linspace(0, 5, 101))
    """
    from scipy.signal import step as scipy_step

    if getattr(sys, "Ts", 0):
        return _discrete_step(sys, t)
    sys = _model(sys)
    times = _step_times(t)
    numerator = np.asarray(sys.numerator)
    denominator = np.asarray(sys.denominator)
    if numerator.size > denominator.size:
        raise ValueError("Step response requires a proper transfer function")

    if not np.any(numerator) or denominator.size == 1:
        if times is None:
            times = np.linspace(0, 7, 100)
        response = np.full(times.shape, dcgain(sys))
        return response.reshape(-1, 1), times.reshape(-1, 1)

    # Build the controller canonical form without dropping small but nonzero
    # numerator terms. The common dtype also preserves complex state and output.
    dtype = np.result_type(numerator, denominator)
    padded = np.zeros(denominator.size, dtype=dtype)
    with np.errstate(over="raise", invalid="raise"):
        padded[-numerator.size:] = numerator / denominator[0]
        order = denominator.size - 1
        a = np.eye(order, k=-1, dtype=dtype)
        a[0] = -denominator[1:] / denominator[0]
        b = np.eye(order, 1, dtype=dtype)
        c = (padded[1:] + padded[0] * a[0]).reshape(1, -1)
    d = padded[:1].reshape(1, 1)
    elapsed = None if times is None else np.linspace(0, times[-1] - times[0], times.size)
    computed_times, response = scipy_step((a, b, c, d), T=elapsed)
    return response.reshape(-1, 1), (computed_times if times is None else times).reshape(-1, 1)
