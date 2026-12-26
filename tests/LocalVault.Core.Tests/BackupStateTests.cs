using LocalVault.Core.Sync;

namespace LocalVault.Core.Tests;

public class BackupStateTests
{
    static Phone Profile(params Album[] albums) => new("id","phone",1,false,0,albums,false);
    static readonly Album Folder=new("camera","Camera",1,500,true);
    static readonly Album Done=Folder with { Status="Đã sao lưu toàn bộ" };

    [Fact]
    public void EmptyAndUnselectedNeverOfferPause()
    {
        Assert.Equal(BackupState.NoFolders,Profile().State(false));
        Assert.Equal(BackupState.NoFolders,Profile(Folder with {Selected=false}).State(true));
        Assert.Equal(BackupState.Empty,Profile(Folder with {Count=0}).State(false));
    }

    [Fact]
    public void CompletionRequiresEverySelectedFolder()
    {
        var other=Folder with { Id="other" };
        Assert.Equal(BackupState.Waiting,Profile(Done,other).State(false));
        Assert.Equal(BackupState.Review,Profile(Done,other with { Status="Cần đối chiếu lại" }).State(false));
        Assert.Equal(BackupState.Complete,Profile(Done,other with { Status="Đã bỏ qua tệp bị xóa trên PC" }).State(false));
        Assert.Equal(BackupState.Complete,Profile(Done,other with {Selected=false}).State(false));
        Assert.Equal(BackupState.Running,Profile(Done).State(true));
        Assert.Equal(BackupState.Paused,(Profile(Done) with { Paused=true }).State(false));
    }

    [Fact]
    public void PhoneInventoryMustBeCoveredEvenWithExtraMtpItem()
    {
        var expected=UsbInventory.Digest([("mùa hè.jpg",120),("sample.mp4",400)]);
        var album=Folder with {Count=2,Bytes=520};
        Assert.True(UsbInventory.Covers(album,expected,[("sample.mp4",400),("extra.jpg",120),("mùa hè.jpg",120)]));
        Assert.False(UsbInventory.Covers(album,expected,[("sample.mp4",400),("wrong.jpg",120)]));
        Assert.False(UsbInventory.Covers(album,expected,[("sample.mp4",400)]));
        Assert.False(UsbInventory.Covers(album,expected,[("sample.mp4",399),("mùa hè.jpg",120),("other.jpg",1)]));
    }
}
