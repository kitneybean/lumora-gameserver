using System.Text.Json;
using Lumora.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lumora.Agent.Tests;

public class LogParserTests
{
    [Fact]
    public void Recognizes_readiness_players_and_saves()
    {
        Assert.True(LogParser.IsReady("[12:00:01] [Server thread/INFO] [minecraft/DedicatedServer]: Done (5.123s)! For help, type \"help\""));
        Assert.Equal("Steve_1", LogParser.JoinedPlayer("[12:00:02] [Server thread/INFO] [minecraft/MinecraftServer]: Steve_1 joined the game"));
        Assert.Equal("Alex", LogParser.LeftPlayer("[12:00:03] [Server thread/INFO] [minecraft/MinecraftServer]: Alex left the game"));
        Assert.True(LogParser.IsSaved("[12:00:04] [Server thread/INFO] [minecraft/MinecraftServer]: Saved the game"));
        // Chat cannot fake a join: the name must directly follow "]: ".
        Assert.Null(LogParser.JoinedPlayer("[12:00:05] [Server thread/INFO]: <Bob> Eve joined the game"));
        Assert.Equal("plain", LogParser.Clean("\u001b[32mplain\u001b[0m\r"));
    }
}

public class ServerPropertiesTests
{
    [Fact]
    public void Changes_only_given_keys_and_keeps_comments()
    {
        var file = ServerPropertiesFile.Parse("#Minecraft server properties\nmotd=Old\nserver-port=25565\n");
        file.Set("server-port", "25600");
        file.Set("max-players", "50");
        file.Set("motd", "Привет");
        var text = file.ToString();
        Assert.StartsWith("#Minecraft server properties\nmotd=\\u041f", text);
        Assert.Contains("server-port=25600", text);
        Assert.EndsWith("max-players=50\n", text);
        Assert.Equal("Привет", ServerPropertiesFile.Parse(text).Get("motd"));
    }
}

