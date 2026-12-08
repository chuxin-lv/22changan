$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
& (Join-Path $PSScriptRoot '准备离线资源.ps1')
$localSdk = Join-Path $PSScriptRoot '.sdk\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { (Get-Command dotnet -ErrorAction Stop).Source }
$project = Join-Path $PSScriptRoot 'CarTool.csproj'
$output = Join-Path $PSScriptRoot 'artifacts\publish'
$options = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true',
             '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true', '-o', $output)
& $dotnet publish $project @options
if ($LASTEXITCODE -ne 0) { throw "WPF publish failed ($LASTEXITCODE)." }
$exe = @(Get-ChildItem -LiteralPath $output -Filter '*.exe' -File)
if ($exe.Count -ne 1) { throw 'Expected one EXE in the publish directory.' }
Get-FileHash -LiteralPath $exe[0].FullName -Algorithm SHA256
