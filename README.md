# Open Calendar Companion, Open People Companion, and Open Files Companion

Tiny Windows apps that you pin to your taskbar. Click **Open Calendar Companion** to see your Microsoft 365 calendar and join meetings with one click, without opening Outlook. Click **Open People Companion** to find people, see their contact details, and explore your org chart. Click **Open Files Companion** to search Microsoft 365 files and open them in a desktop app or browser.

They are unofficial, open-source, read-only stand-ins for the Microsoft 365 "Calendar", "People", and "Files" companion apps, built to look and feel like them.

**This is an independent project. It is not a Microsoft product and is not affiliated with, endorsed by, or supported by Microsoft.**

## Screenshots

Calendar, the People org chart, a person's contact card, and Files. All screenshots use fictional demo data.

<img src="docs/screenshot.png" alt="Open Calendar Companion showing a day of demo meetings" width="300"> <img src="docs/people-org.png" alt="Open People Companion showing a navigable org chart" width="300"> <img src="docs/people-profile.png" alt="Open People Companion showing a contact card with Teams, email, and meeting actions" width="300">

<img src="docs/files-search.png" alt="Open Files Companion showing a file from each result group" width="300"> <img src="docs/files-settings.png" alt="Files settings for the default app and search scope" width="300">

## Why this exists

