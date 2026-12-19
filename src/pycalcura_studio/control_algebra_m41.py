"""Operators, named coefficients and text form of transfer functions and state-space models."""

import numpy as np


def _number(value):
    array = np.asarray(value)
    return array.size == 1 and array.dtype.kind in "biufc"


def _polynomial(coefficients, variable="s"):
    """Text of a polynomial from descending coefficients."""
    terms = []
    order = len(coefficients) - 1
    for k, value in enumerate(coefficients):
        power = order - k
        if value == 0 and len(coefficients) > 1:
            continue
        if isinstance(value, complex):
            text, negative = f"({value:.4g})", False
        else:
            text, negative = f"{abs(value):.4g}", value < 0
        unit = "" if power == 0 else variable if power == 1 else f"{variable}^{power}"
        if unit:
            text = unit if text == "1" else f"{text} {unit}"
        terms.append((" - " if negative else " + ") + text if terms else ("-" if negative else "") + text)
    return "".join(terms) or "0"


class ModelAlgebra:
    """``+ - * / **`` between models and scalar gains."""

    __slots__ = ()
    __array_ufunc__ = None  # NumPy scalars on the left leave the operation to the model
    _model_algebra = True

    def _both_transfer(self, other):
        from .control import TransferFunction

        return isinstance(self, TransferFunction) and (isinstance(other, TransferFunction) or _number(other))

    def _accepts(self, other):
        return hasattr(type(other), "_model_algebra") or np.asarray(other).dtype.kind in "biufc"

    @staticmethod
    def _gain(value, model):
        """A scalar or gain matrix as a model of the same kind."""
        from .control import TransferFunction, tf
        from .linear_systems import ss

        if hasattr(type(value), "_model_algebra"):
            return value
        if isinstance(model, TransferFunction) and np.size(value) == 1:
            return tf(np.asarray(value).reshape(-1)[0].item())
        matrix = np.asarray(value)
        if matrix.size == 1 and model.D.shape != (1, 1):
            matrix = np.full(model.D.shape, matrix.reshape(-1)[0])
        return ss(np.atleast_2d(matrix))

    def __add__(self, other):
        from .system_design import parallel

        return parallel(self, self._gain(other, self)) if self._accepts(other) else NotImplemented

    __radd__ = __add__

    def __neg__(self):
        return self * -1

    def __pos__(self):
        return self

    def __sub__(self, other):
        if not self._accepts(other):
            return NotImplemented
        return self + (-other if hasattr(type(other), "_model_algebra") else -np.asarray(other))

    def __rsub__(self, other):
        return -self + other

    def __mul__(self, other):
        from .system_design import series

        return series(self._gain(other, self) if np.size(other) == 1 and not hasattr(type(other), "_model_algebra")
                      and not self._single() else self._channels(other, inputs=True), self) \
            if self._accepts(other) else NotImplemented

    def __rmul__(self, other):
        from .system_design import series

        return series(self, self._channels(other, inputs=False)) if self._accepts(other) else NotImplemented

    def _single(self):
        from .control import TransferFunction

        return isinstance(self, TransferFunction) or self.D.shape == (1, 1)

    def _channels(self, other, *, inputs):
        """A scalar factor as one equal gain per channel."""
        if hasattr(type(other), "_model_algebra") or self._single() or np.size(other) != 1:
            return self._gain(other, self)
        from .linear_systems import ss

        return ss(np.eye(self.D.shape[1 if inputs else 0]) * np.asarray(other).reshape(-1)[0])

    def inverse(self):
        """The model whose product with this one is the identity."""
        from .control import TransferFunction, tf
        from .linear_systems import ss

        if isinstance(self, TransferFunction):
            if not np.any(self.numerator):
                raise ZeroDivisionError("The zero model has no inverse")
            return tf(self.denominator, self.numerator)
        try:
            d = np.linalg.inv(self.D)
        except np.linalg.LinAlgError:
            raise ValueError("A state-space model needs an invertible D matrix for division") from None
        return ss(self.A - self.B @ d @ self.C, self.B @ d, -d @ self.C, d, self.Ts)

    def __truediv__(self, other):
        if hasattr(type(other), "_model_algebra"):
            return self * other.inverse()
        return self * (1 / np.asarray(other)) if self._accepts(other) else NotImplemented

    def __rtruediv__(self, other):
        return self.inverse() * other if self._accepts(other) else NotImplemented

    def __pow__(self, exponent):
        if not _number(exponent) or float(np.asarray(exponent).reshape(-1)[0]) % 1:
            raise ValueError("Powers of models need an integer exponent")
        count = int(np.asarray(exponent).reshape(-1)[0])
        base = self if count >= 0 else self.inverse()
        result = self._gain(1, self) if self._single() else None
        for _ in range(abs(count)):
            result = base if result is None else result * base
        if result is None:
            raise ValueError("The zeroth power needs a model with one input and one output")
        return result

    # named coefficients --------------------------------------------------

    def _coefficients(self, position):
        from .container_types_m26 import CellArray
        from .system_design import tfdata

        return CellArray((1, 1), [tfdata(self, "v")[position]])

    num = property(lambda self: self._coefficients(0))
    den = property(lambda self: self._coefficients(1))
    Numerator = num
    Denominator = den


class TransferText:
    """Text form of a transfer function as a fraction of polynomials."""

    __slots__ = ()
    Ts = property(lambda self: 0.0)

    def __str__(self):
        top, bottom = _polynomial(self.numerator), _polynomial(self.denominator)
        if bottom == "1":
            return f"  {top}"
        width = max(len(top), len(bottom))
        return f"  {top.center(width).rstrip()}\n  {'-' * width}\n  {bottom.center(width).rstrip()}\n\n" \
               "Continuous-time transfer function."


class StateText:
    """Text form of a state-space model with its four matrices."""

    __slots__ = ()

    def __str__(self):
        parts = [f"  {name} =\n{np.array2string(getattr(self, name), precision=4, suppress_small=True, prefix='    ')}"
                 for name in "ABCD"]
        kind = "Continuous-time state-space model." if not self.Ts else \
            f"Discrete-time state-space model with sample time {self.Ts:g} s."
        return "\n\n".join(parts) + "\n\n" + kind
