using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace NostromoInfoPanel;

/// <summary>Controls the backlight of the monitor a window is on, over the display cable (DDC/CI).</summary>
internal sealed partial class Backlight
{
    private readonly nint _window;
    // Monitors take a moment to react, so only the newest level waits its turn.
    private readonly Channel<int> _levels = Channel.CreateBounded<int>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _worker;

    public Backlight(nint window)
    {
        _window = window;
        _worker = Task.Run(async () =>
        {
            await foreach (var level in _levels.Reader.ReadAllAsync()) Write(level);
        });
    }

    /// <summary>The current level, 0-100, or null if the monitor doesn't allow control.</summary>
    public int? Read() => WithMonitor((nint monitor, out int level) =>
    {
        level = 0;
        if (!GetMonitorBrightness(monitor, out var min, out var now, out var max) || max <= min) return false;
        level = (int)Math.Round((now - min) * 100.0 / (max - min));
        return true;
    });

    public void Set(int level) => _levels.Writer.TryWrite(level);

    /// <summary>Applies a last level and waits briefly for it to take effect.</summary>
    public void Finish(int level)
    {
        Set(level);
        _levels.Writer.Complete();
        _worker.Wait(TimeSpan.FromSeconds(2));
    }

    private void Write(int level) => WithMonitor((nint monitor, out int result) =>
    {
        result = level;
        return GetMonitorBrightness(monitor, out var min, out _, out var max)
            && SetMonitorBrightness(monitor, min + (uint)Math.Round((max - min) * Math.Clamp(level, 0, 100) / 100.0));
    });

    private delegate bool MonitorCall(nint monitor, out int result);

    // Looks the monitor up every time: its handle stops working after sleep or a display change.
    private unsafe int? WithMonitor(MonitorCall call)
    {
        PhysicalMonitor monitor;
        if (!GetPhysicalMonitorsFromHMONITOR(MonitorFromWindow(_window, 2), 1, &monitor)) return null;
        try { return call(monitor.Handle, out var result) ? result : null; }
        finally { DestroyPhysicalMonitor(monitor.Handle); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private unsafe struct PhysicalMonitor
    {
        public nint Handle;
        public fixed char Description[128];
    }

    [LibraryImport("user32")]
    private static partial nint MonitorFromWindow(nint window, uint flags);

    [LibraryImport("dxva2")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetPhysicalMonitorsFromHMONITOR(nint monitor, uint count, PhysicalMonitor* monitors);

    [LibraryImport("dxva2")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyPhysicalMonitor(nint monitor);

    [LibraryImport("dxva2")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorBrightness(nint monitor, out uint min, out uint current, out uint max);

    [LibraryImport("dxva2")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMonitorBrightness(nint monitor, uint level);
}