public sealed class InstallMarkerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lumora-marker").FullName;

    [Fact]
    public async Task Replaces_marker_atomically_and_keeps_valid_json()
    {
        var metadata = Directory.CreateDirectory(Path.Combine(_root, ".lumora"));
        var first = new InstallMarker(Guid.NewGuid(), 1, "1.21.1", LoaderType.Vanilla, null, 21, "https://auth.test");
        var next = first with { Revision = 2 };

        await Installer.WriteMarkerAsync(_root, first, CancellationToken.None);
        await Installer.WriteMarkerAsync(_root, next, CancellationToken.None);

        Assert.Equal(next, Installer.ReadMarker(_root));
        Assert.Empty(Directory.GetFiles(metadata.FullName, "install.json.*.tmp"));
    }

    [Fact]
    public async Task Refuses_metadata_directory_reparse_point()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var outside = Directory.CreateTempSubdirectory("lumora-marker-outside");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, ".lumora"), outside.FullName);
            var marker = new InstallMarker(Guid.NewGuid(), 1, "1.21.1", LoaderType.Vanilla, null, 21, "https://auth.test");

            await Assert.ThrowsAsync<AgentException>(() => Installer.WriteMarkerAsync(_root, marker, CancellationToken.None));
            Assert.Empty(Directory.GetFileSystemEntries(outside.FullName));
        }
        finally
        {
            Directory.Delete(outside.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Refuses_reparse_point_in_server_directory_ancestors()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var outside = Directory.CreateTempSubdirectory("lumora-marker-parent");
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(outside.FullName, "server", ".lumora"));
            var linkedParent = Path.Combine(_root, "linked-parent");
            Directory.CreateSymbolicLink(linkedParent, outside.FullName);
            var marker = new InstallMarker(Guid.NewGuid(), 1, "1.21.1", LoaderType.Vanilla, null, 21, "https://auth.test");

            await Assert.ThrowsAsync<AgentException>(() => Installer.WriteMarkerAsync(
                Path.Combine(linkedParent, "server"), marker, CancellationToken.None));
            Assert.Empty(Directory.GetFileSystemEntries(target.FullName));
        }
        finally
        {
            Directory.Delete(outside.FullName, recursive: true);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

public class ScheduleTests
{
    [Fact]
    public void Fires_once_when_the_time_is_crossed()
    {
        var from = new DateTime(2026, 11, 8, 3, 59, 50);
        Assert.True(Schedule.Crossed("04:00", TimeSpan.Zero, from, from.AddSeconds(20)));
        Assert.False(Schedule.Crossed("04:00", TimeSpan.Zero, from.AddSeconds(20), from.AddSeconds(40)));
        Assert.True(Schedule.Crossed("04:00", TimeSpan.FromMinutes(-5), new DateTime(2026, 11, 8, 3, 54, 50), new DateTime(2026, 11, 8, 3, 55, 10)));
        // Around midnight and with a warning that falls on the previous day.
        Assert.True(Schedule.Crossed("00:02", TimeSpan.FromMinutes(-5), new DateTime(2026, 11, 8, 23, 56, 50), new DateTime(2026, 11, 8, 23, 57, 10)));
        // A sleeping machine does not fire hours later.
        Assert.False(Schedule.Crossed("04:00", TimeSpan.Zero, from, from.AddHours(3)));
    }
}

public sealed class PathGuardTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lumora-guard").FullName;

    [Theory]
    [InlineData("server.properties", true)]
    [InlineData("config/neoforge-server.toml", true)]
    [InlineData("../outside.txt", false)]
    [InlineData("config/../../outside.txt", false)]
    [InlineData(".lumora/install.json", false)]
    [InlineData("/etc/passwd", true)] // leading slash is relative to the server folder
    public void Keeps_paths_inside_the_server(string path, bool allowed)
    {
        var full = PathGuard.Resolve(_root, path);
        Assert.Equal(allowed, full is not null);
        if (full is not null)
            Assert.StartsWith(Path.GetFullPath(_root), full);
    }

    [Fact]
    public void Only_text_settings_are_editable()
    {
        Assert.True(PathGuard.IsEditable("server.properties"));
        Assert.True(PathGuard.IsEditable("config/x.toml"));
        Assert.False(PathGuard.IsEditable("mods/x.jar"));
        Assert.False(PathGuard.IsEditable("logs/latest.log"));
        Assert.True(PathGuard.IsReadable("logs/latest.log"));
    }

    [Fact]
    public void Rejects_existing_and_dangling_symlinks()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "private");
        File.CreateSymbolicLink(Path.Combine(_root, "linked.txt"), Path.Combine(outside, "secret.txt"));
        File.CreateSymbolicLink(Path.Combine(_root, "dangling.txt"), Path.Combine(outside, "missing.txt"));

        Assert.Null(PathGuard.Resolve(_root, "linked.txt"));
        Assert.Null(PathGuard.Resolve(_root, "dangling.txt"));
    }

    public void Dispose() => Directory.Delete(_root, true);
}

