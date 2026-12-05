# Opens the installed Launcher's real window and walks its pages, as a user would, saving a
# screenshot of each: Apps, Store, Flash a card, Logs, Settings and Controllers in English and light, then
# Apps again in Simplified Chinese and dark from a profile's settings, with Controllers showing a changed
# mapping. The Apps page holds a Store install that follows the dev channel (the unlisted
# gizlet/channels-test), shown with its DEV marker and its Update channel menu open. Fails when the
# Launcher does not show a window or exits on its own. Uses its own GIZLET_PREFIX, so no user data is
# touched.
#
#   scripts/ui-check.ps1 -Launcher <Gizlet.Launcher.exe> -Output <folder for PNGs>
param([Parameter(Mandatory)][string]$Launcher, [Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -Namespace Gizlet -Name Win -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out RECT rect);
[DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
public struct RECT { public int Left, Top, Right, Bottom; }
'@
[void][Gizlet.Win]::SetProcessDPIAware()
New-Item -ItemType Directory -Force $Output | Out-Null
$prefix = Join-Path ([IO.Path]::GetTempPath()) ('gizlet-ui-' + [guid]::NewGuid().ToString('N'))
# Only the Launchers this check starts get the temporary data folder; the caller's shell keeps its own.
$savedPrefix = $env:GIZLET_PREFIX
$started = [Collections.Generic.List[int]]::new()
if (Get-Process -Name 'Gizlet.Launcher' -ErrorAction SilentlyContinue) {
    throw 'Gizlet Launcher is already running; close it first (only one runs per Windows user).'
}

function Open-Launcher {
    $env:GIZLET_PREFIX = $prefix
    try {
        $process = Start-Process -FilePath $Launcher -PassThru
    } finally {
        $env:GIZLET_PREFIX = $savedPrefix
    }
    $started.Add($process.Id)
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 500
        if ($process.HasExited) { Show-Log; throw "The Launcher exited with $($process.ExitCode) before showing a window" }
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { Start-Sleep -Seconds 6; return $process }
    }
    Show-Log
    throw 'The Launcher showed no window within 60 seconds'
}

function Show-Log {
    $log = Join-Path $prefix 'device/launcher.log'
    if (Test-Path $log) { Write-Host '--- launcher.log'; Get-Content $log | Select-Object -Last 40 | Write-Host }
}

# The window handle, read again from the running process: a cached Process object goes stale.
function Window($process) {
    for ($i = 0; $i -lt 40; $i++) {
        if ($process.HasExited) { Show-Log; throw "The Launcher exited with $($process.ExitCode)" }
        $handle = (Get-Process -Id $process.Id -ErrorAction SilentlyContinue).MainWindowHandle
        if ($handle -and [IntPtr]$handle -ne [IntPtr]::Zero) { return [IntPtr]$handle }
        Start-Sleep -Milliseconds 500
    }
    throw 'The Launcher has no visible window'
}

function Snap($process, [string]$name) {
    $window = Window $process
    [void][Gizlet.Win]::ShowWindow($window, 9)
    [void][Gizlet.Win]::SetForegroundWindow($window)
    Start-Sleep -Milliseconds 800
    $rect = New-Object Gizlet.Win+RECT
    [void][Gizlet.Win]::GetWindowRect($window, [ref]$rect)
    $width = $rect.Right - $rect.Left; $height = $rect.Bottom - $rect.Top
    if ($width -lt 200 -or $height -lt 200) { throw "The window is $width x $height" }
    $bitmap = New-Object Drawing.Bitmap $width, $height
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
    $bitmap.Save((Join-Path $Output "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bitmap.Dispose()
    Write-Host "Saved $name.png ($width x $height)"
}

# The whole screen, for menus that open beyond the window.
function Snap-Screen([string]$name) {
    $bounds = [Windows.Forms.SystemInformation]::VirtualScreen
    $bitmap = New-Object Drawing.Bitmap $bounds.Width, $bounds.Height
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.Left, $bounds.Top, 0, 0, $bitmap.Size)
    $bitmap.Save((Join-Path $Output "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
    $graphics.Dispose(); $bitmap.Dispose()
    Write-Host "Saved $name.png ($($bounds.Width) x $($bounds.Height))"
}

function Press($process, [string]$keys, [int]$wait = 4) {
    [void][Gizlet.Win]::SetForegroundWindow((Window $process))
    Start-Sleep -Milliseconds 400
    [Windows.Forms.SendKeys]::SendWait($keys)
    Start-Sleep -Seconds $wait
}

# Clicks the button with this automation ID, for pages without a shortcut.
function Invoke-Button($process, [string]$id, [int]$wait = 3) {
    $root = [Windows.Automation.AutomationElement]::FromHandle((Window $process))
    $condition = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    $button = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    if (-not $button) { throw "The window has no $id button" }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Seconds $wait
}

# The element with this automation ID in any of the Launcher's windows: menus may open in their own.
function Find-Element($process, [string]$id) {
    $mine = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    $named = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    foreach ($window in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children, $mine)) {
        $found = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $named)
        if ($found) { return $found }
    }
    return $null
}

# Opens the seeded app's actions and their Update channel submenu, which reads the versions from the Store.
function Show-ChannelMenu($process, [string]$name) {
    Invoke-Button $process 'AppActions:io.gizlet.channels-test' 2
    $channel = $null
    for ($i = 0; $i -lt 10 -and -not $channel; $i++) { $channel = Find-Element $process 'UpdateChannel'; if (-not $channel) { Start-Sleep -Milliseconds 500 } }
    if (-not $channel) { Snap-Screen "$name-missing"; throw 'The app actions have no Update channel menu' }
    try {
        $channel.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    } catch {
        Write-Warning "Could not expand the Update channel menu: $_"
    }
    Start-Sleep -Seconds 4
    Snap-Screen $name
    Press $process '{ESC}' 1
    Press $process '{ESC}' 1
}

try {
    # A Store install as gizlet/channels-test's dev release would leave it, following the dev channel.
    $seed = Join-Path $prefix 'device/apps/io.gizlet.channels-test'
    New-Item -ItemType Directory -Force $seed, (Join-Path $prefix 'device/store') | Out-Null
    '{"schema":2,"kind":"app","id":"io.gizlet.channels-test","name":"Channels Test","version":"0.1.0-dev.18","runtime":1,"target":"x86_64-pc-windows-msvc","tier":"full","entry":"bin/channels-test.exe","color":"#6D3FE0"}' |
        Set-Content -LiteralPath (Join-Path $seed 'manifest.json') -Encoding utf8
    '{"io.gizlet.channels-test":{"repo":"github.com/gizlet/channels-test","repository_id":1484299885,"tag":"v0.1.0-dev.18","channel":"dev"}}' |
        Set-Content -LiteralPath (Join-Path $prefix 'device/store/origins.json') -Encoding utf8

    $running = Open-Launcher
    Snap $running '1-apps'
    Show-ChannelMenu $running '1-apps-channel'
    Press $running '^2' 10; Snap $running '2-store'
    $storeWindow = Window $running
    $storeRect = New-Object Gizlet.Win+RECT
    if (-not [Gizlet.Win]::GetWindowRect($storeWindow, [ref]$storeRect)) { throw 'Cannot read the Store window bounds' }
    $storeHeight = $storeRect.Bottom - $storeRect.Top
    if (-not [Gizlet.Win]::MoveWindow($storeWindow, $storeRect.Left, $storeRect.Top, 720, $storeHeight, $true)) { throw 'Cannot narrow the Store window' }
    Snap $running '2-store-narrow'
    if (-not [Gizlet.Win]::MoveWindow($storeWindow, $storeRect.Left, $storeRect.Top, ($storeRect.Right - $storeRect.Left), $storeHeight, $true)) { throw 'Cannot restore the Store window' }
    Press $running '^3' 6; Snap $running '3-flash'
    Press $running '^4' 4; Snap $running '4-logs'
    Press $running '^5' 4; Snap $running 'updates'
    $log = Join-Path $prefix 'device/launcher.log'
    if (-not (Test-Path $log) -or -not (Select-String -LiteralPath $log -Pattern 'Gizlet Launcher .* on Windows' -Quiet)) {
        throw 'The launcher did not record its startup in launcher.log'
    }
    Press $running '^,' 4; Snap $running '5-settings'
    Invoke-Button $running 'OpenControllers'; Snap $running '5-controllers'
    Stop-Process -Id $running.Id -Force
    Start-Sleep -Seconds 2

    # The same profile, now in Simplified Chinese and dark, with K moved from A to B and a larger left dead zone.
    $profile = Get-ChildItem (Join-Path $prefix 'profiles') -Directory | Where-Object { $_.Name -notlike '.*' } | Select-Object -First 1
    if (-not $profile) { throw 'The first start made no profile' }
    '{"language":"zh-CN","theme":"dark","favorites":[],"recent":[]}' | Set-Content -LiteralPath (Join-Path $profile.FullName 'settings.json') -Encoding utf8
    '{"version":1,"keyboard":{"a":["Space","Enter"],"b":["Backspace","KeyJ","KeyK"]},"sticks":{"left":{"deadzone":0.5}}}' |
        Set-Content -LiteralPath (Join-Path $profile.FullName 'input.json') -Encoding utf8
    $running = Open-Launcher
    Snap $running '6-apps-zh-dark'
    Show-ChannelMenu $running '6-apps-channel-zh-dark'
    Press $running '^2' 10; Snap $running '7-store-zh-dark'
    Press $running '^4' 4; Snap $running '8-logs-zh-dark'
    Press $running '^5' 4; Snap $running 'updates-zh-dark'
    Press $running '^,' 4; Invoke-Button $running 'OpenControllers'; Snap $running 'controllers-zh-dark'
    Stop-Process -Id $running.Id -Force
    foreach ($locale in @('ja', 'zh-TW')) {
        Start-Sleep -Seconds 2
        ('{"language":"' + $locale + '","theme":"light"}') | Set-Content -LiteralPath (Join-Path $profile.FullName 'settings.json') -Encoding utf8
        $running = Open-Launcher
        Press $running '^,' 3; Snap $running "settings-$locale"
        Press $running '^4' 3; Snap $running "logs-$locale"
        Stop-Process -Id $running.Id -Force
    }
    Show-Log
    Write-Host 'UI check passed'
} finally {
    # Only what this check started: never a Launcher the user has open.
    foreach ($id in $started) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    $env:GIZLET_PREFIX = $savedPrefix
    Start-Sleep -Seconds 1
    Remove-Item -Recurse -Force $prefix -ErrorAction SilentlyContinue
}
