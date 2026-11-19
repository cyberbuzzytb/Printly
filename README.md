# Printly

Free, open-source AirPrint for Windows. Share Windows printer queues with iPhone and iPad over your local network. Documents stay on your PC and local network; no account, subscription, or cloud printing service.

## Install

Download **Printly-0.2.0-Setup.exe** from this repository's Releases and run it. Setup installs for your Windows account in `%LOCALAPPDATA%\Programs\Printly`, adds Start menu shortcuts, and offers a desktop shortcut and startup at sign-in. Windows asks for administrator permission once to add local-subnet firewall rules. Upgrades use the same application path.

Choose printers to share in Printly. Keep the PC awake and on the same network as your iPhone or iPad. Open the iOS print menu and select your shared printer.

Closing the window keeps Printly running in the system tray by default. Double-click the tray icon to reopen it; use **Quit Printly** in its menu to exit. Background sharing runs in your signed-in Windows session, not before sign-in. You can change this behavior in the app.

## Customize

- Light, Dark, or System appearance, with Violet, Ocean, Mint, or Rose accents.
- Per-printer paper size and Draft, Normal, or High print quality.
- Select a printer for default color mode, single/double-sided printing, and copies.
- Paper, color, and duplex choices reflect the Windows driver's capabilities. An explicit iPhone job choice overrides defaults.
- Start with Windows, share on launch, and keep running when closed are separate settings.
- Printer defaults are saved in `%LOCALAPPDATA%\Printly\settings.json`; Windows printer defaults are not modified.

## Firewall and uninstall

Setup registers TCP 631, 8631, 8632 and 18631 and UDP 5353, restricted to the installed executable and local subnet. Normal app startup does not request elevation. If permission was declined during setup, **Allow local printing** completes the setup. Portable copies use their own path and may need that one-time action.

Uninstall using Windows Settings or the **Uninstall Printly** Start menu shortcut. Uninstall requests permission to remove firewall rules, then removes the app, startup entry and shortcuts. Saved printer preferences are retained. Setup requires portable Printly instances to be quit before installing.

## Build

Requires Windows x64 and the .NET 9 SDK. NuGet restore needs internet access. All runtime dependencies and build tools used by this project are free.

```powershell
dotnet build Printly/Printly.csproj -c Release
dotnet run --project tests/Printly.ProtocolChecks -c Release
./scripts/build-installer.ps1
```

The installer script publishes the self-contained app and embeds it in the independently implemented WPF setup executable. No installer compiler is required. Outputs go to `publish/`, which is excluded from Git. The setup project's payload name currently targets version 0.2.0; update it when changing the release version.

## Protocols and formats

Bonjour/mDNS advertises `_ipp._tcp` and its AirPrint universal subtype. IPP listens on TCP 631, falling back to 8631, 8632, then 18631. HTTP supports Content-Length and chunked uploads, including 100-continue. Documents supported: Apple Raster/URF, PDF, JPEG and PNG. Jobs are rendered and sent through Windows XPS and the installed printer driver.

Printly intentionally advertises the bridge as IPP idle/ready; the UI shows Windows queue status. This does not make an offline physical device available. Ink supply reporting is not implemented. Job results mean Windows accepted the document, not that paper physically exited the printer. Current safety limits include 256 MB per upload, 50 PDF pages and 50 million decoded pixels. Some advanced IPP media options are not implemented.

Protocol metadata diagnostics rotate at 2 MB in `%LOCALAPPDATA%\Printly\protocol.log`. Document bodies are not logged. Logs are local and can include network addresses and printer/job identifiers. There is no telemetry upload.

## Research and licensing

The MIT license covers Printly's original source and icon. See [third-party notices](THIRD-PARTY-NOTICES.md) for PDFium dependencies and [research findings](docs/research/oprint-findings.md) for interoperability work using official REA. O'Print binaries, proprietary code/assets, local captures and analysis databases are excluded from this repository and releases.

Selection and printing were confirmed on an iPhone with an HP Ink Tank 310 series. Protocol checks cover IPP encoding, URF capabilities, saved defaults and job acknowledgement. Theme/tray/installer UI verification depends on Computer Use access. Additional physical testing is needed for quality, duplex and background startup across supported drivers.
