using System.Diagnostics;
using System.IO;
using ClipboardAccessControl.App.Win32;

namespace ClipboardAccessControl.App.Services;

public sealed class HookHostManager : IDisposable
{
    private const string EnabledEventName = "Local\\ClipboardAccessControl.Enabled.v1";
    private const string ShutdownEventName = "Local\\ClipboardAccessControl.NativeShutdown.v1";
    private const int PostUnhookDrainDelayMs = 3000;
    private const int ShutdownSignalHoldMs = 500;

    private sealed class HookHostProcess : IDisposable
    {
        public required Process Process { get; init; }
        public required int ProcessId { get; init; }
        public required nint StopEvent { get; init; }
        public required string Path { get; init; }
        public required string Name { get; init; }

        public void Dispose()
        {
            if (StopEvent != 0)
            {
                NativeMethods.CloseHandle(StopEvent);
            }
            Process.Dispose();
        }
    }

    private readonly AppLog _log;
    private readonly List<HookHostProcess> _hosts = new();
    private readonly object _syncRoot = new();
    private nint _enabledEvent;
    private nint _shutdownEvent;
    private bool _disposed;

    public event EventHandler? StateChanged;

    public bool IsRunning
    {
        get
        {
            lock (_syncRoot)
            {
                return _hosts.Any(IsHostRunning);
            }
        }
    }

