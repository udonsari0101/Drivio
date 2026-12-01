#!/bin/sh
set -eu
base=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
export DRIVIO_PORTABLE=1 DRIVIO_DATA_ROOT="$base/data"
resources="$base/Drivio.app/Contents/Resources"
if [ "$#" -eq 1 ] && [ "$1" = setup-driver ]; then
    exec /bin/sh "$resources/macos-driver.sh" setup
fi
if [ "${1-}" = connect ] || { [ "${1-}" = --data-root ] && [ "${3-}" = connect ]; }; then
    if ! /bin/sh "$resources/macos-driver.sh" check; then
        if [ -t 0 ]; then
            /bin/sh "$resources/macos-driver.sh" setup
        else
            echo 'macFUSE is required to mount. Run ./drivio-cli-portable setup-driver in your desktop session.' >&2
            exit 3
        fi
    fi
fi
exec "$resources/cli/Drivio.Portable.Host" "$@"
