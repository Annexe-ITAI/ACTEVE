#!/usr/bin/env bash
set -euo pipefail
version=0.1.0-beta.3
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
dist="$root/ACTEVE-Release-$version/dist"
format=${1:-}; rid=${2:-linux-x64}
case "$format:$rid" in deb:linux-x64) arch=amd64; machine=62;; deb:linux-arm64) arch=arm64; machine=183;; pacman:linux-x64) arch=x86_64; machine=62;; *) echo 'Usage: bash Build-Linux.sh {deb linux-x64|deb linux-arm64|pacman linux-x64}' >&2; exit 2;; esac
zip="$dist/ACTEVE-Client-$rid-$version.zip"
[[ -f "$zip" ]] || { echo "Missing portable package: $zip" >&2; exit 1; }
command -v python3 >/dev/null
work=$(mktemp -d); trap 'rm -rf -- "$work"' EXIT
stage="$work/stage"
mkdir -p "$stage/opt/acteve" "$stage/usr/bin" "$stage/usr/share/applications" "$stage/usr/share/pixmaps"
python3 - "$zip" "$stage/opt/acteve" "$machine" <<'PY'
import pathlib, sys, zipfile, stat
src, dest, machine = sys.argv[1:]
with zipfile.ZipFile(src) as z:
    for f in z.infolist():
        p = pathlib.PurePosixPath(f.filename)
        if p.is_absolute() or '..' in p.parts or '\\' in f.filename or stat.S_ISLNK(f.external_attr >> 16):
            raise ValueError('Unsafe archive path: '+f.filename)
    z.extractall(dest)
p = pathlib.Path(dest)/'EAN.Client.Avalonia'
h = p.open('rb').read(20)
if len(h)!=20 or h[:6]!=b'\x7fELF\x02\x01' or int.from_bytes(h[18:20],'little')!=int(machine):
    raise ValueError('Unexpected executable architecture')
for f in pathlib.Path(dest).rglob('*'):
    f.chmod(0o755 if f.is_dir() or f.name in ('EAN.Client.Avalonia','createdump') else 0o644)
PY
cat > "$stage/usr/bin/acteve" <<'SH'
#!/bin/sh
exec /opt/acteve/EAN.Client.Avalonia "$@"
SH
chmod 755 "$stage/usr/bin/acteve"
cat > "$stage/usr/share/applications/acteve.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=ACTEVE
Comment=EVE Activity Network
Exec=acteve
Icon=acteve
Terminal=false
Categories=Game;Network;
DESKTOP
install -m 644 "$root/ACTEVE-Beta-Packaging/acteve.png" "$stage/usr/share/pixmaps/acteve.png"
if [[ $format == deb ]]; then
    mkdir "$stage/DEBIAN"
    cat > "$stage/DEBIAN/control" <<CONTROL
Package: acteve
Version: 0.1.0~beta3-1
Architecture: $arch
Maintainer: ACTEVE Project
Section: games
Priority: optional
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, libicu78 | libicu77 | libicu76 | libicu74 | libicu72, libx11-6, libice6, libsm6, libfontconfig1, libxext6, libxrender1, libxi6, libxcursor1, libxrandr2, libwayland-client0, ca-certificates, xdg-utils
Recommends: libsecret-tools, xprintidle, libglib2.0-bin, pulseaudio-utils
Description: ACTEVE activity network client for EVE Online
 Self-contained Avalonia desktop client.
CONTROL
    dpkg-deb --root-owner-group --build "$stage" "$dist/acteve_0.1.0~beta3-1_${arch}.deb"
else
    command -v makepkg >/dev/null || { echo 'Run pacman packaging in Arch Linux with base-devel installed.' >&2; exit 1; }
    [[ $(id -u) != 0 ]] || { echo 'Run makepkg as a regular user, not root.' >&2; exit 1; }
    mv "$stage" "$work/payload"
    cat > "$work/PKGBUILD" <<'PKG'
pkgname=acteve
pkgver=0.1.0beta3
pkgrel=1
pkgdesc='ACTEVE activity network client for EVE Online'
arch=('x86_64')
license=('AGPL-3.0-only')
depends=('glibc' 'gcc-libs' 'zlib' 'openssl' 'icu' 'libx11' 'libice' 'libsm' 'fontconfig' 'libxext' 'libxrender' 'libxi' 'libxcursor' 'libxrandr' 'wayland' 'ca-certificates' 'xdg-utils')
optdepends=('libsecret: secure remembered sign-in' 'xprintidle: X11 idle detection' 'glib2: GNOME idle detection' 'libpulse: notification sound' 'alsa-utils: alternate notification sound')
options=('!strip' '!debug')
package() {
  cp -a "$startdir/payload/." "$pkgdir/"
}
PKG
    (cd "$work"; PKGDEST="$work" PKGEXT='.pkg.tar.zst' makepkg --force --nodeps)
    cp -- "$work/acteve-0.1.0beta3-1-x86_64.pkg.tar.zst" "$dist/"
fi
(cd "$dist"; find . -maxdepth 1 -type f \( -name '*.exe' -o -name '*.zip' -o -name '*.deb' -o -name '*.pkg.tar.zst' \) -printf '%f\0' | sort -z | xargs -0 sha256sum > SHA256SUMS.txt)
echo "Packages: $dist"
