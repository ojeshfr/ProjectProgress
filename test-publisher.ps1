#requires -Version 5.1
<#
.SYNOPSIS
    Isolated smoke test for publish-agent-status.ps1 using temporary directories only.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$publisher = Join-Path $PSScriptRoot 'publish-agent-status.ps1'
if (-not (Test-Path -LiteralPath $publisher -PathType Leaf)) {
    throw "Publisher script not found: $publisher"
}

$systemTempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$tempLeafName = 'pp-publisher-smoke-' + [Guid]::NewGuid().ToString('N')
$tempRoot = [IO.Path]::GetFullPath((Join-Path $systemTempRoot $tempLeafName))
if ([IO.Directory]::Exists($tempRoot) -or [IO.File]::Exists($tempRoot)) {
    throw "Generated temp fixture root already exists: $tempRoot"
}
$resolvedTempParent = [IO.Path]::GetDirectoryName($tempRoot)
if ($null -eq $resolvedTempParent -or -not [string]::Equals($resolvedTempParent.TrimEnd('\', '/'), $systemTempRoot.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase)) {
    throw "Generated temp fixture root is not a direct child of system temp root: $tempRoot"
}
$expectedTempRoot = $tempRoot
$createdTempRoot = $false
$projA = Join-Path $tempRoot 'proj-a'
$projB = Join-Path $tempRoot 'proj-b'
$agentsRoot = Join-Path $tempRoot 'agents-root'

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

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw "Publisher smoke assertion failed: $Message"
    }
}

function Assert-Throws {
    param([scriptblock]$Action, [string]$Message, [string]$MessageLike = '')
    $threw = $false
    $caughtMessage = ''
    try {
        & $Action | Out-Null
    }
    catch {
        $threw = $true
        $caughtMessage = $_.Exception.Message
    }
    if (-not $threw) {
        throw "Expected exception was not thrown: $Message"
    }
    if (-not [string]::IsNullOrEmpty($MessageLike) -and ($caughtMessage -notlike $MessageLike)) {
        throw "Expected exception matching '$MessageLike' for $Message, got: $caughtMessage"
    }
}

function Read-JsonFile {
    param([string]$Path)
    $raw = [IO.File]::ReadAllText($Path, [Text.UTF8Encoding]::new($false))
    if ($script:SupportsConvertFromJsonDateKind) {
        return ConvertFrom-Json -InputObject $raw -DateKind String
    }
    return ConvertFrom-Json -InputObject $raw
}

