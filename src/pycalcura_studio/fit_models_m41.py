"""Curve and surface models beyond polynomials: library models, equations, functions and interpolants."""

import ast
import inspect
import re

import numpy as np

from .text_chars_m26 import CharArray, char_text


# ---------------------------------------------------------------- equations as text

_FUNCTIONS = {name: getattr(np, name) for name in (
    "exp", "log", "log2", "log10", "log1p", "expm1", "sqrt", "sin", "cos", "tan", "sinh", "cosh", "tanh", "abs",
    "sign", "floor", "ceil")}
_FUNCTIONS |= {"asin": np.arcsin, "acos": np.arccos, "atan": np.arctan, "atan2": np.arctan2, "asinh": np.arcsinh,
               "acosh": np.arccosh, "atanh": np.arctanh, "power": np.power, "max": np.maximum, "min": np.minimum}
_NODES = (ast.Expression, ast.BinOp, ast.UnaryOp, ast.Call, ast.Name, ast.Load, ast.Constant, ast.Add, ast.Sub, ast.Mult,
          ast.Div, ast.Pow, ast.USub, ast.UAdd, ast.Compare, ast.Lt, ast.LtE, ast.Gt, ast.GtE, ast.Eq, ast.NotEq,
          ast.BitAnd, ast.BitOr)


def _function(name):
    if name in _FUNCTIONS:
        return _FUNCTIONS[name]
    from .catalog import numeric_functions

    return numeric_functions().get(name)


class Equation:
    """An elementwise expression of named variables."""

    def __init__(self, text):
        self.text = text.strip()
        source = re.sub(r"\.([*/^'])", r"\1", self.text).replace("^", "**").replace("~=", "!=")
        try:
            tree = ast.parse(source, mode="eval")
        except SyntaxError:
            raise ValueError(f"Cannot read the equation {self.text!r}") from None
        called = set()
        for node in ast.walk(tree):
            if not isinstance(node, _NODES) or isinstance(node, ast.Constant) and not isinstance(
                    node.value, (int, float)):
                raise ValueError(f"The equation {self.text!r} holds an unsupported element")
            if isinstance(node, ast.Call):
                if not isinstance(node.func, ast.Name) or node.keywords or _function(node.func.id) is None:
                    raise ValueError(f"The equation {self.text!r} calls an unknown function")
                called.add(node.func.id)
        self._functions = {name: _function(name) for name in called}
        self.names = {node.id for node in ast.walk(tree) if isinstance(node, ast.Name)} - called - {"pi"}
        self._code = compile(tree, "<equation>", "eval")

    def __call__(self, values):
        return eval(self._code, {"__builtins__": {}, "pi": np.pi, **self._functions}, values)


# ---------------------------------------------------------------- library models

def _scaled(x, powers):
    span = float(np.ptp(x)) or 1.0
    return [p / span for p in powers]


def _linear_start(x, y, w, basis, grids):
    """The best nonlinear values of a grid with the linear ones solved by least squares."""
    best = None
    for point in grids:
        with np.errstate(all="ignore"):
            design = np.column_stack(basis(x, *point)) * w[:, None]
        if not np.isfinite(design).all():
            continue
        values, *_ = np.linalg.lstsq(design, y * w, rcond=None)
        error = float(np.sum((design @ values - y * w) ** 2))
        if best is None or error < best[0]:
            best = error, point, values
    if best is None:
        raise ValueError("No usable starting values were found; supply StartPoint")
    return best[1], best[2]


def _exponential(terms):
    names = ["a", "b", "c", "d"][:2 * terms]

    def evaluate(c, x):
        return sum(c[2 * k] * np.exp(c[2 * k + 1] * x) for k in range(terms))

    def start(x, y, w):
        rates = _scaled(x, [s * v for v in (0.1, 0.3, 1, 2, 4, 8, 16) for s in (-1, 1)])
        grid = [(r,) for r in rates] if terms == 1 else [(p, q) for k, p in enumerate(rates) for q in rates[k + 1:]]
        point, values = _linear_start(x, y, w, lambda x, *r: [np.exp(v * x) for v in r], grid)
        return [v for pair in zip(values, point) for v in pair]

    return names, " + ".join(f"{a}*exp({b}*x)" for a, b in (("a", "b"), ("c", "d"))[:terms]), evaluate, start


