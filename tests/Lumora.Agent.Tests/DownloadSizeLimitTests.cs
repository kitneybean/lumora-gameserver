namespace Lumora.Agent.Tests;

public sealed class DownloadSizeLimitTests
{
    [Fact]
    public async Task Error_response_body_is_truncated_to_a_small_diagnostic_excerpt()
    {
        using var content = new StringContent(new string('x', 9000));

        var body = await SiteClient.ReadErrorBodyAsync(content, CancellationToken.None);

        Assert.StartsWith(new string('x', 100), body, StringComparison.Ordinal);
        Assert.EndsWith("[response truncated]", body, StringComparison.Ordinal);
        Assert.InRange(body.Length, 4096, 4200);
    }

    [Fact]
    public async Task Error_response_body_is_preserved_when_within_diagnostic_limit()
    {
        using var content = new StringContent("connection refused");

        var body = await SiteClient.ReadErrorBodyAsync(content, CancellationToken.None);

        Assert.Equal("connection refused", body);
    }

    [Fact]
    public async Task Bounded_json_reader_rejects_large_content_length()
    {
        using var content = new StringContent("{\"value\":\"too large\"}");

        await Assert.ThrowsAsync<AgentException>(() =>
            SiteClient.ReadJsonLimitedAsync<Dictionary<string, string>>(content, 4, CancellationToken.None));
    }

    [Fact]
    public async Task Bounded_json_reader_deserializes_responses_within_limit()
    {
        using var content = new StringContent("{\"value\":\"ok\"}");

        var value = await SiteClient.ReadJsonLimitedAsync<Dictionary<string, string>>(content, 64, CancellationToken.None);

        Assert.Equal("ok", value!["value"]);
    }

    [Fact]
    public async Task Windows_updater_copy_rejects_release_assets_over_limit()
    {
        using var input = new MemoryStream(new byte[4096]);
        using var output = new MemoryStream();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WindowsAgentUpdaterProcess.CopyLimitedAsync(input, output, 1024, CancellationToken.None));

        Assert.True(output.Length <= 1024);
    }

    [Fact]
    public async Task Bounded_copy_rejects_payload_over_limit_without_writing_over_limit()
    {
        using var input = new MemoryStream(new byte[4096]);
        using var output = new MemoryStream();

        await Assert.ThrowsAsync<AgentException>(() =>
            SiteClient.CopyToLimitedAsync(input, output, 1024, CancellationToken.None));

        Assert.True(output.Length <= 1024);
    }

    [Fact]
    public async Task Bounded_copy_accepts_payload_equal_to_limit()
    {
        var payload = Enumerable.Range(0, 1024).Select(value => (byte)value).ToArray();
        using var input = new MemoryStream(payload);
        using var output = new MemoryStream();

        await SiteClient.CopyToLimitedAsync(input, output, payload.Length, CancellationToken.None);

        Assert.Equal(payload, output.ToArray());
    }
}
