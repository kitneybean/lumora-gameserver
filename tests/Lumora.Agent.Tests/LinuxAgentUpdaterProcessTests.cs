using Lumora.Agent;

namespace Lumora.Agent.Tests;

public sealed class LinuxAgentUpdaterProcessTests
{
    [Theory]
    [InlineData("v0.1.0")]
    [InlineData("v12.345.6789")]
    public void Accepts_only_bounded_stable_version_tags(string version) =>
        Assert.True(LinuxAgentUpdaterProcess.IsValidVersion(version));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0.1.0")]
    [InlineData("v1.2")]
    [InlineData("v1.2.3-rc1")]
    [InlineData("v1.2.3;touch /tmp/pwned")]
    [InlineData("v1.2.3 && whoami")]
    [InlineData("--help")]
    [InlineData("v1234567.1.1")]
    public void Rejects_malformed_or_shell_like_version_tags(string? version) =>
        Assert.False(LinuxAgentUpdaterProcess.IsValidVersion(version));

    [Fact]
    public void Builds_sudo_command_as_separate_arguments_without_a_shell()
    {
        var start = LinuxAgentUpdaterProcess.CreateStartInfo("/usr/bin/sudo", "/usr/local/sbin/lumora-agent-updater", "v0.2.0");

        Assert.Equal("/usr/bin/sudo", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal(["-n", "/usr/local/sbin/lumora-agent-updater", "v0.2.0"], start.ArgumentList);
    }

    [Fact]
    public void Command_builder_refuses_unvalidated_versions()
    {
        Assert.Throws<ArgumentException>(() => LinuxAgentUpdaterProcess.CreateStartInfo(
            "/usr/bin/sudo", "/usr/local/sbin/lumora-agent-updater", "v0.2.0;id"));
    }
}
