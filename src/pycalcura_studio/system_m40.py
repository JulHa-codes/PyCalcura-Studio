"""Folders, files, environment variables, shell commands and clock values."""

import glob
import os
import platform
import shutil
import subprocess
import sys
import time
from datetime import datetime

import numpy as np

from .container_types_m26 import _make_struct
from .core_values_m27 import _text_scalar
from .statistical_learning import _outputs
from .text_chars_m26 import CharArray, char, char_text


_MONTHS = ("Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")


def _path(value, label="Path"):
    return os.path.expanduser(_text_scalar(value, label))


def _serial_day(moment):
    """Serial day number counted from year 0 (day 1 is 1 January of year 0)."""
    midnight = moment.replace(hour=0, minute=0, second=0, microsecond=0)
    fraction = (moment - midnight).total_seconds() / 86400
    return moment.toordinal() + 366 + fraction


def _stamp(moment):
    return f"{moment.day:02d}-{_MONTHS[moment.month - 1]}-{moment.year:04d} {moment:%H:%M:%S}"


def _entry(path, name, folder=None):
    info = os.stat(path)
    moment = datetime.fromtimestamp(info.st_mtime)
    is_folder = os.path.isdir(path)
    location = folder if folder is not None else os.path.dirname(os.path.abspath(path))
    return (char(name), char(location), char(_stamp(moment)), 0.0 if is_folder else float(info.st_size),
            bool(is_folder), _serial_day(moment))


def _listing(name):
    target = os.path.expanduser(name)
    entries = []
    if any(c in target for c in "*?["):
        for path in sorted(glob.glob(target, recursive="**" in target)):
            entries.append(_entry(path, os.path.basename(path.rstrip(os.sep))))
    elif os.path.isdir(target):
        folder = os.path.abspath(target)
        entries.append(_entry(target, ".", folder))
        entries.append(_entry(os.path.join(target, os.pardir), "..", folder))
        for child in sorted(os.listdir(target)):
            entries.append(_entry(os.path.join(target, child), child, folder))
    elif os.path.exists(target):
        entries.append(_entry(target, os.path.basename(target)))
    return entries


def dir(name="."):
    """List a folder, a file or a wildcard pattern as a structure array.

    Fields: name, folder, date, bytes, isdir and datenum. A folder listing starts
    with the '.' and '..' entries; ** in a pattern searches subfolders. Any other
    argument lists the attributes of a Python object.

    Example: files = dir('*.csv')
    """
    if not isinstance(name, (str, CharArray)):
        import builtins

        return builtins.dir(name)
    entries = _listing(_text_scalar(name, "Name"))
    fields = ("name", "folder", "date", "bytes", "isdir", "datenum")
    return _make_struct((len(entries), 1), fields, entries)


def ls(name="."):
    """Return the names in a folder or matching a wildcard pattern as a character matrix, one per row.

    Example: ls('.')
    """
    names = [char_text(entry[0]) for entry in _listing(_text_scalar(name, "Name"))]
    names = [n for n in names if n not in (".", "..")]
    return char(*names) if names else char("")


def mkdir(parent, folder=None, *, nargout=1):
    """Create a folder and any missing parents; return a status, a message and a message identifier.

    An existing folder succeeds with a message.

    Example: folder = tempname(); mkdir(folder)
    """
    target = _path(parent) if folder is None else os.path.join(_path(parent), _path(folder, "Folder"))
    if os.path.isdir(target):
        return _outputs(nargout, True, char("Directory already exists."), char("mkdir:DirectoryExists"))
    try:
        os.makedirs(target)
    except OSError as error:
        if nargout == 1:
            raise OSError(f"Cannot create folder {target}: {error.strerror or error}") from None
        return _outputs(nargout, False, char(error.strerror or str(error)), char("mkdir:OSError"))
    return _outputs(nargout, True, char(""), char(""))


