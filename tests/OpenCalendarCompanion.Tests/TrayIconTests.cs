using System.Windows.Forms;
using Companion;
using Microsoft.Win32;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class TrayIconTests
{
    [Fact]
    public void TrayIconIsOptInImmediateAndRememberedPerApp()
    {
        var id = $@"OpenCompanionTests\{Guid.NewGuid():N}";
        try
        {
            using var icon = new NotifyIcon();
            using var toggle = TrayContext.CreateTrayToggle(icon, id + @"\Calendar");
            Assert.False(icon.Visible);
            Assert.False(toggle.Checked);
            toggle.PerformClick();
            Assert.True(icon.Visible);
            Assert.True(toggle.Checked);

            using var other = new NotifyIcon();
            using var otherToggle = TrayContext.CreateTrayToggle(other, id + @"\People");
            Assert.False(other.Visible);

            using var restarted = new NotifyIcon();
            using var restored = TrayContext.CreateTrayToggle(restarted, id + @"\Calendar");
            Assert.True(restarted.Visible);
            Assert.True(restored.Checked);
            restored.PerformClick();
            Assert.False(restarted.Visible);
            Assert.False(restored.Checked);
            using var off = TrayContext.CreateTrayToggle(restarted, id + @"\Calendar");
            Assert.False(restarted.Visible);
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree($@"Software\{id}", false); }
    }
}
