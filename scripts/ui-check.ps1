# Opens the installed Launcher's real window and walks its pages, as a user would, saving a
# screenshot of each: Apps, Store, TF card, Logs, My Gizlets (signed out, asking to sign in to gizlet.io),
# Settings and Controllers in English and light, then
# Apps again in Simplified Chinese and dark from a profile's settings, with Controllers showing a changed
# mapping. The Apps page holds a Store install that follows the dev channel (the unlisted
# gizlet/channels-test), shown with its DEV marker and its Update channel menu open. The TF card page
# runs on in-memory demo cards (GIZLET_DEMO_CARDS=1) and the profile has Store favorites, two of them
# with cached handheld packages: it is walked through choosing a card, managing it, a service's
# confirmation, the changes (kept while every page is built again for another theme and back), writing,
# the result (its eject busy once and tried again), the same card again with what was written tagged On the
# card and the bar saying how many changes wait on it, then a second write, an older card (and its Files tab's notice), an interrupted one, the Files tab and
# erasing a new card, in both runs; a file is copied in on the Files tab, with Eject held until it is
# done and the free space read again; the erase view is built again with favorites off and on, an image
# file is chosen in the real file dialog, and a write that fails gives the page back. Last, the publish
# console signed in, its Build and Settings tabs in light and dark, against a gizlet.io on a loopback port,
# with its Install on handheld menu open. The Handhelds page asks to sign in while signed out; signed in,
# it runs on in-memory demo handhelds (GIZLET_DEMO_HANDHELDS=1): the list in its four states, then one
# opened, its Apps, Files and System tabs (with the log), in light, dark and Simplified Chinese. The Virtual
# LAN page asks to sign in while signed out; signed in, it runs on in-memory demo LANs (GIZLET_DEMO_LAN=1):
# one hosted on this PC with its devices, one hosted here before, one on another computer, the LANs joined
# and asked to join, an invite and a request waiting, then the Members sheet, in light, dark and Simplified Chinese.
# Fails when the Launcher does not show a window or exits on its own.
# Uses its own GIZLET_PREFIX, so no user data is touched.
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
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);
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
    $env:GIZLET_DEMO_CARDS = '1'
    $env:GIZLET_DEMO_HANDHELDS = '1'
    $env:GIZLET_DEMO_LAN = '1'
    try {
        $process = Start-Process -FilePath $Launcher -PassThru
    } finally {
        $env:GIZLET_PREFIX = $savedPrefix
        Remove-Item Env:GIZLET_DEMO_CARDS -ErrorAction SilentlyContinue
        Remove-Item Env:GIZLET_DEMO_HANDHELDS -ErrorAction SilentlyContinue
        Remove-Item Env:GIZLET_DEMO_LAN -ErrorAction SilentlyContinue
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

# Whether the Launcher is still running, and what Windows recorded if it ended.
function Show-Exit($process) {
    $process.Refresh()
    if (-not $process.HasExited) { Write-Host "The Launcher is still running (window $((Get-Process -Id $process.Id -ErrorAction SilentlyContinue).MainWindowHandle))."; return }
    Write-Host ("The Launcher exited with 0x{0:X8}." -f $process.ExitCode)
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-20) } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in 'Application Error', '.NET Runtime', 'Windows Error Reporting' -and $_.Message -match 'Gizlet' } |
        Select-Object -First 3 | ForEach-Object { Write-Host "--- $($_.ProviderName) $($_.TimeCreated)"; Write-Host $_.Message }
}

# A gizlet.io on a loopback port: answers "METHOD /path" from $routes with 200 and its JSON, anything else
# with 404, one request per connection. The Launcher reaches it through GIZLET_MIRROR.
function Start-FakeSite([hashtable]$routes) {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $requests = [Collections.Concurrent.ConcurrentQueue[string]]::new()
    $shell = [powershell]::Create()
    $null = $shell.AddScript({
        param($listener, $routes, $requests)
        while ($true) {
            try { $client = $listener.AcceptTcpClient() } catch { return }
            try {
                $stream = $client.GetStream()
                $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::ASCII, $false, 8192, $true)
                $request = $reader.ReadLine()
                $length = 0
                while ($header = $reader.ReadLine()) {
                    if ($header -match '^Content-Length:\s*(\d+)') { $length = [int]$Matches[1] }
                }
                if ($length -gt 0) { $null = $reader.ReadBlock([char[]]::new($length), 0, $length) }
                $method, $target, $null = $request -split ' '
                $requests.Enqueue("$method $target")
                $body = $routes["$method $(($target -split '\?')[0])"]
                $status = if ($null -ne $body) { '200 OK' } else { '404 Not Found' }
                if ($null -eq $body) { $body = '{"error":{"code":"not_found","message":"Not here."}}' }
                $bytes = [Text.Encoding]::UTF8.GetBytes($body)
                $head = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 $status`r`nContent-Type: application/json`r`nContent-Length: $($bytes.Length)`r`nConnection: close`r`n`r`n")
                $stream.Write($head, 0, $head.Length)
                $stream.Write($bytes, 0, $bytes.Length)
                $stream.Flush()
            } catch {
            } finally {
                $client.Close()
            }
        }
    }).AddArgument($listener).AddArgument($routes).AddArgument($requests)
    $null = $shell.BeginInvoke()
    [pscustomobject]@{ Origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"; Listener = $listener; Shell = $shell; Requests = $requests }
}

function Stop-FakeSite($site) {
    $site.Listener.Stop()
    $null = $site.Shell.BeginStop($null, $null)
}

# Signs the next Launcher in: the token DPAPI-protected for this user, as Gizlet.Windows.Dpapi keeps it.
function Save-Token([string]$token) {
    if (-not ('Gizlet.Dpapi' -as [type])) {
        Add-Type -Namespace Gizlet -Name Dpapi -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct Blob { public int Size; public IntPtr Data; }
[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
static extern bool CryptProtectData(ref Blob data, string description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
[DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
public static byte[] Protect(byte[] secret, byte[] salt) {
    var data = new Blob { Size = secret.Length, Data = Marshal.AllocHGlobal(secret.Length) };
    var entropy = new Blob { Size = salt.Length, Data = Marshal.AllocHGlobal(salt.Length) };
    try {
        Marshal.Copy(secret, 0, data.Data, secret.Length);
        Marshal.Copy(salt, 0, entropy.Data, salt.Length);
        Blob output;
        if (!CryptProtectData(ref data, null, ref entropy, IntPtr.Zero, IntPtr.Zero, 1, out output)) throw new InvalidOperationException("CryptProtectData failed: " + Marshal.GetLastWin32Error());
        try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, output.Size); return result; }
        finally { LocalFree(output.Data); }
    } finally { Marshal.FreeHGlobal(data.Data); Marshal.FreeHGlobal(entropy.Data); }
}
'@
    }
    $bytes = [Gizlet.Dpapi]::Protect([Text.Encoding]::UTF8.GetBytes($token), [Text.Encoding]::UTF8.GetBytes('gizlet-launcher-account'))
    New-Item -ItemType Directory -Force (Join-Path $prefix 'device') | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $prefix 'device/account.token'), $bytes)
}

