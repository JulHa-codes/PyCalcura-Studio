"""Curve and surface fitting, coefficients and inference."""

from dataclasses import dataclass
import re

import numpy as np

from .catalog import _integer
from .curve_fitting import _real_array, _vector
from .fit_models_m41 import (FitCurve, FitModel, custom_model, fit_model, fit_options, jacobian, library_model,
                             limits_of)
from .optimization import _finite_scalar


@dataclass(frozen=True, slots=True)
class PolynomialFitType:
    degree: int


@dataclass(frozen=True, slots=True, eq=False)
class PolynomialCurve:
    model: PolynomialFitType
    coefficients: np.ndarray
    unscaled_covariance: np.ndarray
    center: float
    scale: float
    mse: float
    dof: int

    def __call__(self, x):
        points = _real_array(x, "Evaluation points")
        return np.polyval(self.coefficients, (points - self.center) / self.scale)

    def __getattr__(self, name):
        if re.fullmatch(r"p[1-9]\d*", name) and int(name[1:]) <= self.model.degree + 1:
            return float(self.coefficients[int(name[1:]) - 1])
        raise AttributeError(f"The fit has no coefficient {name!r}")

    def __str__(self):
        degree = self.model.degree
        terms = [f"p{degree + 1 - k}*x" + (f"^{k}" if k > 1 else "") for k in range(degree, 0, -1)]
        lines = [f"Model poly{degree}: f(x) = {' + '.join([*terms, f'p{degree + 1}'])}"]
        if self.scale != 1 or self.center:
            lines.append(f"  with x reduced by {self.center:.6g} and divided by {self.scale:.6g}")
        lines.append("Coefficients with 95 % confidence limits:")
        limits = limits_of(self, 0.95)
        for k, value in enumerate(self.coefficients):
            bounds = "" if np.isnan(limits[:, k]).any() else f"  ({limits[0, k]:.4g}, {limits[1, k]:.4g})"
            lines.append(f"  p{k + 1} = {value:.6g}{bounds}")
        return "\n".join(lines)


def fittype(model, *pairs, **options):
    """Create a reusable model for fit from a library name, an equation, linear terms or a function.

    Names: poly1 to poly9, exp1, exp2, power1, power2, gauss1 to gauss8, sin1 to sin8, fourier1 to fourier8,
    rat01 to rat55, weibull, poly11 to poly55 for surfaces, and the interpolants linearinterp, nearestinterp,
    cubicinterp, pchipinterp and smoothingspline. An equation such as 'a*exp(-b*x)+c' has its coefficients in
    alphabetical order; a function takes the coefficients first and the data last. A list of terms such as
    ['x', 'sin(x)', '1'] is linear in its coefficients. Options: independent, dependent, coefficients,
    problem and options.

    Example: decay = fittype('a*exp(-b*x)')
    """
    if len(pairs) % 2:
        raise ValueError("Fit type options come in pairs of name and value")
    options = {str(k): v for k, v in zip(pairs[::2], pairs[1::2])} | options
    if isinstance(model, (PolynomialFitType, FitModel)):
        return model
    if isinstance(model, (PolynomialCurve, FitCurve)):
        return model.model
    if isinstance(model, np.ndarray) and not options:
        from .text_chars_m26 import char_text

        text = char_text(model)
        model = text if isinstance(text, str) else model
    if isinstance(model, str):
        if re.fullmatch(r"poly[1-9]", model.lower()):
            return PolynomialFitType(int(model[-1]))
        found = library_model(model)
        if found is not None:
            return found
        if re.fullmatch(r"[A-Za-z]+\d*", model):
            raise ValueError(f"Unknown fit type {model!r}")
    elif not callable(model) and not isinstance(model, (list, tuple, np.ndarray)):
        raise ValueError("A fit type is a name, an equation, a list of terms or a function")
    return custom_model(model, options)


def coeffnames(fun):
    """Return the ordered coefficient names of a fit or fit type, such as p1, p2, ... for a polynomial.

    Example: names = coeffnames(fittype('poly3'))
    """
    model = fittype(fun)
    return list(model.coefficients) if isinstance(model, FitModel) else [f"p{i}" for i in range(1, model.degree + 2)]


def _curve(fun):
    if not isinstance(fun, (PolynomialCurve, FitCurve)):
        raise ValueError("Supply a fitted object from fit")
    return fun


def coeffvalues(fun):
    """Return a copy of the fitted coefficients in the order of coeffnames.

    Example: coefficients = coeffvalues(fit([0, 1, 2], [1, 3, 5], 'poly1'))
    """
    return _curve(fun).coefficients.copy()


