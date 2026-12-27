using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Lumora.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Lumora.Agent;

/// <summary>
/// Keeps the connection to the site, runs the servers it is told to run, sends status, console and heartbeats,
/// and fires scheduled restarts and backups.
/// </summary>
public sealed class AgentWorker(AgentConfig config, AgentPaths paths, ILoggerFactory loggers) : BackgroundService
{
    private readonly ILogger _log = loggers.CreateLogger("Lumora.Agent");
    private readonly ConcurrentDictionary<Guid, ManagedServer> _servers = new();
    private readonly ConcurrentDictionary<Guid, byte> _dirty = new();
    private readonly object _dataGate = new();
    private readonly HashSet<Guid> _removing = [];
    private SiteClient _site = null!;
    private Installer _installer = null!;
    private HubConnection _hub = null!;
    private bool _autoStartDone;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(paths.Servers);
        _site = new SiteClient(config.Url, config.Key);
        _installer = new Installer(paths, _site, _log);
        _hub = new HubConnectionBuilder()
            .WithUrl(config.Url.TrimEnd('/') + "/agent/hub", o => o.AccessTokenProvider = () => Task.FromResult<string?>(config.Key))
            .WithAutomaticReconnect(new ForeverRetry())
            .Build();
        _hub.ServerTimeout = TimeSpan.FromSeconds(60);
        _hub.KeepAliveInterval = TimeSpan.FromSeconds(15);
        RegisterHandlers();
        _hub.Reconnected += async _ =>
        {
            _log.LogInformation("Reconnected to {Url}", config.Url);
            await HelloAsync(stoppingToken);
        };

