# PyCalcura Studio

PyCalcura Studio is a desktop environment for scientific computing. Its editor,
console and workspace share one Python session. The same runtime also runs
without a display, from the command line or as an MCP server.

PyCalcura Studio is licensed under the BSD 3-Clause License (see [`LICENSE`](LICENSE)).

## Features

- **Editor, console and workspace** sharing one Python session, with a
  history, search paths, cell execution and a debugger.
- **More than 4,000 numerical commands** on top of NumPy, SciPy and SymPy:
  linear algebra, signal and image processing, statistics, control,
  optimization, finance, geometry, graphs, tables and symbolic math. Enter
  `help("sum")` for the signature and an example of a command.
- **Plots** with zoom, data tips, an inspector and export of the full data:
  lines, bars, histograms, pies, heat maps, vector fields, polar, surface,
  contour, pseudocolor and image plots, function plots, statistical and
  control charts, a second y-axis, light, math text and text annotations.
  Chart objects have properties that can be read and changed.
- **Block models** in XML: validation, fixed- and variable-step simulation,
  state charts, and export to C11, a Python module or an FMU.
- **GUI Builder** for windows that run as tkinter scripts.
- **Optimizer Studio** for curve fitting and constrained minimization, and
  **Network Lab** for training small neural networks. Both write runnable
  Python scripts.
- **Data exchange** with CSV and spreadsheet import, `.xlsx` output, Level 5
  MAT files, workspace files, JSON, images and GIF animations, WAVE sound, ZIP
  archives, numbered file channels (`fopen`, `fgetl`, `fread`, `textscan`),
  folder commands and dialogs, plus an importer that turns `.m` scripts and function files
  (control flow, functions, structs, cells, maps and tables) into editable Python.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/pycalcura_studio/` | Platform-independent Python core: numerical commands, session, worker, CLI, model engine and MCP server |
| `examples/` | Example scripts and block models |
| `macos/` | Native macOS app (Swift/AppKit), Xcode project and build scripts |
| `windows/` | Native Windows app (C#, WinUI 3) |
| `third-party/common/` | Notices and license texts of the Python packages, the same on every platform |
| `third-party/macos/` | Notices and license texts of the macOS runtime and of wheels with macOS-specific native libraries |
| `third-party/windows/` | Notices and license texts of the Windows runtime, of wheels with Windows-specific native libraries and of the Windows app's .NET components |
| `pyproject.toml`, `uv.lock` | Package metadata and the locked dependency set |

The Python core is shared by every platform. Each platform has a folder with its
app (`macos/`, `windows/`) and a folder with its notices (`third-party/macos/`,
`third-party/windows/`).

## Run from source

Requirements: Python 3.13 and [uv](https://docs.astral.sh/uv/) 0.13.6.

```sh
uv sync --locked
uv run pycalcura-studio run examples/signal.py
uv run pycalcura-studio repl
uv run pycalcura-studio help linsolve
```

Further commands:

| Command | Purpose |
| --- | --- |
| `pycalcura-studio run FILE [--cwd DIR]` | Run a Python script in a PyCalcura Studio session |
| `pycalcura-studio repl` | Open an interactive workspace |
| `pycalcura-studio help [TERM]` | Search the function handbook |
| `pycalcura-studio model validate\|simulate\|codegen\|convert\|blocks` | Work with XML block models |
| `pycalcura-studio import-m FILE [-o OUT]` | Translate an `.m` script into editable Python |
| `pycalcura-studio mcp` | Serve numerical and model tools over MCP (stdio) |
| `pycalcura-studio about` | Show the license and third-party notices |

Before it translates anything, the `.m` importer checks every function the
script calls. If PyCalcura Studio has no command of that name and the script does not
define it, or if the command exists but the importer cannot translate calls to
it yet, the import stops and lists each such function with its line numbers.

Run Python code only from sources you trust. Scripts run with your account's
file access.

## macOS app

The Swift sources of the macOS app are in `macos/Sources/PyCalcura-Studio`. Signed and
notarized builds are published as a DMG on the repository's GitHub Releases
page; the app checks for updates with [Sparkle](https://sparkle-project.org)
and reads its feed from the `appcast.xml` asset of the latest release. The
Xcode project and the build scripts are not part of this repository.

## Windows app

The C# and XAML sources of the Windows app (WinUI 3, Windows App SDK) are in
`windows/Sources/PyCalcura-Studio`. The app is self-contained: it brings the .NET
runtime, the Windows App SDK and its own Python runtime, and needs no
installation of Python or .NET. Builds are published on the repository's GitHub
Releases page as an installer (per user, no administrator rights), as a
portable ZIP and as a headless ZIP with the `pycalcura-studio` command line.
The app checks for updates with [NetSparkle](https://github.com/NetSparkleUpdater/NetSparkle)
and reads its feed from the `appcast-windows.xml` asset of the latest release.
The Windows app currently covers the IDE (editor, console, workspace, plots,
debugger, help, data and .m import); the block model editor, the GUI builder,
Optimizer Studio and Network Lab follow. The Visual Studio project, the build
scripts and the installer script are not part of this repository.

## Third-party software

The source tree contains no third-party code. Distributions bundle the Python
runtime and the packages pinned in `uv.lock`; the directly distributed macOS
app also bundles Sparkle, the Windows app the .NET runtime, the Windows App
SDK, WinUIEdit (Scintilla) and NetSparkle. Their notices and license texts
are in [`third-party/`](third-party/), grouped into `common` and one folder per
platform. [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) explains the
layout. The build copies the texts into every distribution and stops when an
installed package has no matching license text in the repository.

## License

BSD 3-Clause License. Copyright (c) 2026, Julian Hackh and the PyCalcura Studio
contributors.