public sealed class ManagedServerTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("lumora-agent").FullName;
    private readonly AgentPaths _paths;
    private readonly SiteClient _site = new("https://site.test", "lma_test");

    public ManagedServerTests() => _paths = new AgentPaths(_data);

    private static ManagedServerConfigDto Config(Guid id, int keep = 2) => new(
        id, "Test", 25600, 3072, ["-XX:+UseG1GC"], false, true, [], [], keep, true, Guid.NewGuid(), 3,
        new Dictionary<string, string> { ["max-players"] = "42" });

    private ManagedServer Create(ManagedServerConfigDto config) =>
        new(config, _paths, new Installer(_paths, _site, NullLogger.Instance), NullLogger.Instance, () => { });

    [Fact]
    public void Idle_test_timeout_requires_no_players_and_a_fully_elapsed_idle_period()
    {
        var now = DateTimeOffset.UtcNow;
        var timeout = TimeSpan.FromMinutes(Lumora.Shared.TestServerLimits.IdleStopMinutes);

        Assert.False(ManagedServer.IdleTimeoutElapsed(0, null, now));
        Assert.False(ManagedServer.IdleTimeoutElapsed(1, now - timeout - TimeSpan.FromMinutes(1), now));
        Assert.False(ManagedServer.IdleTimeoutElapsed(0, now - timeout + TimeSpan.FromTicks(1), now));
        Assert.True(ManagedServer.IdleTimeoutElapsed(0, now - timeout, now));
    }

    [Fact]
    public async Task Backups_are_made_pruned_and_restored()
    {
        var id = Guid.NewGuid();
        var server = Create(Config(id, keep: 2));
        var world = Path.Combine(server.Dir, "world");
        Directory.CreateDirectory(Path.Combine(world, "region"));
        await File.WriteAllTextAsync(Path.Combine(world, "level.dat"), "v1");
        await File.WriteAllTextAsync(Path.Combine(world, "region", "r.0.0.mca"), "chunks");

        for (var i = 0; i < 3; i++)
        {
            Assert.True(server.CreateBackup().Ok);
            await WaitAsync(() => server.ListBackups().Count == Math.Min(i + 1, 2) && server.Activity is null);
            await Task.Delay(1100); // backup names have one-second resolution
        }
        var backups = server.ListBackups();
        Assert.Equal(2, backups.Count);

        await File.WriteAllTextAsync(Path.Combine(world, "level.dat"), "broken");
        Assert.True(server.RestoreBackup(backups[0].Name).Ok);
        await WaitAsync(() => File.ReadAllText(Path.Combine(world, "level.dat")) == "v1");
        Assert.Equal("chunks", await File.ReadAllTextAsync(Path.Combine(world, "region", "r.0.0.mca")));

        Assert.False(server.RestoreBackup("../../etc/passwd.tar.gz").Ok);
        Assert.True(server.DeleteBackup(backups[1].Name).Ok);
        Assert.Single(server.ListBackups());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Delete_world_removes_only_the_configured_world_and_keeps_backups()
    {
        var id = Guid.NewGuid();
        var server = Create(Config(id));
        var world = Path.Combine(server.Dir, "custom-world");
        Directory.CreateDirectory(world);
        await File.WriteAllTextAsync(Path.Combine(world, "level.dat"), "world");
        Directory.CreateDirectory(_paths.BackupDir(id));
        await File.WriteAllTextAsync(Path.Combine(_paths.BackupDir(id), "backup.tar.gz"), "backup");
        await File.WriteAllTextAsync(Path.Combine(server.Dir, "server.properties"), "level-name=custom-world\n");

        var result = server.DeleteWorld();

        Assert.True(result.Ok);
        Assert.False(Directory.Exists(world));
        Assert.True(File.Exists(Path.Combine(_paths.BackupDir(id), "backup.tar.gz")));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Delete_world_rejects_paths_outside_the_server_directory()
    {
        var id = Guid.NewGuid();
        var server = Create(Config(id));
        var outside = Path.Combine(_data, "keep-me");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "level.dat"), "world");
        await File.WriteAllTextAsync(Path.Combine(server.Dir, "server.properties"), "level-name=../keep-me\n");

        var result = server.DeleteWorld();

        Assert.False(result.Ok);
        Assert.True(File.Exists(Path.Combine(outside, "level.dat")));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Start_needs_an_install_and_files_stay_inside()
    {
        var id = Guid.NewGuid();
        var server = Create(Config(id));
        Assert.Equal(ManagedServerState.NotInstalled, server.State);
        Assert.False(server.Start().Ok);

        await File.WriteAllTextAsync(Path.Combine(server.Dir, "server.properties"), "motd=Hi\n");
        Assert.True(server.WriteFile("server.properties", "motd=Changed\n").Ok);
        Assert.Equal("motd=Changed\n", server.ReadFile("server.properties").Content);
        Assert.False(server.WriteFile("../evil.properties", "x").Ok);
        Assert.False(server.WriteFile("mods/evil.jar", "x").Ok);
        Assert.False(server.ReadFile("../../agent.json").Ok);
        Assert.Contains(server.ListFiles("").Entries, e => e.Name == "server.properties" && e.IsEditable);
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Write_file_does_not_follow_a_precreated_temporary_symlink()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var server = Create(Config(Guid.NewGuid()));
        await File.WriteAllTextAsync(Path.Combine(server.Dir, "server.properties"), "motd=Old\n");
        var outside = Path.Combine(_data, "outside.txt");
        await File.WriteAllTextAsync(outside, "private");
        File.CreateSymbolicLink(Path.Combine(server.Dir, "server.properties.lumora-tmp"), outside);

        Assert.True(server.WriteFile("server.properties", "motd=New\n").Ok);
        Assert.Equal("private", await File.ReadAllTextAsync(outside));
        Assert.Equal("motd=New\n", await File.ReadAllTextAsync(Path.Combine(server.Dir, "server.properties")));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Expired_test_lease_blocks_start_and_is_detected_by_scheduler()
    {
        var id = Guid.NewGuid();
        var config = Config(id) with
        {
            IsTestInstance = true,
            TestExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        var server = Create(config);

        Assert.True(server.EnforceTestLease());
        var start = server.Start();
        Assert.False(start.Ok);
        Assert.Contains("Срок тестового сервера истёк", start.Error ?? string.Empty);

        await server.DisposeAsync();
    }

    [Fact]
    public async Task Missing_test_lease_blocks_start_and_is_detected_by_scheduler()
    {
        var config = Config(Guid.NewGuid()) with
        {
            IsTestInstance = true,
            TestExpiresAt = null,
        };
        var server = Create(config);

        Assert.True(server.EnforceTestLease());
        var start = server.Start();
        Assert.False(start.Ok);
        Assert.Contains("не задан срок аренды", start.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        await server.DisposeAsync();
    }

    [Fact]
    public async Task Jvm_arguments_use_memory_authlib_and_neoforge_args_file()
    {
        var id = Guid.NewGuid();
        var dir = _paths.ServerDir(id);
        Directory.CreateDirectory(Path.Combine(dir, ".lumora"));
        await File.WriteAllTextAsync(Installer.MarkerPath(dir), JsonSerializer.Serialize(
            new InstallMarker(Guid.NewGuid(), 3, "1.21.1", LoaderType.NeoForge, "21.1.77", 21, "https://site.test/api/yggdrasil")));

        var server = Create(Config(id));
        Assert.Equal(ManagedServerState.Stopped, server.State);
        var args = server.JvmArguments().ToList();
        Assert.Equal("-Xmx3072M", args[1]);
        Assert.Contains("-javaagent:authlib-injector.jar=https://site.test/api/yggdrasil", args);
        Assert.Contains("-XX:+UseG1GC", args);
        Assert.Contains(args, a => a.StartsWith("@libraries/net/neoforged/neoforge/21.1.77/") && a.EndsWith("_args.txt"));
        Assert.Equal("nogui", args[^1]);
        await server.DisposeAsync();
    }

    [Fact]
    public void Test_server_launch_stops_before_exec_and_keeps_java_arguments_out_of_shell_code()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), "lumora test server");
        var javaPath = Path.Combine(Path.GetTempPath(), "java runtime", "bin", "java");
        var javaArguments = new[] { "-Xmx1024M", "-Dvalue=one;touch /tmp/should-not-run", "-jar", "server.jar" };

        var testStart = ManagedServer.CreateProcessStartInfo(javaPath, javaArguments, isTestInstance: true, workingDirectory: workingDirectory);
        Assert.Equal("/bin/sh", testStart.FileName);
        Assert.Equal(workingDirectory, testStart.WorkingDirectory);
        Assert.Equal("-c", testStart.ArgumentList[0]);
        Assert.Equal("kill -STOP \"$$\"; exec \"$@\"", testStart.ArgumentList[1]);
        Assert.Equal("lumora-test-launch", testStart.ArgumentList[2]);
        Assert.Equal(javaPath, testStart.ArgumentList[3]);
        Assert.Equal(javaArguments, testStart.ArgumentList.Skip(4));

        var productionStart = ManagedServer.CreateProcessStartInfo(javaPath, javaArguments, isTestInstance: false, workingDirectory: workingDirectory);
        Assert.Equal(javaPath, productionStart.FileName);
        Assert.Equal(workingDirectory, productionStart.WorkingDirectory);
        Assert.Equal(javaArguments, productionStart.ArgumentList);
    }

    [Fact]
    public void Start_summary_reports_runtime_and_limits_without_logging_jvm_values()
    {
        var summary = ManagedServer.StartSummary("/opt/java/bin/java", 3072, 6, isTestInstance: true);

        Assert.Contains("java", summary);
        Assert.Contains("3072 МБ", summary);
        Assert.Contains("6", summary);
        Assert.Contains("тестовый профиль", summary);
        Assert.DoesNotContain("password", summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", summary, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(100);
        Assert.True(condition());
    }

    public void Dispose()
    {
        _site.Dispose();
        Directory.Delete(_data, true);
    }
}

public sealed class ServerDiskScanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lumora-disk-entry-limit").FullName;

    [Fact]
    public async Task Directory_size_scan_fails_closed_when_entry_limit_is_exceeded()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "one.dat"), "1");
        await File.WriteAllTextAsync(Path.Combine(_root, "two.dat"), "2");

        Assert.False(ManagedServer.TryDirectorySizeMb(_root, out _, maxEntries: 1));
        Assert.True(ManagedServer.TryDirectorySizeMb(_root, out _, maxEntries: 2));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

