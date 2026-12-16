using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SshJobs.Features.Nudge;

/// <summary>
/// Self-nudge по образцу serena-proxy: клиент Comate подключается к порту раньше, чем сервис
/// успевает его открыть, и больше не переподключается. Если за отведённое время запроса к /mcp
/// не было, временно меняем хост в mcp.json (127.0.0.1 → localhost или обратно) — Comate видит
/// изменение конфига и переподключается, после чего файл восстанавливается побайтно.
/// </summary>
public static class McpConfigNudge
{
    public const string SshJobsEntry = "sshjobs";

    public sealed record Result(bool ClientSeen, bool Toggled, bool Restored, string? Url);

    public static async Task<Result> RunAsync(
        McpClientPresence presence,
        string configPath,
        DateTimeOffset startedAt,
        TimeSpan waitForClient,
        TimeSpan hold,
        ILogger log,
        CancellationToken ct)
    {
        if (await presence.WaitAsync(waitForClient, ct))
        {
            var elapsed = presence.ElapsedFrom(startedAt);
            log.LogInformation(
                "self-nudge: the client arrived in {Elapsed:0} ms - config not touched",
                elapsed?.TotalMilliseconds ?? 0);
            return new Result(true, false, false, null);
        }

        if (ct.IsCancellationRequested)
        {
            return new Result(false, false, false, null);
        }

        log.LogInformation(
            "self-nudge: no initialize within {Timeout:0} ms - switching the url in the window config",
            waitForClient.TotalMilliseconds);

        if (!File.Exists(configPath))
        {
            log.LogWarning("nudge: {Path} not found - skipped", configPath);
            return new Result(false, false, false, null);
        }

        byte[] original;
        try
        {
            original = await File.ReadAllBytesAsync(configPath, ct);
        }
        catch (Exception ex)
        {
            log.LogWarning("nudge: {Path} not read: {Error}", configPath, ex.Message);
            return new Result(false, false, false, null);
        }

        if (!TryToggleHost(original, out var toggled, out var newUrl))
        {
            log.LogWarning("nudge: no sshjobs entry with a loopback url in {Path} - skipped", configPath);
            return new Result(false, false, false, null);
        }

        try
        {
            await WriteAtomicAsync(configPath, toggled, ct);
            log.LogInformation("nudge: {Path} changed ({Url}) - waiting for the Comate reconnect", configPath, newUrl);
            await Task.Delay(hold, ct);
        }
        catch (OperationCanceledException)
        {
            // Остановка сервиса во время паузы — файл всё равно возвращаем.
        }
        finally
        {
            try
            {
                await WriteAtomicAsync(configPath, original, CancellationToken.None);
                log.LogInformation("nudge: {Path} restored", configPath);
            }
            catch (Exception ex)
            {
                log.LogError("nudge: {Path} not restored: {Error}", configPath, ex.Message);
            }
        }

        return new Result(false, true, true, newUrl);
    }

    /// <summary>Меняет хост URL записи sshjobs: 127.0.0.1 → localhost и обратно.</summary>
    internal static bool TryToggleHost(byte[] input, out byte[] output, out string? newUrl)
    {
        output = input;
        newUrl = null;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(input);
        }
        catch (JsonException)
        {
            return false;
        }

        if (root?["mcpServers"]?[SshJobsEntry]?["url"] is not JsonValue urlNode
            || !urlNode.TryGetValue<string>(out var url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host switch
        {
            "127.0.0.1" => "localhost",
            "localhost" => "127.0.0.1",
            _ => null,
        };
        if (host is null)
        {
            return false;
        }

        var builder = new UriBuilder(uri) { Host = host };
        newUrl = builder.Uri.ToString();
        root["mcpServers"]![SshJobsEntry]!["url"] = newUrl;

        output = Encoding.UTF8.GetBytes(
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        return true;
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        var temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Environment.ProcessId}.tmp");
        await File.WriteAllBytesAsync(temp, bytes, ct);
        File.Move(temp, full, overwrite: true);
    }
}
