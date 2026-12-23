# Open Files Companion

A standalone, portable Windows app for Microsoft 365 file search.
It uses the same WinForms, WebView2, sign-in, tray, docking, and updater as Calendar and People.

```powershell
dotnet run --project src\OpenFilesCompanion
dotnet publish src\OpenFilesCompanion -c Release -r win-x64 --self-contained -o artifacts\files
```

Run `artifacts\files\OpenFilesCompanion.exe`, then pin it to the taskbar.
Use **Win+Alt+Shift+F** to open it, avoiding the Windows Feedback Hub shortcut. Choose **Keyboard shortcut...** under **System tray and app options…** to change or disable it; the default includes Win so AltGr typing is not intercepted. Explicitly saved shortcuts are preserved.
The undocked window minimizes when you click away unless you select **Keep open**.
Choose **...** > **System tray and app options…** for **Settings**, **Start with Windows**, and **Show system tray icon**. The icon is off by default and can be enabled for Files independently of Calendar and People.

## Search and opening

- Search file names by default through Microsoft Graph `search/query`.
- Every typed word must match a file-name word. Word prefixes work for partial searches.
- **Search file contents** reruns the current term across names and indexed contents. It never happens automatically.
- **Settings > Files & search > Search by default** saves either **File names only** or **File names and contents**.
- A new search term uses the saved default. Scope changes retain file-type filters and restart pagination.
- By default, files you created or edited come first, then files edited by your team and frequent collaborators, then other matches.
- Choose **Settings > Files & search > Sort results > Newest first** to combine loaded results from selected groups by last modified date, falling back to creation date. The setting is saved. **Show more** still loads one group at a time.
- Result-group filters start with all three groups selected.
- Each group loads five files at a time. Use its own **Show more** button to continue.
- Scrolling does not load more files automatically.
- Graph searches each group separately. Later pages cannot place personal files below unrelated files.
- Within each group, Graph orders by `LastModifiedTime` descending, then `Created` descending.
- Filter Word, Excel, PowerPoint, PDF, and images in one row.
- Choose **Other** on the file type row to add extensions such as `.csv`. Select an added extension to remove it.
- Windows supplies the installed file-type icons without reading local documents.
- **Settings > Files & search** saves whether file names open in the desktop app or web browser.
- **Settings > Account** contains **Sign in** and **Switch account**.
- Each file also has **Desktop**, **Web**, and **Copy link** actions.
- Web opening adds `web=1` to the canonical URL and removes conflicting download flags.
- Office desktop opening uses the registered Word, Excel, or PowerPoint protocol.
- Unsupported or failed desktop dispatch falls back to the web viewer with a notice.
- Copy link preserves the canonical online location. It does not create a sharing link or change permissions.
- Select **Diagnostics** in the footer to see search statistics. Select it again or press Escape to close it.
- **Reset search** in the title bar clears the term and file types, selects all result groups, and restores your saved search scope.

## Downloads notice

While the Windows app is running, **New file in Downloads** appears when a file arrives in the Windows Downloads folder. Dismiss it with **×**. Common temporary download extensions are ignored. Files copied there can also trigger the notice, and apps writing directly to the final name can trigger it before the transfer finishes.

The notice does not send local file names to the web view or Microsoft 365. Local downloads are not added to search results.

## Boundaries

Search covers accessible, indexed OneDrive and SharePoint files, not a complete activity feed.
Modified dates are not opening dates. Indexing can lag behind file changes.
Personal priority uses your exact SharePoint creator/editor identity and the indexed `ModifierAADIDs` edit history.
Team and collaborator priority uses indexed `ModifierAADIDs`, which Microsoft does not populate for every file.
Missing edit history can leave a file in the other-results group.
Team means your manager, people with the same manager, and your direct reports.
Frequent collaborators use the top 25 organization users from People Companion's existing Outlook suggestions source.
Microsoft's suggestions include communication and collaboration signals, including meetings and Teams chats.
Files Companion does not read chat messages or meeting contents.
The combined team/collaborator group uses up to 50 directory IDs, with a visible notice if that limit is reached.
Ranking context stays in memory for ten minutes. Pagination retains its original context, and account switching clears it.
Unavailable team or collaborator lookups show a notice while the remaining groups continue working.
Microsoft documents the [indexed modifier fields](https://learn.microsoft.com/sharepoint/crawled-and-managed-properties-overview)
and the [people suggestion sources](https://learn.microsoft.com/graph/search-concept-person#source-of-results).
This version has no Recent feed, exact creator filter, Shared-by filter, or verified local sync-path mapping.
It does not use the retired Recent, SharedWithMe, or Insights APIs.

Share is deliberately absent. No supported per-file Microsoft 365 Share dialog was established for this sign-in approach.
Open the file on the web to use Microsoft's sharing controls there.

The browser viewer and desktop clients still apply tenant policies, file permissions, and installed handlers.
The app can confirm dispatch, not that an external client finished opening the file.

## Local checks

```powershell
dotnet test OpenCalendarCompanion.slnx
node --test tests\files-ui.test.js
```

Open `wwwroot\index.html?demo` in a browser for fictional data, or pass `--demo` to the native executable.
Demo actions never open files or change the clipboard.
Leave `OCC_PIN` unset for normal click-away behavior. Use `OCC_PIN=1` only for checks that need the popup to stay open.
