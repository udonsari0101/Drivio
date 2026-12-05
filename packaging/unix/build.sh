#!/usr/bin/env sh
set -eu

if [ "$#" -lt 2 ] || [ "$#" -gt 3 ]; then
    printf 'Usage: %s VERSION OUTPUT_DIRECTORY [--portable-only]\n' "$0" >&2
    exit 2
fi

version=$1
case "$version" in
    [0-9]*)
        case "$version" in *[!0-9.]*|*..*|*.) printf 'Use a numeric version such as 0.1.0.\n' >&2; exit 2;; esac
        ;;
    *) printf 'Use a numeric version such as 0.1.0.\n' >&2; exit 2;;
esac

install_package=yes
if [ "$#" -eq 3 ]; then
    [ "$3" = --portable-only ] || exit 2
    install_package=no
fi

case "$(uname -m)" in
    x86_64|amd64) arch=x64; deb_arch=amd64 ;;
    arm64|aarch64) arch=arm64; deb_arch=arm64 ;;
    *) printf 'This script supports x64 and ARM64.\n' >&2; exit 2 ;;
esac
case "$(uname -s)" in
    Linux) os=linux; go_os=linux; native_library=libdrivio_fuse.so ;;
    Darwin) os=osx; go_os=darwin; native_library=libdrivio_fuse.dylib ;;
    *) printf 'Run this script on the target Linux or macOS host.\n' >&2; exit 2 ;;
esac
rid="$os-$arch"
product="drivio-$version-$rid"

