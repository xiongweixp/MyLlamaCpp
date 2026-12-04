using System;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.ComponentModel;
using LlamaManager.Interop;
using Windows.ApplicationModel;

namespace llamapanel;

public sealed class AutostartService
{
    private const string TaskId = "MyLlamaCPPStartup";

    private static bool IsPackaged()
    {
        uint length = 0;
        int result = GetCurrentPackageFullName(ref length, nint.Zero);
        return result switch
        {
            15700 => false,
            122 or 0 => true,
            _ => throw new Win32Exception(result, "无法检测应用的打包状态。")
        };
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint length, nint packageFullName);

    public async Task<bool> IsEnabledAsync()
    {
        if (!IsPackaged()) return UnpackagedAutostart.IsEnabled();
        var task = await StartupTask.GetAsync(TaskId);
        return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
    }

    public async Task<bool> SetEnabledAsync(bool enabled)
    {
        if (!IsPackaged())
        {
            UnpackagedAutostart.SetEnabled(enabled);
            return UnpackagedAutostart.IsEnabled();
        }
        var task = await StartupTask.GetAsync(TaskId);
        if (enabled)
        {
            var state = await task.RequestEnableAsync();
            return state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }
        if (task.State == StartupTaskState.EnabledByPolicy)
            throw new InvalidOperationException("开机自启动由系统策略启用，请在系统策略中修改。");
        task.Disable();
        return false;
    }
}