# My Gizlets on the loopback site includes a GitHub project and a hosted project with builds.
function Publish-Routes {
    $repo = 'gizlet.io/idy/recettear-rust'
    $installed = '{"id":"io.gizlet.channels-test","repo":"github.com/gizlet/channels-test","name":"Channels Test","kind":"app","category":"app","version":"0.1.0-dev.18","targets":["x86_64-pc-windows-msvc"],"tiers":["full"]}'
    $all = '"gizlet-os","windows","macos","web"'
    $builds = @(
        '{"build":7,"tag":"v0.1.2-dev.7","version":"0.1.2-dev.7","channel":"dev","status":"failed","role":"failed","is_stable":false,"is_previous_stable":false,"promotable":false,"source":{"kind":"windows","commit":"4f2a9c1e"},"platforms":["gizlet-os","windows"],"error":"entry bin/recettear.exe is not executable","created_at":"2026-12-09T07:52:00Z"}',
        ('{"build":6,"tag":"v0.1.2-dev.6","version":"0.1.2-dev.6","channel":"dev","status":"ready","role":"latest","is_stable":false,"is_previous_stable":false,"promotable":true,"source":{"kind":"github-actions","commit":"4f2a9c1e"},"platforms":[' + $all + '],"created_at":"2026-12-09T07:42:00Z"}'),
        ('{"build":5,"tag":"v0.1.1-dev.5","version":"0.1.1-dev.5","channel":"dev","status":"ready","role":"spare","is_stable":false,"is_previous_stable":false,"promotable":true,"source":{"kind":"api-key"},"platforms":[' + $all + '],"created_at":"2026-12-08T02:06:00Z"}'),
        ('{"build":5,"tag":"v0.1.1","version":"0.1.1","channel":"stable","status":"ready","role":"stable","is_stable":true,"is_previous_stable":false,"promotable":false,"platforms":[' + $all + '],"created_at":"2026-12-08T03:00:00Z"}'),
        ('{"build":4,"tag":"v0.1.0","version":"0.1.0","channel":"stable","status":"ready","role":"previous_stable","is_stable":false,"is_previous_stable":true,"promotable":true,"platforms":[' + $all + '],"created_at":"2026-12-07T03:00:00Z"}')
    ) -join ','
    $listJson = '{"gizlets":[{"repo":"' + $repo + '","owner":"idy","slug":"recettear-rust","id":"io.gizlet.recettear","name":"Recettear","kind":"app","category":"game","platform":"native","version":"0.1.2","next_build":8,"updated_at":"2026-12-09T07:52:00Z","hosted":true,"can_manage":true,"gizlet_id":"k3x9"},' +
        '{"repo":"github.com/demo/paper-plane","name":"Paper Plane","id":"io.gizlet.plane","updated_at":"2026-12-06T10:00:00Z","hosted":false,"can_manage":true}]}'
    $manageJson = '{"kind":"hosted","can_manage":true,"repo":"' + $repo + '","owner":"idy","slug":"recettear-rust","id":"io.gizlet.recettear","name":"Recettear","gizlet_kind":"app","category":"game","platform":"native","repository_id":1000000000042,' +
        '"version":"0.1.2","next_build":8,"stable_tag":"v0.1.1","previous_stable_tag":"v0.1.0","stable":"v0.1.1","dev":"v0.1.2-dev.6","github":null,"short_link":"k3x9","gizlet_id":"k3x9","share_url":"https://gizlet.io/idy/recettear-rust","visibility":"listed","latest_art":[],"latest_reusable_assets":[],"builds":[' + $builds + ']}'
    @{
        'GET /api/v1/featured' = '{"hero":[' + $installed + '],"sections":[]}'
        'GET /api/v1/gizlets' = '{"gizlets":[' + $installed + '],"next_cursor":null}'
        'GET /api/v1/gizlets/github.com/gizlet/channels-test' = $installed
        'GET /api/v1/me' = '{"user":{"name":"Yan","handle":"idy","link_min_length":6}}'
        'GET /api/v1/me/gizlets' = $listJson
        'GET /api/v1/hosted' = $listJson
        'GET /api/v1/gizlets/github.com/demo/paper-plane/manage' = '{"kind":"github","repo":"github.com/demo/paper-plane","name":"Paper Plane","id":"io.gizlet.plane","can_manage":true,"latest_reusable_assets":[],"builds":[]}'
        'POST /api/v1/hosted/inspect' = '{"id":"io.gizlet.recettear","name":"Recettear","version":"0.1.2","files":[],"assets":[],"packages":[{"platform":"gizlet-os","target":"aarch64-unknown-linux-gnu","tier":"lite","assets":[]}]}'
        "GET /api/v1/gizlets/$repo/manage" = $manageJson
        "GET /api/v1/gizlets/$repo/builds" = $manageJson
    }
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

# The element with this automation ID, found in any of the Launcher's windows within a few seconds.
function Wait-Element($process, [string]$id, [int]$seconds = 10) {
    for ($i = 0; $i -lt $seconds * 2; $i++) {
        $found = Find-Element $process $id
        if ($found) { return $found }
        Start-Sleep -Milliseconds 500
    }
    Snap-Screen "missing-$($id -replace '[^A-Za-z0-9-]', '_')"
    $status = Find-Element $process 'CardStatus'
    if ($status) { Write-Host "TF card message: $($status.Current.Name) $($status.Current.HelpText)" }
    Show-Log
    Show-Exit $process
    throw "The Launcher has no $id"
}

# Clicks, selects or toggles the element with this automation ID, as the pattern it supports allows.
function Use-Element($process, [string]$id, [double]$wait = 2) {
    $element = Wait-Element $process $id
    $found = $null
    if ($element.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$found)) { $found.Invoke() }
    elseif ($element.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$found)) { $found.Select() }
    elseif ($element.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$found)) { $found.Toggle() }
    else { throw "$id cannot be clicked, selected or toggled" }
    Start-Sleep -Milliseconds ([int]($wait * 1000))
}

# Scrolls the TF card page to its end, where the changes and their buttons are, or to its top.
function Scroll-CardPage($process, [double]$percent = 100) { Scroll-Page $process 'CardScroll' $percent }

# Scrolls the page whose scroll viewer has this automation ID to $percent of its height.
function Scroll-Page($process, [string]$id, [double]$percent = 100) {
    $scroll = Wait-Element $process $id
    $pattern = $null
    if ($scroll.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) {
        $before = $pattern.Current.VerticalScrollPercent
        $pattern.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, $percent)
        Start-Sleep -Milliseconds 500
        $after = $pattern.Current.VerticalScrollPercent
        if ([math]::Abs($after - $percent) -gt 5) {
            # If the first scroll moved focus onto a top control inside the ScrollViewer (such as Store's
            # search box), BringIntoViewOnFocusChange snaps it back near 0%. Re-applying once focus is
            # already inside the ScrollViewer scrolls cleanly to the requested position.
            $focused = try {
                $f = [Windows.Automation.AutomationElement]::FocusedElement
                "$($f.Current.ControlType.ProgrammaticName):$($f.Current.AutomationId):$($f.Current.Name)"
            } catch { 'unknown' }
            Write-Host "Scroll $id target=$percent% before=$([math]::Round($before, 1))% after=$([math]::Round($after, 1))% view=$([math]::Round($pattern.Current.VerticalViewSize, 1))% focus=[$focused] (retrying)"
            $pattern.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, $percent)
            Start-Sleep -Milliseconds 500
            $after2 = $pattern.Current.VerticalScrollPercent
            Write-Host "Scroll $id retry result=$([math]::Round($after2, 1))%"
        }
        Start-Sleep -Milliseconds 500
    }
}

