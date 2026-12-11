using Lumora.Agent;

namespace Lumora.Agent.Tests;

public sealed class LinuxTestCgroupTests
{
    [Fact]
    public void Non_linux_host_rejects_resource_limited_test_server_startup()
    {
        if (OperatingSystem.IsLinux())
            return;

        var error = Assert.Throws<AgentException>(() => LinuxTestCgroup.Create(Guid.NewGuid(), 1024));
        Assert.Contains("только на Linux", error.Message);
    }
}
