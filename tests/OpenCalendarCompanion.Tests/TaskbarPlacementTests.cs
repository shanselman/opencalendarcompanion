using Companion;
using Xunit;

namespace OpenCalendarCompanion.Tests;

public class TaskbarPlacementTests
{
    [Fact]
    public void FindsThePinAfterAnUpdateRenamedTheFolder()
    {
        const string exe = @"C:\Users\me\Downloads\OpenCompanion-v0.4.1-win-x64\OpenCalendarCompanion.exe";

        Assert.Equal(2, TaskbarPlacement.Rank("Appid: " + exe.ToUpperInvariant(), exe));
        Assert.Equal(1, TaskbarPlacement.Rank(@"Appid: C:\Users\me\Downloads\OpenCompanion-v0.2.1-win-x64\OpenCalendarCompanion.exe", exe));
        Assert.Equal(0, TaskbarPlacement.Rank(@"Appid: C:\Users\me\Downloads\OpenCompanion-v0.2.1-win-x64\OpenPeopleCompanion.exe", exe));
        Assert.Equal(0, TaskbarPlacement.Rank("Appid: Microsoft.M365Companions_8wekyb3d8bbwe!Calendar", exe));
        Assert.Equal(0, TaskbarPlacement.Rank(null, exe));
    }
}
