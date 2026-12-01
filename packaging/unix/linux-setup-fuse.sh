#!/bin/sh
set -eu
base=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
if [ ! -r "$base/cli/libdrivio_fuse.so" ]; then
    printf '%s\n' 'The portable archive is incomplete. Extract the entire Drivio archive and try again.' >&2
    exit 1
fi

fuse_installed() {
    command -v fusermount3 >/dev/null 2>&1 &&
        LC_ALL=C ldd "$base/cli/libdrivio_fuse.so" 2>/dev/null |
            grep -Eq 'libfuse3\.so\.3 => /'
}

check_device() {
    if [ -c /dev/fuse ] && [ -r /dev/fuse ] && [ -w /dev/fuse ]; then
        return 0
    fi
    printf '%s\n' 'FUSE 3 is installed. Drivio needs access to /dev/fuse to mount folders. Check kernel FUSE support and device permissions on this host.' >&2
    return 1
}

if fuse_installed; then
    check_device
    exit $?
fi

ID= ID_LIKE=
if [ -r /etc/os-release ]; then . /etc/os-release; fi
case " $ID $ID_LIKE " in
    *' debian '*|*' ubuntu '*) set -- /usr/bin/apt-get install --yes --no-remove fuse3 libfuse3-3 ;;
    *' suse '*|*' opensuse'*|*' sles '*) set -- /usr/bin/zypper --non-interactive install fuse3 ;;
    *' fedora '*|*' rhel '*|*' centos '*) set -- /usr/bin/dnf install --assumeyes fuse3 fuse3-libs ;;
    *' arch '*) set -- /usr/bin/pacman -S --needed --noconfirm fuse3 ;;
    *) printf '%s\n' 'Install the FUSE 3 runtime library and fusermount3 with your distribution package manager.' >&2; exit 1 ;;
esac
if [ ! -x "$1" ]; then
    printf 'Install FUSE 3 with your distribution package manager. Expected %s.\n' "$1" >&2
    exit 1
fi

message="Drivio needs FUSE 3 to mount folders. Install it now using this command?

$*"
if [ -t 0 ] && [ -t 2 ]; then
    printf '%s\n[y/N] ' "$message" >&2
    IFS= read -r answer || exit 1
    case "$answer" in y|Y|yes|YES) ;; *) exit 1 ;; esac
    if [ "$(id -u)" -eq 0 ]; then "$@"
    elif [ -x /usr/bin/sudo ]; then /usr/bin/sudo -- "$@"
    elif [ -x /usr/bin/pkexec ]; then /usr/bin/pkexec "$@"
    else printf 'Run this command as administrator: %s\n' "$*" >&2; exit 1
    fi
elif [ -n "${DISPLAY-}${WAYLAND_DISPLAY-}" ] && [ -x /usr/bin/pkexec ]; then
    if command -v zenity >/dev/null 2>&1; then zenity --question --title=Drivio --text="$message" || exit 1
    elif command -v kdialog >/dev/null 2>&1; then kdialog --title Drivio --yesno "$message" || exit 1
    elif command -v xmessage >/dev/null 2>&1; then xmessage -center -title Drivio -buttons 'Install:0,Cancel:1' -default Cancel "$message" || exit 1
    else printf 'Open a terminal in the portable folder and run ./setup-fuse to install FUSE 3.\n' >&2; exit 1
    fi
    /usr/bin/pkexec "$@"
else
    printf 'Open a terminal in the portable folder and run ./setup-fuse to install FUSE 3.\n' >&2
    exit 1
fi

if ! fuse_installed; then
    printf '%s\n' 'FUSE 3 is still unavailable. Check that both libfuse3.so.3 and fusermount3 are installed.' >&2
    exit 1
fi
check_device
