#!/usr/bin/env sh
set -eu

if [ "$#" -ne 1 ]; then
    printf 'Usage: %s OUTPUT_DIRECTORY\n' "$0" >&2
    exit 2
fi

source_dir=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
out=$1
mkdir -p "$out"
case "$(uname -s)" in
    Linux)
        if [ -z "${DRIVIO_FUSE_CFLAGS+x}" ] || [ -z "${DRIVIO_FUSE_LIBS+x}" ]; then
            command -v pkg-config >/dev/null 2>&1 && pkg-config --exists 'fuse3 >= 3.2' || {
                printf 'Install the FUSE 3 development package (libfuse3-dev or fuse3-devel) and pkg-config.\n' >&2
                exit 1
            }
        fi
        cflags=${DRIVIO_FUSE_CFLAGS-$(pkg-config --cflags fuse3)}
        libs=${DRIVIO_FUSE_LIBS-$(pkg-config --libs fuse3)}
        # The flags are compiler argument lists obtained from pkg-config or the caller's SDK.
        # shellcheck disable=SC2086
        "${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror -fvisibility=hidden -fPIC -shared \
            $cflags "$source_dir/drivio_fuse.c" $libs -o "$out/libdrivio_fuse.so"
        ;;
    Darwin)
        cflags=${DRIVIO_FUSE_CFLAGS--I/usr/local/include/fuse}
        libs=${DRIVIO_FUSE_LIBS--L/usr/local/lib -lfuse}
        # shellcheck disable=SC2086
        "${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror -fvisibility=hidden -dynamiclib \
            $cflags "$source_dir/drivio_fuse.c" $libs -o "$out/libdrivio_fuse.dylib"
        ;;
    *)
        printf 'Build this shim on Linux or macOS.\n' >&2
        exit 1
        ;;
esac
