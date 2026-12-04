#!/bin/sh
set -eu
base=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
export DRIVIO_PORTABLE=1 DRIVIO_DATA_ROOT="$base/data"

case "${0##*/}" in
    drivio|drivio-cli-portable)
        # Help, list, doctor and profile edits work without a mount driver.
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
