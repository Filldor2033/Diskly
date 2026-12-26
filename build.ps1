param([switch]$Offline,[switch]$SideBySide,[switch]$Installer)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:DOTNET_CLI_HOME = "$PWD\.artifacts"
$env:NUGET_PACKAGES = "$PWD\.artifacts\packages"
$env:NUGET_HTTP_CACHE_PATH = "$PWD\.artifacts\http"
$env:TEMP = "$PWD\.artifacts\tmp"
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force $env:TEMP | Out-Null
if ($Offline) {
    dotnet restore tests\Checks.csproj --source "$env:NUGET_PACKAGES" -p:NuGetAudit=false
} else {
    dotnet restore tests\Checks.csproj --source https://api.nuget.org/v3/index.json
}
if ($LASTEXITCODE) { throw 'Restore failed' }
& .\check.ps1
if ($LASTEXITCODE) { throw 'Checks failed' }
$stage = Join-Path $PWD (".artifacts\publish-" + [guid]::NewGuid().ToString('N') + "\Diskly")
dotnet publish src\Diskly.csproj --no-restore -c Release -r win-x64 --self-contained true -o $stage -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE) { throw 'Publish failed' }
Copy-Item -LiteralPath .\README.md -Destination $stage
New-Item -ItemType Directory -Path "$stage\docs\0.6.0" -Force | Out-Null
Copy-Item -LiteralPath .\docs\banner.svg -Destination "$stage\docs"
Copy-Item -LiteralPath .\docs\0.6.0\compare.png -Destination "$stage\docs\0.6.0"
Copy-Item -LiteralPath .\LICENSE -Destination "$stage\LICENSE"
$licenses = New-Item -ItemType Directory -Path "$stage\licenses"
$version = (Get-Content -Raw -LiteralPath "$stage\Diskly.deps.json" | ConvertFrom-Json).libraries.PSObject.Properties.Name |
    Where-Object { $_ -match 'Microsoft\.NETCore\.App\.Runtime\.win-x64/' } | Select-Object -First 1
$version = $version.Split('/')[-1]
Copy-Item -LiteralPath "$env:NUGET_PACKAGES\microsoft.netcore.app.runtime.win-x64\$version\LICENSE.TXT" -Destination "$licenses\dotnet.txt"
Copy-Item -LiteralPath "$env:NUGET_PACKAGES\microsoft.netcore.app.runtime.win-x64\$version\THIRD-PARTY-NOTICES.TXT" -Destination $licenses
Copy-Item -LiteralPath "$env:NUGET_PACKAGES\microsoft.windowsdesktop.app.runtime.win-x64\$version\LICENSE" -Destination "$licenses\desktop.txt"
@(
    'Microsoft.Data.Sqlite - Copyright Microsoft Corporation. MIT license, see dotnet.txt.'
    'SQLitePCLRaw - Copyright 2014-2024 SourceGear, LLC. Apache License 2.0, see THIRD-PARTY-NOTICES.TXT.'
    'SQLite - public domain.'
) | Set-Content -Encoding UTF8 "$licenses\sqlite.txt"
$tag = ([xml](Get-Content -Raw src\Diskly.csproj)).Project.PropertyGroup.Version
$target = if ($SideBySide) { "release\Diskly-$tag" } else { 'release\Diskly' }
if (Get-Process Diskly -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$PWD\$target\Diskly.exe" }) {
    throw "Close Diskly before updating $target."
}
New-Item -ItemType Directory -Force $target | Out-Null
Get-ChildItem -LiteralPath $stage | Copy-Item -Destination $target -Recurse -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = Join-Path (Split-Path $stage) 'Diskly-win-x64.zip'
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $archive, [System.IO.Compression.CompressionLevel]::Optimal, $true)
Copy-Item -LiteralPath $archive -Destination "release\Diskly-$tag-win-x64.zip" -Force
if (-not ('DisklyShellNotify' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class DisklyShellNotify {
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern void SHChangeNotify(int change,uint flags,string path,System.IntPtr unused);
}
'@
}
[DisklyShellNotify]::SHChangeNotify(0x2000,0x0005,"$PWD\$target\Diskly.exe",[IntPtr]::Zero)
if (-not $SideBySide) { Copy-Item -LiteralPath $archive -Destination release\Diskly-win-x64.zip -Force }
Get-Item $target\Diskly.exe, "release\Diskly-$tag-win-x64.zip"
if($Installer){ & .\installer.ps1 -Source $stage -Offline:$Offline }
