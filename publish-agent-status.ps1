#requires -Version 5.1
<#
.SYNOPSIS
    Publishes or removes bounded local agent status metadata for ProjectProgress.
.DESCRIPTION
    Writes per-agent JSON metadata files to:
    %LOCALAPPDATA%\ProjectProgress\agents\<sha256(canonical-uppercase-project-dir)>\<safe-agent-id>.json
    Never reads transcripts, prompts, secrets, or environment tokens, and performs no network or shell calls.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ProjectPath,

    [string]$AgentId,

    [ValidateSet('queued', 'running', 'testing', 'waiting', 'complete', 'failed')]
    [string]$State,

    [string]$AgentName,

    [string]$Provider,

    [string]$Model = '',

    [string]$Task,

    [string]$StateDetail = '',

    [string]$Source = 'coordinator',

    [string]$ObservedAt,

    [string]$AgentsRoot,

    [switch]$Remove,

    [switch]$InitializeFeed
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$MaxAgentFiles = 32
$MaxFilesScanned = 64
$MaxFileBytes = 8192
$MaxPathLength = 1024
$LockTimeoutMs = 5000
$ReservedDeviceNames = @('CON', 'PRN', 'AUX', 'NUL',
    'COM1', 'COM2', 'COM3', 'COM4', 'COM5', 'COM6', 'COM7', 'COM8', 'COM9',
    'LPT1', 'LPT2', 'LPT3', 'LPT4', 'LPT5', 'LPT6', 'LPT7', 'LPT8', 'LPT9')

$script:SupportsConvertFromJsonDateKind = $false
$convertFromJsonCmd = Get-Command -Name 'ConvertFrom-Json' -ErrorAction SilentlyContinue
if ($null -ne $convertFromJsonCmd -and $convertFromJsonCmd.Parameters.ContainsKey('DateKind')) {
    $dateKindParam = $convertFromJsonCmd.Parameters['DateKind']
    $paramType = $dateKindParam.ParameterType
    if ($null -ne $paramType -and (
        ($paramType.IsEnum -and ([Enum]::GetNames($paramType) -contains 'String')) -or
        ($paramType -eq [string])
    )) {
        $script:SupportsConvertFromJsonDateKind = $true
    }
}

function ConvertFrom-JsonPreserveDates {
    param([Parameter(Mandatory = $true)][string]$Json)
    if ($script:SupportsConvertFromJsonDateKind) {
        return ConvertFrom-Json -InputObject $Json -DateKind String
    }
    return ConvertFrom-Json -InputObject $Json
}

function Get-NormalizedUtcTimestampText {
    param($Value)
    if ($Value -is [string]) {
        return $Value
    }
    if ($Value -is [DateTime] -and $Value.Kind -eq [DateTimeKind]::Utc -and ($Value.Ticks % [TimeSpan]::TicksPerSecond) -eq 0) {
        return $Value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
    }
    return $null
}

function Assert-NoControlChars {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [AllowEmptyString()][string]$Value
    )
    if ($null -eq $Value) { return }
    foreach ($ch in $Value.ToCharArray()) {
        if ([char]::IsControl($ch)) {
            throw "Parameter -$Name cannot contain control characters or newlines."
        }
    }
}

function Assert-DriveLocalPath {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string]$ParamName = 'Path'
    )
    Assert-NoControlChars -Name $ParamName -Value $Path
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path.Length -gt $MaxPathLength -or $Path.StartsWith('\\', [StringComparison]::Ordinal) -or ($Path -notmatch '^[A-Za-z]:[\\/]')) {
        throw "Choose a local drive path ($ParamName, max $MaxPathLength chars): $Path"
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.Length -lt 3 -or $full.Length -gt $MaxPathLength -or $full[1] -ne ':' -or $full[2] -ne '\' -or ($full[0] -notmatch '[A-Za-z]')) {
        throw "Choose a local drive path ($ParamName, max $MaxPathLength chars): $Path"
    }
    $root = [IO.Path]::GetPathRoot($full)
    $drive = [IO.DriveInfo]::new($root)
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -and $drive.DriveType -ne [IO.DriveType]::Removable) {
        throw "Network or unsupported drive paths are not supported: $full"
    }
    return $full
}

