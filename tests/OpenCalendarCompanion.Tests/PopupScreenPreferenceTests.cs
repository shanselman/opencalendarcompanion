using System.Drawing;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class PopupScreenPreferenceTests
{
    [Fact]
    public void RightDockNeverJumpsInwardDuringRepeatedResizesOnAnOffsetMonitor()
    {
        var bounds = new Rectangle(-950, -160, 630, 1400);
        foreach (var (x, width) in new[] { (-1040, 720), (-1700, 1200), (-400, 480), (-950, 630) })
        {
            bounds = PopupForm.ResizeDockBounds("right", bounds, new Point(x, 500), 144);

            Assert.Equal(new Rectangle(-320 - width, -160, width, 1400), bounds);
        }
    }

    [Fact]
    public void LeftAndTopDockResizeOnlyTheInnerEdge()
    {
        var left = new Rectangle(1920, 100, 420, 1000);
        var top = new Rectangle(1920, 100, 1600, 220);
        var cursor = new Point(2440, 400);

        Assert.Equal(new Rectangle(1920, 100, 520, 1000), PopupForm.ResizeDockBounds("left", left, cursor, 96));
        Assert.Equal(new Rectangle(1920, 100, 1600, 300), PopupForm.ResizeDockBounds("top", top, cursor, 96));
    }

    [Theory]
    [InlineData(144, 96, 420, 720, 80, 16)]
    [InlineData(96, 144, 630, 1080, 180, 36)]
    public void CrossMonitorDragScalesTheWindowAndGrabOffset(int sourceDpi, int targetDpi, int width, int height, int xOffset, int yOffset)
    {
        var bounds = PopupDragPlacement.AtCursor(new Point(-1200, 100), new Point(120, 24), sourceDpi, targetDpi,
            new Size(420, 720), new Rectangle(-1920, -160, 1920, 1440));

        Assert.Equal(new Rectangle(-1200 - xOffset, 100 - yOffset, width, height), bounds);
    }

    [Fact]
    public void CrossMonitorDragFitsAShorterDisplayAndRecoversFullSizeOnReturn()
    {
        var logicalSize = new Size(420, 720);
        var offset = new Point(150, 30);
        var small = new Rectangle(1920, 200, 400, 600);
        var large = new Rectangle(0, 0, 1920, 1200);

        Assert.Equal(small, PopupDragPlacement.AtCursor(new Point(1921, 201), offset, 144, 96, logicalSize, small));
        Assert.Equal(new Rectangle(1050, 120, 630, 1080),
            PopupDragPlacement.AtCursor(new Point(1200, 180), offset, 144, 144, logicalSize, large));
    }

    [Fact]
    public void LauncherAndHotkeyReturnToTheLastMonitor()
    {
        var preference = new PopupScreenPreference();
        var launchPoint = new Point(-1800, 400);
        var leftMonitor = new Point(-2560, 0);
        var otherMonitor = new Point(400, 400);

        Assert.Equal(launchPoint, preference.Select(preference.LauncherAnchor(launchPoint), otherMonitor));
        preference.Remember(leftMonitor);

        Assert.Null(preference.LauncherAnchor(otherMonitor));
        Assert.Equal(leftMonitor, preference.Select(preference.LauncherAnchor(otherMonitor), otherMonitor));
        Assert.Equal(leftMonitor, preference.Select(null, otherMonitor));
    }

    [Fact]
    public void ClickingAnotherTaskbarChangesTheRememberedMonitor()
    {
        var preference = new PopupScreenPreference();
        var leftMonitor = new Point(-2560, 0);
        var otherMonitor = new Point(0, 0);
        var taskbarButton = new Point(500, 1400);
        preference.Remember(leftMonitor);

        Assert.Equal(taskbarButton, preference.Select(taskbarButton, leftMonitor));
        preference.Remember(otherMonitor);

        Assert.Equal(otherMonitor, preference.Select(null, leftMonitor));
    }

    [Fact]
    public void FirstOpenWithoutAnAnchorUsesTheCursorMonitor()
    {
        var preference = new PopupScreenPreference();
        var cursor = new Point(500, 400);

        Assert.Equal(cursor, preference.Select(null, cursor));
    }

    [Fact]
    public void RelaunchFromTaskbarUsesItsMonitorInsteadOfTheRememberedMonitor()
    {
        var preference = new PopupScreenPreference();
        var rememberedMonitor = new Point(-2560, 0);
        var taskbarButton = new Point(500, 1400);
        preference.Remember(rememberedMonitor);

        Assert.Equal(taskbarButton, preference.LauncherAnchor(taskbarButton, onTaskbar: true));
        Assert.Null(preference.LauncherAnchor(taskbarButton));
    }
}
