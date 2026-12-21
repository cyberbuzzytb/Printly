# Third-party notices

Printly uses the following freely available third-party software:

## PDFium

- `bblanchon.PDFium.Win32` native PDFium binaries, version 157.0.8100, by Benoît Blanchon (Apache License 2.0; PDFium itself is BSD-3-Clause/Apache-2.0).
- Native binaries and license: [bblanchon/pdfium-binaries](https://github.com/bblanchon/pdfium-binaries)
- License text: [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0)

`pdfium.dll` is shipped next to `PrintlyService.exe`. Printly calls it through its own declarations; no wrapper library is redistributed.

## Microsoft .NET

- .NET runtime libraries and `Microsoft.Extensions.Hosting.WindowsServices` (MIT License), compiled into the executables.

These licenses are compatible with the GNU GPL v3. All other Printly code and the Printly icon are Copyright © 2026 MiniTools.Team and licensed under the GNU General Public License version 3 in `LICENSE`.
