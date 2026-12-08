using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LlamaManager.Interop;

public static class ServerFilePicker
{
    public static string? Pick(nint owner) => Pick(owner, "llama-server.exe", "选择 llama-server.exe");

    public static string? Pick(nint owner, string fileName, string dialogTitle)
    {
        var filter = Marshal.StringToHGlobalUni($"{fileName}\0{fileName}\0\0");
        var buffer = Marshal.AllocHGlobal(32768 * sizeof(char));
        var title = Marshal.StringToHGlobalUni(dialogTitle);
        try
        {
        Marshal.WriteInt16(buffer, 0);
        var dialog = new OpenFileName
        {
            Size = Marshal.SizeOf<OpenFileName>(),
            Owner = owner,
            Filter = filter,
            File = buffer,
            MaxFile = 32768,
            Title = title,
            Flags = 0x00001000 | 0x00000800 | 0x00080000
        };
        if (GetOpenFileName(ref dialog)) return Marshal.PtrToStringUni(buffer);
        var error = CommDlgExtendedError();
        if (error != 0) throw new Win32Exception((int)error, $"File dialog error: 0x{error:X}");
        return null;
        }
        finally
        {
            Marshal.FreeHGlobal(title);
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(filter);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int Size;
        public nint Owner;
        public nint Instance;
        public nint Filter;
        public nint CustomFilter;
        public int MaxCustomFilter;
        public int FilterIndex;
        public nint File;
        public int MaxFile;
        public nint FileTitle;
        public int MaxFileTitle;
        public nint InitialDirectory;
        public nint Title;
        public int Flags;
        public short FileOffset;
        public short FileExtension;
        public nint DefaultExtension;
        public nint CustomData;
        public nint Hook;
        public nint TemplateName;
        public nint Reserved;
        public int Reserved2;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", EntryPoint = "GetOpenFileNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileName(ref OpenFileName dialog);

    [DllImport("comdlg32.dll")]
    private static extern uint CommDlgExtendedError();
}