def _power(terms):
    def evaluate(c, x):
        with np.errstate(all="ignore"):
            return c[0] * np.power(x, c[1]) + (c[2] if terms == 2 else 0)

    def start(x, y, w):
        if np.any(x <= 0):
            raise ValueError("Power models need positive x values")
        point, values = _linear_start(x, y, w, lambda x, b: [x ** b] + [np.ones_like(x)] * (terms - 1),
                                      [(b,) for b in np.arange(-4, 4.01, 0.25) if b or terms == 1])
        return [values[0], point[0], *values[1:]]

    return ["a", "b", "c"][:terms + 1], "a*x^b" + ("+c" if terms == 2 else ""), evaluate, start


def _gaussian(terms):
    names = [f"{letter}{k + 1}" for k in range(terms) for letter in "abc"]

    def evaluate(c, x):
        return sum(c[3 * k] * np.exp(-((x - c[3 * k + 1]) / c[3 * k + 2]) ** 2) for k in range(terms))

    def start(x, y, w):
        rest, result, span = np.where(w > 0, y, 0), [], float(np.ptp(x)) or 1.0
        for _ in range(terms):
            k = int(np.argmax(rest))
            height = rest[k] or 1.0
            beyond = np.abs(x - x[k])[rest < height / 2]
            width = beyond.min() / np.sqrt(np.log(2)) if beyond.size and beyond.min() > 0 else span / (2 * terms)
            result += [height, x[k], width]
            rest = rest - height * np.exp(-((x - x[k]) / width) ** 2)
        return result

    text = " + ".join(f"a{k}*exp(-((x-b{k})/c{k})^2)" for k in range(1, terms + 1))
    return names, text, evaluate, start, {name: 0.0 for name in names if name[0] == "c"}


def _frequencies(x):
    span = float(np.ptp(x)) or 1.0
    count = min(len(x) * 2, 400)
    return np.arange(0.5, count * 0.5 + 0.5, 0.5) * np.pi / span


def _sines(terms):
    names = [f"{letter}{k + 1}" for k in range(terms) for letter in "abc"]

    def evaluate(c, x):
        return sum(c[3 * k] * np.sin(c[3 * k + 1] * x + c[3 * k + 2]) for k in range(terms))

    def start(x, y, w):
        rest, result = y.astype(float), []
        for _ in range(terms):
            (b,), (s, c) = _linear_start(x, rest, w, lambda x, b: [np.sin(b * x), np.cos(b * x)],
                                         [(v,) for v in _frequencies(x)])
            result += [np.hypot(s, c), b, np.arctan2(c, s)]
            rest = rest - s * np.sin(b * x) - c * np.cos(b * x)
        return result

    text = " + ".join(f"a{k}*sin(b{k}*x+c{k})" for k in range(1, terms + 1))
    return names, text, evaluate, start, {name: 0.0 for name in names if name[0] in "ab"}


def _fourier(terms):
    names = ["a0", *(f"{letter}{k + 1}" for k in range(terms) for letter in "ab"), "w"]

    def basis(x, w):
        return [np.ones_like(x), *(f(k * w * x) for k in range(1, terms + 1) for f in (np.cos, np.sin))]

    def evaluate(c, x):
        return sum(value * column for value, column in zip(c[:-1], basis(x, c[-1])))

    def start(x, y, w):
        (frequency,), values = _linear_start(x, y, w, basis, [(v,) for v in _frequencies(x)[:200]])
        return [*values, frequency]

    text = "a0 + " + " + ".join(f"a{k}*cos({k}*x*w) + b{k}*sin({k}*x*w)" for k in range(1, terms + 1))
    return names, text.replace("(1*x*w)", "(x*w)"), evaluate, start


