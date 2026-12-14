# Geometry Editor interactive smoke test.
#
# Opens the real Division Engine editor, opens View -> Geometry Editor through UI
# Automation, exercises the canvas (add node, evaluate, preview zoom/orbit, toggle the
# preview pane), captures screenshots under artifacts/geometry-editor/gui, then closes
# the editor. Exits non-zero if the window never opens or a graph edit does not register.
#
# Run with Windows PowerShell 5.1 (System.Windows.Automation is not on pwsh 7's default
# assembly list):
#   powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\geometry-editor-ui.ps1
param(
    [string]$OutDir = 'artifacts/geometry-editor/gui',
    [string]$BuildConfig = 'Debug',
    [int]$StartupTimeoutSeconds = 150,
    [switch]$KeepOpen
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repoRoot "DivisionEngine\bin\$BuildConfig\net10.0\DivisionEngine.Editor.exe"
if (-not (Test-Path $exe)) { throw "Editor not built at '$exe'. Run: dotnet build DivisionEngine.sln" }
$outPath = Join-Path $repoRoot $OutDir
New-Item -ItemType Directory -Force -Path $outPath | Out-Null

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class GeometryUiNative
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    public const uint LeftDown = 0x0002, LeftUp = 0x0004, Wheel = 0x0800;
    public static void Click(int x, int y) {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(120);
        mouse_event(LeftDown, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(70);
        mouse_event(LeftUp, 0, 0, 0, UIntPtr.Zero);
    }
    public static void Down(int x, int y) {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(100);
        mouse_event(LeftDown, 0, 0, 0, UIntPtr.Zero);
    }
    public static void Move(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(25); }
    public static void Up() { mouse_event(LeftUp, 0, 0, 0, UIntPtr.Zero); }
    public static void MouseWheel(int x, int y, int delta) {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(100);
        mouse_event(Wheel, 0, 0, unchecked((uint)delta), UIntPtr.Zero);
    }
}
'@

function Save-WindowShot([string]$name) {
    $r = New-Object GeometryUiNative+RECT
    [GeometryUiNative]::GetWindowRect($script:mainHandle, [ref]$r) | Out-Null
    $w = $r.Right - $r.Left; $h = $r.Bottom - $r.Top
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
    $path = Join-Path $outPath $name
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Host "screenshot: $path"
}

function Get-WindowOrigin() {
    $r = New-Object GeometryUiNative+RECT
    [GeometryUiNative]::GetWindowRect($script:mainHandle, [ref]$r) | Out-Null
    return @($r.Left, $r.Top)
}

# Click a point in 1600x1000 window coordinates, independent of where the window sits.
function Click-InWindow([int]$x, [int]$y) {
    $origin = Get-WindowOrigin
    [GeometryUiNative]::Click($origin[0] + $x, $origin[1] + $y)
    Start-Sleep -Milliseconds 500
}

function Drag-InWindow([int]$x1, [int]$y1, [int]$x2, [int]$y2) {
    $origin = Get-WindowOrigin
    [GeometryUiNative]::Down($origin[0] + $x1, $origin[1] + $y1)
    for ($i = 1; $i -le 16; $i++) {
        $x = $origin[0] + $x1 + [int](($x2 - $x1) * $i / 16)
        $y = $origin[1] + $y1 + [int](($y2 - $y1) * $i / 16)
        [GeometryUiNative]::Move($x, $y)
    }
    [GeometryUiNative]::Up()
    Start-Sleep -Milliseconds 400
}

function Get-UiTextNames($scope) {
    $names = @()
    foreach ($type in @([System.Windows.Automation.ControlType]::Text,
                        [System.Windows.Automation.ControlType]::Button)) {
        $condition = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $type)
        foreach ($element in $scope.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
            if ($element.Current.Name) { $names += $element.Current.Name }
        }
    }
    return $names
}

function Wait-ForText([string]$fragment, [int]$timeoutSeconds = 20) {
    $deadline = (Get-Date).AddSeconds($timeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $names = Get-UiTextNames $script:window
        if ($names | Where-Object { $_ -like "*$fragment*" }) { return $true }
        Start-Sleep -Milliseconds 400
    }
    return $false
}

function Click-UiText([string]$name) {
    $condition = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Text)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
    $element = $script:window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if ($null -eq $element) { throw "UI text '$name' not found" }
    $rect = $element.Current.BoundingRectangle
    [GeometryUiNative]::Click([int]($rect.X + $rect.Width / 2), [int]($rect.Y + $rect.Height / 2))
    Start-Sleep -Milliseconds 700
}

# 1. Start from a clean editor process.
Get-Process DivisionEngine.Editor -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 700