function Assert-NoReparsePoints {
    param(
        [Parameter(Mandatory = $true)][string]$FullPath,
        [switch]$AllowMissingTail
    )
    $part = $FullPath
    while (-not [string]::IsNullOrEmpty($part)) {
        $attrs = ([IO.FileInfo]::new($part)).Attributes
        if ([int]$attrs -eq -1) {
            if (-not $AllowMissingTail) {
                throw "Path does not exist: $part"
            }
        }
        elseif (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Linked paths (reparse points) are not supported: $part"
        }
        $parent = [IO.Path]::GetDirectoryName($part)
        if ($parent -eq $part) { break }
        $part = $parent
    }
}

function Get-CanonicalTrimmedPath {
    param([Parameter(Mandatory = $true)][string]$FullPath)
    if ($FullPath.Length -gt 3) {
        return $FullPath.TrimEnd('\', '/')
    }
    return $FullPath
}

function Get-CanonicalProjectHash {
    param([Parameter(Mandatory = $true)][string]$CanonicalProjectPath)
    $upper = $CanonicalProjectPath.ToUpperInvariant()
    $utf8 = [Text.UTF8Encoding]::new($false).GetBytes($upper)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha.ComputeHash($utf8)
    }
    finally {
        $sha.Dispose()
    }
    return -join ($hashBytes | ForEach-Object { $_.ToString('x2', [Globalization.CultureInfo]::InvariantCulture) })
}

function Assert-SafeAgentId {
    param([string]$Id)
    Assert-NoControlChars -Name 'AgentId' -Value $Id
    if ([string]::IsNullOrEmpty($Id) -or $Id.Length -gt 64 -or $Id.EndsWith('.') -or $Id.Contains('..') -or ($Id -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z')) {
        throw "Invalid AgentId '$Id'. Use 1-64 ASCII letters, digits, '.', '_', or '-' starting with a letter or digit and not ending with '.'."
    }
    $dot = $Id.IndexOf('.')
    $baseName = if ($dot -ge 0) { $Id.Substring(0, $dot) } else { $Id }
    if ($ReservedDeviceNames -contains $baseName.ToUpperInvariant()) {
        throw "AgentId '$Id' uses a reserved device name."
    }
}

function Assert-BoundedText {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [AllowEmptyString()][string]$Value,
        [Parameter(Mandatory = $true)][int]$MaxLength,
        [switch]$AllowEmpty
    )
    if ($null -eq $Value) { $Value = '' }
    if (-not $AllowEmpty -and [string]::IsNullOrWhiteSpace($Value)) {
        throw "Parameter -$Name is required and cannot be blank."
    }
    if ($Value.Length -gt $MaxLength) {
        throw "Parameter -$Name exceeds $MaxLength characters."
    }
    Assert-NoControlChars -Name $Name -Value $Value
    return $Value.Trim()
}

function Try-ParseUtcTimestamp {
    param(
        [AllowEmptyString()][string]$Value,
        [ref]$ParsedUtc
    )
    if ([string]::IsNullOrEmpty($Value) -or $Value.Length -ne 20 -or ($Value -cnotmatch '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z\z')) {
        return $false
    }
    $dt = [DateTime]::MinValue
    $ok = [DateTime]::TryParseExact(
        $Value,
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal,
        [ref]$dt)
    if ($ok) {
        $ParsedUtc.Value = $dt
    }
    return $ok
}

function Get-AgentMutexName {
    param(
        [Parameter(Mandatory = $true)][string]$FeedDir,
        [Parameter(Mandatory = $true)][string]$Id
    )
    $key = $FeedDir.ToUpperInvariant() + '|' + $Id.ToLowerInvariant()
    $utf8 = [Text.UTF8Encoding]::new($false).GetBytes($key)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha.ComputeHash($utf8)
    }
    finally {
        $sha.Dispose()
    }
    $hex = -join ($hashBytes | ForEach-Object { $_.ToString('x2', [Globalization.CultureInfo]::InvariantCulture) })
    return 'Local\ProjectProgress.AgentStatus.' + $hex
}

