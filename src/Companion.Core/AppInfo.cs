using System.Reflection;
using Windows.System;

namespace Companion;

// Everything that differs between the companion apps. The rest of the host is shared.
public sealed record AppInfo(
    string Id,            // e.g. "OpenCalendarCompanion": exe name, data folder, mutex, Run key
    string Name,          // e.g. "Open Calendar Companion"
    string OpenLabel,     // tray menu text, e.g. "Open calendar"
    string OwaUrl,        // the Outlook on the web page whose sign-in tokens we borrow
    VirtualKey Hotkey,    // default key, used with Win+Alt
    Assembly Resources,   // assembly with the embedded wwwroot/* UI
    bool SeasonalThemes = false) // offers the Christmas and Pride themes, which need styles in its wwwroot
{
    // Every companion exe that ships in the same release ZIP (see Updater).
    public static readonly string[] AllIds = ["OpenCalendarCompanion", "OpenPeopleCompanion", "OpenFilesCompanion"];

    // Exes an update ZIP must contain. Keep this to the original apps so a future ZIP without a
    // newer app (e.g. Files) can't strand installs that already have it.
    public static readonly string[] RequiredIds = ["OpenCalendarCompanion", "OpenPeopleCompanion"];

    // The UI has a horizontal layout, so the sidebar can also dock to the top of the screen.
    public bool CanDockTop { get; init; }

    public string AppUserModelId => "OpenCompanion." + Id;
    public string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Id);
    public string VirtualHost => "app." + Id.ToLowerInvariant();
}
