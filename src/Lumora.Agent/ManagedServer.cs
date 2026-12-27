using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Lumora.Contracts;
using Lumora.Shared;

namespace Lumora.Agent;

/// <summary>
/// One game server on this machine: installs it, runs the Java process, keeps the console and the player list,
/// makes backups and gives the admin access to its text files. Long operations run in the background and are
/// serialized; their progress is visible in <see cref="Report"/>.
/// </summary>
public sealed class ManagedServer : IAsyncDisposable
{
    private const int ConsoleCapacity = 2000;
    private const long TestDirectoryLimitMb = TestServerLimits.DiskLimitMb;
    private const int TestDirectoryEntryLimit = 100_000;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(90);
    private static readonly SemaphoreSlim TestInstallLock = new(1, 1);

    private readonly AgentPaths _paths;
    private readonly Installer _installer;
    private readonly ILogger _logger;
    private readonly Action _changed;
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly LinkedList<string> _console = new();
    private readonly LinkedList<AgentOperationEventDto> _recentOperations = new();
    private readonly object _operationTraceLock = new();
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly HashSet<string> _players = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DateTimeOffset> _crashes = [];
    private readonly CancellationTokenSource _life = new();
    private int _testLeaseStopQueued;
    private int _testIdleStopQueued;
    private DateTimeOffset? _testIdleSince;

    private Process? _process;
    private LinuxTestCgroup? _testCgroup;
    private bool _stopRequested;
    private TaskCompletionSource? _saved;
    private TimeSpan _lastCpu;
    private DateTimeOffset _lastCpuAt;
    private double _cpu;
    private long _diskMb;
    private DateTimeOffset _diskAt;
    private int _diskScanActive;

    public ManagedServer(ManagedServerConfigDto config, AgentPaths paths, Installer installer, ILogger logger, Action changed)
    {
        Config = config;
        _paths = paths;
        _installer = installer;
        _logger = logger;
        _changed = changed;
        Directory.CreateDirectory(Dir);
        Marker = Installer.ReadMarker(Dir);
        State = Marker is null ? ManagedServerState.NotInstalled : ManagedServerState.Stopped;
    }

    public Guid Id => Config.ServerId;
    public ManagedServerConfigDto Config { get; private set; }
    public string Dir => _paths.ServerDir(Id);
    public InstallMarker? Marker { get; private set; }
    public ManagedServerState State { get; private set; }
    public string? Activity { get; private set; }
    public int? Progress { get; private set; }
    public string? LastError { get; private set; }
    public Guid? LastOperationId { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public bool IsRunning => _process is { HasExited: false };

    // ---------------- Reporting ----------------

    public ServerStatusReportDto Report()
    {
        List<string> players;
        lock (_players)
            players = _players.Order(StringComparer.OrdinalIgnoreCase).ToList();
        long memory = 0;
        if (_process is { HasExited: false } p)
        {
            try
            {
                p.Refresh();
                memory = p.WorkingSet64 / (1024 * 1024);
                var sampleTime = DateTimeOffset.UtcNow;
                var cpu = p.TotalProcessorTime;
                if (_lastCpuAt != default)
                {
                    var wall = (sampleTime - _lastCpuAt).TotalMilliseconds;
                    if (wall > 0)
                        _cpu = Math.Round(Math.Clamp((cpu - _lastCpu).TotalMilliseconds / wall / Environment.ProcessorCount * 100, 0, 100), 1);
                }
                _lastCpu = cpu;
                _lastCpuAt = sampleTime;
            }
            catch (InvalidOperationException) { }
        }
        else
            _cpu = 0;
        var diskCheckTime = DateTimeOffset.UtcNow;
        var diskScanInterval = Config.IsTestInstance ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);
        if (diskCheckTime - _diskAt > diskScanInterval && Interlocked.CompareExchange(ref _diskScanActive, 1, 0) == 0)
        {
            _diskAt = diskCheckTime;
            _ = Task.Run(() =>
            {
                try
                {
                    if (TryDirectorySizeMb(Dir, out var sizeMb, Config.IsTestInstance ? TestDirectoryEntryLimit : null))
                    {
                        _diskMb = sizeMb;
                        if (Config.IsTestInstance && IsRunning)
                        {
                            if (!TryAvailableDiskMb(Dir, out var freeMb))
                                StopForDiskLimit(null);
                            else if (sizeMb >= TestDirectoryLimitMb || freeMb < TestServerLimits.MinimumFreeDiskMb)
                                StopForDiskLimit(sizeMb, freeMb);
                        }
                    }
                    else if (Config.IsTestInstance && IsRunning)
                        StopForDiskLimit(null);
                }
                finally { Volatile.Write(ref _diskScanActive, 0); }
            });
        }
        AgentOperationEventDto[] operations;
        lock (_operationTraceLock)
            operations = _recentOperations.ToArray();
        return new ServerStatusReportDto(Id, State, Activity, Progress, Marker?.BuildId, Marker?.Revision, players, _cpu, memory, _diskMb, StartedAt, LastError, LastOperationId, operations);
    }