def _rational(top, bottom):
    names = [f"p{k + 1}" for k in range(top + 1)] + [f"q{k + 1}" for k in range(bottom)]

    def evaluate(c, x):
        with np.errstate(all="ignore"):
            return np.polyval(c[:top + 1], x) / np.polyval([1.0, *c[top + 1:]], x)

    def start(x, y, w):
        design = np.column_stack([*(x ** k for k in range(top, -1, -1)),
                                  *(-y * x ** k for k in range(bottom - 1, -1, -1))]) * w[:, None]
        return np.linalg.lstsq(design, y * x ** bottom * w, rcond=None)[0]

    def polynomial(symbol, powers):
        return "+".join(symbol + str(k + 1) + (f"*x^{p}" if p > 1 else "*x" if p else "")
                        for k, p in enumerate(powers))

    lower = ("x" if bottom == 1 else f"x^{bottom}") + "+" + polynomial("q", range(bottom - 1, -1, -1))
    return names, f"({polynomial('p', range(top, -1, -1))})/({lower})", evaluate, start


def _weibull():
    def evaluate(c, x):
        with np.errstate(all="ignore"):
            return c[0] * c[1] * np.power(x, c[1] - 1) * np.exp(-c[0] * np.power(x, c[1]))

    def start(x, y, w):
        best = None
        for b in (0.5, 1, 1.5, 2, 3, 5):
            for a in 1 / np.quantile(x[x > 0], [0.2, 0.4, 0.6, 0.8]) ** b:
                error = np.nansum((w * (evaluate((a, b), x) - y)) ** 2)
                if best is None or error < best[0]:
                    best = error, [a, b]
        return best[1]

    return ["a", "b"], "a*b*x^(b-1)*exp(-a*x^b)", evaluate, start, {"a": 0.0, "b": 0.0}


def _surface(n, m):
    powers = [(i, j) for i in range(n + 1) for j in range(m + 1) if i + j <= max(n, m)]
    powers.sort(key=lambda p: (p[0] + p[1], -p[0]))

    def evaluate(c, x, y):
        return sum(value * x ** i * y ** j for value, (i, j) in zip(c, powers))

    def part(i, j):
        return "".join(f"*{v}" + (f"^{p}" if p > 1 else "") for v, p in (("x", i), ("y", j)) if p)

    return [f"p{i}{j}" for i, j in powers], " + ".join(f"p{i}{j}" + part(i, j) for i, j in powers), evaluate


_INTERPOLANTS = {"linearinterp": "linear", "nearestinterp": "nearest", "cubicinterp": "spline", "splineinterp": "spline",
                 "cubicspline": "spline", "pchipinterp": "pchip", "smoothingspline": "smooth"}


class FitModel:
    """A model with named coefficients."""

    def __init__(self, name, coefficients, text, evaluate, start=None, lower=None, *, independent=("x",),
                 dependent="y", problem=(), kind="library", linear=False, options=None):
        self.name, self.coefficients, self.text = name, tuple(coefficients), text
        self.evaluate, self.start, self.lower = evaluate, start, lower or {}
        self.independent, self.dependent, self.problem = tuple(independent), dependent, tuple(problem)
        self.kind, self.linear, self.options = kind, linear, options or {}

    def __str__(self):
        arguments = ",".join((*self.coefficients, *self.problem, *self.independent))
        return f"Model {self.name}: f({arguments}) = {self.text}"

    __repr__ = __str__


