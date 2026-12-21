// Exercise the actual BAFunctions DLL from the setup EXE without running Setup or touching Explorer.
#include <windows.h>
#include <msiquery.h>
#include <BootstrapperApplicationTypes.h>
#include <BAFunctions.h>
#include <cstdio>
#include <initializer_list>

int wmain(int argc, wchar_t** argv)
{
    if (argc != 2) return 1;
    HMODULE module = LoadLibraryExW(argv[1], nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR);
    if (!module) return 2;
    auto create = reinterpret_cast<PFN_BA_FUNCTIONS_CREATE>(GetProcAddress(module, "BAFunctionsCreate"));
    auto destroy = reinterpret_cast<PFN_BA_FUNCTIONS_DESTROY>(GetProcAddress(module, "BAFunctionsDestroy"));
    if (!create || !destroy) return 3;

    int count = 0;
    for (auto display : { BOOTSTRAPPER_DISPLAY_FULL, BOOTSTRAPPER_DISPLAY_PASSIVE, BOOTSTRAPPER_DISPLAY_NONE })
    {
        BOOTSTRAPPER_COMMAND command{};
        command.cbSize = sizeof(command);
        command.display = display;
        BA_FUNCTIONS_CREATE_ARGS args{};
        args.cbSize = sizeof(args);
        args.pCommand = &command;
        BA_FUNCTIONS_CREATE_RESULTS functions{};
        functions.cbSize = sizeof(functions);
        if (FAILED(create(&args, &functions)) || !functions.pfnBAFunctionsProc) return 4;

        for (auto source : { BOOTSTRAPPER_FILES_IN_USE_TYPE_MSI_RM, BOOTSTRAPPER_FILES_IN_USE_TYPE_MSI,
                             BOOTSTRAPPER_FILES_IN_USE_TYPE_NETFX })
        {
            for (int initial : { IDNOACTION, IDOK, IDCANCEL, IDRETRY, IDIGNORE, IDNO, IDERROR })
            {
                BA_ONEXECUTEFILESINUSE_ARGS request{};
                request.dwApiVersion = WIX_5_BOOTSTRAPPER_APPLICATION_API_VERSION;
                request.wzPackageId = L"Drivio";
                request.source = source;
                BA_ONEXECUTEFILESINUSE_RESULTS response{};
                response.dwApiVersion = WIX_5_BOOTSTRAPPER_APPLICATION_API_VERSION;
                response.nResult = initial;
                functions.pfnBAFunctionsProc(BA_FUNCTIONS_MESSAGE_ONEXECUTEFILESINUSE, &request, &response,
                    functions.pvBAFunctionsProcContext);
                const bool decline = source == BOOTSTRAPPER_FILES_IN_USE_TYPE_MSI_RM &&
                    (initial == IDNOACTION || initial == IDOK);
                if (response.nResult != (decline ? IDIGNORE : initial))
                {
                    std::fprintf(stderr, "display=%d source=%d initial=%d response=%d\n",
                        static_cast<int>(display), static_cast<int>(source), initial, response.nResult);
                    return 5;
                }
                ++count;
            }
        }
        BA_FUNCTIONS_DESTROY_ARGS teardown{};
        teardown.cbSize = sizeof(teardown);
        BA_FUNCTIONS_DESTROY_RESULTS results{};
        results.cbSize = sizeof(results);
        destroy(&teardown, &results);
    }
    FreeLibrary(module);
    std::printf("Passed %d setup files-in-use callback cases.\n", count);
    return 0;
}