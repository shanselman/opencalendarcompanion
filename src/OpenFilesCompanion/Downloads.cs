using System.Runtime.InteropServices;
using Companion;

namespace OpenFilesCompanion;

internal static class Downloads
{
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token,
        [MarshalAs(UnmanagedType.LPWStr)] out string path);

    internal static FileSystemWatcher? Watch(PopupForm popup)
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out var path) != 0 || !Directory.Exists(path))
            return null;

        var watcher = new FileSystemWatcher { NotifyFilter = NotifyFilters.FileName, SynchronizingObject = popup };
        try
        {
            watcher.Path = path;
            watcher.Created += Notify;
            watcher.Renamed += Notify;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            watcher.Dispose();
            return null;
        }

        void Notify(object sender, FileSystemEventArgs e)
        {
            if (!popup.IsDisposed && IsNewFile(e) && File.Exists(e.FullPath))
                popup.Post(new { type = "newDownload" });
        }
    }

    internal static bool IsNewFile(FileSystemEventArgs e) =>
        !IsTemporary(e.Name) && (e is not RenamedEventArgs rename || IsTemporary(rename.OldName));

    private static bool IsTemporary(string? name) =>
        Path.GetExtension(name)?.ToLowerInvariant() is ".crdownload" or ".part" or ".tmp" or ".download" or ".partial";
}