public sealed class AgentDataCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lumora-cleanup").FullName;

    [Fact]
    public async Task Server_cleanup_deletes_only_its_server_and_backup_directories()
    {
        var paths = new AgentPaths(_root);
        var id = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        Directory.CreateDirectory(paths.ServerDir(id));
        Directory.CreateDirectory(paths.BackupDir(id));
        Directory.CreateDirectory(paths.ServerDir(otherId));
        await File.WriteAllTextAsync(Path.Combine(paths.ServerDir(id), "level.dat"), "world");
        await File.WriteAllTextAsync(Path.Combine(paths.BackupDir(id), "backup.tar.gz"), "backup");

        AgentDataCleanup.DeleteServerData(paths, id);

        Assert.False(Directory.Exists(paths.ServerDir(id)));
        Assert.False(Directory.Exists(paths.BackupDir(id)));
        Assert.True(Directory.Exists(paths.ServerDir(otherId)));
    }

    [Fact]
    public void Orphan_inventory_excludes_assigned_servers_and_delete_refuses_a_new_assignment()
    {
        var paths = new AgentPaths(_root);
        var orphanId = Guid.NewGuid();
        var activeId = Guid.NewGuid();
        Directory.CreateDirectory(paths.ServerDir(orphanId));
        Directory.CreateDirectory(paths.BackupDir(orphanId));
        Directory.CreateDirectory(paths.ServerDir(activeId));

        var listed = AgentDataCleanup.ListOrphanedServerData(paths, [activeId]);

        var orphan = Assert.Single(listed);
        Assert.Equal(orphanId, orphan.ServerId);
        Assert.Throws<InvalidOperationException>(() => AgentDataCleanup.DeleteOrphanedServerData(paths, activeId, [activeId]));
        AgentDataCleanup.DeleteOrphanedServerData(paths, orphanId, [activeId]);
        Assert.False(Directory.Exists(paths.ServerDir(orphanId)));
        Assert.False(Directory.Exists(paths.BackupDir(orphanId)));
        Assert.True(Directory.Exists(paths.ServerDir(activeId)));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

