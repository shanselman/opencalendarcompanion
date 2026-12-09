# Open Calendar Companion, Open People Companion, and Open Files Companion

Tiny Windows apps that you pin to your taskbar. Click **Open Calendar Companion** to see your Microsoft 365 calendar and join meetings with one click, without opening Outlook. Click **Open People Companion** to find people, see their contact details, and explore your org chart. Click **Open Files Companion** to search Microsoft 365 files and open them in a desktop app or browser.

They are unofficial, open-source, read-only stand-ins for the Microsoft 365 "Calendar", "People", and "Files" companion apps, built to look and feel like them.

**This is an independent project. It is not a Microsoft product and is not affiliated with, endorsed by, or supported by Microsoft.**

## Screenshots

Calendar, the People org chart, a person's contact card, and Files. All screenshots use fictional demo data.

<img src="docs/screenshot.png" alt="Open Calendar Companion showing a day of demo meetings" width="300"> <img src="docs/people-org.png" alt="Open People Companion showing a navigable org chart" width="300"> <img src="docs/people-profile.png" alt="Open People Companion showing a contact card with Teams, email, and meeting actions" width="300">

<img src="docs/files-search.png" alt="Open Files Companion showing a file from each result group" width="300"> <img src="docs/files-settings.png" alt="Files settings for the default app and search scope" width="300">

## Why this exists

