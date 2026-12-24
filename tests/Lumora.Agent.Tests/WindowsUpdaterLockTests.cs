namespace Lumora.Agent.Tests;

public sealed class WindowsUpdaterLockTests
{
    [Fact]
    public void Update_lock_excludes_overlapping_attempts_and_releases_after_disposal()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lumora-updater-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "update.lock");
        try
        {
            using (var first = WindowsAgentUpdaterProcess.AcquireUpdateLock(path))
            {
                Assert.Throws<IOException>(() => WindowsAgentUpdaterProcess.AcquireUpdateLock(path));
            }

            using var next = WindowsAgentUpdaterProcess.AcquireUpdateLock(path);
            Assert.NotNull(next);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
