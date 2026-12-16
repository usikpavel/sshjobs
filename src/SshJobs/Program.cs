using SshJobs.Features.Cli;
using SshJobs.Common;

// Вся работа с аргументами — в Features/Cli (System.CommandLine).
// Без подкоманды запускается MCP-сервер; selftest-* — самопроверки без MCP-клиента.
ConsoleOutput.Utf8();

return await CliApp.RunAsync(args);
