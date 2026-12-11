using System.Drawing;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class TaskbarPlacementTests
{
    [Fact]
    public void FindsThePinAfterAnUpdateRenamedTheFolder()
    {
        const string exe = @"C:\Users\me\Downloads\OpenCompanion-v0.4.1-win-x64\OpenCalendarCompanion.exe";
        const string aumid = "OpenCompanion.OpenCalendarCompanion";

        Assert.Equal(3, TaskbarPlacement.Rank("Appid: " + aumid.ToUpperInvariant(), exe, aumid));
        Assert.Equal(2, TaskbarPlacement.Rank("Appid: " + exe.ToUpperInvariant(), exe, aumid));
        Assert.Equal(1, TaskbarPlacement.Rank(@"Appid: C:\Users\me\Downloads\OpenCompanion-v0.2.1-win-x64\OpenCalendarCompanion.exe", exe, aumid));
        Assert.Equal(0, TaskbarPlacement.Rank(@"Appid: C:\Users\me\Downloads\OpenCompanion-v0.2.1-win-x64\OpenPeopleCompanion.exe", exe, aumid));
        Assert.Equal(0, TaskbarPlacement.Rank("Appid: OpenCompanion.OpenPeopleCompanion", exe, aumid));
        Assert.Equal(0, TaskbarPlacement.Rank("Appid: Microsoft.M365Companions_8wekyb3d8bbwe!Calendar", exe, aumid));
        Assert.Equal(0, TaskbarPlacement.Rank(null, exe, aumid));
    }

    [Theory]
    [InlineData(960, 750)]
    [InlineData(1890, 1488)]
    [InlineData(20, 12)]
    public void BottomTaskbarAndTrayClicksOpenAboveTheClickedIcon(int clickX, int expectedX)
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var taskbar = new Rectangle(0, 1032, 1920, 48);

        var bounds = TaskbarPlacement.PopupBounds(monitor, new Rectangle(0, 0, 1920, 1032), taskbar,
            new Point(clickX, 1060), new Size(420, 720), 12);

        Assert.Equal(new Rectangle(expectedX, 300, 420, 720), bounds);
    }

    [Theory]
    [InlineData(1890, 1060)]
    [InlineData(1800, 920)]
    public void TrayAndOverflowClicksUseTheTrayInsteadOfTheCenteredPin(int clickX, int clickY)
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var taskbar = new Rectangle(0, 1032, 1920, 48);
        var anchor = TaskbarPlacement.TrayAnchor(new Point(clickX, clickY), taskbar);

        Assert.True(taskbar.Contains(anchor));
        Assert.Equal(new Rectangle(1488, 300, 420, 720),
            TaskbarPlacement.PopupBounds(monitor, monitor, taskbar, anchor, new Size(420, 720), 12));
    }

    [Theory]
    [InlineData(0, 1032, 1920, 48, 960, 1060, 750, 300)]
    [InlineData(0, 1078, 1920, 48, 960, 1060, 750, 300)]
    [InlineData(0, 0, 1920, 48, 960, 24, 750, 60)]
    [InlineData(0, -46, 1920, 48, 960, 24, 750, 60)]
    [InlineData(0, 0, 48, 1080, 24, 500, 60, 140)]
    [InlineData(-46, 0, 48, 1080, 24, 500, 60, 140)]
    [InlineData(1872, 0, 48, 1080, 1890, 500, 1440, 140)]
    [InlineData(1918, 0, 48, 1080, 1890, 500, 1440, 140)]
    public void AutoHideTaskbarReservesItsFullSizeOnEveryEdge(
        int barX, int barY, int barWidth, int barHeight, int clickX, int clickY, int expectedX, int expectedY)
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var taskbar = TaskbarPlacement.VisibleBounds(new Rectangle(barX, barY, barWidth, barHeight), monitor);

        // Auto-hide leaves the work area equal to the screen, even while the taskbar is visible.
        var bounds = TaskbarPlacement.PopupBounds(monitor, monitor, taskbar,
            new Point(clickX, clickY), new Size(420, 720), 12);

        Assert.True(taskbar.Contains(new Point(clickX, clickY)));
        Assert.Equal(new Rectangle(expectedX, expectedY, 420, 720), bounds);
    }

    [Fact]
    public void AutoHideTaskbarWorksOnANegativeOriginMonitor()
    {
        var monitor = new Rectangle(-1920, -200, 1920, 1080);
        var taskbar = TaskbarPlacement.VisibleBounds(new Rectangle(-1920, 878, 1920, 48), monitor);

        var bounds = TaskbarPlacement.PopupBounds(monitor, monitor, taskbar,
            new Point(-960, 850), new Size(420, 720), 12);

        Assert.Equal(new Rectangle(-1920, 832, 1920, 48), taskbar);
        Assert.Equal(new Rectangle(-1170, 100, 420, 720), bounds);
    }

    [Fact]
    public void PlacementPreservesSpaceReservedByOtherAppbars()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var taskbar = new Rectangle(0, 1032, 1920, 48);
        var workArea = new Rectangle(80, 40, 1840, 1040);

        var bounds = TaskbarPlacement.PopupBounds(monitor, workArea, taskbar,
            new Point(20, 1060), new Size(420, 720), 12);

        Assert.Equal(new Rectangle(92, 52, 420, 720), bounds);
    }

    [Fact]
    public void PopupFitsASmallWorkAreaWithAnAutoHideTaskbar()
    {
        var monitor = new Rectangle(0, 0, 400, 600);
        var taskbar = new Rectangle(0, 552, 400, 48);

        var bounds = TaskbarPlacement.PopupBounds(monitor, monitor, taskbar,
            new Point(200, 580), new Size(420, 720), 12);

        Assert.Equal(new Rectangle(12, 12, 376, 528), bounds);
    }

    [Fact]
    public void MissingTaskbarKeepsTheWorkAreaCornerFallback()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);

        Assert.Equal(new Rectangle(1488, 348, 420, 720),
            TaskbarPlacement.PopupBounds(monitor, monitor, null, null, new Size(420, 720), 12));
    }
}
