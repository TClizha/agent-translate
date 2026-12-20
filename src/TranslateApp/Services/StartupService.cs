using System.IO;
using Microsoft.Win32;

namespace AgyTranslate.Services;

public static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "AgentTranslate";
    private const string LegacyValueName = "AgyTranslate";

    public static bool IsEnabled(string? expectedExecutablePath = null, string valueName = DefaultValueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var raw = key?.GetValue(valueName) as string;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            var targetExe = NormalizeExecutablePath(
                string.IsNullOrWhiteSpace(expectedExecutablePath) ? Environment.ProcessPath : expectedExecutablePath);
            var registeredExe = NormalizeExecutablePath(raw);

            if (string.IsNullOrEmpty(targetExe)) return !string.IsNullOrEmpty(registeredExe);
            return string.Equals(registeredExe, targetExe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string? GetRegisteredPath(string valueName = DefaultValueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var raw = key?.GetValue(valueName) as string;
            return string.IsNullOrWhiteSpace(raw) ? null : NormalizeExecutablePath(raw);
        }
        catch
        {
            return null;
        }
    }

    public static (bool Ok, string? Error) SetEnabled(bool enabled, string? executablePath = null, string valueName = DefaultValueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key == null)
                return (false, "无法访问当前用户的开机自启注册表项。");

            if (valueName == DefaultValueName)
            {
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
            }

            var targetExe = NormalizeExecutablePath(
                string.IsNullOrWhiteSpace(executablePath) ? Environment.ProcessPath : executablePath);

            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(targetExe))
                    return (false, "无法获取当前可执行文件路径。");

                key.SetValue(valueName, $"\"{targetExe}\"", RegistryValueKind.String);
            }
            else
            {
                // Only remove Run entry if it actually points to this executable (prevents portable build from wiping installed build's startup)
                var current = GetRegisteredPath(valueName);
                if (string.IsNullOrEmpty(current) ||
                    string.IsNullOrEmpty(targetExe) ||
                    string.Equals(current, targetExe, StringComparison.OrdinalIgnoreCase))
                {
                    key.DeleteValue(valueName, throwOnMissingValue: false);
                }
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"更新开机自启失败：{ex.Message}");
        }
    }

    private static string NormalizeExecutablePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('"'))
        {
            var closeIdx = trimmed.IndexOf('"', 1);
            trimmed = closeIdx > 1 ? trimmed[1..closeIdx] : trimmed.Trim('"');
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
}
