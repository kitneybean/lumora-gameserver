using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Lumora.Agent;

internal static class WindowsAgentUpdaterProcess
{
    private const string ServiceName = "LumoraAgent";
    private const long MaxReleaseMetadataBytes = 4L * 1024 * 1024;
    private const long MaxWindowsArchiveBytes = 512L * 1024 * 1024;
    private const long MaxChecksumsBytes = 64L * 1024;
    private const long MaxAttestationBytes = 16L * 1024 * 1024;
    private const long MaxAgentExecutableBytes = 256L * 1024 * 1024;
    private const int MaxWindowsArchiveEntries = 20_000;
    private static readonly TimeSpan MaxReleaseMetadataDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxAssetDownloadDuration = TimeSpan.FromMinutes(10);
    private static readonly Regex VersionTag = new("^v[0-9]{1,6}\\.[0-9]{1,6}\\.[0-9]{1,6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Repository = new("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string DataRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LumoraAgent");

    public static bool IsValidVersion(string? value) => !string.IsNullOrWhiteSpace(value) && VersionTag.IsMatch(value);
    public static bool IsValidRepository(string? value) => !string.IsNullOrWhiteSpace(value) && Repository.IsMatch(value);

    public static void Queue(string executable, string version, string repository)
    {
        if (!IsValidVersion(version))
            throw new ArgumentException("Version must be a stable vMAJOR.MINOR.PATCH tag.", nameof(version));
        if (!IsValidRepository(repository))
            throw new ArgumentException("Repository must have the form owner/name.", nameof(repository));

        var updaterDirectory = Path.Combine(DataRoot, "updates");
        Directory.CreateDirectory(updaterDirectory);
        CleanupOldHelpers(updaterDirectory);
        var helper = Path.Combine(updaterDirectory, $"lumora-agent-updater-{Guid.NewGuid():N}.exe");
        File.Copy(executable, helper);

        try
        {
            var start = new ProcessStartInfo(helper)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = updaterDirectory,
            };
            start.ArgumentList.Add("apply-windows-update");
            start.ArgumentList.Add(version);
            start.ArgumentList.Add(repository);
            start.ArgumentList.Add(Path.GetFullPath(executable));
            if (Process.Start(start) is null)
                throw new InvalidOperationException("Updater process did not start.");
        }
        catch
        {
            File.Delete(helper);
            throw;
        }
    }