        _ = Task.Run(() => LoopAsync(TimeSpan.FromMilliseconds(300), FlushAsync, stoppingToken), stoppingToken);
        _ = Task.Run(() => LoopAsync(TimeSpan.FromSeconds(10), HeartbeatAsync, stoppingToken), stoppingToken);
        _ = Task.Run(() => SchedulerAsync(stoppingToken), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            if (_hub.State == HubConnectionState.Disconnected)
            {
                try
                {
                    await _hub.StartAsync(stoppingToken);
                    _log.LogInformation("Connected to {Url} as agent {Name}", config.Url, config.Name);
                    await HelloAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    _log.LogWarning("Cannot connect to {Url}: {Message}", config.Url, e.Message);
                    if (e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized })
                        _log.LogError("The site does not accept this agent key: the agent was revoked or deleted. Register it again.");
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _log.LogInformation("Stopping game servers…");
        await base.StopAsync(cancellationToken);
        if (_hub is not null)
            await _hub.DisposeAsync();
        await Task.WhenAll(_servers.Values.Select(s => s.ShutdownAsync()));
        await FlushAsync(CancellationToken.None);
    }

    private async Task HelloAsync(CancellationToken ct)
    {
        var configs = await _hub.InvokeAsync<List<ManagedServerConfigDto>>(AgentHubMethods.Hello, MachineInfo.Read(paths.Root), ct);
        await File.WriteAllTextAsync(Path.Combine(paths.Root, "agent-connected-version"), AgentInfo.Version, ct);
        var wanted = configs.Select(c => c.ServerId).ToHashSet();
        foreach (var c in configs)
            Apply(c);
        foreach (var id in _servers.Keys.Where(id => !wanted.Contains(id)).ToList())
            await RemoveAsync(id, false);
        if (!_autoStartDone)
        {
            _autoStartDone = true;
            foreach (var s in _servers.Values.Where(s => s.Config.AutoStart))
                await s.StartIfIdleAsync();
        }
        foreach (var id in _servers.Keys)
            _dirty[id] = 1;
    }

    private AgentResult Apply(ManagedServerConfigDto c)
    {
        lock (_dataGate)
        {
            if (_removing.Contains(c.ServerId))
                return AgentResult.Fail("Каталог сервера сейчас очищается; повторите назначение через несколько секунд.");
            if (_servers.TryGetValue(c.ServerId, out var existing))
                existing.ApplyConfig(c);
            else
            {
                var server = new ManagedServer(c, paths, _installer, _log, () => _dirty[c.ServerId] = 1);
                _servers[c.ServerId] = server;
                _log.LogInformation("Server {Name} ({Id}) assigned to this agent", c.Name, c.ServerId);
            }
            _dirty[c.ServerId] = 1;
        }
        return AgentResult.Success;
    }

    private async Task<AgentResult> RemoveAsync(Guid id, bool deleteFiles)
    {
        ManagedServer? server;
        lock (_dataGate)
        {
            if (!_removing.Add(id))
                return AgentResult.Fail("Каталог сервера уже обрабатывается другой операцией.");
            _servers.TryRemove(id, out server);
        }
        try
        {
            if (server is not null)
            {
                _log.LogInformation("Server {Id} is no longer assigned to this agent", id);
                await server.DisposeAsync();
            }
            if (deleteFiles)
                DeleteServerData(id);
            return AgentResult.Success;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return AgentResult.Fail($"Не удалось безопасно очистить каталог сервера: {e.Message}");
        }
        finally
        {
            lock (_dataGate)
                _removing.Remove(id);
        }
    }

    private void DeleteServerData(Guid id)
        => AgentDataCleanup.DeleteServerData(paths, id);

    private Guid[] SnapshotAssignedServerIds()
    {
        lock (_dataGate)
            return _servers.Keys.Concat(_removing).Distinct().ToArray();
    }

    private AgentResult DeleteOrphanedServerData(Guid id)
    {
        Guid[] assigned;
        lock (_dataGate)
        {
            assigned = _servers.Keys.ToArray();
            if (assigned.Contains(id) || !_removing.Add(id))
                return AgentResult.Fail("Каталог уже назначен серверу или обрабатывается; файлы не удалены.");
        }
        try
        {
            AgentDataCleanup.DeleteOrphanedServerData(paths, id, assigned);
            return AgentResult.Success;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return AgentResult.Fail(e.Message);
        }
        finally
        {
            lock (_dataGate)
                _removing.Remove(id);
        }
    }

    private void RegisterHandlers()
    {
        AgentResult With(Guid id, Func<ManagedServer, AgentResult> action) =>
            _servers.TryGetValue(id, out var s) ? Safe(() => action(s)) : AgentResult.Fail("Этот сервер не назначен агенту.");
        AgentResult WithOperation(Guid id, Guid operationId, Func<ManagedServer, Guid, AgentResult> action) =>
            _servers.TryGetValue(id, out var s)
                ? Safe(() => action(s, operationId)) with { OperationId = operationId }
                : AgentResult.Fail("Этот сервер не назначен агенту.") with { OperationId = operationId };

        _hub.On<ManagedServerConfigDto, AgentResult>(AgentMethods.ApplyConfig, c => Safe(() => Apply(c)));
        _hub.On<string, Task<AgentResult>>(AgentMethods.UpdateAgent, RequestUpdateAsync);
        _hub.On<AgentUpdateRequest, Task<AgentResult>>(AgentMethods.UpdateWindowsAgent, RequestWindowsUpdateAsync);
        _hub.On<Guid, bool, AgentResult>(AgentMethods.RemoveServer, (id, delete) => RemoveAsync(id, delete));
        _hub.On<Guid, AgentResult>(AgentMethods.DeleteWorld, id => With(id, s => s.DeleteWorld()));
        _hub.On<IReadOnlyList<OrphanedServerDataDto>>(AgentMethods.ListOrphanedServerData,
            () => AgentDataCleanup.ListOrphanedServerData(paths, SnapshotAssignedServerIds()));
        _hub.On<Guid, AgentResult>(AgentMethods.DeleteOrphanedServerData, DeleteOrphanedServerData);
        _hub.On<Guid, AgentResult>(AgentMethods.Install, id => With(id, s => s.Install()));
        _hub.On<Guid, AgentResult>(AgentMethods.Start, id => With(id, s => s.Start()));
        _hub.On<Guid, AgentResult>(AgentMethods.Stop, id => With(id, s => s.Stop()));
        _hub.On<Guid, AgentResult>(AgentMethods.Restart, id => With(id, s => s.Restart()));
        _hub.On<Guid, AgentResult>(AgentMethods.Kill, id => With(id, s => s.Kill()));
        _hub.On<Guid, Guid, AgentResult>(AgentMethods.InstallWithOperation, (id, op) => WithOperation(id, op, (s, operationId) => s.Install(operationId)));
        _hub.On<Guid, Guid, AgentResult>(AgentMethods.StartWithOperation, (id, op) => WithOperation(id, op, (s, operationId) => s.Start(operationId)));
        _hub.On<Guid, Guid, AgentResult>(AgentMethods.StopWithOperation, (id, op) => WithOperation(id, op, (s, operationId) => s.Stop(operationId)));
        _hub.On<Guid, Guid, AgentResult>(AgentMethods.RestartWithOperation, (id, op) => WithOperation(id, op, (s, operationId) => s.Restart(operationId)));
        _hub.On<Guid, Guid, AgentResult>(AgentMethods.KillWithOperation, (id, op) => WithOperation(id, op, (s, operationId) => s.Kill(operationId)));
        _hub.On<Guid, string, AgentResult>(AgentMethods.SendCommand, (id, cmd) => With(id, s => s.SendCommand(cmd)));
        _hub.On<Guid, string[]>(AgentMethods.GetConsole, id => _servers.TryGetValue(id, out var s) ? s.ConsoleSnapshot() : []);
        _hub.On<Guid, string, ServerFileListDto>(AgentMethods.ListFiles, (id, path) =>
            _servers.TryGetValue(id, out var s) ? Try(() => s.ListFiles(path), e => new ServerFileListDto(false, e, path, []))
                : new ServerFileListDto(false, "Сервер не найден.", path, []));
        _hub.On<Guid, string, ServerFileContentDto>(AgentMethods.ReadFile, (id, path) =>
            _servers.TryGetValue(id, out var s) ? Try(() => s.ReadFile(path), e => new ServerFileContentDto(false, e, path, null, true))
                : new ServerFileContentDto(false, "Сервер не найден.", path, null, true));
        _hub.On<Guid, string, string, AgentResult>(AgentMethods.WriteFile, (id, path, content) => With(id, s => s.WriteFile(path, content)));
        _hub.On<Guid, BackupDto[]>(AgentMethods.ListBackups, id => _servers.TryGetValue(id, out var s) ? s.ListBackups().ToArray() : []);
        _hub.On<Guid, AgentResult>(AgentMethods.CreateBackup, id => With(id, s => s.CreateBackup()));
        _hub.On<Guid, string, AgentResult>(AgentMethods.RestoreBackup, (id, name) => With(id, s => s.RestoreBackup(name)));
        _hub.On<Guid, string, AgentResult>(AgentMethods.DeleteBackup, (id, name) => With(id, s => s.DeleteBackup(name)));
    }

    private async Task<AgentResult> RequestUpdateAsync(string version)
    {
        if (!OperatingSystem.IsLinux())
            return AgentResult.Fail("Удалённое обновление пока поддерживается только на Linux.");
        if (!LinuxAgentUpdaterProcess.IsValidVersion(version))
            return AgentResult.Fail("Некорректная версия релиза.");
        var service = LinuxAgentUpdaterProcess.CurrentServiceName();
        if (service is null)
            return AgentResult.Fail("Не удалось определить systemd-службу этого агента.");

        var sudo = File.Exists("/usr/bin/sudo") ? "/usr/bin/sudo" : "/bin/sudo";
        if (!File.Exists(sudo))
            return AgentResult.Fail("На машине не найден sudo.");
        var helper = "/usr/local/sbin/lumora-agent-updater";
        if (!File.Exists(helper))
            return AgentResult.Fail("Привилегированный updater не установлен. Выполните одноразовую миграцию агента от root.");

        try
        {
            var start = LinuxAgentUpdaterProcess.CreateStartInfo(sudo, helper, version, service);
            using var process = Process.Start(start);
            if (process is null)
                return AgentResult.Fail("Не удалось запустить updater.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var detail = (await stdout + await stderr).Trim();
            return process.ExitCode == 0
                ? AgentResult.Success
                : AgentResult.Fail(string.IsNullOrWhiteSpace(detail) ? "Updater отклонил запрос." : detail[..Math.Min(detail.Length, 500)]);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return AgentResult.Fail(e is OperationCanceledException ? "Updater не ответил за 15 секунд." : $"Не удалось выполнить updater: {e.Message}");
        }
    }

    private Task<AgentResult> RequestWindowsUpdateAsync(AgentUpdateRequest request)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult(AgentResult.Fail("Запрос Windows-updater получен на неподдерживаемой системе."));
        if (!LinuxAgentUpdaterProcess.IsValidVersion(request.Version))
            return Task.FromResult(AgentResult.Fail("Некорректная версия релиза."));
        if (!WindowsAgentUpdaterProcess.IsValidRepository(request.Repository))
            return Task.FromResult(AgentResult.Fail("Некорректный репозиторий релиза."));
        if (!WindowsServiceHelpers.IsWindowsService())
            return Task.FromResult(AgentResult.Fail("Windows-updater работает только для агента, установленного как служба LumoraAgent."));

        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
                return Task.FromResult(AgentResult.Fail("Не удалось определить исполняемый файл агента."));
            WindowsAgentUpdaterProcess.Queue(executable, request.Version, request.Repository);
            return Task.FromResult(AgentResult.Success);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.LogWarning(e, "Could not queue Windows Agent update");
            return Task.FromResult(AgentResult.Fail("Не удалось поставить Windows-updater в очередь. Проверьте права службы LumoraAgent."));
        }
    }

