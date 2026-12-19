"""Sound files and playback, archives, image file information and structures in JSON or XML files."""

import glob
import os
import platform
import shutil
import struct
import subprocess
import tempfile
import threading
import zipfile

import numpy as np

from .container_types_m26 import CellArray, StructArray, _make_struct
from .core_values_m27 import _text_scalar
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char


def _path(value, label="File name"):
    return os.path.expanduser(_text_scalar(value, label))


def _rate(value):
    rate = float(np.asarray(value).reshape(-1)[0]) if np.size(value) == 1 else np.nan
    if not np.isfinite(rate) or rate <= 0:
        raise ValueError("The sample rate must be a positive number")
    return rate


# ---------------------------------------------------------------- sound files

def _wave_header(path):
    """Format fields and the position of the samples of a WAVE file."""
    size = os.path.getsize(path)
    with open(path, "rb") as stream:
        head = stream.read(12)
        if len(head) < 12 or head[:4] != b"RIFF" or head[8:12] != b"WAVE":
            raise ValueError("Only WAVE sound files (.wav) can be read")
        result = {}
        while True:
            chunk = stream.read(8)
            if len(chunk) < 8:
                break
            name, length = chunk[:4], struct.unpack("<I", chunk[4:])[0]
            start = stream.tell()
            if name == b"fmt ":
                data = stream.read(min(length, 40))
                kind, channels, rate, _, _, bits = struct.unpack("<HHIIHH", data[:16])
                if kind == 0xFFFE and len(data) >= 26:
                    kind = struct.unpack("<H", data[24:26])[0]
                result.update(kind=kind, channels=channels, rate=rate, bits=bits)
            elif name == b"data":
                result.update(start=start, length=min(length, size - start))
                if "kind" in result:
                    break
            stream.seek(start + length + length % 2)
    if not {"kind", "start"} <= result.keys() or not result["channels"]:
        raise ValueError("The sound file is damaged")
    if (result["kind"], result["bits"]) not in ((1, 8), (1, 16), (1, 24), (1, 32), (3, 32), (3, 64)):
        raise ValueError("Compressed sound files are not supported")
    result["frames"] = result["length"] // (result["channels"] * result["bits"] // 8)
    return result


def audioread(filename, samples=None, dataType="double", *, nargout=2):
    """Read a WAVE file: one column per channel between -1 and 1, and the sample rate.

    samples limits reading to [first, last], counted from one. 'native' keeps the stored number type.

    Example: f = tempname() + '.wav'; audiowrite(f, sin(linspace(0, 100, 800)), 8000); y, fs = audioread(f)
    """
    if isinstance(samples, (str, CharArray)):
        samples, dataType = None, samples
    native = _text_scalar(dataType, "Data type")
    if native not in ("double", "native"):
        raise ValueError("The data type must be 'double' or 'native'")
    path = _path(filename)
    info = _wave_header(path)
    first, last = 1, info["frames"]
    if samples is not None and np.size(samples):
        first, last = (float(v) for v in np.ravel(samples))
        last = info["frames"] if np.isinf(last) else int(last)
        first = int(first)
        if not 1 <= first <= last <= info["frames"]:
            raise ValueError("The sample range lies outside the file")
    width, channels, bits = info["bits"] // 8, info["channels"], info["bits"]
    with open(path, "rb") as stream:
        stream.seek(info["start"] + (first - 1) * width * channels)
        raw = stream.read((last - first + 1) * width * channels)
    if info["kind"] == 3:
        data = np.frombuffer(raw, dtype=f"<f{width}")
        values = data if native == "native" else data.astype(float)
    elif bits == 24:
        parts = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3).astype(np.int32)
        data = parts[:, 0] << 8 | parts[:, 1] << 16 | parts[:, 2] << 24
        values = data if native == "native" else data / 2.0 ** 31
    else:
        data = np.frombuffer(raw, dtype={8: "<u1", 16: "<i2", 32: "<i4"}[bits])
        values = data if native == "native" else (data / 128.0 - 1 if bits == 8 else data / 2.0 ** (bits - 1))
    return _outputs(nargout, np.array(values.reshape(-1, channels)), float(info["rate"]))


