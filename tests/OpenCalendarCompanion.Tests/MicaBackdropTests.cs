using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class MicaBackdropTests
{
    [Theory]
    [InlineData(true, true, "system", false, true)]
    [InlineData(true, true, "light", false, true)]
    [InlineData(true, true, "dark", false, true)]
    [InlineData(true, true, "pride", false, true)]
    [InlineData(true, true, "christmas", false, false)]
    [InlineData(true, true, "system", true, false)]
    [InlineData(true, false, "system", false, false)]
    [InlineData(false, true, "system", false, false)]
    public void EnablesMicaOnlyWhenSupportedTransparentUndockedAndCompatibleTheme(
        bool win11, bool transparency, string theme, bool docked, bool expected)
    {
        Assert.Equal(expected, MicaBackdrop.ShouldUseMica(win11, transparency, theme, docked));
    }

    [Theory]
    [InlineData("light", false, false)]
    [InlineData("light", true, false)]
    [InlineData("dark", true, true)]
    [InlineData("christmas", true, true)]
    [InlineData("system", true, false)]
    [InlineData("system", false, true)]
    [InlineData("pride", true, false)]
    [InlineData("pride", false, true)]
    public void ComputesImmersiveDarkModeForEveryTheme(string theme, bool windowsUsesLight, bool expectedDark)
    {
        Assert.Equal(expectedDark, MicaBackdrop.IsDarkMode(theme, windowsUsesLight));
    }
}
