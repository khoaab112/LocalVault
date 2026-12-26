namespace LocalVault.Core.Sync;

public enum BackupState { NoFolders, Empty, Waiting, Running, Paused, Complete, Review, Unchanged }

public static class BackupStatus
{
    public static BackupState State(this Phone phone, bool running)
    {
        var selected=phone.Albums.Where(a=>a.Selected).ToArray();
        if (selected.Length==0) return BackupState.NoFolders;
        if (phone.Paused) return BackupState.Paused;
        if (running) return BackupState.Running;
        if (selected.All(a=>a.Count==0)) return BackupState.Empty;
        static bool IsCompleteStatus(string? s) => s == "Đã sao lưu toàn bộ" || s == "Đã bỏ qua tệp bị xóa trên PC";
        if (selected.Any(a=>a.Status!=null && !IsCompleteStatus(a.Status))) return BackupState.Review;
        return selected.All(a=>IsCompleteStatus(a.Status) || a.Count==0 && a.Status==null)
            ? BackupState.Complete : BackupState.Waiting;
    }

    public static string Caption(this BackupState state) => state switch
    {
        BackupState.NoFolders => "Chưa chọn thư mục",
        BackupState.Empty => "Thư mục trống",
        BackupState.Complete => "Đã sao lưu xong",
        BackupState.Review => "Cần đối chiếu lại",
        BackupState.Unchanged => "Không có sự thay đổi",
        BackupState.Paused => "Tiếp tục",
        BackupState.Running => "Tạm dừng",
        _ => "Chờ sao lưu"
    };
}
