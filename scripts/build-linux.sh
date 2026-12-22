#!/usr/bin/env bash
# Builds Printly for Linux: a .deb (Debian, Ubuntu, Raspberry Pi OS) and a generic .tar.gz per architecture.
# Needs the .NET 9 SDK (or newer), gpg and dpkg-deb. Outputs go to publish/.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Printly.Linux/Printly.Linux.csproj" | head -1)
out="$root/publish"
mkdir -p "$out"

for rid in linux-x64 linux-arm64; do
    arch=$([ "$rid" = linux-x64 ] && echo amd64 || echo arm64)
    bin="$out/linux/$rid"
    rm -rf "$bin"
    dotnet publish "$root/Printly.Linux/Printly.Linux.csproj" -c Release -r "$rid" --self-contained true \
        -p:PublishSingleFile=true -p:PublishTrimmed=true -p:DebugType=None -p:DebugSymbols=false -o "$bin"

    # Generic archive: binary + unit + installer script.
    stage="$out/linux/printly-$version-$rid"
    rm -rf "$stage" && mkdir -p "$stage"
    cp "$bin/printly" "$stage/"
    cp "$root/Printly.Linux/packaging/printly.service" "$root/Printly.Linux/packaging/install.sh" "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.md" "$stage/"
    cp "$root/docs/linux.md" "$stage/README.md"
    tar -C "$out/linux" -czf "$out/printly-$version-$rid.tar.gz" "printly-$version-$rid"

    # Debian package.
    pkg="$out/linux/deb-$arch"
    rm -rf "$pkg"
    install -d "$pkg/DEBIAN" "$pkg/usr/lib/printly" "$pkg/usr/bin" "$pkg/lib/systemd/system" "$pkg/usr/share/doc/printly"
    install -m 0755 "$bin/printly" "$pkg/usr/lib/printly/printly"
    ln -s ../lib/printly/printly "$pkg/usr/bin/printly"
    install -m 0644 "$root/Printly.Linux/packaging/printly.service" "$pkg/lib/systemd/system/printly.service"
    install -m 0644 "$root/LICENSE" "$pkg/usr/share/doc/printly/copyright"
    install -m 0644 "$root/docs/linux.md" "$pkg/usr/share/doc/printly/README.md"
    install -m 0755 "$root/Printly.Linux/packaging/postinst" "$root/Printly.Linux/packaging/prerm" "$root/Printly.Linux/packaging/postrm" "$pkg/DEBIAN/"
    "$root/scripts/add-apt-source.sh" "$pkg" "$arch"
    size=$(du -sk "$pkg" | cut -f1)
    cat > "$pkg/DEBIAN/control" <<CONTROL
Package: printly
Version: $version
Section: net
Priority: optional
Architecture: $arch
Depends: cups-daemon | cups, libc6, libstdc++6, libgcc-s1 | libgcc1
Recommends: cups-filters, sane-utils
Installed-Size: $size
Maintainer: MiniTools.Team <noreply@users.noreply.github.com>
Homepage: https://github.com/cyberbuzzytb/Printly
Description: Share CUPS printers with iPhone, iPad and other AirPrint devices
 Printly advertises selected CUPS print queues over Bonjour with AirPrint
 support and accepts IPP print jobs (PDF, Apple Raster, JPEG, PNG) from
 phones and tablets on the local network, forwarding them to CUPS.
 Settings are managed from a local web page (run: sudo printly settings).
CONTROL
    dpkg-deb --root-owner-group --build "$pkg" "$out/printly_${version}_${arch}.deb"
done
ls -la "$out"/*.deb "$out"/*.tar.gz
