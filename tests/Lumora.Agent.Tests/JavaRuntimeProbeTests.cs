namespace Lumora.Agent.Tests;

public sealed class JavaRuntimeProbeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lumora-java-probe").FullName;

    [Fact]
    public async Task Probe_accepts_runtime_when_version_command_exits_successfully()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var executable = CreateScript("printf 'openjdk version 21\\n' >&2\nexit 0\n");

        Assert.True(await Installer.JavaRuntimeStartsAsync(executable, 21, CancellationToken.None));
    }

    [Fact]
    public async Task Probe_rejects_runtime_when_version_command_fails()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var executable = CreateScript("printf 'libjli.so: invalid ELF header\\n' >&2\nexit 127\n");

        Assert.False(await Installer.JavaRuntimeStartsAsync(executable, 21, CancellationToken.None));
    }

    [Fact]
    public async Task Probe_rejects_a_different_java_major_even_when_it_runs()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var executable = CreateScript("printf '%s\\n' 'openjdk version \"17.0.13\" 2024-10-15' >&2\nexit 0\n");

        Assert.False(await Installer.JavaRuntimeStartsAsync(executable, 21, CancellationToken.None));
    }

    [Fact]
    public async Task Probe_cancels_and_terminates_a_hung_runtime()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var executable = CreateScript("sleep 30\n");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Installer.JavaRuntimeStartsAsync(executable, 21, cancellation.Token));
    }

    private string CreateScript(string body)
    {
        var path = Path.Combine(_root, "java");
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
