#!/bin/sh
# Installs Printly from this folder on any systemd-based Linux (for distros without .deb support).
set -eu
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo: sudo ./install.sh"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
install -d /usr/lib/printly
install -m 0755 "$here/printly" /usr/lib/printly/printly
ln -sf /usr/lib/printly/printly /usr/bin/printly
install -m 0644 "$here/printly.service" /etc/systemd/system/printly.service
# printly.service names these groups; systemd refuses to start it if one is missing.
groupadd -f -r lp; groupadd -f -r scanner
systemctl daemon-reload
systemctl enable --now printly.service
echo "Printly is running. Open its settings with:  sudo printly settings"
echo "To remove:  sudo ./install.sh --uninstall is not needed; run: sudo systemctl disable --now printly && sudo rm -rf /usr/lib/printly /usr/bin/printly /etc/systemd/system/printly.service"
