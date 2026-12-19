"""Digital filter objects designed from frequency specifications."""

import numpy as np

from .text_chars_m26 import CharArray, char_text


class DigitalFilter:
    """A filter for filter, filtfilt, freqz, grpdelay and impz."""

    _digital_filter = True

    def __init__(self, response, rate, b, a, sections=None):
        self.FrequencyResponse, self.SampleRate = response[:-3], float(rate)
        self.ImpulseResponse = response[-3:]
        self.Numerator, self.Denominator = np.atleast_2d(b), np.atleast_2d(a)
        self._sections = sections

    @property
    def Coefficients(self):
        return self.Numerator if self._sections is None else self._sections

    @property
    def FilterOrder(self):
        return float(max(self.Numerator.size, self.Denominator.size) - 1)

    def apply(self, x, *, both=False):
        """Filter a signal along its first non-singleton dimension, optionally forward and backward."""
        from .signal import filter as run
        from .signal_filters import filtfilt

        if self._sections is None:
            return filtfilt(self.Numerator, 1, x) if both else run(self.Numerator, 1, x)
        from scipy.signal import sosfilt, sosfiltfilt

        values = np.asarray(x, dtype=complex if np.iscomplexobj(x) else float)
        axis = next((k for k, n in enumerate(values.shape) if n != 1), 0)
        if values.ndim == 0:
            values = values.reshape(1)
        return (sosfiltfilt if both else sosfilt)(self._sections, values, axis=axis)

    def __repr__(self):
        unit = "" if self.SampleRate == 2 else f", {self.SampleRate:g} Hz"
        return f"DigitalFilter({self.FrequencyResponse}{self.ImpulseResponse}, order {self.FilterOrder:g}{unit})"


_RESPONSES = {f"{band}{kind}" for band in ("lowpass", "highpass", "bandpass", "bandstop") for kind in ("fir", "iir")}
_BTYPES = {"lowpass": "low", "highpass": "high", "bandpass": "bandpass", "bandstop": "bandstop"}
_KEYS = ("FilterOrder", "CutoffFrequency", "HalfPowerFrequency", "PassbandFrequency", "StopbandFrequency",
         "PassbandRipple", "StopbandAttenuation", "SampleRate", "DesignMethod", "Window", "MatchExactly", "ScalePassband")


def designfilt(response, *pairs, **options):
    """Design a digital filter from a response name and its specifications, and return a filter object.

    Responses are lowpass, highpass, bandpass and bandstop followed by fir or iir, such as 'lowpassiir'.
    Frequencies are in hertz with SampleRate, otherwise relative to half the sample rate. Band filters number
    their edges, as in CutoffFrequency1 and CutoffFrequency2.

    FIR filters take FilterOrder with CutoffFrequency (window design), or PassbandFrequency and
    StopbandFrequency with FilterOrder (equal ripple) or with PassbandRipple and StopbandAttenuation
    (smallest Kaiser design). IIR filters take FilterOrder with HalfPowerFrequency, with PassbandFrequency
    and PassbandRipple, or with StopbandFrequency and StopbandAttenuation, or all four limits without an
    order; DesignMethod selects 'butter', 'cheby1', 'cheby2' or 'ellip'.

    Use the object as filter(d, x), filtfilt(d, x) or freqz(d).

    Example: d = designfilt('lowpassiir', FilterOrder=4, HalfPowerFrequency=40, SampleRate=1000); d.Coefficients
    """
    def text(value):
        return char_text(value) if isinstance(value, CharArray) else value

    response = str(text(response)).casefold()
    if response not in _RESPONSES:
        raise ValueError("Supported responses: " + ", ".join(sorted(_RESPONSES)))
    if len(pairs) % 2:
        raise ValueError("Specifications come in pairs of name and value")
    given = {str(text(k)): text(v) for k, v in zip(pairs[::2], pairs[1::2])} | options
    values = {}
    for name, value in given.items():
        base = name[:-1] if name[-1:] in "12" else name
        key = next((k for k in _KEYS if k.casefold() == base.casefold()), None)
        if key is None:
            raise ValueError(f"Unknown specification {name}")
        values[key + name[len(base):]] = value
    rate = float(np.asarray(values.pop("SampleRate", 2)).reshape(-1)[0])
    if not rate > 0:
        raise ValueError("SampleRate must be positive")
    band, kind = response[:-3], response[-3:]
    double = band.startswith("band")

    def edges(name):
        names = [f"{name}1", f"{name}2"] if double else [name]
        if not any(n in values for n in names):
            return None
        if not all(n in values for n in names):
            raise ValueError(f"Supply {' and '.join(names)}")
        result = np.array([float(np.asarray(values[n]).reshape(-1)[0]) for n in names]) * 2 / rate
        if np.any((result <= 0) | (result >= 1)) or np.any(np.diff(result) <= 0):
            raise ValueError("Frequencies must increase and lie between zero and half the sample rate")
        return result

    def level(name, default=None):
        found = [float(np.asarray(values[n]).reshape(-1)[0]) for n in (name, f"{name}1", f"{name}2") if n in values]
        if not found:
            return default
        if min(found) <= 0:
            raise ValueError(f"{name} must be positive")
        return min(found) if name == "PassbandRipple" else max(found)

    order = values.get("FilterOrder")
    if order is not None:
        order = int(np.asarray(order).reshape(-1)[0])
        if not 1 <= order <= 5000:
            raise ValueError("FilterOrder must be a positive integer")
    cutoff, half, passing, stopping = (edges(n) for n in (
        "CutoffFrequency", "HalfPowerFrequency", "PassbandFrequency", "StopbandFrequency"))
    ripple, loss = level("PassbandRipple"), level("StopbandAttenuation")
    method = str(values.get("DesignMethod", "")).casefold()
    if kind == "fir":
        b = _design_fir(band, order, cutoff if cutoff is not None else half, passing, stopping, ripple, loss,
                        values.get("Window"))
        return DigitalFilter(response, rate, b, [1.0])
    return _design_iir(response, rate, _BTYPES[band], order, half if half is not None else cutoff, passing, stopping,
                       ripple, loss, method, double)