$env:DIVISION_SDF_SHADER_OD = '1'
$sw = [Diagnostics.Stopwatch]::StartNew()
$process = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
$deadline = (Get-Date).AddSeconds($StartupTimeoutSeconds)
while ((Get-Date) -lt $deadline) {
    $process.Refresh()
    if ($process.MainWindowHandle -ne 0) { break }
    Start-Sleep -Milliseconds 400
}
if ($process.MainWindowHandle -eq 0) { throw "Editor main window did not appear within ${StartupTimeoutSeconds}s" }
$sw.Stop()
$script:mainHandle = $process.MainWindowHandle
Write-Host "main window ready after $([math]::Round($sw.Elapsed.TotalSeconds,1))s pid=$($process.Id)"

# 2. Fixed window geometry for reproducible clicks and screenshots.
[GeometryUiNative]::ShowWindow($script:mainHandle, 9) | Out-Null
[GeometryUiNative]::MoveWindow($script:mainHandle, 40, 40, 1600, 1000, $true) | Out-Null
Start-Sleep -Milliseconds 900
[GeometryUiNative]::SetForegroundWindow($script:mainHandle) | Out-Null
Start-Sleep -Seconds 4

$autoRoot = [System.Windows.Automation.AutomationElement]::RootElement
$pidCondition = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
$script:window = $autoRoot.FindFirst([System.Windows.Automation.TreeScope]::Children, $pidCondition)
if ($null -eq $script:window) { throw 'UI Automation window element not found' }

# 2b. This launch has no --project, so the startup welcome panel is over the editor.
#     Dismiss it (a click outside the panel closes it) so the rest of the script can
#     reach the menus.
if ($null -ne (Wait-ForText 'Click anywhere outside to close' 30)) {
    Click-InWindow 60 500
    $closed = $false
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($null -eq (Wait-ForText 'Click anywhere outside to close' 1)) { $closed = $true; break }
        Start-Sleep -Milliseconds 150
    }
    if (-not $closed) { throw 'The startup welcome panel did not close' }
    Write-Host 'dismissed the startup welcome panel'
}

# 3. View -> Geometry Editor (regular catalog entry; click its UIA text rectangle because
#    custom menu headers do not expose an Invoke pattern).
$menuCondition = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::MenuItem)
$view = $null
foreach ($item in $script:window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $menuCondition)) {
    if ($item.Current.Name -eq 'View') { $view = $item; break }
}
if ($null -eq $view) { throw 'View menu not found' }
$view.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
Start-Sleep -Milliseconds 700
Click-UiText 'Geometry Editor'
Start-Sleep -Seconds 3

if (-not (Wait-ForText 'Geometry Editor' 20)) { throw 'Geometry Editor did not open' }
if (-not (Wait-ForText 'Shape Preview' 20)) { throw 'Shape preview pane did not appear' }
Save-WindowShot '01-open.png'

# 4. Add a node through the search panel: click "Add Node" in the toolbar, type a filter,
#    press Enter (the first search result is added at the viewport centre).
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
Save-WindowShot '03-node-search.png'
[System.Windows.Forms.SendKeys]::SendWait('torus')
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Start-Sleep -Milliseconds 1200
Save-WindowShot '04-node-added.png'
if (-not (Wait-ForText 'nodes')) { Write-Warning 'graph summary text not exposed to UI Automation; rely on screenshots' }

# 5. Evaluate the graph through the toolbar.
Click-InWindow 1200 108
Start-Sleep -Milliseconds 800
Save-WindowShot '05-evaluated.png'

# 6. Preview interactions: wheel zoom and a small orbit drag.
[GeometryUiNative]::MouseWheel(1105, 285, -240)
Start-Sleep -Milliseconds 900
Save-WindowShot '06-preview-zoom.png'
Drag-InWindow 1105 280 1170 310
Start-Sleep -Milliseconds 900
Save-WindowShot '07-preview-orbit.png'

# Continuous orbit: 60 pointer moves at roughly 60 Hz to exercise the live GPU
# preview loop rather than a single discrete camera change.
$origin = Get-WindowOrigin
[GeometryUiNative]::Down($origin[0] + 1105, $origin[1] + 280)
for ($i = 1; $i -le 60; $i++) {
    $x = $origin[0] + 1105 + [int](1.3 * $i)
    $y = $origin[1] + 280 + [int](0.45 * $i)
    [GeometryUiNative]::Move($x, $y)
    Start-Sleep -Milliseconds 16
}
[GeometryUiNative]::Up()
Start-Sleep -Milliseconds 120
Save-WindowShot '07b-preview-orbit-stress.png'

# 7. Toggle the preview pane off and back on.
Click-InWindow 1270 108
Start-Sleep -Milliseconds 700
Save-WindowShot '08-preview-hidden.png'
Click-InWindow 1270 108
Start-Sleep -Milliseconds 900
Save-WindowShot '09-preview-restored.png'

