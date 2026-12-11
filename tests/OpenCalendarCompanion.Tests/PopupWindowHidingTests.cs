using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class PopupWindowHidingTests
{
    const int GwlExStyle = -20, WsExTopMost = 0x00000008;

    [Fact]
    public void ActiveDismissDropsTopMostMinimizesAndMovesToBottomWithoutActivating()
    {
        var calls = new List<string>();
        PopupWindowHiding.Minimize(
            handle: 42,
            isForeground: true,
            setWindowPos: (h, after, _, _, _, _, flags) =>
            {
                calls.Add($"pos:{h}:{after}:{flags}");
                return true;
            },
            showWindow: (h, cmd) =>
            {
                calls.Add($"show:{h}:{cmd}");
                return true;
            });

        Assert.Equal(
        [
            $"pos:42:{PopupWindowHiding.HwndNoTopMost}:{PopupWindowHiding.SwpNoActivateZOrder}",
            $"show:42:{PopupWindowHiding.SwMinimize}",
            $"pos:42:{PopupWindowHiding.HwndBottom}:{PopupWindowHiding.SwpNoActivateZOrder}",
        ], calls);
    }

    [Fact]
    public void InactiveDismissMinimizesWithoutActivatingAndMovesStraightToBottom()
    {
        var calls = new List<string>();
        PopupWindowHiding.Minimize(
            handle: 42,
            isForeground: false,
            setWindowPos: (h, after, _, _, _, _, flags) =>
            {
                calls.Add($"pos:{h}:{after}:{flags}");
                return true;
            },
            showWindow: (h, cmd) =>
            {
                calls.Add($"show:{h}:{cmd}");
                return true;
            });

        Assert.Equal(
        [
            $"show:42:{PopupWindowHiding.SwShowMinNoActive}",
            $"pos:42:{PopupWindowHiding.HwndBottom}:{PopupWindowHiding.SwpNoActivateZOrder}",
        ], calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MinimizedTopMostPopupDropsTopMostAndMovesBehindNormalWindows(bool isForeground)
    {
        using var previous = CreateHiddenWindow("Previous", topMost: false);
        using var secondPrevious = CreateHiddenWindow("SecondPrevious", topMost: false);
        using var popup = CreateHiddenWindow("Popup", topMost: true);
        secondPrevious.Show();
        previous.Show();
        popup.Show();
        Application.DoEvents();

        Assert.True(IsTopMost(popup.Handle));
        Assert.True(ZOrderIndex(popup.Handle) < ZOrderIndex(previous.Handle));

        PopupWindowHiding.Minimize(popup.Handle, isForeground);
        Application.DoEvents();

        Assert.Equal(FormWindowState.Minimized, popup.WindowState);
        Assert.False(IsTopMost(popup.Handle));
        var previousRank = ZOrderIndex(previous.Handle);
        var secondPreviousRank = ZOrderIndex(secondPrevious.Handle);
        var popupRank = ZOrderIndex(popup.Handle);
        Assert.True(previousRank >= 0);
        Assert.True(secondPreviousRank >= 0);
        Assert.True(popupRank > previousRank);
        Assert.True(popupRank > secondPreviousRank);
    }

    [Fact]
    public void PopupFormDisablesMaximizeBox()
    {
        const int GwlStyle = -16, WsMaximizeBox = 0x00010000;
        var info = new AppInfo("TestCompanion", "Test Companion", "Open test", "https://outlook.office.com/", Keys.C, typeof(PopupForm).Assembly);
        using var form = new PopupForm(info);

        Assert.False(form.MaximizeBox);
        Assert.Equal(0, GetWindowLong(form.Handle, GwlStyle) & WsMaximizeBox);
    }

    static Form CreateHiddenWindow(string title, bool topMost) => new()
    {
        Text = title,
        FormBorderStyle = FormBorderStyle.None,
        StartPosition = FormStartPosition.Manual,
        Location = new Point(-20000, -20000),
        Size = new Size(100, 100),
        Opacity = 0,
        ShowInTaskbar = false,
        TopMost = topMost,
    };

    static bool IsTopMost(nint handle) => (GetWindowLong(handle, GwlExStyle) & WsExTopMost) != 0;

    static int ZOrderIndex(nint target)
    {
        var index = 0;
        var found = -1;
        EnumWindows((h, _) =>
        {
            if (h == target) { found = index; return false; }
            index++;
            return true;
        }, 0);
        return found;
    }

    delegate bool EnumWindowsProc(nint hWnd, nint lParam);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
}
