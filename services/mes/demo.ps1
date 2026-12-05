# Full-loop demo: MES lot -> EAP -> equipment -> FDC hold -> MES -> EAP PAUSE / RESUME -> track-out.
# Start the broker, simulator, EAP, FDC and MES first (see services/mes/README.md), then run:
#   powershell -ExecutionPolicy Bypass -File services/mes/demo.ps1
# Kept ASCII-only so Windows PowerShell 5.1 parses it without a BOM.
param(
    [string]$Mes = "http://127.0.0.1:8086",
    [string]$Equipment = "http://127.0.0.1:8084",
    [string]$Token = $env:MES_SERVICE_TOKEN,
    [string]$LotId = "LOT-0001",
    [string]$CarrierId = "FOUP-0001",
    [int]$FaultAfterWafers = 17
)
$ErrorActionPreference = "Stop"
if (-not $Token) { throw "Set MES_SERVICE_TOKEN (same value the MES was started with)." }
$headers = @{ Authorization = "Bearer $Token" }

function Mes($method, $path, $body) {
    $a = @{ Method = $method; Uri = "$Mes/$path"; Headers = $headers; ContentType = "application/json" }
    if ($body) { $a.Body = ($body | ConvertTo-Json -Compress) }
    # Assign first, then output: PowerShell 5.1 then enumerates JSON arrays, so @(Mes ...) counts an empty array as 0.
    try { $r = Invoke-RestMethod @a; $r } catch { if ($_.ErrorDetails) { $_.ErrorDetails.Message | ConvertFrom-Json } else { throw } }
}
function Sim($method, $path, $body) {
    $a = @{ Method = $method; Uri = "$Equipment/$path"; ContentType = "application/json" }
    if ($body) { $a.Body = ($body | ConvertTo-Json -Compress) }
    $r = Invoke-RestMethod @a; $r
}
function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Processed { @((Sim Get "state").wafers | Where-Object processingState -eq "PROCESSED").Count }
function WaitFor($what, [scriptblock]$cond, [int]$seconds = 120, [switch]$ReleaseFalseAlarms) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while (-not (& $cond)) {
        if ((Get-Date) -gt $deadline) { throw "timeout waiting for: $what" }
        if ($ReleaseFalseAlarms) { ReleaseFalseAlarms }
        Start-Sleep -Milliseconds 400
    }
    Write-Host "  ok: $what"
}
# Engineer disposition after the chamber is fixed:
# - a hold on the injected 45 mTorr fault: real excursion, chamber already fixed -> release
# - a hold on a value inside the 30.0-30.8 mTorr spec: false alarm caused by limits estimated
#   from a short baseline -> release
function ReleaseFalseAlarms {
    foreach ($hold in (Mes Get "lots/$LotId").activeHolds) {
        $comment = if ($hold.comment -match " 45 mTorr") { "real excursion; chamber pressure fixed" } else { "value within spec; FDC false alarm" }
        Write-Host "  engineer reviews hold #$($hold.holdId) on $($hold.waferId): $($hold.comment) -> $comment, release"
        Mes Post "lots/$LotId/holds/$($hold.holdId)/release" @{ releasedBy = "engineer.demo"; comment = $comment } | Out-Null
    }
}
function DockCarrier {
    Sim Post "carriers" @{ carrierId = $CarrierId; slots = 1..25 } | Out-Null
    WaitFor "EAP verified $CarrierId against the MES lot" { (Sim Get "state").loadPort.carrier.slotMapStatus -eq "VERIFICATION_OK" } 30
}

Step "1. MES creates $LotId (25 wafers in $CarrierId); the lot is registered with the EAP through the outbox"
$lot = Mes Post "lots" @{ lotId = $LotId; carrierId = $CarrierId; waferCount = 25 }
Write-Host "  state=$($lot.state) operation=$($lot.operation) ppid=$($lot.ppid)"
WaitFor "REGISTER delivered" { @(Mes Get "outbox?status=PENDING").Count -eq 0 } 30

Step "2. Dock the FOUP and track in"
DockCarrier
$lot = Mes Post "lots/$LotId/track-in"
Write-Host "  state=$($lot.state)"

Step "3. Let FDC build its limits, then inject a chamber pressure fault"
WaitFor "$FaultAfterWafers wafers processed" { (Processed) -ge $FaultAfterWafers } 180
Sim Post "faults" @{ type = "measurement" } | Out-Null
WaitFor "FDC alarm -> MES hold" { (Mes Get "lots/$LotId").onHold } 30
WaitFor "MES -> EAP PAUSE -> equipment PAUSED" { (Sim Get "state").processState -eq "PAUSED" } 30
$hold = (Mes Get "lots/$LotId").activeHolds[0]
Write-Host "  hold #$($hold.holdId) $($hold.reasonCode) on $($hold.waferId): $($hold.comment)"

Step "4. Release while the fault is still there: the next wafer alarms again and the tool pauses again"
Mes Post "lots/$LotId/holds/$($hold.holdId)/release" @{ releasedBy = "engineer.demo"; comment = "released too early" } | Out-Null
WaitFor "a new FDC hold" { (Mes Get "lots/$LotId").onHold -and @(Mes Get "lots/$LotId/holds").Count -ge 2 } 60
WaitFor "equipment PAUSED again" { (Sim Get "state").processState -eq "PAUSED" } 30
$before = Processed; Start-Sleep 3
Write-Host "  wafers processed while paused: $before -> $(Processed) (no progress)"

Step "5. Fix the chamber, release, and finish step 1"
Sim Post "faults" @{ type = "clear" } | Out-Null
ReleaseFalseAlarms
WaitFor "track-out to 1200-OVER-ETCH" { (Mes Get "lots/$LotId").operation -eq "1200-OVER-ETCH" } 240 -ReleaseFalseAlarms

Step "6. Undock, re-dock for step 2 (recipe ET-DEMO-B), track in, run to completion"
WaitFor "REGISTER for step 2 delivered" { @(Mes Get "outbox?status=PENDING").Count -eq 0 } 30
Sim Delete "carriers" | Out-Null
WaitFor "load port ready" { (Sim Get "state").loadPort.transferState -eq "READY_TO_LOAD" } 30
DockCarrier
$lot = Mes Post "lots/$LotId/track-in"
Write-Host "  state=$($lot.state) operation=$($lot.operation)"
WaitFor "lot COMPLETED" { (Mes Get "lots/$LotId").state -eq "COMPLETED" } 240 -ReleaseFalseAlarms

Step "History"
foreach ($h in (Mes Get "lots/$LotId/history")) {
    Write-Host ("  {0} {1,-17} {2,-15} {3,-9} {4,-4} {5}" -f $h.at.Substring(11, 8), $h.action, $h.operation, $h.state, $h.source, $h.detail)
}
