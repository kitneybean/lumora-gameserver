using System.Text;

namespace Lumora.Agent.Tests;

public sealed class BoundedFileReadTests
{
    [Fact]
    public void Reads_utf8_text_within_the_byte_limit()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("ошибка NeoForge"));

        Assert.True(ManagedServer.TryReadBoundedText(stream, 64, out var content));
        Assert.Equal("ошибка NeoForge", content);
    }

    [Fact]
    public void Stops_after_one_byte_over_the_limit_when_source_keeps_growing()
    {
        using var stream = new MemoryStream(new byte[4096]);

        Assert.False(ManagedServer.TryReadBoundedText(stream, 1024, out var content));
        Assert.Equal(1025, stream.Position);
        Assert.Empty(content);
    }
}
