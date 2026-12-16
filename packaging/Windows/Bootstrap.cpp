#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shellapi.h>
#define NETHOST_USE_AS_STATIC
#include <nethost.h>
#include <hostfxr.h>
int ExecuteChild(void* info);
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>
#include "include/cef_sandbox_win.h"
#include "include/cef_version.h"

namespace fs = std::filesystem;
static void* sandbox;

extern "C" __declspec(dllexport) void* GetCefSandboxInfo() {
    return sandbox;
}

static int Start(const fs::path& exe, void* info, cef_version_info_t* version) {
    if (!info || !version || version->size < sizeof(*version) ||
        strcmp(version->sandbox_compat_hash, CEF_SANDBOX_COMPAT_HASH) != 0) {
        fprintf(stderr, "CEF bootstrap sandbox mismatch. Expected %s, got %.16s.\n",
                CEF_SANDBOX_COMPAT_HASH, version && version->size >= sizeof(*version) ? version->sandbox_compat_hash : "unknown");
        return 1;
    }
    sandbox = info;
    int count = 0;
    auto argv = CommandLineToArgvW(GetCommandLineW(), &count);
    if (!argv) return 1;
    bool child = false;
    for (int i = 1; i < count && wcscmp(argv[i], L"--"); ++i) {
        if (!wcsncmp(argv[i], L"--type=", 7)) child = true;
        if (!wcscmp(argv[i], L"--no-sandbox")) return 1;
    }
    if (child) {
        std::ifstream config(exe.wstring() + L".cef");
        std::string line;
        std::getline(config, line);
        if (line.compare(0, 3, "\xef\xbb\xbf") == 0) line.erase(0, 3);
        auto relative = fs::u8path(line);
        if (relative.empty() || relative.has_root_path()) return 1;
        for (const auto& part : relative) {
            if (part == L"..") return 1;
        }
        auto target = (exe.parent_path() / relative / L"libcef.dll").lexically_normal();
        LocalFree(argv);
        if (!LoadLibraryExW(target.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS)) {
            fwprintf(stderr, L"Cannot load CEF from %s (%lu).\n", target.c_str(), GetLastError());
            return 1;
        }
        return ExecuteChild(info);
    }

    wchar_t host[32768];
    size_t capacity = _countof(host);
    if (get_hostfxr_path(host, &capacity, nullptr)) return 1;
    auto library = LoadLibraryExW(host, nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!library) return 1;
    auto initialize = reinterpret_cast<hostfxr_initialize_for_dotnet_command_line_fn>(
        GetProcAddress(library, "hostfxr_initialize_for_dotnet_command_line"));
    auto set = reinterpret_cast<hostfxr_set_runtime_property_value_fn>(
        GetProcAddress(library, "hostfxr_set_runtime_property_value"));
    auto run = reinterpret_cast<hostfxr_run_app_fn>(GetProcAddress(library, "hostfxr_run_app"));
    auto close = reinterpret_cast<hostfxr_close_fn>(GetProcAddress(library, "hostfxr_close"));
    if (!initialize || !set || !run || !close) return 1;
    auto root = fs::path(host).parent_path().parent_path().parent_path().parent_path();
    auto target = exe.parent_path() / L"managed" / exe.stem();
    target += L".dll";
    if (!fs::is_regular_file(target)) {
        fwprintf(stderr, L"Missing managed entry: %s\n", target.c_str());
        LocalFree(argv);
        return 1;
    }
    hostfxr_initialize_parameters options{sizeof(options), exe.c_str(), root.c_str()};
    hostfxr_handle context = nullptr;
    std::vector<const wchar_t*> arguments(argv, argv + count);
    arguments[0] = target.c_str();
    int code = initialize(count, arguments.data(), &options, &context);
    if (code == 0) {
        // Keep application content and plugins relative to the executable.
        auto base = exe.parent_path() / L"";
        code = set(context, L"APP_CONTEXT_BASE_DIRECTORY", base.c_str());
        if (code == 0) code = run(context);
        close(context);
    }
    LocalFree(argv);
    return code;
}

static int Run(void* sandbox_info, cef_version_info_t* version_info) {
    wchar_t path[32768];
    auto size = GetModuleFileNameW(nullptr, path, _countof(path));
    if (!size || size == _countof(path)) return 1;
    try {
        return Start(path, sandbox_info, version_info);
    } catch (const std::exception& error) {
        fprintf(stderr, "CEF bootstrap failed: %s\n", error.what());
        return 1;
    }
}

int RunWinMain(HINSTANCE, LPWSTR, int, void* sandbox_info, cef_version_info_t* version_info) {
    return Run(sandbox_info, version_info);
}

int RunConsoleMain(int, char**, void* sandbox_info, cef_version_info_t* version_info) {
    return Run(sandbox_info, version_info);
}
