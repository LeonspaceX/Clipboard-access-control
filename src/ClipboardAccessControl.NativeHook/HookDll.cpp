#include "NativeProtocol.h"
#include <MinHook.h>

#include <Objbase.h>
#include <Ole2.h>

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <deque>
#include <memory>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>

using GetClipboardDataFn = HANDLE(WINAPI*)(UINT);
using OleGetClipboardFn = HRESULT(WINAPI*)(IDataObject**);

namespace
{
    HINSTANCE g_instance = nullptr;
    std::once_flag g_installOnce;
    GetClipboardDataFn g_originalGetClipboardData = nullptr;
    OleGetClipboardFn g_originalOleGetClipboard = nullptr;
    thread_local bool g_insideHook = false;

    struct ApprovalRequest
    {
        ApprovalRequest(std::wstring api, HWND window) : apiName(std::move(api)), windowHandle(window)
        {
            completedEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        }

        ~ApprovalRequest()
        {
            if (completedEvent)
            {
                CloseHandle(completedEvent);
            }
        }

        std::wstring apiName;
        HWND windowHandle = nullptr;
        HANDLE completedEvent = nullptr;
        std::atomic<bool> completed{ false };
        cac::Decision decision = cac::Decision::Deny;
    };

    std::mutex g_queueMutex;
    std::condition_variable g_queueChanged;
    std::deque<std::shared_ptr<ApprovalRequest>> g_requestQueue;
    std::thread g_workerThread;
    std::atomic<bool> g_workerStarted{ false };
    std::atomic<bool> g_workerStopping{ false };
    HANDLE g_enabledEvent = nullptr;

    std::atomic<bool> g_hooksInstalled{ false };
    std::atomic<long> g_activeHookCalls{ 0 };
    std::atomic<long> g_activeDllCalls{ 0 };
    std::atomic<bool> g_unloadRequested{ false };
    std::atomic<bool> g_selfUnloadStarted{ false };
    HANDLE g_shutdownEvent = nullptr;
    HANDLE g_unloadMonitorThread = nullptr;
    DWORD g_unloadMonitorThreadId = 0;
    HMODULE g_selfReference = nullptr;

    struct ReentrancyReset
    {
        ~ReentrancyReset()
        {
            g_insideHook = false;
        }
    };

    std::wstring LogPath()
    {
        wchar_t modulePath[MAX_PATH]{};
        if (g_instance && GetModuleFileNameW(g_instance, modulePath, MAX_PATH) > 0)
        {
            std::wstring path(modulePath);
            const auto slash = path.find_last_of(L"\\/");
            if (slash != std::wstring::npos)
            {
                return path.substr(0, slash + 1) + L"ClipboardAccessControl.NativeHook.log";
            }
        }

        return L"ClipboardAccessControl.NativeHook.log";
    }

    void Log(const wchar_t* format, ...)
    {
        auto path = LogPath();
        FILE* file = nullptr;
        if (_wfopen_s(&file, path.c_str(), L"a, ccs=UTF-8") != 0 || !file)
        {
            return;
        }

        SYSTEMTIME time{};
        GetLocalTime(&time);
        fwprintf(file, L"%02u:%02u:%02u.%03u pid=%lu tid=%lu ", time.wHour, time.wMinute, time.wSecond, time.wMilliseconds, GetCurrentProcessId(), GetCurrentThreadId());

        va_list args;
        va_start(args, format);
        vfwprintf(file, format, args);
        va_end(args);
        fwprintf(file, L"\n");
        fclose(file);
    }

    struct ActiveHookCall
    {
        ActiveHookCall()
        {
            g_activeHookCalls.fetch_add(1, std::memory_order_acq_rel);
        }

        ~ActiveHookCall()
        {
            g_activeHookCalls.fetch_sub(1, std::memory_order_acq_rel);
        }
    };

    struct ActiveDllCall
    {
        ActiveDllCall()
        {
            g_activeDllCalls.fetch_add(1, std::memory_order_acq_rel);
        }

