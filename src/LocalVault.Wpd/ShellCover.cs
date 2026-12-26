using System.Runtime.InteropServices;

namespace LocalVault.Wpd;

public static class ShellCover
{
    [StructLayout(LayoutKind.Sequential)]
    struct Size { public int X, Y; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageFactory
    {
        [PreserveSig] int GetImage(Size size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll")]
    static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr pidl);
    [DllImport("shell32.dll")]
    static extern int SHCreateItemFromIDList(IntPtr pidl, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IImageFactory factory);
    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr obj);

    // Request a thumbnail only. Never substitute the generic shell icon.
    public static T? Read<T>(object item, Func<IntPtr,T> convert) where T : class
    {
        if (SHGetIDListFromObject(item, out var pidl) < 0) return null;
        try
        {
            if (SHCreateItemFromIDList(pidl, typeof(IImageFactory).GUID, out var factory) < 0) return null;
            try
            {
                if (factory.GetImage(new Size { X=160, Y=160 }, 8, out var bitmap) < 0 || bitmap == IntPtr.Zero) return null;
                try { return convert(bitmap); }
                finally { DeleteObject(bitmap); }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }
}
