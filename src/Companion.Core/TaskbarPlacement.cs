using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Companion;

// Finds this app's pinned taskbar button, so a launch from the Start menu, a shortcut or the hotkey
// still opens the popup right above it. Windows has no API for a taskbar button's position, so we ask
// UI Automation for the button whose AutomationId is "Appid: <exe path>" (how the Windows 11
// taskbar names a pinned desktop app). Any failure just means "not found" and the popup uses its corner.
static class TaskbarPlacement
{
    public static Task<Point?> FindButtonAsync(Point preferred, string? appUserModelId = null) =>
        Task.Run(() => { try { return Find(preferred, appUserModelId); } catch { return null; } });

    static Point? Find(Point preferred, string? appUserModelId)
    {
        if (Environment.ProcessPath is not { } exe) return null;
        var uia = (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"))!)!;
        var isButton = uia.CreatePropertyCondition(30003 /* ControlType */, 50000 /* Button */);
        // With taskbars on several monitors the button can be on each; prefer the one where the user is.
        foreach (var bar in Taskbars().OrderByDescending(h => DisplayMonitor.FromHandle(h).Bounds.Contains(preferred)))
        {
            if (uia.ElementFromHandle(bar)?.FindAll(4 /* TreeScope_Descendants */, isButton) is not { } buttons) continue;
            IUIAutomationElement? button = null;
            for (int i = 0, best = 0; i < buttons.Length; i++)
            {
                var b = buttons.GetElement(i);
                var rank = Rank(b.GetCurrentPropertyValue(30011 /* AutomationId */) as string, exe, appUserModelId);
                if (rank > best) (button, best) = (b, rank);
            }
            if (button?.GetCurrentPropertyValue(30001 /* BoundingRectangle */) is double[] { Length: 4 } r && r[2] > 0 && r[3] > 0)
                return new Point((int)(r[0] + r[2] / 2), (int)(r[1] + r[3] / 2));
        }
        return null;
    }

    // 3: explicit AppUserModelID match. 2: pinned from this exe. 1: pinned from a same-named exe elsewhere,
    // because an update renames the folder (OpenCompanion-v0.2.1-win-x64 -> v0.4.1) but the pin keeps its path. 0: not ours.
    internal static int Rank(string? automationId, string exe, string? appUserModelId = null)
    {
        if (automationId?.StartsWith("Appid: ", StringComparison.Ordinal) != true) return 0;
        var id = automationId["Appid: ".Length..];
        if (!string.IsNullOrEmpty(appUserModelId) && id.Equals(appUserModelId, StringComparison.OrdinalIgnoreCase)) return 3;
        if (id.Equals(exe, StringComparison.OrdinalIgnoreCase)) return 2;
        return Path.GetFileName(id).Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    internal static Rectangle? BoundsFor(Rectangle monitor)
    {
        foreach (var bar in Taskbars())
        {
            if (DisplayMonitor.FromHandle(bar).Bounds != monitor) continue;
            if (!GetWindowRect(bar, out var rect))
            {
                Trace.TraceWarning($"Couldn't get taskbar bounds (Win32 error {Marshal.GetLastWin32Error()}).");
                continue;
            }
            if (rect.Right > rect.Left && rect.Bottom > rect.Top)
                return VisibleBounds(Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom), monitor);
            Trace.TraceWarning("Windows reported an empty taskbar rectangle.");
        }
        return null;
    }

    internal static Rectangle VisibleBounds(Rectangle taskbar, Rectangle monitor)
    {
        // Auto-hide moves most of the taskbar offscreen; reserve its full size even after it retracts.
        var width = Math.Min(taskbar.Width, monitor.Width);
        var height = Math.Min(taskbar.Height, monitor.Height);
        return new Rectangle(
            Math.Clamp(taskbar.X, monitor.Left, monitor.Right - width),
            Math.Clamp(taskbar.Y, monitor.Top, monitor.Bottom - height), width, height);
    }

    // A tray icon may be in the overflow flyout, above the taskbar rather than inside it.
    internal static Point TrayAnchor(Point cursor, Rectangle? taskbar) => taskbar is { } bar
        ? new Point(Math.Clamp(cursor.X, bar.Left, bar.Right - 1), Math.Clamp(cursor.Y, bar.Top, bar.Bottom - 1))
        : cursor;

    internal static Rectangle PopupBounds(Rectangle monitor, Rectangle workArea, Rectangle? taskbar, Point? anchor, Size size, int margin)
    {
        var horizontal = taskbar is { } bar ? bar.Width >= bar.Height : workArea.Width == monitor.Width;
        if (taskbar is { } bounds)
        {
            if (horizontal)
                workArea = bounds.Top + bounds.Height / 2 < monitor.Top + monitor.Height / 2
                    ? Rectangle.FromLTRB(workArea.Left, Math.Max(workArea.Top, bounds.Bottom), workArea.Right, workArea.Bottom)
                    : Rectangle.FromLTRB(workArea.Left, workArea.Top, workArea.Right, Math.Min(workArea.Bottom, bounds.Top));
            else
                workArea = bounds.Left + bounds.Width / 2 < monitor.Left + monitor.Width / 2
                    ? Rectangle.FromLTRB(Math.Max(workArea.Left, bounds.Right), workArea.Top, workArea.Right, workArea.Bottom)
                    : Rectangle.FromLTRB(workArea.Left, workArea.Top, Math.Min(workArea.Right, bounds.Left), workArea.Bottom);
        }
        var w = Math.Min(size.Width, workArea.Width - margin * 2);
        var h = Math.Min(size.Height, workArea.Height - margin * 2);
        var x = workArea.Left > monitor.Left ? workArea.Left + margin : workArea.Right - w - margin;
        var y = workArea.Top > monitor.Top ? workArea.Top + margin : workArea.Bottom - h - margin;
        if (anchor is { } p && monitor.Contains(p))
        {
            if (horizontal) x = Math.Clamp(p.X - w / 2, workArea.Left + margin, workArea.Right - w - margin);
            else y = Math.Clamp(p.Y - h / 2, workArea.Top + margin, workArea.Bottom - h - margin);
        }
        return new Rectangle(x, y, w, h);
    }

    static List<IntPtr> Taskbars()
    {
        var bars = new List<IntPtr>();
        var h = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null);
        if (h != IntPtr.Zero) bars.Add(h);
        for (h = IntPtr.Zero; (h = FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero;) bars.Add(h);
        return bars;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowTitle);
    [DllImport("user32.dll", SetLastError = true)] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    struct RECT { public int Left, Top, Right, Bottom; }

    // Just the UI Automation methods we call. The _NN placeholders keep each method at its vtable slot
    // (IUnknown is 0-2), checked against UIAutomationClient.h.
    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationCondition { }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement
    {
        void _03(); void _04(); void _05();
        IUIAutomationElementArray? FindAll(int scope, IUIAutomationCondition condition);
        void _07(); void _08(); void _09();
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetCurrentPropertyValue(int propertyId);
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElementArray
    {
        int Length { get; }
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation
    {
        void _03(); void _04(); void _05();
        IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
        void _07(); void _08(); void _09(); void _10(); void _11(); void _12(); void _13(); void _14();
        void _15(); void _16(); void _17(); void _18(); void _19(); void _20(); void _21(); void _22();
        IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
    }
}
