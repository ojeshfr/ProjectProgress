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

    [switch]$InitializeFeed,

    [switch]$ArchiveCompleted
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$MaxAgentFiles = 32
$MaxArchiveEntries = 256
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
        [string]$Id,
        [switch]$ProjectLock
    )
    $key = $FeedDir.ToUpperInvariant()
    if (-not $ProjectLock) { $key += '|' + $Id.ToLowerInvariant() }
    $utf8 = [Text.UTF8Encoding]::new($false).GetBytes($key)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha.ComputeHash($utf8)
    }
    finally {
        $sha.Dispose()
    }
    $hex = -join ($hashBytes | ForEach-Object { $_.ToString('x2', [Globalization.CultureInfo]::InvariantCulture) })
    if ($ProjectLock) { return 'Local\ProjectProgress.AgentFeed.' + $hex }
    return 'Local\ProjectProgress.AgentStatus.' + $hex
}

function Invoke-WithFeedLock {
    param(
        [Parameter(Mandatory = $true)][string]$FeedDir,
        [string]$Id,
        [Parameter(Mandatory = $true)][scriptblock]$Action
    )
    # Every publisher takes the feed lock first, then the existing agent lock.
    $names = @(Get-AgentMutexName -FeedDir $FeedDir -ProjectLock)
    if ($Id) { $names += Get-AgentMutexName -FeedDir $FeedDir -Id $Id }
    $held = [Collections.Generic.List[Threading.Mutex]]::new()
    try {
        foreach ($name in $names) {
            $mutex = [Threading.Mutex]::new($false, $name)
            $acquired = $false
            try {
                try { $acquired = $mutex.WaitOne($LockTimeoutMs) }
                catch [Threading.AbandonedMutexException] { $acquired = $true }
                if (-not $acquired) { throw 'Timed out waiting for an exclusive agent status lock.' }
                $held.Add($mutex)
            }
            finally { if (-not $acquired) { $mutex.Dispose() } }
        }
        & $Action
    }
    finally {
        for ($i = $held.Count - 1; $i -ge 0; $i--) {
            try { $held[$i].ReleaseMutex() }
            finally { $held[$i].Dispose() }
        }
    }
}

function Test-OwnRegularFile {
    param([Parameter(Mandatory = $true)][string]$Path)
    $info = [IO.FileInfo]::new($Path)
    $attrs = $info.Attributes
    if ([int]$attrs -eq -1) { return $false }
    return ($attrs -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory)) -eq 0
}