function Invoke-WithAgentLock {
    param(
        [Parameter(Mandatory = $true)][string]$FeedDir,
        [Parameter(Mandatory = $true)][string]$Id,
        [Parameter(Mandatory = $true)][scriptblock]$Action
    )
    $mutexName = Get-AgentMutexName -FeedDir $FeedDir -Id $Id
    $mutex = [Threading.Mutex]::new($false, $mutexName)
    $acquired = $false
    try {
        try {
            $acquired = $mutex.WaitOne($LockTimeoutMs)
        }
        catch [Threading.AbandonedMutexException] {
            $acquired = $true
        }
        if (-not $acquired) {
            throw "Timed out waiting for exclusive lock on agent status '$Id'."
        }
        & $Action
    }
    finally {
        if ($acquired) {
            try { $mutex.ReleaseMutex() } catch { }
        }
        $mutex.Dispose()
    }
}

function Test-OwnRegularFile {
    param([Parameter(Mandatory = $true)][string]$Path)
    $info = [IO.FileInfo]::new($Path)
    $attrs = $info.Attributes
    if ([int]$attrs -eq -1) { return $false }
    return ($attrs -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory)) -eq 0
}

if ($Remove -and $InitializeFeed) {
    throw 'Specify either -Remove or -InitializeFeed, not both.'
}

# 1. Validate canonical local project path (no UNC, no reparse points, must be an existing directory).
$fullProject = Assert-DriveLocalPath -Path $ProjectPath -ParamName 'ProjectPath'
Assert-NoReparsePoints -FullPath $fullProject
$projectAttrs = ([IO.FileInfo]::new($fullProject)).Attributes
if ([int]$projectAttrs -eq -1 -or ($projectAttrs -band [IO.FileAttributes]::Directory) -eq 0) {
    throw "ProjectPath must be an existing local directory: $fullProject"
}
$canonicalProject = Get-CanonicalTrimmedPath -FullPath $fullProject
$projectHash = Get-CanonicalProjectHash -CanonicalProjectPath $canonicalProject

# 2. Resolve and validate local agents feed directory.
if ([string]::IsNullOrWhiteSpace($AgentsRoot)) {
    if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        throw 'LOCALAPPDATA is not set; specify -AgentsRoot.'
    }
    $AgentsRoot = Join-Path $env:LOCALAPPDATA 'ProjectProgress\agents'
}
$fullRoot = Get-CanonicalTrimmedPath -FullPath (Assert-DriveLocalPath -Path $AgentsRoot -ParamName 'AgentsRoot')
Assert-NoReparsePoints -FullPath $fullRoot -AllowMissingTail
$feedDir = Join-Path $fullRoot $projectHash
Assert-NoReparsePoints -FullPath $feedDir -AllowMissingTail
if ([IO.File]::Exists($feedDir)) {
    throw "Agent feed path is a file instead of a directory: $feedDir"
}

if ($InitializeFeed) {
    [IO.Directory]::CreateDirectory($feedDir) | Out-Null
    Assert-NoReparsePoints -FullPath $feedDir
    Write-Output $feedDir
    return
}

Assert-SafeAgentId -Id $AgentId
$targetPath = Join-Path $feedDir ($AgentId + '.json')

