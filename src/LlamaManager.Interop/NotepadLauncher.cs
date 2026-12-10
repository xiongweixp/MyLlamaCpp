using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LlamaManager.Interop;

public static class NotepadLauncher
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    public static void Open(string path)
    {
        // A packaged app's redirected LocalAppData path may not exist for Notepad.
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var resolved = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(file, resolved, (uint)resolved.Capacity, 0);
        if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (length >= resolved.Capacity)
        {
            resolved.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(file, resolved, (uint)resolved.Capacity, 0);
            if (length == 0 || length >= resolved.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
        {
            UseShellExecute = false
        };
        info.ArgumentList.Add(resolved.ToString());
        Process.Start(info)?.Dispose();
    }
}
