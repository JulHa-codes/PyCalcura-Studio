"""Initial value problems with options, extra parameters, events and mass matrices."""

import numpy as np

from .numeric_odes_m27 import _ivp_options, _matching, _solution, _state, _times, odeset


METHODS = {"ode45": "RK45", "ode23": "RK23", "ode15s": "BDF", "ode23s": "Radau", "ode23t": "BDF", "ode23tb": "Radau",
           "ode113": "DOP853", "ode78": "DOP853", "ode89": "DOP853"}


def _parts(value):
    """Event values, stop flags and directions of one event function call."""
    values = value if isinstance(value, (tuple, list)) and len(value) == 3 else (value, 1, 0)
    level = np.ravel(np.asarray(values[0], dtype=float))
    stops, direction = (np.ravel(np.asarray(v, dtype=float)) for v in values[1:])
    return level, np.resize(stops, level.size), np.resize(direction if direction.size else [0], level.size)


def solve(name, odefun, tspan, y0, options=None, parameters=(), *, nargout=2, refine=None, call_events=None,
          column=False):
    """Solve y' = f(t, y, parameters...) and return (t, y), a solution structure, or also the events.

    ``column`` passes the state as a column. ``call_events`` calls the event function with three outputs.
    """
    from scipy.integrate import solve_ivp

    settings = odeset({} if options is None else options)
    times = _times(tspan)
    initial = _state(y0, "initial state", complex_ok=True)
    present = (lambda y: y.reshape(-1, 1) if y.size > 1 else y[0]) if column else (lambda y: y)
    mass = settings.get("Mass")
    if mass is not None:
        if callable(mass):
            raise ValueError("The mass matrix must be constant")
        mass = np.linalg.inv(np.atleast_2d(np.asarray(mass, dtype=float)))

    def derivative(t, y):
        rate = np.ravel(np.asarray(odefun(t, present(y), *parameters)), order="F")
        return _matching(rate if mass is None else mass @ rate, initial, "derivative")

    start, stop = times[[0, -1]]
    config = _ivp_options(settings, initial.size, abs(stop - start))
    events, flags = None, None
    detector = settings.get("Events")
    if detector is not None:
        if not callable(detector):
            raise TypeError("Events must be a function")
        evaluate = call_events or (lambda f, *a: f(*a))

        def sample(t, y):
            return _parts(evaluate(detector, t, present(y), *parameters))

        _, flags, directions = sample(start, initial)

        def event(k):
            function = lambda t, y: sample(t, y)[0][k]
            function.terminal, function.direction = bool(flags[k]), float(directions[k])
            return function

        events = [event(k) for k in range(flags.size)]
    result = solve_ivp(derivative, (start, stop), initial, method=METHODS[name], dense_output=True, events=events,
                       **config)
    if not result.success:
        raise RuntimeError(f"{name} stopped early: {result.message}")
    t, y = result.t, result.y
    if nargout == 1:
        rates = np.column_stack([derivative(time, value) for time, value in zip(t, y.T)])
        return _solution(name, t, y, rates)
    factor = settings.get("Refine") or refine or 1
    if times.size > 2:
        forward = stop > start
        kept = times[times <= t[-1]] if forward else times[times >= t[-1]]
        if kept.size < times.size and kept[-1] != t[-1]:
            kept = np.append(kept, t[-1])
        t, y = kept, result.sol(kept)
    elif factor > 1:
        fractions = np.arange(1, int(factor) + 1) / int(factor)
        steps = t[:-1, None] + np.diff(t)[:, None] * fractions
        steps[:, -1] = t[1:]
        fine = np.concatenate([t[:1], steps.ravel()])
        values = result.sol(fine)
        values[:, ::int(factor)] = y
        t, y = fine, values
    if nargout <= 2:
        return t.reshape(-1, 1), y.T
    found = sorted(((time, k + 1, state) for k in range(len(events or ()))
                    for time, state in zip(result.t_events[k], result.y_events[k])), key=lambda e: e[0])
    when = np.array([[e[0]] for e in found]).reshape(-1, 1)
    which = np.array([[float(e[1])] for e in found]).reshape(-1, 1)
    states = np.array([e[2] for e in found]).reshape(-1, initial.size)
    return (t.reshape(-1, 1), y.T, when, states, which)[:nargout]
