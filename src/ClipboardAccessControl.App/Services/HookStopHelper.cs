using System.Windows;
using System.Windows.Threading;
using ClipboardAccessControl.App;

namespace ClipboardAccessControl.App.Services;

internal static class HookStopHelper
{
    public static async Task StopWithProgressAsync(HookHostManager hostManager, AppLog log, Window? owner)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        HookStopProgressWindow? progressWindow = null;
        try
        {
            progressWindow = await dispatcher.InvokeAsync(() =>
            {
                var window = new HookStopProgressWindow();
                if (owner is not null)
                {
                    window.Owner = owner;
                }
                window.Show();
                return window;
            });
        }
        catch (Exception ex)
        {
            log.Warn($"显示停止进度窗口失败: {ex.Message}");
        }

        try
        {
            await hostManager.StopAsync();
        }
        finally
        {
            if (progressWindow is not null)
            {
                try
                {
                    await dispatcher.InvokeAsync(progressWindow.Close);
                }
                catch (Exception ex)
                {
                    log.Warn($"关闭停止进度窗口失败: {ex.Message}");
                }
            }
        }
    }
}
