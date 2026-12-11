Set-StrictMode -Version Latest

function Get-BuildAnalyzerArguments {
    param([ValidateSet('Off', 'On')][string]$Mode = 'Off')

    $path = Join-Path $PSScriptRoot '../src/Mcg.AgentOrchestrator.Execution/Processes/BuildAnalyzerArguments.cs'
    $source = [IO.File]::ReadAllText($path)
    $pattern = '(?m)^\s*public static IReadOnlyList<string> ' + $Mode +
        ' \{ get; \} = Array\.AsReadOnly<string>\(\["([^"]+)", "([^"]+)"\]\);\r?$'
    $declarations = [regex]::Matches($source, $pattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $value = if ($Mode -eq 'Off') { 'false' } else { 'true' }
    $names = @('RunAnalyzers', 'EnforceCodeStyleInBuild')
    if ($declarations.Count -ne 1) {
        throw "Invalid analyzer arguments for mode '$Mode' in '$path'."
    }
    $arguments = @($declarations[0].Groups[1].Value, $declarations[0].Groups[2].Value)
    for ($index = 0; $index -lt $names.Length; $index++) {
        if ($arguments[$index] -cne "-p:$($names[$index])=$value") {
            throw "Invalid analyzer arguments for mode '$Mode' in '$path'."
        }
    }
    $arguments
}

function Add-BuildAnalyzerArguments {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [ValidateSet('Off', 'On')][string]$Mode = 'Off'
    )

    $expected = @(Get-BuildAnalyzerArguments -Mode $Mode)
    $properties = @{}
    foreach ($argument in $expected) {
        $name, $value = $argument.Substring(3).Split('=', 2)
        $properties[$name] = $value
    }

    $separator = [array]::IndexOf($Arguments, '--')
    $end = if ($separator -lt 0) { $Arguments.Length } else { $separator }
    $seen = @{}
    for ($index = 0; $index -lt $end; $index++) {
        if ($Arguments[$index] -notmatch '^(?:--?|/)(?:p|property)(?::|=|$)(.*)$') { continue }
        $assignments = $Matches[1]
        if ($assignments.Length -eq 0 -and $index + 1 -lt $end) {
            $assignments = $Arguments[$index + 1]
        }
        foreach ($assignment in ($assignments -split '[;,]')) {
            $name, $value = $assignment.Trim('"').Split('=', 2)
            $name = $name.Trim()
            if (-not $properties.ContainsKey($name)) { continue }
            if ($null -eq $value -or $value.Trim().Trim('"') -ne $properties[$name]) {
                throw "Conflicting MSBuild property '$assignment' for analyzer mode '$Mode'."
            }
            $seen[$name] = $true
        }
    }

    for ($index = 0; $index -lt $end; $index++) { $Arguments[$index] }
    foreach ($argument in $expected) {
        if (-not $seen.ContainsKey($argument.Substring(3).Split('=', 2)[0])) { $argument }
    }
    for ($index = $end; $index -lt $Arguments.Length; $index++) { $Arguments[$index] }
}

Export-ModuleMember -Function Get-BuildAnalyzerArguments, Add-BuildAnalyzerArguments
