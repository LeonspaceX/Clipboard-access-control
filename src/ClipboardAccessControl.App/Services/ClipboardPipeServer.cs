using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ClipboardAccessControl.App.Protocol;
using ClipboardAccessControl.App.Win32;

namespace ClipboardAccessControl.App.Services;

internal sealed class ClipboardPipeServer : IDisposable
{
    private readonly ApprovalCoordinator _approvalCoordinator;
    private readonly AppLog _log;
    private readonly CancellationTokenSource _shutdown = new();
    private volatile bool _stopping;

    public ClipboardPipeServer(ApprovalCoordinator approvalCoordinator, AppLog log)
    {
        _approvalCoordinator = approvalCoordinator;
        _log = log;
    }

    public void Start()
    {
        for (var i = 0; i < Environment.ProcessorCount; i++)
        {
            _ = Task.Run(() => ListenLoopAsync(_shutdown.Token));
        }

        _log.Info($"命名管道服务已启动: {ClipboardIpcProtocol.PipeName}");
    }

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !_stopping)
        {
            NamedPipeServerStream? pipe = null;

            try
            {
                pipe = CreatePipeServerStream();
                await pipe.WaitForConnectionAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(pipe, cancellationToken), cancellationToken);
                return;
            }
            catch (OperationCanceledException)
            {
                if (pipe is not null)
                {
                    await pipe.DisposeAsync();
                }
                return;
            }
            catch (Exception ex)
            {
                if (pipe is not null)
                {
                    await pipe.DisposeAsync();
                }
                _log.Error($"管道监听失败: {ex.Message}");
                await Task.Delay(1000, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    private static NamedPipeServerStream CreatePipeServerStream()
    {
        var security = new PipeSecurity();
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var currentUser = WindowsIdentity.GetCurrent().User;

        security.AddAccessRule(new PipeAccessRule(
            everyone,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        if (currentUser is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentUser,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(
            ClipboardIpcProtocol.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096,
            security,
            HandleInheritability.None,
            0);
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken serverToken)
    {
        if (!_stopping)
        {
            _ = Task.Run(() => ListenLoopAsync(_shutdown.Token));
        }
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            var line = await reader.ReadLineAsync(serverToken);
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            var request = JsonSerializer.Deserialize<ClipboardAccessRequest>(line, ClipboardIpcProtocol.JsonOptions);
            if (request is null)
            {
                return;
            }

            var pipeClientPid = 0u;
            NativeMethods.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pipeClientPid);

            var decision = await _approvalCoordinator.DecideAsync(request, pipeClientPid, serverToken);
            var response = new ClipboardAccessResponse(request.RequestId, decision);
            await writer.WriteLineAsync(JsonSerializer.Serialize(response, ClipboardIpcProtocol.JsonOptions));
        }
        catch (OperationCanceledException)
        {
            _log.Warn("管道请求超时，客户端将按失败默认策略拒绝。");
        }
        catch (Exception ex)
        {
            _log.Error($"管道请求处理失败: {ex.Message}");
        }
        finally
        {
            await pipe.DisposeAsync();
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
