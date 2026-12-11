using System.Runtime.InteropServices;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class PopupWindowHidingTests
{
    const int GwlStyle = -16, GwlExStyle = -20;
    const uint WsPopup = 0x80000000, WsMinimizeBox = 0x00020000, WsMaximizeBox = 0x00010000, WsSysMenu = 0x00080000;
    const uint WsExTopMost = 0x00000008, WsExToolWindow = 0x00000080;
    const int SwShowNoActivate = 4;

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
        var previous = CreateOffscreenWindow("Previous", topMost: false);
        var secondPrevious = CreateOffscreenWindow("SecondPrevious", topMost: false);
        var popup = CreateOffscreenWindow("Popup", topMost: true);
        try
        {
            ShowWindow(secondPrevious, SwShowNoActivate);
            ShowWindow(previous, SwShowNoActivate);
            ShowWindow(popup, SwShowNoActivate);
            PumpMessages();

            Assert.True(IsTopMost(popup));
            Assert.True(ZOrderIndex(popup) < ZOrderIndex(previous));

            PopupWindowHiding.Minimize(popup, isForeground);
            PumpMessages();

            Assert.True(IsIconic(popup));
            Assert.False(IsTopMost(popup));
            var previousRank = ZOrderIndex(previous);
            var secondPreviousRank = ZOrderIndex(secondPrevious);
            var popupRank = ZOrderIndex(popup);
            Assert.True(previousRank >= 0);
            Assert.True(secondPreviousRank >= 0);
            Assert.True(popupRank > previousRank);
            Assert.True(popupRank > secondPreviousRank);
        }
        finally
        {
            DestroyWindow(popup);
            DestroyWindow(previous);
            DestroyWindow(secondPrevious);
        }
    }

    [Fact]
    public void PopupWindowStyleDisablesMaximizeBoxAndKeepsMinimizeAndSysMenu()
    {
        var hwnd = CreateWindowExW(WsExToolWindow, "STATIC", "PopupStyleTest", WsPopup | WsMaximizeBox,
            -20000, -20000, 100, 100, 0, 0, 0, 0);
        try
        {
            PopupWindow.ApplyBorderlessPopupStyle(hwnd);
            var style = (uint)GetWindowLong(hwnd, GwlStyle);
            Assert.Equal(0u, style & WsMaximizeBox);
            Assert.NotEqual(0u, style & WsMinimizeBox);
            Assert.NotEqual(0u, style & WsSysMenu);
        }
        finally { DestroyWindow(hwnd); }
    }

    [Theory]
    [InlineData(false, "system", true, true, true)]
    [InlineData(false, "light", true, true, true)]
    [InlineData(false, "dark", true, true, true)]
    [InlineData(false, "pride", true, true, true)]
    [InlineData(false, "christmas", true, true, false)]
    [InlineData(true, "system", true, true, false)]
    [InlineData(false, "system", false, true, false)]
    [InlineData(false, "system", true, false, false)]
    public void MicaBackdropFallsBackForDockedChristmasUnsupportedOrDisabledTransparency(
        bool docked, string theme, bool micaSupported, bool transparencyEnabled, bool expected)
    {
        Assert.Equal(expected, PopupWindow.ShouldUseMica(docked, theme, micaSupported, transparencyEnabled));
    }

    [Fact]
    public void FileIconsProducesValidPngDataUriWithoutGdiPlus()
    {
        var uri = OpenFilesCompanion.FileIcons.Get("txt");
        Assert.StartsWith("data:image/png;base64,", uri);
        var bytes = Convert.FromBase64String(uri["data:image/png;base64,".Length..]);
        Assert.True(bytes.Length > 32);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], bytes[..8]);
    }

    static nint CreateOffscreenWindow(string title, bool topMost) =>
        CreateWindowExW(WsExToolWindow | (topMost ? WsExTopMost : 0), "STATIC", title, WsPopup | WsMinimizeBox | WsSysMenu,
            -20000, -20000, 100, 100, 0, 0, 0, 0);

    static bool IsTopMost(nint handle) => ((uint)GetWindowLong(handle, GwlExStyle) & WsExTopMost) != 0;

    static void PumpMessages()
    {
        while (PeekMessageW(out var msg, 0, 0, 0, 1))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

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

    [StructLayout(LayoutKind.Sequential)] struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int ptX, ptY; }
    delegate bool EnumWindowsProc(nint hWnd, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out MSG msg, nint hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern nint DispatchMessageW(ref MSG msg);
}
