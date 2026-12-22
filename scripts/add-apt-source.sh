#!/usr/bin/env bash
# Adds Printly's apt source to an unpacked .deb, so a package downloaded by hand gets updates too.
#   scripts/add-apt-source.sh <package folder> <amd64 or arm64>
# The files are conffiles: they stay until the package is purged, and a source the user turned off stays off.
# APT_URL and APT_KEYRING replace the source's address and public key in tests.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
pkg=$1 arch=$2
url=${APT_URL:-https://cyberbuzzytb.github.io/Printly}
keyring=${APT_KEYRING:-$root/Printly.Linux/packaging/printly-archive-keyring.asc}
[ -e "$keyring" ] || { echo "No $keyring: this package won't add Printly's apt source." >&2; exit 0; }

install -d -m 0755 "$pkg/etc/apt/keyrings" "$pkg/etc/apt/sources.list.d"
gpg --batch --yes --dearmor -o "$pkg/etc/apt/keyrings/printly.gpg" "$keyring"
sed -e "s|@URL@|$url|" -e "s/@ARCH@/$arch/" "$root/Printly.Linux/packaging/printly.sources" > "$pkg/etc/apt/sources.list.d/printly.sources"
chmod 0644 "$pkg/etc/apt/keyrings/printly.gpg" "$pkg/etc/apt/sources.list.d/printly.sources"
printf '%s\n' /etc/apt/keyrings/printly.gpg /etc/apt/sources.list.d/printly.sources > "$pkg/DEBIAN/conffiles"
