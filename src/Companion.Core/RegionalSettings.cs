using System.Runtime.InteropServices;

namespace Companion;

// What the person chose under Windows Settings > Time & language > Region (regional format).
// LocaleName is the regional-format locale, which can differ from the display language.
public sealed record RegionalSettings(string LocaleName, DayOfWeek FirstDayOfWeek, bool Uses24HourClock)
{
    public static readonly RegionalSettings Default = new("", DayOfWeek.Sunday, false);
}

// Where the settings come from. Tests supply a fake; the app uses Win32RegionalSettingsSource.
public interface IRegionalSettingsSource
{
    RegionalSettings Read();
}

// The seam the rest of the app depends on.
public interface IRegionalSettingsProvider
{
    RegionalSettings Current { get; }

    // Raised only when a refresh finds different settings. Raised on the thread that called Refresh.
    event Action<RegionalSettings>? Changed;

    void Refresh();
}

public sealed class RegionalSettingsProvider : IRegionalSettingsProvider
{
    const int WM_SETTINGCHANGE = 0x001A;
    const int WM_INTLSETTINGCHANGE = 0x0058;

    readonly IRegionalSettingsSource source;

    public RegionalSettingsProvider(IRegionalSettingsSource source)
    {
        this.source = source;
        Current = Read();
    }

    public RegionalSettings Current { get; private set; }

    public event Action<RegionalSettings>? Changed;

    public void Refresh()
    {
        var latest = Read();
        if (latest == Current) return;
        Current = latest;
        Changed?.Invoke(latest);
    }

    // Windows broadcasts WM_SETTINGCHANGE with the string "intl" when regional settings change.
    // WM_INTLSETTINGCHANGE is its obsolete predecessor.
    public static bool IsRegionalChange(int message, IntPtr lParam) =>
        message == WM_INTLSETTINGCHANGE ||
        message == WM_SETTINGCHANGE && lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "intl";

    // A source that fails must not take the app down: keep the last good value, or the defaults.
    RegionalSettings Read()
    {
        try { return source.Read(); }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't read the Windows regional settings: {0}", ex.Message);
            return Current ?? RegionalSettings.Default;
        }
    }
}

// Reads the current user's regional settings with GetLocaleInfoEx, which sees changes made while the
// app runs; CultureInfo.CurrentCulture is cached when the process starts.
public sealed class Win32RegionalSettingsSource : IRegionalSettingsSource
{
    const uint LOCALE_SNAME = 0x5C;
    const uint LOCALE_ITIME = 0x23;
    const uint LOCALE_IFIRSTDAYOFWEEK = 0x100C;
    const uint LOCALE_RETURN_NUMBER = 0x20000000;

    public RegionalSettings Read() => new(
        GetString(LOCALE_SNAME),
        FromWindowsDay(GetNumber(LOCALE_IFIRSTDAYOFWEEK)),
        GetNumber(LOCALE_ITIME) == 1);

    // Windows counts 0 = Monday ... 6 = Sunday; DayOfWeek counts 0 = Sunday.
    internal static DayOfWeek FromWindowsDay(uint day) =>
        day <= 6 ? (DayOfWeek)((day + 1) % 7) : DayOfWeek.Sunday;

    static string GetString(uint type)
    {
        var buffer = new char[85]; // LOCALE_NAME_MAX_LENGTH is 85
        var length = GetLocaleInfoEx(null, type, buffer, buffer.Length);
        if (length <= 0) throw new ExternalException("GetLocaleInfoEx failed.", Marshal.GetLastWin32Error());
        return new string(buffer, 0, length - 1);
    }

    static uint GetNumber(uint type)
    {
        if (GetLocaleInfoEx(null, type | LOCALE_RETURN_NUMBER, out var value, sizeof(uint) / sizeof(char)) <= 0)
            throw new ExternalException("GetLocaleInfoEx failed.", Marshal.GetLastWin32Error());
        return value;
    }

    // A null name means the current user's default locale.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetLocaleInfoEx(string? localeName, uint lcType, [Out] char[] data, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetLocaleInfoEx")]
    static extern int GetLocaleInfoEx(string? localeName, uint lcType, out uint data, int length);
}