    public static async Task<int> ApplyAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 3 || !IsValidVersion(args[0]) || !IsValidRepository(args[1]))
            return 2;

        var version = args[0];
        var repository = args[1];
        var executable = Path.GetFullPath(args[2]);
        Directory.CreateDirectory(DataRoot);
        FileStream updateLock;
        try
        {
            updateLock = AcquireUpdateLock(Path.Combine(DataRoot, "update.lock"));
        }
        catch (IOException ex)
        {
            var busyLog = Path.Combine(DataRoot, $"update-{version}-busy-{Guid.NewGuid():N}.log");
            await File.WriteAllTextAsync(busyLog, $"Update was not started because another agent update holds the lock: {ex.Message}");
            return 1;
        }

        await using (updateLock)
        {
            var logPath = Path.Combine(DataRoot, $"update-{version}.log");
            await using var log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read));
            try
            {
                // Give SignalR time to return the accepted result before the service is stopped.
                await Task.Delay(TimeSpan.FromSeconds(3));
                await ApplyCoreAsync(version, repository, executable, log);
                await log.WriteLineAsync($"Updated Lumora Agent to {version}.");
                return 0;
            }
            catch (Exception e)
            {
                await log.WriteLineAsync($"Update failed: {e.Message}");
                return 1;
            }
        }
    }

    internal static FileStream AcquireUpdateLock(string path) =>
        new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    [SupportedOSPlatform("windows")]
    private static async Task ApplyCoreAsync(string version, string repository, string executable, StreamWriter log)
    {
        EnsureWindowsServiceUses(executable);
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new InvalidOperationException("Remote Windows updates currently require an x64 agent.");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var expectedExecutable = Path.GetFullPath(Path.Combine(programFiles, "LumoraAgent", "lumora-agent.exe"));
        if (!string.Equals(executable, expectedExecutable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Agent is not installed in the supported Program Files location.");

        var currentVersion = await ReadVersionAsync(executable);
        if (!Version.TryParse(currentVersion, out var installed) || !Version.TryParse(version[1..], out var requested) || requested <= installed)
            throw new InvalidOperationException("Update must target a newer stable agent version.");

        // Each request has its own linked timeout below. The HttpClient-wide default would
        // otherwise cut large assets off at three minutes before the ten-minute asset limit.
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LumoraAgentUpdater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var release = await GetLatestReleaseAsync(http, repository, CancellationToken.None);
        if (!string.Equals(release.Tag, version, StringComparison.Ordinal))
            throw new InvalidOperationException("Only the current latest stable release can be installed.");

        var asset = "lumora-agent-win-x64.zip";
        if (!release.Assets.Contains(asset) || !release.Assets.Contains(asset + ".attestation.jsonl") || !release.Assets.Contains("checksums.txt"))
            throw new InvalidOperationException("Release is missing the Windows package, checksum, or provenance bundle.");

        var temporaryDirectory = Path.Combine(DataRoot, "update-work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        var archivePath = Path.Combine(temporaryDirectory, asset);
        var checksumPath = Path.Combine(temporaryDirectory, "checksums.txt");
        var bundlePath = Path.Combine(temporaryDirectory, asset + ".attestation.jsonl");
        var baseUrl = $"https://github.com/{repository}/releases/download/{Uri.EscapeDataString(version)}";

        try
        {
            await DownloadAsync(http, $"{baseUrl}/{asset}", archivePath, MaxWindowsArchiveBytes, CancellationToken.None);
            await DownloadAsync(http, $"{baseUrl}/checksums.txt", checksumPath, MaxChecksumsBytes, CancellationToken.None);
            await DownloadAsync(http, $"{baseUrl}/{asset}.attestation.jsonl", bundlePath, MaxAttestationBytes, CancellationToken.None);
            await VerifyChecksumAsync(archivePath, checksumPath, asset);
            await VerifyAttestationAsync(archivePath, bundlePath, repository, version);

            var extractedExecutable = Path.Combine(temporaryDirectory, "lumora-agent.new.exe");
            await ExtractAgentExecutableAsync(archivePath, extractedExecutable);
            await log.WriteLineAsync($"Verified {asset} for {version}.");

            var backupDirectory = Path.Combine(DataRoot, "update-backups");
            Directory.CreateDirectory(backupDirectory);
            var backupPath = Path.Combine(backupDirectory, "lumora-agent.previous.exe");
            var localBackupPath = executable + ".rollback-" + Guid.NewGuid().ToString("N");
            var stagedPath = executable + ".new-" + Guid.NewGuid().ToString("N");
            var serviceStopAttempted = false;
            var executableReplaced = false;

            try
            {
                File.Copy(executable, backupPath, overwrite: true);
                File.Copy(extractedExecutable, stagedPath);
                serviceStopAttempted = true;
                await StopServiceAsync();
                File.Replace(stagedPath, executable, localBackupPath, ignoreMetadataErrors: true);
                executableReplaced = true;
                File.Delete(Path.Combine(DataRoot, "data", "agent-connected-version"));
                await StartServiceAsync();

                if (!await WaitForHealthAsync(version, TimeSpan.FromSeconds(120)))
                    throw new InvalidOperationException("Updated service did not reconnect at the requested version.");

                File.Delete(localBackupPath);
            }
            catch (Exception)
            {
                if (serviceStopAttempted)
                {
                    var rollbackCompleted = false;
                    try
                    {
                        await StopServiceIfRunningAsync();
                        if (executableReplaced && File.Exists(localBackupPath))
                        {
                            var failedPath = executable + ".failed-" + Guid.NewGuid().ToString("N");
                            File.Replace(localBackupPath, executable, failedPath, ignoreMetadataErrors: true);
                            File.Delete(failedPath);
                        }
                        rollbackCompleted = true;
                    }
                    catch (Exception rollbackError)
                    {
                        await TryWriteLogAsync(log, $"Rollback failed: {rollbackError.Message}");
                    }

                    try
                    {
                        await StartServiceAsync();
                        await TryWriteLogAsync(log, rollbackCompleted
                            ? "The previous agent binary is active and the service was restarted."
                            : "The service restart was attempted after rollback did not complete.");
                    }
                    catch (Exception restartError)
                    {
                        await TryWriteLogAsync(log, $"Service restart after update failure failed: {restartError.Message}");
                    }
                }
                throw;
            }
        }
        finally
        {
            try { Directory.Delete(temporaryDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task TryWriteLogAsync(StreamWriter log, string message)
    {
        try { await log.WriteLineAsync(message); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task<(string Tag, HashSet<string> Assets)> GetLatestReleaseAsync(HttpClient http, string repository, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(MaxReleaseMetadataDuration);
        using var response = await http.GetAsync($"https://api.github.com/repos/{repository}/releases/latest", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!IsApiOrigin(response.RequestMessage?.RequestUri))
            throw new InvalidOperationException("GitHub release metadata redirected outside api.github.com.");
        response.EnsureSuccessStatusCode();
        using var json = await SiteClient.ReadJsonLimitedAsync<JsonDocument>(response.Content, MaxReleaseMetadataBytes, timeout.Token)
            ?? throw new InvalidOperationException("GitHub returned an empty release response.");
        var root = json.RootElement;
        if (!root.TryGetProperty("draft", out var draft) || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || draft.GetBoolean()
            || !root.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || prerelease.GetBoolean())
            throw new InvalidOperationException("Only a published, stable GitHub release can update the Windows agent.");
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!IsValidVersion(tag))
            throw new InvalidOperationException("Latest GitHub release is not a stable version tag.");
        var assets = root.GetProperty("assets").EnumerateArray()
            .Select(asset => asset.GetProperty("name").GetString())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);
        return (tag, assets);
    }

    private static async Task DownloadAsync(HttpClient http, string url, string destination, long maxBytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(MaxAssetDownloadDuration);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!IsReleaseAssetOrigin(response.RequestMessage?.RequestUri))
                throw new InvalidOperationException("GitHub release asset redirected to an untrusted host.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
                throw new InvalidOperationException($"Release asset exceeds the allowed size of {maxBytes} bytes.");
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            await CopyLimitedAsync(source, target, maxBytes, timeout.Token);
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("GitHub release asset download failed.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("GitHub release asset download timed out.");
        }
    }

    internal static bool IsApiOrigin(Uri? uri) => uri is not null
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);

    internal static bool IsReleaseAssetOrigin(Uri? uri) => uri is not null
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    internal static async Task CopyLimitedAsync(Stream source, Stream target, long maxBytes, CancellationToken ct)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (read > maxBytes - copied)
                throw new InvalidOperationException($"Release asset exceeds the allowed size of {maxBytes} bytes.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
        }
    }

    private static async Task VerifyChecksumAsync(string archivePath, string checksumPath, string asset)
    {
        var line = (await File.ReadAllLinesAsync(checksumPath)).SingleOrDefault(value =>
            Regex.IsMatch(value, $"^[A-Fa-f0-9]{{64}}\\s+\\*?{Regex.Escape(asset)}$", RegexOptions.CultureInvariant));
        var expected = line is null ? "" : line[..64];
        await using var archive = File.OpenRead(archivePath);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(archive));
        if (expected.Length != 64 || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expected), Convert.FromHexString(actual)))
            throw new InvalidOperationException("Release checksum verification failed.");
    }

    private static async Task VerifyAttestationAsync(string archivePath, string bundlePath, string repository, string version)
    {
        var gh = FindOnPath("gh.exe") ?? FindOnPath("gh")
            ?? throw new InvalidOperationException("GitHub CLI (gh) with attestation support is required on the Windows host.");
        var start = new ProcessStartInfo(gh) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("attestation");
        start.ArgumentList.Add("verify");
        start.ArgumentList.Add(archivePath);
        start.ArgumentList.Add("--repo");
        start.ArgumentList.Add(repository);
        start.ArgumentList.Add("--bundle");
        start.ArgumentList.Add(bundlePath);
        start.ArgumentList.Add("--signer-workflow");
        start.ArgumentList.Add($"{repository}/.github/workflows/release.yml");
        start.ArgumentList.Add("--source-ref");
        start.ArgumentList.Add($"refs/tags/{version}");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start GitHub CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Release provenance verification failed: " + (await stderr).Trim());
        _ = await stdout;
    }

    private static async Task ExtractAgentExecutableAsync(string archivePath, string outputPath)
    {
        await using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxWindowsArchiveEntries)
            throw new InvalidOperationException("Windows release archive contains too many entries.");
        var executableEntries = archive.Entries.Where(entry => string.Equals(entry.FullName, "lumora-agent.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (executableEntries.Length != 1 || executableEntries[0].Length <= 0 || executableEntries[0].Length > MaxAgentExecutableBytes)
            throw new InvalidOperationException("Windows release archive must contain one lumora-agent.exe.");
        await using var entry = executableEntries[0].Open();
        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await CopyLimitedAsync(entry, output, MaxAgentExecutableBytes, CancellationToken.None);
    }

    private static async Task<string> ReadVersionAsync(string executable)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("version");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not read the installed agent version.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Could not read the installed agent version.");
        return output.Trim().TrimStart('v', 'V');
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureWindowsServiceUses(string executable)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
        var imagePath = key?.GetValue("ImagePath") as string
            ?? throw new InvalidOperationException("LumoraAgent Windows service is not installed.");
        var match = Regex.Match(Environment.ExpandEnvironmentVariables(imagePath), "^\\\"(?<path>[^\\\"]+\\.exe)\\\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !string.Equals(Path.GetFullPath(match.Groups["path"].Value), executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("LumoraAgent service executable does not match the running agent.");
    }

    private static async Task StopServiceAsync()
    {
        var state = await ServiceStateAsync();
        if (state != 1)
        {
            await RunScAsync("stop", ServiceName);
            var timeout = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(180);
            while (DateTimeOffset.UtcNow < timeout)
            {
                if (await ServiceStateAsync() == 1)
                    return;
                await Task.Delay(500);
            }
            throw new TimeoutException("LumoraAgent service did not stop within 180 seconds.");
        }
    }

    private static async Task StopServiceIfRunningAsync()
    {
        if (await ServiceStateAsync() != 1)
        {
            try { await RunScAsync("stop", ServiceName); }
            catch (InvalidOperationException) { }
            var timeout = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTimeOffset.UtcNow < timeout && await ServiceStateAsync() != 1)
                await Task.Delay(500);
        }
    }

    private static async Task StartServiceAsync()
    {
        if (await ServiceStateAsync() == 1)
            await RunScAsync("start", ServiceName);
        var timeout = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTimeOffset.UtcNow < timeout)
        {
            if (await ServiceStateAsync() == 4)
                return;
            await Task.Delay(500);
        }
        throw new TimeoutException("LumoraAgent service did not start within 30 seconds.");
    }

    private static async Task<bool> WaitForHealthAsync(string version, TimeSpan timeout)
    {
        var path = Path.Combine(DataRoot, "data", "agent-connected-version");
        var expected = version[1..];
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            if (await ServiceStateAsync() != 4)
                return false;
            if (File.Exists(path) && string.Equals((await File.ReadAllTextAsync(path)).Trim(), expected, StringComparison.Ordinal))
                return true;
            await Task.Delay(1000);
        }
        return false;
    }

    private static async Task<int> ServiceStateAsync()
    {
        var result = await RunScAsync("query", ServiceName, allowFailure: true);
        var match = Regex.Match(result, @"STATE\s*:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var state))
            throw new InvalidOperationException("Could not read LumoraAgent service state.");
        return state;
    }

    private static async Task<string> RunScAsync(string action, string service, bool allowFailure = false)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(service);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Service Control Manager client.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        var output = (await stdout) + (await stderr);
        if (!allowFailure && process.ExitCode != 0)
            throw new InvalidOperationException($"Service Control Manager rejected '{action}': {output.Trim()}");
        return output;
    }

    private static string? FindOnPath(string executable)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static void CleanupOldHelpers(string directory)
    {
        foreach (var helper in Directory.EnumerateFiles(directory, "lumora-agent-updater-*.exe"))
        {
            try { File.Delete(helper); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
