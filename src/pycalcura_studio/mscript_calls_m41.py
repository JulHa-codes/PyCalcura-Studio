"""Call forms of imported scripts that differ from the Python commands: positional options, extra
parameters, optional outputs and seeds given as text."""

import inspect

import numpy as np

from .container_types_m26 import CellArray, StructArray
from .mscript_runtime import _is_empty_matrix, _struct_from, _text, call, outputs
from .ode_solvers_m41 import METHODS, solve
from .text_chars_m26 import CharArray, char


def _options(value):
    """An options structure as a dictionary without empty fields."""
    if value is None or _is_empty_matrix(value):
        return {}
    if isinstance(value, StructArray):
        value = _struct_from(value)._records.ravel(order="F")[0] if value.size else {}
    if not isinstance(value, dict):
        raise TypeError("Options must be a structure made by optimset, optimoptions or odeset")
    return {k: v for k, v in value.items() if v is not None and not _is_empty_matrix(v)}


def _given(value):
    return None if value is None or _is_empty_matrix(value) else value


_TOLERANCES = ("TolX", "StepTolerance", "XTol")
_VALUE_TOLERANCES = ("TolFun", "FunctionTolerance", "OptimalityTolerance")
_ITERATIONS = ("MaxIter", "MaxIterations")
_EVALUATIONS = ("MaxFunEvals", "MaxFunctionEvaluations")


def _pick(options, *names):
    for name in names:
        value = options.get(name)
        if value is not None and _text(value) is None and np.size(value) == 1:
            return float(np.asarray(value).reshape(-1)[0])
    return None


def _keywords(options, **names):
    """Keyword arguments from options; ``names`` maps a keyword to the option names for it."""
    result = {}
    for keyword, candidates in names.items():
        value = _pick(options, *candidates)
        if value is not None and np.isfinite(value) and value > 0:
            result[keyword] = int(value) if "max" in keyword else value
    return result


def _counted(function, *parameters):
    """The function with extra parameters and a call count; only its first output is used."""
    count = [0]

    def evaluate(*values):
        count[0] += 1
        return call(function, *values, *parameters)

    return evaluate, count


def _report(algorithm, count):
    fields = {"iterations": float(count), "funcCount": float(count), "algorithm": char(algorithm), "message": char("")}
    return StructArray(tuple(fields), CellArray((1, 1), [fields]))


def _scalar_solver(function, nargout, arguments, bounds, algorithm):
    """fzero, fminbnd and fminsearch: value, exit flag and report are added here."""
    fun, *rest = arguments
    points, rest = rest[:bounds], rest[bounds:]
    options = _options(rest[0]) if rest else {}
    evaluate, count = _counted(fun, *rest[1:])
    name = function.__name__
    if name == "fminsearch":
        keywords = _keywords(options, x_tol=_TOLERANCES, f_tol=_VALUE_TOLERANCES, max_iterations=_ITERATIONS,
                             max_evaluations=_EVALUATIONS)
    elif name == "fzero":
        keywords = _keywords(options, tol=_TOLERANCES, max_iterations=_ITERATIONS)
    else:
        keywords = _keywords(options, tol=_TOLERANCES, max_evaluations=_EVALUATIONS)
    x = function(evaluate, *points, **keywords)
    if nargout <= 1:
        return x
    used = count[0]
    return (x, evaluate(x), 1.0, _report(algorithm, used))[:nargout]


def _optimizer(function, nargout, arguments, position, keywords, offset=1, constraint=None):
    """Solvers whose options follow ``position`` positional arguments."""
    values = list(arguments)
    fixed, rest = values[:position], values[position:]
    options = _options(rest[0]) if rest else {}
    if offset:
        fixed[0], _ = _counted(fixed[0], *rest[1:])
    if constraint is not None and len(fixed) > constraint and _given(fixed[constraint]) is not None:
        check = fixed[constraint]
        fixed[constraint] = lambda x: tuple(
            np.zeros(0) if v is None else np.ravel(np.asarray(v)) for v in call(check, x, *rest[1:], nargout=2))
    fixed = [fixed[0], *(_given(v) for v in fixed[1:])] if fixed else fixed
    result = function(*fixed, nargout=max(nargout, 2), **_keywords(options, **keywords))
    result = tuple(_structure(v) if isinstance(v, dict) else v for v in result)
    if nargout <= 1:
        return result[0]
    return outputs(result, nargout)