    /// <summary>Console lines produced since the last call (sent to the site in batches).</summary>
    public List<string> DrainConsole()
    {
        var lines = new List<string>();
        while (lines.Count < 500 && _pending.TryDequeue(out var l))
            lines.Add(l);
        return lines;
    }

    public string[] ConsoleSnapshot()
    {
        lock (_console)
            return _console.ToArray();
    }

    private void Log(string line)
    {
        lock (_console)
        {
            _console.AddLast(line);
            if (_console.Count > ConsoleCapacity)
                _console.RemoveFirst();
        }
        _pending.Enqueue(line);
    }

    private void Note(string text) => Log($"[Lumora] {text}");

    private void SetState(ManagedServerState state, string? activity = null, int? progress = null)
    {
        State = state;
        Activity = activity;
        Progress = progress;
        _changed();
    }

    // ---------------- Configuration ----------------

    public void ApplyConfig(ManagedServerConfigDto config)
    {
        var eulaChanged = config.EulaAccepted != Config.EulaAccepted;
        var leaseChanged = config.TestExpiresAt != Config.TestExpiresAt;
        Config = config;
        if (leaseChanged)
            Interlocked.Exchange(ref _testLeaseStopQueued, 0);
        if (eulaChanged && Marker is not null)
            WriteEula();
        if (Config.IsTestInstance)
        {
            WriteTestWhitelist();
            if (IsRunning)
                WriteLine("whitelist reload");
        }
        _changed();
    }

    /// <summary>The site publishes a newer revision than the installed one.</summary>
    public bool UpdateAvailable => Config.BuildId is not null && (Marker is null || Marker.BuildId != Config.BuildId || Marker.Revision < Config.BuildRevision);

    // ---------------- Lifecycle (background operations) ----------------

    /// <summary>Starts a background operation unless another one is running.</summary>
    private AgentResult Run(string name, Func<CancellationToken, Task> work, Guid? operationId = null)
    {
        if (!_op.Wait(0))
            return AgentResult.Fail("Сервер занят другой операцией, подождите.") with { OperationId = operationId };
        LastOperationId = operationId;
        LastError = null;
        RecordOperation(operationId, name, "accepted");
        _changed();
        _logger.LogInformation("Server operation {OperationId} {Operation} accepted for {ServerId}", operationId, name, Id);
        _ = Task.Run(async () =>
        {
            try
            {
                await work(_life.Token);
                RecordOperation(operationId, name, "completed");
                _logger.LogInformation("Server operation {OperationId} {Operation} completed for {ServerId}", operationId, name, Id);
            }
            catch (OperationCanceledException) when (_life.IsCancellationRequested)
            {
                RecordOperation(operationId, name, "cancelled");
                _logger.LogInformation("Server operation {OperationId} {Operation} cancelled for {ServerId}", operationId, name, Id);
            }
            catch (Exception e)
            {
                RecordOperation(operationId, name, "failed");
                LastError = e is AgentException ? e.Message : $"{name}: {e.Message}";
                Note($"Ошибка: {LastError}");
                _logger.LogWarning(e, "Server operation {OperationId} {Operation} failed for {ServerId}", operationId, name, Id);
                if (State is ManagedServerState.Installing or ManagedServerState.Starting && !IsRunning)
                    SetState(Marker is null ? ManagedServerState.NotInstalled : ManagedServerState.Stopped);
                else
                    _changed();
            }
            finally
            {
                _op.Release();
            }
        });
        return AgentResult.Success with { OperationId = operationId };
    }

    private void RecordOperation(Guid? operationId, string operation, string outcome)
    {
        if (operationId is null)
            return;
        var label = operation switch
        {
            var value when value.StartsWith("Установка", StringComparison.Ordinal) => "install",
            var value when value.StartsWith("Запуск", StringComparison.Ordinal) => "start",
            var value when value.StartsWith("Остановка", StringComparison.Ordinal) => "stop",
            var value when value.StartsWith("Перезапуск", StringComparison.Ordinal) => "restart",
            var value when value.StartsWith("Бэкап", StringComparison.Ordinal) => "backup",
            var value when value.StartsWith("Восстановление", StringComparison.Ordinal) => "restore",
            var value when value.StartsWith("Дисковый лимит", StringComparison.Ordinal) => "disk_limit_stop",
            _ => "other",
        };
        lock (_operationTraceLock)
        {
            _recentOperations.AddLast(new AgentOperationEventDto(DateTimeOffset.UtcNow, operationId, label, outcome));
            while (_recentOperations.Count > 20)
                _recentOperations.RemoveFirst();
        }
    }

