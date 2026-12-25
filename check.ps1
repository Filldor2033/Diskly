$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$work = Join-Path $PSScriptRoot ("test-data\" + [guid]::NewGuid().ToString("N"))
$root = New-Item -ItemType Directory -Path "$work\scope"
New-Item -ItemType Junction -Path "$root\junction" -Target $root.FullName | Out-Null
Write-Output $work
try {
    dotnet run --project tests\Checks.csproj --configuration Release --no-restore -- $work
    $code = $LASTEXITCODE
    if ($code -eq 0 -and (Get-FileHash "$work\Diskly.ico").Hash -ne (Get-FileHash src\Diskly.ico).Hash) {
        Copy-Item -LiteralPath "$work\Diskly.ico" -Destination src\Diskly.ico -Force
    }
} finally {
    $link = Get-Item -LiteralPath "$root\junction"
    if ($link.LinkType -eq 'Junction') { [System.IO.Directory]::Delete($link.FullName, $false) }
}
exit $code
