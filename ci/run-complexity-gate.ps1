#requires -Version 5.1
<#
.SYNOPSIS
    DivisionEngine SDF complexity gate (RTX 3060 benchmark machine).

.DESCRIPTION
    Runs --cli bench for the default scene (N=0), +30 and +100 extra SDF spheres and
    fails on a reproducible complexity regression. This is a manual / self-hosted gate:
    GitHub-hosted windows-latest runners have no D3D12 GPU, so hosted CI cannot run it.

    For each N the script runs 3 bench repeats at 1280x720, 60 measured frames and 10
    warm-up frames and takes the median-of-3 avgMs. It asserts the bench JSON contract
    (extraObjects echo, sdfObjectCount == 3 + N, GPU name, build/source timestamps),
    checks NaN/fps sanity, and compares median avgMs and T(100)/T(0) with the thresholds
    in the checked-in baseline: ci/perf-baselines/rtx3060-next1.json (current, Next 1
    candidate mask). ci/perf-baselines/rtx3060.json holds the Next 0 v2 calibration.
    It also prints every raw per-run value and the
    exact bench command line.

    Preconditions:
      * no DivisionEngine.Editor process is running (exit 2 if it is);
      * the Release editor executable exists and is newer than the SDF sources;
      * the D3D12 adapter matches the baseline GPU (unless -AllowOtherGpu).

    The shared GPU lock directory (artifacts/sdf-performance-research/next0/.gpu-lock)
    is taken for the whole run (waiting up to -LockTimeoutSeconds) and always released.
    Raw stdout/stderr per run, nvidia-smi snapshots (before / after-warmup / after),
    gate.log and summary.json are written under -OutDir.

    If a threshold fails and host-load evidence exists (p95/median anomaly, busy GPU or
    CPU, low SM clock after warm-up), the whole sweep is retried once and the retry is
    the authoritative result. A clean failure is not retried.

    Exit codes: 0 = pass, 1 = gate failure or error, 2 = refused (editor running).

.PARAMETER Exe
    Release editor executable. Default: DivisionEngine\bin\Release\net10.0\DivisionEngine.Editor.exe

.PARAMETER Baseline
    Checked-in baseline and thresholds. Default: ci\perf-baselines\rtx3060-next1.json
    (Next 0 v2 calibration is kept at ci\perf-baselines\rtx3060.json)

.PARAMETER OutDir
    Output directory for raw logs and summary.json. Default: artifacts\perf-gate

.PARAMETER Label
    Optional prefix for the run folder name.

.PARAMETER NoRetry
    Do not retry the sweep once when host-load evidence is present.

.PARAMETER AllowStaleBuild
    Do not fail when sourceUtc is newer than buildUtc.

.PARAMETER AllowOtherGpu
    Do not fail when the D3D12 adapter does not match the baseline GPU.

.EXAMPLE
    pwsh ci/run-complexity-gate.ps1

.EXAMPLE
    pwsh ci/run-complexity-gate.ps1 -Label after-bvh -OutDir artifacts\perf-gate
#>
[CmdletBinding()]
param(
    [string] $Exe = 'DivisionEngine\bin\Release\net10.0\DivisionEngine.Editor.exe',
    [string] $Baseline = 'ci\perf-baselines\rtx3060-next1.json',
    [string] $OutDir = 'artifacts\perf-gate',
    [string] $Label = '',
    [string] $GpuLock = 'artifacts\sdf-performance-research\next0\.gpu-lock',
    [int] $LockTimeoutSeconds = 1200,
    [switch] $NoRetry,
    [switch] $AllowStaleBuild,
    [switch] $AllowOtherGpu,
    [int] $Repeats = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:logPath = $null
$script:runDir = $null
$script:repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$script:exePath = $null
$script:width = 0
$script:height = 0

function Resolve-RepoPath {
    param([string] $Path)
    if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
    return (Join-Path $script:repoRoot $Path)
}

function ConvertTo-HashtableDeep {
    param($InputObject)
    if ($null -eq $InputObject) { return $null }
    if ($InputObject -is [System.Collections.IDictionary]) {
        $copy = @{}
        foreach ($k in $InputObject.Keys) { $copy[[string]$k] = ConvertTo-HashtableDeep $InputObject[$k] }
        return $copy
    }
    if ($InputObject -is [System.Management.Automation.PSCustomObject]) {
        $copy = @{}
        foreach ($p in $InputObject.PSObject.Properties) { $copy[$p.Name] = ConvertTo-HashtableDeep $p.Value }
        return $copy
    }
    if (($InputObject -is [System.Collections.IEnumerable]) -and -not ($InputObject -is [string])) {
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($item in $InputObject) { $list.Add((ConvertTo-HashtableDeep $item)) }
        return $list.ToArray()
    }
    return $InputObject
}

function Write-GateLog {
    param([string] $Message)
    $line = '[gate] ' + $Message
    Write-Host $line
    if ($null -ne $script:logPath) {
        Add-Content -LiteralPath $script:logPath -Value $line -Encoding utf8
    }
}

function ConvertTo-NumberOrNull {
    param([string] $Text)
    $value = 0.0
    if ([double]::TryParse($Text, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref] $value)) {
        return $value
    }
    return $null
}

