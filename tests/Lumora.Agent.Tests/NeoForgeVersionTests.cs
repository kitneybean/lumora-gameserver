namespace Lumora.Agent.Tests;

public sealed class NeoForgeVersionTests
{
    [Theory]
    [InlineData("21.1.265")]
    [InlineData("26.3.0.119")]
    [InlineData("21.1.265-beta.1")]
    public void Accepts_numeric_release_versions(string version)
    {
        Assert.True(Installer.IsValidNeoForgeVersion(version));
    }

    [Theory]
    [InlineData("../21.1.265")]
    [InlineData("21.1.265?mirror=evil.invalid")]
    [InlineData("21.1")]
    [InlineData("latest")]
    public void Rejects_path_and_non_version_values(string version)
    {
        Assert.False(Installer.IsValidNeoForgeVersion(version));
    }
}
