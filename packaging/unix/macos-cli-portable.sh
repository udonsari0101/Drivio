#!/bin/sh
set -eu
base=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
export DRIVIO_PORTABLE=1 DRIVIO_DATA_ROOT="$base/data"
resources="$base/Drivio.app/Contents/Resources"
if [ "$#" -eq 1 ] && [ "$1" = setup-driver ]; then
    exec /bin/sh "$resources/macos-driver.sh" setup
fi
verb=${1-}
if [ "$verb" = --data-root ]; then verb=${3-}; fi
needs_driver=no
case "$verb" in
    mount|connect|add) needs_driver=yes ;;
esac
previous=
for arg in "$@"; do
    case "$arg" in --help|-h|'-?') needs_driver=no; break ;; esac
    if [ "$verb" = add ] && { [ "$arg" = --mount-now=false ] || { [ "$previous" = --mount-now ] && [ "$arg" = false ]; }; }; then
        needs_driver=no
    fi
    previous=$arg
done
if [ "$needs_driver" = yes ]; then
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
