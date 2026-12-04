using System.Diagnostics;

namespace LlamaManager.Interop;

public static class NotepadLauncher
{
    public static void Open(string path)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
        {
            UseShellExecute = false
        };
        info.ArgumentList.Add(path);
        Process.Start(info)?.Dispose();
    }
}