function Get-CpuLoadPercent {
    try {
        $m = Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop | Measure-Object -Property LoadPercentage -Average
        if ($null -ne $m.Average) { return [math]::Round([double]$m.Average, 1) }
    } catch { }
    return $null
}

function Get-GpuSnapshot {
    param([string] $Name)
    $query = 'name,driver_version,pci.bus_id,utilization.gpu,memory.used,memory.total,clocks.sm,clocks.mem,power.draw,temperature.gpu'
    $raw = ''
    $code = 1
    try {
        $raw = (& nvidia-smi "--query-gpu=$query" '--format=csv,noheader,nounits' 2>&1 | Out-String).Trim()
        $code = $LASTEXITCODE
    } catch {
        $raw = "nvidia-smi failed: $($_.Exception.Message)"
    }
    $rawPath = Join-Path $script:runDir "gpu-$Name.txt"
    [System.IO.File]::WriteAllText($rawPath, $raw)

    $result = [ordered]@{
        takenUtc = (Get-Date).ToUniversalTime().ToString('o')
        exitCode = $code
        raw = $raw
        rawPath = $rawPath
    }
    if ($code -eq 0 -and $raw.Length -gt 0) {
        $p = @($raw -split ',' | ForEach-Object { $_.Trim() })
        if ($p.Count -eq 10) {
            $result['name'] = $p[0]
            $result['driverVersion'] = $p[1]
            $result['pciBusId'] = $p[2]
            $result['utilizationGpuPercent'] = ConvertTo-NumberOrNull $p[3]
            $result['memoryUsedMiB'] = ConvertTo-NumberOrNull $p[4]
            $result['memoryTotalMiB'] = ConvertTo-NumberOrNull $p[5]
            $result['clocksSmMHz'] = ConvertTo-NumberOrNull $p[6]
            $result['clocksMemMHz'] = ConvertTo-NumberOrNull $p[7]
            $result['powerDrawW'] = ConvertTo-NumberOrNull $p[8]
            $result['temperatureC'] = ConvertTo-NumberOrNull $p[9]
        }
    }
    return $result
}

function Get-BenchJsonFromStdout {
    param([string] $Stdout)
    $jsonLines = [System.Collections.Generic.List[string]]::new()
    foreach ($line in ($Stdout -split "\r?\n")) {
        $t = $line.Trim()
        if ($t.Length -gt 2 -and $t.StartsWith('{') -and $t.EndsWith('}')) { $jsonLines.Add($t) }
    }
    if ($jsonLines.Count -ne 1) {
        return [pscustomobject]@{
            Json = $null; Line = $null
            Error = ("expected exactly one JSON line, found {0}" -f $jsonLines.Count)
        }
    }
    try {
        $obj = ConvertTo-HashtableDeep ($jsonLines[0] | ConvertFrom-Json -ErrorAction Stop)
        return [pscustomobject]@{ Json = $obj; Line = $jsonLines[0]; Error = $null }
    } catch {
        return [pscustomobject]@{
            Json = $null; Line = $jsonLines[0]
            Error = ('JSON parse failed: ' + $_.Exception.Message)
        }
    }
}

function Invoke-BenchRun {
    param(
        [int] $ExtraObjects,
        [int] $Frames,
        [int] $Warmup,
        [string] $Name,
        [int] $TimeoutSeconds = 300
    )
    $outPath = Join-Path $script:runDir "$Name.out"
    $errPath = Join-Path $script:runDir "$Name.err"
    $cliArgs = @('--cli', 'bench', '--width', [string]$script:width, '--height', [string]$script:height,
        '--frames', [string]$Frames, '--warmup', [string]$Warmup, '--extra-objects', [string]$ExtraObjects)
    $quotedArgs = @($cliArgs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } })
    $commandText = '"' + $script:exePath + '" ' + ($quotedArgs -join ' ')
    Write-GateLog ("CMD {0}: {1}" -f $Name, $commandText)

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $script:exePath
    $psi.WorkingDirectory = $script:repoRoot
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.Arguments = ($quotedArgs -join ' ')

    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $null = $proc.Start()
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $timedOut = $false
    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
        $timedOut = $true
        try { $proc.Kill() } catch { }
    }
    $proc.WaitForExit()
    $sw.Stop()
    $stdout = $stdoutTask.Result
    $stderr = $stderrTask.Result
    $code = $proc.ExitCode
    $proc.Dispose()

    [System.IO.File]::WriteAllText($outPath, $stdout)
    [System.IO.File]::WriteAllText($errPath, $stderr)

    $parsed = Get-BenchJsonFromStdout -Stdout $stdout
    $msg = "exit={0} wall={1:F2}s" -f $code, $sw.Elapsed.TotalSeconds
    if ($null -ne $parsed.Json) {
        $j = $parsed.Json
        $msg += (" avgMs={0} medianMs={1} p95Ms={2} fps={3} extraObjects={4} sdfObjectCount={5}" -f $j['avgMs'], $j['medianMs'], $j['p95Ms'], $j['fps'], $j['extraObjects'], $j['sdfObjectCount'])
    } elseif ($parsed.Error) {
        $msg += ' JSON-ERROR: ' + $parsed.Error
    }
    if ($timedOut) { $msg += " TIMED OUT after $TimeoutSeconds s" }
    Write-GateLog ("  {0}: {1}" -f $Name, $msg)

    return [pscustomobject]@{
        name = $Name
        extraObjects = $ExtraObjects
        frames = $Frames
        warmup = $Warmup
        command = $commandText
        exitCode = $code
        timedOut = $timedOut
        wallSeconds = [math]::Round($sw.Elapsed.TotalSeconds, 3)
        stdoutPath = $outPath
        stderrPath = $errPath
        json = $parsed.Json
        jsonLine = $parsed.Line
        jsonError = $parsed.Error
    }
}

