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
    public void ActiveDismissDropsTopMostBeforeHiding()
    {
        var calls = new List<string>();
        PopupWindowHiding.Hide(
            handle: 42,
            isForeground: true,
            setWindowPos: (h, after, _, _, _, _, flags) =>
            {
                calls.Add($"pos:{h}:{after}:{flags}");
                return true;
            },
            hideForm: () => calls.Add("hide"));

        Assert.Equal(
        [
            $"pos:42:{PopupWindowHiding.HwndNoTopMost}:{PopupWindowHiding.SwpNoActivateZOrder}",
            "hide",
        ], calls);
    }

    [Fact]
    public void InactiveDismissHidesWithoutTouchingZOrderOrActivation()
    {
        var calls = new List<string>();
        PopupWindowHiding.Hide(
            handle: 42,
            isForeground: false,
            setWindowPos: (h, after, _, _, _, _, flags) =>
            {
                calls.Add($"pos:{h}:{after}:{flags}");
                return true;
            },
            hideForm: () => calls.Add("hide"));

        Assert.Equal(["hide"], calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HidingPopupRemovesWindowFromAltTabWhileKeepingHandleAlive(bool isForeground)
    {
        using var popup = CreateHiddenWindow("Popup", topMost: true);
        popup.Show();
        Application.DoEvents();

        Assert.True(popup.Visible);
        Assert.True(IsWindowVisible(popup.Handle));

        PopupWindowHiding.Hide(popup.Handle, isForeground, popup.Hide);
        Application.DoEvents();

        Assert.False(popup.Visible);
        Assert.False(IsWindowVisible(popup.Handle));
        Assert.True(popup.IsHandleCreated);
        if (isForeground) Assert.False(IsTopMost(popup.Handle));

        popup.Show();
        Application.DoEvents();
        Assert.True(popup.Visible);
        Assert.True(IsWindowVisible(popup.Handle));
    }

    [Fact]
    public void PopupFormDisablesMaximizeBox()
    {
        const int GwlStyle = -16, WsMaximizeBox = 0x00010000;
        var info = new AppInfo("TestCompanion", "Test Companion", "Open test", "https://outlook.office.com/", Keys.C, typeof(PopupForm).Assembly);
        using var form = new PopupForm(info, new RegionalSettingsProvider(new FakeRegionalSettingsSource()));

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

    [DllImport("user32.dll")] static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hWnd);
}