def _encoded(y, bits):
    data = np.asarray(y)
    if data.ndim > 2 or data.dtype.kind not in "biuf" or not data.size:
        raise ValueError("Sound must be a real matrix with one column per channel")
    if data.ndim < 2 or data.shape[0] == 1:
        data = data.reshape(-1, 1)
    if data.shape[1] > 256:
        raise ValueError("Sound must have one column per channel")
    if data.dtype.kind in "iu" and data.dtype.itemsize in (1, 2, 4):
        native = {"uint8": 8, "int16": 16, "int32": 32}.get(data.dtype.name)
        if native is None:
            raise TypeError("Integer sound must be uint8, int16 or int32")
        return data.astype(f"<{data.dtype.kind}{data.dtype.itemsize}").tobytes(), data.shape[1], native, 1
    values = data.astype(float)
    if not np.isfinite(values).all():
        raise ValueError("Sound must contain finite values")
    if bits in (32, 64) and bits != 32:
        return values.astype("<f8").tobytes(), data.shape[1], 64, 3
    if bits == 32:
        return values.astype("<f4").tobytes(), data.shape[1], 32, 3
    if np.max(np.abs(values), initial=0) > 1:
        print("Warning: sound values beyond -1 and 1 were clipped")
    values = np.clip(values, -1, 1)
    if bits == 8:
        return np.clip(np.round(values * 128 + 128), 0, 255).astype("<u1").tobytes(), data.shape[1], 8, 1
    if bits == 24:
        scaled = np.clip(np.round(values * 2 ** 23), -2 ** 23, 2 ** 23 - 1).astype("<i4")
        return scaled.reshape(-1, 1).view(np.uint8).reshape(-1, 4)[:, :3].tobytes(), data.shape[1], 24, 1
    return np.clip(np.round(values * 2 ** 15), -2 ** 15, 2 ** 15 - 1).astype("<i2").tobytes(), data.shape[1], 16, 1


def audiowrite(filename, y, Fs, *, BitsPerSample=16):
    """Write sound to a WAVE file with one column per channel.

    Values between -1 and 1 are stored with 8, 16 or 24 bits, or as 32 or 64 bit floating-point numbers.

    Example: f = tempname() + '.wav'; audiowrite(f, sin(linspace(0, 100, 800)), 8000)
    """
    path = _path(filename)
    if os.path.splitext(path)[1].casefold() != ".wav":
        raise ValueError("Sound is written as WAVE file; use the extension .wav")
    bits = int(np.asarray(BitsPerSample).reshape(-1)[0])
    if bits not in (8, 16, 24, 32, 64):
        raise ValueError("BitsPerSample must be 8, 16, 24, 32 or 64")
    raw, channels, bits, kind = _encoded(y, bits)
    rate = int(round(_rate(Fs)))
    block = channels * bits // 8
    body = b"WAVEfmt " + struct.pack("<IHHIIHH", 16, kind, channels, rate, rate * block, block, bits)
    body += b"data" + struct.pack("<I", len(raw)) + raw + b"\0" * (len(raw) % 2)
    with open(path, "wb") as stream:
        stream.write(b"RIFF" + struct.pack("<I", len(body)) + body)


def audioinfo(filename):
    """Describe a WAVE file: channels, sample rate, number of samples, duration and bits.

    Example: f = tempname() + '.wav'; audiowrite(f, sin(linspace(0, 100, 800)), 8000); audioinfo(f)
    """
    path = _path(filename)
    info = _wave_header(path)
    method = "Uncompressed" if info["kind"] == 1 else "Floating point"
    return _make_struct((1, 1), ("Filename", "CompressionMethod", "NumChannels", "SampleRate", "TotalSamples",
                                 "Duration", "Title", "Comment", "Artist", "BitsPerSample"),
                        [(char(os.path.abspath(path)), char(method), float(info["channels"]), float(info["rate"]),
                          float(info["frames"]), info["frames"] / info["rate"], np.zeros((0, 0)), np.zeros((0, 0)),
                          np.zeros((0, 0)), float(info["bits"]))])