        ~ActiveDllCall()
        {
            g_activeDllCalls.fetch_sub(1, std::memory_order_acq_rel);
        }
    };

    std::string WideToUtf8(const std::wstring& value)
    {
        if (value.empty())
        {
            return {};
        }

        const auto size = WideCharToMultiByte(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), nullptr, 0, nullptr, nullptr);
        std::string result(size, '\0');
        WideCharToMultiByte(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), result.data(), size, nullptr, nullptr);
        return result;
    }

    std::wstring Utf8ToWide(const std::string& value)
    {
        if (value.empty())
        {
            return {};
        }

        const auto size = MultiByteToWideChar(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), nullptr, 0);
        std::wstring result(size, L'\0');
        MultiByteToWideChar(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), result.data(), size);
        return result;
    }

    std::wstring MakeRequestId()
    {
        GUID guid{};
        if (CoCreateGuid(&guid) != S_OK)
        {
            return std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64());
        }

        wchar_t buffer[64]{};
        swprintf_s(buffer, L"%08lX-%04hX-%04hX-%02hhX%02hhX-%02hhX%02hhX%02hhX%02hhX%02hhX%02hhX",
            guid.Data1, guid.Data2, guid.Data3,
            guid.Data4[0], guid.Data4[1], guid.Data4[2], guid.Data4[3],
            guid.Data4[4], guid.Data4[5], guid.Data4[6], guid.Data4[7]);
        return buffer;
    }

    std::wstring JsonEscape(const std::wstring& value)
    {
        std::wstring escaped;
        escaped.reserve(value.size() + 8);
        for (const auto ch : value)
        {
            switch (ch)
            {
            case L'\\': escaped += L"\\\\"; break;
            case L'\"': escaped += L"\\\""; break;
            case L'\n': escaped += L"\\n"; break;
            case L'\r': escaped += L"\\r"; break;
            case L'\t': escaped += L"\\t"; break;
            default: escaped += ch; break;
            }
        }
        return escaped;
    }

    HWND FindLikelyWindowForCurrentThread()
    {
        auto active = GetActiveWindow();
        if (active)
        {
            return active;
        }

        struct EnumState
        {
            HWND window = nullptr;
        } state;

        EnumThreadWindows(GetCurrentThreadId(), [](HWND hwnd, LPARAM lParam) -> BOOL
        {
            if (!IsWindowVisible(hwnd))
            {
                return TRUE;
            }

            auto* enumState = reinterpret_cast<EnumState*>(lParam);
            enumState->window = hwnd;
            return FALSE;
        }, reinterpret_cast<LPARAM>(&state));
        return state.window;
    }

    std::string BuildRequestJson(const wchar_t* apiName, HWND windowHandle)
    {
        const auto requestId = MakeRequestId();
        std::wstringstream stream;
        stream << L"{"
            << L"\"requestId\":\"" << JsonEscape(requestId) << L"\","
            << L"\"processId\":" << GetCurrentProcessId() << L","
            << L"\"threadId\":" << GetCurrentThreadId() << L","
            << L"\"windowHandle\":" << reinterpret_cast<unsigned long long>(windowHandle) << L","
            << L"\"apiName\":\"" << apiName << L"\""
            << L"}\n";
        return WideToUtf8(stream.str());
    }

    cac::Decision ParseDecision(const std::wstring& response)
    {
        return response.find(L"\"decision\":2") != std::wstring::npos
            ? cac::Decision::Deny
            : cac::Decision::Allow;
    }

    cac::Decision AskController(const wchar_t* apiName, HWND windowHandle)
    {
        HANDLE pipe = CreateFileW(
            cac::PipeName,
            GENERIC_READ | GENERIC_WRITE,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);

        if (pipe == INVALID_HANDLE_VALUE)
        {
            Log(L"pipe open failed for %s, gle=%lu, default deny", apiName, GetLastError());
            return cac::Decision::Deny;
        }

        const auto request = BuildRequestJson(apiName, windowHandle);
        DWORD bytesWritten = 0;
        if (!WriteFile(pipe, request.data(), static_cast<DWORD>(request.size()), &bytesWritten, nullptr))
        {
            Log(L"pipe write failed for %s, gle=%lu, default deny", apiName, GetLastError());
            CloseHandle(pipe);
            return cac::Decision::Deny;
        }

        char buffer[1024]{};
        DWORD bytesRead = 0;
        const auto ok = ReadFile(pipe, buffer, sizeof(buffer) - 1, &bytesRead, nullptr);
        const auto gle = GetLastError();
        CloseHandle(pipe);
        if (!ok || bytesRead == 0)
        {
            Log(L"pipe read failed for %s, ok=%d gle=%lu bytes=%lu, default deny", apiName, ok ? 1 : 0, gle, bytesRead);
            return cac::Decision::Deny;
        }

        const auto decision = ParseDecision(Utf8ToWide(std::string(buffer, bytesRead)));
        return decision;
    }

    bool IsControllerEnabled()
    {
        if (!g_enabledEvent)
        {
            g_enabledEvent = OpenEventW(SYNCHRONIZE, FALSE, cac::EnabledEventName);
        }

        if (!g_enabledEvent)
        {
            return false;
        }

        const auto wait = WaitForSingleObject(g_enabledEvent, 0);
        if (wait == WAIT_OBJECT_0)
        {
            return true;
        }

        if (wait == WAIT_TIMEOUT)
        {
            return false;
        }

        CloseHandle(g_enabledEvent);
        g_enabledEvent = nullptr;
        return false;
    }

    void WorkerMain()
    {
        while (!g_workerStopping.load(std::memory_order_acquire))
        {
            std::shared_ptr<ApprovalRequest> request;
            {
                std::unique_lock lock(g_queueMutex);
                g_queueChanged.wait(lock, []
                {
                    return g_workerStopping.load(std::memory_order_acquire) || !g_requestQueue.empty();
                });

                if (g_workerStopping.load(std::memory_order_acquire) && g_requestQueue.empty())
                {
                    break;
                }

                request = std::move(g_requestQueue.front());
                g_requestQueue.pop_front();
            }

            request->decision = AskController(request->apiName.c_str(), request->windowHandle);
            request->completed.store(true, std::memory_order_release);
            SetEvent(request->completedEvent);
        }
    }

    void EnsureWorkerStarted()
    {
        bool expected = false;
        if (!g_workerStarted.compare_exchange_strong(expected, true, std::memory_order_acq_rel))
        {
            return;
        }

        g_workerStopping.store(false, std::memory_order_release);
        g_workerThread = std::thread(WorkerMain);
    }

    void StopWorker(bool wait)
    {
        g_workerStopping.store(true, std::memory_order_release);
        g_queueChanged.notify_all();
        if (wait && g_workerThread.joinable())
        {
            g_workerThread.join();
        }
        else if (!wait && g_workerThread.joinable())
        {
            g_workerThread.detach();
        }
    }

    cac::Decision RequestDecisionViaWorker(const wchar_t* apiName)
    {
        EnsureWorkerStarted();
        auto request = std::make_shared<ApprovalRequest>(apiName, FindLikelyWindowForCurrentThread());
        if (!request->completedEvent)
        {
            Log(L"CreateEvent failed for %s, gle=%lu, default deny", apiName, GetLastError());
            return cac::Decision::Deny;
        }

        {
            std::lock_guard lock(g_queueMutex);
            g_requestQueue.push_back(request);
        }
        g_queueChanged.notify_one();

        const auto deadline = GetTickCount64() + cac::DecisionTimeoutMs;
        HANDLE handles[] = { request->completedEvent };
        for (;;)
        {
            const auto now = GetTickCount64();
            if (now >= deadline)
            {
                Log(L"approval wait timeout for %s, default deny", apiName);
                return cac::Decision::Deny;
            }

            const auto remaining = static_cast<DWORD>(deadline - now);
            const auto wait = MsgWaitForMultipleObjects(1, handles, FALSE, remaining, QS_ALLINPUT);
            if (wait == WAIT_OBJECT_0)
            {
                return request->completed.load(std::memory_order_acquire) ? request->decision : cac::Decision::Deny;
            }
            if (wait == WAIT_OBJECT_0 + 1)
            {
                MSG message{};
                while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
                continue;
            }

            Log(L"approval wait failed for %s, wait=%lu gle=%lu, default deny", apiName, wait, GetLastError());
            return cac::Decision::Deny;
        }
    }

    bool IsMinHookSuccess(MH_STATUS status)
    {
        return status == MH_OK || status == MH_ERROR_ALREADY_INITIALIZED || status == MH_ERROR_ENABLED;
    }

    void LogMinHookStatus(const wchar_t* action, MH_STATUS status)
    {
        Log(L"%s: %S (%d)", action, MH_StatusToString(status), static_cast<int>(status));
    }

    bool InstallMinHookApi(const wchar_t* moduleName, const char* functionName, void* detour, void** original)
    {
        void* target = nullptr;
        auto status = MH_CreateHookApiEx(moduleName, functionName, detour, original, &target);
        if (status != MH_OK && status != MH_ERROR_ALREADY_CREATED)
        {
            Log(L"MinHook create %s!%S failed: %S (%d)", moduleName, functionName, MH_StatusToString(status), static_cast<int>(status));
            return false;
        }

        status = MH_EnableHook(target);
        if (status != MH_OK && status != MH_ERROR_ENABLED)
        {
            Log(L"MinHook enable %s!%S failed: %S (%d)", moduleName, functionName, MH_StatusToString(status), static_cast<int>(status));
            return false;
        }

        return true;
    }

    void UninstallHooks()
    {
        if (!g_hooksInstalled.exchange(false, std::memory_order_acq_rel))
        {
            return;
        }

        auto status = MH_DisableHook(MH_ALL_HOOKS);
        if (status != MH_OK)
        {
            LogMinHookStatus(L"MinHook disable all", status);
        }

        status = MH_Uninitialize();
        if (status != MH_OK)
        {
            LogMinHookStatus(L"MinHook uninitialize", status);
        }
    }

    HANDLE CallOriginalGetClipboardData(UINT format)
    {
        return g_originalGetClipboardData ? g_originalGetClipboardData(format) : nullptr;
    }

    HRESULT CallOriginalOleGetClipboard(IDataObject** dataObject)
    {
        return g_originalOleGetClipboard ? g_originalOleGetClipboard(dataObject) : E_FAIL;
    }

    void StartUnloadMonitor();

    HANDLE WINAPI HookedGetClipboardData(UINT format)
    {
        ActiveDllCall activeDllCall;
        ActiveHookCall activeCall;
        if (g_unloadRequested.load(std::memory_order_acquire) || !g_originalGetClipboardData || g_insideHook || !IsControllerEnabled())
        {
            return CallOriginalGetClipboardData(format);
        }

        g_insideHook = true;
        const ReentrancyReset reset;
        if (RequestDecisionViaWorker(L"GetClipboardData") == cac::Decision::Deny)
        {
            SetLastError(ERROR_ACCESS_DENIED);
            return nullptr;
        }

        return CallOriginalGetClipboardData(format);
    }

    HRESULT WINAPI HookedOleGetClipboard(IDataObject** dataObject)
    {
        ActiveDllCall activeDllCall;
        ActiveHookCall activeCall;
        if (g_unloadRequested.load(std::memory_order_acquire) || !g_originalOleGetClipboard || g_insideHook || !IsControllerEnabled())
        {
            return CallOriginalOleGetClipboard(dataObject);
        }

        g_insideHook = true;
        const ReentrancyReset reset;
        if (RequestDecisionViaWorker(L"OleGetClipboard") == cac::Decision::Deny)
        {
            return E_ACCESSDENIED;
        }

        return CallOriginalOleGetClipboard(dataObject);
    }

    void InstallHooks()
    {
        std::call_once(g_installOnce, []
        {
            auto status = MH_Initialize();
            if (!IsMinHookSuccess(status))
            {
                LogMinHookStatus(L"MinHook initialize", status);
                return;
            }

            const auto getClipboardDataInstalled = InstallMinHookApi(L"user32.dll", "GetClipboardData", reinterpret_cast<void*>(&HookedGetClipboardData), reinterpret_cast<void**>(&g_originalGetClipboardData));
            const auto oleGetClipboardInstalled = InstallMinHookApi(L"ole32.dll", "OleGetClipboard", reinterpret_cast<void*>(&HookedOleGetClipboard), reinterpret_cast<void**>(&g_originalOleGetClipboard));
            g_hooksInstalled.store(getClipboardDataInstalled || oleGetClipboardInstalled, std::memory_order_release);
            EnsureWorkerStarted();
            StartUnloadMonitor();
        });
    }

    void WaitForNoActiveDllCalls()
    {
        for (;;)
        {
            const auto activeHookCalls = g_activeHookCalls.load(std::memory_order_acquire);
            const auto activeDllCalls = g_activeDllCalls.load(std::memory_order_acquire);
            if (activeHookCalls == 0 && activeDllCalls == 0)
            {
                return;
            }

            Sleep(10);
        }
    }

    void SelfUnload()
    {
        if (g_selfUnloadStarted.exchange(true, std::memory_order_acq_rel))
        {
            return;
        }

        g_unloadRequested.store(true, std::memory_order_release);

        StopWorker(true);

        UninstallHooks();

        WaitForNoActiveDllCalls();

        auto moduleToRelease = g_selfReference ? g_selfReference : g_instance;
        FreeLibraryAndExitThread(moduleToRelease, 0);
    }

    DWORD WINAPI UnloadMonitorMain(LPVOID)
    {
        const auto wait = WaitForSingleObject(g_shutdownEvent, INFINITE);
        if (wait == WAIT_OBJECT_0)
        {
            SelfUnload();
        }

        return 0;
    }

    void StartUnloadMonitor()
    {
        if (g_unloadMonitorThread)
        {
            return;
        }

        g_shutdownEvent = OpenEventW(SYNCHRONIZE, FALSE, cac::ShutdownEventName);
        if (!g_shutdownEvent)
        {
            Log(L"OpenEvent shutdown failed gle=%lu", GetLastError());
            return;
        }

        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(&StartUnloadMonitor), &g_selfReference))
        {
            Log(L"GetModuleHandleEx self reference failed gle=%lu", GetLastError());
            CloseHandle(g_shutdownEvent);
            g_shutdownEvent = nullptr;
            return;
        }

        g_unloadMonitorThread = CreateThread(nullptr, 0, UnloadMonitorMain, nullptr, 0, &g_unloadMonitorThreadId);
        if (!g_unloadMonitorThread)
        {
            Log(L"CreateThread unload monitor failed gle=%lu", GetLastError());
            FreeLibrary(g_selfReference);
            g_selfReference = nullptr;
            CloseHandle(g_shutdownEvent);
            g_shutdownEvent = nullptr;
            return;
        }
    }
}

extern "C" __declspec(dllexport) LRESULT CALLBACK CacGetMessageProc(int code, WPARAM wParam, LPARAM lParam)
{
    ActiveDllCall activeDllCall;
    if (!g_unloadRequested.load(std::memory_order_acquire))
    {
        InstallHooks();
    }
    return CallNextHookEx(nullptr, code, wParam, lParam);
}

extern "C" __declspec(dllexport) void CacShutdown()
{
    StopWorker(true);
    UninstallHooks();
}


BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_instance = module;
        DisableThreadLibraryCalls(module);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        StopWorker(false);
        UninstallHooks();
        if (g_enabledEvent)
        {
            CloseHandle(g_enabledEvent);
            g_enabledEvent = nullptr;
        }
        if (g_unloadMonitorThread)
        {
            CloseHandle(g_unloadMonitorThread);
            g_unloadMonitorThread = nullptr;
        }
        if (g_shutdownEvent)
        {
            CloseHandle(g_shutdownEvent);
            g_shutdownEvent = nullptr;
        }
    }

    return TRUE;
}