if ($Remove) {
    Invoke-WithAgentLock -FeedDir $feedDir -Id $AgentId -Action {
        Assert-NoReparsePoints -FullPath $feedDir -AllowMissingTail
        $targetAttrs = ([IO.FileInfo]::new($targetPath)).Attributes
        if ([int]$targetAttrs -ne -1) {
            if (($targetAttrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to remove a reparse point: $targetPath"
            }
            if (($targetAttrs -band [IO.FileAttributes]::Directory) -ne 0) {
                throw "Target path is a directory: $targetPath"
            }
            [IO.File]::Delete($targetPath)
        }
    }
    Write-Output $targetPath
    return
}

if ([string]::IsNullOrWhiteSpace($State)) {
    throw 'Parameter -State is required unless -Remove or -InitializeFeed is specified.'
}
Assert-NoControlChars -Name 'State' -Value $State
$cleanState = $State.Trim().ToLowerInvariant()
if ($cleanState -notin @('queued', 'running', 'testing', 'waiting', 'complete', 'failed')) {
    throw "Invalid State '$State'."
}
$cleanName = Assert-BoundedText -Name 'AgentName' -Value $AgentName -MaxLength 64
$cleanProvider = Assert-BoundedText -Name 'Provider' -Value $Provider -MaxLength 40
$cleanModel = Assert-BoundedText -Name 'Model' -Value $Model -MaxLength 64 -AllowEmpty
$cleanTask = Assert-BoundedText -Name 'Task' -Value $Task -MaxLength 120
$cleanDetail = Assert-BoundedText -Name 'StateDetail' -Value $StateDetail -MaxLength 60 -AllowEmpty
$cleanSource = Assert-BoundedText -Name 'Source' -Value $Source -MaxLength 64

$nowUtc = [DateTime]::UtcNow
if ([string]::IsNullOrWhiteSpace($ObservedAt)) {
    $observedUtc = [DateTime]::new($nowUtc.Year, $nowUtc.Month, $nowUtc.Day, $nowUtc.Hour, $nowUtc.Minute, $nowUtc.Second, [DateTimeKind]::Utc)
    $observedText = $observedUtc.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
}
else {
    Assert-NoControlChars -Name 'ObservedAt' -Value $ObservedAt
    $observedUtc = [DateTime]::MinValue
    if (-not (Try-ParseUtcTimestamp -Value $ObservedAt -ParsedUtc ([ref]$observedUtc))) {
        throw "ObservedAt must use UTC format YYYY-MM-DDTHH:MM:SSZ: $ObservedAt"
    }
    if ($observedUtc -gt $nowUtc.AddSeconds(30)) {
        throw "Future ObservedAt timestamps are rejected: $ObservedAt"
    }
    $observedText = $ObservedAt
}

$payload = [ordered]@{
    schemaVersion = 1
    projectPath   = $canonicalProject
    projectHash   = $projectHash
    agentId       = $AgentId
    agentName     = $cleanName
    provider      = $cleanProvider
    model         = $cleanModel
    task          = $cleanTask
    state         = $cleanState
    stateDetail   = $cleanDetail
    observedAt    = $observedText
    source        = $cleanSource
}
$json = $payload | ConvertTo-Json -Depth 2
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$jsonBytes = $utf8NoBom.GetBytes($json)
if ($jsonBytes.Length -gt $MaxFileBytes) {
    throw "Serialized JSON exceeds $MaxFileBytes bytes."
}

# Serialize per-agent writes under a short-timeout local mutex so strictly older events
# cannot overwrite newer records; identical-second updates are allowed (last-writer-wins
# under the lock) so rapid same-second lifecycle transitions succeed.
Invoke-WithAgentLock -FeedDir $feedDir -Id $AgentId -Action {
    Assert-NoReparsePoints -FullPath $fullRoot -AllowMissingTail
    Assert-NoReparsePoints -FullPath $feedDir -AllowMissingTail
    if ([IO.File]::Exists($feedDir)) {
        throw "Agent feed path is a file instead of a directory: $feedDir"
    }
    [IO.Directory]::CreateDirectory($feedDir) | Out-Null
    Assert-NoReparsePoints -FullPath $feedDir

    $targetInfo = [IO.FileInfo]::new($targetPath)
    $targetAttrs = $targetInfo.Attributes
    $targetExists = [int]$targetAttrs -ne -1
    if ($targetExists) {
        if (($targetAttrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Linked target status file is not supported: $targetPath"
        }
        if (($targetAttrs -band [IO.FileAttributes]::Directory) -ne 0) {
            throw "Target status path is a directory: $targetPath"
        }
        if ($targetInfo.Length -gt $MaxFileBytes) {
            throw "Existing status file '$targetPath' exceeds $MaxFileBytes bytes; remove it explicitly before republishing."
        }
        $existingBytes = [IO.File]::ReadAllBytes($targetPath)
        if ($existingBytes.Length -gt $MaxFileBytes) {
            throw "Existing status file '$targetPath' exceeds $MaxFileBytes bytes; remove it explicitly before republishing."
        }
        $utf8Strict = [Text.UTF8Encoding]::new($false, $true)
        try {
            $existingJson = $utf8Strict.GetString($existingBytes)
            $trimmedJson = $existingJson.TrimStart()
            if ([string]::IsNullOrEmpty($trimmedJson) -or $trimmedJson[0] -ne '{') {
                throw "JSON root must be an object."
            }
            $existingObj = ConvertFrom-JsonPreserveDates -Json $existingJson
        }
        catch {
            throw "Existing status file '$targetPath' is malformed JSON; remove it explicitly before republishing."
        }
        if ($existingObj -isnot [pscustomobject] -or $null -eq $existingObj.PSObject.Properties['observedAt']) {
            throw "Existing status file '$targetPath' is malformed (missing observedAt); remove it explicitly before republishing."
        }
        $existingObservedText = Get-NormalizedUtcTimestampText -Value $existingObj.PSObject.Properties['observedAt'].Value
        $existingObservedUtc = [DateTime]::MinValue
        if ([string]::IsNullOrEmpty($existingObservedText) -or -not (Try-ParseUtcTimestamp -Value $existingObservedText -ParsedUtc ([ref]$existingObservedUtc))) {
            throw "Existing status file '$targetPath' has an invalid ObservedAt timestamp; remove it explicitly before republishing."
        }
        if ($observedUtc -lt $existingObservedUtc) {
            throw "Rejected older ObservedAt '$observedText' for '$AgentId' (existing ObservedAt is '$existingObservedText')."
        }
    }
    else {
        $scanned = 0
        $jsonCount = 0
        foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($feedDir)) {
            if (++$scanned -gt $MaxFilesScanned) {
                throw "Agent feed directory exceeds $MaxFilesScanned entries; clean up feed directory first."
            }
            $entryName = [IO.Path]::GetFileName($entry)
            $entryInfo = [IO.FileInfo]::new($entry)
            $entryAttrs = $entryInfo.Attributes
            if ([int]$entryAttrs -eq -1) { continue }
            if (($entryAttrs -band [IO.FileAttributes]::Directory) -ne 0) { continue }
            if ($entryName.StartsWith('.', [StringComparison]::Ordinal) -and $entryName.EndsWith('.tmp', [StringComparison]::OrdinalIgnoreCase)) { continue }
            if ($entryName.EndsWith('.json', [StringComparison]::OrdinalIgnoreCase)) {
                $jsonCount++
                if ($jsonCount -ge $MaxAgentFiles) {
                    throw "Agent feed already has $MaxAgentFiles files; remove stale/completed agent files first."
                }
            }
        }
    }

    $opId = [Guid]::NewGuid().ToString('N')
    $tmpPath = Join-Path $feedDir ('.{0}.{1}.tmp' -f $AgentId, $opId)
    $backupPath = Join-Path $feedDir ('.{0}.{1}.bak.tmp' -f $AgentId, $opId)
    $replaceSucceeded = $false
    try {
        if (([int]([IO.FileInfo]::new($tmpPath)).Attributes -ne -1) -or
            ([int]([IO.FileInfo]::new($backupPath)).Attributes -ne -1)) {
            throw "Temporary staging path already exists in '$feedDir'."
        }
        [IO.File]::WriteAllBytes($tmpPath, $jsonBytes)
        if ($targetExists) {
            [IO.File]::Replace($tmpPath, $targetPath, $backupPath)
            $replaceSucceeded = $true
        }
        else {
            [IO.File]::Move($tmpPath, $targetPath)
        }
    }
    catch {
        if (-not $replaceSucceeded -and -not [IO.File]::Exists($targetPath) -and (Test-OwnRegularFile -Path $backupPath)) {
            try { [IO.File]::Move($backupPath, $targetPath) } catch { }
        }
        throw
    }
    finally {
        if (Test-OwnRegularFile -Path $tmpPath) {
            try { [IO.File]::Delete($tmpPath) } catch { }
        }
        if ($replaceSucceeded -and (Test-OwnRegularFile -Path $backupPath)) {
            try { [IO.File]::Delete($backupPath) } catch { }
        }
    }
}

Write-Output $targetPath
