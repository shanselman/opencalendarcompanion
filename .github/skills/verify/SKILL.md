---
name: verify
description: Verify OpenCalendarCompanion changes on Windows, including native popup docking, resize, hide, restore, Alt+Tab and mixed-DPI placement.
---

## Automated checks

From a Windows Git checkout with .NET 10 SDK, PowerShell 7.4+ and Node 22+, run `pwsh -File .\scripts\verify.ps1`. Stop on failure. This builds Release, runs xUnit (including offscreen HWND visibility and simulated monitor/resize geometry), compiles the desktop fixture without launching it, then runs the Node UI suites. It does **not** exercise Explorer's appbar or task switcher.

For a placement fix, run the failing scenario on the original revision and repeat on the candidate. Record the starting bounds, each drag sample and the settled bounds, not just a final screenshot.

## Native desktop proof

Build on the host, but **run only in a fresh offline Windows VM** with Explorer and WebView2, no accounts, and no other appbars. Use a guest with two displays for the last step. Do not repurpose a running sandbox or change host display settings.

```powershell
dotnet publish tests\CalendarDesktop.cs -c Release -r win-x64 --self-contained -o bin\CalendarDesktop
```

Copy the entire output folder into the guest. This test-only host uses the real `PopupForm` and embedded Calendar UI with a new profile, synthetic responses and no sign-in, calendar cache or updater startup. Do not substitute the regular executable or the browser demo.

From the copied folder in the **guest**:

```powershell
# Windows Sandbox can have the WebView2 files but no runtime registration.
$runtime = Get-ChildItem "${env:ProgramFiles(x86)}\Microsoft\EdgeWebView\Application\*\msedgewebview2.exe" -ErrorAction SilentlyContinue |
    Sort-Object { [version]$_.Directory.Name } -Descending | Select-Object -First 1
if ($runtime) { $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = $runtime.DirectoryName }
.\CalendarDesktop.exe --disposable-desktop
```

Confirm **Synthetic meeting** appears (scroll to the current hour). If the popup loses focus at launch, restore with **Win+Alt+C**. If WebView2 is unavailable, report the desktop steps as unverified.

1. Open Explorer and a second window, then restore Calendar. Choose **More options > Docking > Dock right** with **Auto-hide at edge** off. Maximize Explorer. It must stop at Calendar, which must be flush against the right edge.
2. Drag the thin left grip 100 px left, pause while holding, drag 50 px back and release. Repeat twice, including a fast reversal. Width must change; the right edge must stay at the monitor's right boundary throughout and after release. A jump to mid-screen, even if it snaps back, fails. Explorer must fit the new work area after release. Repeat mirrored on **Dock left**, then drag the bottom grip on **Dock top** with **Compact top bar** off; the outer edge must stay fixed.
3. Select **Floating popup**, turn **Keep open** off and dismiss any menus. Press **Esc**. Hold **Alt+Tab**: neither a blank tile nor Calendar should remain. Press **Win+Alt+C** once; one usable popup should return. Alt+Tab to Explorer: Calendar should hide again. Restore, enable **Keep open**, Alt+Tab away and back: Calendar should remain selectable and usable.
4. On two extended displays with different scaling (e.g. 100% and 150%), drag the floating header from A to B. Verify scale changes, the grab point tracks the cursor and the window fits B. Disable **Keep open**, hide, move the pointer to A and restore via **Win+Alt+C**: it should return to B. Repeat B to A. Test docking and resizing on each display's outer edge. Record display origins, scaling and which direction was exercised.

## Evidence

Save synthetic-only screenshots or a recording and bounds outside the checkout. Destroy only your own guest. Record `git rev-parse HEAD`, working tree changes, commands and evidence paths. Mark each of **Build**, **Behavior** (per interaction), **Hardware** and **Release** as **pass**, **fail**, **unverified** or **not applicable** for that revision. Give the reason and step number for each gap. Distinguish simulated coordinates, VM displays and physical displays. A local publish is not release verification; don't sign or ship as part of this check.
