using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace ClipboardAccessControl.App.Services;

public sealed class AppLog
{
    public ObservableCollection<string> Entries { get; } = new();

    public void Info(string message) => Add("INFO", message);

    public void Warn(string message) => Add("WARN", message);

    public void Error(string message) => Add("ERROR", message);

    private void Add(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{level}] {message}";
        WriteFileLog(line);
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher.CheckAccess() == true)
        {
            Entries.Add(line);
            Trim();
            return;
        }

        app?.Dispatcher.BeginInvoke(() =>
        {
            Entries.Add(line);
            Trim();
        });
    }

    private void Trim()
    {
        while (Entries.Count > 500)
        {
            Entries.RemoveAt(0);
        }
    }

    private static void WriteFileLog(string line)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "ClipboardAccessControl.App.log");
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch
        {
            // UI logging must not fail because file logging failed.
        }
    }
}
