using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumora.Contracts;

namespace Lumora.Agent;

/// <summary>HTTP calls of the agent: registration, server manifests and file downloads with hash checks.</summary>
public sealed class SiteClient : IDisposable
{
    private const long MaxManifestBytes = 16L * 1024 * 1024;
    private const long MaxRegisterResponseBytes = 1024L * 1024;
    private const int MaxErrorBodyBytes = 4 * 1024;
    private readonly HttpClient _http;
    private readonly HttpClient _public;

    public SiteClient(string siteUrl, string? key)
    {
        _http = new HttpClient { BaseAddress = new Uri(Lumora.Shared.CredentialEndpoint.Parse(siteUrl).AbsoluteUri.TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"LumoraAgent/{AgentInfo.Version}");
        if (key is not null)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        // Third-party downloads (Java, NeoForge, Mojang) never get the agent key.
        _public = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        _public.DefaultRequestHeaders.UserAgent.ParseAdd($"LumoraAgent/{AgentInfo.Version}");
    }

    public static async Task<AgentRegisterResponse> RegisterAsync(string siteUrl, AgentRegisterRequest request, CancellationToken ct)
    {
        using var client = new SiteClient(siteUrl, null);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/agent/register")
        {
            Content = JsonContent.Create(request, options: LumoraJson.Options),
        };
        using var response = await client._http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response.Content, ct);
            throw new InvalidOperationException($"Сайт отказал в регистрации ({(int)response.StatusCode}): {body}");
        }
        return await ReadJsonLimitedAsync<AgentRegisterResponse>(response.Content, MaxRegisterResponseBytes, ct)
            ?? throw new InvalidOperationException("Сайт вернул пустой ответ регистрации агента.");
    }

    public async Task<ServerManifestDto> GetManifestAsync(Guid serverId, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"api/agent/servers/{serverId}/manifest", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response.Content, ct);
            throw new AgentException(response.StatusCode == System.Net.HttpStatusCode.Conflict
                ? "У сервера нет опубликованной сборки."
                : $"Сайт не отдал манифест сервера ({(int)response.StatusCode}). {body}");
        }
        return await ReadJsonLimitedAsync<ServerManifestDto>(response.Content, MaxManifestBytes, ct)
            ?? throw new AgentException("Сайт вернул пустой манифест сборки.");
    }

    internal static async Task<T?> ReadJsonLimitedAsync<T>(HttpContent content, long maxBytes, CancellationToken ct)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            throw new AgentException($"JSON-ответ превышает безопасный размер {maxBytes} байт.");
        await using var input = await content.ReadAsStreamAsync(ct);
        using var json = new MemoryStream();
        await CopyToLimitedAsync(input, json, maxBytes, ct);
        json.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(json, LumoraJson.Options, ct);
    }

    internal static async Task<string> ReadErrorBodyAsync(HttpContent content, CancellationToken ct)
    {
        await using var input = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxErrorBodyBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await input.ReadAsync(buffer.AsMemory(length, buffer.Length - length), ct);
            if (read == 0)
                break;
            length += read;
        }
        var truncated = length > MaxErrorBodyBytes;
        var text = Encoding.UTF8.GetString(buffer, 0, Math.Min(length, MaxErrorBodyBytes));
        return truncated ? text + " [response truncated]" : text;
    }

    public async Task<string> GetStringAsync(string url, CancellationToken ct, long maxBytes = 4L * 1024 * 1024)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var response = await ClientFor(url).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} for metadata request.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            throw new AgentException($"Ответ сервера превышает разрешённый размер ({maxBytes} байт).");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var content = new MemoryStream();
        await CopyToLimitedAsync(input, content, maxBytes, ct);
        content.Position = 0;
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>Downloads to a temp file, checks the hash and moves into place.</summary>
    public async Task DownloadAsync(string url, string destination, string? expectedHash, HashAlgorithmName algorithm,
        CancellationToken ct, long? maxBytes = null)
    {
        if (maxBytes is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        // Never follow a predictable sidecar path planted by another process or a
        // previous interrupted download. Keep the temp file beside the destination
        // so the final move stays on the same filesystem.
        var tmp = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.download");
        try
        {
            using (var response = await ClientFor(url).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode)
                    throw new AgentException($"Не удалось скачать {url}: HTTP {(int)response.StatusCode}.");
                if (maxBytes is { } limit && response.Content.Headers.ContentLength is { } contentLength && contentLength > limit)
                    throw new AgentException($"Скачиваемый файл больше разрешённого размера ({limit} байт).");
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await CopyToLimitedAsync(input, output, maxBytes, ct);
            }
            if (expectedHash is not null)
            {
                var actual = await HashAsync(tmp, algorithm, ct);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new AgentException($"Файл {Path.GetFileName(destination)} повреждён: контрольная сумма не совпала.");
            }
            File.Move(tmp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    internal static async Task CopyToLimitedAsync(Stream input, Stream output, long? maxBytes, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (maxBytes is { } limit && read > limit - copied)
                throw new AgentException($"Скачиваемый файл превысил разрешённый размер ({limit} байт).");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
        }
    }

    public static async Task<string> HashAsync(string path, HashAlgorithmName algorithm, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var hasher = IncrementalHash.CreateHash(algorithm);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            hasher.AppendData(buffer, 0, read);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private HttpClient ClientFor(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && _http.BaseAddress is { } b && u.Scheme == b.Scheme && u.Host == b.Host && u.Port == b.Port
            ? _http
            : _public;

    public void Dispose()
    {
        _http.Dispose();
        _public.Dispose();
    }
}

/// <summary>An error with a message for the admin (Russian).</summary>
public sealed class AgentException(string message) : Exception(message);

public static class AgentInfo
{
    public static string Version { get; } =
        typeof(AgentInfo).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
}
