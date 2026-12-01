#!/bin/sh
set -eu
case "${1-}" in app|pkg|zip) ;; *) exit 2 ;; esac
[ "$#" -eq 2 ] || exit 2
if [ -z "${DRIVIO_SIGN_KEYCHAIN:-}${DRIVIO_APP_IDENTITY:-}${DRIVIO_INSTALLER_IDENTITY:-}" ]; then
    if [ "${DRIVIO_REQUIRE_MACOS_SIGNING:-0}" != 0 ] || \
       [ -n "${MACOS_APPLICATION_P12:-}${MACOS_INSTALLER_P12:-}${MACOS_P12_PASSWORD:-}${APPLE_API_KEY_ID:-}${APPLE_API_ISSUER_ID:-}${APPLE_API_KEY_P8:-}" ]; then
        echo 'Initialize the signing keychain with with-keychain.sh before building.' >&2
        exit 2
    fi
    exit 0
fi
: "${DRIVIO_SIGN_KEYCHAIN:?missing signing keychain}"
: "${DRIVIO_APP_IDENTITY:?missing application identity}"
: "${DRIVIO_INSTALLER_IDENTITY:?missing installer identity}"
script_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
target=$2
temp_dir=$(mktemp -d)
trap 'rm -rf -- "$temp_dir"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

notarize() {
    xcrun notarytool submit "$1" --keychain "$DRIVIO_SIGN_KEYCHAIN" \
        --keychain-profile drivio-notary --wait --output-format json > "$temp_dir/notarization.json"
    if [ "$(plutil -extract status raw -o - "$temp_dir/notarization.json")" != Accepted ]; then
        submission=$(plutil -extract id raw -o - "$temp_dir/notarization.json")
        xcrun notarytool log "$submission" --keychain "$DRIVIO_SIGN_KEYCHAIN" --keychain-profile drivio-notary >&2
        exit 1
    fi
}
staple() {
    xcrun stapler staple "$1"
    xcrun stapler validate "$1"
}
case "$1" in
    app)
        # Sign every native executable and library before the enclosing app seals its resources.
        # The main apphost is signed by signing the app bundle itself.
        export DRIVIO_MANAGED_ENTITLEMENTS="$script_dir/runtime-entitlements.plist"
        find "$target/Contents" -type f -exec sh -ec '
            for file do
                case "$(file -b "$file")" in
                    *Mach-O*) ;;
                    *) continue ;;
                esac
                case "$file" in
                    */Contents/MacOS/Drivio.Desktop) continue ;;
                    */Drivio.Portable.Host) set -- --entitlements "$DRIVIO_MANAGED_ENTITLEMENTS" ;;
                    *) set -- ;;
                esac
                codesign --force --timestamp --options runtime --keychain "$DRIVIO_SIGN_KEYCHAIN" \
                    --sign "$DRIVIO_APP_IDENTITY" "$@" "$file"
            done
        ' sh {} +
        codesign --force --timestamp --options runtime --keychain "$DRIVIO_SIGN_KEYCHAIN" \
            --sign "$DRIVIO_APP_IDENTITY" --entitlements "$DRIVIO_MANAGED_ENTITLEMENTS" "$target"
        codesign --verify --deep --strict "$target"
        ditto -c -k --sequesterRsrc --keepParent "$target" "$temp_dir/app.zip"
        notarize "$temp_dir/app.zip"
        staple "$target"
        spctl --assess --type execute "$target"
        ;;
    pkg)
        productsign --timestamp --keychain "$DRIVIO_SIGN_KEYCHAIN" --sign "$DRIVIO_INSTALLER_IDENTITY" \
            "$target" "$temp_dir/signed.pkg"
        pkgutil --check-signature "$temp_dir/signed.pkg"
        notarize "$temp_dir/signed.pkg"
        staple "$temp_dir/signed.pkg"
        spctl --assess --type install "$temp_dir/signed.pkg"
        mv -f -- "$temp_dir/signed.pkg" "$target"
        ;;
    zip)
        # ZIP cannot be stapled. The app inside already carries its ticket.
        notarize "$target"
        ;;
esac
