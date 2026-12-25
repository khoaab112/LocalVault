using System.Runtime.InteropServices;

namespace LocalVault.Wpd;

/// <summary>Windows MTP discovery and unattended transfers.</summary>
public sealed partial class PortableShellDemo : IDisposable
{
    private dynamic? shell;
    private readonly string tempRoot;

    public sealed record Candidate(string Name, string Locator, object DeviceFolder, object ContainerFolder, object DescriptorItem);
    public sealed record ListedItem(string Name, long Size, bool IsFolder);
    public sealed record ShellEntry(string Name, long Size, bool IsFolder, object ShellItem, long Modified);

    public static long ModifiedSeconds(object item)
    {
        try
        {
            if (((dynamic)item).ExtendedProperty("System.DateModified") is DateTime time && time.Year >= 1970)
                return new DateTimeOffset(time).ToUnixTimeSeconds();
        }
        catch (COMException) { }
        return 0;
    }

    public static string[] AttachedUsbLocators()
    {
        dynamic explorer = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        object? computer = null;
        try
        {
            computer = explorer.NameSpace(17);
            var result = new List<string>();
            foreach (var item in Items((dynamic)computer))
            {
                string path = Convert.ToString(item.Path) ?? "";
                if (path.Contains("usb#", StringComparison.OrdinalIgnoreCase)) result.Add(path);
            }
            return result.ToArray();
        }
        finally { Release(computer); Release(explorer); }
    }
    public sealed record ItemInfo(string Name, long Size, bool IsFolder, object ShellItem);

    public static bool IsDescriptorName(string name) =>
        name.Equals("usb-link.json", StringComparison.OrdinalIgnoreCase) ||
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^usb-link \(\d+\)\.json$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static long GetSize(object shellItem)
    {
        try { long value = Convert.ToInt64(((dynamic)shellItem).Size); if (value > 0) return value; } catch { }
        try { long value = Convert.ToInt64(((dynamic)shellItem).ExtendedProperty("System.Size")); if (value > 0) return value; } catch { }
        string name = Name((dynamic)shellItem);
        if (IsDescriptorName(name)) return 1_048_576;
        return 0;
    }

    public static string GetName(object shellItem) => Name((dynamic)shellItem);

    public static IReadOnlyList<ListedItem> ListChildren(object shellFolder)
    {
        var result = new List<ListedItem>();
        foreach (var item in Items((dynamic)shellFolder))
        {
            var name = Name(item);
            if (string.IsNullOrWhiteSpace(name)) continue;
            long size = 0;
            try { size = Convert.ToInt64(item.Size); } catch { }
            result.Add(new(name, size, IsFolder(item)));
        }
        return result;
    }

    public static IReadOnlyList<ShellEntry> GetEntries(object shellFolder) => EnumerateEntries(shellFolder).ToArray();

    public static IEnumerable<ShellEntry> EnumerateEntries(object shellFolder)
    {
        foreach (var item in Items((dynamic)shellFolder))
        {
            string name = Name(item);
            if (string.IsNullOrWhiteSpace(name)) continue;
            long size = GetSize((object)item);
            yield return new ShellEntry(name, size, IsFolder(item), item, ModifiedSeconds((object)item));
        }
    }

    public static object? GetSubfolder(object shellFolder, string name)
    {
        foreach (var item in Items((dynamic)shellFolder))
            if (IsFolder(item) && string.Equals(Name(item), name, StringComparison.OrdinalIgnoreCase)) return GetFolder(item);
        return null;
    }

