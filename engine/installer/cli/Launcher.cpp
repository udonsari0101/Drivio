#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdio>
#include <string>
#include <vector>

// This directory is on machine PATH even when the application is installed elsewhere.
static BOOL WINAPI consoleSignal(DWORD event) { return event == CTRL_C_EVENT || event == CTRL_BREAK_EVENT; }

int wmain() {
    const wchar_t* key = L"SOFTWARE\\Drivio\\Installation";
    DWORD size = 0;
    if (RegGetValueW(HKEY_LOCAL_MACHINE, key, L"InstallFolder", RRF_RT_REG_SZ,
                     nullptr, nullptr, &size) != ERROR_SUCCESS) return ERROR_FILE_NOT_FOUND;
    std::vector<wchar_t> buffer(size / sizeof(wchar_t) + 1);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, key, L"InstallFolder", RRF_RT_REG_SZ,
                     nullptr, buffer.data(), &size) != ERROR_SUCCESS) return ERROR_FILE_NOT_FOUND;
    std::wstring exe(buffer.data());
    if (exe.empty()) return ERROR_PATH_NOT_FOUND;
    if (exe.back() != L'\\') exe += L'\\';
    exe += L"Drivio.Cli.exe";
    // Pass the original command line and inherited console/redirected handles intact.
    std::wstring args(GetCommandLineW());
    STARTUPINFOW start{};
    start.cb = sizeof(start);
    PROCESS_INFORMATION child{};
    if (!CreateProcessW(exe.c_str(), args.data(), nullptr, nullptr, TRUE, 0, nullptr, nullptr, &start, &child)) {
        DWORD error = GetLastError();
        std::fwprintf(stderr, L"Cannot start Drivio CLI (Windows error %lu).\n", error);
        return static_cast<int>(error);
    }
    CloseHandle(child.hThread);
    // The CLI handles Ctrl+C. Keep waiting for its cleanup and return its actual exit code.
    SetConsoleCtrlHandler(consoleSignal, TRUE);
    WaitForSingleObject(child.hProcess, INFINITE);
    DWORD result = 1;
    GetExitCodeProcess(child.hProcess, &result);
    CloseHandle(child.hProcess);
    return static_cast<int>(result);
}