# Fails unless the element with this automation ID is enabled (or disabled) within a few seconds.
function Assert-Enabled($process, [string]$id, [bool]$enabled = $true, [int]$seconds = 10) {
    for ($i = 0; $i -lt $seconds * 2; $i++) {
        if ((Wait-Element $process $id).Current.IsEnabled -eq $enabled) { return }
        Start-Sleep -Milliseconds 500
    }
    Snap-Screen "state-$($id -replace '[^A-Za-z0-9-]', '_')"
    Show-Log
    throw "$id is not $(if ($enabled) { 'enabled' } else { 'disabled' })"
}

# The window in front when it is a dialog box (class #32770): the open file dialog, or a message it
# shows over itself; else zero.
function Get-DialogInFront {
    $window = [Gizlet.Win]::GetForegroundWindow()
    if ($window -eq [IntPtr]::Zero) { return [IntPtr]::Zero }
    $class = New-Object Text.StringBuilder 64
    [void][Gizlet.Win]::GetClassName($window, $class, $class.Capacity)
    if ($class.ToString() -eq '#32770') { return $window }
    return [IntPtr]::Zero
}

# Chooses a file in the open file dialog: its full path in File name (control 1148), then Enter.
# WinAppSDK's FileOpenPicker need not show the dialog from the Launcher's process, so the box is looked
# for anywhere under the desktop. When automation cannot reach it, the path is typed, but only once the
# dialog is in front: the dialog can take seconds to open, and keys sent before it has the focus are
# lost. The dialog must then close: one that refuses the path fails here, with a screenshot, instead
# of a later step that waited for the file.
function Pick-File($process, [string]$path, [string]$name = 'file-dialog', [double]$after = 2) {
    $edit = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, '1148')),
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)))
    $box = $null
    $dialog = [IntPtr]::Zero
    for ($i = 0; $i -lt 60 -and -not $box -and $dialog -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 500
        $box = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, $edit)
        if (-not $box) { $dialog = Get-DialogInFront }
    }
    $value = $null
    if ($box -and $box.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
        $value.SetValue($path)
        $box.SetFocus()
    } elseif ($dialog -ne [IntPtr]::Zero) {
        Write-Host 'The File name box was not found by automation; typing the path into the file dialog in front.'
        # Its controls settle a moment after it comes to the front; File name has the focus then.
        Start-Sleep -Seconds 1
        [void][Gizlet.Win]::SetForegroundWindow($dialog)
        Start-Sleep -Milliseconds 800
        # The first keystroke can arrive before File name has the focus and be lost (C:\… became :\…). Select
        # what the box holds first: losing that costs nothing, and the path then replaces the box whole.
        [Windows.Forms.SendKeys]::SendWait('^a')
        Start-Sleep -Milliseconds 200
        [Windows.Forms.SendKeys]::SendWait(($path -replace '[+^%~(){}\[\]]', '{$0}'))
    } else {
        Snap-Screen "$name-missing$script:suffix"
        Show-Log
        throw "The file dialog did not open within 30 seconds (for $path)"
    }
    Start-Sleep -Milliseconds 600
    Snap-Screen "$name$script:suffix"
    [Windows.Forms.SendKeys]::SendWait('{ENTER}')
    for ($i = 0; $i -lt 20 -and (Get-DialogInFront) -ne [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 500 }
    if ((Get-DialogInFront) -ne [IntPtr]::Zero) {
        Snap-Screen "$name-refused$script:suffix"
        Show-Log
        throw "The file dialog did not take $path"
    }
    Start-Sleep -Milliseconds ([int]($after * 1000))
}

# Chooses an appearance in Settings by its name, which builds every page again, as a change of
# language, theme or profile does.
function Choose-Theme($process, [string]$name) {
    Press $process '^,' 4
    $choice = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::RadioButton)),
        (New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $name)))
    $found = $null
    for ($i = 0; $i -lt 20 -and -not $found; $i++) {
        $found = [Windows.Automation.AutomationElement]::FromHandle((Window $process)).FindFirst([Windows.Automation.TreeScope]::Descendants, $choice)
        if (-not $found) { Start-Sleep -Milliseconds 500 }
    }
    if (-not $found) {
        Snap-Screen "missing-theme$script:suffix"
        throw "Settings has no $name appearance"
    }
    $found.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Seconds 4
}

# The TF card page, state by state, on the demo cards: a Gizlet OS card (4), one with an older system
# (5), one whose last desktop write was cut short (6), another card (7) and one with app changes an
# older desktop left in its inbox (8). $themes are the names of another appearance and of the run's own,
# chosen in turn while changes wait to be written.
function Set-ExpanderState($process, [string]$id, [bool]$expand) {
    $exp = Wait-Element $process $id
    $ec = $null
    if ($exp.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$ec)) {
        if ($expand) { $ec.Expand() } else { $ec.Collapse() }
        Start-Sleep -Milliseconds 700
        return
    }
    $btnCond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
    $toggle = $exp.FindFirst([Windows.Automation.TreeScope]::Descendants, $btnCond)
    if ($toggle) {
        if ($toggle.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$ec)) {
            if ($expand) { $ec.Expand() } else { $ec.Collapse() }
        } else {
            $tp = $null
            if ($toggle.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$tp)) {
                $isOn = $tp.Current.ToggleState -eq [Windows.Automation.ToggleState]::On
                if ($isOn -ne $expand) { $tp.Toggle() }
            } else {
                $inv = $null
                if ($toggle.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$inv)) { $inv.Invoke() }
            }
        }
        Start-Sleep -Milliseconds 700
        return
    }
    throw "Could not toggle expander $id"
}

