using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Companion;

// Applies Windows 11 Mica backdrop and immersive dark mode to borderless companion popups,
// with a clean opaque fallback on Windows 10, docked sidebars, opaque seasonal themes, and
// when Windows Transparency Effects are turned off.
internal static class MicaBackdrop
{
    const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const int DwmwaUseImmersiveDarkMode = 20;
    const int DwmwaSystemBackdropType = 38;
    const int DwmsbtNone = 1;
    const int DwmsbtMainWindow = 2; // Mica

    internal static bool IsWindows11MicaSupported() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    internal static bool IsTransparencyEnabled() =>
        Registry.GetValue(PersonalizeKey, "EnableTransparency", 1) is not 0;

    internal static bool WindowsUsesLightTheme() =>
        Registry.GetValue(PersonalizeKey, "AppsUseLightTheme", 0) is 1;

    internal static bool IsDarkMode(string theme, bool windowsUsesLightTheme) => theme switch
    {
        "light" => false,
        "dark" or "christmas" => true,
        _ => !windowsUsesLightTheme,
    };

    internal static bool ShouldUseMica(bool isWindows11MicaSupported, bool transparencyEnabled, string theme, bool docked) =>
        isWindows11MicaSupported && transparencyEnabled && !docked && theme != "christmas";

    internal static bool Apply(nint handle, bool enableMica, bool darkMode)
    {
        if (handle == 0) return false;
        var dark = darkMode ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        if (!IsWindows11MicaSupported()) return false;

        if (enableMica)
        {
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            _ = DwmExtendFrameIntoClientArea(handle, ref margins);
            var backdrop = DwmsbtMainWindow;
            return DwmSetWindowAttribute(handle, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
        }

        var none = DwmsbtNone;
        _ = DwmSetWindowAttribute(handle, DwmwaSystemBackdropType, ref none, sizeof(int));
        var zero = default(MARGINS);
        _ = DwmExtendFrameIntoClientArea(handle, ref zero);
        return false;
    }

    struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS margins);
}
