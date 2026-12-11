using System.Globalization;

namespace Lumora.Agent;

/// <summary>Per-test-server cgroup-v2 limits. Public servers are not moved into these groups.</summary>
internal sealed class LinuxTestCgroup : IDisposable
{
    private const string Controllers = "cpu memory pids";
    private const long MemoryOverheadMb = 768;
    private const long CpuQuotaMicros = 200_000; // 2 CPU cores per isolated test server.
    private const long CpuPeriodMicros = 100_000;
    private const int MaxProcesses = 512;
    private static readonly object Gate = new();
    private static string? _delegatedRoot;
    private readonly string _path;
    private bool _disposed;

    private LinuxTestCgroup(string path) => _path = path;

    public static LinuxTestCgroup Create(Guid serverId, int javaHeapMb)
    {
        if (!OperatingSystem.IsLinux())
            throw new AgentException("Запуск тестового сервера с лимитами ресурсов сейчас поддерживается только на Linux с systemd и cgroup v2.");

        lock (Gate)
        {
            var root = EnsureDelegatedRoot();
            var testRoot = Path.Combine(root, "test-servers");
            try { Directory.CreateDirectory(testRoot); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Unsupported($"cannot create the delegated test-server cgroup ({e.Message})");
            }
            EnableControllers(testRoot);

            var path = Path.Combine(testRoot, serverId.ToString("N"));
            if (Directory.Exists(path))
            {
                var populated = File.ReadLines(Path.Combine(path, "cgroup.events"))
                    .Any(line => line.Equals("populated 1", StringComparison.Ordinal));
                if (populated) throw Unsupported("a prior test-server process is still present in its cgroup");
                TryRemove(path);
            }
            try { Directory.CreateDirectory(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Unsupported($"cannot create the test-server cgroup ({e.Message})");
            }
            try
            {
                var memoryMb = Math.Clamp(javaHeapMb, 512, 2048) + MemoryOverheadMb;
                Write(path, "memory.max", checked(memoryMb * 1024 * 1024).ToString(CultureInfo.InvariantCulture));
                Write(path, "memory.swap.max", "0");
                Write(path, "cpu.max", $"{CpuQuotaMicros} {CpuPeriodMicros}");
                Write(path, "pids.max", MaxProcesses.ToString(CultureInfo.InvariantCulture));
                return new LinuxTestCgroup(path);
            }
            catch
            {
                TryRemove(path);
                throw;
            }
        }
    }

    public void Attach(int processId)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LinuxTestCgroup));
        Write(_path, "cgroup.procs", processId.ToString(CultureInfo.InvariantCulture));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (Gate) TryRemove(_path);
    }

    private static string EnsureDelegatedRoot()
    {
        if (_delegatedRoot is not null) return _delegatedRoot;
        const string cgroupMount = "/sys/fs/cgroup";
        if (!File.Exists(Path.Combine(cgroupMount, "cgroup.controllers")))
            throw Unsupported("cgroup v2 is not mounted at /sys/fs/cgroup");

        var line = File.ReadLines("/proc/self/cgroup").FirstOrDefault(value => value.StartsWith("0::", StringComparison.Ordinal));
        if (line is null) throw Unsupported("the agent is not running in a unified cgroup v2 hierarchy");
        var relative = line[3..].TrimStart('/');
        if (relative.Length == 0) throw Unsupported("the agent must run in a delegated systemd service cgroup, not at the cgroup root");
        var current = Path.GetFullPath(Path.Combine(cgroupMount, relative));
        var alreadyMoved = string.Equals(Path.GetFileName(current), "lumora-agent", StringComparison.Ordinal);
        var root = alreadyMoved ? Directory.GetParent(current)?.FullName : current;
        if (root is null) throw Unsupported("cannot resolve the delegated systemd service cgroup");
        if (!root.StartsWith(cgroupMount + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw Unsupported("the agent cgroup path is outside the cgroup v2 mount");

        var available = File.ReadAllText(Path.Combine(root, "cgroup.controllers"))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var controller in Controllers.Split(' '))
            if (!available.Contains(controller)) throw Unsupported($"the {controller} controller is unavailable");

        // cgroup v2 forbids enabling domain controllers while the parent contains a process.
        // Move the agent into its own subgroup first, leaving the delegated unit root empty.
        var agentGroup = Path.Combine(root, "lumora-agent");
        if (!alreadyMoved)
        {
            try { Directory.CreateDirectory(agentGroup); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Unsupported($"cannot create the agent subgroup ({e.Message})");
            }
            Write(agentGroup, "cgroup.procs", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        // Existing public Minecraft processes may still be direct members of the unit cgroup.
        // Move them beside the agent before enabling controllers; they remain unconstrained,
        // while new child processes inherit the agent subgroup after this point.
        foreach (var pidText in File.ReadAllLines(Path.Combine(root, "cgroup.procs")))
        {
            if (int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                && pid != Environment.ProcessId)
                Write(agentGroup, "cgroup.procs", pidText);
        }
        EnableControllers(root);
        _delegatedRoot = root;
        return root;
    }

    private static void EnableControllers(string path)
    {
        var control = Path.Combine(path, "cgroup.subtree_control");
        var enabled = File.ReadAllText(control).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var missing = Controllers.Split(' ').Where(controller => !enabled.Contains(controller)).ToArray();
        if (missing.Length > 0) Write(path, "cgroup.subtree_control", string.Join(' ', missing.Select(controller => "+" + controller)));
        var available = File.ReadAllText(Path.Combine(path, "cgroup.controllers")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (Controllers.Split(' ').Except(available, StringComparer.Ordinal).Any())
            throw Unsupported("delegated CPU, memory, or process-count controllers are unavailable");
    }

    private static void Write(string directory, string file, string value)
    {
        try { File.WriteAllText(Path.Combine(directory, file), value); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            throw Unsupported($"cannot configure {file}; install/update lumora-agent with the Delegate=cpu memory pids systemd setting ({e.Message})");
        }
    }

    private static AgentException Unsupported(string detail) =>
        new($"Нельзя безопасно запустить тестовый сервер: {detail}.");

    private static void TryRemove(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