The Microsoft 365 Calendar companion was one of my favorite little apps. It sat on the taskbar, opened instantly, showed my day in color, and had a Join button right where I needed it, all without loading the whole of Outlook. Microsoft is [retiring the Microsoft 365 companion apps](https://learn.microsoft.com/microsoft-365-apps/companions/companion-app-retirement) (People, Files, and Calendar), and they stop working on **December 16, 2026**.

This project is an homage to that fantastic app: a small, faithful, open-source take on it, so the people who loved it have somewhere to go. It is made with love and appreciation for everyone who worked so hard on the Microsoft 365 companion apps. Thank you for building them.

## Install

Run this one line in **PowerShell** (no administrator rights needed):

```powershell
irm https://raw.githubusercontent.com/shanselman/opencalendarcompanion/main/install.ps1 | iex
```

This executes [the installer](install.ps1), downloads the latest stable release for x64 or ARM64 Windows, checks the ZIP against GitHub's published SHA-256 digest, and installs all included companions together in `%LOCALAPPDATA%\Programs\OpenCompanion`. The digest detects a corrupted download; it does not authenticate the publisher or protect against a compromised release because the ZIP and digest come from the same source. The installer creates Start menu shortcuts and launches Calendar. Open People and Files from Start, then right-click each running app's taskbar button and choose **Pin to taskbar**. Pinning is not automatic.

Only run the command if you trust the script and publisher. `irm | iex` executes downloaded text directly rather than running a script file, so script-file execution-policy checks do not apply. If your organization restricts scripts, use the manual ZIP installation below or an approved installation method instead. To review the script first, download `install.ps1`, inspect it, and run `.\install.ps1` subject to your execution policy. The [requirements](#requirements), including WebView2, still apply. To reinstall or upgrade with the script, first exit all running companions. Existing sign-in data and settings are kept.

If the release API request fails (for example, because of an unauthenticated API rate limit), the installer retries using [GitHub CLI](https://cli.github.com/) when `gh` is installed. Run `gh auth login --hostname github.com` first to use your authenticated API allowance. Authentication does not eliminate rate limits; if both requests fail, the installer stops with an error.

The initial `irm` command fetches from `raw.githubusercontent.com`, not the release API, and cannot use the installer's fallback until the script has downloaded. If that initial download fails and you have authenticated GitHub CLI, you can fetch and run the script this way instead (with the same trust and execution-policy caveats):

```powershell
$script = gh api --hostname github.com --method GET -H 'Accept: application/vnd.github.raw+json' 'repos/shanselman/opencalendarcompanion/contents/install.ps1?ref=main'
if ($LASTEXITCODE -ne 0) { throw 'GitHub CLI could not download install.ps1.' }
($script -join "`n") | iex
```

For a manual portable install:

1. Download the latest `OpenCompanion-vX.Y.Z-win-x64.zip` (or `win-arm64`) from [Releases](https://github.com/shanselman/opencalendarcompanion/releases/latest).
2. Unzip it to a permanent, writable folder, for example `%LOCALAPPDATA%\Programs\OpenCompanion`, and run the companion executables you want. Each is one portable, self-contained file: no installer, no admin rights, no .NET install. Keep the executables together in the same folder.
3. While each is running, right-click its taskbar button and choose **Pin to taskbar**.

Older releases may not include `OpenFilesCompanion.exe`; the installer creates shortcuts only for the companions present.

Each app checks GitHub for a new version a few seconds after it starts, and asks before updating. All companion exes ship in the same zip, so updating from any app updates all files in that folder; running companion apps close for the update, then the app that started it reopens. The updater checks that every required executable exists before installing. You can also choose **Check for updates...** from the tray menu. When upgrading manually from Calendar v0.1.x, exit the running apps and extract the new ZIP over your existing Calendar folder to keep its pinned shortcut working.

## Features

- **Pin it to the taskbar.** Clicking its taskbar button opens the calendar right above that button; click again (or click away) to tuck it away. The tray icon and **Ctrl+Alt+C** work too, reopening on the last monitor used.
- **Day view**: a color-coded timeline that uses your Outlook category colors. It shows a now line, overlapping meetings side by side, and tentative meetings hatched.
- **Agenda view**: an upcoming list grouped by day.
- **Show or hide all-day events** from the **...** menu. They're shown by default; hiding them also removes them from search and the week strip's busy-day dots.
- **Week strip** with dots on busy days, a month picker, and Today, plus keyboard navigation (arrow keys, `t` for today, `Esc`). The **...** menu can start weeks on Monday and show ISO week numbers; the default is Sunday without numbers, and switching back to Sunday turns the numbers off.
- **Join** buttons for Teams, Zoom, Webex, Google Meet, and other online-meeting links.
- **Search** across subject, location, organizer, and body preview.
- **Hover over an event** to see its full subject, time, location, and organizer.
- **Right-click an event** to join it, copy the meeting link, open it in Outlook or Teams, or email the organizer.
- **Dock as a sidebar** on the left or right edge, always visible or auto-hidden. Drag the inner edge to resize.
- Follows the Windows light or dark theme. Options to start with Windows (quietly, in the background) and to switch accounts.
- Closing its taskbar window, or **Exit** from the tray menu, quits the app.

Read-only by design. Creating or editing events opens Outlook on the web by default. The **...** menu can switch this to Outlook Classic, which opens the matching appointment directly (if it can't find it, the event opens on the web instead), or to Teams when the Teams app is installed.

**Keep open** in the **...** menu turns the popup into a normal window: it stays open when you click away, and you can drag it by its header to keep your calendar on a second monitor. Dragging the header of the undocked popup also turns Keep open on.

## People features

- **Top**: the people you work with most, ranked by Outlook, with photos.
- **In your current meeting**: while you're in a meeting, a card at the top of **Top** shows who's in it. Click it to see everyone.
- **Search** your organization's directory and your contacts.
- **Recent**: people from your meetings over the last three weeks.
- **Favorites**: star anyone; favorites are kept on this PC.
- **My org** and every person's card: who they report to, all the way up, their direct reports, and who they work with. Click anyone to keep exploring.
- Org charts fill in as they load. Three manager levels load first; **Show full org chain** loads the rest. Back and Alt+Left return to the previous person.
- **Chat**, **Call**, **Email**, and **Meet** buttons open Teams, your mail app, or Outlook on the web. There's no built-in chat; these are deep links.
- **Right-click a person** for the same actions, plus Copy email, Copy username, and Add to favorites. The username is the part of the directory sign-in name (user principal name) before the @, which can differ from the email address. The person's contact card also has a Username field with a copy button. If the directory has not supplied a username, the card shows **Not available** and the menu omits Copy username. **Ctrl+Alt+P** opens it from anywhere.
- **Keep open** in the **...** menu keeps People visible when you switch apps and is remembered between runs. When undocked, dragging its title bar also turns this on; turn it off in the menu to return to the taskbar popup.

The org chart comes from Microsoft Graph using an access token obtained through Outlook on the web. There is no separate app registration or consent prompt, but access still depends on your organization's policies and the permissions available in that session.

## Files features

- **Search** accessible, indexed OneDrive and SharePoint files by file name by default.
- **Search file contents** broadens the current term on demand. Settings can make names and contents the default.
- Files you created or edited come first, then files edited by your team and frequent collaborators, then other matches.
- Each group sorts by latest update, then creation date, newest first, across result pages.
- Filter **Word**, **Excel**, **PowerPoint**, **PDF**, and **Images** in one row. Choose **Other** on that row to add a file extension.
- Windows supplies the installed file-type icons.
- **Desktop**, **Web**, and **Copy link** work directly from each result.
- **Settings** saves the default opening preference. The tray menu also opens Settings and includes **Start with Windows**.
- **Reset search** in the title bar clears the term and all filters. Select **Diagnostics** in the footer for search statistics.
- **Ctrl+Alt+F** opens the Files app.

This is search, not a Recent or Shared-by activity feed. It does not use the retired file activity APIs.
Priority uses indexed creator/editor metadata and the same people suggestions as People Companion, not chat or meeting contents.
Missing indexed edit activity can leave a file in the other-results group.
Creator filtering and verified local sync-path copying are not included in this version.
Share is absent because no supported direct Microsoft 365 Share dialog was established. Use the file's web viewer for sharing.
See the [Files guide](src/OpenFilesCompanion/README.md) for behavior and local testing.

## How it works

There's no app registration and no admin consent. It uses the same sign-in you already have in your browser:

1. A hidden WebView2 window loads Outlook on the web (`outlook.office.com`). Windows single sign-on (your work account on this PC) usually signs you in silently. If it can't, the sign-in window appears once.
2. The app reads the access token that Outlook on the web sends with its own requests. The token is kept **in memory only**: it is never logged or written to disk, and it is refreshed as needed.
3. That token is used to call the Outlook REST `calendarview` endpoint. Results are shown in a second WebView2 control that renders a small HTML/CSS/JS UI (`src/OpenCalendarCompanion/wwwroot`, embedded in the exe).

People and Files use the captured Microsoft Graph token for their Graph requests. Each app embeds its own HTML/CSS/JS interface.

The WebView2 profile (cookies, sign-in state) is stored separately in `%LOCALAPPDATA%\OpenCalendarCompanion`, `%LOCALAPPDATA%\OpenPeopleCompanion`, or `%LOCALAPPDATA%\OpenFilesCompanion`. **Sign in...** in the tray menu brings the sign-in window back. **Switch account** clears the profile and signs in again.

### Caveats

- **Unofficial.** It depends on how Outlook on the web behaves today. If Microsoft changes that, the app may stop working until it's updated.
- Your organization's policies still apply. If you can't use Outlook on the web in Edge, this won't work either.
- Some sign-in or Conditional Access scenarios may not complete promptly. The app shows sign-in when silent sign-in stalls, and reports when a requested service's token cannot be obtained.
- People photos load asynchronously; some people may have no photo. Recent people can take longer to load than Top or Search.

## Requirements

- Windows 10 or 11
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (preinstalled on Windows 11)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build (release builds are self-contained, so running them needs no .NET)

## Build and run

```powershell
dotnet run --project src\OpenCalendarCompanion
dotnet run --project src\OpenPeopleCompanion
dotnet run --project src\OpenFilesCompanion
```

Shared code (tray, taskbar popup, sign-in, updates) lives in `src\Companion.Core`. Run the regression tests with `dotnet test OpenCalendarCompanion.slnx`.
Run the installer tests on Windows with `powershell.exe -NoProfile -File tests\install.test.ps1`. They use local ZIP fixtures without downloading or launching the apps.
Run the UI tests with `node --test tests\calendar-tooltip.test.cjs tests\calendar-week-numbers.test.cjs tests\calendar-ui.test.js tests\files-ui.test.js tests\people-keep-open.test.cjs tests\people-ui.test.cjs` using [Node.js 22 or later](https://nodejs.org/). No npm packages are needed; Node.js is only required for these tests, not to build or run the apps.

The popup opens when the app starts. Pass `--background` to start with only the tray icon (that's what **Start with Windows** uses). Starting the app again opens the popup of the running instance.

To build the same single-file exe as a release:

```powershell
dotnet publish src\OpenCalendarCompanion -c Release -r win-x64 --self-contained
```

### Releases and signing

[`build.yml`](.github/workflows/build.yml) runs when a `v*` tag is pushed (for example `git tag vX.Y.Z && git push origin vX.Y.Z`). It uses GitVersion for the version, publishes self-contained x64 and ARM64 exes for all three apps, signs them with Azure Trusted Signing, and attaches zips to a GitHub release. Each zip includes all three executables, the README, and the MIT license. Those zips are what the in-app updater downloads. [`ci.yml`](.github/workflows/ci.yml) builds every push and pull request.

Signing runs only when `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID` are all set; otherwise the release is built unsigned. The optional repository variables `SIGNING_ENDPOINT`, `SIGNING_ACCOUNT`, and `SIGNING_PROFILE` override the Trusted Signing endpoint, account, and certificate profile.

### Developing the UI

The UI is plain HTML, CSS, and JavaScript with no build step. Open it in any browser with built-in demo data:

```
src/OpenCalendarCompanion/wwwroot/index.html?demo&hour=8
src/OpenPeopleCompanion/wwwroot/index.html?demo
src/OpenFilesCompanion/wwwroot/index.html?demo
```

Environment variables for debugging:

| Variable | Effect |
|---|---|
| `OCC_DEVTOOLS=1` | Enables WebView2 DevTools (F12) in the popup |
| `OCC_PIN=1` | Keeps the popup open when it loses focus, and skips the automatic update check |

## License

[MIT](LICENSE). This software is provided **as is, without warranty of any kind, express or implied**. See the license for details.