def _excluded(values, count):
    if values is None or np.size(values) == 0:
        return np.zeros(count, dtype=bool)
    if np.asarray(values).dtype.kind == "b":
        mask = np.asarray(values, dtype=bool).reshape(-1)
        if mask.size != count:
            raise ValueError("Exclude mask must match the data length")
        return mask
    indices = [_integer(value, 1, "Excluded site") - 1 for value in _vector(values, "Exclude")]
    if any(i >= count for i in indices):
        raise ValueError("Excluded indices must lie within the supplied observations")
    excluded = np.zeros(count, dtype=bool)
    excluded[indices] = True
    return excluded


def _fit_general(model, x, y, options, outputs):
    """Fit of all models other than polynomials of one variable."""
    count = len(model.independent)
    data = np.asarray(x, dtype=float)
    if count == 2:
        if data.ndim != 2 or data.shape[1] != 2:
            raise ValueError("A surface needs x and y as two columns")
        columns = [data[:, 0], data[:, 1]]
    else:
        columns = [_vector(x, "x")]
    y = _vector(y, "y")
    w = np.ones(y.size) if options.get("Weights") is None else _vector(options["Weights"], "Weights")
    if any(c.size != y.size for c in columns) or w.size != y.size or np.any(w < 0):
        raise ValueError("Supply equal-length data and optional nonnegative weights")
    keep = (~_excluded(options.get("Exclude"), y.size)) & (w > 0)
    columns, y, w = [c[keep] for c in columns], y[keep], w[keep]
    normalize = str(options.get("Normalize", "off")).casefold()
    if normalize not in ("on", "off"):
        raise ValueError("Normalize must be 'on' or 'off'")
    center, scale = (columns[0].mean(), columns[0].std(ddof=1)) if normalize == "on" else (0., 1.)
    curve, residual, design, weights, details = fit_model(model, columns, y, w, options, float(center), float(scale))
    sse = float(np.sum(weights * residual ** 2))
    dof = curve.dof
    curve.mse = sse / dof if dof else np.nan
    if outputs == 1:
        return curve
    sst = float(np.sum(weights * (y - np.average(y, weights=weights)) ** 2))
    ratio = sse / sst if sst else np.nan
    gof = {"sse": sse, "rsquare": 1 - ratio, "dfe": dof, "adjrsquare": 1 - ratio * (len(y) - 1) / dof if dof else np.nan,
           "rmse": float(np.sqrt(curve.mse))}
    if outputs == 2:
        return curve, gof
    return curve, gof, {"numobs": len(y), "numparam": len(model.coefficients), "residuals": residual,
                        "Jacobian": design, **details}


