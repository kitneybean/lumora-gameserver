using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Lumora.Contracts;
using Lumora.Shared.Sync;

namespace Lumora.Agent;

/// <summary>What is installed in a server folder (.lumora/install.json).</summary>
public sealed record InstallMarker(Guid BuildId, int Revision, string MinecraftVersion, LoaderType Loader, string? LoaderVersion, int JavaMajorVersion, string YggdrasilUrl);

/// <summary>Installs Java, the server core (NeoForge or vanilla), authlib-injector and the build files.</summary>
public sealed partial class Installer(AgentPaths paths, SiteClient site, ILogger logger)
{
    private static readonly SemaphoreSlim JavaLock = new(1, 1);
    private const long MaxJavaArchiveExpandedBytes = 1024L * 1024 * 1024;
    private const int MaxJavaArchiveEntries = 100_000;

    public static string MarkerPath(string serverDir) => Path.Combine(serverDir, ".lumora", "install.json");

    internal static async Task WriteMarkerAsync(string serverDir, InstallMarker marker, CancellationToken ct)
    {
        var metadataDir = Path.Combine(serverDir, ".lumora");
        EnsureNoReparsePointAncestors(metadataDir);
        var metadataAttributes = File.GetAttributes(metadataDir);
        if ((metadataAttributes & FileAttributes.Directory) == 0)
            throw new AgentException("Каталог метаданных сервера должен быть обычным каталогом агента.");

        var markerPath = MarkerPath(serverDir);
        var tempPath = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, marker, cancellationToken: ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, markerPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(tempPath); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void EnsureNoReparsePointAncestors(string path)
    {
        for (DirectoryInfo? current = new(Path.GetFullPath(path)); current is not null; current = current.Parent)
        {
            var attributes = File.GetAttributes(current.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new AgentException("Путь метаданных сервера не должен содержать ссылок или junction-каталогов.");
        }
    }

    public static InstallMarker? ReadMarker(string serverDir)
    {
        try
        {
            var path = MarkerPath(serverDir);
            return File.Exists(path) ? JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(path)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Full install or update. <paramref name="progress"/> gets (activity, percent, console line).</summary>
    public async Task<InstallMarker> InstallAsync(Guid serverId, string dir, Action<string, int?> progress, Action<string> log, CancellationToken ct)
    {
        progress("Получаю манифест сборки", 0);
        var manifest = await site.GetManifestAsync(serverId, ct);
        if (manifest.Loader is not (LoaderType.NeoForge or LoaderType.Vanilla))
            throw new AgentException($"Сборки с загрузчиком {manifest.Loader} агент пока не ставит: поддерживаются NeoForge и ванильный Minecraft.");
        if (manifest.AuthlibInjector is null)
            throw new AgentException("Сайт ещё не скачал authlib-injector — без него вход игроков не заработает. Попробуйте через минуту.");
        Directory.CreateDirectory(Path.Combine(dir, ".lumora"));
        var previous = ReadMarker(dir);

        progress($"Java {manifest.JavaMajorVersion}", 5);
        var java = await EnsureJavaAsync(manifest.JavaMajorVersion, log, ct);

        var coreChanged = previous is null || previous.Loader != manifest.Loader || previous.LoaderVersion != manifest.LoaderVersion
            || previous.MinecraftVersion != manifest.MinecraftVersion;
        if (coreChanged || !CoreLooksInstalled(dir, manifest))
        {
            if (manifest.Loader == LoaderType.NeoForge)
            {
                progress($"NeoForge {manifest.LoaderVersion}", 20);
                await InstallNeoForgeAsync(dir, java, manifest.LoaderVersion!, log, ct);
            }
            else
            {
                progress($"Minecraft {manifest.MinecraftVersion}", 20);
                await InstallVanillaAsync(dir, manifest.MinecraftVersion, ct);
            }
        }

        progress("authlib-injector", 45);
        var injector = Path.Combine(dir, "authlib-injector.jar");
        if (!File.Exists(injector) || await SiteClient.HashAsync(injector, HashAlgorithmName.SHA256, ct) != manifest.AuthlibInjector.Sha256)
            await site.DownloadAsync(manifest.AuthlibInjector.Url, injector, manifest.AuthlibInjector.Sha256, HashAlgorithmName.SHA256, ct,
                maxBytes: 32L * 1024 * 1024);

        progress("Файлы сборки", 50);
        await SyncFilesAsync(dir, manifest, progress, log, ct);

        var marker = new InstallMarker(manifest.BuildId, manifest.Revision, manifest.MinecraftVersion, manifest.Loader,
            manifest.LoaderVersion, manifest.JavaMajorVersion, manifest.YggdrasilUrl);
        await WriteMarkerAsync(dir, marker, ct);
        progress("Готово", 100);
        log($"Установлена сборка «{manifest.BuildName}» r{manifest.Revision} ({manifest.MinecraftVersion}, {manifest.Loader} {manifest.LoaderVersion}).");
        return marker;
    }

    private static bool CoreLooksInstalled(string dir, ServerManifestDto m) => m.Loader == LoaderType.NeoForge
        ? File.Exists(Path.Combine(dir, NeoForgeArgsFile(m.LoaderVersion!)))
        : File.Exists(Path.Combine(dir, "server.jar"));

    public static string NeoForgeArgsFile(string version) =>
        Path.Combine("libraries", "net", "neoforged", "neoforge", version, OperatingSystem.IsWindows() ? "win_args.txt" : "unix_args.txt");

    // ---------------- Java ----------------

    public string JavaExecutable(int major)
    {
        var home = Path.Combine(paths.Java, major.ToString());
        return FindJavaExecutable(home);
    }

    private static string FindJavaExecutable(string home)
    {
        var exe = OperatingSystem.IsWindows() ? "java.exe" : "java";
        if (!Directory.Exists(home))
            return "";
        var found = Directory.EnumerateFiles(home, exe, SearchOption.AllDirectories)
            .FirstOrDefault(p => Path.GetFileName(Path.GetDirectoryName(p)) == "bin");
        if (found is null)
            return "";
        // A half-deleted runtime (disk cleanup, antivirus) cannot start: treat it as missing so it is downloaded again.
        var root = Path.GetDirectoryName(Path.GetDirectoryName(found))!;
        return File.Exists(Path.Combine(root, "lib", "jvm.cfg")) && File.Exists(Path.Combine(root, "lib", "modules")) ? found : "";
    }

    /// <summary>Eclipse Temurin JRE from api.adoptium.net, kept in &lt;data&gt;/java/&lt;major&gt;.</summary>
    public async Task<string> EnsureJavaAsync(int major, Action<string> log, CancellationToken ct)
    {
        await JavaLock.WaitAsync(ct);
        try
        {
            var existing = JavaExecutable(major);
            if (existing.Length > 0 && await JavaRuntimeStartsAsync(existing, major, ct))
                return existing;
            if (existing.Length > 0)
                log($"Установленная Java {major} не запускается; загружаю runtime заново…");

            var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "mac" : "linux";
            var arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "aarch64",
                var a => throw new AgentException($"Архитектура {a} не поддерживается."),
            };
            log($"Скачиваю Java {major} (Eclipse Temurin JRE, {os}/{arch})…");
            var json = await site.GetStringAsync(
                $"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture={arch}&image_type=jre&os={os}&vendor=eclipse", ct);
            var package = ParseJavaPackageMetadata(json, major, os, arch);
            var archive = Path.Combine(paths.Cache, package.Name);
            await site.DownloadAsync(package.Link, archive, package.Checksum, HashAlgorithmName.SHA256, ct,
                maxBytes: 256L * 1024 * 1024);

            var home = Path.Combine(paths.Java, major.ToString());
            var tmp = home + ".tmp";
            try
            {
                if (Directory.Exists(tmp))
                    Directory.Delete(tmp, true);
                Directory.CreateDirectory(tmp);

                if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ValidateZipArchive(archive);
                    ZipFile.ExtractToDirectory(archive, tmp);
                }
                else
                {
                    ValidateTarGzipArchive(archive, ct);
                    await using var file = File.OpenRead(archive);
                    await using var gz = new GZipStream(file, CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(gz, tmp, overwriteFiles: true, ct);
                }

                var candidate = FindJavaExecutable(tmp);
                if (candidate.Length == 0 || !await JavaRuntimeStartsAsync(candidate, major, ct))
                    throw new AgentException($"Скачанная Java распаковалась, но не проходит проверку `java -version` для требуемой версии {major}; текущая копия не заменена.");

                string? previous = null;
                if (Directory.Exists(home))
                {
                    previous = home + ".previous-" + Guid.NewGuid().ToString("N");
                    Directory.Move(home, previous);
                }

                try
                {
                    Directory.Move(tmp, home);
                }
                catch
                {
                    if (Directory.Exists(home))
                        Directory.Delete(home, true);
                    if (previous is not null && Directory.Exists(previous))
                        Directory.Move(previous, home);
                    throw;
                }

                if (previous is not null)
                {
                    try { Directory.Delete(previous, true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not remove previous Java {Major} runtime at {Path}", major, previous);
                    }
                }
            }
            finally
            {
                if (Directory.Exists(tmp))
                {
                    try { Directory.Delete(tmp, true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not remove temporary Java {Major} runtime at {Path}", major, tmp);
                    }
                }

                if (File.Exists(archive))
                {
                    try { File.Delete(archive); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not remove downloaded Java {Major} archive at {Path}", major, archive);
                    }
                }
            }

            var exe = JavaExecutable(major);
            if (exe.Length == 0)
                throw new AgentException("В архиве Java не нашлось bin/java после установки.");
            log($"Java {major} установлена.");
            return exe;
        }
        finally
        {
            JavaLock.Release();
        }
    }

    internal static async Task<bool> JavaRuntimeStartsAsync(string executable, int expectedMajor, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-version");

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        var outputLock = new object();
        void CaptureVersionLine(object? _, DataReceivedEventArgs args)
        {
            if (args.Data is null)
                return;
            lock (outputLock)
            {
                if (output.Length >= 1024)
                    return;
                output.Append(args.Data.AsSpan(0, Math.Min(args.Data.Length, 1024 - output.Length))).AppendLine();
            }
        }
        process.OutputDataReceived += CaptureVersionLine;
        process.ErrorDataReceived += CaptureVersionLine;
        try
        {
            if (!process.Start())
                return false;

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                // WaitForExitAsync can complete before the redirected output callbacks have drained.
                process.WaitForExit();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }

                try { await process.WaitForExitAsync(CancellationToken.None); }
                catch (InvalidOperationException) { }

                if (ct.IsCancellationRequested)
                    throw;
                return false;
            }

            if (process.ExitCode != 0)
                return false;
            lock (outputLock)
                return ReportsJavaMajor(output.ToString(), expectedMajor);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool ReportsJavaMajor(string output, int expectedMajor)
    {
        var match = JavaVersionRegex().Match(output);
        if (!match.Success)
            return false;
        var parts = match.Groups["version"].Value.Split('.');
        if (!int.TryParse(parts[0], out var major))
            return false;
        if (major == 1 && parts.Length > 1 && int.TryParse(parts[1], out var legacyMajor))
            major = legacyMajor;
        return major == expectedMajor;
    }

    internal static void ValidateJavaPackage(string link, string packageName, string checksum, int major, string os, string arch)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Port != 443
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !uri.AbsolutePath.StartsWith($"/adoptium/temurin{major}-binaries/releases/download/", StringComparison.OrdinalIgnoreCase))
            throw new AgentException("Источник Java runtime должен быть HTTPS-релизом Eclipse Temurin на github.com.");

        if (string.IsNullOrWhiteSpace(packageName)
            || packageName is "." or ".."
            || packageName.Contains('/')
            || packageName.Contains('\\')
            || packageName != Path.GetFileName(packageName)
            || packageName.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '+'))
            || !(packageName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || packageName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
            throw new AgentException("Имя Java runtime в каталоге загрузок некорректно.");

        var assetName = Uri.UnescapeDataString(uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..]);
        if (!assetName.Equals(packageName, StringComparison.Ordinal))
            throw new AgentException("Имя архива Java не совпадает с именем из HTTPS-ссылки.");

        if (checksum.Length != 64 || !checksum.All(Uri.IsHexDigit))
            throw new AgentException("Adoptium вернул некорректную SHA-256 сумму Java runtime.");

        var expectedPackageMarker = $"OpenJDK{major}U-jre_{arch}_{os}_hotspot_";
        var expectedArchiveExtension = os.Equals("windows", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";
        if (!packageName.StartsWith(expectedPackageMarker, StringComparison.OrdinalIgnoreCase)
            || !packageName.EndsWith(expectedArchiveExtension, StringComparison.OrdinalIgnoreCase))
            throw new AgentException($"Adoptium вернул Java runtime не для целевой платформы {os}/{arch}.");
    }

    internal sealed record JavaPackageMetadata(string Link, string Name, string Checksum);

    internal sealed class ArchivePayloadBudget(long maxBytes, int maxEntries)
    {
        private long _totalBytes;
        private int _entries;

        internal void Add(long length)
        {
            if (length < 0 || ++_entries > maxEntries || length > maxBytes - _totalBytes)
                throw new AgentException("Архив Java превышает безопасный лимит распакованных данных или количества файлов.");
            _totalBytes += length;
        }
    }

    private static void ValidateZipArchive(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var budget = new ArchivePayloadBudget(MaxJavaArchiveExpandedBytes, MaxJavaArchiveEntries);
        foreach (var entry in archive.Entries)
        {
            ValidateArchiveEntryPath(entry.FullName);
            budget.Add(entry.Length);
        }
    }

    private static void ValidateTarGzipArchive(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        var budget = new ArchivePayloadBudget(MaxJavaArchiveExpandedBytes, MaxJavaArchiveEntries);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            ValidateTarEntry(entry);
            budget.Add(entry.Length);
        }
    }

    private static void ValidateTarEntry(TarEntry entry)
    {
        ValidateArchiveEntryPath(entry.Name);
        switch (entry.EntryType)
        {
            case TarEntryType.RegularFile:
            case TarEntryType.V7RegularFile:
            case TarEntryType.ContiguousFile:
            case TarEntryType.Directory:
                return;
            case TarEntryType.SymbolicLink:
                ValidateArchiveLinkTarget(entry.Name, entry.LinkName, symbolicLink: true);
                return;
            case TarEntryType.HardLink:
                ValidateArchiveLinkTarget(entry.Name, entry.LinkName, symbolicLink: false);
                return;
            default:
                throw new AgentException("Архив Java содержит неподдерживаемый специальный tar-объект.");
        }
    }

    internal static void ValidateArchiveLinkTarget(string entryPath, string? linkTarget, bool symbolicLink)
    {
        ValidateArchiveEntryPath(entryPath);
        if (string.IsNullOrWhiteSpace(linkTarget)
            || linkTarget.StartsWith('/')
            || linkTarget.StartsWith('\\')
            || Path.IsPathRooted(linkTarget)
            || linkTarget.Contains(':'))
            throw new AgentException("Архив Java содержит абсолютную или некорректную цель ссылки.");

        var segments = new List<string>();
        if (symbolicLink)
        {
            var entrySegments = entryPath.Replace('\\', '/').Split('/');
            segments.AddRange(entrySegments.Take(Math.Max(0, entrySegments.Length - 1))
                .Where(segment => segment.Length > 0 && segment != "."));
        }

        foreach (var segment in linkTarget.Replace('\\', '/').Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    throw new AgentException("Архив Java содержит ссылку за пределы каталога установки.");
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
    }

    internal static void ValidateArchiveEntryPath(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath)
            || entryPath.StartsWith('/')
            || entryPath.StartsWith('\\')
            || Path.IsPathRooted(entryPath)
            || entryPath.Contains(':'))
            throw new AgentException("Архив Java содержит абсолютный или некорректный путь.");

        var segments = entryPath.Replace('\\', '/').Split('/');
        if (segments.Any(segment => segment == ".."))
            throw new AgentException("Архив Java пытается записать файл за пределами каталога установки.");
    }

    internal static JavaPackageMetadata ParseJavaPackageMetadata(string json, int major, string os, string arch)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var assets = document.RootElement;
            if (assets.ValueKind != JsonValueKind.Array || assets.GetArrayLength() == 0)
                throw new AgentException("Adoptium не вернул доступный пакет Java runtime.");

            var asset = assets[0];
            if (!TryProperty(asset, "binary", out var binary)
                || !TryProperty(binary, "package", out var package)
                || !TryStringProperty(package, "link", out var link)
                || !TryStringProperty(package, "name", out var name)
                || !TryStringProperty(package, "checksum", out var checksum))
                throw new AgentException("Adoptium вернул неполные метаданные Java runtime.");

            ValidateJavaPackage(link, name, checksum, major, os, arch);
            return new JavaPackageMetadata(link, name, checksum);
        }
        catch (JsonException ex)
        {
            throw new AgentException($"Adoptium вернул некорректный JSON Java runtime: {ex.Message}");
        }
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    private static bool TryStringProperty(JsonElement element, string name, out string value)
    {
        if (TryProperty(element, name, out var property) && property.ValueKind == JsonValueKind.String
            && property.GetString() is { Length: > 0 } text)
        {
            value = text;
            return true;
        }
        value = string.Empty;
        return false;
    }

