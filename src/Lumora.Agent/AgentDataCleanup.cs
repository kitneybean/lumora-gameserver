using Lumora.Contracts;

namespace Lumora.Agent;

/// <summary>Deletes only the data directories owned by one server ID inside agent storage.</summary>
internal static class AgentDataCleanup
{
    public static IReadOnlyList<OrphanedServerDataDto> ListOrphanedServerData(AgentPaths paths, IEnumerable<Guid> activeServerIds)
    {
        var active = activeServerIds.ToHashSet();
        var ids = ReadServerFolderIds(paths.Servers).Union(ReadServerFolderIds(paths.Backups))
            .Where(id => !active.Contains(id)).Order().Take(500);
        return ids.Select(id => new OrphanedServerDataDto(id,
                DirectorySizeMb(paths.ServerDir(id)), DirectorySizeMb(paths.BackupDir(id))))
            .ToArray();
    }

    public static void DeleteServerData(AgentPaths paths, Guid id)
    {
        DeleteOwnedDirectory(paths.Servers, id);
        DeleteOwnedDirectory(paths.Backups, id);
    }

    public static void DeleteOrphanedServerData(AgentPaths paths, Guid id, IEnumerable<Guid> activeServerIds)
    {
        if (activeServerIds.Contains(id))
            throw new InvalidOperationException("Этот каталог уже назначен серверу в панели; очистка отменена.");
        DeleteServerData(paths, id);
    }

    private static IEnumerable<Guid> ReadServerFolderIds(string root)
    {
        if (!Directory.Exists(root))
            yield break;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                continue;
            if (Guid.TryParseExact(Path.GetFileName(directory), "N", out var id))
                yield return id;
        }
    }

    private static long? DirectorySizeMb(string path) =>
        Directory.Exists(path) && ManagedServer.TryDirectorySizeMb(path, out var sizeMb, maxEntries: 100_000) ? sizeMb : null;

    private static void DeleteOwnedDirectory(string root, Guid id)
    {
        var target = PathGuard.Resolve(root, id.ToString("N"));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (target is null || string.Equals(target, Path.GetFullPath(root), comparison))
            throw new IOException("Отказано в очистке: каталог сервера выходит за пределы хранилища агента.");
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
    }
}

