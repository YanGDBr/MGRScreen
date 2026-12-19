using System.Runtime.InteropServices;
using MGRScreen.Core.Capture;

namespace MGRScreen.App.Views;

public partial class RoomWindow
{
    private CaptureHealth _health = new();
    private uint _lastInputTime;

    private void CheckCaptureStall()
    {
        var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        bool activity = GetLastInputInfo(ref input) && input.Time != _lastInputTime;
        _lastInputTime = input.Time;
        var monitor = _target?.Monitor;
        var reason = _health.Check(Environment.TickCount64,
            FullscreenForegroundApp(monitor?.Handle), activity);
        if (reason is null) return;

        if (_target?.Next(_settings.CaptureMethod, _activeMethod) is not null)
        {
            _ = RecoverCaptureAsync(reason);
            return;
        }

        var message = $"{reason} Tente janela sem bordas ou mude o método de captura nas opções.";
        Diagnose(reason);
        StatusText.Text = message;
        ShowToast(message, "");
        ShowTrayBalloon(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size, Time; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private static bool FullscreenForegroundApp(IntPtr? selected)
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || window == GetShellWindow() || !GetWindowRect(window, out var rect))
            return false;
        GetWindowThreadProcessId(window, out var processId);
        if (processId == 0 || processId == Environment.ProcessId) return false;

        var monitor = MonitorFromWindow(window, 2);
        if (selected is not null && selected != monitor) return false;
        var info = new MonitorInfoNative { Size = Marshal.SizeOf<MonitorInfoNative>() };
        return GetMonitorInfo(monitor, ref info) &&
               rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top &&
               rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoNative
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoNative info);
}