    [GeneratedRegex("""(?im)^\s*(?:openjdk|java)\s+(?:version\s+)?"?(?<version>\d+(?:\.\d+)?)"?""", RegexOptions.CultureInvariant)]
    private static partial Regex JavaVersionRegex();

    // ---------------- Server core ----------------

    private async Task InstallNeoForgeAsync(string dir, string java, string version, Action<string> log, CancellationToken ct)
    {
        if (!IsValidNeoForgeVersion(version))
            throw new AgentException("Указана некорректная версия NeoForge.");
        var url = $"https://maven.neoforged.net/releases/net/neoforged/neoforge/{version}/neoforge-{version}-installer.jar";
        var installer = Path.Combine(paths.Cache, $"neoforge-{version}-installer.jar");
        string checksumText;
        try
        {
            checksumText = await site.GetStringAsync(url + ".sha1", ct, maxBytes: 256);
        }
        catch (HttpRequestException ex)
        {
            throw new AgentException($"Не удалось получить контрольную сумму установщика NeoForge: {ex.Message}");
        }
        var sha1 = checksumText.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (sha1 is not { Length: 40 } || !sha1.All(Uri.IsHexDigit))
            throw new AgentException("NeoForge вернул некорректную SHA-1 сумму установщика.");
        await site.DownloadAsync(url, installer, sha1, HashAlgorithmName.SHA1, ct,
            maxBytes: 128L * 1024 * 1024);
        log($"Запускаю установщик NeoForge {version}…");
        var errorLines = new List<string>();
        var diagnosticOutputLines = new List<string>();
        var errorLock = new object();
        void AddDiagnostic(List<string> lines, string value)
        {
            var detail = value.Trim();
            if (detail.Length == 0)
                return;
            if (detail.Length > 300)
                detail = detail[..300];
            lock (errorLock)
            {
                if (lines.Count == 20)
                    lines.RemoveAt(0);
                lines.Add(detail);
            }
        }
        // NeoForge lists every extracted file on stdout, so keep its concise messages there.
        // Keep only diagnostic-looking indented output; the useful failure detail is often there.
        var code = await RunAsync(java, ["-jar", installer, "--installServer", dir], dir,
            line =>
            {
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                    log(line);
                if (LooksLikeDiagnostic(line))
                    AddDiagnostic(diagnosticOutputLines, line);
            },
            line =>
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;
                AddDiagnostic(errorLines, line);
                log($"[NeoForge stderr] {line.Trim()}");
            }, ct);
        if (code != 0 || !File.Exists(Path.Combine(dir, NeoForgeArgsFile(version))))
        {
            var installerLog = Path.Combine(dir, Path.GetFileName(installer) + ".log");
            var installerLogTail = await ReadTailLinesAsync(installerLog, 8, ct);
            string[] details;
            lock (errorLock)
                details = errorLines.Concat(diagnosticOutputLines).Concat(installerLogTail).Distinct(StringComparer.Ordinal).TakeLast(8).ToArray();
            var reason = details.Length == 0
                ? $" Подробный вывод не найден; проверьте файл {Path.GetFileName(installerLog)} в каталоге сервера."
                : $" Последние сообщения: {string.Join(" | ", details)}";
            throw new AgentException($"Установщик NeoForge завершился с кодом {code}.{reason}");
        }
        foreach (var junk in new[] { "run.sh", "run.bat", "user_jvm_args.txt" })
        {
            // The agent starts Java itself; these scripts would only confuse whoever looks into the folder.
            var p = Path.Combine(dir, junk);
            if (File.Exists(p))
                File.Delete(p);
        }
        foreach (var log2 in Directory.EnumerateFiles(dir, "*installer*.log"))
            File.Delete(log2);
    }

    private static bool LooksLikeDiagnostic(string line) =>
        line.Contains("error", StringComparison.OrdinalIgnoreCase)
        || line.Contains("exception", StringComparison.OrdinalIgnoreCase)
        || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
        || line.Contains("failure", StringComparison.OrdinalIgnoreCase)
        || line.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
        || line.Contains("not found", StringComparison.OrdinalIgnoreCase)
        || line.Contains("unable", StringComparison.OrdinalIgnoreCase)
        || line.Contains("could not", StringComparison.OrdinalIgnoreCase);

    private static async Task<string[]> ReadTailLinesAsync(string path, int limit, CancellationToken ct)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 256 * 1024)
                stream.Seek(-256 * 1024, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            var lines = new Queue<string>(limit);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                line = line.Trim();
                if (line.Length > 300)
                    line = line[..300];
                if (lines.Count == limit)
                    lines.Dequeue();
                lines.Enqueue(line);
            }
            return lines.ToArray();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task InstallVanillaAsync(string dir, string version, CancellationToken ct)
    {
        using var manifest = ParseMojangJson(await site.GetStringAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", ct));
        if (!TryProperty(manifest.RootElement, "versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
            throw new AgentException("Mojang вернул некорректный список версий Minecraft.");
        var entry = versions.EnumerateArray().FirstOrDefault(v =>
            TryStringProperty(v, "id", out var id) && id.Equals(version, StringComparison.Ordinal));
        if (entry.ValueKind == JsonValueKind.Undefined)
            throw new AgentException($"Mojang не знает версию {version}.");
        if (!TryStringProperty(entry, "url", out var versionUrl) || !IsMojangHttpsUrl(versionUrl))
            throw new AgentException("Mojang вернул недопустимый адрес version metadata.");
        using var versionJson = ParseMojangJson(await site.GetStringAsync(versionUrl, ct));
        if (!TryProperty(versionJson.RootElement, "downloads", out var downloads)
            || !TryProperty(downloads, "server", out var server)
            || !TryStringProperty(server, "url", out var serverUrl)
            || !IsMojangHttpsUrl(serverUrl)
            || !TryStringProperty(server, "sha1", out var sha1)
            || sha1.Length != 40 || !sha1.All(Uri.IsHexDigit)
            || !TryProperty(server, "size", out var sizeValue)
            || sizeValue.ValueKind != JsonValueKind.Number || !sizeValue.TryGetInt64(out var serverSize) || serverSize < 0)
            throw new AgentException("Mojang вернул неполные или некорректные данные vanilla server.jar.");

        await site.DownloadAsync(serverUrl, Path.Combine(dir, "server.jar"), sha1, HashAlgorithmName.SHA1, ct, maxBytes: serverSize);
    }

    private static JsonDocument ParseMojangJson(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new AgentException($"Mojang вернул некорректный JSON Minecraft: {ex.Message}"); }
    }

    internal static bool IsMojangHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host.Equals("mojang.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".mojang.com", StringComparison.OrdinalIgnoreCase));

    internal static bool IsValidNeoForgeVersion(string version) =>
        Regex.IsMatch(version, @"^\d+(?:\.\d+){2,3}(?:-[A-Za-z0-9][A-Za-z0-9._-]*)?$", RegexOptions.CultureInvariant);

    // ---------------- Build files ----------------

    private async Task SyncFilesAsync(string dir, ServerManifestDto manifest, Action<string, int?> progress, Action<string> log, CancellationToken ct)
    {
        var index = new FileHashIndex(dir, Path.Combine(dir, ".lumora", "files.json"));
        var strict = manifest.SyncRules.Where(r => r.Policy == SyncPolicy.Strict)
            .SelectMany(r => EnumerateRelative(dir, r.Path)).ToList();
        var plan = FileSyncPlanner.Plan(manifest.Files, manifest.SyncRules, new Dictionary<string, bool>(), index.Sha1Of, strict);

        foreach (var path in plan.Deletions)
        {
            if (PathGuard.Resolve(dir, path) is { } full && File.Exists(full))
            {
                File.Delete(full);
                index.Forget(path);
                log($"Удалён {path}");
            }
        }
        for (var i = 0; i < plan.Downloads.Count; i++)
        {
            var file = plan.Downloads[i];
            var full = PathGuard.Resolve(dir, file.Path) ?? throw new AgentException($"Недопустимый путь в сборке: {file.Path}");
            progress($"Файлы сборки: {i + 1} из {plan.Downloads.Count}", 50 + 45 * (i + 1) / Math.Max(1, plan.Downloads.Count));
            await site.DownloadAsync(file.Url, full, file.Sha1, HashAlgorithmName.SHA1, ct, maxBytes: file.Size);
            index.Forget(file.Path);
        }
        if (plan.Downloads.Count > 0 || plan.Deletions.Count > 0)
            log($"Файлы сборки: скачано {plan.Downloads.Count}, удалено {plan.Deletions.Count}.");
        index.Save();
    }

    private static IEnumerable<string> EnumerateRelative(string root, string folder)
    {
        var full = PathGuard.Resolve(root, folder);
        if (full is null || !Directory.Exists(full))
            return [];
        return Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'));
    }

    // ---------------- Processes ----------------

    private static async Task<int> RunAsync(string exe, IEnumerable<string> args, string cwd,
        Action<string> log, Action<string> logError, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new AgentException($"Не удалось запустить {exe}.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) log(LogParser.Clean(e.Data)); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) logError(LogParser.Clean(e.Data)); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct);
            // Drain asynchronous stdout/stderr callbacks before the caller reads captured diagnostics.
            process.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return process.ExitCode;
    }
}