def fit(x, y, fitType, *settings, nargout=1, **options):
    """Fit a curve or surface to data by least squares and return an object that evaluates as f(x).

    fitType is a name, an equation or a result of fittype. Coefficients are attributes of the result, such as
    f.a or f.p1. Options: StartPoint, Lower, Upper, Weights, Exclude (mask or 1-based indices), Normalize,
    Robust, SmoothingParam and problem; a result of fitoptions may follow fitType. Surfaces take x and y as
    two columns. With nargout=2 or 3, also return fit statistics and solver details.

    Example: f, gof = fit([0, 1, 2, 3], [1, 2, 5, 10], 'poly2', nargout=2)
    """
    from scipy.linalg import solve_triangular

    from .container_types_m26 import StructArray
    from .text_chars_m26 import char_text

    settings = list(settings)
    merged = []
    while settings and (settings[0] is None or isinstance(settings[0], (dict, StructArray))):
        merged.append(settings.pop(0))
    if len(settings) % 2:
        raise ValueError("Fit options come in pairs of name and value")
    merged.append({k if isinstance(k, str) else char_text(k): v for k, v in zip(settings[::2], settings[1::2])} | options)
    model = fittype(fitType)
    outputs = _integer(nargout, 1, "Number of outputs")
    given = fit_options(model, merged)
    if isinstance(model, PolynomialFitType) and str(given.get("Robust", "off")).casefold() != "off":
        powers = range(model.degree, -1, -1)
        model = custom_model([f"x^{p}" if p else "1" for p in powers],
                             {"coefficients": [f"p{k + 1}" for k in range(model.degree + 1)]})
    if isinstance(model, FitModel):
        if outputs > 3:
            raise ValueError("Use nargout from 1 to 3")
        return _fit_general(model, x, y, given, outputs)
    Weights, Exclude = given.get("Weights"), given.get("Exclude")
    Normalize = str(given.get("Normalize", "off")).casefold()
    if outputs > 3 or Normalize not in ("on", "off"):
        raise ValueError("Use nargout from 1 to 3 and Normalize='on' or 'off'")
    x, y = _vector(x, "x"), _vector(y, "y")
    w = np.ones(x.size) if Weights is None else _vector(Weights, "Weights")
    if not x.size == y.size == w.size or np.any(w < 0):
        raise ValueError("Supply equal-length data and optional nonnegative weights")
    keep = (~_excluded(Exclude, x.size)) & (w > 0)
    x, y, w = x[keep], y[keep], w[keep]
    p = model.degree + 1
    if np.unique(x).size < p:
        raise ValueError("There are too few distinct sites for the requested polynomial")
    center, scale = (x.mean(), x.std(ddof=1)) if Normalize == "on" else (0., 1.)
    design = np.vander((x - center) / scale, p)
    weights = np.sqrt(w)
    basis = weights[:, None] * design
    if not np.isfinite(basis).all() or np.linalg.matrix_rank(basis) < p:
        raise ValueError("Polynomial design is numerically rank deficient")
    q, r = np.linalg.qr(basis, mode="reduced")
    coefficients = solve_triangular(r, q.T @ (y * weights))
    inverse = solve_triangular(r, np.eye(p))
    covariance = inverse @ inverse.T
    residual = y - design @ coefficients
    sse = float(np.sum(w * residual**2))
    dof = len(y) - p
    mse = sse / dof if dof else np.nan
    coefficients.flags.writeable = covariance.flags.writeable = False
    fitted = PolynomialCurve(model, coefficients, covariance, float(center), float(scale), mse, dof)
    if outputs == 1:
        return fitted
    sst = float(np.sum(w * (y - np.average(y, weights=w))**2))
    ratio = sse / sst if sst else np.nan
    gof = {"sse": sse, "rsquare": 1 - ratio, "dfe": dof,
           "adjrsquare": 1 - ratio * (len(y) - 1) / dof if dof else np.nan,
           "rmse": np.sqrt(mse)}
    if outputs == 2:
        return fitted, gof
    return fitted, gof, {"numobs": len(y), "numparam": p, "residuals": residual,
                         "Jacobian": design, "exitflag": 1}


def _confidence(level):
    probability = _finite_scalar(level, "Confidence level")
    if not 0 < probability < 1:
        raise ValueError("Confidence level must be between 0 and 1")
    return probability


def confint(fun, level=0.95):
    """Return lower and upper pointwise confidence limits for coefficients.

    Example: bounds = confint(fit([0, 1, 2, 3], [1, 3, 4, 8], 'poly1'))
    """
    from scipy.stats import t

    model = _curve(fun)
    probability = _confidence(level)
    if isinstance(model, FitCurve):
        return limits_of(model, probability)
    scale = t.isf((1 - probability) / 2, model.dof)
    delta = scale * np.sqrt(model.mse * model.unscaled_covariance.diagonal())
    return model.coefficients + np.array([-delta, delta])


def predint(fun, x, level=0.95, intopt="observation", simopt="off", *, return_values=False):
    """Return prediction bands at each site for a fitted polynomial.

    Use 'functional' for the fitted mean or 'observation' for a new
    unit-weight observation. 'on' enables simultaneous F-based bands.
    Optional second result returns the predicted responses as a column.

    Example: bounds = predint(fit([0, 1, 2, 3], [1, 3, 4, 8], 'poly1'), [0, 1])
    """
    from scipy.stats import f, t

    model = _curve(fun)
    probability = _confidence(level)
    points = _vector(x, "Prediction sites")
    if intopt not in ("observation", "functional") or simopt not in ("on", "off"):
        raise ValueError("Choose 'observation' or 'functional' and 'on' or 'off'")
    if isinstance(model, FitCurve):
        if len(model.model.independent) > 1 or not model.model.coefficients:
            raise ValueError("Prediction bands need a curve with coefficients")
        p = len(model.coefficients)
        design = jacobian(model, (points - model.center) / model.scale)
        estimate = model(points)
    else:
        p = model.model.degree + 1
        design = np.vander((points - model.center) / model.scale, p)
        estimate = design @ model.coefficients
    variance = np.einsum("ij,ij->i", design @ model.unscaled_covariance, design)
    dof = model.dof
    critical = (np.sqrt(p * f.isf(1 - probability, p, dof)) if simopt == "on"
                else t.isf((1 - probability) / 2, dof))
    delta = critical * np.sqrt(model.mse * (np.maximum(variance, 0) + (intopt == "observation")))
    bands = np.column_stack((estimate - delta, estimate + delta))
    return (bands, estimate[:, None]) if return_values else bands
