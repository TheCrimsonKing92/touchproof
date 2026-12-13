using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ExecutorSshdKeepAliveScriptTests
{
    [Theory]
    [InlineData(false, "applied", null)]
    [InlineData(true, "applied", null)]
    [InlineData(false, "failed", "validation_failed")]
    [InlineData(true, "failed", "validation_failed")]
    [InlineData(false, "unchanged", null)]
    [InlineData(true, "unchanged", null)]
    [InlineData(true, "failed", "restart_task_failed")]
    public void Script_ValidatesBeforeActivationAndUsesTheOneShotTask(bool useWindowsPowerShell, string outcome, string? reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        var container = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(container, "executor fixture")).FullName;
            const string match = "\tMatch Group admins\r\n  ClientAliveInterval 120\n  ClientAliveCountMax 2";
            var text = outcome == "unchanged"
                ? "# 雪\nClientAliveInterval 30\nClientAliveCountMax 4\n" + match
                : "# 雪\r\n# clientaliveinterval=0\nPort 22\r\n" + match;
            Encoding encoding = useWindowsPowerShell ? new UnicodeEncoding(false, true) : new UTF8Encoding(true);
            var original = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
            var config = Path.Combine(root, "sshd_config");
            File.WriteAllBytes(config, original);
            var script = ExecutorSshdKeepAliveScript.Script;
            const string scriptName = "sshd-keepalive-0123456789abcdef0123456789abcdef.ps1";
            File.WriteAllText(Path.Combine(root, scriptName), script, new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(root, "sshd.cmd"), SshdStub(reason == "validation_failed" ? "1" : "0"));
            var wrapperPath = Path.Combine(root, "fixture.ps1");
            File.WriteAllText(wrapperPath, SchedulerFixture, new UTF8Encoding(true));

            var executable = useWindowsPowerShell
                ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                : TestPowerShell.Executable;
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            string[] allow = ["COMSPEC", "LOCALAPPDATA", "PATH", "PATHEXT", "PROGRAMDATA", "PROGRAMFILES",
                "PROGRAMFILES(X86)", "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "TMP", "WINDIR"];
            var required = start.Environment.Where(item => allow.Contains(item.Key, StringComparer.OrdinalIgnoreCase)).ToArray();
            start.Environment.Clear();
            foreach (var item in required) start.Environment[item.Key] = item.Value;
            start.Environment["USERPROFILE"] = container;
            DotnetChildProfileEnvironment.Apply(start.Environment);
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                wrapperPath, scriptName, reason == "restart_task_failed" ? "reject" : "allow" })
                start.ArgumentList.Add(arg);

            var run = TestChildProcessCapture.Run(start);
            Assert.True(run.ExitCode == 0, run.Stderr);
            var receipt = Assert.Single(run.Stdout.Trim().Split('\n'));
            using var json = JsonDocument.Parse(receipt);
            Assert.Equal(outcome, json.RootElement.GetProperty("outcome").GetString());
            Assert.Equal(reason, json.RootElement.TryGetProperty("reason", out var failure) ? failure.GetString() : null);
            Assert.False(File.Exists(Path.Combine(root, scriptName)));
            Assert.Empty(Directory.GetFiles(root, "sshd_config.candidate-*"));

            var validation = Path.Combine(root, "validation.txt");
            if (outcome == "unchanged") Assert.False(File.Exists(validation));
            else Assert.Matches(@"\A-t -f sshd_config\.candidate-[0-9a-f]{32}\z", File.ReadAllText(validation).Trim());

            var registration = Path.Combine(root, "task.json");
            var restart = Path.Combine(root, "restart.log");
            if (outcome == "applied" || reason == "restart_task_failed")
            {
                Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(root, "sshd_config.bak-*"))));
                using var task = JsonDocument.Parse(File.ReadAllText(registration));
                var definition = task.RootElement;
                Assert.Equal("S-1-5-18", definition.GetProperty("principal").GetProperty("UserId").GetString());
                Assert.Equal("ServiceAccount", definition.GetProperty("principal").GetProperty("LogonType").GetString());
                Assert.Equal("Highest", definition.GetProperty("principal").GetProperty("RunLevel").GetString());
                var trigger = Assert.Single(definition.GetProperty("triggers").EnumerateArray());
                Assert.True(trigger.GetProperty("Once").GetBoolean());
                Assert.False(string.IsNullOrEmpty(trigger.GetProperty("EndBoundary").GetString()));
                Assert.True(definition.GetProperty("expirySeconds").GetDouble() > 0);
                Assert.Contains("New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest", script);
                Assert.Contains("Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings", script);
            }
            else
            {
                Assert.Empty(Directory.GetFiles(root, "sshd_config.bak-*"));
                Assert.False(File.Exists(registration));
            }

            if (outcome == "applied")
            {
                Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(ExecutorSshdKeepAliveConfig.Apply(text))), File.ReadAllBytes(config));
                Assert.Equal("restarted", Assert.Single(File.ReadAllLines(restart)));
            }
            else
            {
                Assert.Equal(original, File.ReadAllBytes(config));
                Assert.False(File.Exists(restart));
                if (reason == "restart_task_failed")
                {
                    using var task = JsonDocument.Parse(File.ReadAllText(registration));
                    Assert.Equal(task.RootElement.GetProperty("name").GetString(), File.ReadAllText(Path.Combine(root, "unregistered.txt")).Trim());
                }
            }
        }
        finally { Directory.Delete(container, true); }
    }

    private static string SshdStub(string exitCode) => $$"""
        @echo off
        if /i not "%~dp3"=="%~dp0" exit /b 97
        if not exist "%~3" exit /b 98
        >"%~dp0validation.txt" echo %~1 %~2 %~nx3
        echo stdout from sshd
        >&2 echo stderr from sshd
        exit /b {{exitCode}}
        """.ReplaceLineEndings("\r\n") + "\r\n";

    private const string SchedulerFixture = """
        param($ScriptName, $Registration)
        $ErrorActionPreference = 'Stop'
        $restart = '[IO.File]::AppendAllText(''' + (Join-Path $PSScriptRoot 'restart.log').Replace("'", "''") + ''', "restarted" + [Environment]::NewLine)'
        function Restart-Service { throw 'The fixture forbids direct service restart.' }
        function New-ScheduledTaskPrincipal($UserId, $LogonType, $RunLevel) {
            [pscustomobject]@{UserId=$UserId; LogonType=$LogonType; RunLevel=$RunLevel}
        }
        function New-ScheduledTaskTrigger([switch]$Once, $At) {
            [pscustomobject]@{Once=$Once.IsPresent; At=$At; EndBoundary=$null}
        }
        function New-ScheduledTaskSettingsSet($DeleteExpiredTaskAfter) { $DeleteExpiredTaskAfter }
        function New-ScheduledTaskAction($Execute, $Argument) { @{Execute=$Execute; Argument=$Argument} }
        function Register-ScheduledTask($TaskName, $Action, $Trigger, $Principal, $Settings) {
            @{name=$TaskName; principal=$Principal; triggers=@($Trigger); expirySeconds=$Settings.TotalSeconds} |
                ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'task.json') -Encoding ASCII
            if ($Registration -eq 'reject') { throw 'Fixture rejected scheduler registration.' }
            $expected = '$ErrorActionPreference = ''Stop''' + [Environment]::NewLine + $restart
            $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($expected))
            if ($Action.Argument -cne "-NoProfile -NonInteractive -EncodedCommand $encoded") {
                throw 'The fixture only executes its marker action.'
            }
            $child = Start-Process -FilePath $Action.Execute -ArgumentList $Action.Argument -NoNewWindow -Wait -PassThru
            if ($child.ExitCode -ne 0) { throw "Fixture task action exited $($child.ExitCode)." }
        }
        function Unregister-ScheduledTask {
            [CmdletBinding(SupportsShouldProcess)] param($TaskName)
            Set-Content -LiteralPath (Join-Path $PSScriptRoot 'unregistered.txt') -Value $TaskName -Encoding ASCII
        }
        & (Join-Path $PSScriptRoot $ScriptName) -ConfigPath (Join-Path $PSScriptRoot 'sshd_config') `
            -SshdPath (Join-Path $PSScriptRoot 'sshd.cmd') -RestartAction $restart
        """;
}