def _structure(value):
    fields = {k: np.zeros((0, 0)) if v is None else char(v) if isinstance(v, str) else v for k, v in value.items()}
    return StructArray(tuple(fields), CellArray((1, 1), [fields]))


_COMMON = {"tol": (*_VALUE_TOLERANCES, *_TOLERANCES), "max_iterations": _ITERATIONS}
_RESIDUAL = {"tol": (*_VALUE_TOLERANCES, *_TOLERANCES), "max_evaluations": _EVALUATIONS}


def _ode(function, nargout, arguments):
    odefun, span, start, *rest = arguments
    options = _options(rest[0]) if rest else {}
    ignored = ("Stats", "OutputFcn", "Vectorized", "Jacobian", "NormControl", "BDF", "MaxOrder", "OutputSel")
    options = {k: v for k, v in options.items() if k not in ignored}
    return solve(function.__name__, odefun, np.ravel(span), np.ravel(np.asarray(start), order="F"), options,
                 tuple(rest[1:]), nargout=nargout, refine=4 if function.__name__ == "ode45" else None, column=True,
                 call_events=lambda f, *a: call(f, *a, nargout=3))


def _random(function, nargout, arguments):
    first = _text(arguments[0]) if arguments else None
    if first in ("seed", "state", "twister"):
        if len(arguments) > 1:
            from .random_m25 import rng

            rng(int(abs(np.asarray(arguments[1]).reshape(-1)[0])) % 2**32)
            return None
        return 0.0
    arguments = list(arguments)
    keywords = {}
    if len(arguments) > 1 and _text(arguments[-2]) == "like":
        keywords["like"] = arguments[-1]
        arguments = arguments[:-2]
    return function(*[_text(a) if _text(a) is not None else a for a in arguments], **keywords)


def _genetic(function, nargout, arguments):
    fun, count, *rest = arguments
    rest += [None] * (9 - len(rest))
    a, b, aeq, beq, lower, upper, constraint, integers, _ = rest[:9]
    if any(_given(v) is not None for v in (a, b, aeq, beq, constraint)):
        raise ValueError("ga supports bounds and integer variables, but no other constraints")
    evaluate, _ = _counted(fun)
    integers = _given(integers) if not isinstance(integers, (dict, StructArray)) else None
    return function(evaluate, count, lb=_given(lower), ub=_given(upper),
                    intcon=() if integers is None else np.ravel(integers), nargout=max(nargout, 1))


def _rearrange(function, nargout, arguments):
    """Rearrange characters, texts, cells and structures through their positions."""
    from .mscript_runtime import index

    value, *rest = arguments
    rest = [a.item() if isinstance(a, np.ndarray) and a.size == 1 else a for a in rest]
    if isinstance(value, str):
        texts = np.array([[value]], dtype=object)
    elif isinstance(value, np.ndarray) and (value.dtype.kind in "OUmM" or isinstance(value, (CharArray, CellArray))):
        texts = value if value.ndim >= 2 else value.reshape(1, -1)
    elif isinstance(value, StructArray):
        texts = value
    else:
        return function(value, *rest)
    shape = np.shape(texts)
    positions = np.arange(1.0, np.prod(shape, dtype=int) + 1).reshape(shape, order="F")
    chosen = np.atleast_2d(function(positions, *rest))
    flat = texts.reshape(-1, order="F") if isinstance(texts, np.ndarray) and not isinstance(texts, CellArray) else None
    if flat is None:
        return index(texts, chosen)
    result = np.asarray(flat)[chosen.astype(int) - 1]
    return result.view(CharArray) if isinstance(texts, CharArray) else result


