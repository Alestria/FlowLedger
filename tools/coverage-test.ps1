# Short-connection coverage test: correlate Xray access log client ports
# with TCP table snapshots to estimate port->PID match coverage.
# Usage: pwsh -File coverage-test.ps1 -LogPath <path> [-DurationSec 60] [-SampleMs 500]
param(
    [Parameter(Mandatory=$true)][string]$LogPath,
    [int]$DurationSec = 60,
    [int]$SampleMs = 500,
    [int]$HistorySec = 10
)

if (-not (Test-Path $LogPath)) { Write-Error "Log file not found: $LogPath"; exit 1 }

# log tail state
$stream = [System.IO.File]::Open($LogPath, 'Open', 'Read', 'ReadWrite')
$reader = New-Object System.IO.StreamReader($stream)
$reader.DiscardBufferedData()
$reader.BaseStream.Seek(0, 'Begin') | Out-Null

# port->pid history: list of @{t=timestamp; map=hashtable}
$history = New-Object System.Collections.ArrayList
$stats = @{ total = 0; matched = 0; missed = 0 }
$missedSamples = New-Object System.Collections.ArrayList
$matchLatency = New-Object System.Collections.ArrayList

function Get-TcpOwnerMap {
    $map = @{}
    try {
        $rows = Get-NetTCPConnection -State Established -ErrorAction SilentlyContinue
        foreach ($r in $rows) {
            if ($r.RemoteAddress -eq '127.0.0.1' -and $r.RemotePort -eq 10808) {
                $map[[int]$r.LocalPort] = @{ pid = [int]$r.OwningProcess; ts = (Get-Date) }
            }
        }
    } catch { }
    return $map
}

$deadline = (Get-Date).AddSeconds($DurationSec)
Write-Host "Sampling for $DurationSec s (every ${SampleMs}ms)..."

while ((Get-Date) -lt $deadline) {
    $now = Get-Date
    # 1) snapshot TCP table
    $map = Get-TcpOwnerMap
    [void]$history.Add(@{ t = $now; map = $map })
    # prune old
    while ($history.Count -gt 0 -and (($now) - $history[0].t).TotalSeconds -gt $HistorySec) { $history.RemoveAt(0) }

    # 2) drain new log lines
    while ($null -ne ($line = $reader.ReadLine())) {
        if ($line.Length -lt 20) { continue }
        # v2rayN format: ... from 127.0.0.1:PORT accepted //DOMAIN:PORT [inbound -> outbound]
        # also tolerate tcp:/udp: prefixes seen in other Xray setups
        if ($line -match 'from 127\.0\.0\.1:(\d+) accepted (?:tcp:|udp:)?//?([^ ]+)') {
            $clientPort = [int]$Matches[1]
            $target = $Matches[2]
            $stats.total++
            $best = $null
            foreach ($h in $history) {
                if ($h.map.ContainsKey($clientPort)) {
                    $lat = [math]::Abs((($h.map[$clientPort].ts) - $now).TotalMilliseconds)
                    if ($null -eq $best -or $lat -lt $best.lat) { $best = @{ pid = $h.map[$clientPort].pid; lat = $lat } }
                }
            }
            if ($null -ne $best) {
                $stats.matched++
                [void]$matchLatency.Add($best.lat)
                Write-Host ("MATCH  port={0,-6} pid={1,-7} target={2}" -f $clientPort, $best.pid, $target)
            } else {
                $stats.missed++
                [void]$missedSamples.Add("$clientPort -> $target")
                Write-Host ("MISS   port={0,-6} target={1}" -f $clientPort, $target)
            }
        }
    }
    Start-Sleep -Milliseconds $SampleMs
}

$reader.Close(); $stream.Close()

Write-Host ""
Write-Host "===== RESULTS ====="
Write-Host ("total log connections : {0}" -f $stats.total)
Write-Host ("matched to PID        : {0}" -f $stats.matched)
Write-Host ("missed (short-lived)  : {0}" -f $stats.missed)
if ($stats.total -gt 0) {
    Write-Host ("coverage              : {0:P1}" -f ($stats.matched / $stats.total))
}
if ($matchLatency.Count -gt 0) {
    $sorted = $matchLatency | Sort-Object
    Write-Host ("match latency ms  p50/p95/max : {0:N0} / {1:N0} / {2:N0}" -f $sorted[[int]($sorted.Count*0.5)], $sorted[[int]($sorted.Count*0.95)], $sorted[-1])
}
if ($missedSamples.Count -gt 0) {
    Write-Host "--- missed samples ---"
    $missedSamples | Select-Object -First 30 | ForEach-Object { Write-Host $_ }
}