function Walk-Card($process, [string]$suffix, [string[]]$themes) {
    $script:suffix = $suffix
    Press $process '^3' 5
    Use-Element $process 'Card:4'
    Snap $process "3-card-pick$suffix"
    # Verify skipped-disk disclosure and read-only Diagnostic Logs dialog on demo fixed-bit reader (disk 9).
    $null = Wait-Element $process 'CardSkippedExpander'
    Set-ExpanderState $process 'CardSkippedExpander' $true
    $null = Wait-Element $process 'CardSkipped:9'
    Use-Element $process 'CardSkippedBootLogs:9' 2
    $null = Wait-Element $process 'BootLogsReadOnlyNotice'
    $null = Wait-Element $process 'BootLogsExport'
    $null = Wait-Element $process 'BootLogsCopy'
    if (Find-Element $process 'BootLogsDiagnostics') {
        Snap-Screen "skipped-writable-diag$suffix"
        throw 'Read-only skipped card Boot Logs dialog unexpectedly rendered BootLogsDiagnostics'
    }
    Snap $process "3-card-skipped-logs$suffix"
    Press $process '{ESC}' 1
    Set-ExpanderState $process 'CardSkippedExpander' $false
    Use-Element $process 'CardOpen' 4
    Snap $process "3-card-manage$suffix"
    Use-Element $process 'CardInstall:io.gizlet.live' 1
    Use-Element $process 'CardUninstall:io.gizlet.hello' 1
    Use-Element $process 'CardInstall:io.gizlet.share' 2
    Snap $process "3-card-service$suffix"
    Use-Element $process 'PrimaryButton' 2
    # Every page built again, for another theme and back: the changes not written yet stay with the open
    # card, and the service stays confirmed.
    foreach ($theme in $themes) { Choose-Theme $process $theme }
    Press $process '^3' 5
    foreach ($id in @('CardUndo:io.gizlet.live', 'CardUndo:io.gizlet.hello', 'CardUndo:io.gizlet.share')) { $null = Wait-Element $process $id }
    Scroll-CardPage $process
    Snap $process "3-card-changes$suffix"
    Use-Element $process 'CardWrite' 0.8
    Snap $process "3-card-writing$suffix"
    $null = Wait-Element $process 'CardFinish' 60
    # The apps were made on the card, one at a time, and the done view says what became of each.
    foreach ($id in @('CardDoneApp:io.gizlet.live', 'CardDoneApp:io.gizlet.hello')) { $null = Wait-Element $process $id }
    Start-Sleep -Seconds 1
    Snap $process "3-card-done$suffix"
    Use-Element $process 'CardFinish' 2
    # The same card again: the apps are installed and uninstalled already; the service waits on the card for
    # the handheld, and a second write in this window builds the writing view again.
    Use-Element $process 'Card:4'
    Use-Element $process 'CardOpen' 4
    $null = Wait-Element $process 'CardUninstall:io.gizlet.live'
    if (Find-Element $process 'CardUninstall:io.gizlet.hello') { Snap-Screen 'hello-left'; throw 'hello is still on the card after it was uninstalled' }
    # Only the service is tagged On the card; nothing to write, and the bar says one change waits for the handheld.
    $null = Wait-Element $process 'CardOnCard:io.gizlet.share'
    if (Find-Element $process 'CardOnCard:io.gizlet.live') { Snap-Screen 'live-on-card'; throw 'An app installed on the card is tagged as waiting for the handheld' }
    $waiting = (Wait-Element $process 'CardChangesSummary').Current.Name
    if ($suffix -eq '' -and -not $waiting.StartsWith('1 change is on the card', [StringComparison]::Ordinal)) { Snap-Screen 'waiting-plan'; throw "The bar says '$waiting' for a card with 1 change on it" }
    Assert-Enabled $process 'CardWrite' $false
    Scroll-CardPage $process 40
    Snap $process "3-card-on-card$suffix"
    Scroll-CardPage $process
    Snap $process "3-card-pending$suffix"
    Use-Element $process 'CardUndo:io.gizlet.share' 1
    Scroll-CardPage $process
    Use-Element $process 'CardWrite' 0.8
    Snap $process "3-card-writing-again$suffix"
    $null = Wait-Element $process 'CardFinish' 40
    Use-Element $process 'CardFinish' 2
    # A card an older desktop wrote: an app to install and one to uninstall wait in its inbox. Nothing is
    # changed here, so the bar offers to install them now; written, they are made on the card at once.
    Use-Element $process 'Card:8'
    Use-Element $process 'CardOpen' 4
    foreach ($id in @('CardUndo:io.gizlet.bud-office', 'CardUndo:io.gizlet.hello')) { $null = Wait-Element $process $id }
    $inbox = (Wait-Element $process 'CardChangesSummary').Current.Name
    if ($suffix -eq '' -and -not $inbox.StartsWith('2 app changes from an earlier write', [StringComparison]::Ordinal)) { Snap-Screen 'inbox-apps'; throw "The bar says '$inbox' for a card with 2 app changes in its inbox" }
    Assert-Enabled $process 'CardWrite'
    Scroll-CardPage $process
    Snap $process "3-card-inbox-apps$suffix"
    Use-Element $process 'CardWrite' 0.8
    $null = Wait-Element $process 'CardFinish' 60
    foreach ($id in @('CardDoneApp:io.gizlet.bud-office', 'CardDoneApp:io.gizlet.hello')) { $null = Wait-Element $process $id }
    Start-Sleep -Seconds 1
    Snap $process "3-card-inbox-apps-done$suffix"
    Use-Element $process 'CardFinish' 2
    Use-Element $process 'Card:8'
    Use-Element $process 'CardOpen' 4
    $null = Wait-Element $process 'CardUninstall:io.gizlet.bud-office'
    Assert-Enabled $process 'CardWrite' $false
    Use-Element $process 'CardEject' 3
    Use-Element $process 'Card:5'
    Use-Element $process 'CardOpen' 4
    Snap $process "3-card-old$suffix"
    # Its Files tab says at the top why files cannot be added, with Update system there; its profile is listed.
    Use-Element $process 'CardFilesTab' 3
    $null = Wait-Element $process 'CardFilesNotice'
    $null = Wait-Element $process 'CardFilesUpdateSystem'
    Snap $process "3-card-files-old$suffix"
    Use-Element $process 'CardAppsTab' 2
    Use-Element $process 'CardEject' 3
    Use-Element $process 'Card:6'
    Use-Element $process 'CardOpen' 4
    Snap $process "3-card-interrupted$suffix"
    Use-Element $process 'CardEject' 3
    Use-Element $process 'Card:4'
    Use-Element $process 'CardOpen' 4
    $appsFree = (Wait-Element $process 'CardFreeSpace').Current.Name
    Use-Element $process 'CardFilesTab' 3
    Snap $process "3-card-files$suffix"
    # A file copied in: the card is held meanwhile (Eject waits for it), then its free space is read
    # again, in the file browser and on the Apps tab.
    $filesFree = (Wait-Element $process 'CardFilesFree').Current.Name
    $video = Join-Path $prefix 'ui-check-video.mp4'
    if (-not (Test-Path $video)) { $stream = [IO.File]::Create($video); $stream.SetLength(300MB); $stream.Dispose() }
    # Opened from the keyboard, as the file dialog is modal: Add, then its first item, Add files.
    $add = Wait-Element $process 'CardAddFiles'
    [void][Gizlet.Win]::SetForegroundWindow((Window $process))
    $add.SetFocus()
    Start-Sleep -Milliseconds 400
    [Windows.Forms.SendKeys]::SendWait(' ')
    Start-Sleep -Seconds 1
    $item = Find-Element $process 'CardAddFilesItem'
    if ($item) { try { $item.SetFocus() } catch { Write-Host "Could not focus Add files: $_" } }
    Start-Sleep -Milliseconds 400
    [Windows.Forms.SendKeys]::SendWait('{ENTER}')
    Pick-File $process $video 'file-dialog-add' 0.3
    Assert-Enabled $process 'CardEject' $false 10
    Snap $process "3-card-files-copying$suffix"
    Assert-Enabled $process 'CardEject' $true 60
    $now = (Wait-Element $process 'CardFilesFree').Current.Name
    if ($now -eq $filesFree) { Snap-Screen 'files-free'; Show-Log; throw "The file browser still shows '$now' after a copy" }
    Snap $process "3-card-files-added$suffix"
    Use-Element $process 'CardAppsTab' 3
    $now = (Wait-Element $process 'CardFreeSpace').Current.Name
    if ($now -eq $appsFree) { Snap-Screen 'apps-free'; Show-Log; throw "The Apps tab still shows '$now' free after a copy" }
    Use-Element $process 'CardEject' 3
    Use-Element $process 'Card:7'
    Use-Element $process 'CardErase' 2
    Snap $process "3-card-new$suffix"
    # The erase view built again, twice, with the same image controls: favorites off, then on.
    Use-Element $process 'CardShipFavorites' 2
    Snap $process "3-card-new-nofavorites$suffix"
    Use-Element $process 'CardShipFavorites' 2
    # No image downloaded: nothing to write until a file on this PC is chosen in the file dialog.
    Assert-Enabled $process 'CardEraseWrite' $false
    Scroll-CardPage $process 0
    $image = Join-Path $prefix 'ui-check-card.img'
    if (-not (Test-Path $image)) { [IO.File]::WriteAllBytes($image, [byte[]]::new(1MB)) }
    # Pressed rather than invoked: the picker is modal, and an automation call would wait for it.
    $browse = Wait-Element $process 'CardBrowse'
    [void][Gizlet.Win]::SetForegroundWindow((Window $process))
    $browse.SetFocus()
    Start-Sleep -Milliseconds 400
    [Windows.Forms.SendKeys]::SendWait(' ')
    Pick-File $process $image
    $chosen = (Wait-Element $process 'CardLocalImage').Current.Name
    if ($chosen -ne 'ui-check-card.img') { Snap-Screen 'local-image'; throw "The chosen image shows as '$chosen'" }
    Assert-Enabled $process 'CardEraseWrite'
    Scroll-CardPage $process
    Snap $process "3-card-new-local$suffix"
    # Without favorites the helper's write mode runs, which finds no such reader on this PC: the write
    # fails, says so, and the page is usable again.
    Use-Element $process 'CardShipFavorites' 2
    Use-Element $process 'CardEraseWrite' 1
    # The message is at the top of the page.
    Scroll-CardPage $process 0
    $shown = $false
    for ($i = 0; $i -lt 60 -and -not $shown; $i++) {
        Start-Sleep -Milliseconds 500
        $status = Find-Element $process 'CardStatus'
        $shown = $status -and -not $status.Current.IsOffscreen -and $status.Current.BoundingRectangle.Height -gt 0
    }
    if (-not $shown) { Snap-Screen 'missing-card-status'; Show-Log; throw 'The failed write said nothing' }
    Write-Host "TF card message: $($status.Current.Name) $($status.Current.HelpText)"
    Assert-Enabled $process 'CardEraseWrite' $true 30
    Assert-Enabled $process 'CardShipFavorites'
    # The cards are listed again.
    $null = Wait-Element $process 'Card:7'
    Snap $process "3-card-new-failed$suffix"
    Use-Element $process 'CardShipFavorites' 2
}

