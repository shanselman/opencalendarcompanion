using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Updatum;

namespace Companion;

// Portable auto-update from GitHub Releases (same approach as Windows Edge Light). Every
// companion exe ships in one ZIP, so updating from either app replaces both.
static class Updater
{
    static UpdatumManager? manager;
    static bool busy;

    internal const string PolicyKey = @"Software\Policies\OpenCompanion";

    // IT can turn updates off with DisableUpdateCheck=1 (DWORD) under HKLM or HKCU\Software\Policies\OpenCompanion.
    internal static bool UpdatesDisabledByPolicy(string keyPath = PolicyKey) =>
        new[] { Registry.LocalMachine, Registry.CurrentUser }.Any(root =>
        {
            using var key = root.OpenSubKey(keyPath);
            return key?.GetValue("DisableUpdateCheck") is int value && value != 0;
        });

    internal static UpdatumManager CreateManager(AppInfo app, Architecture architecture) =>
        new("shanselman", "opencalendarcompanion", app.Resources.GetName().Version)
        {
            FetchOnlyLatestRelease = true,
            AssetRegexPattern = architecture switch
            {
                Architecture.X64 => @"^OpenCompanion-v\d+\.\d+\.\d+-win-x64\.zip$",
                Architecture.Arm64 => @"^OpenCompanion-v\d+\.\d+\.\d+-win-arm64\.zip$",
                _ => throw new PlatformNotSupportedException("Updates require x64 or ARM64 Windows."),
            },
            AssetExtensionFilter = ".zip",
            InstallUpdateSingleFileExecutableName = app.Id,
        };

    internal static void ValidateArchive(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        foreach (var id in AppInfo.RequiredIds)
            if (archive.GetEntry(id + ".exe") == null)
                throw new InvalidDataException($"The update is missing {id}.exe. No applications were closed or updated.");
    }

    // Updating replaces the exes in place, so it needs to create files in their folder.
    internal static bool CanWriteTo(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return false;
        try
        {
            using (File.Create(Path.Combine(folder, $".update-check-{Guid.NewGuid():N}.tmp"), 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception) { return false; }
    }

    public static async Task CheckAsync(AppInfo app, bool interactive)
    {
        if (UpdatesDisabledByPolicy())
        {
            if (interactive) Prompt($"Updates for {app.Name} are managed by your administrator.", app.Name);
            return;
        }

        // OCC_PIN marks a local debug session; don't nag it with release updates.
        if (busy || (!interactive && Environment.GetEnvironmentVariable("OCC_PIN") == "1")) return;
        busy = true;
        var installing = false;
        try
        {
            // Installed somewhere we can't write (e.g. Program Files on a managed PC): an update can only
            // fail, so don't offer one. IT updates this copy by redeploying the zip.
            var folder = Path.GetDirectoryName(Environment.ProcessPath);
            if (!CanWriteTo(folder))
            {
                if (interactive) Prompt($"Updates are turned off because {app.Name} can't write to its folder:\n{folder}\n\n" +
                    "Your administrator can update it by replacing the files.", app.Name);
                return;
            }
            manager ??= CreateManager(app, RuntimeInformation.ProcessArchitecture);
            if (!interactive) await Task.Delay(TimeSpan.FromSeconds(5));
            var available = await manager.CheckForUpdatesAsync();
            if (!available)
            {
                if (interactive) Prompt("You're on the latest version.", app.Name);
                return;
            }
            if (manager.LatestRelease == null || manager.GetCompatibleReleaseAsset(manager.LatestRelease) == null)
            {
                if (interactive) Prompt("No compatible OpenCompanion update is available for this PC.", app.Name);
                return;
            }
            var tag = manager.LatestRelease?.TagName ?? "a new version";
            var notes = manager.GetChangelog(true) ?? "";
            if (notes.Length > 800) notes = notes[..800] + "…";
            var answer = Prompt($"{app.Name} {tag} is available.\n\n{notes}\n\nUpdate and restart now?",
                "Update available", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (answer != DialogResult.Yes) return;
            installing = true;
            var download = await manager.DownloadUpdateAsync();
            if (download == null) throw new IOException("The update could not be downloaded.");
            ValidateArchive(download.FilePath);
            // Updatum only closes this process; ask the other companion apps to exit so their exes
            // aren't locked while the new files are copied in.
            foreach (var id in AppInfo.AllIds.Where(id => id != app.Id))
                if (EventWaitHandle.TryOpenExisting(CompanionApp.ExitSignalName(id), out var exit)) using (exit) exit.Set();
            if (!await manager.InstallUpdateAsync(download))
                throw new IOException("The update could not be installed.");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Update failed: {ex}");
            if (interactive || installing) Prompt("Couldn't update:\n" + ex.Message, app.Name);
        }
        finally { busy = false; }
    }

    // An ownerless MessageBox can open on another monitor, behind the TopMost popup, with no taskbar
    // button. Own it with an invisible TopMost window on the monitor under the mouse.
    static DialogResult Prompt(string text, string caption,
        MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None)
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        using var owner = new Form
        {
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true, Opacity = 0,
            StartPosition = FormStartPosition.Manual, Size = new Size(1, 1),
            Location = new Point(area.Left + area.Width / 2, area.Top + area.Height / 2),
        };
        owner.Show();
        owner.Activate();
        return MessageBox.Show(owner, text, caption, buttons, icon);
    }
}
