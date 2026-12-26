using System.Collections.Concurrent;
using System.IO;
using System.Collections.Immutable;
using System.Security.Cryptography;
using LocalVault.Core.Sync;
using LocalVault.Wpd;

namespace LocalVault.App;

internal sealed partial class PhoneHost
{
    internal sealed record UsbRow(string Name,string Text,UsbLinkDescriptor? Hello=null,
        UsbHandshake? Link=null,string? Id=null,bool Offer=false,bool Ignored=false);
    internal readonly ConcurrentDictionary<string,UsbRow> Ports = new();
    readonly ConcurrentDictionary<string,UsbHandshake> cancellations=new();
    readonly object portLock=new();
    readonly ConcurrentDictionary<string,string> decisions = new();
    const string Setup = "Hãy mở LocalVault Sync trên điện thoại để hoàn tất thiết lập.";
    internal const string Locked = "Đã phát hiện điện thoại. Hãy mở khóa và chọn Truyền tệp trong thông báo USB.";
    const string Waiting = "Đang chờ điện thoại xác nhận. Nếu không có thông báo, hãy mở LocalVault Sync.";
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    int probing;

    internal void Decide(string port,UsbRow row,bool allow)
    {
        if (row.Offer && Ports.TryGetValue(port,out var current) && current.Offer &&
            row.Hello?.PublicKeyDigest==current.Hello?.PublicKeyDigest &&
            row.Hello?.Installation==current.Hello?.Installation && row.Hello?.Challenge==current.Hello?.Challenge)
            decisions[port]=allow ? row.Hello!.Challenge! : "ignore";
    }

    internal void CancelRequest(string port,UsbRow row)
    {
        lock(portLock)
        {
            if (row.Link is not {Connected:false} link || Ports.GetValueOrDefault(port)!=row) return;
            cancellations[port]=link;
            RemovePort(port);
            Ports[port]=new(row.Name,"Yêu cầu đã bị hủy",row.Hello,Offer:true);
        }
    }

    void Drop(string port)
    {
        lock(portLock) RemovePort(port);
    }

