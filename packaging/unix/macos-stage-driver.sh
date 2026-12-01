#!/bin/sh
# Use only for distributions permitted by clause 4 of macFUSE's license.
set -eu
version=5.5.0
dmg_sha=92c21ef2db4199bcf5bddc8e6efb57b23ecb9715f74ab38cba2c77ab226d3830
license_sha=1201956ec47b2c53c4c4fe7751be6d6f55fefcc44a6eca08780a94e009bcdbcd
resources=$1
scratch=$(mktemp -d)
mounted=no
cleanup() {
    if [ "$mounted" = yes ]; then
        hdiutil detach "$scratch/image" || return 1
    fi
    rm -rf -- "$scratch"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
get() { curl --fail --location --proto '=https' --proto-redir '=https' --retry 3 --output "$2" "$1"; }
get "https://github.com/macfuse/macfuse/releases/download/macfuse-$version/macfuse-$version.dmg" "$scratch/vendor.dmg"
get "https://raw.githubusercontent.com/macfuse/macfuse/macfuse-$version/LICENSE.txt" "$scratch/LICENSE.txt"
(cd "$scratch" && printf '%s  vendor.dmg\n%s  LICENSE.txt\n' "$dmg_sha" "$license_sha" | shasum -a 256 -c -)
mkdir "$scratch/image"
hdiutil attach -readonly -nobrowse -mountpoint "$scratch/image" "$scratch/vendor.dmg"
mounted=yes
pkg="$scratch/image/Extras/macFUSE $version.pkg"
sh "$resources/macos-driver.sh" verify "$pkg"
mkdir "$resources/macFUSE"
cp "$pkg" "$resources/macFUSE/macFUSE.pkg"
cp "$scratch/LICENSE.txt" "$resources/macFUSE/LICENSE.txt"
printf '%s\n' "$version" > "$resources/macFUSE/version"
