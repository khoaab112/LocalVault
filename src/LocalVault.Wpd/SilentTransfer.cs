using System.Runtime.InteropServices;

namespace LocalVault.Wpd;

public sealed partial class PortableShellDemo
{
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int SHCreateItemFromParsingName(string path,IntPtr bindContext,in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    static IShellItem ShellItem(object source)
    {
        Marshal.ThrowExceptionForHR(SHGetIDListFromObject(source,out var pidl));
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromIDList(pidl,typeof(IShellItem).GUID,out var item));
            return item;
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    // Unused vtable slots keep the documented IFileOperation order.
    [ComImport,Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow();
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem();
        void MoveItems();
        void CopyItem(IShellItem source,IShellItem destination,[MarshalAs(UnmanagedType.LPWStr)] string name,IntPtr sink);
        void CopyItems();
        void DeleteItem();
        void DeleteItems();
        void NewItem();
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    public static void SendFile(object folder,string path)
    {
        var name=Path.GetFileName(path);
        if(!System.Text.RegularExpressions.Regex.IsMatch(name,@"^lv-(request|progress)-[0-9a-f]{32}\.json$"))
            throw new InvalidDataException();
        IShellItem? source=null,destination=null;
        IFileOperation? operation=null;
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path,IntPtr.Zero,typeof(IShellItem).GUID,out source));
            destination=ShellItem((object)((dynamic)folder).Self);
            operation=(IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"),true)!)!;
            const uint noUi=0x614,earlyFailure=0x100000;
            operation.SetOperationFlags(noUi|earlyFailure);
            operation.CopyItem(source,destination,name,IntPtr.Zero);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            if(aborted) throw new IOException("Đã ngắt kết nối USB.");
        }
        finally { Release(operation); Release(destination); Release(source); }
    }

    public static void SendDownloadFile(object folder,string sourcePath,string destinationName)
    {
        if(!System.Text.RegularExpressions.Regex.IsMatch(destinationName,@"^lv-dl-[0-9a-f]{32}-[0-9]+\.(bin|json)$"))
            throw new InvalidDataException("Invalid USB download filename.");
        IShellItem? source=null,destination=null;
        IFileOperation? operation=null;
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(sourcePath,IntPtr.Zero,typeof(IShellItem).GUID,out source));
            destination=ShellItem((object)((dynamic)folder).Self);
            operation=(IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"),true)!)!;
            const uint noUi=0x614,earlyFailure=0x100000;
            operation.SetOperationFlags(noUi|earlyFailure);
            operation.CopyItem(source,destination,destinationName,IntPtr.Zero);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out bool aborted);
            if(aborted) throw new IOException("Đã ngắt kết nối USB.");
        }
        finally { Release(operation); Release(destination); Release(source); }
    }

    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern uint CM_Get_Device_Interface_List_SizeW(out uint count,in Guid type,string? device,uint flags);

    // Interface presence only. No ADB commands, pairing or USB debugging required by the app.
    public static bool HasAndroidInterface()
    {
        var adb=new Guid("f72fe0d4-cbcb-407d-8814-9ed673d0dd6b");
        return CM_Get_Device_Interface_List_SizeW(out var count,adb,null,0)==0 && count>1;
    }
}