_ADAPTERS = {
    **dict.fromkeys(("repmat", "reshape", "fliplr", "flipud", "flip", "circshift", "rot90", "permute", "repelem"),
                    _rearrange),
    "fzero": lambda f, n, a: _scalar_solver(f, n, a, 1, "bisection, interpolation"),
    "fminsearch": lambda f, n, a: _scalar_solver(f, n, a, 1, "Nelder-Mead simplex direct search"),
    "fminbnd": lambda f, n, a: _scalar_solver(f, n, a, 2, "golden section search, parabolic interpolation"),
    "fsolve": lambda f, n, a: _optimizer(f, n, a, 2, _RESIDUAL),
    "fminunc": lambda f, n, a: _optimizer(f, n, a, 2, _COMMON),
    "fmincon": lambda f, n, a: _optimizer(f, n, a, 9, _COMMON, constraint=8),
    "lsqnonlin": lambda f, n, a: _optimizer(f, n, a, 4, _RESIDUAL),
    "lsqcurvefit": lambda f, n, a: _optimizer(f, n, a, 6, _RESIDUAL),
    "linprog": lambda f, n, a: _linear(f, n, a, 7),
    "quadprog": lambda f, n, a: _optimizer(f, n, a, 9, _COMMON, offset=0),
    "lsqlin": lambda f, n, a: _optimizer(f, n, a, 9, {"max_iterations": _ITERATIONS}, offset=0),
    "intlinprog": lambda f, n, a: _linear(f, n, a, 8),
    "ga": _genetic, "rand": _random, "randn": _random,
    **{name: _ode for name in METHODS},
}


def _linear(function, nargout, arguments, position):
    values = list(arguments)
    if len(values) > position + 1 and _text(values[position]) is None and not isinstance(
            values[position], (dict, StructArray)):
        del values[position]  # an old call form has a starting point before the options
    return _optimizer(function, nargout, values, position, {"max_iterations": _ITERATIONS}, offset=0)


def _grid(function, nargout, arguments):
    if len(arguments) == 1 and nargout == 3:
        arguments = arguments * 3
    return outputs(function(*arguments), nargout)


def _regions(function, nargout, arguments):
    """Measurements as a structure array with one column."""
    values = [_text(a) if _text(a) is not None else a for a in arguments]
    records = function(*values)
    records = [{k: np.atleast_2d(v) if isinstance(v, np.ndarray) else v for k, v in r.items()} for r in records]
    fields = tuple(records[0]) if records else ("Area", "Centroid", "BoundingBox")
    return StructArray(fields, CellArray((len(records), 1), records))


_ADAPTERS.update(meshgrid=_grid, regionprops=_regions, regionprops3=_regions)
ADAPTED = frozenset(_ADAPTERS)
# Outputs that a command returns without its return_... options; one for all others.
_BASE_OUTPUTS = {"spectrogram": 3, "lsim": 2, "initial": 2, "tfdata": 2, "ssdata": 4, "zpkdata": 3, "place": 1,
                 "cubicpolytraj": 3, "quinticpolytraj": 3, "trapveltraj": 4, "bsplinepolytraj": 3,
                 "melSpectrogram": 3, "swt": 1, "swt2": 1}


def adapt(function, nargout, *arguments):
    """Call a solver in the form of a script."""
    return _ADAPTERS[function.__name__](function, nargout, arguments)


def request(function, nargout, *arguments, **options):
    """Call a command whose further outputs are switched on by ``return_...`` options."""
    name = function.__name__
    flags = [p for p in inspect.signature(function).parameters if p.startswith("return_")]
    if name == "findpeaks":
        flags = ["return_locs"] if nargout == 2 else ["return_properties"]
        extra = flags
    else:
        extra = flags[:max(0, nargout - _BASE_OUTPUTS.get(name, 1))]
    result = function(*arguments, **options, **dict.fromkeys(extra, True))
    return outputs(result, nargout)
