#include <Windows.h>
#include <Shellapi.h>

#include <cstdio>
#include <filesystem>
#include <string>

namespace
{
    constexpr wchar_t HookDllName[] = L"ClipboardAccessControl.NativeHookDll.dll";
    using ShutdownProc = void(__cdecl*)();

    std::filesystem::path GetDllPath()
    {
        wchar_t buffer[MAX_PATH]{};
        GetModuleFileNameW(nullptr, buffer, MAX_PATH);
        auto path = std::filesystem::path(buffer).parent_path();
        return path / HookDllName;
    }

    std::filesystem::path GetLogPath()
    {
        wchar_t buffer[MAX_PATH]{};
        GetModuleFileNameW(nullptr, buffer, MAX_PATH);
        return std::filesystem::path(buffer).parent_path() / L"ClipboardAccessControl.NativeHookHost.log";
    }

    void Log(const wchar_t* message, DWORD code = 0)
    {
        FILE* file = nullptr;
        if (_wfopen_s(&file, GetLogPath().c_str(), L"a, ccs=UTF-8") != 0 || !file)
        {
            return;
        }
        SYSTEMTIME time{};
        GetLocalTime(&time);
        fwprintf(file, L"%02u:%02u:%02u.%03u %s code=%lu\n", time.wHour, time.wMinute, time.wSecond, time.wMilliseconds, message, code);
        fclose(file);
    }

}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    int argc = 0;
    auto argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    std::wstring stopEventName;
    for (int i = 1; argv && i < argc; ++i)
    {
        constexpr wchar_t prefix[] = L"--stop-event=";
        const std::wstring arg = argv[i];
        if (arg.rfind(prefix, 0) == 0)
        {
            stopEventName = arg.substr(wcslen(prefix));
        }
    }

    HANDLE stopEvent = nullptr;
    if (!stopEventName.empty())
    {
        stopEvent = OpenEventW(SYNCHRONIZE, FALSE, stopEventName.c_str());
    }

    const auto dllPath = GetDllPath();
    auto dll = LoadLibraryW(dllPath.c_str());
    if (!dll)
    {
        Log(L"LoadLibrary failed", GetLastError());
        return 2;
    }

    auto proc = reinterpret_cast<HOOKPROC>(GetProcAddress(dll, "CacGetMessageProc"));
    if (!proc)
    {
        proc = reinterpret_cast<HOOKPROC>(GetProcAddress(dll, "_CacGetMessageProc@12"));
    }
    auto shutdown = reinterpret_cast<ShutdownProc>(GetProcAddress(dll, "CacShutdown"));
    if (!proc)
    {
        Log(L"GetProcAddress failed", GetLastError());
        FreeLibrary(dll);
        return 3;
    }

    auto hook = SetWindowsHookExW(WH_GETMESSAGE, proc, dll, 0);
    if (!hook)
    {
        Log(L"SetWindowsHookEx failed", GetLastError());
        FreeLibrary(dll);
        return 4;
    }

    MSG message{};
    bool running = true;
    while (running)
    {
        const HANDLE handles[] = { stopEvent };
        const DWORD wait = stopEvent
            ? MsgWaitForMultipleObjects(1, handles, FALSE, INFINITE, QS_ALLINPUT)
            : MsgWaitForMultipleObjects(0, nullptr, FALSE, INFINITE, QS_ALLINPUT);

        if (stopEvent && wait == WAIT_OBJECT_0)
        {
            break;
        }

        while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
        {
            if (message.message == WM_QUIT)
            {
                running = false;
                break;
            }

            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
    }

    if (!UnhookWindowsHookEx(hook))
    {
        Log(L"UnhookWindowsHookEx failed", GetLastError());
    }

    if (shutdown)
    {
        shutdown();
    }
    else
    {
        Log(L"CacShutdown not found");
    }
    if (stopEvent)
    {
        CloseHandle(stopEvent);
    }

    if (!FreeLibrary(dll))
    {
        Log(L"FreeLibrary failed", GetLastError());
    }

    return 0;
}
