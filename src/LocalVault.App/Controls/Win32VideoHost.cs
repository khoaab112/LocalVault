using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace LocalVault.App.Controls;

/// <summary>
/// Win32 child window HwndHost thuần với nền đen tuyệt đối (#000000) để nhúng trực tiếp LibVLC MediaPlayer.Hwnd.
/// Bắt 100% cú click chuột (kể cả khi click thẳng lên vùng Direct3D11 video) thông qua:
/// - DisableChildMouseCapture(): tắt nhận chuột của cửa sổ con nội bộ LibVLC để chuột xuyên thẳng về host
/// - WM_LBUTTONDOWN / WM_LBUTTONDBLCLK / WM_PARENTNOTIFY trong CustomWndProc
/// </summary>
public sealed class Win32VideoHost : HwndHost
{
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;

    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_DBLCLKS = 0x0008;
    private const int BLACK_BRUSH = 4;

    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_PARENTNOTIFY = 0x0210;

    private const string WindowClassName = "LocalVaultBlackVideoHostClass";
    private static readonly object ClassRegisterLock = new();
    private static bool _classRegistered;
    private static WndProcDelegate? _pinnedWndProc;
    private static readonly ConcurrentDictionary<IntPtr, Win32VideoHost> ActiveHosts = new();

    private IntPtr _hwndChild = IntPtr.Zero;

    public IntPtr VideoHandle => _hwndChild;

    public event Action? VideoClicked;

    /// <summary>
    /// Vô hiệu hóa hit-test chuột trên các cửa sổ con nội bộ do LibVLC Direct3D11 tạo ra
    /// (không ảnh hưởng đến render 60fps của Direct3D11) để mọi cú click đi thẳng vào Win32VideoHost!
    /// </summary>
    public void DisableChildMouseCapture()
    {
        if (_hwndChild == IntPtr.Zero)
            return;

        EnumChildWindows(_hwndChild, (childHwnd, _) =>
        {
            EnableWindow(childHwnd, false);
            return true;
        }, IntPtr.Zero);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClassRegistered();

        IntPtr hInstance = GetModuleHandle(null);
        _hwndChild = CreateWindowEx(
            0,
            WindowClassName,
            string.Empty,
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (_hwndChild == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Không thể tạo cửa sổ Win32 video host.");

        ActiveHosts[_hwndChild] = this;
        return new HandleRef(this, _hwndChild);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != IntPtr.Zero)
        {
            ActiveHosts.TryRemove(hwnd.Handle, out _);
            DestroyWindow(hwnd.Handle);
        }
        _hwndChild = IntPtr.Zero;
    }

    private static void EnsureWindowClassRegistered()
    {
        if (_classRegistered)
            return;

        lock (ClassRegisterLock)
        {
            if (_classRegistered)
                return;

            _pinnedWndProc = CustomWndProc;
            IntPtr hInstance = GetModuleHandle(null);
            IntPtr blackBrush = GetStockObject(BLACK_BRUSH);

            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_pinnedWndProc),
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = hInstance,
                hIcon = IntPtr.Zero,
                hCursor = IntPtr.Zero,
                hbrBackground = blackBrush,
                lpszMenuName = null,
                lpszClassName = WindowClassName,
                hIconSm = IntPtr.Zero
            };

            ushort atom = RegisterClassEx(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 1410)
                    throw new Win32Exception(err, "Không thể đăng ký lớp cửa sổ Win32 video host.");
            }

            _classRegistered = true;
        }
    }

    private static IntPtr CustomWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        bool isClick = msg is WM_LBUTTONDOWN or WM_LBUTTONDBLCLK;
        if (!isClick && msg == WM_PARENTNOTIFY)
        {
            uint childEvent = (uint)(wParam.ToInt64() & 0xFFFF);
            isClick = childEvent is WM_LBUTTONDOWN or WM_LBUTTONDBLCLK;
        }

        if (isClick && ActiveHosts.TryGetValue(hWnd, out var host))
        {
            host.Dispatcher.BeginInvoke(() => host.VideoClicked?.Invoke());
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int fnObject);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpszClassName,
        string lpszWindowName,
        int style,
        int x, int y,
        int width, int height,
        IntPtr hwndParent,
        IntPtr hMenu,
        IntPtr hInst,
        IntPtr pvParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool bEnable);
}