function Get-ContractProblems {
    param(
        [object] $Run,
        [int] $ExpectedObjects,
        [int] $ExpectedSdfCount,
        [string] $GpuMatch
    )
    $problems = [System.Collections.Generic.List[string]]::new()
    if ($Run.timedOut) { $problems.Add('bench timed out'); return $problems }
    if ($Run.exitCode -ne 0) { $problems.Add("exit code $($Run.exitCode)") }
    if ($Run.jsonError) { $problems.Add($Run.jsonError); return $problems }
    if ($null -eq $Run.json) { $problems.Add('no bench JSON'); return $problems }

    $j = $Run.json
    $required = @('width', 'height', 'frames', 'move', 'avgMs', 'medianMs', 'p95Ms', 'fps', 'extraObjects', 'sdfObjectCount', 'gpuName', 'buildUtc', 'sourceUtc')
    foreach ($k in $required) {
        if (-not $j.ContainsKey($k)) { $problems.Add("missing key '$k'") }
    }
    if ($problems.Count -gt 0) { return $problems }

    foreach ($k in @('move', 'avgMs', 'medianMs', 'p95Ms', 'fps')) {
        $v = $j[$k]
        $isNum = ($v -is [int]) -or ($v -is [long]) -or ($v -is [double]) -or ($v -is [decimal])
        if (-not $isNum) { $problems.Add("'$k' is not a JSON number (got '$v')"); continue }
        if ([double]::IsNaN([double]$v) -or [double]::IsInfinity([double]$v)) { $problems.Add("'$k' is not finite ($v)") }
    }
    if ($problems.Count -gt 0) { return $problems }

    $avg = [double]$j['avgMs']; $med = [double]$j['medianMs']; $p95 = [double]$j['p95Ms']; $fps = [double]$j['fps']
    if ($avg -le 0) { $problems.Add("avgMs is not positive ($avg)") }
    if ($med -le 0) { $problems.Add("medianMs is not positive ($med)") }
    if ($p95 -lt $med) { $problems.Add("p95Ms ($p95) < medianMs ($med)") }
    if ($fps -le 0 -or $fps -gt 1000) { $problems.Add("fps out of sane range ($fps)") }
    if ($avg -gt 0) {
        $derived = 1000.0 / $avg
        if ([math]::Abs($fps - $derived) -gt 0.05) { $problems.Add("fps ($fps) != 1000/avgMs ($derived)") }
    }

    if ([int]$j['width'] -ne $script:width) { $problems.Add("width echo $($j['width']) != $($script:width)") }
    if ([int]$j['height'] -ne $script:height) { $problems.Add("height echo $($j['height']) != $($script:height)") }
    if ([int]$j['frames'] -ne $Run.frames) { $problems.Add("frames echo $($j['frames']) != $($Run.frames)") }
    if ([math]::Abs([double]$j['move']) -gt 1e-9) { $problems.Add("move echo $($j['move']) != 0") }
    if ([int]$j['extraObjects'] -ne $ExpectedObjects) { $problems.Add("extraObjects echo $($j['extraObjects']) != $ExpectedObjects") }
    if ([int]$j['sdfObjectCount'] -ne $ExpectedSdfCount) { $problems.Add("sdfObjectCount $($j['sdfObjectCount']) != $ExpectedSdfCount (3 + $ExpectedObjects)") }
    if (-not $AllowOtherGpu -and $GpuMatch -and ([string]$j['gpuName'] -notlike "*$GpuMatch*")) {
        $problems.Add("gpuName '$($j['gpuName'])' does not match baseline '$GpuMatch'")
    }
    foreach ($k in @('buildUtc', 'sourceUtc')) {
        try { [void][System.DateTimeOffset]::Parse([string]$j[$k], [System.Globalization.CultureInfo]::InvariantCulture) }
        catch { $problems.Add("$k is not a parseable ISO timestamp: '$($j[$k])'") }
    }
    if ([string]$j['buildUtc'] -eq 'unknown' -or [string]$j['sourceUtc'] -eq 'unknown') { $problems.Add('buildUtc/sourceUtc is unknown') }
    return $problems
}