    public HookHostManager(AppLog log)
    {
        _log = log;
        _enabledEvent = NativeMethods.CreateEvent(0, true, false, EnabledEventName);
        if (_enabledEvent == 0)
        {
            _log.Error($"创建 Hook 状态事件失败: {NativeMethods.GetLastWin32ErrorMessage()}");
        }

        _shutdownEvent = NativeMethods.CreateEvent(0, true, false, ShutdownEventName);
        if (_shutdownEvent == 0)
        {
            _log.Error($"创建 Native 退出事件失败: {NativeMethods.GetLastWin32ErrorMessage()}");
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool hadHosts;
        lock (_syncRoot)
        {
            hadHosts = StopCore();
        }

        if (hadHosts)
        {
            _ = SignalNativeShutdownAfterDrainAsync();
        }

        lock (_syncRoot)
        {
            if (_enabledEvent != 0)
            {
                NativeMethods.SetEvent(_enabledEvent);
            }
            if (_shutdownEvent != 0)
            {
                NativeMethods.ResetEvent(_shutdownEvent);
            }

            var baseDirectory = AppContext.BaseDirectory;
            var candidates = new[]
            {
                Path.Combine(baseDirectory, "native", "x64", "ClipboardAccessControl.NativeHookHost.exe"),
                Path.Combine(baseDirectory, "native", "x86", "ClipboardAccessControl.NativeHookHost.exe")
            };

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                {
                    _log.Warn($"HookHost 不存在: {candidate}");
                    continue;
                }

                var eventName = $"Local\\ClipboardAccessControl.Stop.{Environment.ProcessId}.{Guid.NewGuid():N}";
                var stopEvent = NativeMethods.CreateEvent(0, true, false, eventName);
                if (stopEvent == 0)
                {
                    _log.Error($"创建 HookHost 停止事件失败: {NativeMethods.GetLastWin32ErrorMessage()}");
                    continue;
                }

                try
                {
                    var startInfo = new ProcessStartInfo(candidate)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = Path.GetDirectoryName(candidate) ?? baseDirectory,
                        Arguments = $"--stop-event=\"{eventName}\""
                    };

                    var process = Process.Start(startInfo);
                    if (process is null)
                    {
                        NativeMethods.CloseHandle(stopEvent);
                        _log.Warn($"HookHost 启动失败: {candidate}");
                        continue;
                    }

                    process.EnableRaisingEvents = true;
                    var processId = process.Id;
                    var hostName = Path.GetFileName(candidate);
                    process.Exited += (_, _) =>
                    {
                        var exitText = TryGetExitCode(process, out var exitCode) ? exitCode.ToString() : "unknown";
                        _log.Warn($"HookHost 已退出: {hostName} pid={processId} exit={exitText}");
                        StateChanged?.Invoke(this, EventArgs.Empty);
                    };
                    _hosts.Add(new HookHostProcess { Process = process, ProcessId = processId, StopEvent = stopEvent, Path = candidate, Name = hostName });
                    _log.Info($"HookHost 已启动: {candidate}");
                }
                catch (Exception ex)
                {
                    NativeMethods.CloseHandle(stopEvent);
                    _log.Error($"HookHost 启动异常: {candidate}, {ex.Message}");
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Stop()
    {
        if (_disposed)
        {
            return;
        }

        bool hadHosts;
        lock (_syncRoot)
        {
            hadHosts = StopCore();
        }

        if (hadHosts)
        {
            _ = SignalNativeShutdownAfterDrainAsync();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        if (_disposed)
        {
            return;
        }

        var hadHosts = false;
        await Task.Run(() =>
        {
            lock (_syncRoot)
            {
                hadHosts = StopCore();
            }
        });

        if (hadHosts)
        {
            await SignalNativeShutdownAfterDrainAsync();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool StopCore()
    {
        var hadHosts = _hosts.Count > 0;
        if (_enabledEvent != 0)
        {
            NativeMethods.ResetEvent(_enabledEvent);
        }

        foreach (var host in _hosts.ToArray())
        {
            try
            {
                if (IsHostRunning(host))
                {
                    NativeMethods.SetEvent(host.StopEvent);
                    if (!WaitForHostExit(host, 2500))
                    {
                        _log.Warn($"HookHost 未响应停止事件，强制结束: {host.Path}");
                        KillHost(host);
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"停止 HookHost 失败: {ex.Message}");
            }
            finally
            {
                host.Dispose();
            }
        }

        _hosts.Clear();
        if (hadHosts)
        {
            WakeMessageLoopsAfterUnhook();
        }
        _log.Info("HookHost 停止流程完成");
        return hadHosts;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _disposed = true;
        if (_enabledEvent != 0)
        {
            NativeMethods.CloseHandle(_enabledEvent);
            _enabledEvent = 0;
        }
        if (_shutdownEvent != 0)
        {
            NativeMethods.CloseHandle(_shutdownEvent);
            _shutdownEvent = 0;
        }
    }

    private void WakeMessageLoopsAfterUnhook()
    {
        NativeMethods.PostMessage(NativeMethods.HwndBroadcast, NativeMethods.WmNull, 0, 0);

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.PostMessage(hwnd, NativeMethods.WmNull, 0, 0);
            return true;
        }, 0);
    }

    private async Task SignalNativeShutdownAfterDrainAsync()
    {
        if (_shutdownEvent == 0)
        {
            return;
        }

        await Task.Delay(PostUnhookDrainDelayMs);
        if (!NativeMethods.SetEvent(_shutdownEvent))
        {
            _log.Warn($"发送 Native 退出事件失败: {NativeMethods.GetLastWin32ErrorMessage()}");
            return;
        }

        await Task.Delay(ShutdownSignalHoldMs);
    }

    private static bool IsHostRunning(HookHostProcess host)
    {
        try
        {
            return !host.Process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return IsProcessIdRunning(host.ProcessId);
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitForHostExit(HookHostProcess host, int milliseconds)
    {
        try
        {
            return host.Process.WaitForExit(milliseconds);
        }
        catch (InvalidOperationException)
        {
            try
            {
                using var process = Process.GetProcessById(host.ProcessId);
                return process.WaitForExit(milliseconds);
            }
            catch
            {
                return true;
            }
        }
    }

    private static void KillHost(HookHostProcess host)
    {
        try
        {
            host.Process.Kill(entireProcessTree: true);
            host.Process.WaitForExit(2000);
            return;
        }
        catch
        {
            // Fall back to PID below.
        }

        try
        {
            using var process = Process.GetProcessById(host.ProcessId);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }
        catch
        {
            // Already gone or inaccessible; cleanup can continue.
        }
    }

    private static bool TryGetExitCode(Process process, out int exitCode)
    {
        try
        {
            exitCode = process.ExitCode;
            return true;
        }
        catch
        {
            exitCode = 0;
            return false;
        }
    }

    private static bool IsProcessIdRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

}