def _play(path):
    """Start playback of a WAVE file and delete it afterwards."""
    system = platform.system()
    if os.environ.get("PYCALCURA_STUDIO_SILENT"):
        os.unlink(path)
        return
    if system == "Windows":
        import winsound

        def run():
            winsound.PlaySound(path, winsound.SND_FILENAME)
            os.unlink(path)
    else:
        player = next((p for p in (["afplay"] if system == "Darwin" else ["paplay", "aplay", "play"])
                       if shutil.which(p)), None)
        if player is None:
            os.unlink(path)
            print("Warning: no program for sound playback was found")
            return
        process = subprocess.Popen([player, path], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                   stderr=subprocess.DEVNULL)

        def run():
            process.wait()
            os.unlink(path)
    threading.Thread(target=run, daemon=True, name="pycalcura-studio-sound").start()


def sound(y, Fs=8192, nBits=16):
    """Play sound in the background; values lie between -1 and 1, with one column per channel.

    The environment variable PYCALCURA_STUDIO_SILENT turns playback off.

    Example: sound(0.1 * sin(2 * pi() * 440 * linspace(0, 0.1, 800)), 8000)
    """
    rate = _rate(Fs)
    descriptor, path = tempfile.mkstemp(prefix="pycalcura-studio-", suffix=".wav")
    os.close(descriptor)
    try:
        audiowrite(path, np.clip(np.asarray(y, dtype=float), -1, 1), rate, BitsPerSample=nBits)
    except Exception:
        os.unlink(path)
        raise
    _play(path)


def soundsc(y, Fs=8192, nBits=16, limits=None):
    """Play sound that is scaled to the full volume range.

    Example: soundsc(sin(linspace(0, 300, 800)) / 50, 8000)
    """
    if limits is None and np.size(nBits) == 2:
        nBits, limits = 16, nBits
    data = np.asarray(y, dtype=float)
    low, high = (data.min(), data.max()) if limits is None else np.ravel(limits)
    scaled = (2 * data - (low + high)) / (high - low) if high > low else np.zeros_like(data)
    sound(scaled, Fs, nBits)


# ---------------------------------------------------------------- text files and archives

def writelines(lines, filename, *, LineEnding="\n", WriteMode="overwrite"):
    """Write texts to a file, one per line.

    Example: f = tempname() + '.txt'; writelines(['one', 'two'], f)
    """
    from .text_m41 import _texts

    mode = str(WriteMode).casefold()
    if mode not in ("overwrite", "append"):
        raise ValueError("WriteMode must be 'overwrite' or 'append'")
    ending = _text_scalar(LineEnding, "Line ending").replace("\\r", "\r").replace("\\n", "\n")
    with open(_path(filename), "w" if mode == "overwrite" else "a", encoding="utf-8", newline="") as stream:
        stream.writelines(line + ending for line in _texts(lines, "Lines"))


def _names(value):
    from .text_m41 import _texts

    return _texts(value, "File names")


def _name_cells(names):
    return CellArray((1, len(names)), [char(n) for n in names])


def zip(*arguments, strict=False):
    """Pack files into an archive: zip('name.zip', files, folder); files may be folders or wildcard patterns.

    Returns the stored names. With other values than an archive name first, Python's built-in zip is used.

    Example: f = tempname(); writelines('a', f + '.txt'); zip(f + '.zip', f + '.txt')
    """
    import builtins

    first = arguments[0] if arguments else None
    archive_call = len(arguments) in (2, 3) and (
        isinstance(first, CharArray) or isinstance(first, str) and first.casefold().endswith(".zip"))
    if not archive_call:
        return builtins.zip(*arguments, strict=strict)
    zipfilename, filenames, *rest = arguments
    rootfolder = rest[0] if rest else None
    target = _path(zipfilename)
    if not os.path.splitext(target)[1]:
        target += ".zip"
    root = _path(rootfolder, "Folder") if rootfolder is not None else None
    stored = []
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
        for name in _names(filenames):
            pattern = os.path.join(root, name) if root else os.path.expanduser(name)
            matches = sorted(glob.glob(pattern)) if any(c in pattern for c in "*?[") else [pattern]
            if not matches or not os.path.exists(matches[0]):
                raise FileNotFoundError(f"No file matches {name!r}")
            for match in matches:
                files = [match] if os.path.isfile(match) else [
                    os.path.join(folder, file) for folder, _, files in os.walk(match) for file in sorted(files)]
                for file in files:
                    if os.path.abspath(file) == os.path.abspath(target):
                        continue
                    base = root or ("" if not os.path.isabs(file) else os.path.dirname(os.path.abspath(match)))
                    label = os.path.relpath(file, base or ".")
                    if label.startswith(".."):
                        label = os.path.basename(file)
                    archive.write(file, label)
                    stored.append(label)
    return _name_cells(stored)


