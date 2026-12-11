using System.Runtime.InteropServices;
using Microsoft.UI;

namespace Companion;

// Loads the application's embedded Win32 icon for the tray icon and WinUI AppWindow without System.Drawing.
public static class AppIcon
{
    static nint largeIcon;
    static nint smallIcon;
    static bool loaded;

    public static nint GetHandle(bool small = false)
    {
        EnsureLoaded();
        var handle = small ? smallIcon : largeIcon;
        return handle != 0 ? handle : LoadIconW(0, (nint)32512); // IDI_APPLICATION
    }

    public static IconId GetIconId() => Win32Interop.GetIconIdFromIcon(GetHandle());

    static void EnsureLoaded()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (Environment.ProcessPath is { } exe)
            {
                var large = new nint[1];
                var small = new nint[1];
                if (ExtractIconExW(exe, 0, large, small, 1) > 0)
                {
                    largeIcon = large[0];
                    smallIcon = small[0] != 0 ? small[0] : large[0];
                }
            }
        }
        catch { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconExW(string lpszFile, int nIconIndex, nint[] phiconLarge, nint[] phiconSmall, uint nIcons);
    [DllImport("user32.dll")]
    static extern nint LoadIconW(nint hInstance, nint lpIconName);
}
