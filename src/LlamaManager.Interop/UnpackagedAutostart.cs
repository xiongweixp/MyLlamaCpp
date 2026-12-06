using Microsoft.Win32;
using System.Runtime.Versioning;

namespace LlamaManager.Interop;

[SupportedOSPlatform("windows")]
public static class UnpackagedAutostart
{
    private const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MyLlamaCPP";

    private static string Command
    {
        get
        {
            var path = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定应用程序路径。");
            if (string.Equals(Path.GetFileName(path), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("当前启动方式不支持开机自启动，请使用应用程序可执行文件启动。");
            return '"' + path + '"' + " --autostart";
        }
    }

    private static bool IsOurCommand(string value) =>
        string.Equals(value, Command, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value + " --autostart", Command, StringComparison.OrdinalIgnoreCase);

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
        var value = key?.GetValue(ValueName) as string;
        if (value == null) return false;
        if (!IsOurCommand(value))
            throw new InvalidOperationException("已有同名启动项指向其他程序，请先在 Windows 中检查该启动项。");
        if (!string.Equals(value, Command, StringComparison.OrdinalIgnoreCase))
            key!.SetValue(ValueName, Command, RegistryValueKind.String);
        return true;
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户的启动项。");
        var existing = key.GetValue(ValueName) as string;
        if (existing != null && !IsOurCommand(existing))
            throw new InvalidOperationException("已有同名启动项指向其他程序，请先在 Windows 中检查该启动项。");
        if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
        else if (existing != null) key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
