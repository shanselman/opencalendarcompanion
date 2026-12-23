using System.Globalization;
using System.Runtime.InteropServices;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

sealed class FakeRegionalSettingsSource : IRegionalSettingsSource
{
    public RegionalSettings Value { get; set; } = new("en-US", DayOfWeek.Sunday, false);
    public Exception? Failure { get; set; }

    public RegionalSettings Read() => Failure is { } failure ? throw failure : Value;
}

public class RegionalSettingsTests
{
    [Theory]
    [InlineData(0u, DayOfWeek.Monday)]
    [InlineData(1u, DayOfWeek.Tuesday)]
    [InlineData(5u, DayOfWeek.Saturday)]
    [InlineData(6u, DayOfWeek.Sunday)]
    [InlineData(7u, DayOfWeek.Sunday)] // out of range falls back instead of throwing
    public void WindowsCountsTheWeekFromMonday(uint windows, DayOfWeek expected) =>
        Assert.Equal(expected, Win32RegionalSettingsSource.FromWindowsDay(windows));

    [Fact]
    public void TheProviderStartsWithWhatTheSourceSays()
    {
        var source = new FakeRegionalSettingsSource { Value = new("pl-PL", DayOfWeek.Monday, true) };
        Assert.Equal(source.Value, new RegionalSettingsProvider(source).Current);
    }

    [Fact]
    public void RefreshRaisesChangedOnlyWhenSomethingChanged()
    {
        var source = new FakeRegionalSettingsSource();
        var provider = new RegionalSettingsProvider(source);
        var seen = new List<RegionalSettings>();
        provider.Changed += seen.Add;

        provider.Refresh();
        Assert.Empty(seen);

        source.Value = new("en-GB", DayOfWeek.Monday, true);
        provider.Refresh();
        Assert.Equal([source.Value], seen);
        Assert.Equal(source.Value, provider.Current);

        provider.Refresh();
        Assert.Single(seen);
    }

    [Fact]
    public void AFailingSourceKeepsTheLastGoodSettings()
    {
        var source = new FakeRegionalSettingsSource { Value = new("de-DE", DayOfWeek.Monday, true) };
        var provider = new RegionalSettingsProvider(source);
        var raised = false;
        provider.Changed += _ => raised = true;

        source.Failure = new ExternalException("boom");
        provider.Refresh();

        Assert.False(raised);
        Assert.Equal("de-DE", provider.Current.LocaleName);
    }

    [Fact]
    public void AFailingSourceAtStartupFallsBackToDefaults() =>
        Assert.Equal(RegionalSettings.Default,
            new RegionalSettingsProvider(new FakeRegionalSettingsSource { Failure = new ExternalException("boom") }).Current);

    [Fact]
    public void OnlyTheIntlBroadcastCountsAsARegionalChange()
    {
        var intl = Marshal.StringToHGlobalUni("intl");
        var theme = Marshal.StringToHGlobalUni("ImmersiveColorSet");
        try
        {
            Assert.True(RegionalSettingsProvider.IsRegionalChange(0x001A, intl));
            Assert.False(RegionalSettingsProvider.IsRegionalChange(0x001A, theme));
            Assert.False(RegionalSettingsProvider.IsRegionalChange(0x001A, IntPtr.Zero));
            Assert.False(RegionalSettingsProvider.IsRegionalChange(0x0001, intl));
            Assert.True(RegionalSettingsProvider.IsRegionalChange(0x0058, IntPtr.Zero)); // WM_INTLSETTINGCHANGE
        }
        finally
        {
            Marshal.FreeHGlobal(intl);
            Marshal.FreeHGlobal(theme);
        }
    }

    // The real Win32 calls: the constants are checked against what .NET reads for the same user.
    [Fact]
    public void Win32SourceAgreesWithTheCurrentCulture()
    {
        CultureInfo.CurrentCulture.ClearCachedData();
        var settings = new Win32RegionalSettingsSource().Read();
        var culture = CultureInfo.CurrentCulture;

        Assert.Equal(culture.Name, settings.LocaleName);
        Assert.Equal(culture.DateTimeFormat.FirstDayOfWeek, settings.FirstDayOfWeek);
    }

    // The auto-update path end to end: a real window receiving the broadcast Windows sends on a change.
    [Fact]
    public void ThePopupRefreshesWhenWindowsBroadcastsAnIntlChange()
    {
        var source = new FakeRegionalSettingsSource();
        var provider = new RegionalSettingsProvider(source);
        var seen = new List<RegionalSettings>();
        provider.Changed += seen.Add;
        var info = new AppInfo("TestCompanion", "Test Companion", "Open test", "https://outlook.office.com/", Keys.C, typeof(PopupForm).Assembly);
        using var form = new PopupForm(info, provider);
        source.Value = new("en-GB", DayOfWeek.Monday, true);

        var other = Marshal.StringToHGlobalUni("ImmersiveColorSet");
        var intl = Marshal.StringToHGlobalUni("intl");
        try
        {
            SendMessage(form.Handle, 0x001A, IntPtr.Zero, other);
            Assert.Empty(seen);
            SendMessage(form.Handle, 0x001A, IntPtr.Zero, intl);
            Assert.Equal([source.Value], seen);
        }
        finally
        {
            Marshal.FreeHGlobal(other);
            Marshal.FreeHGlobal(intl);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")] // the wide form, as Windows broadcasts it
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
