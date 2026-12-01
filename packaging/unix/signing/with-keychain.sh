#!/bin/bash
# Run the macOS package build with isolated Developer ID identities and notary credentials.
set -euo pipefail
if (( $# == 0 )); then
    echo 'Pass the packaging command to run.' >&2
    exit 2
fi
inputs=(MACOS_APPLICATION_P12 MACOS_INSTALLER_P12 MACOS_P12_PASSWORD APPLE_API_KEY_ID APPLE_API_ISSUER_ID APPLE_API_KEY_P8)
configured=0
for input in "${inputs[@]}"; do
    if [[ -n ${!input:-} ]]; then configured=1; fi
done
case "${DRIVIO_REQUIRE_MACOS_SIGNING:-0}" in
    0) ;;
    1) configured=1 ;;
    *) echo 'DRIVIO_REQUIRE_MACOS_SIGNING must be 0 or 1.' >&2; exit 2 ;;
esac
if [[ $configured == 0 ]]; then
    echo 'Apple credentials are unconfigured. Building unsigned macOS packages.'
    exec "$@"
fi
for input in "${inputs[@]}"; do
    if [[ -z ${!input:-} ]]; then
        echo "Missing required signing input: $input" >&2
        exit 2
    fi
done
build_umask=$(umask)
umask 077
temp_dir=$(mktemp -d)
keychain="$temp_dir/drivio-signing.keychain-db"
cleanup() {
    security delete-keychain "$keychain" >/dev/null 2>&1 || true
    rm -rf -- "$temp_dir"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
password=$(openssl rand -hex 32)
security create-keychain -p "$password" "$keychain"
security set-keychain-settings -lut 21600 "$keychain"
security unlock-keychain -p "$password" "$keychain"
for input in MACOS_APPLICATION_P12 MACOS_INSTALLER_P12; do
    printf '%s' "${!input}" | base64 -D > "$temp_dir/identity.p12"
    security import "$temp_dir/identity.p12" -k "$keychain" -P "$MACOS_P12_PASSWORD" \
        -T /usr/bin/codesign -T /usr/bin/productsign
    rm -f -- "$temp_dir/identity.p12"
done
security set-key-partition-list -S apple-tool:,apple: -s -k "$password" "$keychain" >/dev/null
identities=$(security find-identity -v "$keychain")
identity() {
    local name
    name=$(sed -n "s/^[^\"]*\"\($1: [^\"]*\)\".*$/\1/p" <<< "$identities")
    if [[ -z $name || $name == *$'\n'* ]]; then
        echo "Expected exactly one valid $1 identity in the imported P12 files." >&2
        return 1
    fi
    printf '%s' "$name"
}
DRIVIO_APP_IDENTITY=$(identity 'Developer ID Application')
DRIVIO_INSTALLER_IDENTITY=$(identity 'Developer ID Installer')
DRIVIO_SIGN_KEYCHAIN=$keychain
export DRIVIO_APP_IDENTITY DRIVIO_INSTALLER_IDENTITY DRIVIO_SIGN_KEYCHAIN
printf '%s\n' "$APPLE_API_KEY_P8" > "$temp_dir/notary.p8"
xcrun notarytool store-credentials drivio-notary --keychain "$keychain" \
    --key "$temp_dir/notary.p8" --key-id "$APPLE_API_KEY_ID" --issuer "$APPLE_API_ISSUER_ID" >/dev/null
rm -f -- "$temp_dir/notary.p8"
unset "${inputs[@]}" password
umask "$build_umask"
"$@"
