#!/bin/sh
# Adds Printly's apt source to Debian, Ubuntu or Raspberry Pi OS and installs Printly:
#   wget -qO- @URL@/install.sh | sudo sh
# scripts/build-apt.sh fills in the address, the source file and the signing key.
set -eu

# Everything is in a function, so a download that stops halfway runs nothing.
main() {
    [ "$(id -u)" -eq 0 ] || { echo "Please run this with sudo." >&2; exit 1; }
    command -v apt-get >/dev/null && command -v dpkg >/dev/null || {
        echo "This installer is for Debian, Ubuntu and Raspberry Pi OS. For other systems see" >&2
        echo "https://github.com/cyberbuzzytb/Printly/blob/main/docs/linux.md" >&2
        exit 1
    }
    arch=$(dpkg --print-architecture)
    case "$arch" in
        amd64|arm64) ;;
        *) echo "Printly needs a 64-bit PC or Raspberry Pi system (amd64 or arm64). This one is $arch." >&2; exit 1 ;;
    esac

    umask 022
    mkdir -p /etc/apt/keyrings /etc/apt/sources.list.d
    base64 -d > /etc/apt/keyrings/printly.gpg <<'KEY'
@KEY@
KEY
    sed "s/@ARCH@/$arch/" > /etc/apt/sources.list.d/printly.sources <<'SOURCES'
@SOURCES@
SOURCES

    export DEBIAN_FRONTEND=noninteractive
    apt-get update
    apt-get install -y printly
    echo
    echo "Printly is installed. New versions arrive with your normal updates (sudo apt upgrade)."
    echo "Open its settings with:  sudo printly settings"
}

main