def library_model(name):
    """The model of a library name, or None."""
    key = name.casefold()
    if key in _INTERPOLANTS:
        return FitModel(key, (), "piecewise function through the data" if key != "smoothingspline"
                        else "smoothing spline", _INTERPOLANTS[key], kind="interpolant")
    match = re.fullmatch(r"(exp|power|gauss|sin|fourier)([1-8])", key)
    if match and not (match[1] in ("exp", "power") and match[2] not in "12"):
        build = {"exp": _exponential, "power": _power, "gauss": _gaussian, "sin": _sines, "fourier": _fourier}[match[1]]
        return FitModel(key, *build(int(match[2])))
    match = re.fullmatch(r"rat([0-5])([1-5])", key)
    if match:
        return FitModel(key, *_rational(int(match[1]), int(match[2])))
    if key == "weibull":
        return FitModel(key, *_weibull())
    match = re.fullmatch(r"poly([1-5])([1-5])", key)
    if match:
        return FitModel(key, *_surface(int(match[1]), int(match[2])), independent=("x", "y"), dependent="z", linear=True)
    return None


def _words(value):
    from .text_m41 import _texts

    return _texts(value, "Names") if value is not None and np.size(value) else []


def custom_model(model, options):
    """A model from an equation, a list of linear terms or a function."""
    given = {}
    for key, value in options.items():
        name = key.casefold()
        if name not in ("independent", "dependent", "coefficients", "problem", "options"):
            raise ValueError(f"Unknown fit type option {key}")
        given[name] = value
    independent = _words(given.get("independent"))
    dependent = (_words(given.get("dependent")) or ["y"])[0]
    problem = _words(given.get("problem"))
    coefficients = _words(given.get("coefficients"))
    if callable(model):
        names = [p.name for p in inspect.signature(model).parameters.values()
                 if p.kind in (p.POSITIONAL_ONLY, p.POSITIONAL_OR_KEYWORD) and p.name != "nargout"]
        independent = independent or (names[-1:] if not (len(names) > 2 and names[-2:] == ["x", "y"]) else names[-2:])
        coefficients = coefficients or [n for n in names if n not in (*independent, *problem)]

        def evaluate(values, *data):
            table = dict(zip((*coefficients, *problem), values)) | dict(zip(independent, data))
            return np.asarray(model(*(table[n] for n in names)), dtype=float)

        text = getattr(model, "__mscript_source__", None) or getattr(model, "__name__", "function")
        return FitModel("custom", coefficients, text, evaluate, independent=independent, dependent=dependent,
                        problem=problem, kind="custom", options=given.get("options"))
    single = model if isinstance(model, str) else char_text(model) if isinstance(model, CharArray) else None
    if single is None:
        terms = [Equation(t) for t in _words(model)]
        independent = independent or ["x"]
        coefficients = coefficients or [chr(97 + k) for k in range(len(terms))]
        if len(coefficients) != len(terms):
            raise ValueError("Supply one coefficient name per term")

        def evaluate(values, *data):
            table = dict(zip(independent, data))
            return sum(c * np.broadcast_to(term(table), np.shape(data[0])) for c, term in zip(values, terms))

        text = " + ".join(c if t.text == "1" else f"{c}*({t.text})" for c, t in zip(coefficients, terms))
        return FitModel("custom", coefficients, text, evaluate, independent=independent, dependent=dependent,
                        kind="custom", linear=True, options=given.get("options"))
    if "=" in single and not re.search(r"[<>=~!]=", single):
        left, single = single.split("=", 1)
        dependent = left.strip() or dependent
    equation = Equation(single)
    independent = independent or (["x", "y"] if "y" in equation.names and dependent != "y" else ["x"])
    if not set(independent) <= equation.names:
        raise ValueError(f"The equation does not use the independent variable {', '.join(independent)}")
    coefficients = coefficients or sorted(equation.names - {*independent, *problem})
    if equation.names - {*independent, *problem, *coefficients}:
        raise ValueError("The equation holds names that are neither coefficients nor variables")
    if not coefficients:
        raise ValueError("The equation holds no coefficients")

    def evaluate(values, *data):
        table = dict(zip((*coefficients, *problem), values)) | dict(zip(independent, data))
        with np.errstate(all="ignore"):
            return np.broadcast_to(np.asarray(equation(table), dtype=float), np.shape(data[0]))

    return FitModel("custom", coefficients, equation.text, evaluate, independent=independent, dependent=dependent,
                    problem=problem, kind="custom", options=given.get("options"))