# A handheld package the Launcher checks as the handheld does: a manifest, an entry of $package.Bytes
# bytes stored uncompressed (so the file is about that size), and CHECKSUMS covering both. Returns its
# unpacked size.
function New-HandheldPackage([string]$path, [hashtable]$package) {
    Add-Type -AssemblyName System.IO.Compression
    $manifest = [Text.Encoding]::UTF8.GetBytes('{"schema":2,"kind":"' + $package.Kind + '","id":"' + $package.Id + '","name":"' + $package.Name +
        '","version":"' + $package.Version + '","runtime":1,"target":"aarch64-unknown-linux-gnu","tier":"lite","entry":"bin/main","color":"' + $package.Color + '"}')
    $entry = [byte[]]::new($package.Bytes)
    $sums = [Text.Encoding]::UTF8.GetBytes(
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($manifest)).ToLowerInvariant() + "  manifest.json`n" +
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry)).ToLowerInvariant() + "  bin/main`n")
    $file = [IO.File]::Create($path)
    try {
        $zip = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Create)
        foreach ($item in @(@('manifest.json', $manifest), @('bin/main', $entry), @('CHECKSUMS', $sums))) {
            $stream = $zip.CreateEntry($item[0], [IO.Compression.CompressionLevel]::NoCompression).Open()
            $stream.Write($item[1], 0, $item[1].Length)
            $stream.Dispose()
        }
        $zip.Dispose()
    } finally {
        $file.Dispose()
    }
    return $manifest.Length + $entry.Length + $sums.Length
}

function Test-StoreUninstall($process, [string]$packageDir, [string]$profileDir) {
    $appId = 'io.gizlet.channels-test'
    $saves = New-Item -ItemType Directory -Force -Path (Join-Path $profileDir "apps/$appId")
    $progress = Join-Path $saves.FullName 'progress.txt'
    Set-Content -LiteralPath $progress -Value 'page 17' -NoNewline
    Use-Element $process 'Nav:discover' 1
    (Wait-Element $process "StoreStar:$appId").SetFocus()
    Press $process '+{TAB}+{TAB}{ENTER}' 1
    Use-Element $process "StoreUninstall:$appId" 1
    $null = Wait-Element $process 'PrimaryButton'
    Press $process '{ESC}' 1
    if (-not (Test-Path -LiteralPath $packageDir)) { throw 'Cancelling uninstall removed the app' }
    Use-Element $process "StoreUninstall:$appId" 1
    Use-Element $process 'PrimaryButton' 1
    $null = Wait-Element $process "StoreGet:$appId"
    if (Find-Element $process "StoreUninstall:$appId") { throw 'Store still offers uninstall' }
    if (Test-Path -LiteralPath $packageDir) { throw 'Store uninstall left the app installed' }
    if ((Get-Content -LiteralPath $progress -Raw) -ne 'page 17') { throw 'Store uninstall changed the save' }
    Use-Element $process 'Nav:apps' 1
    if (Find-Element $process "AppActions:$appId") { throw 'Library still shows the uninstalled app' }
}