    private AgentResult Safe(Func<AgentResult> action) =>
        Try(action, e => AgentResult.Fail(e));

    private T Try<T>(Func<T> action, Func<string, T> onError)
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or AgentException or InvalidOperationException)
        {
            _log.LogWarning(e, "Command failed");
            return onError(e.Message);
        }
    }

    // ---------------- Loops ----------------

    private static async Task LoopAsync(TimeSpan every, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await body(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) { /* connection hiccups: the next round retries */ }
            try { await Task.Delay(every, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task FlushAsync(CancellationToken ct)
    {
        if (_hub?.State != HubConnectionState.Connected)
            return;
        foreach (var server in _servers.Values)
        {
            var lines = server.DrainConsole();
            if (lines.Count > 0)
                await _hub.SendAsync(AgentHubMethods.Console, new ConsoleLinesDto(server.Id, lines), ct);
        }
        foreach (var id in _dirty.Keys.ToList())
        {
            _dirty.TryRemove(id, out _);
            if (_servers.TryGetValue(id, out var s))
                await _hub.SendAsync(AgentHubMethods.Status, s.Report(), ct);
        }
    }

    private async Task HeartbeatAsync(CancellationToken ct)
    {
        if (_hub?.State != HubConnectionState.Connected)
            return;
        var (cpu, used) = MachineInfo.Usage();
        await _hub.SendAsync(AgentHubMethods.Heartbeat,
            new AgentHeartbeatDto(MachineInfo.Read(paths.Root), cpu, used, _servers.Values.Select(s => s.Report()).ToList()), ct);
    }

    private async Task SchedulerAsync(CancellationToken ct)
    {
        var last = DateTime.Now;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); }
            catch (OperationCanceledException) { break; }
            var now = DateTime.Now;
            foreach (var s in _servers.Values)
            {
                try
                {
                    if (s.EnforceTestLease())
                        continue;
                    if (s.EnforceTestIdleTimeout(DateTimeOffset.UtcNow))
                        continue;
                    foreach (var t in s.Config.BackupTimes)
                        if (Schedule.Crossed(t, TimeSpan.Zero, last, now))
                            s.CreateBackup("по расписанию");
                    if (!s.IsRunning)
                        continue;
                    foreach (var t in s.Config.RestartTimes)
                    {
                        if (Schedule.Crossed(t, TimeSpan.FromMinutes(-5), last, now))
                            s.SendCommand("say Перезапуск сервера через 5 минут.");
                        if (Schedule.Crossed(t, TimeSpan.FromMinutes(-1), last, now))
                            s.SendCommand("say Перезапуск сервера через 1 минуту.");
                        if (Schedule.Crossed(t, TimeSpan.Zero, last, now))
                            s.Restart();
                    }
                }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                {
                    _log.LogWarning(e, "Scheduled task failed for {Server}", s.Id);
                }
            }
            last = now;
        }
    }

    private sealed class ForeverRetry : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

        public TimeSpan? NextRetryDelay(RetryContext context) =>
            context.PreviousRetryCount < Delays.Length ? Delays[context.PreviousRetryCount] : TimeSpan.FromSeconds(30);
    }
}

