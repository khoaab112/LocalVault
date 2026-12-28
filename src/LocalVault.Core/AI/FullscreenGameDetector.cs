using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalVault.Core.AI;

/// <summary>
/// Phát hiện nhẹ (cache mỗi 1.5 giây, ~0% CPU) khi người dùng đang chơi game
/// hoặc mở ứng dụng toàn màn hình (Exclusive Fullscreen Direct3D hoặc Borderless Windowed)
/// để các luồng quét AI / OCR / Semantic tự động tạm dừng, trả 100% GPU &amp; CPU cho game.
/// </summary>
public static class FullscreenGameDetector
{
    private const long CheckIntervalMs = 1500;
    private const long ResumeCooldownMs = 6000;

    private const int QunsBusy = 2;
    private const int QunsRunningD3DFullScreen = 3;
    private const int QunsPresentationMode = 4;

    private const uint MonitorDefaultToNearest = 2;
    private const int GwlStyle = -16;
    private const long WsCaption = 0x00C00000L;
    private const long WsPopup = 0x80000000L;

    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;
    private static readonly object Sync = new();
    private static long _lastCheckTick;
    private static long _lastDetectedTick;
    private static bool _cachedActive;

    public static bool IsExternalFullscreenActive()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastCheckTick) < CheckIntervalMs)
            return Volatile.Read(ref _cachedActive);

        lock (Sync)
        {
            now = Environment.TickCount64;
            if (now - _lastCheckTick < CheckIntervalMs)
                return _cachedActive;

            bool detected = DetectNowWindows();
            if (detected)
                _lastDetectedTick = now;

            // Giữ trạng thái tạm dừng thêm 6 giây sau khi Alt+Tab khỏi game để tránh GPU giật khi quay lại game ngay
            bool active = detected || (_lastDetectedTick > 0 && now - _lastDetectedTick < ResumeCooldownMs);
            _cachedActive = active;
            _lastCheckTick = now;
            return active;
        }
    }

    private static bool DetectNowWindows()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return false;

            GetWindowThreadProcessId(fg, out uint fgPid);
            if (fgPid == 0 || fgPid == CurrentProcessId)
                return false;

            // 1. Kiểm tra trạng thái chuẩn của Windows Shell (bắt Exclusive D3D Fullscreen & Presentation)
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                if (state is QunsRunningD3DFullScreen or QunsBusy or QunsPresentationMode)
                    return true;
            }

            // 2. Bắt game Borderless Windowed (chiếm trọn màn hình và không có thanh tiêu đề WS_CAPTION)
            if (IsShellDesktopWindow(fg))
                return false;

            if (!GetWindowRect(fg, out RECT winRect))
                return false;

            IntPtr hMon = MonitorFromWindow(fg, MonitorDefaultToNearest);
            if (hMon == IntPtr.Zero)
                return false;

            var monInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMon, ref monInfo))
                return false;

            var mon = monInfo.rcMonitor;
            bool coversFullMonitor = winRect.Left <= mon.Left
                && winRect.Top <= mon.Top
                && winRect.Right >= mon.Right
                && winRect.Bottom >= mon.Bottom;

            if (!coversFullMonitor)
                return false;

            long style = GetWindowLongPtrCompat(fg, GwlStyle).ToInt64();
            bool isBorderless = (style & WsCaption) == 0 || (style & WsPopup) != 0;
            return isBorderless;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsShellDesktopWindow(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        if (len <= 0)
            return false;

        string cls = sb.ToString();
        return cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
}
