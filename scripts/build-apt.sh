#!/usr/bin/env bash
# Builds Printly's signed apt source and its one-line installer from .deb files.
#   scripts/build-apt.sh <folder with .deb files> <website folder>
# Writes <website folder>/apt and <website folder>/install.sh.
# APT_SIGNING_KEY holds the armored private key. Its public half must be the key in Printly.Linux/packaging,
# because that is the one computers trust. APT_URL and APT_KEYRING replace the address and that key in tests.
# Needs gpg, dpkg-deb and apt-ftparchive (package apt-utils).
set -euo pipefail
[ $# -eq 2 ] || { echo "Usage: $0 <folder with .deb files> <website folder>" >&2; exit 1; }
: "${APT_SIGNING_KEY:?is not set}"
root=$(cd "$(dirname "$0")/.." && pwd)
debs=$(cd "$1" && pwd)
mkdir -p "$2"
site=$(cd "$2" && pwd)
url=${APT_URL:-https://cyberbuzzytb.github.io/Printly}
keyring=$(realpath "${APT_KEYRING:-$root/Printly.Linux/packaging/printly-archive-keyring.asc}")

GNUPGHOME=$(mktemp -d)
export GNUPGHOME
trap 'gpgconf --kill all; rm -rf "$GNUPGHOME"' EXIT
gpg --batch --quiet --import <<< "$APT_SIGNING_KEY"
fingerprint=$(gpg --batch --with-colons --list-secret-keys | awk -F: '$1 == "fpr" { print $10; exit }')
trusted=$(gpg --batch --with-colons --show-keys "$keyring" | awk -F: '$1 == "fpr" { print $10; exit }')
[ -n "$fingerprint" ] && [ "$fingerprint" = "$trusted" ] || {
    echo "APT_SIGNING_KEY (${fingerprint:-no private key}) does not match $keyring ($trusted)" >&2
    exit 1
}

rm -rf "$site/apt"
mkdir -p "$site/apt/pool"
cp "$debs"/*.deb "$site/apt/pool/"
cd "$site/apt"
for arch in amd64 arm64; do
    dir=dists/stable/main/binary-$arch
    mkdir -p "$dir/by-hash/SHA256" "$dir/by-hash/SHA512"
    apt-ftparchive --arch "$arch" packages pool > "$dir/Packages"
    grep -q '^Package: printly$' "$dir/Packages" || { echo "No $arch package in $debs" >&2; exit 1; }
    gzip -9nk "$dir/Packages"
    # Lets apt fetch the index that matches its Release file, even while the website is changing.
    for file in "$dir/Packages" "$dir/Packages.gz"; do
        cp "$file" "$dir/by-hash/SHA256/$(sha256sum "$file" | cut -d' ' -f1)"
        cp "$file" "$dir/by-hash/SHA512/$(sha512sum "$file" | cut -d' ' -f1)"
    done
done
# Written outside the folder first, so that Release doesn't list itself.
apt-ftparchive -o APT::FTPArchive::Release::Origin=Printly -o APT::FTPArchive::Release::Label=Printly \
    -o APT::FTPArchive::Release::Suite=stable -o APT::FTPArchive::Release::Codename=stable \
    -o APT::FTPArchive::Release::Components=main -o "APT::FTPArchive::Release::Architectures=amd64 arm64" \
    -o APT::FTPArchive::Release::Acquire-By-Hash=yes release dists/stable > "$GNUPGHOME/Release"
cp "$GNUPGHOME/Release" dists/stable/Release
gpg --batch --yes --digest-algo SHA512 --clearsign -o dists/stable/InRelease dists/stable/Release
gpg --batch --yes --digest-algo SHA512 --armor --detach-sign -o dists/stable/Release.gpg dists/stable/Release

gpg --batch --export "$fingerprint" | base64 > "$GNUPGHOME/key"
sed "s|@URL@|$url|" "$root/Printly.Linux/packaging/printly.sources" > "$GNUPGHOME/sources"
sed -e "s|@URL@|$url|" \
    -e "/^@KEY@\$/{r $GNUPGHOME/key
d}" -e "/^@SOURCES@\$/{r $GNUPGHOME/sources
d}" "$root/Printly.Linux/packaging/apt-install.sh" > "$site/install.sh"
grep -h '^\(Version\|Architecture\):' dists/stable/main/binary-*/Packages | paste - - 
