namespace Lumora.Agent.Tests;

public class AgentConfigPersistenceTests
{
    [Fact]
    public void Registration_replaces_complete_state_without_other_files()
    {
        var directory = Directory.CreateTempSubdirectory("lumora-config-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "agent.json");
            var config = new AgentConfig { Url = "https://example.invalid", AgentId = Guid.NewGuid(), Name = "Test",
                Key = "synthetic-test-fixture", DataPath = directory.FullName };
            config.Save(path);
            config.Name = "Updated";
            config.Save(path);
            var loaded = AgentConfig.Load(path);
            Assert.Equal(config.AgentId, loaded.AgentId);
            Assert.Equal("Updated", loaded.Name);
            Assert.Equal(config.Key, loaded.Key);
            Assert.Single(directory.GetFiles());
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally { directory.Delete(recursive: true); }
    }
}