    public AgentResult Install(Guid? operationId = null)
    {
        var lease = TestLeaseResult(operationId);
        if (!lease.Ok)
            return lease;
        return Run("Установка", async ct =>
        {
            var isTestInstance = Config.IsTestInstance;
            if (isTestInstance)
                await TestInstallLock.WaitAsync(ct);
            try
            {
                if (isTestInstance)
                    EnsureTestDiskCapacity();
                var wasRunning = IsRunning;
                if (wasRunning)
                    await StopCoreAsync(ct);
                SetState(ManagedServerState.Installing, "Установка", 0);
                Note("Установка и обновление сервера…");
                Marker = await _installer.InstallAsync(Id, Dir, (a, p) => SetState(ManagedServerState.Installing, a, p), Note, ct);
                WriteProperties();
                WriteEula();
                SetState(ManagedServerState.Stopped);
                if (wasRunning)
                    await StartCoreAsync(ct);
            }
            finally
            {
                if (isTestInstance)
                    TestInstallLock.Release();
            }
        }, operationId);
    }

    public AgentResult Start(Guid? operationId = null)
    {
        var lease = TestLeaseResult(operationId);
        if (!lease.Ok)
            return lease;
        if (IsRunning)
            return AgentResult.Fail("Сервер уже запущен.");
        if (Marker is null)
            return AgentResult.Fail("Сервер ещё не установлен: нажмите «Установить».");
        if (!Config.EulaAccepted)
            return AgentResult.Fail("Сначала примите EULA Minecraft в настройках сервера.");
        return Run("Запуск", StartCoreAsync, operationId);
    }

    public AgentResult Stop(Guid? operationId = null) => IsRunning ? Run("Остановка", StopCoreAsync, operationId) : AgentResult.Fail("Сервер не запущен.") with { OperationId = operationId };

    public AgentResult Restart(Guid? operationId = null)
    {
        var lease = TestLeaseResult(operationId);
        if (!lease.Ok)
            return lease;
        return Marker is null
            ? AgentResult.Fail("Сервер ещё не установлен.") with { OperationId = operationId }
            : Run("Перезапуск", async ct =>
        {
            if (IsRunning)
                await StopCoreAsync(ct);
            await StartCoreAsync(ct);
        }, operationId);
    }

    public bool EnforceTestLease()
    {
        var config = Config;
        if (!config.IsTestInstance)
            return false;
        var expiresAt = config.TestExpiresAt;
        if (expiresAt is { } deadline && DateTimeOffset.UtcNow < deadline)
            return false;

        if (!IsRunning || Interlocked.CompareExchange(ref _testLeaseStopQueued, 1, 0) != 0)
            return true;

        Note(expiresAt is { } expired
            ? $"Срок аренды тестового сервера истёк {expired.ToLocalTime():dd.MM.yyyy HH:mm}; останавливаю его."
            : "У тестового сервера не задан срок аренды; останавливаю его до обновления конфигурации.");
        var result = Stop(Guid.NewGuid());
        if (!result.Ok)
        {
            Interlocked.Exchange(ref _testLeaseStopQueued, 0);
            _logger.LogWarning("Could not stop test server {ServerId} with an expired or missing lease: {Reason}", Id, result.Error);
        }
        else
            _logger.LogInformation("Stopping test server {ServerId} because its lease is expired or missing ({ExpiresAt})", Id, expiresAt);
        return true;
    }

    public bool EnforceTestIdleTimeout(DateTimeOffset now)
    {
        if (!Config.IsTestInstance || !IsRunning)
            return false;

        DateTimeOffset idleSince;
        lock (_players)
        {
            if (!IdleTimeoutElapsed(_players.Count, _testIdleSince, now))
                return false;
            if (Interlocked.CompareExchange(ref _testIdleStopQueued, 1, 0) != 0)
                return true;
            idleSince = _testIdleSince!.Value;
        }

        Note($"Тестовый сервер простаивал {TestServerLimits.IdleStopMinutes} минут без игроков; штатно останавливаю, мир и файлы сохраняются.");
        var result = Run("Остановка простаивающего тестового сервера", async ct =>
        {
            lock (_players)
            {
                if (_testIdleSince != idleSince
                    || !IdleTimeoutElapsed(_players.Count, _testIdleSince, DateTimeOffset.UtcNow))
                {
                    Interlocked.Exchange(ref _testIdleStopQueued, 0);
                    return;
                }
            }
            try { await StopCoreAsync(ct); }
            finally
            {
                if (IsRunning)
                    Interlocked.Exchange(ref _testIdleStopQueued, 0);
            }
        }, Guid.NewGuid());
        if (!result.Ok)
        {
            Interlocked.Exchange(ref _testIdleStopQueued, 0);
            _logger.LogWarning("Could not stop idle test server {ServerId}: {Reason}", Id, result.Error);
        }
        else
            _logger.LogInformation("Stopping test server {ServerId} after {IdleMinutes} minutes without players", Id, TestServerLimits.IdleStopMinutes);
        return true;
    }

    internal static bool IdleTimeoutElapsed(int playerCount, DateTimeOffset? idleSince, DateTimeOffset now) =>
        playerCount == 0 && idleSince is { } since
        && now - since >= TimeSpan.FromMinutes(TestServerLimits.IdleStopMinutes);

