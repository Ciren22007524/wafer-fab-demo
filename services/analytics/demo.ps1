# Yield loop demo: a chamber problem that FDC cannot see.
# Focus ring wear on PM2 leaves Edge-Ring wafer maps while chamber pressure stays normal.
# EAP -> WAFER_MAP -> yield service (CNN + per-chamber rule) -> YIELD_ALARM -> MES hold -> EAP PAUSE.
# Start the broker, simulator, EAP, FDC, yield service and MES first (see services/analytics/README.md), then run:
#   powershell -ExecutionPolicy Bypass -File services/analytics/demo.ps1
# Kept ASCII-only so Windows PowerShell 5.1 parses it without a BOM.
param(
    [string]$Mes = "http://127.0.0.1:8086",
    [string]$Equipment = "http://127.0.0.1:8084",
    [string]$Token = $env:MES_SERVICE_TOKEN,
    [string]$LotId = "LOT-0201",
    [string]$CarrierId = "FOUP-0201",
    [int]$FaultAfterWafers = 16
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
# Callers wrap in @(): a single object comes back unrolled, and in PowerShell 5.1 a lone PSCustomObject has no .Count.
function Holds($source) { @(Mes Get "lots/$LotId/holds" | Where-Object source -eq $source) }
function WaitFor($what, [scriptblock]$cond, [int]$seconds = 120, [switch]$Release) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while (-not (& $cond)) {
        if ((Get-Date) -gt $deadline) { throw "timeout waiting for: $what" }
        if ($Release) { ReleaseHolds }
        Start-Sleep -Milliseconds 400
    }
    Write-Host "  ok: $what"
}
# Engineer disposition once the focus ring is replaced:
# - YIELD_PATTERN: wafers processed before the fix still show the ring; the chamber is fixed -> release
# - FDC_OOC inside the 30.0-30.8 mTorr spec: false alarm from limits estimated on a short baseline -> release
function ReleaseHolds {
    foreach ($hold in (Mes Get "lots/$LotId").activeHolds) {
        $comment = if ($hold.reasonCode -eq "YIELD_PATTERN") { "focus ring replaced on PM2" } else { "value within spec; FDC false alarm" }
        Write-Host "  engineer reviews hold #$($hold.holdId) $($hold.reasonCode) on $($hold.waferId): $($hold.comment) -> $comment, release"
        Mes Post "lots/$LotId/holds/$($hold.holdId)/release" @{ releasedBy = "engineer.demo"; comment = $comment } | Out-Null
    }
}
function DockCarrier {
    Sim Post "carriers" @{ carrierId = $CarrierId; slots = 1..25 } | Out-Null
    WaitFor "EAP verified $CarrierId against the MES lot" { (Sim Get "state").loadPort.carrier.slotMapStatus -eq "VERIFICATION_OK" } 30
}

Step "1. MES creates $LotId, dock $CarrierId, track in"
Mes Post "lots" @{ lotId = $LotId; carrierId = $CarrierId; waferCount = 25 } | Out-Null
WaitFor "REGISTER delivered" { @(Mes Get "outbox?status=PENDING").Count -eq 0 } 30
DockCarrier
$lot = Mes Post "lots/$LotId/track-in"
Write-Host "  state=$($lot.state) operation=$($lot.operation)"

Step "2. After FDC has built its limits, the PM2 focus ring wears out (pressure stays normal)"
WaitFor "$FaultAfterWafers wafers processed" { (Processed) -ge $FaultAfterWafers } 180 -Release
$fdcBefore = @(Holds "FDC").Count
Sim Post "faults" @{ type = "focus-ring" } | Out-Null
WaitFor "yield service -> YIELD_ALARM -> MES hold" { @(Holds "YIELD").Count -ge 1 } 120
WaitFor "MES -> EAP PAUSE -> equipment PAUSED" { (Sim Get "state").processState -eq "PAUSED" } 30
$hold = @(Holds "YIELD")[0]
Write-Host "  hold #$($hold.holdId) $($hold.reasonCode) on $($hold.waferId): $($hold.comment)"
Write-Host "  FDC holds since the fault: $(@(Holds 'FDC').Count - $fdcBefore) (chamber pressure never left its limits)"

Step "3. Replace the focus ring, release, finish step 1"
Sim Post "faults" @{ type = "clear" } | Out-Null
ReleaseHolds
WaitFor "track-out to 1200-OVER-ETCH" { (Mes Get "lots/$LotId").operation -eq "1200-OVER-ETCH" } 240 -Release

Step "4. Step 2 runs clean to completion"
WaitFor "REGISTER for step 2 delivered" { @(Mes Get "outbox?status=PENDING").Count -eq 0 } 30
Sim Delete "carriers" | Out-Null
WaitFor "load port ready" { (Sim Get "state").loadPort.transferState -eq "READY_TO_LOAD" } 30
DockCarrier
Mes Post "lots/$LotId/track-in" | Out-Null
WaitFor "lot COMPLETED" { (Mes Get "lots/$LotId").state -eq "COMPLETED" } 240 -Release

Step "Holds and yield history"
foreach ($h in (Mes Get "lots/$LotId/history" | Where-Object { $_.source -in @("YIELD", "FDC") -or $_.action -like "*HOLD*" -or $_.action -like "RELEASE" -or $_.action -like "EAP_PAUSE" -or $_.action -like "EAP_RESUME" -or $_.action -like "TRACK_OUT" })) {
    Write-Host ("  {0} {1,-17} {2,-15} {3,-5} {4}" -f $h.at.Substring(11, 8), $h.action, $h.operation, $h.source, $h.detail)
}
