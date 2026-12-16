# Third-party notices

PyCalcura Studio's own code is licensed under the BSD 3-Clause License (see
[`LICENSE`](LICENSE)). The source tree contains no third-party code. The
distributions built from it (the desktop app and the headless package) also
contain the Python runtime and the Python packages pinned in `uv.lock`. Each of
these components keeps its own license.

The notices and the license texts are kept per platform:

| Folder | Contents |
| --- | --- |
| [`third-party/common/`](third-party/common/) | Python packages whose license texts are the same on every platform. [`NOTICES.md`](third-party/common/NOTICES.md) lists all pinned packages. |
| [`third-party/macos/`](third-party/macos/) | The macOS Python runtime (CPython and the libraries linked into it) and the packages whose macOS wheels ship native libraries (NumPy, SciPy, Pillow). See [`NOTICES.md`](third-party/macos/NOTICES.md). |
| [`third-party/macos/app/`](third-party/macos/app/) | Components that only the directly distributed macOS app contains: the Sparkle update framework. The Mac App Store edition and the headless package do not include them. |
| [`third-party/windows/`](third-party/windows/) | The Windows Python runtime (CPython, OpenSSL, Tcl/Tk and the other DLLs of the runtime) and the packages whose Windows wheels ship native libraries (NumPy, SciPy, Pillow). See [`NOTICES.md`](third-party/windows/NOTICES.md). |
| [`third-party/windows/app/`](third-party/windows/app/) | Components that only the Windows app contains, one folder per NuGet package: the .NET runtime, the Windows App SDK, WebView2, the Windows SDK projection, WinUIEdit with Scintilla and Lexilla, and NetSparkle. The headless package does not include them. |

A build merges `common` with its platform folder. It writes
`THIRD-PARTY-NOTICES.md` from both `NOTICES.md` files and copies the license
texts into the `Third-Party` folder of the distribution. The builds also
compare the license files of the installed wheels (on Windows also of the NuGet
packages) with these folders and stop when a package is missing or its text
changed; on Windows a text with CRLF line ends counts as the same text. Further
platforms get a folder of their own next to `macos` and `windows`.