function Get-Median {
    param([double[]] $Values)
    $sorted = @($Values | Sort-Object)
    $count = $sorted.Count
    if ($count -eq 0) { return $null }
    if ($count % 2 -eq 1) { return [double]$sorted[[int]($count / 2)] }
    return ([double]$sorted[$count / 2 - 1] + [double]$sorted[$count / 2]) / 2.0
}

function Get-NoiseEvidence {
    param(
        [object] $AttemptRecord,
        [object] $GpuBefore,
        [object] $GpuAfterWarmup,
        [object] $GpuAfter,
        [object] $CpuBefore,
        [object] $CpuAfter
    )
    $evidence = [System.Collections.Generic.List[string]]::new()
    foreach ($nKey in @($AttemptRecord['sweeps'].Keys)) {
        foreach ($run in @($AttemptRecord['sweeps'][$nKey]['runs'])) {
            if ($null -ne $run.json) {
                $m = [double]$run.json['medianMs']; $p = [double]$run.json['p95Ms']
                if ($m -gt 0 -and $p -gt (1.5 * $m)) { $evidence.Add("p95 anomaly in $($run.name): p95=$p median=$m") }
            }
        }
    }
    $snaps = @(@('before', $GpuBefore), @('after-warmup', $GpuAfterWarmup), @('after', $GpuAfter))
    foreach ($pair in $snaps) {
        $label = $pair[0]; $snap = $pair[1]
        $u = $snap['utilizationGpuPercent']
        if ($null -ne $u -and [double]$u -ge 60) { $evidence.Add("GPU utilization $u% $label") }
        if ($label -ne 'before') {
            $c = $snap['clocksSmMHz']
            if ($null -ne $c -and [double]$c -lt 1200) { $evidence.Add("SM clock $c MHz $label") }
        }
    }
    if ($null -ne $CpuBefore -and [double]$CpuBefore -ge 60) { $evidence.Add("CPU load $CpuBefore% before") }
    if ($null -ne $CpuAfter -and [double]$CpuAfter -ge 60) { $evidence.Add("CPU load $CpuAfter% after") }
    return $evidence
}

function Acquire-GpuLock {
    param([string] $Path, [int] $TimeoutSeconds)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $announced = $false
    while ($true) {
        try {
            New-Item -ItemType Directory -Path $Path -ErrorAction Stop | Out-Null
            break
        } catch {
            if ((Get-Date) -ge $deadline) { throw "timed out after $TimeoutSeconds s waiting for the GPU lock '$Path'" }
            if (-not $announced) { Write-GateLog "GPU lock is busy; waiting up to $TimeoutSeconds s for $Path ..."; $announced = $true }
            Start-Sleep -Seconds 3
        }
    }
    try {
        $owner = "run-complexity-gate pid=$PID host=$env:COMPUTERNAME started=$((Get-Date).ToUniversalTime().ToString('o'))"
        Set-Content -LiteralPath (Join-Path $Path 'owner.txt') -Value $owner -Encoding utf8
    } catch { }
}