root=$(CDPATH='' cd -- "$(dirname -- "$0")/../.." && pwd)
mkdir -p "$2"
output=$(CDPATH='' cd -- "$2" && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

publish() {
    dotnet publish "$1" --configuration Release --runtime "$rid" --self-contained true -m:4 -nodeReuse:false \
        -p:Version="$version" -p:EnableWindowsEngineClient=false --artifacts-path "$work/dotnet" --output "$2"
}

if [ "$os" = linux ]; then
    bundle="$work/$product"
    desktop="$bundle/app"
    cli="$bundle/cli"
else
    bundle="$work/Drivio.app"
    desktop="$bundle/Contents/MacOS"
    cli="$bundle/Contents/Resources/cli"
fi

sh "$root/platform/native/build.sh" "$work/native"
publish "$root/ui/Drivio.Desktop.csproj" "$desktop"
publish "$root/platform/Drivio.Portable.Host/Drivio.Portable.Host.csproj" "$cli"
cp "$work/native/$native_library" "$desktop/"
cp "$work/native/$native_library" "$cli/"
build_network_helper() {
    helper=$1
    shift
    GOOS="$go_os" GOARCH="$deb_arch" CGO_ENABLED=0 go -C "$root/network/Drivio.$helper" build \
        -mod=readonly -trimpath "$@" -ldflags '-s -w' -o "$desktop/Drivio.$helper" .
    cp "$desktop/Drivio.$helper" "$cli/"
}

build_network_helper WireGuard
build_network_helper Tailscale -tags ts_omit_logtail

copy_network_licenses() {
    for helper in WireGuard Tailscale; do
        cp "$root/network/Drivio.$helper/THIRD-PARTY-LICENSES.txt" "$1/$helper-LICENSES.txt"
    done
}

make_launcher() {
    cat > "$2" <<EOF
#!/usr/bin/env sh
set -eu
base=\$(CDPATH='' cd -- "\$(dirname -- "\$0")" && pwd)
export DRIVIO_PORTABLE=1 DRIVIO_DATA_ROOT="\$base/data"
exec "\$base/$1" "\$@"
EOF
    chmod 755 "$2"
}

if [ "$os" = linux ]; then
    # GNU tar and dpkg preserve hard links. Keep both entry points self-contained at their original paths.
    find "$cli" -type f -exec sh -ec '
        cli=$1; desktop=$2; shift 2
        for file do
            peer="$desktop/${file#"$cli"/}"
            if [ -f "$peer" ] && [ ! -L "$peer" ] &&
               [ "$(stat -c %a "$peer")" = "$(stat -c %a "$file")" ] && cmp -s "$peer" "$file"; then
                ln -f "$peer" "$file"
            fi
        done
    ' sh "$cli" "$desktop" {} +
    cp "$root/LICENSE" "$bundle/LICENSE"
    cp "$root/engine/THIRD-PARTY-NOTICES.md" "$bundle/"
    copy_network_licenses "$bundle"
    cp "$root/assets/icons/drivio.png" "$bundle/"
    cp "$root/assets/icons/drivio-drive.png" "$bundle/"
    install -m 755 "$root/packaging/unix/linux-setup-fuse.sh" "$bundle/setup-fuse"
    for launcher in drivio-portable drivio drivio-cli-portable; do
        install -m 755 "$root/packaging/unix/linux-portable.sh" "$bundle/$launcher"
    done
    tar -czf "$output/$product-portable.tar.gz" -C "$work" "$product"

    if [ "$install_package" = yes ]; then
        package="$work/deb"
        mkdir -p "$package/DEBIAN" "$package/opt/drivio" "$package/usr/bin" \
            "$package/usr/share/applications" \
            "$package/usr/share/doc/drivio"
        cp -a "$desktop" "$cli" "$package/opt/drivio/"
        cp "$root/LICENSE" "$package/usr/share/doc/drivio/copyright"
        cp "$root/engine/THIRD-PARTY-NOTICES.md" "$package/usr/share/doc/drivio/"
        copy_network_licenses "$package/usr/share/doc/drivio"
        # Every hicolor size (16-512) has its own rendering; the small ones are drawn heavier for panels and menus.
        for icon in "$root"/assets/icons/linux/hicolor/*/apps/drivio.png; do
            size=$(basename "$(dirname "$(dirname "$icon")")")
            mkdir -p "$package/usr/share/icons/hicolor/$size/apps"
            cp "$icon" "$package/usr/share/icons/hicolor/$size/apps/drivio.png"
        done
        cp "$root/packaging/unix/drivio.desktop" "$package/usr/share/applications/"
        ln -s /opt/drivio/app/Drivio.Desktop "$package/usr/bin/drivio-desktop"
        ln -s /opt/drivio/cli/Drivio.Portable.Host "$package/usr/bin/drivio"
        ln -s /opt/drivio/cli/Drivio.Portable.Host "$package/usr/bin/drivio-cli"
        cat > "$package/DEBIAN/control" <<EOF
Package: drivio
Version: $version
Section: utils
Priority: optional
Architecture: $deb_arch
Maintainer: Drivio maintainers
Depends: fuse3, libfuse3-3, libx11-6, libx11-xcb1, libxcb1, libice6, libsm6, libfontconfig1, libgl1, ca-certificates, libc6, libgcc-s1, libgssapi-krb5-2, libicu78 | libicu76 | libicu74 | libicu72 | libicu70, libssl3t64 | libssl3, libstdc++6, tzdata, zlib1g
Description: Mount cloud and network storage as local folders
 Drivio connects storage providers to the Linux desktop using FUSE.
EOF
        dpkg-deb -Zgzip --build --root-owner-group "$package" "$output/$product.deb"
    fi
else
    resources="$bundle/Contents/Resources"
    cp "$root/assets/icons/drivio.icns" "$resources/"
    cp "$root/assets/icons/drivio-drive.icns" "$resources/"
    cp "$root/LICENSE" "$resources/LICENSE"
    cp "$root/engine/THIRD-PARTY-NOTICES.md" "$resources/"
    copy_network_licenses "$resources"
    sed "s/@VERSION@/$version/g" "$root/packaging/unix/Info.plist" > "$bundle/Contents/Info.plist"
    install -m 755 "$root/packaging/unix/macos-driver.sh" "$resources/macos-driver.sh"
    case "${DRIVIO_BUNDLE_MACFUSE:-0}" in
        0) driver_notice="When you first open Drivio, it can take you to the macFUSE download page." ;;
        1) sh "$root/packaging/unix/macos-stage-driver.sh" "$resources"
           driver_notice="Setup installs macFUSE in this session when required. If a compatible driver is already installed, Setup keeps it." ;;
        *) echo 'DRIVIO_BUNDLE_MACFUSE must be 0 or 1.' >&2; exit 2 ;;
    esac
    ln -s Drivio.Portable.Host "$cli/drivio"
    sh "$root/packaging/unix/signing/macos.sh" app "$bundle"

    portable="$work/$product-portable"
    mkdir "$portable"
    ditto "$bundle" "$portable/Drivio.app"
    make_launcher Drivio.app/Contents/MacOS/Drivio.Desktop "$portable/drivio-portable"
    install -m 755 "$root/packaging/unix/macos-cli-portable.sh" "$portable/drivio-cli-portable"
    install -m 755 "$root/packaging/unix/macos-cli-portable.sh" "$portable/drivio"
    ditto -c -k --sequesterRsrc --keepParent "$portable" "$output/$product-portable.zip"
    sh "$root/packaging/unix/signing/macos.sh" zip "$output/$product-portable.zip"
    if [ "$install_package" = yes ]; then
        mkdir "$work/pkg-resources"
        sed "s|@DRIVER@|$driver_notice|" "$root/packaging/unix/macos-welcome.html" > "$work/pkg-resources/Welcome.html"
        mkdir -p "$work/cli-path/private/etc/paths.d"
        printf '%s\n' '/Applications/Drivio.app/Contents/Resources/cli' > "$work/cli-path/private/etc/paths.d/app.drivio.cli"
        pkgbuild --root "$work/cli-path" --ownership recommended --identifier app.drivio.cli-path --version "$version" \
            --install-location / "$work/Drivio.path.pkg"
        pkgbuild --component "$bundle" --identifier app.drivio.desktop --version "$version" \
            --install-location /Applications "$work/Drivio.component.pkg"
        if [ "${DRIVIO_BUNDLE_MACFUSE:-0}" = 1 ]; then
            # Build one Installer session. --expand (not --expand-full) keeps the
            # vendor's compressed payloads/scripts intact. The portable .app also
            # retains the original signed product for offline setup and repair.
            expanded="$work/combined"
            pkgutil --expand "$resources/macFUSE/macFUSE.pkg" "$expanded"
            pkgutil --expand "$work/Drivio.component.pkg" "$expanded/Drivio.component.pkg"
            pkgutil --expand "$work/Drivio.path.pkg" "$expanded/Drivio.path.pkg"
            cp "$work/pkg-resources/Welcome.html" "$expanded/Resources/DrivioWelcome.html"
            python3 "$root/packaging/unix/macos-combine-installer.py" "$expanded/Distribution" "$(uname -m)" "$version"
            python3 "$root/packaging/unix/macos-cli-choice.py" "$expanded/Distribution" "$version"
            pkgutil --flatten "$expanded" "$output/$product.pkg"
        else
            sed -e "s/@CPU@/$(uname -m)/g" -e "s/@VERSION@/$version/g" \
                "$root/packaging/unix/macos-distribution.xml" > "$work/Distribution.xml"
            python3 "$root/packaging/unix/macos-cli-choice.py" "$work/Distribution.xml" "$version"
            productbuild --distribution "$work/Distribution.xml" --package-path "$work" \
                --resources "$work/pkg-resources" "$output/$product.pkg"
        fi
        sh "$root/packaging/unix/signing/macos.sh" pkg "$output/$product.pkg"
    fi
fi
