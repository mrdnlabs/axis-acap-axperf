<# Compatibility launcher. The maintained implementation is the .NET companion. #>
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Camera,[string]$Username="root",
 [Parameter(Mandatory=$true)][string]$Password,[ValidateRange(1024,65535)][int]$Port=5201,
 [string]$Profile="standard",[string]$Out=(Get-Location).Path,
 [string]$ServerPath="$PSScriptRoot\axperf-server.exe")
$ErrorActionPreference="Stop"
if (!(Test-Path -LiteralPath $ServerPath)) { throw "Place the maintained axperf-server.exe next to this launcher, or supply -ServerPath." }
& $ServerPath --camera $Camera --user $Username --password $Password --profile $Profile --iperf-port $Port --out $Out
exit $LASTEXITCODE
