param(
  [Parameter(Mandatory=$true)][string]$SolutionRoot,
  [ValidateSet('All','Client','ServerManager','Server')][string]$Target='All',
  [string]$IsccPath = "${env:ProgramFiles}\Inno Setup 7\ISCC.exe",
  [switch]$ServerConfigReviewed,
  [ValidateSet('linux-x64','linux-arm64')][string]$ServerRuntime='linux-x64',
  [ValidateSet('win-x64','linux-x64','linux-arm64')][string]$ClientRuntime='win-x64'
)
$ErrorActionPreference='Stop'
$version='0.1.0-beta.3'
$root=(Resolve-Path -LiteralPath $SolutionRoot).Path
$out=Join-Path $root "ACTEVE-Release-$version"
$work=Join-Path $out 'publish'
$dist=Join-Path $out 'dist'
if (!(Test-Path $out)) { New-Item -ItemType Directory -Path $out | Out-Null }
foreach($p in @($work,$dist)){ New-Item -ItemType Directory -Force -Path $p | Out-Null }
function Invoke-Checked([string]$Exe,[string[]]$Arguments){ & $Exe @Arguments; if($LASTEXITCODE -ne 0){ throw "$Exe failed: $LASTEXITCODE" } }
$targets=if($Target -eq 'All'){@('Client','ServerManager','Server')}else{@($Target)}
foreach($t in $targets){
  $projectName=if($t -eq 'Client'){'EAN.Client.Avalonia'}else{"EAN.$t"}
  $proj=Join-Path $root "$projectName\$projectName.csproj"
  if(!(Test-Path $proj)){throw "Missing project: $proj"}
  if(($t -eq 'ServerManager' -or ($t -eq 'Client' -and $ClientRuntime -eq 'win-x64')) -and !(Test-Path $IsccPath)){throw 'Install Inno Setup 7 or specify -IsccPath.'}
}
if($targets -contains 'Server' -and !$ServerConfigReviewed){throw 'Review production server configuration and membership enforcement before packaging. Then rerun with -ServerConfigReviewed.'}
foreach($t in $targets){
  $projectName=if($t -eq 'Client'){'EAN.Client.Avalonia'}else{"EAN.$t"}
  $proj=Join-Path $root "$projectName\$projectName.csproj"
  $rid=if($t -eq 'Server'){$ServerRuntime}elseif($t -eq 'Client'){$ClientRuntime}else{'win-x64'}
  $pub=Join-Path $work "EAN.$t-$rid-$([guid]::NewGuid().ToString('N'))"
  $args=@('publish',$proj,'-c','Release','-r',$rid,'--self-contained','true','-o',$pub,"-p:Version=$version",'-p:AssemblyVersion=0.1.0.0','-p:FileVersion=0.1.0.0','-p:PublishSingleFile=false','-p:PublishTrimmed=false','-p:PublishReadyToRun=false','-p:PublishAot=false')
  if($t -eq 'ServerManager'){$args+=@('-p:Platform=x64','-p:WindowsPackageType=None','-p:WindowsAppSDKSelfContained=true','-p:GenerateAppxPackageOnBuild=false')}
  Invoke-Checked 'dotnet' $args
  if($t -eq 'Server'){
    foreach($name in @('EAN.Server','EAN.Server.dll','EAN.Server.runtimeconfig.json')){if(!(Test-Path (Join-Path $pub $name))){throw "Missing server output: $name"}}
    # Match the existing Server Manager's package allowlist; exclude only known development settings.
    Get-ChildItem -LiteralPath $pub -Recurse -File -Filter 'appsettings.Development.json' | Remove-Item
    foreach($f in Get-ChildItem -LiteralPath $pub -Recurse -Force){
      if(($f.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $f.Name -notmatch '^[A-Za-z0-9_.+\-]+$' -or $f.Name.StartsWith('.') -or $f.Name -in @('private-backups','CorporationTest','backups','logs','data','wwwroot','bin','obj','Properties')){throw "Restricted server package path: $($f.FullName)"}
      if(!$f.PSIsContainer -and $f.Name -notin @('EAN.Server','createdump','EAN.Server.staticwebassets.endpoints.json','appsettings.json','EAN.Server.deps.json','EAN.Server.runtimeconfig.json') -and $f.Extension -notin @('.dll','.so','.pdb') -and $f.Name -notmatch '\.so\.[0-9.]+$'){throw "Unexpected server package file: $($f.FullName)"}
    }
    $expectedMachine=if($rid -eq 'linux-arm64'){183}else{62}
    $header=[IO.File]::ReadAllBytes((Join-Path $pub 'EAN.Server'))
    if($header.Length -lt 20 -or $header[0] -ne 127 -or $header[1] -ne 69 -or $header[2] -ne 76 -or $header[3] -ne 70 -or $header[4] -ne 2 -or $header[5] -ne 1 -or $header[18] -ne $expectedMachine -or $header[19] -ne 0){throw "Server output is not $rid ELF."}
    $zip=Join-Path $dist "ACTEVE-Server-$rid-$version.zip"
    Compress-Archive -Path (Join-Path $pub '*') -DestinationPath $zip -Force
  } elseif($t -eq 'Client' -and $rid -ne 'win-x64') {
    if(!(Test-Path (Join-Path $pub 'EAN.Client.Avalonia'))){throw 'Missing Linux client executable.'}
    $zip=Join-Path $dist "ACTEVE-Client-$rid-$version.zip"
    Compress-Archive -Path (Join-Path $pub '*') -DestinationPath $zip -Force
  } else {
    if(!(Test-Path (Join-Path $pub "$projectName.exe"))){throw "Missing Windows executable: $projectName.exe"}
    $id=if($t -eq 'Client'){'ACTEVE.Client.Avalonia'}else{'ACTEVE.ServerManager'}
    $name=if($t -eq 'Client'){'ACTEVE'}else{'ACTEVE Server Manager'}
    $icon=Join-Path (Split-Path $proj) 'Assets\AppIcon.ico'
    Invoke-Checked $IsccPath @("/DAppKey=$id","/DAppTitle=$name","/DAppExe=$projectName.exe","/DAppVersion=$version","/DSourceFolder=$pub","/DIconFile=$icon","/DReleaseFolder=$dist","/DOutputName=ACTEVE-$t-Setup-$version",(Join-Path $PSScriptRoot 'ACTEVE.iss'))
  }
}
Get-ChildItem -LiteralPath $dist -File | Where-Object Extension -in @('.exe','.zip','.deb','.zst') | Where-Object { $_.Extension -ne '.zst' -or $_.Name.EndsWith('.pkg.tar.zst') } | ForEach-Object { $h=Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256; "$($h.Hash.ToLowerInvariant())  $($_.Name)" } | Set-Content -Encoding ascii (Join-Path $dist 'SHA256SUMS.txt')
Write-Host "Build outputs: $dist"