class FitCurve:
    """A fitted model: call it for values, read coefficients as attributes."""

    _fit_curve = True

    def __init__(self, model, values, covariance, center, scale, mse, dof, problem=(), shape=None):
        self.model, self.coefficients = model, np.asarray(values, dtype=float)
        self.unscaled_covariance, self.center, self.scale = covariance, center, scale
        self.mse, self.dof, self.problem, self._shape = mse, dof, tuple(problem), shape

    def __getattr__(self, name):
        model = self.__dict__.get("model")
        if model is not None and name in (*model.coefficients, *model.problem):
            return float((*self.coefficients, *self.problem)[(*model.coefficients, *model.problem).index(name)])
        raise AttributeError(f"The fit has no coefficient {name!r}")

    def __call__(self, *data):
        count = len(self.model.independent)
        if count == 2 and len(data) == 1:
            table = np.atleast_2d(np.asarray(data[0], dtype=float))
            data = table[:, :1], table[:, 1:2]
        if len(data) != count:
            raise ValueError(f"The fit takes {count} input{'s' if count > 1 else ''}")
        arrays = np.broadcast_arrays(*(np.asarray(v, dtype=float) for v in data))
        shape = arrays[0].shape
        if self._shape is not None:
            result = self._shape((arrays[0].ravel() - self.center) / self.scale)
        else:
            first = (arrays[0].ravel() - self.center) / self.scale
            result = self.model.evaluate((*self.coefficients, *self.problem), first, *(a.ravel() for a in arrays[1:]))
        result = np.asarray(result, dtype=float).reshape(shape)
        return result if result.ndim else result.item()

    def __str__(self):
        lines = [f"Model {self.model.name}: f({','.join(self.model.independent)}) = {self.model.text}"]
        if self.scale != 1 or self.center:
            lines.append(f"  with x reduced by {self.center:.6g} and divided by {self.scale:.6g}")
        if self.model.coefficients:
            lines.append("Coefficients with 95 % confidence limits:")
            limits = limits_of(self, 0.95)
            for k, name in enumerate(self.model.coefficients):
                bounds = "" if np.isnan(limits[:, k]).any() else f"  ({limits[0, k]:.4g}, {limits[1, k]:.4g})"
                lines.append(f"  {name} = {self.coefficients[k]:.6g}{bounds}")
        lines += [f"  {name} = {value:g} (fixed)" for name, value in zip(self.model.problem, self.problem)]
        return "\n".join(lines)

    __repr__ = __str__


def limits_of(fit, probability):
    """Confidence limits of the coefficients."""
    from scipy.stats import t

    if fit.dof <= 0 or fit.unscaled_covariance is None:
        return np.full((2, len(fit.coefficients)), np.nan)
    delta = t.isf((1 - probability) / 2, fit.dof) * np.sqrt(np.maximum(fit.mse * np.diag(fit.unscaled_covariance), 0))
    return fit.coefficients + np.array([-delta, delta])


def jacobian(fit, *data):
    """Derivatives of the model with respect to its coefficients at given points."""
    values = fit.coefficients
    result = np.empty((np.size(data[0]), values.size))
    for k in range(values.size):
        step = 1e-6 * max(abs(values[k]), 1e-3)
        low, high = values.copy(), values.copy()
        low[k] -= step
        high[k] += step
        result[:, k] = (np.ravel(fit.model.evaluate((*high, *fit.problem), *data))
                        - np.ravel(fit.model.evaluate((*low, *fit.problem), *data))) / (2 * step)
    return result


_OPTIONS = {name.casefold(): name for name in (
    "StartPoint", "Lower", "Upper", "Robust", "MaxIter", "MaxFunEvals", "TolFun", "TolX", "SmoothingParam", "problem",
    "Weights", "Exclude", "Normalize", "Method", "Algorithm", "Display", "DiffMinChange", "DiffMaxChange", "Span")}