    private AgentResult TestLeaseResult(Guid? operationId)
    {
        var config = Config;
        var expiresAt = config.TestExpiresAt;
        if (config.IsTestInstance && expiresAt is null)
            return AgentResult.Fail("Для тестового сервера не задан срок аренды. Обновите конфигурацию через панель перед запуском или установкой.") with { OperationId = operationId };
        if (config.IsTestInstance && expiresAt is { } deadline && DateTimeOffset.UtcNow >= deadline)
            return AgentResult.Fail($"Срок тестового сервера истёк {deadline.ToLocalTime():dd.MM.yyyy HH:mm}. Продлите его в панели перед запуском или установкой.") with { OperationId = operationId };
        return AgentResult.Success with { OperationId = operationId };
    }

    public AgentResult Kill(Guid? operationId = null)
    {
        if (!IsRunning)
            return AgentResult.Fail("Сервер не запущен.") with { OperationId = operationId };
        _stopRequested = true;
        Note("Процесс остановлен принудительно.");
        try { _process!.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        _logger.LogWarning("Server operation {OperationId} forced stop for {ServerId}", operationId, Id);
        return AgentResult.Success with { OperationId = operationId };
    }

    public AgentResult SendCommand(string command)
    {
        var line = command.Replace("\r", "").Replace("\n", " ").Trim();
        if (line.Length == 0)
            return AgentResult.Fail("Пустая команда.");
        if (!IsRunning)
            return AgentResult.Fail("Сервер не запущен.");
        Log($"> {line}");
        WriteLine(line);
        return AgentResult.Success;
    }

    /// <summary>Called by the scheduler and on agent start.</summary>
    public async Task StartIfIdleAsync()
    {
        if (!IsRunning && Marker is not null && Config.EulaAccepted && State is not ManagedServerState.Installing)
            Start();
        await Task.CompletedTask;
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        var lease = TestLeaseResult(null);
        if (!lease.Ok)
            throw new AgentException(lease.Error!);
        if (Marker is null)
            throw new AgentException("Сервер не установлен.");
        if (!Config.EulaAccepted)
            throw new AgentException("EULA не принята.");
        if (Config.IsTestInstance)
        {
            if (!TryDirectorySizeMb(Dir, out var sizeMb, TestDirectoryEntryLimit))
                throw new AgentException("Не удалось проверить размер тестового каталога; запуск запрещён до успешной проверки диска.");
            if (sizeMb >= TestDirectoryLimitMb)
                throw new AgentException($"Тестовый каталог занимает {sizeMb} МБ и достиг лимита {TestDirectoryLimitMb} МБ. Удалите старые данные или пересоздайте тестовый сервер.");
            if (!TryAvailableDiskMb(Dir, out var freeMb))
                throw new AgentException("Не удалось проверить свободное место на томе тестового сервера; запуск запрещён.");
            if (freeMb < TestServerLimits.MinimumFreeDiskMb)
                throw new AgentException($"На томе тестового сервера осталось {freeMb} МБ; для безопасного запуска требуется минимум {TestServerLimits.MinimumFreeDiskMb} МБ.");
        }
        WriteProperties();
        WriteEula();
        var java = await _installer.EnsureJavaAsync(Marker.JavaMajorVersion, Note, ct);
        var leaseAfterJava = TestLeaseResult(null);
        if (!leaseAfterJava.Ok)
            throw new AgentException(leaseAfterJava.Error!);

        var testCgroup = Config.IsTestInstance ? LinuxTestCgroup.Create(Id, Config.MemoryMb,
            warning => Note(warning)) : null;
        var javaArguments = JvmArguments().ToArray();
        var psi = CreateProcessStartInfo(java, javaArguments, Config.IsTestInstance, Dir);

        lock (_players)
            _players.Clear();
        _stopRequested = false;
        SetState(ManagedServerState.Starting, "Запуск");
        Note(StartSummary(java, Config.MemoryMb, javaArguments.Length, Config.IsTestInstance));
        var process = new Process { StartInfo = psi };
        try
        {
            var leaseBeforeLaunch = TestLeaseResult(null);
            if (!leaseBeforeLaunch.Ok)
                throw new AgentException(leaseBeforeLaunch.Error!);
            if (!process.Start())
                throw new AgentException("Не удалось запустить Java.");
        }
        catch
        {
            testCgroup?.Dispose();
            process.Dispose();
            throw;
        }
        _process = process;
        _testCgroup = testCgroup;
        StartedAt = DateTimeOffset.UtcNow;
        _lastCpuAt = default;
        try
        {
            testCgroup?.AttachBeforeExec(process.Id, () =>
            {
                var leaseBeforeExec = TestLeaseResult(null);
                if (!leaseBeforeExec.Ok)
                    throw new AgentException(leaseBeforeExec.Error!);
                if (!Config.EulaAccepted)
                    throw new AgentException("EULA не принята.");
            });
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { process.WaitForExit(); } catch { }
            _process = null;
            _testCgroup = null;
            StartedAt = null;
            testCgroup?.Dispose();
            process.Dispose();
            throw;
        }
        process.OutputDataReceived += (_, e) => OnOutput(e.Data);
        process.ErrorDataReceived += (_, e) => OnOutput(e.Data);
        process.Exited += (_, _) => OnExited(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.EnableRaisingEvents = true;
        if (process.HasExited)
            OnExited(process);
    }

    internal IEnumerable<string> JvmArguments()
    {
        var memory = Math.Max(512, Config.MemoryMb);
        yield return $"-Xms{Math.Min(1024, memory)}M";
        yield return $"-Xmx{memory}M";
        yield return $"-javaagent:authlib-injector.jar={Marker!.YggdrasilUrl}";
        foreach (var arg in Config.JvmArguments)
            yield return arg;
        if (Marker.Loader == LoaderType.NeoForge)
            yield return "@" + Installer.NeoForgeArgsFile(Marker.LoaderVersion!).Replace('\\', '/');
        else
        {
            yield return "-jar";
            yield return "server.jar";
        }
        yield return "nogui";
    }

    internal static ProcessStartInfo CreateProcessStartInfo(
        string javaPath, IReadOnlyList<string> javaArguments, bool isTestInstance, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(isTestInstance ? "/bin/sh" : javaPath)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (isTestInstance)
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("kill -STOP \"$$\"; exec \"$@\"");
            startInfo.ArgumentList.Add("lumora-test-launch");
            startInfo.ArgumentList.Add(javaPath);
        }
        foreach (var argument in javaArguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    internal static string StartSummary(string javaPath, int memoryMb, int argumentCount, bool isTestInstance) =>
        $"Запуск Java ({Path.GetFileName(javaPath)}): heap до {Math.Max(512, memoryMb)} МБ; JVM-аргументов: {argumentCount}; "
        + (isTestInstance ? "тестовый профиль с ограничениями ресурсов." : "производственный профиль.");

    private async Task StopCoreAsync(CancellationToken ct)
    {
        var process = _process;
        if (process is null || process.HasExited)
            return;
        _stopRequested = true;
        SetState(ManagedServerState.Stopping, "Остановка");
        Note("Сохраняю мир и останавливаю сервер…");
        WriteLine("stop");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StopTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Note("Сервер не остановился за 90 секунд — завершаю процесс.");
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private void OnOutput(string? data)
    {
        if (data is null)
            return;
        var line = LogParser.Clean(data);
        Log(line);
        if (State == ManagedServerState.Starting && LogParser.IsReady(line))
        {
            lock (_players)
                _testIdleSince = _players.Count == 0 ? DateTimeOffset.UtcNow : null;
            SetState(ManagedServerState.Running);
            Note("Сервер готов принимать игроков.");
        }
        else if (LogParser.JoinedPlayer(line) is { } joined)
        {
            lock (_players)
            {
                _players.Add(joined);
                _testIdleSince = null;
            }
            _changed();
        }
        else if (LogParser.LeftPlayer(line) is { } left)
        {
            lock (_players)
            {
                _players.Remove(left);
                if (_players.Count == 0)
                    _testIdleSince = DateTimeOffset.UtcNow;
            }
            _changed();
        }
        else if (LogParser.IsSaved(line))
            _saved?.TrySetResult();
    }

    private void OnExited(Process process)
    {
        int code;
        try { code = process.ExitCode; }
        catch (InvalidOperationException) { code = -1; }
        if (!ReferenceEquals(process, _process))
            return;
        _process = null;
        _testCgroup?.Dispose();
        _testCgroup = null;
        StartedAt = null;
        lock (_players)
        {
            _players.Clear();
            _testIdleSince = null;
        }
        Interlocked.Exchange(ref _testIdleStopQueued, 0);
        if (_stopRequested || _life.IsCancellationRequested)
        {
            Note($"Сервер остановлен (код {code}).");
            SetState(ManagedServerState.Stopped);
            return;
        }

        LastError = $"Сервер упал (код выхода {code}). Смотрите консоль и crash-reports.";
        Note(LastError);
        SetState(ManagedServerState.Crashed);
        var now = DateTimeOffset.UtcNow;
        _crashes.RemoveAll(t => now - t > TimeSpan.FromMinutes(10));
        _crashes.Add(now);
        if (!Config.AutoRestart)
            return;
        if (_crashes.Count > 3)
        {
            Note("Сервер падает слишком часто — автоперезапуск отключён до ручного запуска.");
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _life.Token);
            if (!IsRunning && State == ManagedServerState.Crashed)
            {
                Note("Автоперезапуск после падения…");
                Start();
            }
        });
    }

    private void WriteLine(string line)
    {
        try
        {
            _process?.StandardInput.WriteLine(line);
            _process?.StandardInput.Flush();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            _logger.LogDebug(e, "Could not write to the server console");
        }
    }

    // ---------------- Files written by the agent ----------------

    private void WriteProperties()
    {
        var path = Path.Combine(Dir, "server.properties");
        var isNew = !File.Exists(path);
        var props = ServerPropertiesFile.Load(path);
        if (isNew)
        {
            props.Set("motd", Config.Name);
            props.Set("max-players", "20");
            props.Set("view-distance", "10");
            props.Set("simulation-distance", "10");
            props.Set("prevent-proxy-connections", "false");
        }
        foreach (var (k, v) in Config.Properties)
            props.Set(k, v);
        if (Config.IsTestInstance)
        {
            props.Set("white-list", "true");
            props.Set("enforce-whitelist", "true");
            WriteTestWhitelist();
        }
        // Lumora needs these: players are checked by the site through authlib-injector.
        props.Set("server-port", Config.Port.ToString());
        props.Set("online-mode", "true");
        props.Set("enforce-secure-profile", "false");
        props.Save(path);
    }

    private void WriteTestWhitelist()
    {
        var entries = (Config.TestWhitelist ?? [])
            .Select(player => new { uuid = player.ProfileId.ToString("D"), name = player.Name })
            .ToArray();
        File.WriteAllText(Path.Combine(Dir, "whitelist.json"), JsonSerializer.Serialize(entries));
    }

    private void WriteEula() =>
        File.WriteAllText(Path.Combine(Dir, "eula.txt"),
            $"# Accepted on the Lumora site by an administrator: https://aka.ms/MinecraftEULA\neula={(Config.EulaAccepted ? "true" : "false")}\n");

    // ---------------- Files for the admin ----------------

    public ServerFileListDto ListFiles(string? path)
    {
        var full = PathGuard.Resolve(Dir, path);
        if (full is null || !Directory.Exists(full))
            return new ServerFileListDto(false, "Папка не найдена.", path ?? "", []);
        var entries = new DirectoryInfo(full).EnumerateFileSystemInfos()
            .Where(i => !i.Name.StartsWith(".lumora", StringComparison.OrdinalIgnoreCase) && i.LinkTarget is null)
            .Select(i => new ServerFileEntryDto(i.Name, i is DirectoryInfo, i is FileInfo f ? f.Length : 0, i.LastWriteTimeUtc,
                i is FileInfo fi && PathGuard.IsReadable(fi.Name) && fi.Length <= PathGuard.MaxReadBytes))
            .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(1000).ToList();
        return new ServerFileListDto(true, null, Normalize(path), entries);
    }

    public ServerFileContentDto ReadFile(string path)
    {
        var full = PathGuard.Resolve(Dir, path);
        if (full is null || !File.Exists(full))
            return new ServerFileContentDto(false, "Файл не найден.", path, null, true);
        if (!PathGuard.IsReadable(full))
            return new ServerFileContentDto(false, "Этот тип файлов нельзя открыть в браузере.", path, null, true);
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > PathGuard.MaxReadBytes
            || !TryReadBoundedText(stream, checked((int)PathGuard.MaxReadBytes), out var content))
            return new ServerFileContentDto(false, "Файл больше 1 МБ.", path, null, true);
        return new ServerFileContentDto(true, null, Normalize(path), content, !PathGuard.IsEditable(full));
    }

    internal static bool TryReadBoundedText(Stream stream, int maxBytes, out string content)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var buffer = new byte[checked(maxBytes + 1)];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = stream.Read(buffer, length, buffer.Length - length);
            if (read == 0)
                break;
            length += read;
        }

