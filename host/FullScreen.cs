using System.Runtime.InteropServices;

namespace NostromoInfoPanel;

/// <summary>Tells whether the window in use fills a whole monitor, as games and full-screen video do.</summary>
internal static partial class FullScreen
{
    private const int Style = -16;
    private const int Caption = 0x00C00000;

    /// <param name="ignore">Bounds of the panel's own display, which doesn't count.</param>
    public static bool IsActive(Rectangle ignore)
    {
        var window = GetForegroundWindow();
        if (window == 0 || window == GetShellWindow() || !GetWindowRect(window, out var r)) return false;
        // A maximised window can also fill a monitor when the taskbar hides itself, but it keeps its title bar style.
        if ((GetWindowLongW(window, Style) & Caption) == Caption) return false;
        // The desktop fills the screen too, sometimes through a helper window.
        Span<char> name = stackalloc char[32];
        if (name[..GetClassNameW(window, name, name.Length)] is "WorkerW" or "Progman") return false;

        var bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        var monitor = Screen.FromRectangle(bounds).Bounds;
        return monitor != ignore && bounds.Contains(monitor);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32")]
    private static partial nint GetShellWindow();

    [LibraryImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint window, out Rect rect);

    [LibraryImport("user32")]
    private static partial int GetWindowLongW(nint window, int index);

    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetClassNameW(nint window, Span<char> name, int size);
}