def unzip(zipfilename, outputfolder=".", password=None):
    """Unpack a ZIP archive into a folder and return the names of the files.

    Example: f = tempname(); writelines('a', f + '.txt'); zip(f + '.zip', f + '.txt'); unzip(f + '.zip', f)
    """
    source = _path(zipfilename)
    if not os.path.exists(source) and not os.path.splitext(source)[1]:
        source += ".zip"
    folder = os.path.abspath(_path(outputfolder, "Folder"))
    secret = _text_scalar(password, "Password").encode() if password is not None else None
    names = []
    with zipfile.ZipFile(source) as archive:
        for item in archive.infolist():
            target = os.path.abspath(os.path.join(folder, item.filename))
            if os.path.commonpath((folder, target)) != folder:
                raise ValueError(f"The archive entry {item.filename!r} lies outside the folder")
        os.makedirs(folder, exist_ok=True)
        for item in archive.infolist():
            archive.extract(item, folder, pwd=secret)
            if not item.is_dir():
                names.append(os.path.join(_path(outputfolder, "Folder"), item.filename))
    return _name_cells(names)


# ---------------------------------------------------------------- images

def imfinfo(filename):
    """Describe an image file: size, format, bit depth and color type.

    Example: f = tempname() + '.png'; imwrite(zeros(4, 5), f); imfinfo(f)
    """
    from datetime import datetime

    from .file_io_m33 import _pillow
    from .system_m40 import _stamp

    path = _path(filename)
    with _pillow().open(path) as image:
        width, height = image.size
        mode, kind, dpi = image.mode, (image.format or "").casefold(), image.info.get("dpi")
    bits = {"1": 1, "L": 8, "P": 8, "LA": 16, "RGB": 24, "RGBA": 32, "CMYK": 32}.get(mode, 16)
    colors = {"1": "grayscale", "L": "grayscale", "LA": "grayscale", "P": "indexed"}.get(
        mode, "truecolor" if mode in ("RGB", "RGBA", "CMYK") else "grayscale")
    fields = {"Filename": char(os.path.abspath(path)),
              "FileModDate": char(_stamp(datetime.fromtimestamp(os.path.getmtime(path)))),
              "FileSize": float(os.path.getsize(path)), "Format": char({"jpeg": "jpg"}.get(kind, kind)),
              "Width": float(width), "Height": float(height), "BitDepth": float(bits), "ColorType": char(colors),
              "XResolution": float(dpi[0]) if dpi else np.zeros((0, 0)),
              "YResolution": float(dpi[1]) if dpi else np.zeros((0, 0))}
    return _make_struct((1, 1), tuple(fields), [tuple(fields.values())])


def frame2im(frame, *, nargout=1):
    """The image of a captured figure, and its colormap as second output.

    Example: im = frame2im(im2frame(zeros(4, 5, 3, 'uint8')))
    """
    record = frame._records.ravel(order="F")[0] if isinstance(frame, StructArray) and frame.size else frame
    if not isinstance(record, dict) or "cdata" not in record:
        raise TypeError("Supply a frame made by getframe or im2frame")
    return _outputs(nargout, record["cdata"], record.get("colormap", np.zeros((0, 0))))


