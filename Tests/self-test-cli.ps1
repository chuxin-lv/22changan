param(
    [string]$Dotnet = (Join-Path $PSScriptRoot '..\.sdk\dotnet.exe'),
    [string]$Application = (Join-Path $PSScriptRoot '..\bin\Release\net10.0-windows\车机连接安装工具.dll')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$output = Join-Path $PSScriptRoot '..\artifacts\audit\cli'
New-Item -ItemType Directory -Force $output | Out-Null
$cases = @(
    @{ Name = 'missing-report'; Arguments = @('--self-test') },
    @{ Name = 'partial-tools'; Arguments = @('--self-test', (Join-Path $output 'partial.json'), 'jdk') },
    @{ Name = 'misspelled-online'; Arguments = @('--self-test', (Join-Path $output 'typo.json'), 'jdk', 'tools', 'android.jar', 'onlien') },
    @{ Name = 'unwritable-report'; Arguments = @('--self-test', $output, 'jdk') }
)
foreach ($case in $cases) {
    $arguments = $case.Arguments
    # Redirect at the process level so expected stderr works in PowerShell 5.1 too.
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $Dotnet
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.Arguments = ((@($Application) + $arguments) | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $process = [System.Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(20000)) { $process.Kill(); throw "$($case.Name): command timed out" }
        ($stdout.Result + $stderr.Result) | Out-File -Encoding utf8 (Join-Path $output ($case.Name + '.log'))
        $code = $process.ExitCode
    } finally { $process.Dispose() }
    if ($code -ne 1) { throw "$($case.Name): expected exit 1, got $code" }
    Write-Output "PASS $($case.Name)"
}
foreach ($file in 'partial.json', 'typo.json') {
    $report = Get-Content -LiteralPath (Join-Path $output $file) -Raw | ConvertFrom-Json
    if ($report.passed -ne $false -or !$report.error) { throw "Invalid failure report: $file" }
}
exit 0
