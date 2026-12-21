#include <windows.h>
#include <commctrl.h>
#include <msiquery.h>
#include <atomic>
#include <BootstrapperApplicationTypes.h>
#include <BAFunctions.h>

#ifdef _M_IX86
#pragma comment(linker, "/export:BAFunctionsCreate=_BAFunctionsCreate@8")
#pragma comment(linker, "/export:BAFunctionsDestroy=_BAFunctionsDestroy@8")
#endif

namespace
{
    std::atomic<HWND> window{nullptr};
    std::atomic<bool> restore{false};
    UINT restoreMessage = 0;
    bool interactive = false;

    HRESULT WINAPI Handle(BA_FUNCTIONS_MESSAGE message, LPVOID args, LPVOID results, LPVOID)
    {
        // The cached MSI being removed during a major upgrade can still use Restart Manager.
        // Reply before the UI-only guard: a passive update must never approve closing Explorer.
        if (message == BA_FUNCTIONS_MESSAGE_ONEXECUTEFILESINUSE)
        {
            const auto request = static_cast<const BA_ONEXECUTEFILESINUSE_ARGS*>(args);
            if (request->source != BOOTSTRAPPER_FILES_IN_USE_TYPE_MSI_RM) return E_NOTIMPL;

            auto response = static_cast<BA_ONEXECUTEFILESINUSE_RESULTS*>(results);
            // For RMFILESINUSE only, IDIGNORE keeps applications open and lets Windows defer
            // locked files. Never override cancellation, errors or an explicit retry.
            if (response->nResult == IDNOACTION || response->nResult == IDOK)
                response->nResult = IDIGNORE;
            return S_OK;
        }

        if (!interactive) return E_NOTIMPL;
        HWND hwnd = window.load();
        switch (message)
        {
        case BA_FUNCTIONS_MESSAGE_ONTHEMELOADED:
            window = static_cast<BA_FUNCTIONS_ONTHEMELOADED_ARGS*>(args)->hWnd;
            return S_OK;
        case BA_FUNCTIONS_MESSAGE_ONELEVATEBEGIN:
            restore = hwnd && IsWindowVisible(hwnd) && !IsIconic(hwnd)
                && GetAncestor(GetForegroundWindow(), GA_ROOTOWNER) == GetAncestor(hwnd, GA_ROOTOWNER);
            return S_OK;
        case BA_FUNCTIONS_MESSAGE_ONELEVATECOMPLETE:
            if (restore.exchange(false) && SUCCEEDED(static_cast<BA_ONELEVATECOMPLETE_ARGS*>(args)->hrStatus))
                PostMessageW(hwnd, restoreMessage, reinterpret_cast<WPARAM>(GetForegroundWindow()), 0);
            return S_OK;
        case BA_FUNCTIONS_MESSAGE_WNDPROC:
        {
            auto msg = static_cast<BA_FUNCTIONS_WNDPROC_ARGS*>(args);
            if (msg->uMsg != restoreMessage || msg->hWnd != hwnd) return E_NOTIMPL;
            auto response = static_cast<BA_FUNCTIONS_WNDPROC_RESULTS*>(results);
            response->fProcessed = TRUE;
            response->lResult = 0;
            HWND foreground = GetForegroundWindow();
            if (IsWindowVisible(hwnd) && !IsIconic(hwnd) && foreground != hwnd
                && (!foreground || !msg->wParam || foreground == reinterpret_cast<HWND>(msg->wParam)))
            {
                if (!SetForegroundWindow(hwnd))
                {
                    FLASHWINFO flash{sizeof(flash), hwnd, FLASHW_TRAY, 2, 0};
                    FlashWindowEx(&flash);
                }
            }
            return S_OK;
        }
        default:
            return E_NOTIMPL;
        }
    }
}

extern "C" __declspec(dllexport) HRESULT WINAPI BAFunctionsCreate(const BA_FUNCTIONS_CREATE_ARGS* args, BA_FUNCTIONS_CREATE_RESULTS* results)
{
    restoreMessage = RegisterWindowMessageW(L"Drivio.Setup.RestoreAfterElevation.1");
    interactive = restoreMessage && args->pCommand && args->pCommand->display == BOOTSTRAPPER_DISPLAY_FULL;
    results->pfnBAFunctionsProc = Handle;
    results->pvBAFunctionsProcContext = nullptr;
    return S_OK;
}

extern "C" __declspec(dllexport) void WINAPI BAFunctionsDestroy(const BA_FUNCTIONS_DESTROY_ARGS*, BA_FUNCTIONS_DESTROY_RESULTS*)
{
    window = nullptr;
    restore = false;
}
