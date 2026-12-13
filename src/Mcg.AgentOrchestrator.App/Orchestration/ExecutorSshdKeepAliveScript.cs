using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ExecutorSshdKeepAliveScript
{
    private const string ProductionConfigPath = @"$env:ProgramData + '\ssh\sshd_config'";
    private const string ProductionSshdPath = @"$env:SystemRoot + '\System32\OpenSSH\sshd.exe'";
    private const string ProductionRestartAction = "Restart-Service -Name sshd";
    internal const string UploadPrefix = "sshd-keepalive-";
    internal const string UploadNamePattern = @"\A" + UploadPrefix + @"[a-f0-9]{32}\.ps1\z";

    internal static string Script => $$"""
        param(
            [string]$ConfigPath = ({{ProductionConfigPath}}),
            [string]$SshdPath = ({{ProductionSshdPath}}),
            [string]$RestartAction = '{{ProductionRestartAction}}'
        )
        $ErrorActionPreference = 'Stop'
        $regexOptions = [Text.RegularExpressions.RegexOptions]'IgnoreCase, CultureInvariant'
        function Set-GlobalDirective($section, $line, $active, $commented, $newline) {
            $first = [regex]::Match($section, $active, $regexOptions)
            if ($first.Success) {
                $duplicates = [regex]::new(($active + '(?:{{ExecutorSshdKeepAliveConfig.Newline}}|\z)'), $regexOptions)
                $section = $duplicates.Replace($section, '', [int]::MaxValue, $first.Index + $first.Length)
            } else {
                $first = [regex]::Match($section, $commented, $regexOptions)
            }
            if ($first.Success) { return $section.Remove($first.Index, $first.Length).Insert($first.Index, $line) }
            if (!$section -or $section -match '[\r\n]\z') { return $section + $line + $newline }
            return $section + $newline + $line
        }
        function Edit-Config($text) {
            $matchStart = [regex]::Match($text, '{{ExecutorSshdKeepAliveConfig.MatchStart}}', $regexOptions)
            $firstNewline = [regex]::Match($text, '{{ExecutorSshdKeepAliveConfig.Newline}}')
            $newline = if ($firstNewline.Success) { $firstNewline.Value } else { "`r`n" }
            $section = if ($matchStart.Success) { $text.Substring(0, $matchStart.Index) } else { $text }
            {{SetDirective(ExecutorSshdKeepAliveConfig.Interval, ExecutorSshdKeepAliveConfig.IntervalValue)}}
            {{SetDirective(ExecutorSshdKeepAliveConfig.CountMax, ExecutorSshdKeepAliveConfig.CountMaxValue)}}
            if ($matchStart.Success) { return $section + $text.Substring($matchStart.Index) }
            if ($text -match '[\r\n]\z') { return $section }
            return [regex]::Replace($section, '{{ExecutorSshdKeepAliveConfig.FinalNewline}}', '')
        }

        $reason = 'config_read_failed'
        $receipt = $null
        $mutex = $null
        $locked = $false
        $candidate = $null
        $activationAttempted = $false
        $registrationAttempted = $false
        $id = [guid]::NewGuid().ToString('N')
        try {
            $ConfigPath = [IO.Path]::GetFullPath($ConfigPath)
            $hasher = [Security.Cryptography.SHA256]::Create()
            try { $key = [Convert]::ToBase64String($hasher.ComputeHash([Text.Encoding]::Unicode.GetBytes($ConfigPath.ToUpperInvariant()))) }
            finally { $hasher.Dispose() }
            $mutex = [Threading.Mutex]::new($false, 'Global\McgSshdKeepAlive-' + $key.Replace('/', '_'))
            try { $locked = $mutex.WaitOne([TimeSpan]::FromSeconds(30)) }
            catch [Threading.AbandonedMutexException] { $locked = $true }
            if (!$locked) { throw 'Timed out waiting for the sshd configuration lock.' }

            $original = [IO.File]::ReadAllBytes($ConfigPath)
            $stream = [IO.MemoryStream]::new($original, $false)
            $reader = [IO.StreamReader]::new($stream, [Text.UTF8Encoding]::new($false, $true), $true)
            try {
                $text = $reader.ReadToEnd()
                $encoding = $reader.CurrentEncoding
            } finally { $reader.Dispose() }
            $preamble = $encoding.GetPreamble()
            $byteComparer = [Collections.StructuralComparisons]::StructuralEqualityComparer
            if (!$byteComparer.Equals($original, [byte[]]($preamble + $encoding.GetBytes($text)))) {
                throw 'The sshd configuration could not be decoded without changing its bytes.'
            }
            $updated = Edit-Config $text
            if ([string]::Equals($text, $updated, [StringComparison]::Ordinal)) {
                $receipt = @{outcome='unchanged'}
                return
            }

            $reason = 'candidate_write_failed'
            $path = $ConfigPath + '.candidate-' + $id
            $output = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            $candidate = $path
            try {
                $bytes = [byte[]]($preamble + $encoding.GetBytes($updated))
                $output.Write($bytes, 0, $bytes.Length)
            } finally { $output.Dispose() }

            $reason = 'validation_unavailable'
            if (![IO.File]::Exists($SshdPath)) { throw 'sshd executable is missing.' }
            $exitCode = & {
                $ErrorActionPreference = 'Continue'
                $PSNativeCommandUseErrorActionPreference = $false
                $global:LASTEXITCODE = $null
                & $SshdPath -t -f $candidate 2>&1 | ForEach-Object { [Console]::Error.WriteLine([string]$_) }
                $LASTEXITCODE
            }
            if ($null -eq $exitCode) { throw 'sshd validation did not return an exit code.' }
            $reason = 'validation_failed'
            if ($exitCode -ne 0) { throw "sshd validation exited $exitCode." }

            $reason = 'backup_failed'
            if (!$byteComparer.Equals($original, [IO.File]::ReadAllBytes($ConfigPath))) {
                throw 'The live sshd configuration changed during validation.'
            }
            $stamp = [datetime]::UtcNow.ToString('yyyyMMddTHHmmssZ', [Globalization.CultureInfo]::InvariantCulture)
            $backup = $ConfigPath + '.bak-' + $stamp + '-' + $id
            [IO.File]::Copy($ConfigPath, $backup)

            $reason = 'activation_failed'
            $activationAttempted = $true
            # Replace keeps the live configuration's Windows file permissions.
            [IO.File]::Replace($candidate, $ConfigPath, [NullString]::Value)

            $reason = 'restart_task_failed'
            $taskName = 'McgSshdKeepAlive-' + $id
            $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
            $start = [datetime]::Now.AddSeconds(30)
            $trigger = New-ScheduledTaskTrigger -Once -At $start
            $trigger.EndBoundary = $start.AddMinutes(5).ToString('s', [Globalization.CultureInfo]::InvariantCulture)
            $settings = New-ScheduledTaskSettingsSet -DeleteExpiredTaskAfter ([TimeSpan]::FromMinutes(1))
            $payload = '$ErrorActionPreference = ''Stop''' + [Environment]::NewLine + $RestartAction
            $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($payload))
            $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
            $action = New-ScheduledTaskAction -Execute $powershell -Argument "-NoProfile -NonInteractive -EncodedCommand $encoded"
            $registrationAttempted = $true
            Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings | Out-Null
            $receipt = @{outcome='applied'}
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            if ($registrationAttempted) {
                try {
                    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue | Out-Null
                } catch { [Console]::Error.WriteLine($_.Exception.Message) }
            }
            if ($activationAttempted) {
                try {
                    if (![IO.File]::Exists($ConfigPath)) {
                        [IO.File]::Copy($backup, $ConfigPath)
                    } elseif (!$byteComparer.Equals($original, [IO.File]::ReadAllBytes($ConfigPath))) {
                        [IO.File]::Copy($backup, $candidate, $true)
                        [IO.File]::Replace($candidate, $ConfigPath, [NullString]::Value)
                    }
                } catch {
                    [Console]::Error.WriteLine($_.Exception.Message)
                    $reason = 'rollback_failed'
                }
            }
            $receipt = @{outcome='failed'; reason=$reason}
        } finally {
            try { if ($candidate) { [IO.File]::Delete($candidate) } }
            catch { [Console]::Error.WriteLine($_.Exception.Message) }
            if ($locked) { $mutex.ReleaseMutex() }
            if ($mutex) { $mutex.Dispose() }
            try {
                if ([IO.Path]::GetFileName($PSCommandPath) -cmatch '{{UploadNamePattern}}') { [IO.File]::Delete($PSCommandPath) }
            } catch { [Console]::Error.WriteLine($_.Exception.Message) }
            $receipt | ConvertTo-Json -Compress
        }
        """;

    internal static ExecutorSshdKeepAliveResult Parse(GoalAcceptanceVerifier.CommandResult result)
    {
        if (result.TimedOut || result.ExitCode == 255 || string.IsNullOrWhiteSpace(result.Output))
            return new("failed", "transport_failed");
        if (result.ExitCode == 0)
        {
            try
            {
                using var json = JsonDocument.Parse(result.Output.Trim().TrimStart('\uFEFF'));
                var root = json.RootElement;
                var outcome = Text(root, "outcome");
                var reason = Text(root, "reason");
                if (outcome is "applied" or "unchanged" && !root.TryGetProperty("reason", out _))
                    return new(outcome, null);
                if (outcome == "failed" && reason is "config_read_failed" or "candidate_write_failed" or
                    "validation_unavailable" or "validation_failed" or "backup_failed" or "activation_failed" or
                    "restart_task_failed" or "rollback_failed")
                    return new(outcome, reason);
            }
            catch (JsonException) { }
            catch (InvalidOperationException) { }
        }
        return new("failed", "invalid_response");
    }

    private static string? Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string SetDirective(string directive, string value) =>
        $"$section = Set-GlobalDirective $section '{directive} {value}' " +
        $"'{ExecutorSshdKeepAliveConfig.DirectivePattern(directive, commented: false)}' " +
        $"'{ExecutorSshdKeepAliveConfig.DirectivePattern(directive, commented: true)}' $newline";
}
