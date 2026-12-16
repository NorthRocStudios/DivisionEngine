<#
.SYNOPSIS
    Measures cold shader compile time for DivisionEngine shaders.

.DESCRIPTION
    Runs DivisionEngine.Editor.exe --cli compute compile with the on-disk shader
    cache disabled (so every run is a real cold compile) and records:

      * per-shader wall time (translate + parallel kernel compile),
      * per-kernel DXC compile time and DXIL bytecode size,
      * the total wall time of the whole run.

    By default it passes --no-create so it measures the DXC stage only, and uses the
    engine's selected Shader Optimization Level (default O2). Pass -Flags --skip-opt
    for the fast Od compile. D3D12
    pipeline-state (PSO) creation is the driver's DXIL compiler and can dominate the
    large SDF shaders; pass -IncludeCreate to time it as well.

    -Mode parallel runs one editor process with every filter, which is how the
    CLI compiles shaders (up to eight in parallel). -Mode serial runs one editor
    process per filter, which is the number a single-shader edit pays.

    Results are written as markdown and JSON under artifacts/shader-compile.

.PARAMETER Filter
    Shader type names (or substrings) to compile. Defaults to the exact SDF
    raymarcher (SDFShader3D). Note that a substring filter matches every shader
    whose name contains it, so use full names when comparing builds.

.PARAMETER Flags
    DXC optimization flags passed to the CLI. Empty uses the engine setting (default O2).

.PARAMETER IncludeCreate
    Also create the D3D12 pipeline states (default: DXC compile only).

.PARAMETER Mode
    serial (one process per shader) or parallel (one process for all shaders).

.EXAMPLE
    pwsh tools/measure-shader-compile.ps1 -Label after -Mode parallel
    pwsh tools/measure-shader-compile.ps1 -Label fast -Flags --skip-opt -Mode parallel
#>
param(
    [string[]] $Filter = @('DivisionEngine.SDFShader3D'),
    [ValidateSet('', '--skip-opt', '--opt0', '--opt1', '--opt2', '--opt3')]
    [string] $Flags = '',
    [ValidateSet('serial', 'parallel')]
    [string] $Mode = 'parallel',
    [string] $Label = 'run',
    [switch] $IncludeCreate,
    [string] $Exe = 'DivisionEngine\bin\Debug\net10.0\DivisionEngine.Editor.exe',
    [string] $OutputRoot = 'artifacts\shader-compile'
)

$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
$exePath = (Resolve-Path -LiteralPath $Exe).Path
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$outDir = Join-Path $OutputRoot "$Label-$stamp"
New-Item -ItemType Directory -Force $outDir | Out-Null

$env:DIVISION_DISABLE_SHADER_CACHE = '1'

