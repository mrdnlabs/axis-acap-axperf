<#
.SYNOPSIS
  axperf-server -- Windows companion for the axperf ACAP.

.DESCRIPTION
  Drives a network performance test against an axperf-enabled Axis device:
    1. Calls /api/run on the device to start its iperf3 server (--one-off).
    2. Runs a sequence of iperf3.exe client legs against the device:
         a) TCP forward
         b) TCP reverse
         c) UDP at the configured bitrate
    3. Samples Windows perf counters during the run.
    4. Pulls /api/result from the ACAP.
    5. Writes a JSON report and a Markdown summary alongside.

  Designed to be self-contained: ships next to iperf3.exe; no install required.

.PARAMETER Camera
  IP or hostname of the Axis device. Required.

.PARAMETER Username
  Device admin credential. Default: root.

.PARAMETER Password
  Device admin credential. Required.

.PARAMETER Port
  iperf3 server port. Default: 5201.

.PARAMETER Bitrate
  UDP test bitrate (e.g. "8M", "20M"). Default: "8M".

.PARAMETER Duration
  Per-leg duration in seconds. Default: 20.

.PARAMETER Iperf3Path
  Path to iperf3.exe. Default: looks next to this script.

.PARAMETER Out
  Output directory for the JSON + Markdown report. Default: cwd.

.PARAMETER UseHttps
  Use HTTPS to talk to the device API. Default: false (HTTP).

.PARAMETER SkipUdp
  Skip the UDP leg. Default: false.

.EXAMPLE
  .\axperf-server.ps1 -Camera 192.0.2.10 -Password pass

.EXAMPLE
  .\axperf-server.ps1 -Camera 198.51.100.11 -Username root -Password $env:CAMPASS `
                      -Bitrate 20M -Duration 30 -Out C:\reports
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)] [string] $Camera,
    [string] $Username   = "root",
    [Parameter(Mandatory=$true)] [string] $Password,
    [int]    $Port       = 5201,
    [string] $Bitrate    = "8M",
    [int]    $Duration   = 20,
    [string] $Iperf3Path = "$PSScriptRoot\iperf3.exe",
    [string] $Out        = (Get-Location).Path,
    [switch] $UseHttps,
    [switch] $SkipUdp
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

# ---------- helpers --------------------------------------------------------

$Proto    = if ($UseHttps) { "https" } else { "http" }
$ApiBase  = "$Proto`://$Camera/local/axperf/api"
$Cred     = New-Object System.Management.Automation.PSCredential(
                $Username,
                (ConvertTo-SecureString $Password -AsPlainText -Force))

# Allow self-signed device certs over HTTPS.
if ($UseHttps -and $PSVersionTable.PSEdition -eq "Desktop") {
    Add-Type @"
using System.Net;
using System.Security.Cryptography.X509Certificates;
public class TrustAll : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate c,
                                      WebRequest wr, int problem) { return true; }
}
"@
    [System.Net.ServicePointManager]::CertificatePolicy = New-Object TrustAll
}

function Invoke-AxperfApi {
    param(
        [Parameter(Mandatory=$true)] [string] $Path,
        [string] $Method = "GET",
        [object] $Body
    )
    $url  = "$ApiBase$Path"
    $args = @{
        Uri        = $url
        Method     = $Method
        Credential = $Cred
        Authentication = if ($PSVersionTable.PSVersion.Major -ge 6) { "Basic" } else { $null }
        TimeoutSec = 30
        ErrorAction = "Stop"
    }
    if ($PSVersionTable.PSVersion.Major -lt 6) { $args.Remove("Authentication") }
    if ($PSVersionTable.PSEdition -eq "Core" -and $UseHttps) {
        $args.SkipCertificateCheck = $true
    }
    if ($null -ne $Body) {
        $args.Body = ($Body | ConvertTo-Json -Depth 6)
        $args.ContentType = "application/json"
    }
    return Invoke-RestMethod @args
}

function Test-Iperf3Path {
    if (-not (Test-Path $Iperf3Path)) {
        throw "iperf3.exe not found at $Iperf3Path. Place iperf3.exe next to this script or pass -Iperf3Path."
    }
}

