#!/usr/bin/env bash
# Tries Printly's apt source on clean systems, with a throwaway key and a local web server.
#   tests/linux/apt.sh <folder with the built .deb files> <docker image>...
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
built=$(cd "$1" && pwd)
shift
work=$(mktemp -d)
export GNUPGHOME="$work/gnupg" APT_URL=http://127.0.0.1:8099 APT_KEYRING="$work/key.asc"
server=
trap '[ -z "$server" ] || kill "$server"; gpgconf --kill all; rm -rf "$work"' EXIT
mkdir -m 700 "$GNUPGHOME"
gpg --batch --quiet --passphrase '' --quick-generate-key 'Printly test' ed25519 sign never
gpg --batch --armor --export > "$APT_KEYRING"
APT_SIGNING_KEY=$(gpg --batch --armor --export-secret-keys)
export APT_SIGNING_KEY

# Repacks the built package as version $1. "with-source" adds the test apt source, as build-linux.sh does with the real one.
repack() {
    mkdir -p "$work/$3"
    for arch in amd64 arm64; do
        pkg="$work/unpacked"
        rm -rf "$pkg"
        dpkg-deb -R "$built"/printly_*_"$arch".deb "$pkg"
        rm -rf "$pkg/etc" "$pkg/DEBIAN/conffiles"
        sed -i "s/^Version: .*/Version: $1/" "$pkg/DEBIAN/control"
        [ "$2" = without-source ] || "$root/scripts/add-apt-source.sh" "$pkg" "$arch"
        dpkg-deb --root-owner-group -Zgzip --build "$pkg" "$work/$3/printly_$1_$arch.deb" >/dev/null
    done
}
repack 0.0.1 without-source v1   # like the releases from before the apt source
repack 0.0.2 with-source v2
repack 0.0.3 with-source v3
"$root/scripts/build-apt.sh" "$work/v1" "$work/site1"
"$root/scripts/build-apt.sh" "$work/v2" "$work/site2"
"$root/scripts/build-apt.sh" "$work/v3" "$work/site3"
# apt only downloads files that changed since the last time, to the second.
for n in 1 2 3; do find "$work/site$n/apt" -type f -exec touch -d "2026-01-0$n" {} +; done

# The web server follows this link, which each step points at the next version.
mkdir "$work/www"
python3 -m http.server 8099 --bind 127.0.0.1 --directory "$work/www" >/dev/null 2>&1 &
server=$!

cat > "$work/steps.sh" <<'STEPS'
set -eu
# These files belong to root, so whoever started the container can't delete them.
trap 'rm -rf /work/www/*' EXIT
export DEBIAN_FRONTEND=noninteractive
publish() { ln -sfn "../$1/apt" /work/www/apt; cp "/work/$1/install.sh" /work/www/install.sh; }
is() { v=$(dpkg-query -W -f '${Version}' printly); [ "$v" = "$1" ] || { echo "FAILED: $2: expected $1, got $v"; exit 1; }; echo "ok: $2"; }
update() { apt-get update 2>&1 | tee /tmp/update.log; ! grep -E '^(W|E):' /tmp/update.log; }
apt-get update -qq; apt-get install -yqq wget >/dev/null

publish site1
wget -qO- http://127.0.0.1:8099/install.sh | sh
is 0.0.1 'the one-line installer'
printly --version
publish site2; update; apt-get upgrade -y
is 0.0.2 'update to the first version that brings its own source, without questions'
publish site3; update; apt-get upgrade -y
is 0.0.3 'normal update'
apt-get remove -y printly; update
echo 'ok: apt still works after removing Printly'
apt-get install -y printly
is 0.0.3 'plain apt install once the source is known'
apt-get purge -y printly
[ ! -e /etc/apt/sources.list.d/printly.sources ] && [ ! -e /etc/apt/keyrings/printly.gpg ]
echo 'ok: purge removes the source'

apt-get install -y /work/v2/printly_0.0.2_$(dpkg --print-architecture).deb
publish site3; update; apt-get upgrade -y
is 0.0.3 'update after installing a downloaded .deb'
sed -i 's/^Enabled: yes/Enabled: no/' /etc/apt/sources.list.d/printly.sources
apt-get install -y --reinstall /work/v3/printly_0.0.3_$(dpkg --print-architecture).deb
grep -q '^Enabled: no' /etc/apt/sources.list.d/printly.sources
echo 'ok: a source that was turned off stays off'
sed -i 's/^Enabled: no/Enabled: yes/' /etc/apt/sources.list.d/printly.sources

# A changed package list must be refused.
rm /work/www/apt; cp -r /work/site3/apt /work/www/apt
sed -i 's/^Origin: .*/Origin: Someone else/' /work/www/apt/dists/stable/InRelease
rm -rf /var/lib/apt/lists/127*
if apt-get update 2>&1 | tee /tmp/update.log | grep -qiE 'BADSIG|invalid|bad signature|not signed|verif'; then echo 'ok: a changed source is refused'
else cat /tmp/update.log; echo 'FAILED: a changed source was accepted'; exit 1; fi
STEPS

for image in "$@"; do
    echo "=== $image"
    docker run --rm --network host -v "$work:/work" ${DOCKER_ARGS:-} "$image" sh /work/steps.sh > "$work/log" 2>&1 \
        || { cat "$work/log"; echo "FAILED on $image" >&2; exit 1; }
    grep '^ok: ' "$work/log"
done
