namespace Lumora.Agent.Tests;

public sealed class MojangDownloadUrlTests
{
    [Theory]
    [InlineData("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", true)]
    [InlineData("https://piston-data.mojang.com/v1/objects/hash/server.jar", true)]
    [InlineData("http://piston-data.mojang.com/server.jar", false)]
    [InlineData("https://mojang.com.evil.invalid/server.jar", false)]
    [InlineData("https://evilmojang.com/server.jar", false)]
    [InlineData("https://user@piston-data.mojang.com/server.jar", false)]
    [InlineData("https://piston-data.mojang.com:444/server.jar", false)]
    public void Allows_only_standard_https_mojang_hosts(string url, bool expected)
    {
        Assert.Equal(expected, Installer.IsMojangHttpsUrl(url));
    }
}