def fit_options(model, options):
    """Merge the options of a fit type, an options structure and named options."""
    result = {}
    for source in (model.options if isinstance(model, FitModel) else {}, *options):
        if source is None:
            continue
        if hasattr(source, "_records"):
            source = source._records.ravel(order="F")[0]
        for key, value in source.items():
            name = _OPTIONS.get(str(key).casefold())
            if name is None:
                raise ValueError(f"Unknown fit option {key}")
            if isinstance(value, CharArray):
                value = char_text(value)
            if value is not None and (np.size(value) or name == "problem"):
                result[name] = value
    return result


def _bounds(value, count, default):
    if value is None:
        return np.full(count, default)
    values = np.ravel(np.asarray(value, dtype=float))
    if values.size > count:
        raise ValueError("Supply at most one limit per coefficient")
    return np.append(values, np.full(count - values.size, default))


def fit_model(model, data, y, w, options, center=0.0, scale=1.0):
    """Least-squares fit; returns the curve, residuals, the Jacobian and solver details."""
    from scipy.optimize import least_squares

    root = np.sqrt(w)
    x = (data[0] - center) / scale
    points = (x, *data[1:])
    if model.kind == "interpolant":
        return _interpolate(model, x, y, w, options, center, scale)
    count = len(model.coefficients)
    fixed = options.get("problem", ())
    fixed = [float(np.ravel(v)[0]) for v in (fixed.ravel() if isinstance(fixed, np.ndarray) else fixed
             if isinstance(fixed, (list, tuple)) else [fixed])]
    if len(fixed) != len(model.problem):
        raise ValueError(f"Supply one value per problem parameter: {', '.join(model.problem) or 'none'}")
    if len(y) < count:
        raise ValueError("There are too few observations for the number of coefficients")

    def residual(values, weight=root):
        result = (np.ravel(model.evaluate((*values, *fixed), *points)) - y) * weight
        return np.where(np.isfinite(result), result, 1e100)

    if model.linear:
        design = np.column_stack([model.evaluate((*row, *fixed), *points) for row in np.eye(count)])
        if np.linalg.matrix_rank(design * root[:, None]) < count:
            raise ValueError("The data do not determine all coefficients")
        values = np.linalg.lstsq(design * root[:, None], y * root, rcond=None)[0]
        evaluations, flag, message = 1, 1, "Linear least squares"
    else:
        lower = _bounds(options.get("Lower"), count, -np.inf)
        upper = _bounds(options.get("Upper"), count, np.inf)
        for k, name in enumerate(model.coefficients):
            if name in model.lower:
                lower[k] = max(lower[k], model.lower[name])
        if np.any(lower > upper):
            raise ValueError("Lower limits must not exceed the upper limits")
        if "StartPoint" in options:
            first = np.ravel(np.asarray(options["StartPoint"], dtype=float))
            if first.size != count:
                raise ValueError(f"StartPoint needs {count} values: {', '.join(model.coefficients)}")
            starts = [first]
        elif model.start is not None:
            starts = [np.asarray(model.start(x, y, root), dtype=float)]
        else:  # an equation says nothing about the size of its coefficients
            patterns = [np.ones(count), np.full(count, 0.1), -np.ones(count)]
            starts = patterns + list(np.random.default_rng(0).uniform(-1, 1, (12, count)) * [
                [3.0 ** (k % 4)] for k in range(12)])
        tolerance = max(float(options.get("TolFun", 1e-10)), 1e-15)
        best, evaluations = None, 0
        limit = int(options.get("MaxFunEvals", 0)) or max(600, 200 * count)
        wide = upper > lower
        for first in starts:
            first = np.clip(first, np.where(np.isfinite(lower), lower, -1e300), np.where(np.isfinite(upper), upper, 1e300))
            if np.any(~wide):
                free = np.flatnonzero(wide)

                def partial(part, base=first, free=free):
                    full = base.copy()
                    full[free] = part
                    return full
            else:
                free = np.arange(count)

                def partial(part):
                    return part
            try:
                found = least_squares(lambda v: residual(partial(v)), first[free], bounds=(lower[free], upper[free]),
                                      ftol=tolerance, xtol=1e-12, gtol=1e-12, x_scale="jac", max_nfev=limit)
            except (ValueError, np.linalg.LinAlgError):
                continue
            evaluations += found.nfev
            if best is None or found.cost < best[0]:
                best = found.cost, partial(found.x), found.status, found.message
            if model.start is None and found.cost <= 1e-12 * np.sum(w * y ** 2):
                break
        if best is None:
            raise ValueError("The model has no finite values at the starting point; supply StartPoint")
        _, values, flag, message = best
    robust = str(options.get("Robust", "off")).casefold()
    if robust not in ("off", "on", "bisquare", "lar"):
        raise ValueError("Robust must be 'Off', 'Bisquare' or 'LAR'")
    weight = root
    if robust != "off":
        for _ in range(30):
            error = np.abs(residual(values))
            size = np.median(error) / 0.6745 or 1e-12
            share = np.where(error < 4.685 * size, (1 - (error / (4.685 * size)) ** 2) ** 2, 0) if robust != "lar" \
                else 1 / np.maximum(error / size, 1e-3)
            weight = root * np.sqrt(share)
            previous = values
            if model.linear:
                values = np.linalg.lstsq(design * weight[:, None], y * weight, rcond=None)[0]
            else:
                values = least_squares(residual, np.clip(values, lower, upper), args=(weight,),
                                       bounds=(np.where(wide, lower, lower - 1e-12), np.where(wide, upper, upper + 1e-12)),
                                       x_scale="jac").x
            if np.allclose(values, previous, rtol=1e-8, atol=1e-12):
                break
    curve = FitCurve(model, values, None, center, scale, np.nan, len(y) - count, fixed)
    derivative = jacobian(curve, *points)
    weighted = derivative * weight[:, None]
    try:
        curve.unscaled_covariance = np.linalg.pinv(weighted.T @ weighted)
    except np.linalg.LinAlgError:
        curve.unscaled_covariance = np.full((count, count), np.nan)
    error = y - np.ravel(model.evaluate((*values, *fixed), *points))
    return curve, error, derivative, weight ** 2, {
        "iterations": evaluations, "funcCount": evaluations, "exitflag": int(flag > 0), "message": str(message),
        "algorithm": "linear least squares" if model.linear else "trust region"}


