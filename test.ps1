#requires -Version 5.1
[CmdletBinding()]
param([string]$BuildDirectory, [string]$WorkDirectory, [switch]$IncludeScaleTest)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'pe-sanitize.ps1')
$root = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
if (!$BuildDirectory) { $BuildDirectory = Join-Path $root 'artifacts\windows-x64' }
if (!$WorkDirectory) { $WorkDirectory = Join-Path $root 'artifacts\test-work' }
$build = [IO.Path]::GetFullPath($BuildDirectory).TrimEnd('\')
$work = [IO.Path]::GetFullPath($WorkDirectory).TrimEnd('\')
if (Test-Path -LiteralPath $work) {
    if (!(Test-Path -LiteralPath $work -PathType Container) -or @(Get-ChildItem -LiteralPath $work -Force).Count) {
        throw 'The test work directory must be empty.'
    }
}
if ($work -eq $build -or $work.StartsWith($build + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $build.StartsWith($work + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep test work separate from the build directory.'
}
$helper = Join-Path $build 'ProjectProgressData.exe'
if (!(Test-Path -LiteralPath $helper -PathType Leaf)) { throw 'Build the Windows package first.' }
foreach ($dir in @($work, (Join-Path $work 'test-run'), (Join-Path $work 'proof'))) {
    [IO.Directory]::CreateDirectory($dir) | Out-Null
}
function Invoke-Bridge([string]$Exe, [string]$Operation, [string]$Path) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Exe
    $info.Arguments = '{0} "{1}"' -f $Operation, $Path
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { $process.Kill(); throw 'Bridge test timed out.' }
        [Threading.Tasks.Task]::WaitAll(@($stdout, $stderr))
        return @{ Code = $process.ExitCode; Output = $stdout.Result }
    } finally { $process.Dispose() }
}
$sample = Join-Path $root 'examples\demo'
$read = Invoke-Bridge $helper 'snapshot' $sample
if ($read.Code -ne 0) { throw 'Demo snapshot failed.' }
$snapshot = $read.Output | ConvertFrom-Json
if ($snapshot.milestones.Count -ne 10 -or @($snapshot.milestones | Where-Object verified).Count -ne 4) {
    throw 'Demo snapshot did not match the expected records.'
}
$unknown = Join-Path $work 'unknown'
[IO.Directory]::CreateDirectory($unknown) | Out-Null
$read = Invoke-Bridge $helper 'snapshot' $unknown
if ($read.Code -ne 0 -or ($read.Output | ConvertFrom-Json).milestones.Count -ne 0) { throw 'Unknown state failed.' }
$read = Invoke-Bridge $helper 'snapshot' (Join-Path $work 'missing')
if ($read.Code -ne 2) { throw 'Missing folder was not rejected.' }

$testExe = Join-Path $work 'bridge-tests.exe'
& rustc --edition=2021 --test (Join-Path $root 'bridge\data_bridge.rs') -o $testExe
if ($LASTEXITCODE -ne 0) { throw 'Rust test build failed.' }
Push-Location (Join-Path $work 'test-run')
try {
    if ($IncludeScaleTest) { & $testExe } else { & $testExe --skip tiny_and_large_have_same_count }
    if ($LASTEXITCODE -ne 0) { throw 'Rust tests failed.' }
} finally { Pop-Location }

$qa = Join-Path $work 'qa-app'
$obj = (Join-Path $work 'obj') + '\'
$bin = (Join-Path $work 'bin') + '\'
$oldHome = $env:DOTNET_CLI_HOME
$oldTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
$oldFirst = $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE
$oldNotify = $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE
$oldCert = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
$oldTools = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
$env:DOTNET_CLI_HOME = Join-Path $work 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
Push-Location $root
try {
    $project = Join-Path $root 'src\ProjectProgress.csproj'
    & dotnet restore $project --configfile (Join-Path $root 'NuGet.Config') "-p:BaseIntermediateOutputPath=$obj" -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'QA restore failed.' }
    & dotnet publish $project -c Release --self-contained false --no-restore -o $qa "-p:BaseIntermediateOutputPath=$obj" "-p:BaseOutputPath=$bin" -p:DefineConstants=QA_RENDER -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw 'QA publish failed.' }
} finally {
    Pop-Location
    $env:DOTNET_CLI_HOME = $oldHome
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = $oldTelemetry
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = $oldFirst
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = $oldNotify
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = $oldCert
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $oldTools
}
Remove-AppHostPdbPath (Join-Path $qa 'ProjectProgress.exe')
Copy-Item -LiteralPath $helper -Destination (Join-Path $qa 'ProjectProgressData.exe')
$status = Join-Path $qa 'status'
[IO.Directory]::CreateDirectory($status) | Out-Null
$ledger = Join-Path $status 'demo.tsv'
$tab = [char]9
$lines = @(
    (@('PROJECTPROGRESS-CHECKS','1','2026-01-02T12:00:00Z') -join $tab),
    (@('demo.a','M0','Synthetic check','verified','reports/check.txt','2026-01-02T11:00:00Z') -join $tab),
    (@('demo.b','M0','Unverified check','verified','','') -join $tab)
)
[IO.File]::WriteAllText($ledger, ($lines -join [Environment]::NewLine))
$read = Invoke-Bridge (Join-Path $qa 'ProjectProgressData.exe') 'checks' $ledger
if ($read.Code -ne 0) { throw 'Synthetic checks failed.' }
$checks = $read.Output | ConvertFrom-Json
if ($checks.verified_count -ne 1 -or $checks.planned_count -ne 2) { throw 'Check credit failed.' }
$read = Invoke-Bridge (Join-Path $qa 'ProjectProgressData.exe') 'checks' (Join-Path $work 'outside.tsv')
if ($read.Code -ne 2) { throw 'Out-of-scope ledger was not rejected.' }

$info = New-Object Diagnostics.ProcessStartInfo
$info.FileName = Join-Path $qa 'ProjectProgress.exe'
$info.Arguments = '--render-qa "{0}" "{1}"' -f $sample, (Join-Path $work 'proof')
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$process = [Diagnostics.Process]::Start($info)
try {
    if (!$process.WaitForExit(180000)) { $process.Kill(); throw 'Hidden WPF test timed out.' }
    if ($process.ExitCode -ne 0) { throw 'Hidden WPF test failed. See the test work directory.' }
} finally { $process.Dispose() }
Get-Content -LiteralPath (Join-Path $work 'proof\qa-result.txt')
Write-Output 'Synthetic bridge and hidden WPF checks passed.'