    void RemovePort(string port)
    {
        decisions.TryRemove(port,out _);
        if (!Ports.TryRemove(port,out var row)) return;
        row.Link?.Dispose();
        if (row.Id != null)
        {
            ImmutableInterlocked.Update(ref attachedUsb,set=>set.Remove(row.Id));
            UsbStatus.TryRemove(row.Id,out _);
            if (usbCopies.TryGetValue(row.Id,out var cancel))
                try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    internal void ForgetUsb(string id)
    {
        lock(portLock)
        {
            var deviceKey=Store.Get(id).DeviceKey;
            foreach (var (port,row) in Ports)
                if (row.Id==id || row.Hello?.DeviceKey==deviceKey)
                {
                    if (row.Link!=null) cancellations[port]=row.Link;
                    Drop(port);
                    Ports[port]=new(row.Name,"Đã quên thiết bị USB",Ignored:true);
                }
            Store.UnlinkUsb(id);
        }
    }

    internal bool AndroidWithoutStorage { get; set; }
    internal string? Unplugged { get; private set; }
    internal void CheckPresence(string[] locators)
    {
        foreach (var id in wifiChoices.Keys)
            if (!Activity.TryGetValue(id,out var live) || DateTime.UtcNow-live.Seen > TimeSpan.FromSeconds(12))
                SelectTransport(id,null,null);
        if (locators.Any(port=>!Ports.ContainsKey(port))) Unplugged=null;
        foreach (string port in Ports.Keys.Except(locators))
        {
            if (Ports.TryGetValue(port,out var row) && row.Link is {Connected:false})
                Unplugged=row.Name+" · Đã hủy yêu cầu do mất kết nối USB";
            Drop(port);
        }
    }

    internal bool Authorized(string id,string port) => AttachedUsb.Contains(id) &&
        Ports.TryGetValue(port,out var row) && row.Id==id && row.Link?.Connected==true;

    internal UsbLinkDescriptor OpenCatalog(string id,string port,byte[] bytes)
    {
        if (!Authorized(id,port)) throw new UnauthorizedAccessException();
        var d=Ports[port].Link!.Open(UsbLinkDescriptor.Verify(bytes));
        if (!Store.MatchesUsbBinding(id,port,d)) throw new UnauthorizedAccessException();
        return d;
    }

    long lastConnectedProbe;

    internal async Task DiscoverUsb()
    {
        if (stop.IsCancellationRequested) return;
        bool allConnected = !Ports.IsEmpty && Ports.Values.All(r => r.Link?.Connected == true);
        if (allConnected && (HasUsbWork || Environment.TickCount64 - Volatile.Read(ref lastConnectedProbe) < 4000)) return;
        if (Interlocked.Exchange(ref probing,1)!=0) return;
        try
        {
            await usbDispatcher.Value.InvokeAsync(Probe, System.Windows.Threading.DispatcherPriority.Background).Task.Unwrap();
            if (!Ports.IsEmpty && Ports.Values.All(r => r.Link?.Connected == true))
                Volatile.Write(ref lastConnectedProbe, Environment.TickCount64);
            if (Error == "USB · Chưa thể truy cập tệp") Error = null;
        }
        catch (Exception) { if (!stop.IsCancellationRequested) Error="USB · Chưa thể truy cập tệp"; }
        finally { Volatile.Write(ref probing,0); }
    }

    async Task Probe()
    {
        using var shell=new PortableShellDemo(Path.Combine(vault.Paths.StagingDirectory,"usb-probe"));
        var candidates=shell.FindDescriptors(stop.Token,missing:(port,name,readable)=>{
            if (Ports.GetValueOrDefault(port)?.Ignored==true) return;
            Drop(port);
            Ports[port]=new(name,readable?Setup:Locked);
        },verifyTimestamp:raw=>UsbLinkDescriptor.Verify(raw).PublishedAt);
        try
        {
            foreach (var c in candidates)
            {
                var port=c.Locator;
                var old=Ports.GetOrAdd(port,new UsbRow(c.Name,"Đang kiểm tra USB…"));
                if (cancellations.TryRemove(port,out var cancelled))
                    try { Send(c,cancelled,"cancel"); } catch (Exception) { /* Local revocation is final. */ }
                if (old.Ignored) continue;
                try
                {
                    var raw=await shell.ReadBytesAsync(c.DescriptorItem,PortableShellDemo.GetSize(c.DescriptorItem),stop.Token);
                    if (Ports.GetValueOrDefault(port)!=old || stop.IsCancellationRequested) continue;
                    var d=UsbLinkDescriptor.Verify(raw);
                    await HandleMarker(c,old,d);
                }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    if (Ports.GetValueOrDefault(port)!=old) continue;
                    if (old.Link is {Connected:false} request && Now<request.Expires) continue;
                    Drop(port);
                    Ports[port]=old.Link!=null ? new(c.Name,"Chưa thể truy cập tệp",old.Hello,Offer:true) :
                        new(c.Name,"Chưa thể truy cập tệp");
                }
            }
        }
        finally { foreach (var c in candidates) PortableShellDemo.ReleaseCandidate(c); }
    }

    void Send(PortableShellDemo.Candidate c,UsbHandshake link,string kind)
    {
        var dir=Directory.CreateDirectory(Path.Combine(vault.Paths.StagingDirectory,"usb-requests"));
        foreach (var f in dir.EnumerateFiles("lv-request-*.json"))
            if (f.LastWriteTimeUtc<DateTime.UtcNow.AddMinutes(-5)) f.Delete();
        string name="lv-request-"+Guid.NewGuid().ToString("N")+".json";
        var path=Path.Combine(dir.FullName,name);
        File.WriteAllBytes(path,link.Message(ProgressKey(),kind,name));
        PortableShellDemo.SendFile(c.ContainerFolder,path);
    }

    async Task HandleMarker(PortableShellDemo.Candidate c,UsbRow old,UsbLinkDescriptor d)
    {
        string port=c.Locator;
        if (d.Challenge==null || !d.ProgressMailbox || d.Catalog.Length!=0 || d.ControlSequence!=0)
        {
            Drop(port);
            Ports[port]=new(d.Name,Setup);
            return;
        }
        var pc=Convert.ToHexStringLower(SHA256.HashData(ProgressKey().ExportSubjectPublicKeyInfo()));
        var phone=Store.FindDevice(d.DeviceKey);
        var link=old.Link;
        if (link!=null)
        {
            bool freshHello = d.Phase == "hello" && d.DeviceKey == link.Hello.DeviceKey &&
                (link.Connected || d.Installation != link.Hello.Installation || d.PublicKeyDigest != link.Hello.PublicKeyDigest);
            if (freshHello)
            {
                Drop(port);
                old = Ports[port] = new(d.Name, "Đang kiểm tra USB…");
                link = null;
            }
            else
            {
                string? failure=null;
                if (!link.Connected && Now>=link.Expires) failure="Yêu cầu đã hết hạn";
                else if (link.Matches(d) && d.Phase=="denied") failure="Điện thoại đã từ chối kết nối";
                else if (link.Hello.Challenge!=d.Challenge || link.Hello.PublicKeyDigest!=d.PublicKeyDigest ||
                         link.Hello.Installation!=d.Installation || link.Hello.DeviceKey!=d.DeviceKey ||
                         link.Connected && (!link.Matches(d) || d.Phase is not ("ready" or "permission" or "charging")))
                    failure="Yêu cầu đã bị hủy";
                if (failure!=null)
                {
                    Drop(port);
                    Ports[port]=new(d.Name,failure,d,Offer:true);
                    return;
                }
                if (!link.Connected)
                {
                    if (!link.Advance(d,Now)) return;
                    if (!link.Connected)
                    {
                        if (Ports.GetValueOrDefault(port)==old) Send(c,link,"confirm");
                        return;
                    }
                }
                if(old.Id!=null && link.Matches(d)) ConfirmPause(old.Id,d.ReceivedRevision);
                bool ready=d.Phase=="ready";
                string status=d.Phase switch {
                    "ready"=>"USB đã kết nối",
                    "charging"=>"USB đã kết nối · Chờ cắm sạc",
                    _=>"USB đã kết nối · Đang chờ quyền đọc ảnh và video"
                };
                if (old.Id!=null && old.Text==status && ready==AttachedUsb.Contains(old.Id)) return;
                var verified=ready ? link.Open(d) : d;
                await gate.WaitAsync(stop.Token);
                try
                {
                    lock(portLock)
                    {
                        if (Ports.GetValueOrDefault(port)!=old || stop.IsCancellationRequested) return;
                        phone=Store.FindDevice(d.DeviceKey) ?? Store.CreateUsbProfile(verified);
                        if (old.Id==null) Store.RememberUsb(phone.Id,port,verified);
                        if (!Store.MatchesUsbBinding(phone.Id,port,verified)) throw new UnauthorizedAccessException();
                        if (ready)
                        {
                            var ack=Store.GetUsbControlSequence(phone.Id,verified.Installation);
                            if (verified.ControlSequence>ack && verified.CanApply(phone.Revision,ack))
                                Store.ApplyUsbControl(phone.Id,verified);
                            Store.UpdateUsbCatalog(phone.Id,verified);
                        }
                        Ports[port]=old with {Id=phone.Id,Text=status};
                        if (ready)
                        {
                            ImmutableInterlocked.Update(ref attachedUsb,set=>set.Add(phone.Id));
                            published.Remove(phone.Id);
                            RequestUsb(phone.Id);
                        }
                        else DetectUsb(AttachedUsb.Where(x=>x!=phone.Id).ToHashSet());
                    }
                }
                finally { gate.Release(); }
                return;
            }
        }
        if (old.Hello?.PublicKeyDigest!=d.PublicKeyDigest || old.Hello?.Challenge!=d.Challenge)
            decisions.TryRemove(port,out _);
        decisions.TryRemove(port,out var choice);
        if (choice=="ignore") { Ports[port]=new(d.Name,"Đã bỏ qua",Ignored:true); return; }
        bool sameOffer = old.Offer && old.Hello?.Installation == d.Installation && old.Hello?.PublicKeyDigest == d.PublicKeyDigest;
        bool resume = !sameOffer && phone != null && d.TrustedPc == pc && Store.KnowsUsbIdentity(phone.Id, d);
        bool restore = !resume && !sameOffer && phone != null && d.TrustedPc == null && Store.CanAutoRestoreUsb(phone.Id, d);
        if (!resume && !restore && choice != d.Challenge)
        {
            if (!old.Offer || old.Hello?.Challenge!=d.Challenge || old.Hello?.PublicKeyDigest!=d.PublicKeyDigest ||
                old.Hello?.Installation!=d.Installation || old.Name!=d.Name)
                Ports[port]=new(d.Name,sameOffer?old.Text:"Cho phép sao lưu qua USB?",d,Offer:true);
            return;
        }
        link=new UsbHandshake(d,pc,Now);
        string kind = resume ? "resume" : restore ? "restore" : "pair";
        string label = restore ? "Đang khôi phục kết nối USB…" : Waiting;
        if (!Ports.TryUpdate(port,new(d.Name,label,d,link),old)) { link.Dispose(); return; }
        try { Send(c,link,kind); }
        catch
        {
            Drop(port);
            Ports[port]=new(d.Name,"Không gửi được yêu cầu USB",d,Offer:true);
        }
    }
}