def _interpolate(model, x, y, w, options, center, scale):
    from scipy.interpolate import CubicSpline, PchipInterpolator, interp1d, make_smoothing_spline

    sites, inverse = np.unique(x, return_inverse=True)
    mass = np.bincount(inverse, weights=w)
    means = np.bincount(inverse, weights=w * y) / mass
    if sites.size < 2:
        raise ValueError("At least two different sites are required")
    kind = model.evaluate
    free = 0
    if kind == "spline":
        shape = CubicSpline(sites, means) if sites.size > 2 else interp1d(sites, means, fill_value="extrapolate")
    elif kind == "pchip":
        shape = PchipInterpolator(sites, means, extrapolate=True)
    elif kind == "smooth":
        if "SmoothingParam" in options:
            from .curve_fitting import csaps, fnval

            form = csaps(sites, means, float(options["SmoothingParam"]), None, mass)
            shape = (lambda v: np.ravel(fnval(form, v)))
        elif sites.size >= 5:
            shape = make_smoothing_spline(sites, means, mass)
        else:
            shape = CubicSpline(sites, means)
        free = max(0, len(y) // 2)
    else:
        shape = interp1d(sites, means, kind=kind, bounds_error=False, fill_value="extrapolate")
    curve = FitCurve(model, np.zeros(0), None, center, scale, np.nan, free, shape=shape)
    return curve, y - shape(x), np.zeros((len(y), 0)), w, {"iterations": 1, "exitflag": 1, "algorithm": model.name}
