param(
    [Parameter(Mandatory=$true)][string]$Folder,
    [Parameter(Mandatory=$true)][string]$Package,
    [Parameter(Mandatory=$true)][string]$Source,
    [Parameter(Mandatory=$true)][string]$Output,
    [Parameter(Mandatory=$true)][string]$Version,
    [switch]$Preview
)
$ErrorActionPreference='Stop'
$fx="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$src=(Resolve-Path -LiteralPath $Source).Path
$icon="$PSScriptRoot\..\src\Diskly.ico"
$size=[Math]::Ceiling((Get-ChildItem -LiteralPath $src -Recurse -File | Measure-Object Length -Sum).Sum/1MB)
$digest=(Get-FileHash -LiteralPath $Package -Algorithm SHA256).Hash
$info=@"
using System.Reflection;
[assembly:AssemblyTitle("Diskly")]
[assembly:AssemblyProduct("Diskly")]
[assembly:AssemblyCompany("Filldor2033")]
[assembly:AssemblyVersion("$Version.0")]
[assembly:AssemblyFileVersion("$Version.0")]
internal static class Build {
    internal const string Version="$Version", Hash="$digest";
    internal const int Size=$size;
}
"@
[IO.File]::WriteAllText("$Folder\Info.cs",$info)
$extra=@()
if ($Preview) { $extra=@('/main:SetupChecks',"$PSScriptRoot\SetupChecks.cs") }
& "$fx\csc.exe" /nologo /target:winexe /optimize+ /platform:x64 /codepage:65001 /warnaserror+ "/out:$Output" @extra `
    "/win32icon:$icon" "/win32manifest:$PSScriptRoot\app.manifest" `
    "/reference:$fx\WPF\PresentationFramework.dll" "/reference:$fx\WPF\PresentationCore.dll" `
    "/reference:$fx\WPF\WindowsBase.dll" "/reference:$fx\System.Xaml.dll" `
    "/resource:$PSScriptRoot\Setup.xaml,Window" "/resource:$icon,Logo" "/resource:$Package,Package" `
    "/resource:$src\LICENSE,License" "$Folder\Info.cs" "$PSScriptRoot\Setup.cs"
if ($LASTEXITCODE) {throw 'Failed to compile Diskly Setup'}
