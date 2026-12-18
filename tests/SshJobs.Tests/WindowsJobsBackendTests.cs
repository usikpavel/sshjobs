using System.Text;
using SshJobs.Features.Jobs;
using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Windows-backend: проверяем сгенерированные скрипты без сети. Главные грабли зафиксированы
/// тестами: cmd.ps1 читается PowerShell 5.1 только с BOM (иначе кириллица ломается), лог — UTF-8
/// без BOM, rc пишется последним, а живость проверяется через Win32_Process.CommandLine.
/// </summary>
public sealed class WindowsJobsBackendTests
{
    private const string Dir = @"C:\ProgramData\sshjobs\20261203-120000-abcdef";

    [Test]
    public async Task RunScript_Writes_Utf8_Log_And_Rc()
    {
        var script = WindowsJobsBackend.BuildRunScript(8 * 1024 * 1024);

        await Assert.That(script).Contains("UTF8Encoding($false)");
        await Assert.That(script).Contains("Set-Content -Path (Join-Path $JobDir 'rc')");
        await Assert.That(script).Contains("Trim-Log");
        await Assert.That(script).Contains("elseif ($failed) { 1 }");
    }

    [Test]
    public async Task RunScript_Contains_Truncation_Marker()
    {
        var script = WindowsJobsBackend.BuildRunScript(1024);

        await Assert.That(script).Contains("log truncated");
    }

    [Test]
    public async Task Launch_Uses_File_Bypass_And_Quoted_Paths()
    {
        var line = WindowsJobsBackend.BuildLaunchCommandLine(Dir + @"\run.ps1", Dir);

        await Assert.That(line).Contains("-ExecutionPolicy Bypass");
        await Assert.That(line).Contains("-File");
        await Assert.That(line).Contains("\"" + Dir + "\\run.ps1\"");
        await Assert.That(line).Contains("\"" + Dir + "\"");
    }

    [Test]
    public async Task Status_Script_Uses_Cim_And_JobPid()
    {
        var script = WindowsJobsBackend.BuildStatusScript(Dir, 20);

        await Assert.That(script).Contains("Get-CimInstance Win32_Process");
        await Assert.That(script).Contains("$jobPid");
        // $pid — автоматическая переменная PowerShell (PID текущего процесса), её нельзя переиспользовать.
        await Assert.That(script.Contains("$pid =")).IsFalse();
    }

    [Test]
    public async Task List_And_Cleanup_Use_Alive_Probe()
    {
        var list = WindowsJobsBackend.BuildListScript(@"C:\ProgramData\sshjobs");
        var cleanup = WindowsJobsBackend.BuildCleanupScript(@"C:\ProgramData\sshjobs", 60);

        await Assert.That(list).Contains("Test-JobAlive");
        await Assert.That(cleanup).Contains("Test-JobAlive");
    }

    [Test]
    public async Task Tail_Script_Reads_Byte_Window_And_Returns_Base64()
    {
        var script = WindowsJobsBackend.BuildTailScript(Dir, 123, 4096);

        await Assert.That(script).Contains("[IO.File]::Open");
        await Assert.That(script).Contains("[Convert]::ToBase64String");
        await Assert.That(script).Contains("$from = [int64]123");
    }

    [Test]
    public async Task Grep_Script_Returns_No_Match_Marker()
    {
        var script = WindowsJobsBackend.BuildGrepScript(Dir, "строка", 5, 0, ignoreCase: false);

        await Assert.That(script).Contains(JobText.NoMatches);
        await Assert.That(script).Contains("[Text.RegularExpressions.RegexOptions]::None");
    }

    [Test]
    public async Task Grep_Script_Ignore_Case_Uses_RegexOption()
    {
        var script = WindowsJobsBackend.BuildGrepScript(Dir, "x", 5, 0, ignoreCase: true);

        await Assert.That(script).Contains("if ($true)");
        await Assert.That(script).Contains("IgnoreCase");
    }

    [Test]
    public async Task Normalize_Newlines_For_PowerShell_Output()
    {
        // List/Status разбирают ответ по '\n'; PowerShell пишет CRLF, и без нормализации
        // rc/pid/size не парсились (в них оставался '\r').
        await Assert.That(WindowsJobsBackend.NormalizeNewlines("a\r\nb\rc")).IsEqualTo("a\nb\nc");
    }

    [Test]
    public async Task Ps_Quotes_Single_Quote_By_Doubling()
    {
        await Assert.That(WindowsJobsBackend.Ps("a'b")).IsEqualTo("'a''b'");
    }

    [Test]
    public async Task Start_Script_Checks_Syntax_Before_Creating_Directory()
    {
        var script = WindowsJobsBackend.BuildStartScript(
            Dir, "hostname", "{}", WindowsJobsBackend.BuildRunScript(1024));

        var parseAt = script.IndexOf("Parser]::ParseInput", StringComparison.Ordinal);
        var createAt = script.IndexOf("CreateDirectory", StringComparison.Ordinal);

        await Assert.That(parseAt).IsGreaterThan(-1);
        await Assert.That(createAt).IsGreaterThan(parseAt);
        await Assert.That(script).Contains("PowerShell syntax error at line");
        await Assert.That(script).Contains("exit 2");
    }

    [Test]
    public async Task Windows_Start_Rejects_Sudo_Before_Network()
    {
        var cfg = new JobsConfig { DefaultHost = "w" };
        cfg.Hosts["w"] = new HostConfig { Host = "10.0.0.1", Platform = "windows" };
        using var ssh = new SshExecutor(cfg);
        var backend = new WindowsJobsBackend(ssh);

        await Assert.That(() => backend.Start(null, "hostname", sudo: true, "test"))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Windows_Start_Reports_Syntax_Error_From_Stderr()
    {
        var cfg = new JobsConfig { DefaultHost = "w" };
        cfg.Hosts["w"] = new HostConfig { Host = "10.0.0.1", Platform = "windows" };
        var ssh = new FailingExecutor(cfg);
        var backend = new WindowsJobsBackend(ssh);

        var error = await Assert.That(() => backend.Start(null, "Write-Output 'unterminated", false, "test"))
            .Throws<InvalidOperationException>();

        await Assert.That(error!.Message).Contains("Could not start the job");
        await Assert.That(error.Message).Contains("PowerShell syntax error at line 1, column 14");
        await Assert.That(ssh.Started).IsTrue();
    }

    /// <summary>Подмена SSH без сети: старт идёт, но скрипт возвращает ошибку парсера в stderr.</summary>
    private sealed class FailingExecutor(JobsConfig cfg) : SshExecutor(cfg)
    {
        public bool Started { get; private set; }

        public override ExecResult Run(
            string? host,
            string command,
            int timeoutMs,
            string? stdin,
            int? maxBytes,
            bool retryOnConnectionLoss,
            bool reuseConnection)
        {
            Started = true;
            return new ExecResult(2, string.Empty, "PowerShell syntax error at line 1, column 14: The string is missing the terminator: '.", false, 5);
        }
    }
}
