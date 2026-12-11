using System.IO.Compression;
using System.Runtime.InteropServices;
using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class UpdaterTests
{
    [Fact]
    public void CalendarV01DefaultAssetPatternAcceptsTheCombinedPackage()
    {
        var legacy = new Updatum.UpdatumManager("shanselman", "opencalendarcompanion", new Version(0, 1, 1));
        var rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";

        Assert.Matches(legacy.AssetRegex!, $"OpenCompanion-v0.2.0-{rid}.zip");
    }

    [Fact]
    public void AdminPolicyCanDisableUpdates()
    {
        var path = $@"Software\OpenCompanionTests\{Guid.NewGuid():N}";
        try
        {
            Assert.False(Updater.UpdatesDisabledByPolicy(path));
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path))
            {
                key.SetValue("DisableUpdateCheck", 0, Microsoft.Win32.RegistryValueKind.DWord);
                Assert.False(Updater.UpdatesDisabledByPolicy(path));
                key.SetValue("DisableUpdateCheck", 1, Microsoft.Win32.RegistryValueKind.DWord);
                Assert.True(Updater.UpdatesDisabledByPolicy(path));
            }
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
    }

    [Theory]
    [InlineData(Architecture.X64, "OpenCompanion-v0.2.0-win-x64.zip", true)]
    [InlineData(Architecture.X64, "OpenCompanion-v0.2.0-win-arm64.zip", false)]
    [InlineData(Architecture.Arm64, "OpenCompanion-v0.2.0-win-arm64.zip", true)]
    [InlineData(Architecture.Arm64, "OpenCompanion-v0.2.0-win-x64.zip", false)]
    [InlineData(Architecture.X64, "OpenCalendarCompanion-v0.1.1-win-x64.zip", false)]
    [InlineData(Architecture.X64, "OpenCompanion-v0.2.0-win-x64.exe", false)]
    public void SelectsOnlyCombinedZipForProcessArchitecture(Architecture architecture, string asset, bool expected)
    {
        var app = new AppInfo("OpenPeopleCompanion", "People", "Open people", "", Windows.System.VirtualKey.P, typeof(Updater).Assembly);
        var manager = Updater.CreateManager(app, architecture);

        Assert.Equal(expected, manager.AssetRegex!.IsMatch(asset));
        Assert.Equal(app.Resources.GetName().Version, manager.CurrentVersion);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void RequiresOriginalExecutablesBeforeInstalling(bool includesPeople, bool includesFiles)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                zip.CreateEntry("OpenCalendarCompanion.exe");
                if (includesPeople) zip.CreateEntry("OpenPeopleCompanion.exe");
                if (includesFiles) zip.CreateEntry("OpenFilesCompanion.exe");
            }

            if (includesPeople) Updater.ValidateArchive(path);
            else Assert.Throws<InvalidDataException>(() => Updater.ValidateArchive(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void UpdatesNeedAWritableInstallFolder()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.True(Updater.CanWriteTo(folder));
            Assert.Empty(Directory.GetFiles(folder)); // the probe file cleans up after itself
            Assert.False(Updater.CanWriteTo(Path.Combine(folder, "missing")));
            Assert.False(Updater.CanWriteTo(null));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void ManualCheckSupersedesPendingStartupCheckAndAllowsLaterManualChecks()
    {
        var gate = new Updater.CheckGate();

        Assert.True(gate.TryEnter(isInteractive: true));
        Assert.True(gate.Interactive);
        Assert.False(gate.TryEnter(isInteractive: true));
        gate.Exit();

        Assert.False(gate.TryEnter(isInteractive: false));
        Assert.True(gate.TryEnter(isInteractive: true));
        gate.Exit();
    }

    [Fact]
    public void ManualCheckPromotesInFlightBackgroundCheckToInteractive()
    {
        var gate = new Updater.CheckGate();

        Assert.True(gate.TryEnter(isInteractive: false));
        Assert.False(gate.Interactive);
        Assert.False(gate.TryEnter(isInteractive: true));
        Assert.True(gate.Interactive);
        gate.Exit();

        Assert.False(gate.Interactive);
        Assert.True(gate.TryEnter(isInteractive: true));
        gate.Exit();
    }
}