def rmdir(folder, option=None, *, nargout=1):
    """Remove an empty folder, or a folder with all its contents when the option is 's'.

    Returns a status, a message and a message identifier.

    Example: folder = tempname(); mkdir(folder); rmdir(folder, 's')
    """
    target = _path(folder, "Folder")
    recursive = option is not None and _text_scalar(option, "Option").casefold() == "s"
    try:
        if recursive:
            shutil.rmtree(target)
        else:
            os.rmdir(target)
    except OSError as error:
        if nargout == 1:
            raise OSError(f"Cannot remove folder {target}: {error.strerror or error}") from None
        return _outputs(nargout, False, char(error.strerror or str(error)), char("rmdir:OSError"))
    return _outputs(nargout, True, char(""), char(""))


def _sources(source):
    pattern = _path(source, "Source")
    matches = sorted(glob.glob(pattern)) if any(c in pattern for c in "*?[") else [pattern]
    if not matches or not all(os.path.exists(m) for m in matches):
        raise FileNotFoundError(f"No matching file or folder: {pattern}")
    return matches


def _transfer(action, source, destination, nargout, label):
    try:
        matches = _sources(source)
        target = _path(destination, "Destination")
        if len(matches) > 1 and not os.path.isdir(target):
            os.makedirs(target, exist_ok=True)
        for path in matches:
            action(path, target)
    except (OSError, shutil.Error) as error:
        if nargout == 1:
            raise OSError(f"{label} failed: {error}") from None
        return _outputs(nargout, False, char(str(error)), char(f"{label}:OSError"))
    return _outputs(nargout, True, char(""), char(""))


def _copy(path, target):
    if os.path.isdir(path):
        destination = target
        shutil.copytree(path, destination, dirs_exist_ok=True)
    elif os.path.isdir(target):
        shutil.copy2(path, os.path.join(target, os.path.basename(path)))
    else:
        shutil.copy2(path, target)


def _move(path, target):
    if os.path.isdir(target):
        shutil.move(path, os.path.join(target, os.path.basename(path)))
    else:
        shutil.move(path, target)


def copyfile(source, destination, mode=None, *, nargout=1):
    """Copy files or a folder's contents to a file or folder; wildcards copy several files.

    Returns a status, a message and a message identifier.

    Example: source = tempname(); fclose(fopen(source, 'w')); copyfile(source, tempname())
    """
    return _transfer(_copy, source, destination, nargout, "copyfile")


def movefile(source, destination, mode=None, *, nargout=1):
    """Move or rename files or folders; wildcards move several files into a folder.

    Returns a status, a message and a message identifier.

    Example: source = tempname(); fclose(fopen(source, 'w')); movefile(source, tempname())
    """
    return _transfer(_move, source, destination, nargout, "movefile")


def delete(*filenames):
    """Delete files by name or wildcard pattern; folders are not removed (use rmdir).

    Example: name = tempname(); fclose(fopen(name, 'w')); delete(name)
    """
    for name in filenames:
        pattern = _path(name, "File name")
        matches = sorted(glob.glob(pattern)) if any(c in pattern for c in "*?[") else [pattern]
        for path in matches:
            if os.path.isdir(path):
                raise IsADirectoryError(f"{path} is a folder; use rmdir")
            if not os.path.exists(path):
                if matches == [pattern]:
                    print(f"Warning: File '{pattern}' not found.")
                continue
            os.remove(path)


def getenv(name):
    """Return the value of an environment variable, or empty text when it is not set.

    Example: getenv('HOME')
    """
    return char(os.environ.get(_text_scalar(name, "Variable name"), ""))


def setenv(name, value=""):
    """Set an environment variable for this session and the commands it starts.

    Example: setenv('RUN_MODE', 'test')
    """
    key = _text_scalar(name, "Variable name")
    text = char_text(value) if isinstance(value, CharArray) else value
    if not isinstance(text, str):
        raise ValueError("The value must be text")
    os.environ[key] = text


