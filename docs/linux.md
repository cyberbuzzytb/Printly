# Printly for Linux

Printly shares your CUPS printers with iPhone, iPad and other AirPrint/IPP devices on the local network. It is handy on headless print servers such as a Raspberry Pi, where it gives you one settings page instead of editing CUPS and Avahi by hand.

## Install

**Debian 12, Ubuntu 22.04, Raspberry Pi OS (64-bit) or newer:**

```sh
wget -qO- https://cyberbuzzytb.github.io/Printly/install.sh | sudo sh
```

This adds Printly's apt source and installs Printly. New versions then arrive with your normal updates (`sudo apt upgrade`), and `sudo apt install printly` works from now on.

You can also download the `.deb` from [Releases](https://github.com/cyberbuzzytb/Printly/releases/latest) and run `sudo apt install ./printly_*.deb`. Versions after 0.7.2 add the apt source by themselves, so they get updates too. To stop using the source, set `Enabled: no` in `/etc/apt/sources.list.d/printly.sources`.

**Any other systemd distribution:** unpack `printly-0.7.2-linux-x64.tar.gz` (or `-linux-arm64`) and run `sudo ./install.sh`.

Printly needs CUPS with your printer already set up (`lpstat -p` should list it). It runs as the `printly` systemd service under an unprivileged throwaway user and starts at boot.

## Settings

```sh
sudo printly settings
```

prints a one-time link to the settings page. The page only answers on this computer (`127.0.0.1:8639`). From another computer, tunnel it first, for example `ssh -L 8639:127.0.0.1:8639 pi@raspberrypi.local`, then open the link.

New physical printers are shared automatically the first time Printly sees them; PDF and file queues are not.

The **Save as PDF** printer saves phone prints to `/var/lib/printly/Saved` by default. The service runs as a sandboxed system user that can only write inside `/var/lib/printly`, so to use another folder, add it with `sudo systemctl edit printly` (`[Service]` then `ReadWritePaths=/srv/scans`) and make it writable by the service, for example with a shared group.

## Scanning

Turn on **Scan page** in settings, then open the address it shows on your phone. Printly scans with SANE: install `sane-utils` and check that `scanimage -L` lists your scanner. The service can use USB scanners that belong to the `scanner` or `lp` group, which is the usual setup; if yours belongs to another group, add it with `sudo systemctl edit printly` (`[Service]` then `SupplementaryGroups=yourgroup`).

## Notes

- **Ports:** CUPS normally uses port 631, so Printly listens on 8631 (or 8632, 18631). Bonjour uses UDP 5353. With ufw: `sudo ufw allow 5353/udp && sudo ufw allow 8631:8632/tcp`.
- **Duplicates:** if CUPS is also sharing a printer (`lpadmin -p NAME -o printer-is-shared=false` turns that off), phones may show it twice.
- **Formats:** PDF, JPEG and PNG go straight to CUPS. Apple Raster (URF) is passed through when CUPS supports it (cups-filters), and otherwise converted to PDF first.
- **Logs:** `journalctl -u printly` and `/var/lib/printly/protocol.log`.
- **Remove:** `sudo apt remove printly` (add `--purge` to delete settings and the apt source).