function Read-CompletedStatus {
    param([string]$Path, [string]$ExpectedId)

    Assert-SafeAgentId -Id $ExpectedId
    Assert-NoReparsePoints -FullPath $Path
    if (-not (Test-OwnRegularFile -Path $Path)) { throw 'Expected a regular status file.' }

    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $size = $stream.Length
        if ($size -lt 1 -or $size -gt $MaxFileBytes) { throw 'Invalid status file size.' }
        $bytes = [byte[]]::new([int]$size)
        $offset = 0
        while ($offset -lt $bytes.Length) {
            $read = $stream.Read($bytes, $offset, $bytes.Length - $offset)
            if ($read -eq 0) { throw 'Status file ended before its declared size.' }
            $offset += $read
        }
    }
    finally { $stream.Dispose() }

    $raw = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
    # The publisher writes a flat JSON object. Validate its keys before ConvertFrom-Json merges duplicates.
    $jsonString = '"(?:[^"\\\x00-\x1f]|\\(?:["\\/bfnrt]|u[0-9A-Fa-f]{4}))*"'
    $pair = '"(?<key>[A-Za-z]+)"\s*:\s*(?:' + $jsonString + '|1)'
    $shape = [regex]::Match($raw, '\A\s*\{\s*' + $pair + '(?:\s*,\s*' + $pair + ')*\s*\}\s*\z',
        [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromMilliseconds(100))
    if (-not $shape.Success) { throw 'Expected a flat status object.' }
    $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($key in $shape.Groups['key'].Captures) {
        if (-not $keys.Add($key.Value)) { throw 'Duplicate status property.' }
    }
    $record = ConvertFrom-JsonPreserveDates -Json $raw
    if ($record -isnot [pscustomobject]) { throw 'Expected a status object.' }

    $fields = @('schemaVersion', 'projectPath', 'projectHash', 'agentId', 'agentName',
        'provider', 'model', 'task', 'state', 'stateDetail', 'observedAt', 'source')
    $fieldCount = 0
    foreach ($property in $record.PSObject.Properties) {
        if ($fields -cnotcontains $property.Name) { throw 'Unknown status property.' }
        $fieldCount++
    }
    if ($fieldCount -ne $fields.Count -or
        ($record.schemaVersion -isnot [int] -and $record.schemaVersion -isnot [long]) -or
        $record.schemaVersion -ne 1) { throw 'Invalid status schema.' }
    if ($record.projectPath -isnot [string] -or $record.projectHash -isnot [string] -or
        $record.agentId -isnot [string] -or
        -not [string]::Equals($record.projectPath, $canonicalProject, [StringComparison]::OrdinalIgnoreCase) -or
        $record.projectHash -cne $projectHash -or
        -not [string]::Equals($record.agentId, $ExpectedId, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Status identity does not match the project and filename.'
    }
    Assert-SafeAgentId -Id $record.agentId
    if ($record.state -isnot [string] -or $record.state -cnotin @('complete', 'failed')) { throw 'Status is not complete or failed.' }
    $limits = @{agentName = 64; provider = 40; model = 64; task = 120; stateDetail = 60; source = 64}
    foreach ($field in $limits.Keys) {
        $value = $record.PSObject.Properties[$field].Value
        if ($value -isnot [string]) { throw 'Invalid status text field.' }
        [void](Assert-BoundedText -Name $field -Value $value -MaxLength $limits[$field] -AllowEmpty:($field -in @('model', 'stateDetail')))
    }
    $timestamp = Get-NormalizedUtcTimestampText -Value $record.observedAt
    $utc = [DateTime]::MinValue
    if (-not (Try-ParseUtcTimestamp -Value $timestamp -ParsedUtc ([ref]$utc))) { throw 'Invalid status timestamp.' }
    return $utc
}

function Get-ArchiveState {
    param([string]$ArchiveDir, [string]$Id)

    $attrs = ([IO.FileInfo]::new($ArchiveDir)).Attributes
    if ([int]$attrs -eq -1) { return @{ Exists = $false; Count = 0; Latest = [DateTime]::MinValue } }
    Assert-NoReparsePoints -FullPath $ArchiveDir
    if (($attrs -band [IO.FileAttributes]::Directory) -eq 0) { throw 'The completed status archive must be a directory.' }

    $count = 0
    $latest = [DateTime]::MinValue
    $prefix = $Id + '~'
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($ArchiveDir)) {
        if (++$count -gt $MaxArchiveEntries) { throw 'The completed status archive exceeds its entry limit.' }
        $name = [IO.Path]::GetFileName($entry)
        if (-not $name.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
        try {
            $suffix = $name.Substring($prefix.Length)
            if ($suffix -cnotmatch '^([0-9]{8}T[0-9]{6}Z)~[0-9a-f]{32}\.json\z') { throw 'Invalid archive filename.' }
            $fileTimestamp = $Matches[1]
            $utc = Read-CompletedStatus -Path $entry -ExpectedId $Id
            if ($fileTimestamp -cne $utc.ToString("yyyyMMdd'T'HHmmss'Z'", [Globalization.CultureInfo]::InvariantCulture)) {
                throw 'Archive timestamp does not match the payload.'
            }
            if ($utc -gt $latest) { $latest = $utc }
        }
        catch { throw "Invalid completed archive history for agent '$Id'." }
    }
    return @{ Exists = $true; Count = $count; Latest = $latest }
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
    Invoke-WithFeedLock -FeedDir $feedDir -Action {
        Assert-NoReparsePoints -FullPath $feedDir -AllowMissingTail
        [IO.Directory]::CreateDirectory($feedDir) | Out-Null
        Assert-NoReparsePoints -FullPath $feedDir
    }
    Write-Output $feedDir
    return
}

Assert-SafeAgentId -Id $AgentId
$targetPath = Join-Path $feedDir ($AgentId + '.json')

if ($Remove) {
    Invoke-WithFeedLock -FeedDir $feedDir -Id $AgentId -Action {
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

# Serialize feed mutations and per-agent writes so strictly older events
# cannot overwrite newer records; identical-second updates are allowed (last-writer-wins
# under the lock) so rapid same-second lifecycle transitions succeed.
Invoke-WithFeedLock -FeedDir $feedDir -Id $AgentId -Action {
    Assert-NoReparsePoints -FullPath $fullRoot -AllowMissingTail
    Assert-NoReparsePoints -FullPath $feedDir -AllowMissingTail
    if ([IO.File]::Exists($feedDir)) {
        throw "Agent feed path is a file instead of a directory: $feedDir"
    }
    [IO.Directory]::CreateDirectory($feedDir) | Out-Null
    Assert-NoReparsePoints -FullPath $feedDir

    $archiveDir = Join-Path $feedDir '.completed-archive'
    $archive = Get-ArchiveState -ArchiveDir $archiveDir -Id $AgentId
    if ($observedUtc -lt $archive.Latest) {
        throw "Rejected older ObservedAt '$observedText' for '$AgentId' (completed archive contains a newer status)."
    }
    $archiveSource = $null
    $archiveId = $null
    $archiveUtc = [DateTime]::MaxValue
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
        $statusPaths = [Collections.Generic.List[string]]::new()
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
                if ($ArchiveCompleted) { $statusPaths.Add($entry) }
                if (-not $ArchiveCompleted -and $jsonCount -ge $MaxAgentFiles) {
                    throw "Agent feed already has $MaxAgentFiles files; remove stale/completed agent files first."
                }
            }
        }
        if ($ArchiveCompleted -and $jsonCount -ge $MaxAgentFiles) {
            if ($jsonCount -gt $MaxAgentFiles) { throw 'The feed already exceeds the agent file limit.' }
            if ($archive.Count -ge $MaxArchiveEntries) { throw 'The completed status archive is full.' }
            if (-not $archive.Exists -and $scanned -ge $MaxFilesScanned) {
                throw 'There is no room in the feed directory for the completed status archive.'
            }
            $cutoff = [DateTime]::UtcNow.AddHours(-1)
            foreach ($entry in $statusPaths) {
                $id = [IO.Path]::GetFileNameWithoutExtension($entry)
                try { $utc = Read-CompletedStatus -Path $entry -ExpectedId $id }
                catch { continue }
                if ($utc -lt $cutoff -and ($utc -lt $archiveUtc -or
                    ($utc -eq $archiveUtc -and [StringComparer]::Ordinal.Compare($entry, $archiveSource) -lt 0))) {
                    $archiveSource = $entry
                    $archiveId = $id
                    $archiveUtc = $utc
                }
            }
            if ($null -eq $archiveSource) { throw 'Agent feed is full and has no eligible completed status to archive.' }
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
            if ($null -ne $archiveSource) {
                Assert-NoReparsePoints -FullPath $archiveDir -AllowMissingTail
                $date = $archiveUtc.ToString("yyyyMMdd'T'HHmmss'Z'", [Globalization.CultureInfo]::InvariantCulture)
                $leaf = '{0}~{1}~{2}.json' -f $archiveId, $date, $opId
                $archivedPath = Join-Path $archiveDir $leaf
                if ($archivedPath.Length -gt $MaxPathLength) { throw 'Completed archive path is too long.' }
                [IO.Directory]::CreateDirectory($archiveDir) | Out-Null
                Assert-NoReparsePoints -FullPath $archiveDir
                # Recheck the candidate after staging. Move preserves its exact bytes and refuses to overwrite.
                if ((Read-CompletedStatus -Path $archiveSource -ExpectedId $archiveId) -ne $archiveUtc) {
                    throw 'Completed status changed before archiving.'
                }
                [IO.File]::Move($archiveSource, $archivedPath)
            }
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