function Wait-AcapState {
    param([string[]] $UntilStates, [int] $TimeoutSec = 60)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        try {
            $s = Invoke-AxperfApi -Path "/status"
            if ($UntilStates -contains $s.state) { return $s }
        } catch {
            Write-Verbose "status poll failed: $_"
        }
        Start-Sleep -Milliseconds 500
    }
    throw "timed out waiting for state in [$($UntilStates -join ',')]"
}

function Invoke-Iperf3 {
    param(
        [string[]] $ExtraArgs,
        [string]   $LegName
    )
    $args = @("-c", $Camera, "-p", $Port, "-J", "-t", $Duration) + $ExtraArgs
    Write-Host "  > iperf3 $($args -join ' ')" -ForegroundColor DarkGray
    $stdout = & $Iperf3Path @args 2>&1
    $rc = $LASTEXITCODE
    return [pscustomobject]@{
        leg      = $LegName
        argv     = $args
        exitCode = $rc
        raw      = ($stdout -join "`n")
        json     = try { $stdout -join "`n" | ConvertFrom-Json -ErrorAction Stop } catch { $null }
    }
}

function Sample-WindowsCounters {
    param([int] $DurationSec)
    $end = (Get-Date).AddSeconds($DurationSec)
    $samples = @()
    while ((Get-Date) -lt $end) {
        try {
            $cs = Get-Counter -Counter "\Processor(_Total)\% Processor Time",
                                       "\Memory\Available MBytes",
                                       "\Network Interface(*)\Bytes Total/sec" `
                              -SampleInterval 1 -MaxSamples 1 -ErrorAction Stop
            $samples += $cs.CounterSamples | ForEach-Object {
                [pscustomobject]@{
                    t       = (Get-Date -Format o)
                    path    = $_.Path
                    value   = $_.CookedValue
                }
            }
        } catch {
            Write-Verbose "perf counter sample failed: $_"
            Start-Sleep -Seconds 1
        }
    }
    return $samples
}

# ---------- main ------------------------------------------------------------

Write-Host "axperf companion -> $Camera" -ForegroundColor Cyan
Test-Iperf3Path

# 1. Health check
$health = Invoke-AxperfApi -Path "/health"
Write-Host "device app: $($health.app) v$($health.version) (uptime $($health.uptime_s)s)"

$report = [ordered]@{
    schema       = "axperf-report/1"
    generated_at = (Get-Date -Format o)
    camera       = $Camera
    iperf3_port  = $Port
    duration_s   = $Duration
    device_app   = $health
    legs         = @()
    windows_counters = @()
    summary      = $null
    errors       = @()
}

function Run-Leg {
    param([string] $Name, [string[]] $ExtraArgs)
    Write-Host "[$Name] starting iperf3 server on device..." -ForegroundColor Yellow
    try {
        $accept = Invoke-AxperfApi -Path "/run" -Method POST `
                       -Body @{ port = $Port; duration_s = $Duration }
    } catch {
        $report.errors += "[$Name] /api/run failed: $_"
        return
    }
    Write-Host "  run_id=$($accept.run_id)"

    Wait-AcapState -UntilStates @("running") -TimeoutSec 10 | Out-Null

    $cnt = Start-Job -ScriptBlock {
        param($Dur)
        $end = (Get-Date).AddSeconds($Dur)
        $s = @()
        while ((Get-Date) -lt $end) {
            try {
                $c = Get-Counter "\Processor(_Total)\% Processor Time" `
                                 -SampleInterval 1 -MaxSamples 1 -ErrorAction Stop
                $s += [pscustomobject]@{
                    t = (Get-Date -Format o)
                    cpu_pct = $c.CounterSamples[0].CookedValue
                }
            } catch {}
        }
        $s
    } -ArgumentList ($Duration + 4)

    $leg = Invoke-Iperf3 -LegName $Name -ExtraArgs $ExtraArgs

    $cs = Receive-Job -Job $cnt -Wait -AutoRemoveJob

    Wait-AcapState -UntilStates @("done","error","aborted","idle") -TimeoutSec ($Duration + 30) | Out-Null
    try {
        $devResult = Invoke-AxperfApi -Path "/result"
    } catch {
        $devResult = $null
        $report.errors += "[$Name] /api/result failed: $_"
    }

    $report.legs += [ordered]@{
        name           = $Name
        client         = $leg
        device         = $devResult
        windows_counters = $cs
    }
    Write-Host "[$Name] complete (client exit=$($leg.exitCode))" -ForegroundColor Green
}

# Leg A: TCP forward (camera receives)
Run-Leg -Name "tcp_forward" -ExtraArgs @()

# Leg B: TCP reverse (camera sends)
Run-Leg -Name "tcp_reverse" -ExtraArgs @("-R")

# Leg C: UDP at bitrate
if (-not $SkipUdp) {
    Run-Leg -Name "udp_forward" -ExtraArgs @("-u", "-b", $Bitrate)
}

# ---------- summarize -------------------------------------------------------

function Get-Prop {
    # Strict-mode-safe property fetch; returns $null if missing.
    param($Obj, [string] $Name)
    if ($null -eq $Obj) { return $null }
    if ($Obj -is [hashtable]) {
        if ($Obj.ContainsKey($Name)) { return $Obj[$Name] } else { return $null }
    }
    if ($Obj.PSObject.Properties.Name -contains $Name) {
        return $Obj.$Name
    }
    return $null
}

function Get-LegSummary {
    param($Leg)
    $j = Get-Prop $Leg.client 'json'
    if ($null -eq $j) { return @{ ok = $false; reason = "no JSON"; } }
    $end = Get-Prop $j 'end'
    if ($null -eq $end) { return @{ ok = $false; reason = "no end{}"; } }

    # iperf3 -J output shape:
    #  TCP:  end.sum_sent (with retransmits) and end.sum_received
    #  UDP:  end.sum (with lost_percent, jitter_ms)
    # Pull whichever block actually has the bandwidth field.
    $sum = Get-Prop $end 'sum_received'
    if ($null -eq $sum) { $sum = Get-Prop $end 'sum' }
    $sumSent = Get-Prop $end 'sum_sent'

    return @{
        ok            = ($Leg.client.exitCode -eq 0)
        seconds       = Get-Prop $sum 'seconds'
        bits_per_sec  = Get-Prop $sum 'bits_per_second'
        retransmits   = Get-Prop $sumSent 'retransmits'
        lost_percent  = Get-Prop $sum 'lost_percent'
        jitter_ms     = Get-Prop $sum 'jitter_ms'
    }
}

$report.summary = [ordered]@{}
foreach ($l in $report.legs) {
    $report.summary[$l.name] = Get-LegSummary -Leg $l
}

# ---------- write report ----------------------------------------------------

if (-not (Test-Path -Path $Out -PathType Container)) {
    $null = New-Item -Path $Out -ItemType Directory -Force -ErrorAction SilentlyContinue
    if (-not (Test-Path -Path $Out -PathType Container)) {
        throw "output directory does not exist and cannot be created: $Out"
    }
}
$ts   = Get-Date -Format "yyyyMMdd-HHmmss"
$base = Join-Path $Out "axperf-$Camera-$ts"
$json = "$base.json"
$md   = "$base.md"

$report | ConvertTo-Json -Depth 12 | Out-File -FilePath $json -Encoding utf8
Write-Host "wrote $json"

$mdLines = @(
    "# axperf report",
    "",
    "- Generated: $($report.generated_at)",
    "- Camera: ``$Camera`` (port $Port)",
    "- Per-leg duration: $Duration s",
    "- Device app: $($report.device_app.app) v$($report.device_app.version)",
    "",
    "## Summary",
    ""
)
foreach ($name in $report.summary.Keys) {
    $s = $report.summary[$name]
    $bps = if ($s.bits_per_sec) { "{0:N2} Mbps" -f ($s.bits_per_sec/1e6) } else { "-" }
    $mdLines += "- **$name**: $bps  (ok=$($s.ok), retransmits=$($s.retransmits), lost=$($s.lost_percent)%, jitter=$($s.jitter_ms) ms)"
}
$mdLines += @("", "## Errors", "")
if ($report.errors.Count -eq 0) {
    $mdLines += "- _none_"
} else {
    foreach ($e in $report.errors) { $mdLines += "- $e" }
}
$mdLines += @("", "Full JSON: ``$(Split-Path -Leaf $json)``")
$mdLines -join "`n" | Out-File -FilePath $md -Encoding utf8
Write-Host "wrote $md"

if ($report.errors.Count -gt 0) { exit 2 } else { exit 0 }
