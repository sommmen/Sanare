using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class BrowserProcessTests
{
    [Theory]
    [InlineData("")]
    [InlineData("sanare-browser-that-does-not-exist")]
    public void Start_DeletesTheProfileWhenTheBrowserCannotStart(string executablePath)
    {
        var profileDir = Directory.CreateTempSubdirectory("sanare-test-profile-").FullName;

        Assert.ThrowsAny<InvalidOperationException>(() => BrowserProcess.Start(executablePath, [], profileDir));

        Assert.False(Directory.Exists(profileDir));
    }
}