try {
    [IO.Directory]::CreateDirectory($tempRoot) | Out-Null
    $createdTempRoot = $true
    [IO.Directory]::CreateDirectory($projA) | Out-Null
    [IO.Directory]::CreateDirectory($projB) | Out-Null
    [IO.Directory]::CreateDirectory($agentsRoot) | Out-Null

    # 1. Initialize empty feed in isolated temp root (never live %LOCALAPPDATA%).
    $feedDir = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -InitializeFeed
    Assert-True ($feedDir.StartsWith($agentsRoot, [StringComparison]::OrdinalIgnoreCase)) "Feed escaped temp root: $feedDir"
    Assert-True ([IO.Directory]::Exists($feedDir)) 'InitializeFeed did not create feed directory.'
    Assert-True (@(Get-ChildItem -LiteralPath $feedDir -Force).Count -eq 0) 'Initialized feed was not empty.'

    # 2. Lifecycle transitions + ValidateSet case normalization + atomic replace without null backup error.
    $target1 = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' `
        -AgentName 'Worker One' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
        -Task 'Queue job' -State 'Queued' -ObservedAt '2026-12-29T10:00:00Z' -Source 'smoke'
    Assert-True ([IO.File]::Exists($target1)) 'Initial queued record missing.'
    $rec = Read-JsonFile $target1
    Assert-True ($rec.state -ceq 'queued') "Expected lowercase 'queued', got '$($rec.state)'."
    Assert-True ($rec.schemaVersion -eq 1) 'Unexpected schemaVersion.'

    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' `
        -AgentName 'Worker One' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
        -Task 'Implement fix' -State 'Running' -ObservedAt '2026-12-29T10:01:00Z' -Source 'smoke'
    $rec = Read-JsonFile $target1
    Assert-True ($rec.state -ceq 'running') "Expected lowercase 'running', got '$($rec.state)'."

    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' `
        -AgentName 'Worker One' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
        -Task 'Run suite' -State 'TESTING' -ObservedAt '2026-12-29T10:02:00Z' -Source 'smoke'
    $rec = Read-JsonFile $target1
    Assert-True ($rec.state -ceq 'testing') "Expected lowercase 'testing', got '$($rec.state)'."

    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' `
        -AgentName 'Worker One' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
        -Task 'Await review' -State 'Waiting' -StateDetail 'approve' -ObservedAt '2026-12-29T10:03:00Z' -Source 'smoke'
    $rec = Read-JsonFile $target1
    Assert-True ($rec.state -ceq 'waiting' -and $rec.stateDetail -ceq 'approve') 'Waiting state/detail mismatch.'

    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' `
        -AgentName 'Worker One' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
        -Task 'Verified done' -State 'COMPLETE' -ObservedAt '2026-12-29T10:04:00Z' -Source 'smoke'
    $rec = Read-JsonFile $target1
    Assert-True ($rec.state -ceq 'complete') "Expected lowercase 'complete', got '$($rec.state)'."
    Assert-True (@(Get-ChildItem -LiteralPath $feedDir -Filter '*.tmp' -Force).Count -eq 0) 'Temporary/backup files were left behind after replace.'

    # 3. Identical-second update is permitted (documented last-writer-wins within same UTC second).
    $sameSecTarget = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-same-sec' `
        -AgentName 'Fast Worker' -Provider 'coordinator' -Task 'Start' -State 'running' `
        -ObservedAt '2026-12-29T10:04:00Z' -Source 'smoke'
    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-same-sec' `
        -AgentName 'Fast Worker' -Provider 'coordinator' -Task 'Done' -State 'complete' `
        -ObservedAt '2026-12-29T10:04:00Z' -Source 'smoke'
    $recSameSec = Read-JsonFile $sameSecTarget
    Assert-True ($recSameSec.state -ceq 'complete') 'Identical-second transition failed.'

    # 4. Strictly older ObservedAt event is rejected and never overwrites newer complete record.
    Assert-Throws -Action {
        & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' `
            -AgentName 'Worker One' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
            -Task 'Stale running event' -State 'running' -ObservedAt '2026-12-29T10:03:59Z' -Source 'smoke'
    } -Message 'Older ObservedAt overwriting complete status' -MessageLike '*Rejected older ObservedAt*'
    $recAfterOlder = Read-JsonFile $target1
    if ($script:SupportsConvertFromJsonDateKind) {
        Assert-True ($recAfterOlder.observedAt -is [string]) "Expected observedAt to remain [string] when ConvertFrom-Json -DateKind String is supported; got $($recAfterOlder.observedAt.GetType().FullName)."
    }
    $afterOlderObservedAt = Get-NormalizedUtcTimestampText -Value $recAfterOlder.observedAt
    Assert-True ($recAfterOlder.state -ceq 'complete' -and $afterOlderObservedAt -ceq '2026-12-29T10:04:00Z') `
        "Rejected older event modified existing complete record (state='$($recAfterOlder.state)', observedAt='$afterOlderObservedAt')."

    # 4b. Malformed or non-strict-UTC prior files fail closed instead of being silently overwritten.
    $malformedId = 'agent-malformed'
    $malformedPath = Join-Path $feedDir ($malformedId + '.json')
    $malformedPayloads = @(
        '{not-json',
        '[]',
        '{"schemaVersion":1}',
        '{"observedAt":"12/29/2026 10:04:00"}',
        '{"observedAt":"2026-12-29T10:04:00+00:00"}',
        '{"observedAt":"2026-12-29T10:04:00.500Z"}'
    )
    foreach ($badPayload in $malformedPayloads) {
        [IO.File]::WriteAllText($malformedPath, $badPayload, [Text.UTF8Encoding]::new($false))
        Assert-Throws -Action {
            & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId $malformedId `
                -AgentName 'Malformed Check' -Provider 'coordinator' `
                -Task 'Must fail closed' -State 'running' -ObservedAt '2026-12-29T10:04:01Z' -Source 'smoke'
        } -Message "Malformed prior payload '$badPayload'" -MessageLike '*Existing status file*'
        $preserved = [IO.File]::ReadAllText($malformedPath, [Text.UTF8Encoding]::new($false))
        Assert-True ($preserved -ceq $badPayload) "Malformed prior file was altered for payload '$badPayload'."
    }
    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId $malformedId -Remove
    Assert-True (-not [IO.File]::Exists($malformedPath)) 'Failed to remove malformed prior test fixture.'

    # 5. Concurrent separate IDs and concurrent race on the same ID.
    $tasks = @(
        @{ Id = 'conc-a'; State = 'running';  Ts = '2026-12-29T10:05:00Z'; AllowOlderReject = $false },
        @{ Id = 'conc-b'; State = 'testing';  Ts = '2026-12-29T10:05:01Z'; AllowOlderReject = $false },
        @{ Id = 'conc-c'; State = 'queued';   Ts = '2026-12-29T10:05:02Z'; AllowOlderReject = $true },
        @{ Id = 'conc-c'; State = 'complete'; Ts = '2026-12-29T10:05:03Z'; AllowOlderReject = $false }
    )
    $pool = [RunspaceFactory]::CreateRunspacePool(1, 4)
    $pool.Open()
    $workers = @()
    try {
        foreach ($item in $tasks) {
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            [void]$ps.AddScript({
                param($pub, $p, $r, $id, $st, $ts)
                & $pub -ProjectPath $p -AgentsRoot $r -AgentId $id -AgentName $id -Provider 'coordinator' -Task "Concurrent $id" -State $st -ObservedAt $ts -Source 'smoke'
            }).AddArgument($publisher).AddArgument($projA).AddArgument($agentsRoot).AddArgument($item.Id).AddArgument($item.State).AddArgument($item.Ts)
            $workers += [pscustomobject]@{ Pipe = $ps; Handle = $ps.BeginInvoke(); AllowOlderReject = $item.AllowOlderReject }
        }
        foreach ($w in $workers) {
            try {
                $null = $w.Pipe.EndInvoke($w.Handle)
                if ($w.Pipe.HadErrors) {
                    throw ($w.Pipe.Streams.Error[0].ToString())
                }
            }
            catch {
                if (-not ($w.AllowOlderReject -and $_.Exception.Message -like '*Rejected older ObservedAt*')) {
                    throw
                }
            }
            finally {
                $w.Pipe.Dispose()
            }
        }
    }
    finally {
        $pool.Close()
        $pool.Dispose()
    }
    Assert-True ((Read-JsonFile (Join-Path $feedDir 'conc-a.json')).state -ceq 'running') 'Concurrent ID conc-a mismatch.'
    Assert-True ((Read-JsonFile (Join-Path $feedDir 'conc-b.json')).state -ceq 'testing') 'Concurrent ID conc-b mismatch.'
    $concC = Read-JsonFile (Join-Path $feedDir 'conc-c.json')
    $concCObservedAt = Get-NormalizedUtcTimestampText -Value $concC.observedAt
    Assert-True ($concC.state -ceq 'complete' -and $concCObservedAt -ceq '2026-12-29T10:05:03Z') `
        "Concurrent same-ID conc-c did not settle on newest complete record (state='$($concC.state)', observedAt='$concCObservedAt')."
    Assert-True (@(Get-ChildItem -LiteralPath $feedDir -Filter '*.tmp' -Force).Count -eq 0) 'Temp files remained after concurrent writes.'

    # 6. Remove on test record (and idempotent second remove).
    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' -Remove
    Assert-True (-not [IO.File]::Exists($target1)) 'Remove did not delete test record.'
    $null = & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'agent-1' -Remove

    # 7. Invalid values rejected.
    Assert-Throws {
        & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'bad-enum' -AgentName 'X' -Provider 'p' -Task 't' -State 'active'
    } 'Invalid state enum'
    foreach ($badId in @('', 'agent.', 'bad..id', 'bad id', 'CON', 'CON.foo', 'AUX.x', 'COM1.x', 'LPT9.x', ('a' * 65))) {
        Assert-Throws {
            & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId $badId -AgentName 'X' -Provider 'p' -Task 't' -State 'running'
        } "Unsafe AgentId '$badId'"
    }
    Assert-Throws {
        & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'bad-ctrl' -AgentName 'X' -Provider 'p' -Task "line1`nline2" -State 'running'
    } 'Control character in Task'
    Assert-Throws {
        & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'bad-len' -AgentName 'X' -Provider 'p' -Task ('x' * 121) -State 'running'
    } 'Oversized Task'
    Assert-Throws {
        $future = [DateTime]::UtcNow.AddMinutes(5).ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
        & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'bad-future' -AgentName 'X' -Provider 'p' -Task 't' -State 'running' -ObservedAt $future
    } 'Future ObservedAt'
    Assert-Throws {
        & $publisher -ProjectPath $projA -AgentsRoot $agentsRoot -AgentId 'bad-ts' -AgentName 'X' -Provider 'p' -Task 't' -State 'running' -ObservedAt "2026-12-29T10:00:00Z`n"
    } 'Newline in ObservedAt'
    Assert-Throws {
        & $publisher -ProjectPath '\\server\share\repo' -AgentsRoot $agentsRoot -AgentId 'bad-unc' -AgentName 'X' -Provider 'p' -Task 't' -State 'running'
    } 'UNC ProjectPath'

    # 8. Bounded feed count enforcement (32 agent files max, 64 directory entries max).
    $feedB = & $publisher -ProjectPath $projB -AgentsRoot $agentsRoot -InitializeFeed
    Assert-True ($feedB.StartsWith($agentsRoot, [StringComparison]::OrdinalIgnoreCase)) "Feed B escaped temp root: $feedB"
    for ($i = 1; $i -le 32; $i++) {
        $id = 'cap-{0:D2}' -f $i
        $null = & $publisher -ProjectPath $projB -AgentsRoot $agentsRoot -AgentId $id -AgentName $id -Provider 'p' -Task 't' -State 'queued'
    }
    Assert-Throws {
        & $publisher -ProjectPath $projB -AgentsRoot $agentsRoot -AgentId 'cap-33' -AgentName 'Overflow' -Provider 'p' -Task 't' -State 'queued'
    } '33rd agent file exceeding MaxAgentFiles'
    # The opt-in must still refuse a full feed with no eligible terminal record.
    Assert-Throws {
        & $publisher -ProjectPath $projB -AgentsRoot $agentsRoot -AgentId 'cap-33' -AgentName 'Overflow' -Provider 'p' -Task 't' -State 'queued' -ArchiveCompleted
    } 'Full feed without eligible records' '*no eligible completed status*'
    $linkedArchive = Join-Path $feedB '.completed-archive'
    Assert-True (-not [IO.Directory]::Exists($linkedArchive)) 'An archive was created without an eligible record.'
    $junctionTarget = Join-Path $tempRoot 'junction-target'
    [IO.Directory]::CreateDirectory($junctionTarget) | Out-Null
    New-Item -ItemType Junction -Path $linkedArchive -Target $junctionTarget | Out-Null
    try {
        Assert-Throws {
            & $publisher -ProjectPath $projB -AgentsRoot $agentsRoot -AgentId 'cap-33' -AgentName 'Overflow' -Provider 'p' -Task 't' -State 'queued' -ArchiveCompleted
        } 'Linked archive' '*reparse points*'
        Assert-True (@([IO.Directory]::EnumerateFileSystemEntries($junctionTarget)).Count -eq 0) 'The publisher followed the archive junction.'
    }
    finally { [IO.Directory]::Delete($linkedArchive) }

    for ($i = 1; $i -le 33; $i++) {
        [IO.File]::WriteAllText((Join-Path $feedB ('extra-{0:D2}.txt' -f $i)), 'x')
    }
    Assert-Throws {
        & $publisher -ProjectPath $projB -AgentsRoot $agentsRoot -AgentId 'cap-33' -AgentName 'OverflowDir' -Provider 'p' -Task 't' -State 'queued'
    } '65th directory entry exceeding MaxFilesScanned'

    # 9. Retention moves only an eligible record and preserves the complete file.
    $retentionProject = Join-Path $tempRoot 'proj-retention'
    [IO.Directory]::CreateDirectory($retentionProject) | Out-Null
    $retentionFeed = & $publisher -ProjectPath $retentionProject -AgentsRoot $agentsRoot -InitializeFeed
    $archiveDir = Join-Path $retentionFeed '.completed-archive'
    $clock = [DateTime]::UtcNow
    function Publish-RetentionFixture {
        param([string]$Id, [string]$State, [int]$MinutesAgo, [switch]$OptIn)
        $stamp = $clock.AddMinutes(-$MinutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
        & $publisher -ProjectPath $retentionProject -AgentsRoot $agentsRoot -AgentId $Id -AgentName $Id -Provider 'coordinator' -Task 'Retention fixture' -State $State -ObservedAt $stamp -ArchiveCompleted:$OptIn
    }

    $oldest = Publish-RetentionFixture 'oldest' 'complete' 240
    $failed = Publish-RetentionFixture 'older-failed' 'failed' 120
    $young = Publish-RetentionFixture 'young' 'complete' 15
    $running = Publish-RetentionFixture 'running' 'running' 360
    $waiting = Publish-RetentionFixture 'waiting' 'waiting' 360
    $bad = Join-Path $retentionFeed 'broken.json'
    [IO.File]::WriteAllText($bad, '{"state":"complete","observedAt":"2000-01-01T00:00:00Z"}')
    $unknown = Publish-RetentionFixture 'unknown' 'complete' 360
    $unknownText = [IO.File]::ReadAllText($unknown).Replace('"complete"', '"unknown"')
    [IO.File]::WriteAllText($unknown, $unknownText)
    for ($i = 1; $i -le 25; $i++) {
        $null = Publish-RetentionFixture ('queued-{0:D2}' -f $i) 'queued' 90
    }
    $initialBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($oldest))
    $initialHash = (Get-FileHash -LiteralPath $oldest -Algorithm SHA256).Hash
    $protected = @($failed, $young, $running, $waiting, $bad, $unknown)
    $protectedHashes = @{}
    foreach ($path in $protected) { $protectedHashes[$path] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }

    Assert-Throws { Publish-RetentionFixture 'fresh' 'running' 0 } 'Default refusal with an eligible record' '*already has 32 files*'
    Assert-True (-not [IO.Directory]::Exists($archiveDir)) 'Default publishing created an archive.'
    $fresh = Publish-RetentionFixture 'fresh' 'running' 0 -OptIn
    $archives = @([IO.Directory]::EnumerateFileSystemEntries($archiveDir))
    Assert-True ($archives.Count -eq 1 -and -not [IO.File]::Exists($oldest)) 'Retention did not move exactly the oldest eligible record.'
    $firstArchive = $archives[0]
    Assert-True ([IO.Path]::GetFileName($firstArchive) -cmatch '^oldest~[0-9]{8}T[0-9]{6}Z~[0-9a-f]{32}\.json\z') 'Invalid archive filename.'
    Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($firstArchive)) -ceq $initialBytes) 'Archived payload bytes changed.'
    Assert-True ((Get-FileHash -LiteralPath $firstArchive -Algorithm SHA256).Hash -ceq $initialHash) 'Archived hash changed.'
    Assert-True ((Read-JsonFile $fresh).state -ceq 'running') 'New status was not published.'
    foreach ($path in $protected) {
        Assert-True ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ceq $protectedHashes[$path]) 'A non-selected record changed.'
    }
    Assert-Throws { Publish-RetentionFixture 'OLDEST' 'queued' 241 } 'Stale archived ID without opt-in' '*Rejected older ObservedAt*'
    $null = & $publisher -ProjectPath $retentionProject -AgentsRoot $agentsRoot -AgentId 'fresh' -Remove
    Assert-True (-not [IO.File]::Exists($fresh) -and [IO.File]::Exists($firstArchive)) 'Remove touched the archive or kept the live record.'
    $poisoned = Join-Path $archiveDir 'oldest~bad-name.json'
    [IO.File]::WriteAllText($poisoned, '{}')
    Assert-Throws { Publish-RetentionFixture 'oldest' 'complete' 180 } 'Malformed matching archive filename' '*Invalid completed archive history*'
    [IO.File]::Delete($poisoned)

    $oldest = Publish-RetentionFixture 'oldest' 'complete' 180
    $secondHash = (Get-FileHash -LiteralPath $oldest -Algorithm SHA256).Hash
    $fresh = Publish-RetentionFixture 'fresh' 'running' 0 -OptIn
    $archives = @([IO.Directory]::EnumerateFileSystemEntries($archiveDir))
    Assert-True ($archives.Count -eq 2 -and -not [IO.File]::Exists($oldest)) 'Rearchiving did not produce a distinct record.'
    $secondArchive = @($archives | Where-Object { $_ -cne $firstArchive })[0]
    Assert-True ((Get-FileHash -LiteralPath $firstArchive -Algorithm SHA256).Hash -ceq $initialHash) 'First archived record was overwritten.'
    Assert-True ((Get-FileHash -LiteralPath $secondArchive -Algorithm SHA256).Hash -ceq $secondHash) 'Second archived record was altered.'
    Assert-Throws { Publish-RetentionFixture 'oldest' 'running' 200 -OptIn } 'Stale event compared with newest archive' '*Rejected older ObservedAt*'

    # Matching history must agree with the timestamp encoded in its name.
    $mismatched = Join-Path $archiveDir ('oldest~20000101T000000Z~{0}.json' -f [Guid]::NewGuid().ToString('N'))
    [IO.File]::Copy($firstArchive, $mismatched)
    Assert-Throws { Publish-RetentionFixture 'oldest' 'running' 0 } 'Timestamp mismatch in matching history' '*Invalid completed archive history*'
    [IO.File]::Delete($mismatched)

    $fillers = @()
    for ($i = 0; $i -lt 254; $i++) {
        $filler = Join-Path $archiveDir ('filler-{0:D3}.txt' -f $i)
        [IO.File]::WriteAllText($filler, 'fixture capacity marker')
        $fillers += $filler
    }
    Assert-Throws { Publish-RetentionFixture 'overflow-archive' 'queued' 0 -OptIn } 'Archive at its entry cap' '*archive is full*'
    Assert-True ([IO.File]::Exists($failed)) 'Refusal at the archive cap moved a record.'
    foreach ($filler in $fillers) { [IO.File]::Delete($filler) }

    # Two opt-in writers compete for one eligible terminal record at capacity.
    $pool = [RunspaceFactory]::CreateRunspacePool(1, 2)
    $pool.Open()
    $workers = @()
    $successes = 0
    $refusals = 0
    try {
        foreach ($id in @('retention-race-a', 'retention-race-b')) {
            $ps = [PowerShell]::Create()
            $ps.RunspacePool = $pool
            [void]$ps.AddScript({
                param($pub, $project, $root, $id)
                & $pub -ProjectPath $project -AgentsRoot $root -AgentId $id -AgentName $id -Provider 'p' -Task 'Retention race' -State 'queued' -ArchiveCompleted
            }).AddArgument($publisher).AddArgument($retentionProject).AddArgument($agentsRoot).AddArgument($id)
            $workers += [pscustomobject]@{ Pipe = $ps; Handle = $ps.BeginInvoke() }
        }
        foreach ($worker in $workers) {
            try {
                $null = $worker.Pipe.EndInvoke($worker.Handle)
                if ($worker.Pipe.HadErrors) { throw ($worker.Pipe.Streams.Error[0].ToString()) }
                $successes++
            }
            catch {
                if ($_.Exception.Message -notlike '*no eligible completed status*') { throw }
                $refusals++
            }
        }
    }
    finally {
        foreach ($worker in $workers) { $worker.Pipe.Dispose() }
        $pool.Dispose()
    }
    Assert-True ($successes -eq 1 -and $refusals -eq 1) 'Concurrent publishers did not share one available slot.'
    Assert-True (@([IO.Directory]::EnumerateFiles($retentionFeed, '*.json')).Count -eq 32) 'Concurrent retention changed the live record cap.'
    Assert-True (@([IO.Directory]::EnumerateFileSystemEntries($archiveDir)).Count -eq 3 -and -not [IO.File]::Exists($failed)) 'Concurrent retention did not archive the remaining failed record exactly once.'

    Write-Output 'PASS: isolated publisher smoke tests passed.'
}
finally {
    if ($createdTempRoot -and (Test-Path -LiteralPath $expectedTempRoot -PathType Container)) {
        $resolvedSystemTemp = [IO.Path]::GetFullPath($systemTempRoot).TrimEnd('\', '/')
        $resolvedRoot = [IO.Path]::GetFullPath($expectedTempRoot).TrimEnd('\', '/')
        $parentDir = [IO.Path]::GetDirectoryName($resolvedRoot)
        if ($null -ne $parentDir) { $parentDir = $parentDir.TrimEnd('\', '/') }
        $leafName = [IO.Path]::GetFileName($resolvedRoot)
        $rootInfo = [IO.DirectoryInfo]::new($resolvedRoot)
        $isDirectChild = (-not [string]::IsNullOrEmpty($parentDir)) -and
            [string]::Equals($parentDir, $resolvedSystemTemp, [StringComparison]::OrdinalIgnoreCase) -and
            ($resolvedRoot.Length -gt ($resolvedSystemTemp.Length + 1))
        $isGeneratedName = $leafName -cmatch '^pp-publisher-smoke-[0-9a-f]{32}\z'
        $isSafeDir = ($rootInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0
        if ($isDirectChild -and $isGeneratedName -and $isSafeDir) {
            try {
                Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
            }
            catch {
                Write-Warning "Temp fixture cleanup failed; fixture remains at: $resolvedRoot ($($_.Exception.Message))"
            }
        }
        else {
            Write-Warning "Skipping unsafe temp cleanup; fixture remains at: $resolvedRoot"
        }
    }
}
