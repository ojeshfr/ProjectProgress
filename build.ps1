#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'pe-sanitize.ps1')
$root = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitProcess) {
    throw 'Build on 64-bit Windows using a 64-bit PowerShell process.'
}
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root 'artifacts\windows-x64' }
if (!$WorkDirectory) { $WorkDirectory = Join-Path $root 'artifacts\build-work' }
$out = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
$work = [IO.Path]::GetFullPath($WorkDirectory).TrimEnd('\')
if ($out -eq $work -or $out.StartsWith($work + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $work.StartsWith($out + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use separate output and work directories.'
}
foreach ($dir in @($out, $work)) {
    if (Test-Path -LiteralPath $dir) {
        if (!(Test-Path -LiteralPath $dir -PathType Container) -or @(Get-ChildItem -LiteralPath $dir -Force).Count) {
            throw "Build directory must be empty: $dir"
        }
    }
    [IO.Directory]::CreateDirectory($dir) | Out-Null
}
Get-Command rustc, dotnet -ErrorAction Stop | Out-Null
$old = @{}
foreach ($name in @('DOTNET_CLI_HOME','DOTNET_CLI_TELEMETRY_OPTOUT','DOTNET_SKIP_FIRST_TIME_EXPERIENCE','DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE','DOTNET_NOLOGO','DOTNET_GENERATE_ASPNET_CERTIFICATE','DOTNET_ADD_GLOBAL_TOOLS_TO_PATH')) {
    $old[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
$env:DOTNET_CLI_HOME = Join-Path $work 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$obj = (Join-Path $work 'obj') + '\'
$bin = (Join-Path $work 'bin') + '\'
try {
    Push-Location (Join-Path $root 'bridge')
    try {
        $rustArgs = @('--edition=2021','--target','x86_64-pc-windows-msvc','-C','opt-level=s',
            '-C','debuginfo=0','-C','strip=symbols','-C','link-arg=/Brepro','-C','codegen-units=1',
            '--remap-path-prefix',"$root=.",'--remap-path-prefix',"$work=.",'data_bridge.rs',
            '-o',(Join-Path $work 'ProjectProgressData.exe'),'-A','dead_code')
        & rustc @rustArgs
        if ($LASTEXITCODE -ne 0) { throw 'Rust helper build failed.' }
    } finally { Pop-Location }
    Push-Location $root
    try {
        $project = Join-Path $root 'src\ProjectProgress.csproj'
        & dotnet restore $project --configfile (Join-Path $root 'NuGet.Config') "-p:BaseIntermediateOutputPath=$obj" -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw '.NET restore failed. Check the installed .NET 8 Windows Desktop targeting pack.' }
        & dotnet publish $project -c Release --self-contained false --no-restore -o $out "-p:BaseIntermediateOutputPath=$obj" "-p:BaseOutputPath=$bin" -p:DebugType=None -p:DebugSymbols=false -p:Deterministic=true
        if ($LASTEXITCODE -ne 0) { throw 'WPF publish failed.' }
    } finally { Pop-Location }
    Remove-AppHostPdbPath (Join-Path $out 'ProjectProgress.exe')
    Copy-Item -LiteralPath (Join-Path $work 'ProjectProgressData.exe') -Destination (Join-Path $out 'ProjectProgressData.exe')
    $expected = @('ProjectProgress.exe','ProjectProgress.dll','ProjectProgress.deps.json',
        'ProjectProgress.runtimeconfig.json','ProjectProgressData.exe')
    $actual = @(Get-ChildItem -LiteralPath $out -Force -File | ForEach-Object Name)
    if (@(Compare-Object $expected $actual).Count -or @(Get-ChildItem -LiteralPath $out -Directory -Force).Count) {
        throw 'Unexpected files in the publish output. Review the output before packaging.'
    }
    Write-Output "Windows build: $out"
} finally {
    foreach ($name in $old.Keys) { [Environment]::SetEnvironmentVariable($name, $old[$name], 'Process') }
}