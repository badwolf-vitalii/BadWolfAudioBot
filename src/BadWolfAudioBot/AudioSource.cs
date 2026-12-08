using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;

namespace BadWolfAudioBot;

internal sealed record AudioSource(string Label, string? DeviceId, int ProcessId = 0,
    nint Window = default, DateTime ProcessStartedUtc = default,
    int CaptureRootId = 0, DateTime CaptureRootStartedUtc = default)
{
    public bool IsDevice => DeviceId is not null;

    // The owner of a visible window and the root of its audio-rendering
    // process group need not be the same process (e.g. embedded browsers).
    public int TargetProcessId => CaptureRootId == 0 ? ProcessId : CaptureRootId;

    internal AudioSource WithCaptureRoot(int processId)
    {
        if (IsDevice || processId <= 0)
            throw new InvalidOperationException("A valid application process is required.");
        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            throw new InvalidOperationException("Audio process has already exited.");
        return this with
        {
            CaptureRootId = processId,
            CaptureRootStartedUtc = process.StartTime.ToUniversalTime()
        };
    }

    private static bool IsSameProcess(int id, DateTime startedUtc)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited && process.StartTime.ToUniversalTime() == startedUtc;
        }
        catch { return false; }
    }

    public bool IsSameWindow()
    {
        if (IsDevice) return true;
        if (!IsWindow(Window) || GetWindowThreadProcessId(Window, out uint pid) == 0 || pid != (uint)ProcessId)
            return false;
        return IsSameProcess(ProcessId, ProcessStartedUtc) &&
            (CaptureRootId == 0 || IsSameProcess(CaptureRootId, CaptureRootStartedUtc));
    }

    // Retain a still-available explicit selection. Otherwise prefer the exact
    // main window of this instance, never another window with a similar title.
    internal static AudioSource? SelectAfterRefresh(IReadOnlyList<AudioSource> sources,
        AudioSource? previous, int ownProcessId, nint ownWindow)
    {
        var retained = sources.FirstOrDefault(x => previous is not null &&
            x.IsDevice == previous.IsDevice &&
            (x.IsDevice ? x.DeviceId == previous.DeviceId :
                x.Window == previous.Window && x.ProcessId == previous.ProcessId &&
                x.ProcessStartedUtc == previous.ProcessStartedUtc));
        return retained ?? sources.FirstOrDefault(x => !x.IsDevice && ownWindow != 0 &&
            x.Window == ownWindow && x.ProcessId == ownProcessId);
    }

    public static List<AudioSource> Devices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var result = new List<AudioSource>();
        foreach (var device in devices)
        {
            using (device) result.Add(new(device.FriendlyName, device.ID));
        }
        return result.OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static List<AudioSource> Windows()
    {
        var result = new List<AudioSource>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            int length = GetWindowTextLength(hwnd);
            if (length <= 0) return true;
            var title = new StringBuilder(length + 1);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return true;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                result.Add(new($"{title}  [{process.ProcessName}, PID {pid}]", null,
                    (int)pid, hwnd, process.StartTime.ToUniversalTime()));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            return true;
        }, 0);
        return result.OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