# All four Store favorites are uninstalled. The editor must still open and keep a separate draft.
function Test-FavoriteOrder($process, [string]$settingsPath) {
    Use-Element $process 'ReorderFavorites' 1
    Assert-Enabled $process 'FavoriteUp:io.gizlet.live' $false
    Assert-Enabled $process 'FavoriteDown:io.gizlet.bud-office' $false
    Use-Element $process 'FavoriteTop:io.gizlet.pixel-garden' 1
    Assert-Enabled $process 'FavoriteTop:io.gizlet.pixel-garden' $false
    Snap $process '1-apps-reorder'
    Press $process '{ESC}' 1

    Use-Element $process 'ReorderFavorites' 1
    Assert-Enabled $process 'FavoriteUp:io.gizlet.live' $false
    Use-Element $process 'FavoriteDown:io.gizlet.live' 1
    Assert-Enabled $process 'FavoriteUp:io.gizlet.share' $false
    Use-Element $process 'FavoriteUp:io.gizlet.live' 1
    Use-Element $process 'FavoriteTop:io.gizlet.pixel-garden' 1
    # Allow the settings read but deny replacement, then retry the same draft.
    $held = [System.IO.File]::Open($settingsPath, 'Open', 'Read', 'Read')
    try {
        Use-Element $process 'PrimaryButton' 1
        Assert-Enabled $process 'FavoriteTop:io.gizlet.pixel-garden' $false
        if ((Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json).favorites[0] -ne 'io.gizlet.live') {
            throw 'A failed save changed the favorite order'
        }
    } finally { $held.Dispose() }
    Use-Element $process 'PrimaryButton' 1
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if (($saved.favorites -join ',') -ne 'io.gizlet.pixel-garden,io.gizlet.live,io.gizlet.share,io.gizlet.bud-office') {
        throw 'Reordering did not save the chosen favorite order'
    }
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

# The account's demo handhelds: the list (the first on this network, the second not, one with Wi-Fi access
# off, one on an older Gizlet OS), then the first opened, with its Apps, Files and System tabs.
function Walk-Handhelds($process, [string]$suffix) {
    Press $process '^7' 4
    $null = Wait-Element $process 'HandheldOpen:demo-a1b2' 20
    Assert-Enabled $process 'HandheldOpen:demo-a1b2'
    Assert-Enabled $process 'HandheldOpen:demo-max2' $false
    Snap $process "handhelds$suffix"
    Use-Element $process 'HandheldOpen:demo-a1b2' 3
    $null = Wait-Element $process 'HandheldUninstall:io.gizlet.overeaten' 20
    # The demo handheld reports its battery, and follows the dev channel for Recettear.
    $null = Wait-Element $process 'HandheldBattery' 10
    $null = Wait-Element $process 'HandheldDev:io.gizlet.recettear' 20
    if (Find-Element $process 'HandheldDev:io.gizlet.overeaten') { throw 'An app on the stable channel is marked Dev' }
    Snap $process "handheld-apps$suffix"
    Use-Element $process 'HandheldTab:files' 3
    $null = Wait-Element $process 'HandheldFiles' 20
    Snap $process "handheld-files$suffix"
    Use-Element $process 'HandheldTab:system' 2
    Use-Element $process 'HandheldShowLog' 3
    Snap $process "handheld-system$suffix"
    Scroll-Page $process 'HandheldScroll' 100
    Snap $process "handheld-system-log$suffix"
}

# The account's demo LANs: the one hosted on this PC (its switch on, its status page link and devices), the one
# on another computer, a request sent, an invite and a request to join waiting; then the hosted LAN's Members
# sheet with its join code and a request to approve, closed again.
function Walk-Lan($process, [string]$suffix) {
    Use-Element $process 'Nav:lan' 4
    $null = Wait-Element $process 'LanHost:gw_demo_weekend' 20
    $null = Wait-Element $process 'LanStatus:gw_demo_weekend' 15
    $null = Wait-Element $process 'LanHost:gw_demo_office'
    $null = Wait-Element $process 'LanLeave:gw_demo_blocks'
    $null = Wait-Element $process 'LanWaitingYes:gw_demo_party:'
    Snap $process "lan$suffix"
    Use-Element $process 'LanMembers:gw_demo_weekend' 3
    $null = Wait-Element $process 'LanJoinCodeValue' 15
    $null = Wait-Element $process 'LanMemberApprove:u_demo_kevin' 15
    Snap $process "lan-members$suffix"
    Press $process '{ESC}' 2
    if (Find-Element $process 'LanJoinCodeValue') { throw 'The Members sheet did not close' }
}

# Verifies that every visible Store card star button sits inside the window's horizontal bounds
# (zero right-edge clipping across narrow, restored, and wide/maximized layouts).
function Assert-StoreCardsInWindow($process, [string]$label) {
    $window = Window $process
    $rect = New-Object Gizlet.Win+RECT
    if (-not [Gizlet.Win]::GetWindowRect($window, [ref]$rect)) { throw "Cannot read window bounds for $label" }
    $root = [Windows.Automation.AutomationElement]::FromHandle($window)
    $all = $root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
    $checked = 0
    foreach ($el in $all) {
        try {
            $id = $el.Current.AutomationId
            if (-not $id -or -not $id.StartsWith('StoreStar:', [StringComparison]::Ordinal)) { continue }
            if ($el.Current.IsOffscreen) { continue }
            $box = $el.Current.BoundingRectangle
            if ([double]::IsInfinity($box.Left) -or [double]::IsNaN($box.Left) -or $box.Width -le 0) { continue }
            if ($box.Left -lt ($rect.Left - 2) -or $box.Right -gt ($rect.Right + 2)) {
                Snap $process "$label-overflow"
                throw "$label clipped $id outside window [$($rect.Left), $($rect.Right)]: [$($box.Left), $($box.Right)]"
            }
            $checked++
        } catch {
            if ($_.Exception.Message -like "$label clipped*") { throw }
        }
    }
    Write-Host "Checked $checked visible Store card bounds on $label (window width $($rect.Right - $rect.Left))"
}

try {
    # A Store install as gizlet/channels-test's dev release would leave it, following the dev channel.
    $seed = Join-Path $prefix 'device/apps/io.gizlet.channels-test'
    New-Item -ItemType Directory -Force $seed, (Join-Path $prefix 'device/store') | Out-Null
    '{"schema":2,"kind":"app","id":"io.gizlet.channels-test","name":"Channels Test","version":"0.1.0-dev.18","runtime":1,"target":"x86_64-pc-windows-msvc","tier":"full","entry":"bin/channels-test.exe","color":"#6D3FE0"}' |
        Set-Content -LiteralPath (Join-Path $seed 'manifest.json') -Encoding utf8
    '{"io.gizlet.channels-test":{"repo":"github.com/gizlet/channels-test","repository_id":1484299885,"tag":"v0.1.0-dev.18","channel":"dev"}}' |
        Set-Content -LiteralPath (Join-Path $prefix 'device/store/origins.json') -Encoding utf8

    # A profile with Store favorites: Gizlet Live and the File Share service with their handheld packages
    # downloaded, Pixel Garden that needs a full-tier handheld, and Bud Office not downloaded. Their
    # repositories are not in the Store, so nothing replaces the seeded packages.
    $profileId = 'a0b1c2d3e4f5'
    $profileDir = Join-Path $prefix "profiles/$profileId"
    New-Item -ItemType Directory -Force (Join-Path $profileDir 'apps') | Out-Null
    ('{"id":"' + $profileId + '","name":"Default","created_at":"2026-01-01T00:00:00+00:00"}') | Set-Content -LiteralPath (Join-Path $profileDir 'profile.json') -Encoding utf8
    ('{"current_profile":"' + $profileId + '"}') | Set-Content -LiteralPath (Join-Path $prefix 'device/settings.json') -Encoding utf8
    $favorites = '"favorites":["io.gizlet.live","io.gizlet.share","io.gizlet.pixel-garden","io.gizlet.bud-office"],"store_favorites":{' +
        '"io.gizlet.live":{"repo":"github.com/gizlet/ui-check-live","name":"Gizlet Live","kind":"app","category":"app","color":"#7A3FD1","handheld":true},' +
        '"io.gizlet.share":{"repo":"github.com/gizlet/ui-check-share","name":"File Share","names":{"zh-CN":"文件快传"},"kind":"service","color":"#16865F","handheld":true},' +
        '"io.gizlet.pixel-garden":{"repo":"github.com/gizlet/ui-check-pixel","name":"Pixel Garden","kind":"app","category":"game","color":"#5BBF6A","handheld":true,"full_only":true},' +
        '"io.gizlet.bud-office":{"repo":"github.com/gizlet/ui-check-bud","name":"Bud Office","names":{"zh-CN":"牛马办公室"},"kind":"app","category":"game","color":"#C78B2C","handheld":true}}'
    ('{"language":"en","theme":"light",' + $favorites + '}') | Set-Content -LiteralPath (Join-Path $profileDir 'settings.json') -Encoding utf8
    foreach ($package in @(
        @{ Id = 'io.gizlet.live'; Version = '0.9.1'; Kind = 'app'; Bytes = 41200000; Repo = 'github.com/gizlet/ui-check-live'; Name = 'Gizlet Live'; Color = '#7A3FD1' },
        @{ Id = 'io.gizlet.share'; Version = '1.0.3'; Kind = 'service'; Bytes = 12700000; Repo = 'github.com/gizlet/ui-check-share'; Name = 'File Share'; Color = '#16865F' })) {
        $folder = Join-Path $prefix "device/store/handheld/$($package.Id)"
        New-Item -ItemType Directory -Force $folder | Out-Null
        $file = "$($package.Id)-$($package.Version)-aarch64-unknown-linux-gnu-lite.gzl"
        $path = Join-Path $folder $file
        $unpacked = New-HandheldPackage $path $package
        # The record says what the file is, as the Launcher's own download records it: each package is
        # read again before it is written to a card, and a service is confirmed by its SHA-256.
        $size = (Get-Item -LiteralPath $path).Length
        $sha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        ('{"id":"' + $package.Id + '","version":"' + $package.Version + '","kind":"' + $package.Kind + '","size":' + $size +
            ',"sha256":"' + $sha + '","repo":"' + $package.Repo + '","repository_id":1,"channel":"stable","file":"' + $file +
            '","target":"aarch64-unknown-linux-gnu","tier":"lite","unpacked_bytes":' + $unpacked + ',"name":"' + $package.Name +
            '","color":"' + $package.Color + '","downloaded":"2026-12-06T00:00:00Z"}') | Set-Content -LiteralPath (Join-Path $folder "$file.json") -Encoding utf8
    }

    $running = Open-Launcher
    Snap $running '1-apps'
    Test-FavoriteOrder $running (Join-Path $profileDir 'settings.json')
    Show-ChannelMenu $running '1-apps-channel'
    Press $running '^2' 10; Snap $running '2-store'
    Assert-StoreCardsInWindow $running '2-store'
    Scroll-Page $running 'StoreScroll' 25
    Snap $running '2-store-shelves'
    Assert-StoreCardsInWindow $running '2-store-shelves'
    Scroll-Page $running 'StoreScroll' 0
    $storeWindow = Window $running
    $storeRect = New-Object Gizlet.Win+RECT
    if (-not [Gizlet.Win]::GetWindowRect($storeWindow, [ref]$storeRect)) { throw 'Cannot read the Store window bounds' }
    $storeWidth = $storeRect.Right - $storeRect.Left
    $storeHeight = $storeRect.Bottom - $storeRect.Top
    if (-not [Gizlet.Win]::MoveWindow($storeWindow, $storeRect.Left, $storeRect.Top, 720, $storeHeight, $true)) { throw 'Cannot narrow the Store window' }
    Snap $running '2-store-narrow'
    Assert-StoreCardsInWindow $running '2-store-narrow'
    $workArea = [Windows.Forms.SystemInformation]::WorkingArea
    if ($workArea.Width -ge 1400) {
        if (-not [Gizlet.Win]::MoveWindow($storeWindow, $workArea.Left, $workArea.Top, $workArea.Width, $workArea.Height, $true)) { throw 'Cannot widen the Store window' }
        Snap $running '2-store-wide'
        Assert-StoreCardsInWindow $running '2-store-wide'
    }
    if (-not [Gizlet.Win]::MoveWindow($storeWindow, $storeRect.Left, $storeRect.Top, $storeWidth, $storeHeight, $true)) { throw 'Cannot restore the Store window' }
    Use-Element $running 'Nav:games' 8
    $null = Wait-Element $running 'StorePlatform:all' 15
    $null = Wait-Element $running 'StorePlatform:port' 5
    if (Find-Element $running 'StorePlatform:portmaster') { throw 'Store Games filter bar still shows StorePlatform:portmaster' }
    Snap $running '2-games'
    Assert-StoreCardsInWindow $running '2-games'
    if ($workArea.Width -ge 1400) {
        if ([Gizlet.Win]::MoveWindow($storeWindow, $workArea.Left, $workArea.Top, $workArea.Width, $workArea.Height, $true)) {
            Snap $running '2-games-wide'
            Assert-StoreCardsInWindow $running '2-games-wide'
            [void][Gizlet.Win]::MoveWindow($storeWindow, $storeRect.Left, $storeRect.Top, $storeWidth, $storeHeight, $true)
        }
    }
    Use-Element $running 'Nav:store-apps' 8
    $null = Wait-Element $running 'StorePlatform:all' 15
    $null = Wait-Element $running 'StorePlatform:port' 5
    if (Find-Element $running 'StorePlatform:portmaster') { throw 'Store Apps filter bar still shows StorePlatform:portmaster' }
    Snap $running '2-store-apps'
    Assert-StoreCardsInWindow $running '2-store-apps'
    Walk-Card $running '' @('Dark', 'Light')
    Press $running '^4' 4; Snap $running '4-logs'
    Press $running '^5' 4; Snap $running 'updates'
    # The publish console, signed out: it asks to sign in to gizlet.io and sends no request until asked to.
    Press $running '^6' 4
    $null = Wait-Element $running 'PublishSignIn'
    Snap $running '9-publish-signed-out'
    Press $running '^7' 4
    $null = Wait-Element $running 'HandheldsSignIn'
    Snap $running 'handhelds-signed-out'
    Use-Element $running 'Nav:lan' 4
    $null = Wait-Element $running 'LanSignIn'
    Snap $running 'lan-signed-out'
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
    ('{"language":"zh-CN","theme":"dark","recent":[],' + $favorites + '}') | Set-Content -LiteralPath (Join-Path $profile.FullName 'settings.json') -Encoding utf8
    '{"version":1,"keyboard":{"a":["Space","Enter"],"b":["Backspace","KeyJ","KeyK"]},"sticks":{"left":{"deadzone":0.5}}}' |
        Set-Content -LiteralPath (Join-Path $profile.FullName 'input.json') -Encoding utf8
    $running = Open-Launcher
    Snap $running '6-apps-zh-dark'
    Show-ChannelMenu $running '6-apps-channel-zh-dark'
    Press $running '^2' 10; Snap $running '7-store-zh-dark'
    Scroll-Page $running 'StoreScroll' 25
    Snap $running '7-store-shelves-zh-dark'
    Assert-StoreCardsInWindow $running '7-store-shelves-zh-dark'
    Walk-Card $running '-zh-dark' @('浅色', '深色')
    Press $running '^4' 4; Snap $running '8-logs-zh-dark'
    Press $running '^5' 4; Snap $running 'updates-zh-dark'
    Press $running '^6' 4
    $null = Wait-Element $running 'PublishSignIn'
    Snap $running 'publish-signed-out-zh-dark'
    Press $running '^7' 4
    $null = Wait-Element $running 'HandheldsSignIn'
    Snap $running 'handhelds-signed-out-zh-dark'
    Use-Element $running 'Nav:lan' 4
    $null = Wait-Element $running 'LanSignIn'
    Snap $running 'lan-signed-out-zh-dark'
    Press $running '^,' 4; Invoke-Button $running 'OpenControllers'; Snap $running 'controllers-zh-dark'
    Stop-Process -Id $running.Id -Force
    foreach ($locale in @('ja', 'zh-TW')) {
        Start-Sleep -Seconds 2
        ('{"language":"' + $locale + '","theme":"light"}') | Set-Content -LiteralPath (Join-Path $profile.FullName 'settings.json') -Encoding utf8
        $running = Open-Launcher
        Press $running '^,' 3; Snap $running "settings-$locale"
        Press $running '^4' 3; Snap $running "logs-$locale"
        Press $running '^6' 3; Snap $running "publish-$locale"
        Stop-Process -Id $running.Id -Force
    }

    # The publish console signed in, against a gizlet.io on a loopback port: a hosted gizlet with a failed,
    # a newest and a spare dev build and two stable releases, in light and then dark.
    $site = Start-FakeSite (Publish-Routes)
    try {
        Save-Token 'ui-check-token'
        $repo = 'gizlet.io/idy/recettear-rust'
        $project = Join-Path $prefix 'recettear'
        $dist = Join-Path $project 'dist'
        $null = New-Item -ItemType Directory -Path $dist -Force
        $null = New-Item -ItemType Directory -Path (Join-Path $prefix 'device/settings') -Force
        'id = "io.gizlet.recettear"' | Set-Content -LiteralPath (Join-Path $project 'gizlet.toml') -Encoding utf8
        @{ selected = $repo; projects = @{ $repo = @{ folder = $project } } } | ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath (Join-Path $prefix 'device/settings/publish.json') -Encoding utf8
        foreach ($theme in @('light', 'dark')) {
            Start-Sleep -Seconds 2
            ('{"language":"en","theme":"' + $theme + '"}') | Set-Content -LiteralPath (Join-Path $profile.FullName 'settings.json') -Encoding utf8
            $env:GIZLET_MIRROR = $site.Origin
            try { $running = Open-Launcher } finally { Remove-Item Env:GIZLET_MIRROR -ErrorAction SilentlyContinue }
            if ($theme -eq 'light') { Test-StoreUninstall $running $seed $profile.FullName }
            Press $running '^6' 4
            $null = Wait-Element $running "PublishProject:$repo" 20
            $null = Wait-Element $running 'PublishProject:github.com/demo/paper-plane'
            if (Find-Element $running 'PublishTab:builds') { throw 'A remembered project was expanded without a click' }
            Use-Element $running 'PublishRefresh' 1
            $null = Wait-Element $running "PublishUpload:$repo"
            if ($theme -eq 'light' -and ($site.Requests.ToArray() -contains 'POST /api/v1/hosted/inspect')) { throw 'Listing projects scanned a folder' }
            Snap $running "my-gizlets-$theme"
            Use-Element $running 'PublishUpload:github.com/demo/paper-plane' 1
            $null = Wait-Element $running 'PublishChooseFolder'
            Press $running '{ESC}' 1
            Press $running '^f' 1
            Press $running 'recettear' 1
            if (Find-Element $running 'PublishProject:github.com/demo/paper-plane') { throw 'Search did not filter the projects' }
            Use-Element $running "PublishUpload:$repo" 1
            $null = Wait-Element $running 'PublishRescan'
            if ($theme -eq 'light') {
                if (Find-Element $running 'PublishPreviewTag') { throw 'An empty dist offered a dev upload' }
                Snap $running 'my-gizlets-missing-package'
                $null = New-HandheldPackage (Join-Path $dist 'recettear.gzl') @{
                    Kind = 'app'; Id = 'io.gizlet.recettear'; Name = 'Recettear'; Version = '0.1.2'; Color = '#5284fc'; Bytes = 1024
                }
                Use-Element $running 'PublishRescan' 1
            }
            $null = Wait-Element $running 'PublishPreviewTag'
            Snap $running "my-gizlets-preview-$theme"
            Press $running '{ESC}' 1
            if (Find-Element $running 'PublishProject:github.com/demo/paper-plane') { throw 'Closing Upload lost the filter' }
            Use-Element $running "PublishProject:$repo" 1
            $null = Wait-Element $running 'PublishStable:v0.1.2-dev.6'
            $null = Wait-Element $running 'PublishStable:v0.1.0'
            $null = Wait-Element $running 'PublishInstall:v0.1.1-dev.5'
            $null = Wait-Element $running 'PublishInstall:v0.1.1'
            if (Find-Element $running 'PublishStable:v0.1.1') { throw 'Current stable can be promoted again' }
            if (Find-Element $running 'PublishStable:v0.1.2-dev.7') { throw 'Failed build can be promoted' }
            Snap $running "publish-console-$theme"
            # Install on handheld on every ready build: the spare dev build and the previous stable release too.
            foreach ($tag in 'v0.1.1-dev.5', 'v0.1.1', 'v0.1.0') { $null = Wait-Element $running "InstallOnHandheld:$tag" }
            if (Find-Element $running 'InstallOnHandheld:v0.1.2-dev.7') { throw 'A failed build offers Install on handheld' }
            # On the newest dev build: the demo handhelds, the one on this network to choose.
            $menu = Wait-Element $running 'InstallOnHandheld:v0.1.2-dev.6'
            $found = $null
            if ($menu.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$found)) { $found.Expand() } else { Use-Element $running 'InstallOnHandheld:v0.1.2-dev.6' }
            $null = Wait-Element $running 'InstallOnHandheld:v0.1.2-dev.6:demo-a1b2' 15
            Start-Sleep -Seconds 1
            Snap-Screen "publish-install-on-handheld-$theme"
            Press $running '{ESC}' 1
            Scroll-Page $running 'PublishScroll' 100
            Snap $running "publish-console-builds-$theme"
            Scroll-Page $running 'PublishScroll' 0
            Use-Element $running 'PublishTab:settings'
            $null = Wait-Element $running 'PublishGizletId'
            $null = Wait-Element $running 'PublishDelete'
            Snap $running "publish-console-settings-$theme"
            Walk-Handhelds $running "-$theme"
            Walk-Lan $running "-$theme"
            Stop-Process -Id $running.Id -Force
        }
        # The handhelds once more in Simplified Chinese.
        Start-Sleep -Seconds 2
        '{"language":"zh-CN","theme":"light"}' | Set-Content -LiteralPath (Join-Path $profile.FullName 'settings.json') -Encoding utf8
        $env:GIZLET_MIRROR = $site.Origin
        try { $running = Open-Launcher } finally { Remove-Item Env:GIZLET_MIRROR -ErrorAction SilentlyContinue }
        Walk-Handhelds $running '-zh'
        Walk-Lan $running '-zh'
        Stop-Process -Id $running.Id -Force
    } finally {
        Stop-FakeSite $site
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
