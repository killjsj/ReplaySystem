param(
    [Parameter(Mandatory)][string]$Path,
    [Nullable[int]]$Target,
    [Nullable[int]]$Session,
    [ValidateSet('Both','In','Out')][string]$Direction = 'Both',
    [string[]]$Message,
    [switch]$AsObject,
    [double]$Speed = 1,
    [double]$From = 0,
    [double]$To = [double]::PositiveInfinity
)
$ErrorActionPreference = 'Stop'
if (!($From -ge 0 -and $To -gt $From -and $Speed -ge 0)) { throw 'Invalid range or speed' }
Add-Type -Path "$PSScriptRoot/ReplaySystem/bin/x64/Release/ReplaySystem.dll"
$file = (Resolve-Path -LiteralPath $Path).Path
if ([IO.Path]::GetExtension($file) -eq '.take') {
    $take = [ReplaySystem.Take]::new($file)
    try {
        [pscustomobject]@{
            File = $file
            Seed = $take.Seed
            DurationSeconds = $take.Duration / 1000.0
            Frames = $take.FrameCount
            Recovered = $take.Recovered
        }
    } finally { $take.Dispose() }
    return
}
$player = [ReplaySystem.Recorder+Player]::new($file, $Target)
try {
    $records = [Collections.Generic.List[object]]::new()
    $emit = [Action[ReplaySystem.Recorder+Entry]]{
        param($entry)
        $way = if ($entry.Incoming) { 'In' } else { 'Out' }
        if ($entry.Time.TotalSeconds -lt $From -or ($null -ne $Session -and $Session -ne $entry.Session) -or
            ($Direction -ne 'Both' -and $Direction -ne $way)) { return }
        $shortName = ($entry.MessageType -split '[.+]')[-1]
        if ($Message -and $Message -notcontains [string]$entry.MessageId -and
            $Message -notcontains $entry.MessageType -and $Message -notcontains $shortName) { return }
        if ($AsObject) { $records.Add($entry) }
        else {
            [Console]::WriteLine(("#{0} {1} {2} session={3} conn={4} netId={5} channel={6} id={7} {8} bytes={9}" -f
                $entry.Sequence,$entry.Time,$way,$entry.Session,$entry.ConnectionId,$entry.NetId,$entry.Channel,
                $entry.MessageId,$entry.MessageType,$entry.Data.Length))
        }
    }
    $end = if ([double]::IsPositiveInfinity($To)) { [TimeSpan]::MaxValue } else { [TimeSpan]::FromSeconds($To) }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!$player.Finished) {
        $elapsed = if ($Speed -eq 0) { $end } else { [TimeSpan]::FromSeconds($From + $clock.Elapsed.TotalSeconds * $Speed) }
        if ($elapsed -ge $end) { $elapsed = $end }
        do {
            $more = $player.ReadBatch($elapsed, $emit, 256)
            if ($AsObject) { $records; $records.Clear() }
        } while ($more)
        if ($elapsed -eq $end) { break }
        if (!$player.Finished) { Start-Sleep -Milliseconds 5 }
    }
    if ($player.Recovered) { Write-Warning 'Recording interrupted. Read through the last complete block.' }
} finally { $player.Dispose() }
