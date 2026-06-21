namespace ClipboardAccessControl.App.Services;

public sealed record ProcessIdentity(int ProcessId, string Path, string DisplayName, nint WindowHandle);