function Invoke-GateAttempt {
    param([int] $Attempt)
    $record = [ordered]@{
        attempt = $Attempt
        sweeps = [ordered]@{}
        checks = [System.Collections.Generic.List[object]]::new()
        failures = [System.Collections.Generic.List[string]]::new()
        failureKinds = [System.Collections.Generic.List[string]]::new()
        passed = $false
    }

    $addCheck = {
        param([string] $Name, [bool] $Pass, [string] $Detail, [string] $Kind)
        $entry = [ordered]@{ name = $Name; pass = $Pass; detail = $Detail; kind = $Kind }
        $record['checks'].Add($entry)
        if (-not $Pass) {
            $record['failures'].Add($Name + ': ' + $Detail)
            $record['failureKinds'].Add($Kind)
        }
        $tag = if ($Pass) { 'PASS' } else { 'FAIL' }
        Write-GateLog ("  [{0}] {1} {2}" -f $tag, $Name, $Detail)
    }

    foreach ($n in $script:sweep) {
        $key = [string]$n
        $expectedCount = $script:baseObjects + $n
        $runs = [System.Collections.Generic.List[object]]::new()
        $contractProblems = [System.Collections.Generic.List[string]]::new()

        for ($r = 1; $r -le $script:repeats; $r++) {
            $run = Invoke-BenchRun -ExtraObjects $n -Frames $script:frames -Warmup $script:warmupFrames -Name ("N{0}-r{1}" -f $n, $r) -TimeoutSeconds 300
            $runs.Add($run)
            $probs = @(Get-ContractProblems -Run $run -ExpectedObjects $n -ExpectedSdfCount $expectedCount -GpuMatch $script:gpuMatch)
            foreach ($p in $probs) { $contractProblems.Add(("N{0} r{1}: {2}" -f $n, $r, $p)) }
        }

        $validRuns = @($runs | Where-Object { $null -ne $_.json -and $_.exitCode -eq 0 -and -not $_.timedOut })
        $sweepRecord = [ordered]@{
            extraObjects = $n
            expectedSdfObjectCount = $expectedCount
            runs = @($runs)
            contractProblems = @($contractProblems)
            validRepeats = $validRuns.Count
            thresholdAvgMs = $script:thresholds['avgMs'][$key]
            medianAvgMs = $null
            medianMedianMs = $null
            medianP95Ms = $null
            minAvgMs = $null
            maxAvgMs = $null
            medianFps = $null
            avgPass = $false
            fpsPass = $false
            passed = $false
        }
        $record['sweeps'][$key] = $sweepRecord

        if ($contractProblems.Count -gt 0) {
            $addCheck.Invoke("contract.N$n", $false, (($contractProblems | Select-Object -First 4) -join '; '), 'contract')
            continue
        }
        $addCheck.Invoke("contract.N$n", $true, ("{0}/{0} repeats valid: extraObjects={1}, sdfObjectCount={2}" -f $script:repeats, $n, $expectedCount), 'contract')

        if ($validRuns.Count -ne $script:repeats) {
            $addCheck.Invoke("valid.N$n", $false, ("only {0}/{1} repeats returned a bench JSON" -f $validRuns.Count, $script:repeats), 'contract')
            continue
        }

        $avgValues = @($validRuns | ForEach-Object { [double]$_.json['avgMs'] })
        $medianValues = @($validRuns | ForEach-Object { [double]$_.json['medianMs'] })
        $p95Values = @($validRuns | ForEach-Object { [double]$_.json['p95Ms'] })
        $fpsValues = @($validRuns | ForEach-Object { [double]$_.json['fps'] })

        $medianAvg = Get-Median -Values $avgValues
        $sweepRecord['medianAvgMs'] = [math]::Round($medianAvg, 3)
        $sweepRecord['medianMedianMs'] = [math]::Round((Get-Median -Values $medianValues), 3)
        $sweepRecord['medianP95Ms'] = [math]::Round((Get-Median -Values $p95Values), 3)
        $sweepRecord['minAvgMs'] = [math]::Round(($avgValues | Measure-Object -Minimum).Minimum, 3)
        $sweepRecord['maxAvgMs'] = [math]::Round(($avgValues | Measure-Object -Maximum).Maximum, 3)
        $sweepRecord['medianFps'] = [math]::Round((Get-Median -Values $fpsValues), 2)

        $limit = [double]$sweepRecord['thresholdAvgMs']
        $avgPass = $medianAvg -le $limit
        $sweepRecord['avgPass'] = $avgPass
        $avgText = (($avgValues | ForEach-Object { $_.ToString('F3', [Globalization.CultureInfo]::InvariantCulture) }) -join ', ')
        $addCheck.Invoke("threshold.N$n", $avgPass, ("median-of-{0} avgMs={1:F3} <= {2:F3} (runs: {3})" -f $script:repeats, $medianAvg, $limit, $avgText), 'threshold')

        $minFps = [double]$script:thresholds['minFps']
        $fpsPass = ([double]$sweepRecord['medianFps'] -ge $minFps -and [double]$sweepRecord['medianFps'] -le 1000)
        $sweepRecord['fpsPass'] = $fpsPass
        $addCheck.Invoke("fps.N$n", $fpsPass, ("median fps={0:F2} >= {1:F1}" -f [double]$sweepRecord['medianFps'], $minFps), 'threshold')

        $sweepRecord['passed'] = ($avgPass -and $fpsPass -and ($contractProblems.Count -eq 0))
    }

    $keys = @($script:sweep | ForEach-Object { [string]$_ })
    $zeroKey = '0'
    $lastKey = $keys[$keys.Count - 1]
    if ($record['sweeps'].Contains($zeroKey) -and $record['sweeps'].Contains($lastKey)) {
        $t0 = $record['sweeps'][$zeroKey]['medianAvgMs']
        $tLast = $record['sweeps'][$lastKey]['medianAvgMs']
        if ($null -ne $t0 -and $null -ne $tLast -and [double]$t0 -gt 0) {
            $ratio = [double]$tLast / [double]$t0
            $record['ratioLastToZero'] = [math]::Round($ratio, 3)
            $record['ratioName'] = "T$lastKey/T$zeroKey"
            $ratioLimit = [double]$script:thresholds['ratio100to0']
            $ratioPass = $ratio -le $ratioLimit
            $record['ratioPass'] = $ratioPass
            $addCheck.Invoke("ratio.T$lastKey/T$zeroKey", $ratioPass, ("{0:F3} <= {1:F3}" -f $ratio, $ratioLimit), 'threshold')
            $delta = [double]$tLast - [double]$t0
            if ([int]$lastKey -gt 0) { $record['msPerExtraObject'] = [math]::Round($delta / [double][int]$lastKey, 3) }
        }
    }

    $record['checks'] = @($record['checks'])
    $record['failures'] = @($record['failures'])
    $record['failureKinds'] = @($record['failureKinds'])
    $record['passed'] = ($record['failures'].Count -eq 0)
    return $record
}

