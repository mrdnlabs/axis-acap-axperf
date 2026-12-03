<# Call from a real renderer/frame callback. Supply the capture timestamp associated
   with the frame just displayed. This script does not extract timestamps from ACS.
   ClockOffsetMs is source clock minus viewer clock. Default uncertainty prevents
   unverified clocks from producing trusted latency/recovery decisions. #>
[CmdletBinding()]
param(
 [Parameter(Mandatory=$true)][string]$SessionId,
 [Parameter(Mandatory=$true)][DateTimeOffset]$SourceUtc,
 [Parameter(Mandatory=$true)][DateTimeOffset]$RenderedUtc,
 [string]$Viewer='instrumented-viewer',
 [double]$ClockOffsetMs=0,
 [double]$ClockUncertaintyMs=1000,
 [int]$Port=5202
)
$ErrorActionPreference='Stop'
$base="http://localhost:$Port"
$session=Invoke-RestMethod "$base/api/session" -TimeoutSec 5
$body=@{source_utc=$SourceUtc.ToUniversalTime().ToString('o');rendered_utc=$RenderedUtc.ToUniversalTime().ToString('o');viewer=$Viewer;clock_offset_ms=$ClockOffsetMs;clock_uncertainty_ms=$ClockUncertaintyMs}|ConvertTo-Json
Invoke-RestMethod "$base/api/monitors/$SessionId/frames" -Method Post -ContentType application/json -Headers @{'X-Axperf-Token'=$session.token} -Body $body -TimeoutSec 5
