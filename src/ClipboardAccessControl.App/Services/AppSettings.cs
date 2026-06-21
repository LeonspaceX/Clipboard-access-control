using System.IO;
using System.Text.Json;
using ClipboardAccessControl.App.Protocol;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace ClipboardAccessControl.App.Services;

public enum ProcessDisplayMode
{
    ExeName,
    Description
}

public enum AppThemeMode
{
    System,
    Light,
    Dark
}

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, "config.json");
    private readonly object _syncRoot = new();

    public ProcessDisplayMode ProcessDisplayMode { get; set; } = ProcessDisplayMode.ExeName;

    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;

    public List<string> WhiteListPaths { get; } = new();

    public List<string> BlackListPaths { get; } = new();

    public List<string> KnownPaths { get; } = new();

    private Dictionary<string, ClipboardDecision> RememberedChoices { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                ApplyTheme(ThemeMode);
                return;
            }

            var loaded = JsonSerializer.Deserialize<AppSettingsData>(File.ReadAllText(_path), JsonOptions);
            if (loaded is null)
            {
                ApplyTheme(ThemeMode);
                return;
            }

            ProcessDisplayMode = loaded.ProcessDisplayMode;
            ThemeMode = loaded.ThemeMode;
            ReplaceList(WhiteListPaths, loaded.WhiteListPaths ?? []);
            ReplaceList(BlackListPaths, loaded.BlackListPaths ?? []);
            ReplaceList(KnownPaths, loaded.KnownPaths ?? []);
            RememberedChoices.Clear();
            foreach (var choice in loaded.RememberedChoices ?? [])
            {
                RememberedChoices[choice.Key] = choice.Value;
            }
        }
        catch (Exception ex)
        {
            var backupPath = _path + $".corrupt.{DateTime.Now:yyyyMMdd_HHmmss}";
            try { File.Copy(_path, backupPath, overwrite: true); } catch { }
            System.Windows.MessageBox.Show(
                $"读取 config.json 失败，已重置为默认设置。\n原始文件已备份到：{backupPath}\n错误：{ex.Message}",
                "配置加载失败",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            ProcessDisplayMode = ProcessDisplayMode.ExeName;
            ThemeMode = AppThemeMode.System;
        }

        ApplyTheme(ThemeMode);
    }

    public void Save(bool applyTheme = true)
    {
        AppSettingsData data;
        lock (_syncRoot)
        {
            data = new AppSettingsData(
                ProcessDisplayMode,
                ThemeMode,
                WhiteListPaths.ToArray(),
                BlackListPaths.ToArray(),
                KnownPaths.ToArray(),
                new Dictionary<string, ClipboardDecision>(RememberedChoices, StringComparer.OrdinalIgnoreCase));
        }

        var json = JsonSerializer.Serialize(data, JsonOptions);
        var tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, json);
        if (File.Exists(_path))
        {
            File.Replace(tempPath, _path, destinationBackupFileName: null);
        }
        else
        {
            File.Move(tempPath, _path);
        }

        if (applyTheme)
        {
            ApplyTheme(ThemeMode);
        }
    }

    public bool IsWhiteListed(string path) => ContainsPath(WhiteListPaths, path);

    public bool IsBlackListed(string path) => ContainsPath(BlackListPaths, path);

    public bool TryGetRememberedChoice(string path, out ClipboardDecision decision)
    {
        lock (_syncRoot)
        {
            return RememberedChoices.TryGetValue(path, out decision);
        }
    }

    public void SetRememberedChoice(string path, ClipboardDecision decision)
    {
        lock (_syncRoot)
        {
            RememberedChoices[path] = decision;
        }

        Save(applyTheme: false);
    }

    public void ClearRememberedChoices()
    {
        lock (_syncRoot)
        {
            RememberedChoices.Clear();
        }

        Save(applyTheme: false);
    }

    public void AddKnownPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var changed = false;
        lock (_syncRoot)
        {
            changed = AddUnique(KnownPaths, NormalizePath(path));
        }

        if (changed)
        {
            Save(applyTheme: false);
        }
    }

    public void AddWhiteListPath(string path)
    {
        AddRulePath(WhiteListPaths, BlackListPaths, path);
    }

    public void AddBlackListPath(string path)
    {
        AddRulePath(BlackListPaths, WhiteListPaths, path);
    }

    public void RemoveWhiteListPath(string path)
    {
        RemoveRulePath(WhiteListPaths, path);
    }

    public void RemoveBlackListPath(string path)
    {
        RemoveRulePath(BlackListPaths, path);
    }

    public static void ApplyTheme(AppThemeMode themeMode)
    {
        if (themeMode == AppThemeMode.Light)
        {
            ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica, true);
            return;
        }

        if (themeMode == AppThemeMode.Dark)
        {
            ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.Mica, true);
            return;
        }

        var systemTheme = ApplicationThemeManager.GetSystemTheme();
        var applicationTheme = systemTheme == SystemTheme.Dark || systemTheme == SystemTheme.HCBlack
            ? ApplicationTheme.Dark
            : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(applicationTheme, WindowBackdropType.Mica, true);
    }

    private void AddRulePath(List<string> target, List<string> opposite, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        lock (_syncRoot)
        {
            var normalized = NormalizePath(path);
            RemoveValue(opposite, normalized);
            AddUnique(target, normalized);
            AddUnique(KnownPaths, normalized);
        }

        Save(applyTheme: false);
    }

    private void RemoveRulePath(List<string> target, string path)
    {
        lock (_syncRoot)
        {
            RemoveValue(target, NormalizePath(path));
        }

        Save(applyTheme: false);
    }

    private bool ContainsPath(List<string> list, string path)
    {
        lock (_syncRoot)
        {
            return list.Any(item => string.Equals(item, NormalizePath(path), StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void ReplaceList(List<string> target, IEnumerable<string> source)
    {
        target.Clear();
        foreach (var value in source.Select(NormalizePath).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            target.Add(value);
        }
    }

    private static bool AddUnique(List<string> target, string value)
    {
        if (!target.Any(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase)))
        {
            target.Add(value);
            target.Sort(StringComparer.OrdinalIgnoreCase);
            return true;
        }

        return false;
    }

    private static void RemoveValue(List<string> target, string value)
    {
        target.RemoveAll(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return trimmed;
        }

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    private sealed record AppSettingsData(
        ProcessDisplayMode ProcessDisplayMode,
        AppThemeMode ThemeMode,
        string[] WhiteListPaths,
        string[] BlackListPaths,
        string[] KnownPaths,
        Dictionary<string, ClipboardDecision> RememberedChoices);
}