# ============================================================== main
$exePath = Resolve-RepoPath $Exe
$script:exePath = $exePath
$baselinePath = Resolve-RepoPath $Baseline
$outRoot = Resolve-RepoPath $OutDir
$gpuLockPath = Resolve-RepoPath $GpuLock

if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
    Write-Host "[gate] FAIL: executable not found: $exePath (build Release first: dotnet build DivisionEngine.sln -c Release)" -ForegroundColor Red
    exit 1
}
if (-not (Test-Path -LiteralPath $baselinePath -PathType Leaf)) {
    Write-Host "[gate] FAIL: baseline not found: $baselinePath" -ForegroundColor Red
    exit 1
}

$editors = @(Get-Process -Name 'DivisionEngine.Editor' -ErrorAction SilentlyContinue)
if ($editors.Count -gt 0) {
    $pids = ($editors | ForEach-Object { $_.Id }) -join ', '
    Write-Host "[gate] REFUSING: DivisionEngine.Editor is already running (pid $pids). Close it and re-run." -ForegroundColor Red
    exit 2
}

$baselineDoc = ConvertTo-HashtableDeep (Get-Content -LiteralPath $baselinePath -Raw | ConvertFrom-Json)
$scene = $baselineDoc['scene']
$script:width = [int]$scene['width']
$script:height = [int]$scene['height']
$script:frames = [int]$scene['frames']
$script:warmupFrames = [int]$scene['warmup']
$script:baseObjects = [int]$scene['baseObjects']
$script:sweep = @($scene['extraObjects'] | ForEach-Object { [int]$_ })
if ($Repeats -le 0) { $Repeats = [int]$scene['repeats'] }
$script:repeats = $Repeats
$script:thresholds = $baselineDoc['thresholds']
$script:gpuMatch = [string]$baselineDoc['machine']['gpuMatch']

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$folderName = if ($Label) { "$Label-$stamp" } else { "gate-$stamp" }
$script:runDir = Join-Path $outRoot $folderName
New-Item -ItemType Directory -Force -Path $script:runDir | Out-Null
$script:logPath = Join-Path $script:runDir 'gate.log'
New-Item -ItemType File -Path $script:logPath -Force | Out-Null

$scriptArgs = [System.Collections.Generic.List[string]]::new()
foreach ($k in $PSBoundParameters.Keys) {
    $scriptArgs.Add("-$k")
    $scriptArgs.Add([string]$PSBoundParameters[$k])
}
$hostExe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell.exe' }
$gateCommand = $hostExe + ' -NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '"'
if ($scriptArgs.Count -gt 0) { $gateCommand += ' ' + ($scriptArgs -join ' ') }

Write-GateLog '============================================================'
Write-GateLog 'DivisionEngine SDF complexity gate'
Write-GateLog ("gate command: {0}" -f $gateCommand)
Write-GateLog ("started: {0}" -f (Get-Date).ToUniversalTime().ToString('o'))
Write-GateLog ("repo: {0}" -f $script:repoRoot)
Write-GateLog ("exe: {0}" -f $exePath)
Write-GateLog ("baseline: {0}" -f $baselinePath)
Write-GateLog ("scene: {0}x{1}, frames={2}, warmup={3}, repeats={4}, sweep=N in {{{5}}}, baseObjects={6}" -f $script:width, $script:height, $script:frames, $script:warmupFrames, $script:repeats, ($script:sweep -join ','), $script:baseObjects)
Write-GateLog ("thresholds: avgMs N0<={0}, N30<={1}, N100<={2}, ratio<={3}, minFps>={4}" -f $script:thresholds['avgMs']['0'], $script:thresholds['avgMs']['30'], $script:thresholds['avgMs']['100'], $script:thresholds['ratio100to0'], $script:thresholds['minFps'])

