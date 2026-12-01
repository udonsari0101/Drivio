#!/bin/sh
set -eu
base=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
export DRIVIO_PORTABLE=1 DRIVIO_DATA_ROOT="$base/data"

case "${0##*/}" in
    drivio-cli-portable)
        # Help, list, doctor and profile edits work without a mount driver.
        if [ "${1-}" = connect ] || { [ "${1-}" = --data-root ] && [ "${3-}" = connect ]; }; then
            "$base/setup-fuse"
        fi
        exec "$base/cli/Drivio.Portable.Host" "$@"
        ;;
esac

for argument in "$@"; do
    if [ "$argument" = --demo ]; then
        exec "$base/app/Drivio.Desktop" "$@"
    fi
done
# Keep settings and diagnostics accessible when installation is declined.
"$base/setup-fuse" || :
exec "$base/app/Drivio.Desktop" "$@"
