$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot/ReplaySystem/bin/x64/Release/ReplaySystem.dll"
$path = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
$recorder = [ReplaySystem.Recorder]::new($path)
try {
    try {
        $bytes = [byte[]](99,1,2,3,99)
        $segment = [ArraySegment[byte]]::new($bytes,1,3)
        $recorder.Record(1,0,$segment)
        $recorder.Record(2,1,$segment)
        $recorder.Record(2,1,$segment)
        $recorder.RecordPacket(2,1,$segment,$true,12,456)
        $bytes[3] = 4
        $recorder.Record(2,0,$segment)
    } finally { $recorder.Dispose() }
    $player = [ReplaySystem.Recorder+Player]::new($path,2)
    try {
        $seen = [Collections.Generic.List[string]]::new()
        $emit = [Action[TimeSpan,int,int,byte[]]]{
            param($time,$target,$channel,$packet)
            $seen.Add("$target/$channel/$($packet -join ',')")
            $packet[0] = 0
        }
        $player.Update([TimeSpan]::MinValue,$emit)
        if ($seen.Count) { throw 'Early delivery' }
        $player.Update([TimeSpan]::MaxValue,$emit)
        if (!$player.Finished -or ($seen -join '|') -ne '2/1/1,2,3|2/1/1,2,3|2/0/1,2,4') { throw 'Mismatch' }
    } finally { $player.Dispose() }
    & "$PSScriptRoot/Replay.ps1" -Path $path -Speed 0
    $inbound = @(& "$PSScriptRoot/Replay.ps1" -Path $path -Direction In -Session 12 -Message '513' -Speed 0 -AsObject)
    if ($inbound.Count -ne 1 -or $inbound[0].Sequence -ne 4 -or $inbound[0].NetId -ne 456 -or
        ($inbound[0].Data -join ',') -ne '1,2,3') { throw 'Inbound timeline mismatch' }
    'PASS'
} finally { [IO.File]::Delete($path) }