/// <summary>Facts about this machine for the admin panel.</summary>
public static class MachineInfo
{
    public static AgentMachineDto Read(string dataPath)
    {
        long free = 0, total = 0;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dataPath))!);
            free = drive.AvailableFreeSpace / (1024 * 1024);
            total = drive.TotalSize / (1024 * 1024);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new AgentMachineDto(AgentInfo.Version, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            Environment.MachineName, Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024), free, total,
            ["operation-ids-v1"], OperatingSystem.IsLinux() ? LinuxAgentUpdaterProcess.CurrentServiceName() : null);
    }

    private static (long Idle, long Total)? _lastCpu;

    /// <summary>Machine CPU % and used memory (MB); Linux reads /proc, other systems report what .NET knows.</summary>
    public static (double Cpu, long UsedMb) Usage()
    {
        if (!OperatingSystem.IsLinux())
            return (0, 0);
        double cpu = 0;
        long used = 0;
        try
        {
            var parts = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
            var idle = parts[3] + (parts.Length > 4 ? parts[4] : 0);
            var total = parts.Sum();
            if (_lastCpu is { } prev && total > prev.Total)
                cpu = Math.Round(100.0 * (1 - (double)(idle - prev.Idle) / (total - prev.Total)), 1);
            _lastCpu = (idle, total);

            long memTotal = 0, available = 0;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:"))
                    memTotal = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
                else if (line.StartsWith("MemAvailable:"))
                    available = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
            }
            used = (memTotal - available) / 1024;
        }
        catch (Exception e) when (e is IOException or FormatException or InvalidOperationException or IndexOutOfRangeException) { }
        return (cpu, used);
    }
}