$exeInfo = Get-Item -LiteralPath $exePath
$exeHash = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash
$binDir = Split-Path -Parent $exePath
$binaries = [System.Collections.Generic.List[object]]::new()
foreach ($spec in @(
        @{ role = 'apphost'; path = $exePath },
        @{ role = 'editorDll'; path = (Join-Path $binDir 'DivisionEngine.Editor.dll') },
        @{ role = 'coreDll'; path = (Join-Path $binDir 'DivisionEngine.Core.dll') })) {
    if (-not (Test-Path -LiteralPath $spec.path -PathType Leaf)) { continue }
    $fi = Get-Item -LiteralPath $spec.path
    $fh = (Get-FileHash -LiteralPath $spec.path -Algorithm SHA256).Hash
    $binaries.Add([ordered]@{
        role = $spec.role
        path = $spec.path
        bytes = $fi.Length
        lastWriteUtc = $fi.LastWriteTimeUtc.ToString('o')
        sha256 = $fh
    })
    Write-GateLog ("binary {0}: {1} bytes, lastWriteUtc={2}, sha256={3}" -f $spec.role, $fi.Length, $fi.LastWriteTimeUtc.ToString('o'), $fh)
}

$summary = [ordered]@{
    schema = 'divisionengine-perf-gate/1'
    gateCommand = $gateCommand
    startedUtc = (Get-Date).ToUniversalTime().ToString('o')
    host = $env:COMPUTERNAME
    psVersion = $PSVersionTable.PSVersion.ToString()
    repoRoot = $script:repoRoot
    exe = $exePath
    exeSha256 = $exeHash
    exeLastWriteUtc = $exeInfo.LastWriteTimeUtc.ToString('o')
    binaries = @($binaries)
    baselinePath = $baselinePath
    baselineName = if ($baselineDoc.ContainsKey('name')) { $baselineDoc['name'] } else { $null }
    settings = [ordered]@{
        width = $script:width
        height = $script:height
        frames = $script:frames
        warmup = $script:warmupFrames
        repeats = $script:repeats
        extraObjects = @($script:sweep)
        baseObjects = $script:baseObjects
        settings = if ($scene.ContainsKey('settings')) { $scene['settings'] } else { 'default' }
    }
    thresholds = $baselineDoc['thresholds']
    gpu = [ordered]@{}
    cpuLoadPercent = [ordered]@{ before = $null; after = $null }
    warmup = $null
    attempts = [System.Collections.Generic.List[object]]::new()
    retryEvidence = @()
    passed = $false
    exitCode = 1
    failures = [System.Collections.Generic.List[string]]::new()
}