def _design_fir(band, order, cutoff, passing, stopping, ripple, loss, window):
    from scipy.signal import kaiserord, remez

    from .signal_filters import fir1

    if cutoff is not None and order is not None:
        wanted = {"lowpass": "low", "highpass": "high", "bandpass": "bandpass", "bandstop": "stop"}[band]
        weights = None
        if window is not None:
            even = order + (order % 2 and band in ("highpass", "bandstop"))
            weights = _window(window, even + 1)
            order = even
        return fir1(order, cutoff if cutoff.size > 1 else cutoff[0], wanted, weights)
    if passing is None or stopping is None:
        raise ValueError("FIR design needs FilterOrder and CutoffFrequency, or PassbandFrequency and StopbandFrequency")
    ordered = {"lowpass": lambda: passing[0] < stopping[0], "highpass": lambda: stopping[0] < passing[0],
               "bandpass": lambda: stopping[0] < passing[0] < passing[1] < stopping[1],
               "bandstop": lambda: passing[0] < stopping[0] < stopping[1] < passing[1]}[band]()
    if not ordered:
        raise ValueError("The passband and stopband frequencies overlap")
    limits = np.sort(np.concatenate((passing, stopping)))
    if order is not None:
        if band in ("highpass", "bandstop") and order % 2:
            order += 1
        desired = {"lowpass": [1, 0], "highpass": [0, 1], "bandpass": [0, 1, 0], "bandstop": [1, 0, 1]}[band]
        return remez(order + 1, np.concatenate(([0], limits, [1])), desired, fs=2, maxiter=100)
    width = min(limits[1] - limits[0], limits[-1] - limits[-2])
    ripple, loss = ripple or 1.0, loss or 60.0
    allowed = min((10 ** (ripple / 20) - 1) / (10 ** (ripple / 20) + 1), 10 ** (-loss / 20))
    count, beta = kaiserord(max(-20 * np.log10(allowed), 8.0), width)
    count += 1 - count % 2
    middle = (limits[::2] + limits[1::2]) / 2
    from scipy.signal import firwin

    return firwin(count, middle, window=("kaiser", beta), pass_zero=band in ("lowpass", "bandstop"), fs=2)


def _window(window, count):
    if isinstance(window, str):
        from scipy.signal import get_window

        name = {"hann": "hann", "hamming": "hamming", "blackman": "blackman", "rectwin": "boxcar",
                "bartlett": "bartlett", "flattopwin": "flattop", "blackmanharris": "blackmanharris"}.get(window)
        if name is None:
            raise ValueError(f"Unknown window {window!r}")
        return get_window(name, count, fftbins=False)
    values = np.ravel(np.asarray(window, dtype=float))
    if values.size != count:
        raise ValueError("The window needs one value per coefficient")
    return values


def _design_iir(response, rate, btype, order, half, passing, stopping, ripple, loss, method, double):
    from scipy import signal

    if method and method not in ("butter", "cheby1", "cheby2", "ellip"):
        raise ValueError("DesignMethod must be 'butter', 'cheby1', 'cheby2' or 'ellip'")

    def pick(values):
        return values if double else values[0]

    if order is not None:
        if double and order % 2:
            raise ValueError("Band filters need an even FilterOrder")
        n = order // 2 if double else order
        if half is not None:
            arguments = signal.butter, (n, pick(half))
        elif passing is not None and ripple is not None and loss is not None:
            arguments = signal.ellip, (n, ripple, loss, pick(passing))
        elif passing is not None:
            arguments = signal.cheby1, (n, ripple or 1.0, pick(passing))
        elif stopping is not None:
            arguments = signal.cheby2, (n, loss or 60.0, pick(stopping))
        else:
            raise ValueError("IIR design needs a frequency specification")
    else:
        if passing is None or stopping is None:
            raise ValueError("Supply FilterOrder, or PassbandFrequency and StopbandFrequency")
        limits = pick(passing), pick(stopping), ripple or 1.0, loss or 60.0
        method = method or "butter"
        n, natural = {"butter": signal.buttord, "cheby1": signal.cheb1ord, "cheby2": signal.cheb2ord,
                      "ellip": signal.ellipord}[method](*limits)
        arguments = getattr(signal, method), {"butter": (n, natural), "cheby1": (n, limits[2], natural),
                                              "cheby2": (n, limits[3], natural),
                                              "ellip": (n, limits[2], limits[3], natural)}[method]
    design, values = arguments
    b, a = design(*values, btype=btype)
    return DigitalFilter(response, rate, b, a, design(*values, btype=btype, output="sos"))


def filter_design_m41_functions():
    return (designfilt,)
