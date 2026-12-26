param(
    [Parameter(Mandatory=$true)][string]$Source,
    [switch]$Offline,
    [switch]$PackageOnly
)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$env:DOTNET_ROLL_FORWARD='Major'
$env:DOTNET_CLI_HOME="$PWD\.artifacts"
$env:NUGET_PACKAGES="$PWD\.artifacts\packages"
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:TEMP="$PWD\.artifacts\tmp"
$env:TMP=$env:TEMP
$stage=(Resolve-Path -LiteralPath $Source).Path
if (!(Test-Path -LiteralPath "$stage\Diskly.exe") -or (Test-Path -LiteralPath "$stage\Data")) {
    throw 'Expected a clean Diskly build without user data.'
}
$version=([xml](Get-Content -Raw src\Diskly.csproj)).Project.PropertyGroup.Version
$tools="$PWD\.artifacts\wix"
$wix="$tools\wix.exe"
$work="$PWD\.artifacts"
$output="$PWD\release\Diskly-$version-win-x64.exe"
$icon="$PWD\src\Diskly.ico"
$build=New-Item -ItemType Directory -Force "$work\installer"
$package="$build\Diskly.msi"
if (!(Test-Path $wix)) {
    if($Offline){throw 'WiX is missing. Run once without -Offline.'}
    dotnet tool install wix --version 4.0.6 --tool-path $tools --add-source https://api.nuget.org/v3/index.json
    if($LASTEXITCODE){throw 'WiX installation failed'}
}
# Stable component identities per relative file path.
function Get-ComponentId([string]$relative){
    $hasher=[System.Security.Cryptography.SHA256]::Create()
    try {
        $hash=$hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes('Diskly/'+$relative.ToLowerInvariant()))
        return [guid]::new([byte[]]$hash[0..15])
    } finally { $hasher.Dispose() }
}
function ConvertTo-XmlValue([string]$text){[System.Security.SecurityElement]::Escape($text)}
function Get-PayloadXml([string]$folder) {
    foreach ($item in (Get-ChildItem -LiteralPath $folder -Force | Sort-Object Name)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Links in installer source are not allowed'}
        $relative=$item.FullName.Substring($stage.Length+1)
        $guid=Get-ComponentId $relative
        $id=$guid.ToString('N')
        $name=ConvertTo-XmlValue $item.Name
        if ($item.PSIsContainer) {
            '<Directory Id="D'+$id+'" Name="'+$name+'">'
            Get-PayloadXml $item.FullName
            '</Directory>'
        } else {
            if ($relative -notmatch '^(?:[^\\]+\.(?:exe|dll|json)|ru\\[^\\]+\.dll|licenses\\[^\\]+\.txt|docs\\(?:banner\.svg|0\.6\.0\\compare\.png)|README\.md|LICENSE)$') {throw "Unexpected file: $relative"}
            $fileId=if($relative -eq 'Diskly.exe'){'MainExe'}else{'F'+$id}
            '<Component Id="C'+$id+'" Guid="'+$guid+'">'
            '<File Id="'+$fileId+'" Source="'+(ConvertTo-XmlValue $item.FullName)+'" KeyPath="yes"/>'
            '</Component>'
        }
    }
}
$payload=Get-PayloadXml $stage
$utf8=[Text.UTF8Encoding]::new($false)
$xml=@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
 <Package Name="Diskly" Manufacturer="Filldor2033" Version="$version" Language="1049" Codepage="1251"
          UpgradeCode="0698918A-F0EE-4BC1-88E9-185479B5FAEC" Scope="perUser" InstallerVersion="500">
  <MajorUpgrade AllowSameVersionUpgrades="yes" Schedule="afterInstallInitialize" DowngradeErrorMessage="&#1059;&#1078;&#1077; &#1091;&#1089;&#1090;&#1072;&#1085;&#1086;&#1074;&#1083;&#1077;&#1085;&#1072; &#1073;&#1086;&#1083;&#1077;&#1077; &#1085;&#1086;&#1074;&#1072;&#1103; &#1074;&#1077;&#1088;&#1089;&#1080;&#1103; Diskly."/>
  <MediaTemplate EmbedCab="yes" CompressionLevel="medium"/>
  <Icon Id="Diskly.ico" SourceFile="$(ConvertTo-XmlValue $icon)"/>
  <Property Id="ARPPRODUCTICON" Value="Diskly.ico"/>
  <Property Id="ARPURLINFOABOUT" Value="https://github.com/Filldor2033/Diskly"/>
  <StandardDirectory Id="LocalAppDataFolder">
   <Directory Id="LocalPrograms" Name="Programs">
    <Directory Id="INSTALLFOLDER" Name="Diskly">
     $($payload -join [Environment]::NewLine)
    </Directory>
   </Directory>
  </StandardDirectory>
  <StandardDirectory Id="DesktopFolder">
   <Component Id="DesktopShortcut" Guid="0C1CEF51-1C99-42CB-97AB-8C3A8EBC4948" Condition="DESKTOPLINK=1">
    <Shortcut Id="DesktopDiskly" Name="Diskly" Target="[#MainExe]" WorkingDirectory="INSTALLFOLDER" Icon="Diskly.ico"/>
    <RegistryValue Root="HKCU" Key="Software\Filldor2033\Diskly" Name="Desktop" Type="integer" Value="1" KeyPath="yes"/>
   </Component>
  </StandardDirectory>
  <StandardDirectory Id="ProgramMenuFolder">
   <Component Id="MenuShortcut" Guid="88BC7A9B-70AA-430F-AF20-C31D3473FC5C">
    <Shortcut Id="LaunchDiskly" Name="Diskly" Target="[#MainExe]" WorkingDirectory="INSTALLFOLDER" Icon="Diskly.ico"/>
    <RegistryValue Root="HKCU" Key="Software\Filldor2033\Diskly" Name="Folder" Type="string" Value="[INSTALLFOLDER]"/>
    <RegistryValue Root="HKCU" Key="Software\Filldor2033\Diskly" Name="Installed" Type="integer" Value="1" KeyPath="yes"/>
   </Component>
  </StandardDirectory>
  <Feature Id="Diskly" Title="Diskly" Level="1">
   <ComponentRef Id="MenuShortcut"/>
   <ComponentRef Id="DesktopShortcut"/>
   <ComponentGroupRef Id="Payload"/>
  </Feature>
 </Package>
 <Fragment>
  <ComponentGroup Id="Payload">
   $(([regex]::Matches(($payload -join ' '),'<Component Id="([^"]+)"') | ForEach-Object {'<ComponentRef Id="'+$_.Groups[1].Value+'"/>'}) -join [Environment]::NewLine)
  </ComponentGroup>
 </Fragment>
</Wix>
"@
[IO.File]::WriteAllText("$build\Diskly.wxs",$xml,$utf8)
& $wix build "$build\Diskly.wxs" -arch x64 -intermediateFolder "$build\obj" -pdbtype none -o $package
if($LASTEXITCODE){throw 'MSI build failed'}
if ($PackageOnly) { Get-Item $package; return }
& .\setup\compile.ps1 -Folder $build.FullName -Package $package -Source $stage -Output $output -Version $version
$testExe="$build\SetupChecks.exe"
& .\setup\compile.ps1 -Folder $build.FullName -Package $package -Source $stage -Output $testExe -Version $version -Preview
$checks=Start-Process -FilePath $testExe -WorkingDirectory $PWD.Path -WindowStyle Hidden -PassThru -Wait
if ($checks.ExitCode) { throw 'Setup checks failed. See test-data\setup-*\error.txt.' }
Get-Item $output