    public PortableShellDemo(string? tempRoot = null)
    {
        this.tempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), "LocalVault-MTP-Demo");
        Directory.CreateDirectory(this.tempRoot);
        var type = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
        shell = Activator.CreateInstance(type);
    }

    public IReadOnlyList<Candidate> FindDescriptors(CancellationToken cancellationToken = default, string? deviceName = null, Action<string,string,bool>? missing = null, Func<byte[],long>? verifyTimestamp = null)
    {
        object computer = shell!.NameSpace(17);
        var found = new List<Candidate>();
        try
        {
            foreach (var item in Items((dynamic)computer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Name(item);
                if (deviceName != null && name != deviceName) continue;
                string locator = Convert.ToString(item.Path) ?? "";
                // Only inspect portable USB devices, never drives or arbitrary Explorer windows.
                if (!locator.Contains(@"usb#", StringComparison.OrdinalIgnoreCase)) continue;
                object? root = GetFolder(item);
                if (root == null) { missing?.Invoke(locator,name,false); continue; }
                var folder = ResolvePath(root, "Internal shared storage/Download/LocalVault");
                var marker = folder == null ? null : FindDescriptorFile(folder, cancellationToken, verifyTimestamp);
                if (folder != null && marker != null) found.Add(new(name, locator, root, folder, marker));
                else
                {
                    var storage = ResolvePath(root,"Internal shared storage");
                    missing?.Invoke(locator,name,storage != null && Items(storage).Any());
                    Release(storage); Release(folder); Release(root);
                }
            }
            return found;
        }
        finally { Release(computer); }
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context,in Guid handler,in Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out System.Runtime.InteropServices.ComTypes.IStream stream);
    }
    [DllImport("shell32.dll")]
    static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item,out IntPtr pidl);
    [DllImport("shell32.dll")]
    static extern int SHCreateItemFromIDList(IntPtr pidl,in Guid iid,[MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    // Explorer CopyHere can display modal progress/error windows even with FOF_NO_UI.
    // Bind directly to the data stream and never show Explorer copy UI.
    static void ReadStream(object source,Stream output,long maximum,bool exact,CancellationToken token)
    {
        var item=ShellItem(source);
        try
        {
            var handler=new Guid("1cebb3ab-7c10-499a-a417-92ca16c4cb83");
            int hr=item.BindToHandler(IntPtr.Zero,handler,typeof(System.Runtime.InteropServices.ComTypes.IStream).GUID,out var stream);
            if(hr<0 || stream==null) throw new IOException("Chưa thể truy cập tệp qua USB.");
            var n=Marshal.AllocCoTaskMem(4);
            try
            {
                var buffer=new byte[exact?256*1024:16384];
                while(true)
                {
                    token.ThrowIfCancellationRequested();
                    stream.Read(buffer,buffer.Length,n);
                    int read=Marshal.ReadInt32(n);
                    if(read==0)break;
                    if(read<0 || read>buffer.Length || output.Length+read>maximum)
                        throw new InvalidDataException("Kích thước tệp USB không hợp lệ.");
                    output.Write(buffer,0,read);
                }
                token.ThrowIfCancellationRequested();
                if(output.Length==0 || exact && output.Length!=maximum)
                    throw new EndOfStreamException("Chưa đọc đủ dữ liệu USB.");
            }
            finally { Marshal.FreeCoTaskMem(n); Release(stream); }
        }
        finally { Release(item); }
    }

    public Task<string> CopyToLocalAsync(object sourceItem,string extension,long expectedSize,
        CancellationToken cancellationToken=default)
    {
        if(expectedSize is <=0 or > 1L << 40 || extension.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
            !string.Equals(Path.GetExtension(GetName(sourceItem)),extension,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Thông tin tệp USB không hợp lệ.");
        var path=Path.Combine(tempRoot,Guid.NewGuid().ToString("N")+extension);
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try
        {
            ReadStream(sourceItem,file,expectedSize,true,cancellationToken);
            return Task.FromResult(path);
        }
        catch
        {
            file.Dispose();
            File.Delete(path);
            throw;
        }
    }

    public Task<byte[]> ReadBytesAsync(object sourceItem,long expectedSize,CancellationToken cancellationToken=default)
    {
        // Android may have rewritten the marker since enumeration. Bound the stream itself.
        if(expectedSize is <=0 or >1048576 || !IsDescriptorName(GetName(sourceItem)))
            throw new InvalidDataException("Thông tin liên kết USB không hợp lệ.");
        using var bytes=new MemoryStream();
        ReadStream(sourceItem,bytes,1048576,false,cancellationToken);
        return Task.FromResult(bytes.ToArray());
    }

    public Task<byte[]> ReadUsbAckBytesAsync(object sourceItem,long expectedSize,CancellationToken cancellationToken=default)
    {
        var name = GetName(sourceItem);
        if(expectedSize is <=0 or >65536 || !System.Text.RegularExpressions.Regex.IsMatch(name,@"^lv-dl-ack-[0-9a-f]{32}-[0-9]+\.json$"))
            throw new InvalidDataException("Tệp xác nhận USB không hợp lệ.");
        using var bytes=new MemoryStream();
        ReadStream(sourceItem,bytes,65536,false,cancellationToken);
        return Task.FromResult(bytes.ToArray());
    }

    public static object? FindDescriptorFile(object shellFolder, CancellationToken cancellationToken = default, Func<byte[],long>? verifyTimestamp = null)
    {
        var matches = new List<object>();
        foreach (var item in Items((dynamic)shellFolder))
        {
            if (!IsFolder(item) && IsDescriptorName(Name(item))) matches.Add(item);
            else Release(item);
        }
        if (matches.Count <= 1) return matches.FirstOrDefault();
        object? best = null;
        (int Valid, long Published, long Modified, bool Canonical) bestRank = (-1, -1, -1, false);
        foreach (var candidate in matches)
        {
            int valid = 1;
            long published = 0;
            if (verifyTimestamp != null)
            {
                try
                {
                    using var buf = new MemoryStream();
                    ReadStream(candidate, buf, 1_048_576, false, cancellationToken);
                    published = verifyTimestamp(buf.ToArray());
                }
                catch { valid = 0; published = -1; }
            }
            var rank = (valid, published, ModifiedSeconds(candidate), Name(candidate).Equals("usb-link.json", StringComparison.OrdinalIgnoreCase));
            if (best == null || rank.CompareTo(bestRank) > 0)
            {
                Release(best);
                best = candidate;
                bestRank = rank;
            }
            else Release(candidate);
        }
        return best;
    }

    public static object? FindFile(object shellFolder, string name)
    {
        foreach (var item in Items((dynamic)shellFolder))
            if (!IsFolder(item) && string.Equals(Name(item), name, StringComparison.OrdinalIgnoreCase)) return item;
        return null;
    }

    public static void ReleaseAlbum(object folder, object[] items)
    {
        foreach (var item in items) Release(item);
        Release(folder);
    }

    public static void ReleaseCandidate(Candidate candidate)
    {
        Release(candidate.DescriptorItem);
        Release(candidate.ContainerFolder);
        Release(candidate.DeviceFolder);
    }


    public static object? ResolvePath(object deviceFolder, string relativePath)
    {
        object current = deviceFolder;
        foreach (var component in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            dynamic? next = null;
            foreach (var item in Items((dynamic)current))
            {
                if (!string.Equals(Name(item), component, StringComparison.OrdinalIgnoreCase) &&
                    !(ReferenceEquals(current,deviceFolder) && component=="Internal shared storage" &&
                      IsFolder(item) && GetSubfolderForProbe(item))) continue;
                if (IsFolder(item)) next = GetFolder(item);
                break;
            }
            if (next is null) { if (!ReferenceEquals(current, deviceFolder)) Release(current); return null; }
            if (!ReferenceEquals(current, deviceFolder)) Release(current);
            current = next;
        }
        return current;
    }

    private static bool GetSubfolderForProbe(dynamic item)
    {
        object? folder = GetFolder(item);
        if (folder == null) return false;
        try { return Items((object)folder).Any(x => string.Equals(Name(x),"Download",StringComparison.OrdinalIgnoreCase)); }
        finally { Release(folder); }
    }

    private static IEnumerable<dynamic> Items(dynamic folder)
    {
        dynamic? collection = null;
        try
        {
            collection = folder.Items();
            int count = Math.Clamp((int)collection.Count, 0, 30000);
            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try { item = collection.Item(i); if (item is not null) yield return item; }
                finally { /* Item wrappers are retained only for the caller's current iteration. */ }
            }
        }
        finally { Release(collection); }
    }

    private static string Name(dynamic item) { try { return Convert.ToString(item.Name) ?? ""; } catch { return ""; } }
    private static bool IsFolder(dynamic item) { try { return Convert.ToBoolean(item.IsFolder); } catch { return false; } }
    private static object? GetFolder(dynamic item) { try { return item.GetFolder; } catch { return null; } }
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }

    public void Dispose()
    {
        var current = shell;
        shell = null;
        Release(current);
    }
}