function Invoke-Compile {
    param([string[]] $Filters, [string] $LogName)

    $arguments = @('--cli', 'compute', 'compile')
    foreach ($f in $Filters) { $arguments += @('--filter', $f) }
    if ($Flags) { $arguments += $Flags }
    if (-not $IncludeCreate) { $arguments += '--no-create' }
    $arguments += @('--verbose')
    $arguments += @('--hlsl', (Join-Path $outDir "hlsl-$LogName"))

    $log = Join-Path $outDir "$LogName.log"
    $err = Join-Path $outDir "$LogName.err"
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $exePath -ArgumentList $arguments -Wait -NoNewWindow -PassThru `
        -RedirectStandardOutput $log -RedirectStandardError $err
    $watch.Stop()
    return [pscustomobject]@{
        Log = $log
        ExitCode = $process.ExitCode
        WallSeconds = [math]::Round($watch.Elapsed.TotalSeconds, 1)
        Filters = $Filters
    }
}

function Read-CompileLog {
    param([string] $Path)
    $shaders = @()
    $bySimpleName = @{}
    $events = @()
    $current = $null
    foreach ($line in Get-Content -LiteralPath $Path) {
        # Kernel events are emitted as each kernel finishes and can appear before the
        # shader's summary block under parallel compilation. Collect them separately and
        # attach them by simple shader name after the scan.
        if ($line -match "^  \[Info\] Shader '([^']+)' kernel '([^']+)': compiled in ([\d,]+) ms \(([\d,]+) bytes\)") {
            $events += [pscustomobject]@{
                Shader = $Matches[1]
                Kernel = $Matches[2]
                Ms = [int]($Matches[3] -replace ',', '')
                Bytes = [long]($Matches[4] -replace ',', '')
            }
            continue
        }
        if ($line -match "^  \[Info\] Shader '([^']+)' kernel '([^']+)': cache hit \(([\d,]+) bytes\)") {
            $events += [pscustomobject]@{
                Shader = $Matches[1]
                Kernel = $Matches[2]
                Ms = 0
                Bytes = [long]($Matches[3] -replace ',', '')
            }
            continue
        }
        if ($line -match '^(DivisionEngine\.[A-Za-z0-9_.+]+)\s*$') {
            $fullName = $Matches[1]
            $simpleName = $fullName -replace '^.*[.+]', ''
            $current = [pscustomobject]@{
                Shader = $fullName
                SimpleName = $simpleName
                HlslLines = 0
                TranslateMs = 0
                CompileMs = 0
                CreateMs = 0
                Kernels = @()
            }
            $shaders += $current
            $bySimpleName[$simpleName] = $current
            continue
        }
        if (-not $current) { continue }
        if ($line -match '^\s+hlsl\s+:.*?(\d[\d,]*)\s+lines') {
            $current.HlslLines = [int]($Matches[1] -replace ',', '')
        }
        elseif ($line -match '^\s+timing\s+: translate\s+(\d[\d,]*) ms, compile\s+(\d[\d,]*) ms') {
            $current.TranslateMs = [int]($Matches[1] -replace ',', '')
            $current.CompileMs = [int]($Matches[2] -replace ',', '')
        }
        elseif ($line -match '^\s+create\s+:\s+(\d[\d,]*) ms') {
            $current.CreateMs = [int]($Matches[1] -replace ',', '')
        }
        elseif ($line -match "kernel '([^']+)': compiled in ([\d,]+) ms \(([\d,]+) bytes\)") {
            $current.Kernels += [pscustomobject]@{
                Kernel = $Matches[1]
                Ms = [int]($Matches[2] -replace ',', '')
                Bytes = [long]($Matches[3] -replace ',', '')
            }
        }
        elseif ($line -match "kernel '([^']+)': cache hit \(([\d,]+) bytes\)") {
            $current.Kernels += [pscustomobject]@{
                Kernel = $Matches[1]
                Ms = 0
                Bytes = [long]($Matches[2] -replace ',', '')
            }
        }
    }

    foreach ($event in $events) {
        if ($bySimpleName.ContainsKey($event.Shader)) {
            $bySimpleName[$event.Shader].Kernels += [pscustomobject]@{
                Kernel = $event.Kernel
                Ms = $event.Ms
                Bytes = $event.Bytes
            }
        }
    }
    return $shaders
}

$runs = @()
if ($Mode -eq 'serial') {
    $index = 0
    foreach ($f in $Filter) {
        $run = Invoke-Compile -Filters @($f) -LogName ("serial-{0:D2}" -f $index)
        $runs += $run
        $index++
    }
} else {
    $runs += Invoke-Compile -Filters $Filter -LogName 'parallel'
}

$shaders = @()
$totalWall = 0.0
foreach ($run in $runs) {
    $totalWall += $run.WallSeconds
    $shaders += Read-CompileLog -Path $run.Log
}

$summary = [pscustomobject]@{
    Label = $Label
    Flags = $Flags
    Mode = $Mode
    IncludeCreate = [bool]$IncludeCreate
    Filters = $Filter
    TotalWallSeconds = [math]::Round($totalWall, 1)
    ExitCodes = @($runs | ForEach-Object { $_.ExitCode })
    Shaders = $shaders
}
$summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $outDir 'summary.json')

$md = [System.Text.StringBuilder]::new()
[void]$md.AppendLine("# Shader compile timing - $Label")
[void]$md.AppendLine()
[void]$md.AppendLine("- Mode: $Mode")
[void]$md.AppendLine("- Flags: $(if ($Flags) { $Flags } else { '(default: DXC optimized)' })")
[void]$md.AppendLine("- Create PSO: $([bool]$IncludeCreate)")
[void]$md.AppendLine("- Total wall: $($summary.TotalWallSeconds) s")
[void]$md.AppendLine("- Exit codes: $($summary.ExitCodes -join ', ')")
[void]$md.AppendLine()
[void]$md.AppendLine('| Shader | HLSL lines | Translate ms | Compile ms | Create ms | Kernels | Bytecode B |')
[void]$md.AppendLine('| --- | --- | --- | --- | --- | --- | --- |')
foreach ($s in $shaders) {
    $kernels = ($s.Kernels | ForEach-Object { "$($_.Kernel) $($_.Ms) ms" }) -join '<br>'
    $bytes = ($s.Kernels | Measure-Object -Property Bytes -Sum).Sum
    [void]$md.AppendLine("| $($s.Shader) | $($s.HlslLines) | $($s.TranslateMs) | $($s.CompileMs) | $($s.CreateMs) | $kernels | $bytes |")
}
$mdPath = Join-Path $outDir 'summary.md'
$md.ToString() | Set-Content -LiteralPath $mdPath

Write-Output $md.ToString()
Write-Output "Written: $outDir"
