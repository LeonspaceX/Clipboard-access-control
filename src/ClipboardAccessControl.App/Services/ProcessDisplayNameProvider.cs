using System.Diagnostics;
using System.IO;

namespace ClipboardAccessControl.App.Services;

internal sealed class ProcessDisplayNameProvider
{
    private readonly AppSettings _settings;

    public ProcessDisplayNameProvider(AppSettings settings)
    {
        _settings = settings;
    }

    public string GetDisplayName(string path)
    {
        if (_settings.ProcessDisplayMode == ProcessDisplayMode.Description)
        {
            var description = TryGetDescription(path);
            if (!string.IsNullOrWhiteSpace(description))
            {
                return description;
            }
        }

        return Path.GetFileNameWithoutExtension(path);
    }

    private static string? TryGetDescription(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return FileVersionInfo.GetVersionInfo(path).FileDescription;
        }
        catch
        {
            return null;
        }
    }
}