def im2frame(image, colormap=None):
    """Turn an image into a frame with the fields cdata and colormap.

    Example: frame = im2frame(zeros(4, 5, 3, 'uint8'))
    """
    data = np.asarray(image)
    if data.ndim not in (2, 3):
        raise ValueError("The image must have two or three dimensions")
    if data.dtype.kind == "f":
        data = np.round(np.clip(data, 0, 1) * 255).astype(np.uint8)
    return _make_struct((1, 1), ("cdata", "colormap"), [(data, np.zeros((0, 0)) if colormap is None else colormap)])


# ---------------------------------------------------------------- structures in files

def writestruct(S, filename, *, FileType="auto", PrettyPrint=True):
    """Write a structure to a JSON or XML file; the extension selects the format.

    Example: f = tempname() + '.json'; writestruct(struct('a', 1), f)
    """
    path = _path(filename)
    kind = _structure_kind(path, FileType)
    if kind == "json":
        from .json_m40 import jsonencode

        text = jsonencode(S, PrettyPrint=bool(PrettyPrint))
        with open(path, "w", encoding="utf-8") as stream:
            stream.write(text if isinstance(text, str) else _text_scalar(text, "JSON text"))
        return
    from xml.etree import ElementTree

    root = ElementTree.Element("struct")
    _to_xml(root, S)
    ElementTree.indent(root)
    ElementTree.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)


def readstruct(filename, *, FileType="auto"):
    """Read a JSON or XML file into a structure.

    Example: f = tempname() + '.json'; writestruct(struct('a', 1), f); readstruct(f)
    """
    path = _path(filename)
    if _structure_kind(path, FileType) == "json":
        from .json_m40 import jsondecode

        with open(path, encoding="utf-8-sig") as stream:
            return jsondecode(stream.read())
    from xml.etree import ElementTree

    return _from_xml(ElementTree.parse(path).getroot())


def _structure_kind(path, kind):
    kind = str(kind).casefold()
    if kind == "auto":
        kind = os.path.splitext(path)[1][1:].casefold()
    if kind not in ("json", "xml"):
        raise ValueError("Structures are stored as .json or .xml files")
    return kind


def _to_xml(node, value):
    from xml.etree import ElementTree

    records = [value] if isinstance(value, dict) else list(value._records.ravel(order="F"))
    if len(records) != 1:
        raise ValueError("Write one structure; nested structure arrays become repeated elements")
    for name, item in records[0].items():
        parts = [item]
        if isinstance(item, StructArray) and item.size != 1:
            parts = [StructArray(item.fields, CellArray((1, 1), [r])) for r in item._records.ravel(order="F")]
        elif isinstance(item, CellArray):
            parts = list(item.ravel(order="F"))
        for part in parts:
            child = ElementTree.SubElement(node, name)
            if isinstance(part, (StructArray, dict)):
                _to_xml(child, part)
            elif isinstance(part, (str, CharArray)):
                child.text = _text_scalar(part, "Text")
            else:
                child.text = " ".join(f"{float(v):.17g}" for v in np.ravel(np.asarray(part, dtype=float), order="F"))


def _from_xml(node):
    if not len(node):
        text = (node.text or "").strip()
        try:
            numbers = [float(part) for part in text.split()]
        except ValueError:
            return char(text)
        return char(text) if not numbers else numbers[0] if len(numbers) == 1 else np.array([numbers])
    groups = {}
    for name, value in node.attrib.items():
        groups.setdefault(name + "Attribute", []).append(char(value))
    for child in node:
        groups.setdefault(child.tag.rpartition("}")[2], []).append(_from_xml(child))
    values = {}
    for name, items in groups.items():
        if len(items) == 1:
            values[name] = items[0]
        elif all(isinstance(i, StructArray) and i.fields == items[0].fields for i in items):
            values[name] = StructArray(items[0].fields, CellArray(
                (1, len(items)), [i._records.ravel()[0] for i in items]))
        elif all(isinstance(i, float) for i in items):
            values[name] = np.array([items])
        else:
            values[name] = CellArray((1, len(items)), items)
    return _make_struct((1, 1), tuple(values), [tuple(values.values())])


def media_m41_functions():
    return (audioread, audiowrite, audioinfo, sound, soundsc)


def files_m41_functions():
    return (writelines, zip, unzip, imfinfo, writestruct, readstruct)


def frame_m41_functions():
    return (frame2im, im2frame)