def system(command, *options, nargout=1):
    """Run a command in the operating system shell; return its exit status and output.

    With one output the command output is shown in the console. Use nargout=2 (or
    two outputs) to capture it instead. The option '-echo' always shows it.

    Example: status = system('echo ready')
    """
    text = _text_scalar(command, "Command")
    echo = any(_text_scalar(option, "Option").casefold() == "-echo" for option in options)
    completed = subprocess.run(text, shell=True, capture_output=True, text=True, errors="replace")
    output = completed.stdout + completed.stderr
    if nargout < 2 or echo:
        print(output, end="")
    return _outputs(max(nargout, 1), float(completed.returncode), char(output))


def computer(*, nargout=1):
    """Return the platform code (MACA64, MACI64, PCWIN64, GLNXA64), the largest array size and the byte order.

    Example: computer()
    """
    machine = platform.machine().lower()
    arm = machine in ("arm64", "aarch64")
    if sys.platform == "darwin":
        code = "MACA64" if arm else "MACI64"
    elif sys.platform.startswith("win"):
        code = "PCWIN64"
    else:
        code = "GLNXA64"
    return _outputs(nargout, char(code), float(2 ** 48 - 1), char("L" if sys.byteorder == "little" else "B"))


def ispc():
    """Test whether the executing runtime is on Windows.

    Example: ispc()
    """
    return sys.platform.startswith("win")


def pathsep():
    """Return the separator between folders in a search path list (':' or ';').

    Example: pathsep()
    """
    return char(os.pathsep)


def version(*, nargout=1):
    """Return the version of PyCalcura Studio and its release date.

    Example: version()
    """
    from importlib.metadata import PackageNotFoundError, version as package_version

    try:
        number = package_version("pycalcura-studio")
    except PackageNotFoundError:
        number = "0.1.1"
    return _outputs(nargout, char(number), char(""))


def ver():
    """Show the versions of PyCalcura Studio, Python and the numerical libraries in use.

    Example: ver()
    """
    import matplotlib
    import scipy

    rows = [("PyCalcura Studio", char_text(version())), ("Python", platform.python_version()),
            ("NumPy", np.__version__), ("SciPy", scipy.__version__), ("Matplotlib", matplotlib.__version__)]
    try:
        import sympy
        rows.append(("SymPy", sympy.__version__))
    except ImportError:
        pass
    print(f"Operating system: {platform.platform()}")
    for name, number in rows:
        print(f"{name:<20} Version {number}")


def clock():
    """Return the current local date and time as [year, month, day, hour, minute, seconds].

    Example: c = clock()
    """
    now = datetime.now()
    return np.array([[now.year, now.month, now.day, now.hour, now.minute,
                      now.second + now.microsecond / 1e6]], dtype=float)


def date():
    """Return today's date as text in the form dd-mmm-yyyy.

    Example: date()
    """
    today = datetime.now()
    return char(f"{today.day:02d}-{_MONTHS[today.month - 1]}-{today.year:04d}")


def cputime():
    """Return the processor time used by this session in seconds.

    Example: t = cputime()
    """
    return time.process_time()


def tic():
    """Start the stopwatch for toc and return the start reference.

    Example: tic(); s = sum(linspace(0, 1, 1000)); toc()
    """
    from . import mscript_runtime

    mscript_runtime.tic()
    return None


def toc(start=None):
    """Show and return the seconds elapsed since tic (or since a reference given by tic).

    Example: tic(); toc()
    """
    from . import mscript_runtime

    return mscript_runtime.toc(start)


def system_m40_functions():
    return (dir, ls, mkdir, rmdir, copyfile, movefile, delete, getenv, setenv, system, computer, ispc,
            pathsep, version, ver, clock, date, cputime, tic, toc)


# Commands that touch the file system or the operating system; not offered to remote clients.
SYSTEM_COMMANDS = frozenset(("dir", "ls", "mkdir", "rmdir", "copyfile", "movefile", "delete", "getenv", "setenv",
                             "system"))
