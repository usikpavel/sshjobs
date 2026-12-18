using System.Diagnostics;
using System.Text;
using SshJobs.Features.Jobs;
using SshJobs.Features.Ssh;
using TUnit.Assertions;
using TUnit.Core;

namespace SshJobs.Tests;

/// <summary>
/// Исполняемые проверки сгенерированных Windows-скриптов на локальном PowerShell 5.1.
/// Сеть не нужна: проверяем то, что легко сломать — BOM у cmd.ps1, UTF-8-лог, rc и обрезку.
/// На не-Windows машине тесты пропускаются.
/// </summary>
[NotInParallel]
public sealed class WindowsScriptExecutionTests
{
    [Test]
    public async Task RunScript_Writes_Cyrillic_Log_And_Exit_Code()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = CreateJobDir();
        try
        {
            var command = "Write-Output 'строка 1 — кириллица'\nStart-Sleep -Milliseconds 100\nexit 7";
            File.WriteAllText(Path.Combine(dir, "cmd.ps1"), command, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Path.Combine(dir, "run.ps1"), WindowsJobsBackend.BuildRunScript(1024 * 1024),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var (exit, _) = RunPowerShellFile(Path.Combine(dir, "run.ps1"), dir);
            var log = File.ReadAllText(Path.Combine(dir, "log"), Encoding.UTF8);
            var rc = File.ReadAllText(Path.Combine(dir, "rc")).Trim();

            await Assert.That(exit).IsEqualTo(0);
            await Assert.That(log).Contains("строка 1 — кириллица");
            await Assert.That(rc).IsEqualTo("7");

            var bytes = File.ReadAllBytes(Path.Combine(dir, "log"));
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            await Assert.That(hasBom).IsFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Локализованные консольные программы (PostgreSQL) при перенаправленном stdout пишут
    /// в ANSI-кодировке. run.ps1 должен декодировать её, а не OEM-кодировку консоли:
    /// иначе кириллица сохраняется в лог как мохибейк CP1251→CP866.
    /// </summary>
    [Test]
    public async Task RunScript_Decodes_Ansi_Output_Of_Native_Command()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = CreateJobDir();
        try
        {
            // Дочерний powershell.exe пишет байты системной ANSI-кодировки — как нативная
            // программа, которая не знает про кодировку консоли PowerShell. На англоязычном
            // runner ANSI-кодировка не содержит кириллицы, поэтому берём текст, который она
            // умеет представить: «Файлы» на русской Windows, «Files» на остальных.
            const string command =
                "$enc = [Text.Encoding]::Default\n" +
                "$text = 'Файлы'\n" +
                "if ($enc.GetString($enc.GetBytes($text)) -ne $text) { $text = 'Files' }\n" +
                "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'ansi-text.txt'), $text, [Text.Encoding]::UTF8)\n" +
                "$b64 = [Convert]::ToBase64String($enc.GetBytes($text))\n" +
                "& powershell.exe -NoProfile -NonInteractive -Command \"`$b=[Convert]::FromBase64String('$b64'); " +
                "[Console]::OpenStandardOutput().Write(`$b,0,`$b.Length)\"\n";
            File.WriteAllText(Path.Combine(dir, "cmd.ps1"), command,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Path.Combine(dir, "run.ps1"), WindowsJobsBackend.BuildRunScript(1024 * 1024),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            _ = RunPowerShellFile(Path.Combine(dir, "run.ps1"), dir);
            var text = File.ReadAllText(Path.Combine(dir, "ansi-text.txt"), Encoding.UTF8);
            var log = File.ReadAllText(Path.Combine(dir, "log"), Encoding.UTF8);

            await Assert.That(log).Contains(text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task RunScript_Reports_Parse_Error_As_Rc_1()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = CreateJobDir();
        try
        {
            // Незакрытая кавычка: cmd.ps1 не парсится. Раньше $LASTEXITCODE оставался null и rc был 0.
            File.WriteAllText(Path.Combine(dir, "cmd.ps1"), "Write-Output \"незакрытая строка",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Path.Combine(dir, "run.ps1"), WindowsJobsBackend.BuildRunScript(1024 * 1024),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            _ = RunPowerShellFile(Path.Combine(dir, "run.ps1"), dir);
            var rc = File.ReadAllText(Path.Combine(dir, "rc")).Trim();
            var log = File.ReadAllText(Path.Combine(dir, "log"), Encoding.UTF8);

            await Assert.That(rc).IsEqualTo("1");
            await Assert.That(log.Length).IsGreaterThan(0);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task RunScript_Trims_Log_To_Max_Bytes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = CreateJobDir();
        try
        {
            const long maxBytes = 4096;
            File.WriteAllText(Path.Combine(dir, "cmd.ps1"),
                "1..2000 | ForEach-Object { Write-Output ('x' * 200) }",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(Path.Combine(dir, "run.ps1"), WindowsJobsBackend.BuildRunScript(maxBytes),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            _ = RunPowerShellFile(Path.Combine(dir, "run.ps1"), dir);
            var size = new FileInfo(Path.Combine(dir, "log")).Length;
            var log = File.ReadAllText(Path.Combine(dir, "log"), Encoding.UTF8);

            await Assert.That(size).IsLessThan(maxBytes * 2);
            await Assert.That(log).Contains("log truncated");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "rc")).Trim()).IsEqualTo("0");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Status_Script_Reports_Done_And_Name()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = CreateJobDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "rc"), "0", Encoding.ASCII);
            File.WriteAllText(Path.Combine(dir, "pid"), "999999", Encoding.ASCII);
            File.WriteAllText(Path.Combine(dir, "log"), "первая\nвторая\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "meta.json"),
                "{\"id\":\"20261203-120000-abcdef\",\"name\":\"Тест\",\"startedUtc\":\"2026-12-03T12:00:00Z\"}",
                new UTF8Encoding(false));
            var scriptPath = Path.Combine(dir, "status.ps1");
            File.WriteAllText(scriptPath, WindowsJobsBackend.BuildStatusScript(dir, 5),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var (_, output) = RunPowerShellFile(scriptPath, Array.Empty<string>());

            await Assert.That(output).Contains("state=done");
            await Assert.That(output).Contains("rc=0");
            await Assert.That(output).Contains("name=Тест");
            await Assert.That(output).Contains("вторая");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Tail_And_Head_Scripts_Handle_Empty_Log_And_Byte_Window()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dir = CreateJobDir();
        try
        {
            var logPath = Path.Combine(dir, "log");
            File.WriteAllText(logPath, string.Empty, new UTF8Encoding(false));

            var tailScript = Path.Combine(dir, "tail.ps1");
            File.WriteAllText(tailScript, WindowsJobsBackend.BuildTailScript(dir, 0, 4096),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var (_, emptyTail) = RunPowerShellFile(tailScript);
            await Assert.That(emptyTail).Contains("total=0");
            await Assert.That(emptyTail).Contains("---data---");

            File.WriteAllText(logPath, "привет\nмир\n", new UTF8Encoding(false));
            var (_, tail) = RunPowerShellFile(tailScript);
            var tailBody = tail[(tail.IndexOf("---data---", StringComparison.Ordinal) + "---data---".Length)..].Trim();
            var tailText = Encoding.UTF8.GetString(Convert.FromBase64String(tailBody));
            await Assert.That(tailText).Contains("привет");
            await Assert.That(tailText).Contains("мир");

            // Курсор больше файла = лог обрезали: reset и чтение с начала.
            var resetScript = Path.Combine(dir, "tail-reset.ps1");
            File.WriteAllText(resetScript, WindowsJobsBackend.BuildTailScript(dir, 9999, 4096),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var (_, reset) = RunPowerShellFile(resetScript);
            await Assert.That(reset).Contains("reset=1");

            var headScript = Path.Combine(dir, "head.ps1");
            File.WriteAllText(headScript, WindowsJobsBackend.BuildHeadScript(dir, 1, 4096),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var (_, head) = RunPowerShellFile(headScript);
            var headBody = head[(head.IndexOf("---data---", StringComparison.Ordinal) + "---data---".Length)..].Trim();
            await Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(headBody))).IsEqualTo("привет");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Bootstrap_Runs_Stdin_Script_Without_Clixml_Progress()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("cmd /c echo hello; exit 7"));
        var (exitCode, stdout, stderr) = await RunBootstrap(payload);

        await Assert.That(stdout).Contains("hello");
        await Assert.That(stderr.Contains("CLIXML")).IsFalse();
        await Assert.That(exitCode).IsEqualTo(7);
    }

    /// <summary>
    /// Задача 76.1: двойные кавычки в скрипте доходят до PowerShell без искажений —
    /// скрипт передаётся в stdin в base64, а не встраивается в командную строку.
    /// </summary>
    [Test]
    public async Task Bootstrap_Keeps_Double_Quotes_In_Script()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string script = "$state = 'Started'\n\"SITE=\" + $state";
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));

        var (exitCode, stdout, _) = await RunBootstrap(payload);

        await Assert.That(stdout.Trim()).IsEqualTo("SITE=Started");
        await Assert.That(exitCode).IsEqualTo(0);
    }

    [Test]
    public async Task Start_Script_Creates_Job_And_Launches_Process()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var parent = CreateJobDir();
        var dir = Path.Combine(parent, "job dir with spaces");
        Directory.CreateDirectory(dir);
        try
        {
            var meta = "{\"id\":\"20261203-120000-abcdef\",\"name\":\"Тест\",\"startedUtc\":\"2026-12-03T12:00:00Z\"}";
            var start = WindowsJobsBackend.BuildStartScript(
                dir, "cmd /c echo started", meta, WindowsJobsBackend.BuildRunScript(1024 * 1024));
            var scriptPath = Path.Combine(dir, "start.ps1");
            File.WriteAllText(scriptPath, start, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var (exit, stdout) = RunPowerShellFile(scriptPath);
            await Assert.That(exit).IsEqualTo(0);
            await Assert.That(stdout.Trim()).IsNotEmpty();

            var rcPath = Path.Combine(dir, "rc");
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(rcPath) && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(250);
            }

            await Assert.That(File.Exists(rcPath)).IsTrue();
            await Assert.That(File.ReadAllText(rcPath).Trim()).IsEqualTo("0");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "log"), Encoding.UTF8)).Contains("started");
            await Assert.That(File.ReadAllText(Path.Combine(dir, "meta.json"), Encoding.UTF8)).Contains("Тест");
            WaitForJobProcess(dir);
        }
        finally
        {
            DeleteDirectoryWithRetry(parent);
        }
    }

    /// <summary>
    /// Задача 81: синтаксическая ошибка команды видна до создания каталога и запуска через WMI —
    /// start.ps1 пишет ошибку с номером строки и столбца и выходит с ненулевым кодом.
    /// </summary>
    [Test]
    public async Task Start_Script_Rejects_Syntax_Error_Before_Creating_Directory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var parent = CreateJobDir();
        var dir = Path.Combine(parent, "not-created");
        try
        {
            var start = WindowsJobsBackend.BuildStartScript(
                dir, "Write-Output 'unterminated", "{}", WindowsJobsBackend.BuildRunScript(1024 * 1024));
            var scriptPath = Path.Combine(parent, "start-syntax.ps1");
            File.WriteAllText(scriptPath, start, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var (exit, output) = RunPowerShellFile(scriptPath);

            await Assert.That(exit).IsNotEqualTo(0);
            await Assert.That(output).Contains("PowerShell syntax error at line 1, column 14");
            await Assert.That(Directory.Exists(dir)).IsFalse();
        }
        finally
        {
            DeleteDirectoryWithRetry(parent);
        }
    }

    /// <summary>rc пишется до выхода run.ps1 — ждём процесс, иначе каталог ещё занят (cwd).</summary>
    private static void WaitForJobProcess(string dir)
    {
        var pidPath = Path.Combine(dir, "pid");
        if (!File.Exists(pidPath) || !int.TryParse(File.ReadAllText(pidPath).Trim(), out var pid))
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(10_000);
        }
        catch (ArgumentException)
        {
            // процесс уже завершился — это норма
        }
    }

    private static void DeleteDirectoryWithRetry(string path)
    {
        for (var i = 0; i < 20; i++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (i < 19)
            {
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException) when (i < 19)
            {
                Thread.Sleep(250);
            }
        }

        Directory.Delete(path, recursive: true);
    }

    private static string CreateJobDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sshjobs-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunBootstrap(string payload)
    {
        const string marker = "-EncodedCommand ";
        var commandLine = SshExecutor.WindowsCommandLine;
        var encoded = commandLine[(commandLine.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-OutputFormat");
        psi.ArgumentList.Add("Text");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("не удалось запустить powershell.exe");
        await process.StandardInput.WriteAsync(payload);
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        process.WaitForExit(60_000);

        return (process.ExitCode, stdout, stderr);
    }

    private static (int ExitCode, string StdOut) RunPowerShellFile(string scriptPath, params string[] arguments)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("не удалось запустить powershell.exe");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(60_000);
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"powershell.exe не завершился: {scriptPath}");
        }

        return (process.ExitCode, stdout + stderr);
    }
}
