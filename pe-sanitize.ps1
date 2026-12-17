# Remove the SDK apphost's build-machine PDB path from our unsigned output.
function Remove-AppHostPdbPath([string]$Executable) {
    $bytes = [IO.File]::ReadAllBytes($Executable)
    function Read-U16([int]$Offset) { [BitConverter]::ToUInt16($bytes, $Offset) }
    function Read-U32([int]$Offset) { [BitConverter]::ToUInt32($bytes, $Offset) }
    if ($bytes.Length -lt 256 -or (Read-U16 0) -ne 0x5A4D) { throw 'Invalid apphost.' }
    $pe = [int](Read-U32 60)
    if ($pe -lt 64 -or $pe + 264 -gt $bytes.Length -or (Read-U32 $pe) -ne 0x4550) { throw 'Invalid PE header.' }
    $optional = $pe + 24
    if ((Read-U16 $optional) -ne 0x20B -or (Read-U32 ($optional + 108)) -lt 7) { throw 'Expected PE32+ apphost.' }
    if ((Read-U32 ($optional + 144)) -ne 0 -or (Read-U32 ($optional + 148)) -ne 0) {
        throw 'Refusing to modify a signed apphost.'
    }
    $debugRva = [uint32](Read-U32 ($optional + 160))
    $debugSize = [uint32](Read-U32 ($optional + 164))
    if ($debugRva -eq 0 -and $debugSize -eq 0) { return }
    if ($debugSize -eq 0 -or $debugSize % 28 -ne 0) { throw 'Invalid debug directory.' }
    $sections = $optional + [int](Read-U16 ($pe + 20))
    $sectionCount = [int](Read-U16 ($pe + 6))
    $debugOffset = -1
    for ($i = 0; $i -lt $sectionCount; $i++) {
        $section = $sections + 40 * $i
        if ($section + 40 -gt $bytes.Length) { throw 'Invalid PE sections.' }
        $rva = [uint64](Read-U32 ($section + 12))
        $rawSize = [uint64](Read-U32 ($section + 16))
        $rawOffset = [uint64](Read-U32 ($section + 20))
        if ($debugRva -ge $rva -and ([uint64]$debugRva + $debugSize) -le ($rva + $rawSize)) {
            $debugOffset = [int]($rawOffset + $debugRva - $rva)
        }
    }
    if ($debugOffset -lt 0 -or ([int64]$debugOffset + $debugSize) -gt $bytes.Length) { throw 'Invalid debug data.' }
    $changed = $false
    for ($entry = $debugOffset; $entry -lt $debugOffset + $debugSize; $entry += 28) {
        if ((Read-U32 ($entry + 12)) -ne 2) { continue }
        $size = [int](Read-U32 ($entry + 16))
        $offset = [int](Read-U32 ($entry + 24))
        if ($size -lt 24 -or $offset -lt 0 -or ([int64]$offset + $size) -gt $bytes.Length) { throw 'Invalid CodeView record.' }
        if ((Read-U32 $offset) -ne 0x53445352) { throw 'Unexpected CodeView format.' }
        [Array]::Clear($bytes, $offset + 24, $size - 24)
        $changed = $true
    }
    if ($changed) { [IO.File]::WriteAllBytes($Executable, $bytes) }
}