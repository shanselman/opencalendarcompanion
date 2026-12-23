using OpenFilesCompanion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class DownloadsTests
{
    [Theory]
    [InlineData("plan.pdf", null, true)]
    [InlineData("plan.pdf.crdownload", null, false)]
    [InlineData("plan.pdf", "plan.pdf.CRDOWNLOAD", true)]
    [InlineData("plan.pdf", "plan.pdf.part", true)]
    [InlineData("plan.pdf.part", "file.tmp", false)]
    [InlineData("plan.pdf", "old.pdf", false)]
    public void OnlyNewFilesAndFinalDownloadRenamesTriggerNotice(string name, string? oldName, bool expected)
    {
        FileSystemEventArgs change = oldName is null
            ? new FileSystemEventArgs(WatcherChangeTypes.Created, "Downloads", name)
            : new RenamedEventArgs(WatcherChangeTypes.Renamed, "Downloads", name, oldName);
        Assert.Equal(expected, Downloads.IsNewFile(change));
    }
}
