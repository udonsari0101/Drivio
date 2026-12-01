#!/bin/sh
set -eu
PATH=/usr/bin:/bin:/usr/sbin:/sbin
export PATH
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
official=https://macfuse.github.io/

verify() {
    signature=$(LC_ALL=C pkgutil --check-signature "$1") &&
        printf '%s\n' "$signature" | grep -Eq '^[[:space:]]*1\.[[:space:]]+Developer ID Installer: Benjamin Fleischer \(3T5GSNBU6W\)[[:space:]]*$' &&
        spctl --assess --type install "$1"
}
ready() {
    [ -d /Library/Filesystems/macfuse.fs ] && "$here/cli/Drivio.Portable.Host" doctor >/dev/null 2>&1
}
case "${1-}" in
    verify) [ "$#" -eq 2 ] && verify "$2"; exit $? ;;
    check) ready; exit $? ;;
    setup|auto) ;;
    *) exit 2 ;;
esac
if [ "$1" = auto ] && ready; then exit 0; fi
locale=$(defaults read -g AppleLanguages 2>/dev/null | awk 'NR==2' || :)
case "$locale" in
    *ko*) later='나중에'; download='macFUSE 받기'; launch='설치 프로그램 열기'; again='다시 확인'; guide='승인 안내 보기'; settings='시스템 설정 열기'
        bundled_text='폴더를 마운트하려면 macFUSE가 필요합니다. 포함된 공식 설치 프로그램을 실행하고 macOS의 승인 요청을 따라 주세요.'
        web_text='폴더를 마운트하려면 macFUSE가 필요합니다. 공식 사이트에서 설치한 뒤 Drivio로 돌아오세요.'
        recheck='설치를 마친 뒤 다시 확인하세요. 처음 드라이브를 연결할 때 macOS에서 확장 승인을 요청할 수 있습니다. 재시작을 요청하면 재시작 후 Drivio를 여세요.'
        verify_error='macOS에서 macFUSE 설치 프로그램의 서명을 확인할 수 없습니다. 공식 사이트에서 다시 받을 수 있습니다.'
        approve='macFUSE 라이브러리가 설치되어 있습니다. 마운트 시 macOS가 확장을 차단하면 시스템 설정의 개인정보 보호 및 보안에서 macOS의 승인 안내를 따르세요. Apple Silicon 및 Intel용 자세한 절차를 볼 수 있습니다.' ;;
    *) later='Later'; download='Get macFUSE'; launch='Open Installer'; again='Check Again'; guide='Approval Guide'; settings='System Settings'
        bundled_text='Drivio needs macFUSE to mount folders. Open the included official installer and follow any macOS approval prompts.'
        web_text='Drivio needs macFUSE to mount folders. Download and install macFUSE from its official website, then return to Drivio.'
        recheck='Finish installing macFUSE, then check again. macOS may request extension approval on the first mount. If prompted to restart, reopen Drivio afterwards.'
        verify_error='macOS could not verify the macFUSE installer. You can download a fresh copy from the official website.'
        approve='The macFUSE library is installed. If macOS blocks the extension while mounting, follow its prompts in System Settings under Privacy & Security. The vendor guide covers approval on Apple Silicon and Intel.' ;;
esac
ask() {
    osascript - "$1" "$2" "$later" "${3:-}" <<'APPLESCRIPT'
on run arguments
    set messageText to item 1 of arguments
    set actionName to item 2 of arguments
    set dismissName to item 3 of arguments
    set alternateName to item 4 of arguments
    if alternateName is "" then
        set choices to {dismissName, actionName}
    else
        set choices to {dismissName, alternateName, actionName}
    end if
    return button returned of (display dialog messageText with title "Drivio" buttons choices default button actionName)
end run
APPLESCRIPT
}
if [ "$1" = setup ] && ready; then
    choice=$(ask "$approve" "$settings" "$guide") || exit 3
    case "$choice" in
        "$settings") open 'x-apple.systempreferences:com.apple.preference.security' || open -b com.apple.systempreferences ;;
        "$guide") open 'https://github.com/macfuse/macfuse/wiki/Getting-Started' ;;
    esac
    exit 0
fi
pkg="$here/macFUSE/macFUSE.pkg"
mode=website
if [ -f "$pkg" ]; then
    version=$(cat "$here/macFUSE/version")
    installed=$(pkgutil --pkg-info io.macfuse.installer.components.core 2>/dev/null | awk '/^version:/ { print $2 }')
    # A damaged newer install should be repaired by its vendor, never downgraded.
    if awk -v a="$installed" -v b="$version" 'BEGIN {
        n=split(a,x,"[.]"); m=split(b,y,"[.]")
        for(i=1;i<=n || i<=m;i++) if(x[i]+0 != y[i]+0) exit (x[i]+0 > y[i]+0)
    }'; then
        mode=bundled
    fi
fi
if [ "$mode" = bundled ]; then label=$launch; message=$bundled_text
else label=$download; message=$web_text
fi
choice=$(ask "$message" "$label") || exit 3
[ "$choice" = "$label" ] || exit 3
if [ "$mode" = bundled ]; then
    if ! verify "$pkg"; then
        if [ "$(ask "$verify_error" "$download")" = "$download" ]; then open "$official"; fi
        exit 3
    fi
    open "$pkg"
else
    open "$official"
fi
while ! ready; do
    choice=$(ask "$recheck" "$again") || exit 3
    [ "$choice" = "$again" ] || exit 3
done
