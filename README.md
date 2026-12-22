<p align="center"><img src="assets/printly.svg" width="112" alt="Printly logo"></p>

# Printly

Free, open-source AirPrint server by MiniTools.Team. Turn any printer connected to your Windows PC, Linux PC, or Linux based machine into an AirPrint printer for iPhone, iPad and Android, with no apps or drivers needed on your phone.

Android phones can print to it too. Documents stay on your PC and local network: no account, subscription, or cloud printing service.

## Install

Download the latest **`Printly-<version>-Setup.exe`** from this repository's Releases and run it. Windows asks for administrator permission once, because Printly now installs as a background **Windows service**:

- Sharing starts when the PC boots, before anyone signs in, and the service restarts itself if it ever stops unexpectedly.
- The service runs as the low-privilege `LOCAL SERVICE` account and is installed in `C:\Program Files\Printly`.
- Setup adds firewall rules limited to your local subnet, a Start menu entry and (optionally) the tray icon for everyone who signs in.
- Upgrading from 0.2 removes the old per-user app and carries over your shared printers and defaults.

To install without any clicks, for example from a script, run `Printly-<version>-Setup.exe --silent` as administrator. It keeps your settings when it upgrades, exits with 0 when it worked, and writes what it did to `%ProgramData%\Printly\setup.log`. `"C:\Program Files\Printly\Uninstall.exe" --uninstall --silent` removes Printly the same way.

Keep the PC awake and on the same network as your iPhone or iPad, then open the iOS print menu and pick your printer.

## Tray icon and settings

The small Printly icon in the notification area gives quick controls: **Open settings**, **Start/Stop sharing**, a **Shared printers** list with on/off toggles, **Open print queue** (the Windows queue window for a printer), **Open saved PDFs**, **Refresh printers**, **Open log folder**, and **Exit** (closing the icon does not stop sharing). It shows a notification when a job prints or fails.

**Open settings** opens a page in your browser at `http://127.0.0.1:8639`. It is only reachable from this PC and needs the tray's one-time link. There you can:

- turn sharing and individual printers on or off;
- set per-printer defaults for paper size, color, one/two-sided, quality and copies (choices made on the phone win, unless you turn that off);
- decide what **phones can change** for each printer: paper size, quality, color, two-sided, copies and pages per sheet. Anything you untick always follows your setting;
- rename a printer and set its location as phones see them (for example "Kitchen printer"); renaming never breaks phones that already added it;
- print **2 or 4 pages on each side** of the sheet, chosen here for every phone or on the phone itself if its print screen offers it;
- print **always in black and white** to save color ink;
- add **custom paper sizes** in inches or centimeters, which phones can then pick. Some printer drivers refuse sizes they don't know. We haven't tested this on real paper yet: [please help us try it](https://github.com/cyberbuzzytb/Printly/issues/1);
- turn on the **scan page**, a web page your phone opens to scan with the PC's scanner and save a PDF or photo, with no app. On Windows someone must be signed in to the PC, because Windows doesn't let background services use scanners. It is off by default; while it is on, anyone on your network can use it. Scans stay in memory and are forgotten after 30 minutes;
- turn on **Save as PDF**, a printer that saves what you print from your phone into a folder on this PC (default `C:\Users\Public\Documents\Printly`; pick a OneDrive, Dropbox or Google Drive folder to sync it). It is off until you turn it on. Anyone with an account on the PC can open files in the default Public folder, so choose a private folder if that matters;
- turn on **two-sided by hand** (alpha: experimental, may not work with every printer yet) for printers that can't print both sides themselves: phones then offer two-sided printing. If the PC has the printer maker's driver with its own two-sided guide (HP's drivers show a flip picture and a Continue button, and some printers ask you to press their button), Printly prints two-sided jobs from your desktop so that guide appears on the PC, exactly like printing from a Windows app. Otherwise, or when nobody is signed in, Printly prints the fronts and waits until they are really out of the printer (it shows when the printer is offline or out of paper). Then it asks you to turn the stack over and press **Continue**: a flip page with a picture opens on the PC, and you can also continue from the tray menu, the settings page, or your phone. On an iPhone, open the address shown in the settings page (like `http://yourpc.local:631/flip`) once and add it to your Home Screen; the Continue button appears there when the fronts are done. There is no time limit: the job waits until you press Continue or Cancel. Two options fix the page order and direction for your printer;
- see recent prints and copy a problem report to paste into a bug report;
- select **Show technical details** for everything else: printer drivers, two-sided options, location, addresses, the CSV print history and the protocol log. The page opens with only the everyday settings, and remembers your choice.

Paper sizes, color and duplex options reflect what the Windows driver reports, plus any sizes you add. Settings live in `%ProgramData%\Printly\settings.json`; Windows printer defaults are not modified.

## Help test your printer

We only have a few printers to test with, so reports from yours help, even when everything works. In settings, under **Test your printer**, print a test page, then choose **Everything looks right** or **Something is wrong**. Printly fills in a report and opens it on GitHub, where you check it, add photos if you like, and press **Create**. Nothing is sent before that. If you can't get that far, [open a report here](https://github.com/cyberbuzzytb/Printly/issues/new/choose).

## How printing works

Bonjour/mDNS advertises `_ipp._tcp` with the AirPrint `_universal` subtype on every active network adapter, answering each with that adapter's own address (so VPN, Hyper-V or multiple adapters don't hide the printer). IPP listens on TCP 631, falling back to 8631, 8632, then 18631.

Accepted documents: PDF, Apple Raster (URF), PWG Raster, PCLm, JPEG and PNG. The phone gets an answer immediately and the job prints in the background, one job at a time per printer, so slow printers no longer cause iOS to resend jobs. Printing uses the Windows GDI path: PDF pages are drawn as vectors by PDFium, photos by GDI+ (with EXIF rotation), and Apple Raster pages as images. Content already shaped like the paper is placed at true size; anything else is scaled to fit. The installed printer driver does the device-specific work.

Page ranges chosen on the phone are honoured for PDFs. Printer problems Windows reports (out of paper, paper jam, door open, ink low) are shown on the phone as warnings, while the queue stays ready so jobs can wait in Windows until the printer is fixed. A completed job means Windows accepted it, not that paper physically came out. Limits: 256 MB per upload and 500 pages per PDF.

Diagnostics go to `%ProgramData%\Printly\protocol.log` (rotated at 2 MB) and the print history to `history.csv` next to it (time, printer, document name, sender and result; rotated at 5 MB, clearable from settings). Document contents are never logged. There is no telemetry.

## Android

Android phones and tablets print to Printly without an extra app. Printly speaks IPP Everywhere, the open standard used by Android's built-in **Default Print Service** (Android 8 and later) and the **Mopria Print Service**:

1. Keep the PC awake and on the same Wi-Fi as the phone.
2. Open a document or photo, tap **Print** (or Share, then Print), choose **All printers** if needed, and pick your printer.
3. If the printer doesn't appear, scan the QR code under **Set up a phone** in Printly's settings: it opens a step-by-step guide on the phone, including how to install Mopria. Or turn on **Default Print Service** in Android Settings (search for "Printing"), or install the free Mopria Print Service from Google Play.

**Several pages on one sheet:** in the Mopria app, tap **More options**, then **N-Up**, and pick **2 in 1** or **4 in 1**.

Mopria is a separate app by the Mopria Alliance. It is not affiliated with or connected to Printly.

Android sends pages as PWG Raster or PCLm; Printly decodes them and prints through the same driver path as everything else. Options chosen on the phone (paper size, colour, two-sided, copies) are honoured.

## Linux

Printly also runs on Linux (Debian, Ubuntu, Raspberry Pi OS and others) and shares your CUPS printers to iPhones and iPads. On Debian, Ubuntu and Raspberry Pi OS (64-bit), install it with:

```sh
wget -qO- https://cyberbuzzytb.github.io/Printly/install.sh | sudo sh
```

New versions then arrive with your normal `sudo apt upgrade`. On other distributions, use the `.tar.gz` with `install.sh`. See [docs/linux.md](docs/linux.md); build with `scripts/build-linux.sh`.

## Firewall and uninstall

Setup registers TCP 631, 8631, 8632 and 18631 and UDP 5353, restricted to `PrintlyService.exe` and the local subnet. Uninstall from Windows Settings or the **Uninstall Printly** Start menu entry; it stops and removes the service, firewall rules, tray autostart and shortcuts. Saved settings in `%ProgramData%\Printly` are kept.

## Build

Requires Windows x64 and the .NET 9 SDK. Native AOT builds (the default) also need Visual Studio's **Desktop development with C++** workload; pass `-NoAot` to build without it.

```powershell
dotnet test tests/Printly.Core.Tests -c Release
./scripts/build-installer.ps1          # or: ./scripts/build-installer.ps1 -NoAot
```

Outputs go to `publish/`, which is excluded from Git.

| Project | What it is |
| --- | --- |
| `Printly.Core` | Platform-neutral IPP/2.0 server, HTTP framing, Bonjour responder, job queue, Apple Raster decoder |
| `Printly.Host` | Shared service logic: printer refresh, settings store, localhost settings page and API |
| `Printly.Service` | Windows service: printer discovery (winspool), GDI and PDFium printing |
| `Printly.Linux` | Linux service (`printly`): shares CUPS queues, systemd unit, .deb packaging |
| `Printly.Tray` | Notification-area helper (plain Win32, Native AOT) |
| `Printly.Setup` | Installer and uninstaller |
| `tests/Printly.Core.Tests` | Unit, protocol and fuzz tests (run on any OS) |
| `tools/Printly.TestHost` | Runs the core with simulated printers, for `ipptool` and manual testing |

### Conformance testing

The core passes the CUPS `ipptool` IPP/1.1 and IPP/2.0 conformance suites. On Linux or macOS with CUPS installed:

```sh
dotnet run --project tools/Printly.TestHost -- 8631 /tmp/printly-jobs --no-bonjour &
cd /usr/share/cups/ipptool   # macOS: /usr/share/cups/ipptool
ipptool -t -f /path/to/test.pdf ipp://localhost:8631/ipp/print/test-color-duplex ipp-2.0.test
```

To try the service and settings page without Windows printers, set `PRINTLY_SIMULATE=1`; jobs are saved to the spool folder instead of printed.

## Standards and licensing

Printly is an independent implementation built from public specifications: IPP/2.0 ([RFC 8011](https://datatracker.ietf.org/doc/html/rfc8011), [RFC 8010](https://datatracker.ietf.org/doc/html/rfc8010)), DNS-SD and multicast DNS ([RFC 6763](https://datatracker.ietf.org/doc/html/rfc6763), [RFC 6762](https://datatracker.ietf.org/doc/html/rfc6762)), the PWG's [IPP Everywhere](https://www.pwg.org/ipp/everywhere.html) and PWG Raster specifications, and Apple's published AirPrint deployment documentation. It contains no code or assets from other print-server products.

Printly is Copyright © 2026 MiniTools.Team and licensed under the [GNU General Public License v3](LICENSE): you can use, study, share and change it, and anything you distribute that is based on it must stay under the GPL v3 with its source available. See [third-party notices](THIRD-PARTY-NOTICES.md) for the components it ships.

Printing has been confirmed from an iPhone to an HP Ink Tank 310 series on Windows. Android printing has been confirmed from a real Android phone. Two-sided printing by hand passes the protocol tests and was tried once on paper; the fixes since then still need a paper test.

## Credits

Printly is a MiniTools.Team project, made by [cyberbuzzytb](https://github.com/cyberbuzzytb) with Claude (Anthropic) as co-developer and Codex (OpenAI) as code reviewer. See [CONTRIBUTORS.md](CONTRIBUTORS.md).
