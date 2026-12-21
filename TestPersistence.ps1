param([string] $WriteDirectory, [switch] $Crash)
$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot/ReplaySystem/bin/x64/Release/ReplaySystem.dll"
if ($WriteDirectory) {
    $take = [ReplaySystem.Take]::new("$WriteDirectory/session.take", 314159, 42)
    $raw = [ReplaySystem.Recorder]::new("$WriteDirectory/session.npr")
    $bytes = [byte[]](1, 2, 0)
    $segment = [ArraySegment[byte]]::new($bytes)
    foreach ($i in 0..40) {
        $bytes[2] = $i
        $take.Append($i * 50, $segment)
        $raw.Record(5, 1, $segment)
    }
    $bytes[2] = 99
    if ($Crash) {
        # Wait until a block has reached disk, then exit without running Dispose.
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while ((Get-Item -LiteralPath "$WriteDirectory/session.npr").Length -lt 24 -or
               (Get-Item -LiteralPath "$WriteDirectory/session.take").Length -lt 791) {
            if ([DateTime]::UtcNow -gt $deadline) { throw 'Durability timeout' }
            Start-Sleep -Milliseconds 20
        }
        [Environment]::Exit(77)
    }
    $take.Dispose()
    $raw.Dispose()
    exit 0
}

function Assert-ReplayCondition([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}

foreach ($simulateCrash in $false, $true) {
    $dir = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()))).FullName
    $takePath = Join-Path $dir session.take
    $rawPath = Join-Path $dir session.npr
    try {
        $params = @('-NoProfile', '-File', $PSCommandPath, '-WriteDirectory', $dir)
        if ($simulateCrash) { $params += '-Crash' }
        & (Get-Process -Id $PID).Path @params
        Assert-ReplayCondition ($LASTEXITCODE -eq $(if ($simulateCrash) { 77 } else { 0 })) 'Writer failed'
        if ($simulateCrash) {
            # Simulate a partial write after the last durable raw block.
            $tail = [IO.File]::OpenWrite($rawPath)
            try { $tail.Position = $tail.Length; $tail.WriteByte(10) } finally { $tail.Dispose() }
            $tail = [IO.File]::OpenWrite($takePath)
            try { $tail.SetLength($tail.Length - 3) } finally { $tail.Dispose() }
        }
        $take = [ReplaySystem.Take]::new($takePath)
        try {
            Assert-ReplayCondition ($take.Seed -eq 314159 -and $take.Layout -eq 42) 'Map metadata'
            Assert-ReplayCondition ($take.Recovered -eq $simulateCrash) 'Take recovery'
            Assert-ReplayCondition ($take.Duration -eq $(if ($simulateCrash) {1950} else {2000})) 'Duration'
            Assert-ReplayCondition ($take.Read($take.IndexAt(1099))[2] -eq 21) 'Seek to previous frame'
            Assert-ReplayCondition ($take.Read($take.IndexAt(500))[2] -eq 10) 'Seek backward'
            Assert-ReplayCondition ($take.Read($take.FrameCount - 1)[2] -eq $take.FrameCount - 1) 'Final frame'
        } finally { $take.Dispose() }
        $player = [ReplaySystem.Recorder+Player]::new($rawPath, 5)
        try {
            $seen = [Collections.Generic.List[int]]::new()
            $player.Update([TimeSpan]::MaxValue, [Action[TimeSpan,int,int,byte[]]]{
                param($time,$target,$channel,$data)
                $seen.Add($data[2])
            })
            Assert-ReplayCondition ($player.Finished -and $player.Recovered -eq $simulateCrash) 'NPR recovery'
            Assert-ReplayCondition (($seen -join ',') -eq (0..40 -join ',')) 'NPR order or data loss'
        } finally { $player.Dispose() }
        "Cross-process playback PASS (crash=$simulateCrash)"
    } finally {
        [IO.File]::Delete($rawPath)
        [IO.File]::Delete($takePath)
        [IO.Directory]::Delete($dir)
    }
}

$t = [ReplaySystem.Timeline]::new(1000, 1600, 2000)
$t.SetSpeed(0.5)
$t.Advance(200)
Assert-ReplayCondition ($t.Position -eq 1100) 'Slow motion'
$t.Paused = $true
$t.Advance(100)
Assert-ReplayCondition ($t.Position -eq 1100) 'Pause'
$t.Seek(1550)
$t.Paused = $false
$t.Loop = $true
$t.Advance(200)
Assert-ReplayCondition ($t.Position -eq 1050) 'Loop overrun'
$t.Loop = $false
$t.Advance(5000)
Assert-ReplayCondition ($t.Position -eq 1600 -and $t.Paused) 'Clip end'
$rejected = $false
try { $t.Seek(999) } catch { $rejected = $true }
Assert-ReplayCondition $rejected 'Range check'
$t.SetSpeed(-2.5)
$t.Advance(40)
Assert-ReplayCondition ($t.Position -eq 1500 -and !$t.Paused) 'Reverse at end'
$t.Paused = $true
$t.SetSpeed(99)
$t.Advance(5)
Assert-ReplayCondition ($t.Paused -and $t.Position -eq 1500) 'Manual pause preserved'
$t.SetSpeed(-0.01)
$t.Resume()
$t.Advance(1000)
Assert-ReplayCondition ($t.Position -eq 1490) 'Fractional reverse'
$t.SetSpeed(0)
$t.Advance(500)
Assert-ReplayCondition ($t.Position -eq 1490 -and $t.Paused) 'Zero speed pauses'
$t.SetSpeed(-10)
$t.Advance(49)
Assert-ReplayCondition ($t.Position -eq 1000 -and $t.Paused) 'Reverse start boundary'
$t.Resume()
Assert-ReplayCondition ($t.Position -eq 1600 -and !$t.Paused) 'Resume from start in reverse'
$t.Loop = $true
$t.Advance(125)
Assert-ReplayCondition ($t.Position -eq 1550) 'Multiple reverse wraps'
$t.Advance(55)
Assert-ReplayCondition ($t.Position -eq 1600) 'Exact reverse loop boundary'
$t.Seek(1250)
$t.SetSpeed(125)
$t.Advance(9)
Assert-ReplayCondition ($t.Position -eq 1175) 'Fast forward with wrapping'
foreach ($rate in ([double]::MaxValue, -[double]::MaxValue)) {
    $t.SetSpeed($rate)
    $t.Advance(100)
    Assert-ReplayCondition ($t.Position -ge 1000 -and $t.Position -le 1600) 'Extreme rate overflow'
}
foreach ($rate in ([double]::NaN, [double]::NegativeInfinity, [double]::PositiveInfinity)) {
    $rejected = $false
    try { $t.SetSpeed($rate) } catch { $rejected = $true }
    Assert-ReplayCondition $rejected 'Non-finite speed accepted'
}
$t = [ReplaySystem.Timeline]::new(200, 1800, 2000)
$t.SetSpeed(-3)
$t.Advance(200)
Assert-ReplayCondition ($t.Position -eq 1200) 'Initial negative speed starts at clip end'
$t.SetSpeed(2)
$t.Advance(100)
Assert-ReplayCondition ($t.Position -eq 1400) 'Positive speed from same position'
'Timeline PASS'