The Microsoft 365 Calendar companion was one of my favorite little apps. It sat on the taskbar, opened instantly, showed my day in color, and had a Join button right where I needed it, all without loading the whole of Outlook. Microsoft [retired the Microsoft 365 companion apps](https://learn.microsoft.com/microsoft-365-apps/companions/companion-app-retirement) (People, Files, and Calendar) on **December 16, 2026**; they no longer work.

This project is an homage to that fantastic app: a small, faithful, open-source take on it, so the people who loved it have somewhere to go. It is made with love and appreciation for everyone who worked so hard on the Microsoft 365 companion apps. Thank you for building them.

## Install

1. Download the latest OpenCompanion zip for your PC (**win-x64** or **win-arm64**) from [Releases](https://github.com/shanselman/opencalendarcompanion/releases/latest).
2. Unzip it to a permanent, writable folder, for example `%LOCALAPPDATA%\Programs\OpenCompanion`, and run the companion executables you want. Each is one portable, self-contained file: no installer, no admin rights, no .NET install. Keep the executables together in the same folder.
3. While each is running, right-click its taskbar button and choose **Pin to taskbar**.

System tray icons are **off by default**. In Calendar, People or Files, choose **...** > **System tray and app options…** > **Show system tray icon**. The change takes effect immediately and is remembered separately for each app. The same menu gives you **Start with Windows**, **Keyboard shortcut...**, sign-in, themes, docking and **Exit** even when the icon is hidden.

In People and Files, use **...** > **Docking** to switch between a floating popup and a left or right sidebar. **...** > **Settings** opens the same controls under **Window & docking**, plus **App & appearance** for Match Windows, Light or Dark. Sections start collapsed. Press **Esc** to go back.

Each app checks GitHub for a new version a few seconds after it starts, and asks before updating. All companion exes ship in the same zip, so updating from any app updates all files in that folder; running companion apps close for the update, then the app that started it reopens. The updater checks that every required executable exists before installing, and installs the update only if its executables are signed by this app's publisher - an unsigned release, or one signed by anyone else, is refused and nothing on your PC is changed. You can also choose **Check for updates...** from the tray menu or the **...** menu. If the apps are installed in a folder they can't write to (for example Program Files on a managed PC), they don't offer updates; update them by replacing the files. When upgrading manually from Calendar v0.1.x, exit the running apps and extract the new ZIP over your existing Calendar folder to keep its pinned shortcut working.

IT admins can turn off update checks by setting the `DisableUpdateCheck` DWORD to `1` under `HKLM\Software\Policies\OpenCompanion`. **Check for updates...** then says updates are managed by the administrator. Only the machine-wide key is read: a switch the signed-in person can write with one `reg.exe` command would pin a PC to an old build, and send whoever hit it to an administrator who had never set anything.

## Known issues

- **External sign-in pages.** If your organization redirects Microsoft 365 sign-in to an unsupported provider, the companion stops instead of repeatedly opening Outlook. Use Outlook on the web, or choose **Switch account** under **System tray and app options…**. Choose **Sign in...** there to retry after your sign-in setup changes.
- **Large calendars.** Calendar warns when more pages remain after loading 2,000 events per calendar or 1,000 calendars. Loaded results stay visible. Search covers a longer date range and can reach the limit even when the day view does not. Open Outlook for the complete results.
- **Duplicate taskbar button after updating to v0.7.0+.** Pins from v0.6.0 or earlier lack the stable `AppUserModelID` added in v0.7.0, so clicking one opens a second taskbar button and the popup may not open next to it. **Fix once:** start the app, right-click the old pin and choose **Unpin from taskbar**, then right-click the running app's button and choose **Pin to taskbar**. Repeat for each pinned app (Calendar, People, Files); new pins survive folder-renaming updates.

## Features

- **Pin it to the taskbar.** Clicking its taskbar button opens the calendar next to that button; click again (or click away) to tuck it away. Clicking the tray icon opens it next to the tray instead. The popup leaves room for the taskbar, including an auto-hiding taskbar. **Win+Alt+C** reopens it on the last monitor used. Each app sets a stable `AppUserModelID` so taskbar pins keep grouping after folder-renaming updates (see [Known issues](#known-issues) if upgrading from v0.6.0 or earlier).
- **Day view**: a color-coded timeline that uses your Outlook category colors. It shows a now line, overlapping meetings side by side, and tentative meetings hatched.
- **Agenda view**: an upcoming list grouped by day, showing each event's response and availability when available.
- **Show or hide all-day events** in **...** > **Settings** > **Display & week**. They're shown by default; hiding them also removes them from search and the week strip's busy-day dots.
- **Show or hide focus and break time** in **...** > **Settings** > **Display & week**. This hides the focus, break, catch-up and learning blocks that Viva Insights books on your own calendar, in any language; meetings organized by others stay visible.
- **Show other calendars** in **...** > **Settings** > **Calendars**, such as a personal Gmail calendar shared with or subscribed to in your Microsoft 365 mailbox, family calendars, or colleagues' calendars. Each extra calendar uses its Outlook color, and the event's tooltip names its calendar. Only your main calendar is shown until you pick others; your choice is remembered.
- **Week strip** with dots on busy days, a month picker, and Today, plus keyboard navigation (arrow keys, `t` for today, `Esc`). **Settings** > **Display & week** can start weeks on Monday and show ISO week numbers; the default is Sunday without numbers, and switching back to Sunday turns the numbers off. Turn off **Show weekends** to see only Monday to Friday; the arrow keys then skip the weekend.
- **Join** buttons for Teams, Zoom, Webex, Google Meet, other online-meeting links, and any meeting whose location is a URL.
- **[Clock and meeting countdown](docs/calendar-clock.png)** is off by default. Turn it on in **...** > **Settings** > **Clock**, where you can also change the timing, appearance and flashing. The countdown starts ten minutes before meetings you accept or organize. When you browse a range that excludes today, Calendar loads today separately for the countdown. Click the countdown to join or open the meeting. Select **×** to turn the clock off.
- **Freshness before Join.** Calendar refreshes after wake and every five minutes. If today's Day view is already loaded, automatic refreshes fetch just today to update **Up next**. The rest of the week stays visible from cache and refreshes when you browse it. Agenda loads the visible week and all 14 days from the selected date. Join and Copy meeting link stay disabled for unverified events; a failed refresh shows a warning and **Try again**.
- **On startup**, Day and Agenda show placeholders while Outlook confirms the mailbox. If a saved view covers today and matches your calendars and time zone, it appears with its last update time while fresh events load. Dates outside the saved range are marked as missing, not empty. Saved appointments are read-only until refreshed.
- **Search** across subject, location, organizer, and body preview. If an individual calendar's events can't be loaded, available matches remain visible with an incomplete-results warning.
- **Hover over an event** to see its full subject, time, location, and organizer.
- **Private, personal, and confidential events** show a lock icon, and the tooltip names the Outlook sensitivity.
- **Right-click an event** to join it, copy the meeting link, open it in Outlook or Teams, or email the organizer.
- **Dock as a sidebar** on the left or right edge, always visible or auto-hidden, from **...** > **Docking**, **Settings** > **Window & docking**, or the tray menu. Drag the inner edge to resize.
- **Dock to the top** of the screen as a horizontal bar: the controls sit on the left and the day runs left to right, with overlapping meetings stacked. Scroll with the mouse wheel; drag the bottom edge to resize. Turn on **Compact top bar** (in **...** > **Docking**, **Settings** > **Window & docking**, or the tray's dock menu) to shrink it to a single 48 px row; the menu, date picker, Settings, and right-click actions briefly expand it and it folds back when the mouse leaves.
- Follows the Windows light or dark theme, or pick **Light**, **Dark**, **Christmas** (with gently falling snow) or **Pride** from the tray's Theme menu or **Settings** > **App & appearance** (also reachable via **Settings...** in the tray menu). Options to start with Windows (quietly, in the background) and to switch accounts.
- Closing its taskbar window, or **Exit** under **System tray and app options…**, quits the app.

Read-only by design. Choose **Settings** > **App & appearance** > **Open events in** to set the app for opening events and the full calendar. The **...** menu shows one shortcut named for that choice, such as **Open Outlook Web** (the default) or **Open Outlook**.

**Outlook** and **Microsoft Teams** appear when installed. With **Outlook**, **New event** still opens the web editor. If Outlook is unavailable or can't start, Calendar opens the same appointment on the web. **Outlook Classic** opens the matching appointment directly and falls back to the web link if it can't find a match.

**Keep open** in the **...** menu turns the popup into a normal window: it stays open when you click away, and you can drag it by its header to a second monitor. As you drag across displays, the popup snaps to the destination display's scale and fits its work area. Dragging the header of the undocked popup also turns Keep open on.

## People features

- **Top**: the people you work with most, ranked by Outlook, with photos.
- **In your current meeting**: while you're in a meeting, a card at the top of **Top** shows who's in it. Click it to see everyone.
- **Search** your organization's directory and your contacts. Typing the start of a department name (two or more letters) also lists people in that department.
- **Recent**: people from your meetings over the last three weeks.
- **Favorites**: star anyone; favorites are kept on this PC.
- **My org** and every person's card: who they report to, all the way up, their direct reports, and who they work with. Managers show how many direct reports they have. Click anyone to keep exploring.
- Org charts fill in as they load. Three manager levels load first; **Show full org chain** loads the rest. Back and Alt+Left return to the previous person.
- **Chat**, **Call**, **Email**, and **Meet** buttons open Teams, your mail app, or Outlook on the web. There's no built-in chat; these are deep links.
- **Right-click a person** for the same actions, plus Copy email, Copy username, and Add to favorites. The username is the part of the directory sign-in name (user principal name) before the @, which can differ from the email address. The person's contact card also has a Username field with a copy button. If the directory has not supplied a username, the card shows **Not available** and the menu omits Copy username. **Win+Alt+P** opens it from anywhere.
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
- **Settings** > **Files & search** saves the default app and search scope. **Account** has **Sign in** and **Sign out and use another account**. The tray menu also opens Settings and includes **Start with Windows**.
- **Reset search** in the title bar clears the term and all filters. Select **Diagnostics** in the footer for search statistics.
- **Win+Alt+Shift+F** opens the Files app, avoiding the Windows Feedback Hub shortcut.

Choose **...** > **System tray and app options…** > **Keyboard shortcut...** to change or disable each app's global shortcut. The defaults include Win to avoid interfering with AltGr typing (for example Polish AltGr+C and AltGr+Shift+C). Upgrading from a version with fixed Ctrl+Alt shortcuts uses the new defaults; explicitly saved choices are preserved. If a shortcut is already taken, the app reports the conflict instead of silently replacing a working shortcut.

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

The WebView2 profile (cookies, sign-in state) is stored separately in `%LOCALAPPDATA%\OpenCalendarCompanion`, `%LOCALAPPDATA%\OpenPeopleCompanion`, or `%LOCALAPPDATA%\OpenFilesCompanion`. **Sign in...** under **System tray and app options…** brings the sign-in window back.

**Switch account**, in the same menu, lists the accounts that app remembers. **Add account...** signs in to another one, and choosing an account restarts the app on it without signing in again. Only one account is open at a time, and nothing is combined or searched across accounts:

- Each app keeps its own list. The first account stays in the folder above. Each added account gets its own numbered folder under `accounts`, with its own sign-in, calendar snapshot and settings saved by the page, such as People favorites and selected calendars. Theme, docking and the keyboard shortcut are shared.
- The menu shows the account name found in the sign-in token, saved encrypted with Windows DPAPI, or **Account 2** if there isn't one.
- Added accounts don't use Windows single sign-on, because it would sign them in as this PC's work account. An organization that requires a managed device may refuse them.
- **Remove account** deletes an account's saved data from this PC. Switch to another account first to remove the open one. The optional diagnostic log is shared by all accounts and isn't deleted. **Sign out and use another account...** clears only the open account and signs in again in its place.
- Opening an event, person or file still uses whichever account your browser or Office app is signed in to.

Calendar keeps one snapshot of the last complete view covering today in `%LOCALAPPDATA%\OpenCalendarCompanion\calendar-v1.dat`, encrypted with Windows DPAPI for the current Windows user. It contains subjects, times, categories, calendar IDs and display flags. It omits location, organizer, meeting link and body preview fields. Searches and today-only refreshes don't replace this snapshot. Each added account has its own snapshot in its own folder. **Sign out and use another account...** or a denied request for the primary calendar clears it.

### Caveats

- **Unofficial.** It depends on how Outlook on the web behaves today. If Microsoft changes that, the app may stop working until it's updated.
- Your organization's policies still apply. If you can't use Outlook on the web in Edge, this won't work either.
- Some sign-in or Conditional Access scenarios may not complete promptly. The app shows sign-in when silent sign-in stalls, and reports when a requested service's token cannot be obtained.
- People photos load asynchronously; some people may have no photo. Recent people can take longer to load than Top or Search.

### What this means for your organization

Worth reading before installing this on a managed device, and worth mentioning to whoever looks after
your Microsoft 365 tenant. None of this is a secret or a trick; it's the design, written down.

- **It signs in as Outlook on the web, not as a registered app.** There is no enterprise application in
  Entra ID for this, no consent grant, and nothing for an admin to approve, block, or revoke. That is what
  makes it work without a tenant registration, and it is also why app-based Conditional Access policies,
  consent grants and sign-in reviews have nothing to distinguish it from the real Outlook on the web.
  An admin revoking the user's sessions does end this one, once the captured access token expires, which
  is about an hour; there is no app consent for them to withdraw instead.
- **The token it uses is the one Outlook itself uses**, not a narrow calendar-only permission. That's why the
  People app can read your org chart and the Files app can rank files by who edited them, without a second
  sign-in. Each can see no more than the signed-in user can in Outlook on the web.
- **The session lives in its own WebView2 profile** under `%LOCALAPPDATA%`, not in your Edge profile. Nothing
  that watches the browser sees this one: no browser DLP, no extension, and none of the Intune MAM protection
  that applies to Edge or Outlook. The folder holds the sign-in state of every
  account you added until you remove or sign out of that account, or delete the folder.
- **Tokens stay in memory** and the sign-in state stays in that per-user folder. There is no telemetry: the
  app contacts Microsoft for your data, and GitHub once at startup and once when you ask, to check for a new
  release.
- **What the app will not do with a token.** It only accepts one whose audience names the service it is
  going to, from a page it loaded itself at an address it chose, for the tenant that first signed in; it
  refuses an off-origin `nextLink`, a cleartext meeting link, and a window it was not asked to open. The
  popup's bridge - the one thing that can shell-open a URL, write the clipboard or start an update - only
  listens to the interface the app embeds.
- **The interface loads nothing from the network.** All three windows carry the same content policy: only
  the files that ship with the app, no script or style from anywhere else, no inline script, no inline
  style attribute, no form action. Text from other people - subjects, names, file names - is data for the
  page's own DOM, never a document the page treats as its own.

If your organization forbids unmanaged access to mail, or requires that every client be registered and
auditable, this app does not fit that policy, and it is not trying to evade it: install it knowing that, or
don't install it.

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

Shared code (tray, taskbar popup, sign-in, updates) lives in `src\Companion.Core`. Run `pwsh -File .\scripts\verify.ps1` on Windows for the same Release build, .NET regression tests and companion UI tests as CI. This needs PowerShell 7.4+ and [Node.js 22 or later](https://nodejs.org/). No npm packages are needed; Node.js is only required for the UI tests, not to build or run the apps.

For docking, resizing, hiding and display changes, follow the [desktop verification steps](.github/skills/verify/SKILL.md) in a disposable Windows session with synthetic events. The browser demo alone doesn't exercise Windows placement or Alt+Tab.

The popup opens when the app starts. Pass `--background` to start quietly (that's what **Start with Windows** uses). The tray icon appears only if you enabled it. Use the pinned taskbar button, keyboard shortcut or launch the app again to open the running instance.

To build the same single-file exe as a release:

```powershell
dotnet publish src\OpenCalendarCompanion -c Release -r win-x64 --self-contained
```

### Releases and signing

[`build.yml`](.github/workflows/build.yml) runs when a `v*` tag is pushed (for example `git tag vX.Y.Z && git push origin vX.Y.Z`). It uses GitVersion for the version, publishes self-contained x64 and ARM64 exes for all three apps, signs them with Azure Trusted Signing, and attaches zips to a GitHub release. Each zip includes all three executables, the README, and the MIT license. Those zips are what the in-app updater downloads. [`ci.yml`](.github/workflows/ci.yml) builds every push and pull request.

Signing runs only when `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID` are all set; otherwise the release is built unsigned. The optional repository variables `SIGNING_ENDPOINT`, `SIGNING_ACCOUNT`, and `SIGNING_PROFILE` override the Trusted Signing endpoint, account, and certificate profile.

The workflow then asks Windows whether each executable actually verifies, rather than trusting that the signing step ran, because an unsigned release is not one that is missing a nicety: the apps refuse to update to it. The fact is written on the release page and not only into a log, since the person it will confuse is the one downloading the zip.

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
| `OCC_DEVTOOLS=1` | Enables WebView2 DevTools (F12) in the popup and writes a [diagnostic log](#when-it-misbehaves) |
| `OCC_PIN=1` | Keeps the popup open when it loses focus |
| `OCC_ALLOW_UNSIGNED_UPDATES=1` | Lets an update install an executable that is not signed, **only** for a check you started from the tray menu or the **...** menu |

No environment variable affects whether update checks happen at all. The silent background check is skipped
only while a debugger is attached; **Check for updates...** always works. `OCC_ALLOW_UNSIGNED_UPDATES` exists
for whoever is building a release and has no signing credentials to test with, which is why it needs a person
at the screen: a background check never reads it. A release that needs it set in order to install is a release
that should not have been published.

### When it misbehaves

Some problems only happen once, on a real account, and a description of one is worth much less than a
record of it. Each app can write that record to a file:

```
%LOCALAPPDATA%\OpenCalendarCompanion\diagnostics\trace.log
```

To turn it on, set `OCC_DEVTOOLS=1`, or - in a released build, with no shell involved - create an empty
file named `diagnostics.on` in `%LOCALAPPDATA%\OpenCalendarCompanion`, `OpenPeopleCompanion` or
`OpenFilesCompanion`. It takes effect in the session that is already running, so you do not have to restart
and hope the problem repeats. The file then records the Microsoft origins your account used, which ones the
app refused, and your tenant identifier. It never records a token, a meeting, or a name, and the app stops
growing it at 2 MB. Attaching it to a [report](SECURITY.md) tells more than any description could.

When the question is not what went wrong but whether something happened at all - *does Outlook on the web
ever call this service?* - create `diagnostics.probe` in that same folder instead. Then every request the
app is told about gets a line, including ones that carry no credentials: a request without a header leaves
no trace in the ordinary log, so a request that never happened and a request the app could not read a
token from look identical there. The probe records the host and the first path segment and nothing else -
never an address inside a URL or a query string, which is where other people's names would be. It is
chatty, so delete the file once you have your answer.

## Security

Found a way to get a token, a session, someone else's calendar, or code onto a machine running this?
[SECURITY.md](SECURITY.md) says how to tell me privately and what I treat as most serious. For how the
sign-in works and what that means for a tenant, see
[What this means for your organization](#what-this-means-for-your-organization).

## License

[MIT](LICENSE). This software is provided **as is, without warranty of any kind, express or implied**. See the license for details.
