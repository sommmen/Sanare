using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class ChromiumSandboxTests
{
    private static bool Decide(
        string? setting = null,
        bool linux = true,
        bool privileged = false,
        bool container = false,
        params (string Path, string Value)[] proc) =>
        ChromiumSandbox.ShouldDisable(setting, linux, privileged, container, path => proc.FirstOrDefault(p => p.Path == path).Value);

    [Fact]
    public void ShouldDisable_KeepsTheSandboxOnAnOrdinaryLinuxMachine() =>
        Assert.False(Decide(proc: [("/proc/sys/kernel/apparmor_restrict_unprivileged_userns", "0"), ("/proc/sys/user/max_user_namespaces", "63000")]));

    [Fact]
    public void ShouldDisable_KeepsTheSandboxWhenTheKernelSettingsAreAbsent() =>
        Assert.False(Decide());

    [Fact]
    public void ShouldDisable_DisablesItForRoot() =>
        Assert.True(Decide(privileged: true));

    [Fact]
    public void ShouldDisable_DisablesItInAContainer() =>
        Assert.True(Decide(container: true));

    [Theory]
    [InlineData("/proc/sys/kernel/apparmor_restrict_unprivileged_userns", "1\n")]
    [InlineData("/proc/sys/user/max_user_namespaces", "0\n")]
    [InlineData("/proc/sys/kernel/unprivileged_userns_clone", "0\n")]
    public void ShouldDisable_DisablesItWhenTheKernelBlocksUnprivilegedUserNamespaces(string path, string value) =>
        Assert.True(Decide(proc: [(path, value)]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldDisable_NeverDisablesItOffLinuxUnlessAskedTo(bool privileged) =>
        Assert.False(Decide(linux: false, privileged: privileged, container: true));

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    public void ShouldDisable_HonoursAnExplicitOptOut(string setting) =>
        Assert.True(Decide(setting, linux: false));

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    public void ShouldDisable_HonoursAnExplicitRequestToKeepTheSandbox(string setting) =>
        Assert.False(Decide(setting, privileged: true, container: true));

    [Theory]
    [InlineData("")]
    [InlineData("maybe")]
    public void ShouldDisable_IgnoresAnUnrecognisedSetting(string setting) =>
        Assert.True(Decide(setting, privileged: true));
}