        if (length > maxBytes)
        {
            content = string.Empty;
            return false;
        }

        using var bounded = new MemoryStream(buffer, 0, length, writable: false);
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        content = reader.ReadToEnd();
        return true;
    }

    public AgentResult WriteFile(string path, string content)
    {
        var full = PathGuard.Resolve(Dir, path);
        if (full is null || Directory.Exists(full))
            return AgentResult.Fail("Недопустимый путь.");
        if (!PathGuard.IsEditable(full))
            return AgentResult.Fail("Можно сохранять только текстовые настройки (.properties, .json, .toml, .txt, .cfg, .yml…).");
        if (Encoding.UTF8.GetByteCount(content) > PathGuard.MaxWriteBytes)
            return AgentResult.Fail("Файл больше 512 КБ.");
        if (!Directory.Exists(Path.GetDirectoryName(full)))
            return AgentResult.Fail("Папка не существует.");
        var tmp = full + ".lumora-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, full, overwrite: true);
            Note($"Файл {Normalize(path)} изменён на сайте.");
            return AgentResult.Success;
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    private static string Normalize(string? path) => (path ?? "").Replace('\\', '/').Trim('/');

    // ---------------- Backups ----------------

    private string BackupDir => _paths.BackupDir(Id);

    public IReadOnlyList<BackupDto> ListBackups()
    {
        if (!Directory.Exists(BackupDir))
            return [];
        return new DirectoryInfo(BackupDir).EnumerateFiles("*.tar.gz")
            .OrderByDescending(f => f.Name, StringComparer.Ordinal)
            .Select(f => new BackupDto(f.Name, f.Length, f.CreationTimeUtc)).ToList();
    }

    public AgentResult CreateBackup(string reason = "вручную") => Run("Бэкап", ct => BackupCoreAsync(reason, ct));

    /// <summary>Deletes only this server's configured world while the server is stopped.</summary>
    public AgentResult DeleteWorld()
    {
        if (!_op.Wait(0))
            return AgentResult.Fail("Сервер занят другой операцией, подождите.");
        try
        {
            if (IsRunning)
                return AgentResult.Fail("Сначала штатно остановите сервер, чтобы сохранить мир.");

            var configuredName = ServerPropertiesFile.Load(Path.Combine(Dir, "server.properties")).Get("level-name");
            var worldName = string.IsNullOrWhiteSpace(configuredName) ? "world" : configuredName.Trim();
            var worldPath = PathGuard.Resolve(Dir, worldName);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (worldPath is null || string.Equals(worldPath, Path.GetFullPath(Dir), comparison))
                return AgentResult.Fail("Путь мира небезопасен; файлы не удалены.");
            if (!Directory.Exists(worldPath))
                return AgentResult.Fail("Каталог мира не найден; файлы не удалены.");

            Directory.Delete(worldPath, recursive: true);
            return AgentResult.Success;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return AgentResult.Fail($"Не удалось удалить каталог мира: {e.Message}");
        }
        finally
        {
            _op.Release();
        }
    }

    private string WorldName => ServerPropertiesFile.Load(Path.Combine(Dir, "server.properties")).Get("level-name") is { Length: > 0 } n
        && PathGuard.Resolve(Dir, n) is not null ? n : "world";

    private async Task BackupCoreAsync(string reason, CancellationToken ct)
    {
        var world = Path.Combine(Dir, WorldName);
        if (!Directory.Exists(world))
            throw new AgentException("Мира ещё нет — запустите сервер хотя бы раз.");
        var previous = (State, Activity);
        Activity = "Бэкап мира";
        _changed();
        var running = IsRunning;
        try
        {
            if (running)
            {
                WriteLine("save-off");
                _saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                WriteLine("save-all flush");
                try { await _saved.Task.WaitAsync(TimeSpan.FromMinutes(2), ct); }
                catch (TimeoutException) { Note("Сервер не подтвердил сохранение за 2 минуты — делаю бэкап как есть."); }
            }
            Directory.CreateDirectory(BackupDir);
            var name = $"{DateTime.Now:yyyyMMdd-HHmmss}-{WorldName}.tar.gz";
            var target = Path.Combine(BackupDir, name);
            var tmp = target + ".tmp";
            await using (var file = File.Create(tmp))
            await using (var gz = new GZipStream(file, CompressionLevel.Fastest))
            await using (var tar = new TarWriter(gz, TarEntryFormat.Pax))
            {
                foreach (var path in Directory.EnumerateFiles(world, "*", SearchOption.AllDirectories))
                {
                    if (Path.GetFileName(path) == "session.lock")
                        continue;
                    var entryName = Path.GetRelativePath(Dir, path).Replace('\\', '/');
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName) { DataStream = input };
                    await tar.WriteEntryAsync(entry, ct);
                }
            }
            File.Move(tmp, target);
            Note($"Бэкап {name} ({reason}) готов: {new FileInfo(target).Length / (1024 * 1024)} МБ.");
            Prune();
        }
        finally
        {
            if (running && IsRunning)
                WriteLine("save-on");
            _saved = null;
            if (State == previous.State)
                Activity = previous.Activity;
            _changed();
        }
    }

    private void Prune()
    {
        var keep = Math.Max(1, Config.BackupsToKeep);
        foreach (var old in ListBackups().Skip(keep))
        {
            File.Delete(Path.Combine(BackupDir, old.Name));
            Note($"Удалён старый бэкап {old.Name}.");
        }
    }

    public AgentResult RestoreBackup(string name)
    {
        var file = BackupPath(name);
        if (file is null)
            return AgentResult.Fail("Бэкап не найден.");
        if (IsRunning)
            return AgentResult.Fail("Остановите сервер перед восстановлением.");
        return Run("Восстановление", async ct =>
        {
            Activity = "Восстановление мира";
            _changed();
            var tmp = Path.Combine(Dir, ".lumora", "restore");
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            await using (var input = File.OpenRead(file))
            await using (var gz = new GZipStream(input, CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(gz, tmp, overwriteFiles: true, ct);
            foreach (var restored in Directory.EnumerateDirectories(tmp))
            {
                var target = Path.Combine(Dir, Path.GetFileName(restored));
                if (Directory.Exists(target))
                    Directory.Delete(target, true);
                Directory.Move(restored, target);
            }
            Directory.Delete(tmp, true);
            Activity = null;
            Note($"Мир восстановлен из {name}.");
            _changed();
        });
    }

    public AgentResult DeleteBackup(string name)
    {
        var file = BackupPath(name);
        if (file is null)
            return AgentResult.Fail("Бэкап не найден.");
        File.Delete(file);
        Note($"Бэкап {name} удалён.");
        return AgentResult.Success;
    }

    private string? BackupPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\']) >= 0 || name.Contains("..") || !name.EndsWith(".tar.gz", StringComparison.Ordinal))
            return null;
        var path = Path.Combine(BackupDir, name);
        return File.Exists(path) ? path : null;
    }

    // ---------------- Shutdown ----------------

    /// <summary>Stops the game properly when the agent shuts down or the server is taken away from this machine.</summary>
    public async Task ShutdownAsync()
    {
        // Interrupt long installs/backups first so they release the operation gate and
        // the Minecraft process can then receive its normal save-and-stop command.
        await _life.CancelAsync();
        await _op.WaitAsync();
        try
        {
            if (IsRunning)
                await StopCoreAsync(CancellationToken.None);
        }
        finally
        {
            _op.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
        await _life.CancelAsync();
        _life.Dispose();
    }

    internal static bool TryDirectorySizeMb(string dir, out long sizeMb, int? maxEntries = null)
    {
        try
        {
            if (PathGuard.Resolve(dir, "") is null)
            {
                sizeMb = 0;
                return false;
            }
            if (maxEntries is < 1)
                throw new ArgumentOutOfRangeException(nameof(maxEntries));
            long bytes = 0;
            var entries = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            };
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
            {
                if (maxEntries is { } limit && ++entries > limit)
                {
                    sizeMb = 0;
                    return false;
                }
                if (entry is FileInfo file)
                    bytes = checked(bytes + file.Length);
            }
            sizeMb = bytes / (1024 * 1024);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OverflowException)
        {
            sizeMb = 0;
            return false;
        }
    }

    private static bool TryAvailableDiskMb(string dir, out long freeMb)
    {
        try
        {
            if (PathGuard.Resolve(dir, "") is null)
            {
                freeMb = 0;
                return false;
            }
            var fullPath = Path.GetFullPath(dir);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var separator = Path.DirectorySeparatorChar;
            var drive = DriveInfo.GetDrives()
                .Where(candidate =>
                {
                    var name = Path.GetFullPath(candidate.Name).TrimEnd(separator);
                    return fullPath.Equals(name, comparison) || fullPath.StartsWith(name + separator, comparison);
                })
                .OrderByDescending(candidate => candidate.Name.Length)
                .FirstOrDefault(candidate => candidate.IsReady);
            if (drive is null)
            {
                freeMb = 0;
                return false;
            }
            freeMb = drive.AvailableFreeSpace / (1024 * 1024);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            freeMb = 0;
            return false;
        }
    }

    private void EnsureTestDiskCapacity()
    {
        if (!TryDirectorySizeMb(Dir, out var sizeMb, TestDirectoryEntryLimit) || !TryAvailableDiskMb(Dir, out var freeMb))
            throw new AgentException("Не удалось проверить место на диске тестового сервера; установка запрещена.");
        var remainingInstanceBudget = Math.Max(0, TestDirectoryLimitMb - sizeMb);
        var requiredFreeMb = remainingInstanceBudget + TestServerLimits.MinimumFreeDiskMb;
        if (freeMb < requiredFreeMb)
            throw new AgentException($"Недостаточно свободного места для безопасной установки тестового сервера: доступно {freeMb} МБ, нужно не менее {requiredFreeMb} МБ (до лимита каталога {TestDirectoryLimitMb} МБ плюс резерв {TestServerLimits.MinimumFreeDiskMb} МБ).");
    }

    private void StopForDiskLimit(long? sizeMb)
    {
        var detail = sizeMb is { } size
            ? $"Дисковый предел тестового сервера достигнут: {size} МБ из {TestDirectoryLimitMb} МБ. Сервер остановлен штатно."
            : "Не удалось проверить размер тестового каталога или свободное место тома; сервер остановлен для защиты диска.";
        var result = Run("Дисковый лимит тестового сервера", async ct =>
        {
            if (!IsRunning) return;
            LastError = detail;
            Note(detail);
            await StopCoreAsync(ct);
            _changed();
        });
        if (!result.Ok)
            _logger.LogWarning("Test server disk guard deferred for {ServerId}: {Reason}", Id, result.Error);
    }

    private void StopForDiskLimit(long sizeMb, long freeMb)
    {
        if (sizeMb < TestDirectoryLimitMb)
        {
            var detail = $"На томе тестового сервера осталось {freeMb} МБ; свободный резерв должен быть не меньше {TestServerLimits.MinimumFreeDiskMb} МБ. Сервер остановлен штатно.";
            var result = Run("Резерв свободного места тестового сервера", async ct =>
            {
                if (!IsRunning) return;
                LastError = detail;
                Note(detail);
                await StopCoreAsync(ct);
                _changed();
            });
            if (!result.Ok)
                _logger.LogWarning("Test server disk reserve stop deferred for {ServerId}: {Reason}", Id, result.Error);
            return;
        }
        StopForDiskLimit(sizeMb);
    }
}

