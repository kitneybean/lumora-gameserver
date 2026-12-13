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

    [Theory]
    [InlineData("lumora-agent.service")]
    [InlineData("lumora-agent-test.service")]
    public void Accepts_standard_and_isolated_agent_units(string service) =>
        Assert.True(LinuxAgentUpdaterProcess.IsValidServiceName(service));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("minecraft.service")]
    [InlineData("lumora-agent; touch /tmp/pwned.service")]
    [InlineData("../lumora-agent.service")]
    public void Rejects_untrusted_or_unrelated_units(string? service) =>
        Assert.False(LinuxAgentUpdaterProcess.IsValidServiceName(service));

    [Theory]
    [InlineData("0::/system.slice/lumora-agent-test.service", "lumora-agent-test.service")]
    [InlineData("1:name=systemd:/system.slice/lumora-agent.service", "lumora-agent.service")]
    [InlineData("0::/system.slice/ssh.service", null)]
    public void Reads_only_lumora_agent_unit_from_cgroup(string line, string? expected) =>
        Assert.Equal(expected, LinuxAgentUpdaterProcess.ServiceNameFromCgroupLine(line));

    [Fact]
    public void Builds_sudo_command_as_separate_arguments_without_a_shell()
    {
        var start = LinuxAgentUpdaterProcess.CreateStartInfo("/usr/bin/sudo", "/usr/local/sbin/lumora-agent-updater", "v0.2.0", "lumora-agent-test.service");

        Assert.Equal("/usr/bin/sudo", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.Equal(["-n", "/usr/local/sbin/lumora-agent-updater", "v0.2.0", "lumora-agent-test.service"], start.ArgumentList);
    }

    [Fact]
    public void Command_builder_refuses_unvalidated_versions()
    {
        Assert.Throws<ArgumentException>(() => LinuxAgentUpdaterProcess.CreateStartInfo(
            "/usr/bin/sudo", "/usr/local/sbin/lumora-agent-updater", "v0.2.0;id", "lumora-agent.service"));
        Assert.Throws<ArgumentException>(() => LinuxAgentUpdaterProcess.CreateStartInfo(
            "/usr/bin/sudo", "/usr/local/sbin/lumora-agent-updater", "v0.2.0", "other.service"));
    }
}
