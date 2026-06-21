using ClipboardAccessControl.App.Win32;

namespace ClipboardAccessControl.App.Services;

internal sealed class TargetWindowLock : IDisposable
{
    private readonly nint _window;
    private readonly bool _wasEnabled;
    private bool _released;

    private TargetWindowLock(nint window, bool wasEnabled)
    {
        _window = window;
        _wasEnabled = wasEnabled;
    }

    public static TargetWindowLock? TryDisable(nint candidateWindow)
    {
        if (candidateWindow == 0 || !NativeMethods.IsWindow(candidateWindow))
        {
            return null;
        }

        const uint GaRoot = 2;
        var root = NativeMethods.GetAncestor(candidateWindow, GaRoot);
        var target = root != 0 ? root : candidateWindow;
        if (!NativeMethods.IsWindow(target))
        {
            return null;
        }

        var wasEnabled = NativeMethods.IsWindowEnabled(target);
        if (wasEnabled)
        {
            NativeMethods.EnableWindow(target, false);
        }

        return new TargetWindowLock(target, wasEnabled);
    }

    public void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        if (_wasEnabled && _window != 0 && NativeMethods.IsWindow(_window))
        {
            NativeMethods.EnableWindow(_window, true);
        }
    }

    public void Dispose()
    {
        Release();
    }
}