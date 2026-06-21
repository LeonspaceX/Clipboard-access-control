using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipboardAccessControl.App.Protocol;

internal static class ClipboardIpcProtocol
{
    public const string PipeName = "ClipboardAccessControl.Approval.v1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

internal sealed record ClipboardAccessRequest(
    string RequestId,
    int ProcessId,
    int ThreadId,
    long WindowHandle,
    string ApiName);

internal sealed record ClipboardAccessResponse(
    string RequestId,
    ClipboardDecision Decision);

public enum ClipboardDecision
{
    Allow = 1,
    Deny = 2
}