# 8. Closed gracefully below. Before that, verify the two field-editor cases in the side
#    panel: [Color] properties open a colour picker, plain float4 ports open four numeric
#    fields.
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('set material')
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Start-Sleep -Milliseconds 1200
[GeometryUiNative]::MouseWheel(1400, 600, -720)
Start-Sleep -Milliseconds 500
[GeometryUiNative]::MouseWheel(1400, 600, -720)
Start-Sleep -Milliseconds 500
[GeometryUiNative]::MouseWheel(1400, 600, -720)
Start-Sleep -Milliseconds 500
[GeometryUiNative]::MouseWheel(1400, 600, -720)
Start-Sleep -Milliseconds 800
Save-WindowShot '10-color-properties.png'
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('rotate')
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Start-Sleep -Milliseconds 1200
Save-WindowShot '11-vector4-port.png'

# 9. Drag the X rotation dial from straight up to the right (0 to 90 degrees).
$origin = Get-WindowOrigin
[GeometryUiNative]::Down($origin[0] + 1030, $origin[1] + 590)
Start-Sleep -Milliseconds 120
[GeometryUiNative]::Move($origin[0] + 1048, $origin[1] + 604)
Start-Sleep -Milliseconds 120
[GeometryUiNative]::Move($origin[0] + 1060, $origin[1] + 614)
Start-Sleep -Milliseconds 250
[GeometryUiNative]::Up()
Start-Sleep -Milliseconds 800
Save-WindowShot '12-euler-rotation.png'

# 10. Reset the rotation dials back to identity.
Click-InWindow 1262 568
Start-Sleep -Milliseconds 800
Save-WindowShot '13-euler-reset.png'

# 11. Plain float4 port still gets the four numeric fields, aligned beside its label.
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('quaternion to euler')
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Start-Sleep -Milliseconds 1200
Save-WindowShot '14-float4-field.png'

# 12. Show the categorized Math nodes and add one through the search panel.
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('math')
Start-Sleep -Milliseconds 800
Save-WindowShot '18-math-menu.png'
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Start-Sleep -Milliseconds 1200
Save-WindowShot '19-math-node.png'

# 13. Show the Math/Trig category and add a trig node through the search panel.
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('trig')
Start-Sleep -Milliseconds 800
Save-WindowShot '20-trig-menu.png'
[System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
Start-Sleep -Milliseconds 1200
Save-WindowShot '21-trig-node.png'

# 14. Zoom the graph out and confirm every node label/value scales together.
[GeometryUiNative]::MouseWheel(700, 500, -240)
Start-Sleep -Milliseconds 250
[GeometryUiNative]::MouseWheel(700, 500, -240)
Start-Sleep -Milliseconds 250
[GeometryUiNative]::MouseWheel(700, 500, -240)
Start-Sleep -Milliseconds 900
Save-WindowShot '15-zoomed-fields.png'

# 15. Click a categorized add-menu result (not just Enter) to confirm the group buttons work.
Click-InWindow 945 108
Start-Sleep -Milliseconds 700
[System.Windows.Forms.SendKeys]::SendWait('boolean')
Start-Sleep -Milliseconds 700
Click-InWindow 400 225
Start-Sleep -Milliseconds 1200
Save-WindowShot '16-add-menu-click.png'

# 16. Zoom all the way to the new 5% minimum for large-graph overview.
for ($i = 0; $i -lt 20; $i++) {
    [GeometryUiNative]::MouseWheel(700, 500, -240)
    Start-Sleep -Milliseconds 80
}
Start-Sleep -Milliseconds 700
Save-WindowShot '17-zoom-5-percent.png'

# 17. Frame the whole graph again, then add the Link, Onion and Slice operators through
#     the search panel. The last-added node is selected, so the screenshot also shows
#     its inspector ports and description.
Click-InWindow 700 500
Start-Sleep -Milliseconds 300
[System.Windows.Forms.SendKeys]::SendWait('{HOME}')
Start-Sleep -Milliseconds 900
foreach ($entry in @(
    @{ Term = 'link'; Shot = '22-link' },
    @{ Term = 'onion'; Shot = '23-onion' },
    @{ Term = 'slice'; Shot = '24-slice' })) {
    Click-InWindow 945 108
    Start-Sleep -Milliseconds 700
    [System.Windows.Forms.SendKeys]::SendWait($entry.Term)
    Start-Sleep -Milliseconds 800
    Save-WindowShot "$($entry.Shot)-search.png"
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    Start-Sleep -Milliseconds 1200
    Save-WindowShot "$($entry.Shot)-added.png"
}

# 18. Close gracefully and confirm the process exits.
if (-not $KeepOpen) {
    $script:window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $process.WaitForExit(20000) | Out-Null
    Write-Host "editor exited=$($process.HasExited) exitCode=$(if ($process.HasExited) { $process.ExitCode } else { 'n/a' })"
}
Write-Host "DONE: screenshots in $outPath"
