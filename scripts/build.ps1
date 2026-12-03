[CmdletBinding()]
param([switch]$SkipAcap)
$ErrorActionPreference='Stop'
$projectRoot=Split-Path $PSScriptRoot -Parent
$dotnet=Join-Path $projectRoot 'build\tools\dotnet\dotnet.exe'
if(!(Test-Path -LiteralPath $dotnet)){$dotnet='dotnet'}
Push-Location $projectRoot
try {
  $manifest=Get-Content src\acap\app\manifest.json -Raw | ConvertFrom-Json
  $version=$manifest.acapPackageConf.setup.version
  $resources=Join-Path $projectRoot 'src\server-net\Resources'
  New-Item -ItemType Directory -Force "$resources\eap","$resources\iperf3-win",'build\tools\iperf322' | Out-Null
  foreach($arch in @('aarch64','armv7hf')) {
    $image="axperf-${arch}:dev"
    if(!$SkipAcap){docker build --build-arg "ARCH=$arch" -t $image src/acap;if($LASTEXITCODE){throw "ACAP build failed: $arch"}}
    $container=docker create $image;if($LASTEXITCODE){throw "Image not available: $image"}
    try {docker cp "${container}:/opt/app/axperf_Network_Performance_Tester_$($version.Replace('.','_'))_${arch}.eap" "$resources\eap\axperf_${arch}.eap";if($LASTEXITCODE){throw 'EAP staging failed'}}
    finally {docker rm $container | Out-Null}
  }
  # Only stable architecture names are embedded; stale versioned resources must not overwrite a newer package.
  Get-ChildItem -LiteralPath "$resources\eap" -Filter '*.eap' | Where-Object Name -notin @('axperf_aarch64.eap','axperf_armv7hf.eap') | ForEach-Object {Remove-Item -LiteralPath $_.FullName}
  $archive=Join-Path $projectRoot 'build\tools\iperf322\iperf.zip'
  if(!(Test-Path $archive)){Invoke-WebRequest 'https://github.com/userdocs/iperf3-static/releases/download/3.22/iperf3-amd64-win.zip' -OutFile $archive}
  if((Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant() -ne '16a0fcac24043b6ff869d3140cfa6fb6a9d9050d8c41ef1554ccd8bb206a9233'){throw 'iperf archive checksum mismatch'}
  Expand-Archive -LiteralPath $archive -DestinationPath build\tools\iperf322 -Force
  $hashes=@{'iperf3.exe'='0c6247dee85c3579eb10177591f003c8494fd0cd5fcb3df6b7b327a0c385ddd9';'cygwin1.dll'='d66788fce4ef1ce787fc1a83f2dd1e063e58bbf0d48ad93164ee195a983c035e'}
  foreach($name in $hashes.Keys){$file=Join-Path 'build\tools\iperf322' $name;if((Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant() -ne $hashes[$name]){throw "$name checksum mismatch"};Copy-Item -LiteralPath $file -Destination "$resources\iperf3-win\$name" -Force}
  & $dotnet publish src\server-net\Axperf.Server.csproj -c Release -o build\server-net
  if($LASTEXITCODE){throw 'Server publish failed'}
  $kit=Join-Path $projectRoot "build\axperf-$version-test-kit"
  New-Item -ItemType Directory -Force $kit | Out-Null
  Copy-Item -LiteralPath build\server-net\axperf-server.exe -Destination $kit -Force
  Copy-Item -LiteralPath docs\monitoring-guide.md -Destination "$kit\README.md" -Force
  Copy-Item -LiteralPath scripts\viewer-sample.ps1 -Destination $kit -Force
  Copy-Item -LiteralPath LICENSE -Destination $kit -Force
  Copy-Item -LiteralPath docs\third-party-notices.md -Destination "$kit\NOTICES.md" -Force
  $checksums=@(Get-ChildItem -LiteralPath $kit -File | Where-Object Name -ne 'SHA256SUMS.txt' | ForEach-Object {"$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"})
  $checksums | Set-Content -LiteralPath "$kit\SHA256SUMS.txt"
  Compress-Archive -Path "$kit\*" -DestinationPath "$kit.zip" -Force
  Write-Output "Built $kit.zip"
} finally {Pop-Location}
