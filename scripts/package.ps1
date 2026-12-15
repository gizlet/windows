# Builds the Launcher and its installer for one architecture.
#
#   scripts/package.ps1 -Version 1.2.3 [-Arch x64|arm64] [-Output artifacts]
#
# Publishes Gizlet.Launcher self-contained and Gizlet.FlashHelper as one Native AOT executable
# into one folder, checks that the elevated helper imports only DLLs Windows loads from System32, compiles
# installer/GizletLauncher.iss with Inno Setup 7 and writes
# <Output>/installer/GizletSetup-<version>-<arch>.exe.
#
# Signing: when GIZLET_SIGNTOOL_ARGS is set (signtool's certificate arguments, such as
# "/f cert.pfx /p ..." or Azure Trusted Signing's "/dlib ... /dmdf ..."), the Launcher, the flash
# helper, the uninstaller and the installer are Authenticode-signed with a SHA-256 digest and an
# RFC 3161 timestamp, and every signature is verified. GIZLET_REQUIRE_SIGNATURE=1 fails the build
# when they are not.
param(
    [Parameter(Mandatory)][string]$Version,
    [ValidateSet('x64', 'arm64')][string]$Arch = 'x64',
    [string]$Output = 'artifacts'
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
if ($Version -notmatch '^(0|[1-9]\d{0,8})(\.(0|[1-9]\d{0,8})){2}$') { throw "Not a MAJOR.MINOR.PATCH version: $Version" }

$rid = "win-$Arch"
$output = [IO.Path]::GetFullPath($Output)
$publish = Join-Path $output "publish/$rid"
$installerDir = Join-Path $output 'installer'
Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $publish, $installerDir | Out-Null

# Tool output goes to the console, not the pipeline: the script's only output is the installer path.
function Invoke([string]$file, [string[]]$arguments) {
    & $file @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$file exited with $LASTEXITCODE" }
}

# --- signing
$signArgs = $env:GIZLET_SIGNTOOL_ARGS
$signtool = $null
if ($signArgs) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signtool = Get-ChildItem $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (-not $signtool) { throw 'signtool.exe not found in the Windows SDK' }
}
$timestamp = if ($env:GIZLET_TIMESTAMP_URL) { $env:GIZLET_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }
$signLine = if ($signtool) { "`"$signtool`" sign /fd SHA256 /tr $timestamp /td SHA256 $signArgs" } else { $null }

# GIZLET_SIGNTOOL_ARGS as signtool's own arguments: words, or "quoted words" kept whole.
$signArgList = @([regex]::Matches("$signArgs", '"([^"]*)"|(\S+)') | ForEach-Object { if ($_.Groups[1].Success) { $_.Groups[1].Value } else { $_.Groups[2].Value } })

function Sign([string]$file) {
    if (-not $signtool) { return }
    Invoke $signtool (@('sign', '/fd', 'SHA256', '/tr', $timestamp, '/td', 'SHA256') + $signArgList + @($file))
}

function Assert-Signed([string]$file) {
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ($signature.Status -ne 'Valid' -or -not $signature.TimeStamperCertificate) {
        throw "$file is not validly signed and timestamped: $($signature.Status) $($signature.StatusMessage)"
    }
    Write-Host "Signed: $(Split-Path -Leaf $file) by $($signature.SignerCertificate.Subject)"
}

# The helper runs elevated from this user-writable folder, so it is one native executable with
# nothing beside it to replace, and only System32 DLLs (Windows' KnownDLLs and API sets) load into it.
# It is built (and signed) first: the Launcher carries its SHA-256 and elevates nothing else.
$helperOut = Join-Path $output "publish/helper-$rid"
Remove-Item -Recurse -Force $helperOut -ErrorAction SilentlyContinue
Invoke dotnet @('publish', 'src/Gizlet.FlashHelper/Gizlet.FlashHelper.csproj', '--configuration', 'Release', '--runtime', $rid,
    "-p:Version=$Version", '--output', $helperOut)
$helperExe = Join-Path $helperOut 'Gizlet.FlashHelper.exe'
if (-not (Test-Path $helperExe)) { throw 'Gizlet.FlashHelper.exe was not published' }
& (Join-Path $PSScriptRoot 'check-imports.ps1') $helperExe
Sign $helperExe
$helperSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $helperExe).Hash.ToLowerInvariant()

$launcherArgs = @('publish', 'src/Gizlet.Launcher/Gizlet.Launcher.csproj', '--configuration', 'Release', '--runtime', $rid,
    '--self-contained', 'true', "-p:Version=$Version", "-p:Platform=$Arch", '-p:PublishReadyToRun=true', '-p:GizletPackaged=true',
    "-p:GizletHelperSha256=$helperSha256", '--output', $publish)
if (-not $signLine) { $launcherArgs += '-p:GizletUnsignedUpdates=true' }
Invoke dotnet $launcherArgs

Copy-Item -LiteralPath $helperExe -Destination $publish -Force
foreach ($stale in 'Gizlet.FlashHelper.dll', 'Gizlet.FlashHelper.deps.json', 'Gizlet.FlashHelper.runtimeconfig.json') {
    if (Test-Path (Join-Path $publish $stale)) { throw "$stale must not be shipped beside the helper" }
}
foreach ($exe in 'Gizlet.Launcher.exe', 'Gizlet.FlashHelper.exe', 'SDL3.dll') {
    if (-not (Test-Path (Join-Path $publish $exe))) { throw "$exe was not published" }
}
if ((Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $publish 'Gizlet.FlashHelper.exe')).Hash.ToLowerInvariant() -ne $helperSha256) {
    throw 'The shipped helper is not the one the Launcher was built for'
}
Write-Host "Helper SHA-256: $helperSha256"

Sign (Join-Path $publish 'Gizlet.Launcher.exe')
$gameHost = Join-Path $publish 'gizlet-game-host.exe'
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $gameHost).Hash -ne '0A3F808A59F7099A8FB6CE12EB5818A7145BFE6DC99D232735FE2A5D072EB9BF') {
    throw 'The Gizlet game host checksum does not match'
}
Sign $gameHost

# gizlet-card (gizlet/card-tool, GPL-2.0), pinned in Directory.Build.props. It is shipped as released
# and never signed here: the helper runs it only when its SHA-256 is the pinned one.
$cardPin = ([xml](Get-Content -Raw 'Directory.Build.props')).Project.PropertyGroup | ForEach-Object { $_.GizletCardSha256 } | Where-Object { $_ } | Select-Object -First 1
$card = Join-Path $publish 'gizlet-card.exe'
if (-not $cardPin) { throw 'Directory.Build.props pins no gizlet-card' }
if (-not (Test-Path $card)) { throw 'gizlet-card.exe was not published' }
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $card).Hash -ne $cardPin.ToUpperInvariant()) { throw 'The gizlet-card checksum does not match its pin' }
foreach ($notice in 'gizlet-card-LICENSE.txt', 'gizlet-card-NOTICE.txt') {
    if (-not (Test-Path (Join-Path $publish $notice))) { throw "$notice was not published" }
}

# gizlet-lan (gizlet/lan, MIT OR Apache-2.0) and WHQL-signed wintun.dll (Wintun 0.14.1), pinned
# in Directory.Build.props. Shipped unmodified and never re-signed here: the elevated helper checks
# both SHA-256 hashes before launching gizlet-lan.exe, and wintun.dll retains its WHQL signature.
$propsXml = [xml](Get-Content -Raw 'Directory.Build.props')
$lanPin = $propsXml.Project.PropertyGroup | ForEach-Object { $_.GizletLanSha256 } | Where-Object { $_ } | Select-Object -First 1
$wintunPin = $propsXml.Project.PropertyGroup | ForEach-Object { $_.WintunDllSha256 } | Where-Object { $_ } | Select-Object -First 1
$lanExe = Join-Path $publish 'gizlet-lan.exe'
$wintunDll = Join-Path $publish 'wintun.dll'
if (-not $lanPin) { throw 'Directory.Build.props pins no gizlet-lan' }
if (-not $wintunPin) { throw 'Directory.Build.props pins no wintun.dll' }
if (-not (Test-Path $lanExe)) { throw 'gizlet-lan.exe was not published' }
if (-not (Test-Path $wintunDll)) { throw 'wintun.dll was not published' }
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $lanExe).Hash -ne $lanPin.ToUpperInvariant()) { throw 'The gizlet-lan checksum does not match its pin' }
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $wintunDll).Hash -ne $wintunPin.ToUpperInvariant()) { throw 'The wintun.dll checksum does not match its pin' }
foreach ($notice in 'gizlet-lan-LICENSE-MIT.txt', 'gizlet-lan-LICENSE-APACHE.txt', 'wintun-LICENSE.txt') {
    if (-not (Test-Path (Join-Path $publish $notice))) { throw "$notice was not published" }
}

# --- installer
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 7 (ISCC.exe) not found; run scripts/install-inno.ps1' }
$isccArgs = @("/DAppVersion=$Version", "/DArch=$Arch", "/DSource=$publish", "/DOutput=$installerDir", '/Qp')
# ISCC reads its command line without backslash escapes: quotes inside the sign command are $q.
if ($signLine) { $isccArgs += @('/DSign=1', ('/Ssign=' + $signLine.Replace('"', '$q') + ' $f')) }
Invoke $iscc ($isccArgs + @('installer/GizletLauncher.iss'))
$installer = Join-Path $installerDir "GizletSetup-$Version-$Arch.exe"
if (-not (Test-Path $installer)) { throw "$installer was not built" }
Sign $installer

if ($signLine -or $env:GIZLET_REQUIRE_SIGNATURE -eq '1') {
    Assert-Signed (Join-Path $publish 'Gizlet.Launcher.exe')
    Assert-Signed (Join-Path $publish 'Gizlet.FlashHelper.exe')
    Assert-Signed $installer
}
Write-Host "Installer: $installer"
Write-Output $installer
