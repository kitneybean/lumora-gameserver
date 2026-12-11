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
        var logPath = Path.Combine(DataRoot, $"update-{version}.log");
        Directory.CreateDirectory(DataRoot);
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

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LumoraAgentUpdater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var release = await GetLatestReleaseAsync(http, repository);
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
            await DownloadAsync(http, $"{baseUrl}/{asset}", archivePath);
            await DownloadAsync(http, $"{baseUrl}/checksums.txt", checksumPath);
            await DownloadAsync(http, $"{baseUrl}/{asset}.attestation.jsonl", bundlePath);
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
            catch
            {
                if (serviceStopAttempted)
                {
                    await StopServiceIfRunningAsync();
                    if (executableReplaced && File.Exists(localBackupPath))
                    {
                        var failedPath = executable + ".failed-" + Guid.NewGuid().ToString("N");
                        File.Replace(localBackupPath, executable, failedPath, ignoreMetadataErrors: true);
                        File.Delete(failedPath);
                    }
                    await StartServiceAsync();
                    await log.WriteLineAsync("The previous agent binary was restored and the service was restarted.");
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

    private static async Task<(string Tag, HashSet<string> Assets)> GetLatestReleaseAsync(HttpClient http, string repository)
    {
        using var response = await http.GetAsync($"https://api.github.com/repos/{repository}/releases/latest");
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var root = json.RootElement;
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

    private static async Task DownloadAsync(HttpClient http, string url, string destination)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await source.CopyToAsync(target);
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
        var executableEntries = archive.Entries.Where(entry => string.Equals(entry.FullName, "lumora-agent.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (executableEntries.Length != 1 || executableEntries[0].Length <= 0)
            throw new InvalidOperationException("Windows release archive must contain one lumora-agent.exe.");
        await using var entry = executableEntries[0].Open();
        await using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await entry.CopyToAsync(output);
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
