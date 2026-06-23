using System.IO;
using System.Windows;
using System.Windows.Interop;
using ClipboardAccessControl.App.Protocol;
using ClipboardAccessControl.App.Win32;

namespace ClipboardAccessControl.App.Services;

internal sealed class ApprovalCoordinator
{
    private static readonly TimeSpan UiPhaseTimeout = TimeSpan.FromSeconds(11);

    private sealed record ApprovalResult(ClipboardDecision Decision, bool ExplicitAllow, bool ExplicitDeny, bool RememberChoice);

    private sealed record UnchangedCacheKey(string Path, string ApiName);

    private sealed class PathApiComparer : IEqualityComparer<UnchangedCacheKey>
    {
        public bool Equals(UnchangedCacheKey? x, UnchangedCacheKey? y)
            => x is not null && y is not null
               && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.ApiName, y.ApiName, StringComparison.Ordinal);

        public int GetHashCode(UnchangedCacheKey obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path),
                StringComparer.Ordinal.GetHashCode(obj.ApiName));
    }

    private readonly AppLog _log;
    private readonly ProcessDisplayNameProvider _displayNameProvider;
    private readonly AppSettings _settings;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _approvalQueue = new(1, 1);
    private readonly Dictionary<string, int> _requestCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<ApprovalResult>> _pendingByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<UnchangedCacheKey, uint> _unchangedCache = new(new PathApiComparer());

    public ApprovalCoordinator(AppLog log, ProcessDisplayNameProvider displayNameProvider, AppSettings settings)
    {
        _log = log;
        _displayNameProvider = displayNameProvider;
        _settings = settings;
    }

    public Task<ClipboardDecision> DecideAsync(ClipboardAccessRequest request, uint pipeClientProcessId, CancellationToken cancellationToken)
    {
        var path = ResolvePath(request, pipeClientProcessId);
        if (string.IsNullOrWhiteSpace(path))
        {
            _log.Warn($"无法确认请求进程路径，默认拒绝。pid={request.ProcessId}, pipePid={pipeClientProcessId}");
            return Task.FromResult(ClipboardDecision.Deny);
        }

        var identity = new ProcessIdentity(request.ProcessId, path, _displayNameProvider.GetDisplayName(path), (nint)request.WindowHandle);
        _settings.AddKnownPath(path);
        Task<ApprovalResult> task;
        bool showRememberChoice;
        lock (_gate)
        {
            var requestCount = _requestCounts.TryGetValue(path, out var currentCount) ? currentCount + 1 : 1;
            _requestCounts[path] = requestCount;

            if (_settings.IsWhiteListed(path))
            {
                _log.Info($"白名单放行: {identity.DisplayName}");
                return Task.FromResult(ClipboardDecision.Allow);
            }

            if (_settings.IsBlackListed(path))
            {
                _log.Info($"黑名单拒绝: {identity.DisplayName}");
                return Task.FromResult(ClipboardDecision.Deny);
            }

            if (_settings.TryGetRememberedChoice(path, out var rememberedDecision))
            {
                _log.Info($"记住的选择生效: {identity.DisplayName}, {(rememberedDecision == ClipboardDecision.Allow ? "允许" : "拒绝")}");
                return Task.FromResult(rememberedDecision);
            }

            if (_settings.AutoAllowOnUnchangedClipboard && TryHitUnchangedCache(path, request.ApiName))
            {
                _log.Info($"剪贴板未变自动放行: {identity.DisplayName}, {request.ApiName}");
                return Task.FromResult(ClipboardDecision.Allow);
            }

            if (_pendingByPath.TryGetValue(path, out var pending))
            {
                _log.Info($"已有审批窗口，串行等待: {identity.DisplayName}");
                return ToDecisionAsync(pending, cancellationToken);
            }

            showRememberChoice = requestCount >= 2;
            task = AskUserQueuedAsync(identity, request.ApiName, showRememberChoice, cancellationToken);
            _pendingByPath[path] = task;
            _ = task.ContinueWith(completed => FinishPending(path, completed), TaskScheduler.Default);
        }

        return ToDecisionAsync(task, cancellationToken);
    }

    private static async Task<ClipboardDecision> ToDecisionAsync(Task<ApprovalResult> task, CancellationToken cancellationToken)
    {
        var result = await task.WaitAsync(cancellationToken);
        return result.Decision;
    }

    private async Task<ApprovalResult> AskUserQueuedAsync(ProcessIdentity process, string apiName, bool showRememberChoice, CancellationToken cancellationToken)
    {
        await _approvalQueue.WaitAsync(cancellationToken);
        try
        {
            using var uiTimeout = new CancellationTokenSource(UiPhaseTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, uiTimeout.Token);
            return await AskUserAsync(process, apiName, showRememberChoice, linked.Token);
        }
        finally
        {
            _approvalQueue.Release();
        }
    }

    private bool TryHitUnchangedCache(string path, string apiName)
    {
        var seq = NativeMethods.GetClipboardSequenceNumber();
        if (seq == 0)
        {
            return false;
        }

        lock (_gate)
        {
            return _unchangedCache.TryGetValue(new UnchangedCacheKey(path, apiName), out var cached) && cached == seq;
        }
    }

    private void UpdateUnchangedCache(string path, string apiName)
    {
        var seq = NativeMethods.GetClipboardSequenceNumber();
        if (seq == 0)
        {
            return;
        }

        lock (_gate)
        {
            _unchangedCache[new UnchangedCacheKey(path, apiName)] = seq;
        }
    }

    private string? ResolvePath(ClipboardAccessRequest request, uint pipeClientProcessId)
    {
        var path = Win32.NativeMethods.QueryProcessPath(pipeClientProcessId);
        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (request.ProcessId > 0)
        {
            return Win32.NativeMethods.QueryProcessPath((uint)request.ProcessId);
        }

        return null;
    }

    private async Task<ApprovalResult> AskUserAsync(ProcessIdentity process, string apiName, bool showRememberChoice, CancellationToken cancellationToken)
    {
        _log.Info($"请求审批: {process.DisplayName} ({process.ProcessId})");
        try
        {
            var resultTask = await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => ShowApprovalWindowAsync(process, showRememberChoice, cancellationToken), System.Windows.Threading.DispatcherPriority.Normal, CancellationToken.None);
            var result = await resultTask.WaitAsync(cancellationToken);
            if (result.RememberChoice && (result.ExplicitAllow || result.ExplicitDeny))
            {
                lock (_gate)
                {
                    _settings.SetRememberedChoice(process.Path, result.Decision);
                }
                _log.Info($"已记住选择: {process.DisplayName}, {(result.Decision == ClipboardDecision.Allow ? "允许" : "拒绝")}");
            }
            else if (result.ExplicitAllow)
            {
                if (_settings.AutoAllowOnUnchangedClipboard)
                {
                    UpdateUnchangedCache(process.Path, apiName);
                }
                _log.Info($"用户允许: {process.DisplayName}");
            }
            else if (result.ExplicitDeny)
            {
                _log.Info($"用户拒绝: {process.DisplayName}");
            }
            else
            {
                _log.Info($"审批超时，自动拒绝: {process.DisplayName}");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            _log.Warn($"审批超时或取消，默认拒绝: {process.DisplayName}");
            return new ApprovalResult(ClipboardDecision.Deny, false, false, false);
        }
        catch (Exception ex)
        {
            _log.Error($"审批窗口异常，默认拒绝: {process.DisplayName}, {ex.Message}");
            return new ApprovalResult(ClipboardDecision.Deny, false, false, false);
        }
    }

    private Task<ApprovalResult> ShowApprovalWindowAsync(ProcessIdentity process, bool showRememberChoice, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(new ApprovalResult(ClipboardDecision.Deny, false, false, false));
        }

        var completion = new TaskCompletionSource<ApprovalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var targetLock = TargetWindowLock.TryDisable(process.WindowHandle);
        var window = new ApprovalWindow(process, showRememberChoice);
        CancellationTokenRegistration registration = default;

        void CompleteOnce()
        {
            targetLock?.Release();
            registration.Dispose();
            completion.TrySetResult(new ApprovalResult(window.Decision, window.WasExplicitlyAllowed, window.WasExplicitlyDenied, window.RememberChoice));
            targetLock?.Dispose();
        }

        window.Closing += (_, _) => targetLock?.Release();
        window.Closed += (_, _) => CompleteOnce();

        registration = cancellationToken.Register(() =>
        {
            window.Dispatcher.BeginInvoke(() =>
            {
                if (window.IsVisible)
                {
                    window.Decision = ClipboardDecision.Deny;
                    window.Close();
                }
                else
                {
                    completion.TrySetResult(new ApprovalResult(ClipboardDecision.Deny, false, false, false));
                }
            });
        });

        if (process.WindowHandle != 0)
        {
            _ = new WindowInteropHelper(window) { Owner = process.WindowHandle };
        }

        window.Show();
        return completion.Task;
    }
    private void FinishPending(string path, Task<ApprovalResult> completed)
    {
        lock (_gate)
        {
            _pendingByPath.Remove(path);
        }
    }
}
