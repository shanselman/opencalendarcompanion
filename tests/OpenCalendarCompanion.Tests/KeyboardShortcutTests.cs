using System.Windows.Forms;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class KeyboardShortcutTests
{
    [Theory]
    [InlineData(Keys.C, "Win+Alt+C")]
    [InlineData(Keys.P, "Win+Alt+P")]
    [InlineData(Keys.F, "Win+Alt+Shift+F")]
    public void DefaultsAvoidShortcutConflicts(Keys key, string expected) =>
        Assert.Equal(expected, KeyboardShortcut.Default(key).ToString());

    [Theory]
    [InlineData("0:67")]
    [InlineData("4:67")]
    [InlineData("16:67")]
    [InlineData("7:0")]
    [InlineData("7:131139")]
    [InlineData("bad")]
    public void InvalidSavedShortcutsAreRejected(string value) =>
        Assert.Throws<FormatException>(() => KeyboardShortcut.Parse(value));

    [Fact]
    public void CustomAndDisabledShortcutsRoundTrip()
    {
        foreach (var shortcut in new[] { new KeyboardShortcut(8, Keys.F12), new KeyboardShortcut(6, Keys.D3), KeyboardShortcut.Disabled })
            Assert.Equal(shortcut, KeyboardShortcut.Parse(shortcut.Serialize()));
    }

    [Fact]
    public void ConflictKeepsTheWorkingShortcutAndDoesNotSave()
    {
        var unregistered = new List<int>();
        var saved = false;
        using var registration = new ShortcutRegistration((id, _) => id == 1, unregistered.Add);
        var original = KeyboardShortcut.Default(Keys.C);
        Assert.True(registration.TrySet(original));
        Assert.False(registration.TrySet(new KeyboardShortcut(8, Keys.C), _ => saved = true));
        Assert.Equal(original, registration.Current);
        Assert.Equal(1, registration.Id);
        Assert.Empty(unregistered);
        Assert.False(saved);
    }

    [Fact]
    public void FailedSaveReleasesOnlyTheReplacement()
    {
        var unregistered = new List<int>();
        using var registration = new ShortcutRegistration((_, _) => true, unregistered.Add);
        var original = KeyboardShortcut.Default(Keys.P);
        registration.TrySet(original);
        Assert.Throws<IOException>(() => registration.TrySet(new KeyboardShortcut(8, Keys.P), _ => throw new IOException("Read only")));
        Assert.Equal(original, registration.Current);
        Assert.Equal(1, registration.Id);
        Assert.Equal([2], unregistered);
    }

    [Fact]
    public void ChangingAndDisablingSaveBeforeReleasingTheOldBinding()
    {
        var active = new HashSet<int>();
        using var registration = new ShortcutRegistration((id, _) => active.Add(id), id => active.Remove(id));
        registration.TrySet(KeyboardShortcut.Default(Keys.F));
        Assert.True(registration.TrySet(new KeyboardShortcut(8, Keys.F), _ => Assert.Equal(2, active.Count)));
        Assert.Single(active);
        Assert.True(registration.TrySet(KeyboardShortcut.Disabled, _ => Assert.Single(active)));
        Assert.Empty(active);
        Assert.Equal(0, registration.Id);
    }

    [Fact]
    public void DisablingAfterStartupConflictIsStillPersisted()
    {
        using var registration = new ShortcutRegistration((_, _) => false, _ => { });
        Assert.False(registration.TrySet(KeyboardShortcut.Default(Keys.C)));
        KeyboardShortcut? saved = null;
        Assert.True(registration.TrySet(KeyboardShortcut.Disabled, value => saved = value));
        Assert.Equal(KeyboardShortcut.Disabled, saved);
    }
}