$exitCode = 1
$lockAcquired = $false
try {
    Acquire-GpuLock -Path $gpuLockPath -TimeoutSeconds $LockTimeoutSeconds
    $lockAcquired = $true
    Write-GateLog ("GPU lock acquired: {0}" -f $gpuLockPath)

    $gpuBefore = Get-GpuSnapshot -Name 'before'
    $cpuBefore = Get-CpuLoadPercent
    $summary['gpu']['before'] = $gpuBefore
    $summary['cpuLoadPercent']['before'] = $cpuBefore
    if ($null -ne $gpuBefore['name']) {
        Write-GateLog ("GPU before: {0} | driver {1} | util {2}% | sm {3} MHz | mem {4} MHz | {5} W | {6} C" -f $gpuBefore['name'], $gpuBefore['driverVersion'], $gpuBefore['utilizationGpuPercent'], $gpuBefore['clocksSmMHz'], $gpuBefore['clocksMemMHz'], $gpuBefore['powerDrawW'], $gpuBefore['temperatureC'])
    } else {
        Write-GateLog ("GPU before: nvidia-smi returned no parsable line (exit {0})" -f $gpuBefore['exitCode'])
    }

    Write-GateLog 'warm-up: one short N=0 bench (not counted against thresholds)'
    $warmupRun = Invoke-BenchRun -ExtraObjects 0 -Frames 15 -Warmup 10 -Name 'warmup' -TimeoutSeconds 900
    $summary['warmup'] = $warmupRun
    $warmupProblems = @(Get-ContractProblems -Run $warmupRun -ExpectedObjects 0 -ExpectedSdfCount $script:baseObjects -GpuMatch $script:gpuMatch)
    if ($warmupProblems.Count -gt 0) { Write-GateLog ("warm-up contract problems: {0}" -f ($warmupProblems -join '; ')) }
    $gpuAfterWarmup = Get-GpuSnapshot -Name 'after-warmup'
    $summary['gpu']['afterWarmup'] = $gpuAfterWarmup
    if ($null -ne $gpuAfterWarmup['name']) {
        Write-GateLog ("GPU after warm-up: util {0}% | sm {1} MHz | {2} W" -f $gpuAfterWarmup['utilizationGpuPercent'], $gpuAfterWarmup['clocksSmMHz'], $gpuAfterWarmup['powerDrawW'])
    }

    $freshnessOk = $true
    if ($null -ne $warmupRun.json -and $warmupRun.json.ContainsKey('buildUtc') -and $warmupRun.json.ContainsKey('sourceUtc')) {
        try {
            $b = [System.DateTimeOffset]::Parse([string]$warmupRun.json['buildUtc'], [System.Globalization.CultureInfo]::InvariantCulture)
            $s = [System.DateTimeOffset]::Parse([string]$warmupRun.json['sourceUtc'], [System.Globalization.CultureInfo]::InvariantCulture)
            if ($s -gt $b.AddSeconds(1)) {
                $freshnessOk = $false
                Write-GateLog ("STALE BUILD: sourceUtc {0} is newer than buildUtc {1}; rebuild Release." -f $s.ToString('o'), $b.ToString('o'))
            }
        } catch { }
    }
    $summary['buildFresh'] = $freshnessOk
    if (-not $freshnessOk -and -not $AllowStaleBuild) {
        $summary['failures'].Add('stale build: sourceUtc newer than buildUtc')
        throw 'stale build: sourceUtc is newer than buildUtc (rebuild Release, or pass -AllowStaleBuild)'
    }

    $maxAttempts = if ($NoRetry) { 1 } else { 2 }
    $finalRecord = $null
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        Write-GateLog ("--- sweep attempt {0}/{1} ---" -f $attempt, $maxAttempts)
        $record = Invoke-GateAttempt -Attempt $attempt
        $summary['attempts'].Add($record)
        $finalRecord = $record
        Write-GateLog ("attempt {0} passed={1} failures={2}" -f $attempt, $record['passed'], $record['failures'].Count)
        if ($record['passed']) { break }
        if ($attempt -lt $maxAttempts) {
            $contractFailure = @($record['failureKinds'] | Where-Object { $_ -eq 'contract' }).Count -gt 0
            if ($contractFailure) {
                Write-GateLog 'contract failure: no retry (a failed echo cannot be fixed by remeasuring)'
                break
            }
            $evidence = @(Get-NoiseEvidence -AttemptRecord $record -GpuBefore $gpuBefore -GpuAfterWarmup $gpuAfterWarmup -GpuAfter $gpuAfterWarmup -CpuBefore $cpuBefore -CpuAfter $cpuBefore)
            $summary['retryEvidence'] = $evidence
            if ($evidence.Count -gt 0) {
                Write-GateLog ("host-load evidence present -> retry once: {0}" -f ($evidence -join '; '))
            } else {
                Write-GateLog 'no host-load evidence: not retrying a clean threshold failure'
                break
            }
        }
    }

    $gpuAfter = Get-GpuSnapshot -Name 'after'
    $cpuAfter = Get-CpuLoadPercent
    $summary['gpu']['after'] = $gpuAfter
    $summary['cpuLoadPercent']['after'] = $cpuAfter
    if ($null -ne $gpuAfter['name']) {
        Write-GateLog ("GPU after: util {0}% | sm {1} MHz | {2} W" -f $gpuAfter['utilizationGpuPercent'], $gpuAfter['clocksSmMHz'], $gpuAfter['powerDrawW'])
    }

    if ($null -ne $finalRecord -and $finalRecord['passed']) {
        $exitCode = 0
        $summary['passed'] = $true
        $summary['exitCode'] = 0
    } else {
        $exitCode = 1
        $summary['passed'] = $false
        $summary['exitCode'] = 1
        if ($null -ne $finalRecord) { foreach ($f in @($finalRecord['failures'])) { $summary['failures'].Add($f) } }
    }
} catch {
    Write-GateLog ("FATAL: {0}" -f $_.Exception.Message)
    $exitCode = 1
    $summary['exitCode'] = 1
    $summary['failures'].Add(('FATAL: ' + $_.Exception.Message))
} finally {
    if ($lockAcquired) {
        try {
            Remove-Item -Recurse -Force -LiteralPath $gpuLockPath -ErrorAction Stop
            Write-GateLog ("GPU lock released: {0}" -f $gpuLockPath)
        } catch {
            Write-GateLog ("WARNING: could not release GPU lock: {0}" -f $_.Exception.Message)
        }
    }
    $summary['finishedUtc'] = (Get-Date).ToUniversalTime().ToString('o')
    $summary['attempts'] = @($summary['attempts'])
    $summary['failures'] = @($summary['failures'])
    $summaryPath = Join-Path $script:runDir 'summary.json'
    try {
        $summaryJson = $summary | ConvertTo-Json -Depth 50
        [System.IO.File]::WriteAllText($summaryPath, $summaryJson)
        Write-GateLog ("summary: {0}" -f $summaryPath)
    } catch {
        Write-Host ("[gate] could not write summary.json: " + $_.Exception.Message)
    }
    if ($exitCode -eq 0) { Write-GateLog 'RESULT: PASS' } else { Write-GateLog 'RESULT: FAIL' }
}
exit $exitCode
