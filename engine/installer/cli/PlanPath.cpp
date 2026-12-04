#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <msiquery.h>
#include <string>
#include <vector>

#ifdef _M_IX86
#pragma comment(linker, "/EXPORT:PlanCliPath=_PlanCliPath@4")
#endif

static std::wstring property(MSIHANDLE session, const wchar_t* name) {
    DWORD count = 0;
    wchar_t empty = 0;
    if (MsiGetPropertyW(session, name, &empty, &count) != ERROR_MORE_DATA) return {};
    std::vector<wchar_t> value(++count);
    if (MsiGetPropertyW(session, name, value.data(), &count) != ERROR_SUCCESS) return {};
    return value.data();
}

static std::wstring registry(HKEY root, const wchar_t* key, const wchar_t* name) {
    DWORD size = 0;
    const DWORD flags = RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ | RRF_NOEXPAND;
    if (RegGetValueW(root, key, name, flags, nullptr, nullptr, &size) != ERROR_SUCCESS) return {};
    std::vector<wchar_t> value(size / sizeof(wchar_t) + 1);
    if (RegGetValueW(root, key, name, flags, nullptr, value.data(), &size) != ERROR_SUCCESS) return {};
    return value.data();
}

static std::wstring normalize(std::wstring dir) {
    const auto first = dir.find_first_not_of(L" \t\"");
    if (first == dir.npos) return {};
    dir = dir.substr(first, dir.find_last_not_of(L" \t\"") - first + 1);
    DWORD count = ExpandEnvironmentStringsW(dir.c_str(), nullptr, 0);
    std::vector<wchar_t> expanded(count);
    if (count && ExpandEnvironmentStringsW(dir.c_str(), expanded.data(), count) == count) dir = expanded.data();
    for (auto& c : dir) if (c == L'/') c = L'\\';
    while (dir.size() > 3 && dir.back() == L'\\') dir.pop_back();
    return dir;
}

static bool same(const std::wstring& a, const std::wstring& b) {
    return !a.empty() && CompareStringOrdinal(a.c_str(), -1, b.c_str(), -1, TRUE) == CSTR_EQUAL;
}

static bool hasOtherCommand(const std::wstring& dir) {
    // Do not contact network shares while planning an install.
    if (dir.size() < 3 || dir[1] != L':' || dir[2] != L'\\' ||
        GetDriveTypeW(dir.substr(0, 3).c_str()) != DRIVE_FIXED) return false;
    for (auto name : { L"\\drivio.exe", L"\\drivio.com", L"\\drivio.cmd", L"\\drivio.bat" }) {
        DWORD attrs = GetFileAttributesW((dir + name).c_str());
        if (attrs != INVALID_FILE_ATTRIBUTES && !(attrs & FILE_ATTRIBUTE_DIRECTORY)) return true;
    }
    return false;
}

static bool selected(MSIHANDLE session, const wchar_t* feature) {
    INSTALLSTATE installed, action;
    if (MsiGetFeatureStateW(session, feature, &installed, &action) != ERROR_SUCCESS) return false;
    return (action == INSTALLSTATE_UNKNOWN ? installed : action) == INSTALLSTATE_LOCAL;
}

extern "C" __declspec(dllexport) UINT WINAPI PlanCliPath(MSIHANDLE session) {
    try {
        if (!selected(session, L"Main")) return ERROR_SUCCESS;
        bool want = selected(session, L"CliPath");
        auto forced = property(session, L"DRIVIO_INSTALL_CLI_PATH");
        if (forced.empty()) forced = property(session, L"DRIVIO_BUNDLE_CLI_PATH");
        if (!forced.empty()) {
            if (forced != L"0" && forced != L"1") return ERROR_INVALID_DATA;
            want = forced == L"1";
            if (MsiSetFeatureStateW(session, L"CliPath", want ? INSTALLSTATE_LOCAL : INSTALLSTATE_ABSENT) != ERROR_SUCCESS)
                return ERROR_INSTALL_FAILURE;
        }
        const auto target = normalize(property(session, L"COMMANDDIR"));
        const auto app = normalize(property(session, L"INSTALLFOLDER"));
        if (target.empty() || app.empty()) return ERROR_INSTALL_FAILURE;
        const auto owner = normalize(registry(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Drivio\\Installation", L"CliPathOwned"));
        const auto previous = normalize(property(session, L"DRIVIO_PREVIOUS_INSTALL_FOLDER"));
        bool external = false;
        for (bool machine : {true, false}) {
            auto path = machine ? registry(HKEY_LOCAL_MACHINE, L"SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Environment", L"Path")
                                : registry(HKEY_CURRENT_USER, L"Environment", L"Path");
            size_t begin = 0;
            while (begin < path.size()) {
                const auto end = path.find(L';', begin);
                auto dir = normalize(path.substr(begin, end == path.npos ? end : end - begin));
                if (same(dir, target)) {
                    if (!machine || !same(owner, target)) external = true;
                } else if (same(dir, app) || (!same(dir, previous) && hasOtherCommand(dir))) {
                    external = true;
                }
                if (end == path.npos) break;
                begin = end + 1;
            }
        }
        // Only this hidden feature owns an Environment row. MSI handles removal and rollback.
        return MsiSetFeatureStateW(session, L"CliPathEntry", want && !external ? INSTALLSTATE_LOCAL : INSTALLSTATE_ABSENT);
    } catch (...) {
        return ERROR_INSTALL_FAILURE;
    }
}
