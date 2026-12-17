## Windows

The Windows app (folder `PyCalcura Studio`, installed by the setup program or
unpacked from the ZIP) and the headless Windows package contain the following
platform-specific components. The license texts are in `Third-Party` next to
`PyCalcuraStudio.exe` or next to the headless launcher.

### Python runtime

| Component | Version | License | License text |
| --- | --- | --- | --- |
| CPython (python-build-standalone distribution) | 3.13.18 | PSF License 2.0; additional conditions for the Microsoft Distributable Code | `Third-Party/CPython.txt` |
| Software incorporated in CPython (Mersenne Twister, expat 2.9.0, libmpdec, cfuhash, SipHash, mimalloc, HACL* and others) | – | BSD, MIT and similar | `Third-Party/runtime/CPython-incorporated-software.txt` |
| OpenSSL (`python\DLLs\libcrypto-3-x64.dll`, `libssl-3-x64.dll`) | 3.5.9 | Apache License 2.0 | `Third-Party/runtime/OpenSSL.txt` |
| bzip2 / libbzip2, statically linked into `_bz2.pyd` | 1.0.8 | bzip2 license (BSD-style) | `Third-Party/runtime/bzip2.txt`, `Third-Party/CPython.txt` |
| liblzma (XZ Utils), statically linked into `_lzma.pyd` | 5.x | 0BSD | `Third-Party/runtime/xz-liblzma.txt` |
| libffi (`python\DLLs\libffi-8.dll`) | 3.x | MIT | `Third-Party/runtime/libffi.txt` |
| mpdecimal / libmpdec, statically linked into `_decimal.pyd` | 4.0.0 | BSD 2-Clause | `Third-Party/runtime/mpdecimal.txt` |
| SQLite (`python\DLLs\sqlite3.dll`) | 3.53.1 | Public domain | `Third-Party/runtime/SQLite.txt` |
| zlib (`python\DLLs\zlib1.dll`) | 1.3.1 | zlib License | `Third-Party/runtime/zlib.txt` |
| Tcl/Tk (`python\DLLs\tcl86t.dll`, `tk86t.dll`, `python\tcl`) | 8.6.15 | Tcl/Tk license (BSD-style) | `Third-Party/runtime/Tcl-Tk.txt`, `Third-Party/CPython.txt` |
| Microsoft Visual C++ runtime (`python\vcruntime140.dll`, `vcruntime140_1.dll`) | 14.x | Microsoft Distributable Code | `Third-Party/CPython.txt` |

The Tix library of the standalone distribution is removed, because Python 3.13
no longer contains `tkinter.tix`.

### Native libraries inside the Windows wheels

- **NumPy** and **SciPy** ship OpenBLAS with LAPACK
  (`numpy.libs\libscipy_openblas64_-*.dll`, `scipy.libs\libscipy_openblas-*.dll`,
  BSD 3-Clause). The GCC runtime library (libgfortran, libgcc) is statically
  linked into these DLLs under GPL-3.0-or-later with the GCC Runtime Library
  Exception 3.1. NumPy also ships the Microsoft Visual C++ runtime
  `numpy.libs\msvcp140-*.dll` (Microsoft Distributable Code). The texts are in
  `Third-Party/numpy-2.5.4/` and `Third-Party/scipy-1.18.1/LICENSE.txt`.
- **Pillow** ships libjpeg-turbo, libpng, libtiff, libwebp, OpenJPEG, Little
  CMS, FreeType, HarfBuzz, Brotli, libavif, zlib-ng and liblzma, statically
  linked into its extension modules. The texts are in
  `Third-Party/pillow-13.0.0/LICENSE`.

The Windows wheels contain no LGPL code (no libquadmath).

Required acknowledgements:

- Portions of this software are copyright © The FreeType Project
  (https://freetype.org). All rights reserved. FreeType is used under the
  FreeType License (FTL).
- This software is based in part on the work of the Independent JPEG Group.

### Application (not in the headless package)

The desktop app is a self-contained .NET application with WinUI 3. Only the
app contains these components; their texts are in `Third-Party/app/`, one
folder per NuGet package.

| Component | Version | License | License text |
| --- | --- | --- | --- |
| .NET runtime (Microsoft.NETCore.App.Runtime.win-x64) | 10.0.16 | MIT; bundled components under their own licenses | `Third-Party/app/Microsoft.NETCore.App.Runtime.win-x64-10.0.16/` |
| Windows App SDK (Base, Foundation, InteractiveExperiences, WinUI) | 2.7.2 | Microsoft Software License Terms (Windows App SDK) | `Third-Party/app/Microsoft.WindowsAppSDK.*-2.7.2/` |
| WebView2 SDK (dependency of WinUI) | 1.0.3719.77 | BSD 3-Clause-style license of Microsoft | `Third-Party/app/Microsoft.Web.WebView2-1.0.3719.77/` |
| Windows SDK projection for .NET (Microsoft.Windows.SDK.NET.dll) | 10.0.19041.57 | Microsoft Software License Terms (Windows SDK) | `Third-Party/app/Microsoft.Windows.SDK.NET.Ref-10.0.19041.57/README.txt` |
| C#/WinRT runtime (WinRT.Runtime.dll) | 2.2.0 | MIT | `Third-Party/app/Microsoft.Windows.SDK.NET.Ref-10.0.19041.57/CsWinRT-LICENSE` |
| WinUIEdit (code editor control) | 0.0.5-prerelease | HPND-style permission notice | `Third-Party/app/WinUIEdit-0.0.5-prerelease/LICENSE` |
| Scintilla (in WinUIEdit) | 5.6.3 | Scintilla license (HPND-style) | `Third-Party/app/WinUIEdit-0.0.5-prerelease/Scintilla-5.6.3-License.txt` |
| Lexilla (in WinUIEdit) | 5.5.0 | Scintilla license (HPND-style) | `Third-Party/app/WinUIEdit-0.0.5-prerelease/Lexilla-5.5.0-License.txt` |

### Update checks

The app checks for updates with NetSparkle. The headless package does not
contain it.

| Component | Version | License | License text |
| --- | --- | --- | --- |
| NetSparkleUpdater.SparkleUpdater | 3.1.0 | MIT | `Third-Party/app/NetSparkleUpdater.SparkleUpdater-3.1.0/LICENSE.md` |
| NetSparkleUpdater.Chaos.NaCl (Ed25519) | 0.9.4 | MIT | `Third-Party/app/NetSparkleUpdater.Chaos.NaCl-0.9.4/LICENSE.md` |

The NetSparkle package contains no license file; its text is taken from the
upstream repository at the commit the package names.
