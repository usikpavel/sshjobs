namespace SshJobs.Features.Server;

/// <summary>Параметры запуска HTTP/MCP-сервера, уже разрешённые из аргументов и окружения.</summary>
public sealed record ServerOptions(string ConfigPath, int Port, int? ExitWithPid, string? McpConfigPath = null);
