using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SshJobs.Features.Nudge;

namespace SshJobs.Tests;

public sealed class McpNudgeTests
{
    private static byte[] SampleConfig(string url) => Encoding.UTF8.GetBytes(
        "{\n" +
        "  \"mcpServers\": {\n" +
        "    \"sshjobs\": {\n" +
        "      \"type\": \"streamableHttp\",\n" +
        "      \"url\": \"" + url + "\",\n" +
        "      \"timeout\": 240\n" +
        "    }\n" +
        "  }\n" +
        "}\n");

    [Test]
    public async Task Toggle_127_to_localhost_and_back()
    {
        var original = SampleConfig("http://127.0.0.1:9222/mcp");

        await Assert.That(McpConfigNudge.TryToggleHost(original, out var toggled, out var url)).IsTrue();
        await Assert.That(url).IsEqualTo("http://localhost:9222/mcp");
        await Assert.That(Encoding.UTF8.GetString(toggled)).Contains("http://localhost:9222/mcp");

        await Assert.That(McpConfigNudge.TryToggleHost(toggled, out var back, out var url2)).IsTrue();
        await Assert.That(url2).IsEqualTo("http://127.0.0.1:9222/mcp");
        await Assert.That(Encoding.UTF8.GetString(back)).Contains("http://127.0.0.1:9222/mcp");
    }

    [Test]
    public async Task Toggle_without_sshjobs_entry_returns_false()
    {
        var json = Encoding.UTF8.GetBytes("{\"mcpServers\":{\"serena\":{\"url\":\"http://localhost:9174/mcp\"}}}");

        await Assert.That(McpConfigNudge.TryToggleHost(json, out _, out _)).IsFalse();
    }

    [Test]
    public async Task Toggle_with_invalid_json_returns_false()
    {
        var json = Encoding.UTF8.GetBytes("{ not json");

        await Assert.That(McpConfigNudge.TryToggleHost(json, out _, out _)).IsFalse();
    }

    [Test]
    public async Task Runner_leaves_config_untouched_when_client_is_seen()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "mcp.json");
            var original = SampleConfig("http://127.0.0.1:9222/mcp");
            await File.WriteAllBytesAsync(path, original);

            var presence = new McpClientPresence();
            presence.MarkSeen();

            var result = await McpConfigNudge.RunAsync(
                presence, path, DateTimeOffset.UtcNow,
                TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40),
                NullLogger.Instance, CancellationToken.None);

            await Assert.That(result.ClientSeen).IsTrue();
            await Assert.That(result.Toggled).IsFalse();
            await Assert.That((await File.ReadAllBytesAsync(path)).SequenceEqual(original)).IsTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Runner_toggles_and_restores_config_when_client_is_absent()
    {
        var dir = CreateTempDir();
        try
        {
            var path = Path.Combine(dir, "mcp.json");
            var original = SampleConfig("http://127.0.0.1:9222/mcp");
            await File.WriteAllBytesAsync(path, original);

            var presence = new McpClientPresence();

            var result = await McpConfigNudge.RunAsync(
                presence, path, DateTimeOffset.UtcNow,
                TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(40),
                NullLogger.Instance, CancellationToken.None);

            await Assert.That(result.ClientSeen).IsFalse();
            await Assert.That(result.Toggled).IsTrue();
            await Assert.That(result.Restored).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(path)).SequenceEqual(original)).IsTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ResolvePath_defaults_to_current_directory()
    {
        var expected = Path.Combine(Directory.GetCurrentDirectory(), ".comate", "mcp.json");

        await Assert.That(McpNudgeService.ResolvePath(null)).IsEqualTo(expected);
        await Assert.That(McpNudgeService.ResolvePath(" ")).IsEqualTo(expected);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sshjobs-nudge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
