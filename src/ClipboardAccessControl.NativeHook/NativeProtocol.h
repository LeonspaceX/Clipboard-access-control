#pragma once

#include <Windows.h>

namespace cac
{
    constexpr wchar_t PipeName[] = LR"(\\.\pipe\ClipboardAccessControl.Approval.v1)";
    constexpr wchar_t EnabledEventName[] = L"Local\\ClipboardAccessControl.Enabled.v1";
    constexpr wchar_t ShutdownEventName[] = L"Local\\ClipboardAccessControl.NativeShutdown.v1";
    constexpr DWORD DecisionTimeoutMs = 12000;

    enum class Decision
    {
        Allow,
        Deny
    };
}
