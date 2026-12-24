#requires -Version 5.1
<#
.SYNOPSIS
    Cloud-genera source parity check (no git, no build, no GPU).

.DESCRIPTION
    Guards the two copied cloud-density implementations against drift after the round-3
    cloud-genera redesign. It reads the sources directly:

      * the samplers block (the three manual 8-load trilinear samplers plus the doc 07
        hardware SampleLevel branch guarded by CLOUD_MIPS_STATIC) must be textually identical
        between SkyDetailShader.cs and AtmosphereLutsShader.cs inside the
        <cloud-parity:samplers> markers; the block must contain both paths and no
        cloud-noise volume may be indexed outside it;
      * the three family density bodies (CumulusDensity / DeckDensity / CirrusDensity)
        must be identical inside the <cloud-parity:families> markers (the orbital noise
        scale / weather coverage multiplier are parameters, not a second copy);
      * both shaders must call the shared CloudGenera policy (CDF, footprint LOD,
        detail/wisp combine, erosion, deck constants, light-cone taps, step budgets,
        phase, sphere range) rather than re-implementing it;
      * the old km detailFade / wispFade and CloudHeightGradient must be gone; SkyDetail
        must no longer carry the dead CloudHash;
      * CloudGenera.cs must remain the block-bodied, const-only shared helper the
        DivisionCompute translator accepts (no expression bodies, no static readonly,
        no texture/resource parameters).

    Exit codes: 0 = pass, 1 = parity violation, 2 = missing source file.

.EXAMPLE
    pwsh -NoProfile -File ci/check-cloud-parity.ps1
#>[CmdletBinding()]
param(
    [string]$Root
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Root)) { $Root = Split-Path -Parent $PSScriptRoot }

$skyPath = Join-Path $Root 'DivisionEngine.Core\Rendering\Atmosphere\SkyDetailShader.cs'
$lutsPath = Join-Path $Root 'DivisionEngine.Core\Rendering\Atmosphere\AtmosphereLutsShader.cs'
$generaPath = Join-Path $Root 'DivisionEngine.Core\Rendering\Atmosphere\CloudGenera.cs'

foreach ($p in @($skyPath, $lutsPath, $generaPath)) {
    if (-not (Test-Path -LiteralPath $p)) {
        Write-Host "cloud-parity: missing source file: $p"
        exit 2
    }
}

$skyText = Get-Content -LiteralPath $skyPath -Raw
$lutsText = Get-Content -LiteralPath $lutsPath -Raw
$generaText = Get-Content -LiteralPath $generaPath -Raw
$failures = New-Object System.Collections.Generic.List[string]

function Get-Sha256 {
    param([string]$Value)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Value)))).Replace('-', '').ToLowerInvariant()
    }
    finally { $sha.Dispose() }
}

function Get-NormalizedBlock {
    param([string]$Text, [string]$Name)
    $escaped = [regex]::Escape($Name)
    $pattern = '(?s)// <cloud-parity:' + $escaped + '>\r?\n(.*?)// </cloud-parity:' + $escaped + '>'
    $match = [regex]::Match($Text, $pattern)
    if (-not $match.Success) { return $null }
    $lines = $match.Groups[1].Value -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 }
    return ($lines -join "`n")
}

function Compare-ParityBlock {
    param([string]$Name)
    $a = Get-NormalizedBlock -Text $skyText -Name $Name
    $b = Get-NormalizedBlock -Text $lutsText -Name $Name
    if ($null -eq $a -or $null -eq $b) {
        $script:failures.Add("<$Name> marker block missing (sky=$($null -ne $a), atmosphere=$($null -ne $b))")
        return
    }
    $ha = Get-Sha256 $a
    $hb = Get-Sha256 $b
    if ($ha -eq $hb) {
        Write-Host ("cloud-parity: {0} block identical ({1} normalized chars, sha256 {2})" -f $Name, $a.Length, $ha.Substring(0, 12))
        return
    }
    $al = $a -split "`n"
    $bl = $b -split "`n"
    $first = -1
    for ($i = 0; $i -lt [Math]::Max($al.Count, $bl.Count); $i++) {
        $x = if ($i -lt $al.Count) { $al[$i] } else { '<end of block>' }
        $y = if ($i -lt $bl.Count) { $bl[$i] } else { '<end of block>' }
        if ($x -ne $y) { $first = $i; break }
    }
    $script:failures.Add("$Name block differs: first difference at normalized line $($first + 1)`n  sky : $($al[$first])`n  luts: $($bl[$first])")
}

Compare-ParityBlock 'samplers'

# Doc 07: the samplers block carries the pre-07 8-load path (CLOUD_MIPS_STATIC == 0)
# and the hardware SampleLevel path (CLOUD_MIPS_STATIC != 0), a compile-time switch.
# The block hash above proves the two
# shaders match; these checks prove both branches exist and the old path stays guarded.
$samplerBlock = Get-NormalizedBlock -Text $skyText -Name 'samplers'
if ($null -ne $samplerBlock) {
    $sampleLevelCount = ([regex]::Matches($samplerBlock, '\.SampleLevel\(')).Count
    if ($sampleLevelCount -ne 3) {
        $failures.Add("doc 07 samplers block: expected 3 .SampleLevel( calls (base/detail/wisp), found $sampleLevelCount")
    }
    foreach ($needle in @(
        'if (CLOUD_MIPS_STATIC != 0)',
        'cloudBaseNoise.SampleLevel(',
        'cloudDetailNoise.SampleLevel(',
        'cloudWispNoise.SampleLevel(',
        'cloudBaseNoise[new int3(x0, y0, z0)]',
        'cloudDetailNoise[new int3(x0, y0, z0)]',
        'cloudWispNoise[new int3(x0, y0, z0)]',
        'x1 = (x0 + 1) & (CLOUD_BASE_SIZE - 1)'
    )) {
        if (-not $samplerBlock.Contains($needle)) {
            $failures.Add("doc 07 samplers block is missing '$needle' (CLOUD_MIPS_STATIC branch or old 8-load path missing)")
        }
    }
}

# No cloud-noise volume indexing may escape the parity-guarded samplers block.
$samplerBlockPattern = '(?s)// <cloud-parity:samplers>\r?\n.*?// </cloud-parity:samplers>'
$skyOutsideSamplers = [regex]::Replace($skyText, $samplerBlockPattern, '')
$lutsOutsideSamplers = [regex]::Replace($lutsText, $samplerBlockPattern, '')
foreach ($volumeAccess in @('cloudBaseNoise[', 'cloudDetailNoise[', 'cloudWispNoise[')) {
    if ($skyOutsideSamplers.Contains($volumeAccess)) { $failures.Add("SkyDetailShader indexes $volumeAccess outside the samplers block") }
    if ($lutsOutsideSamplers.Contains($volumeAccess)) { $failures.Add("AtmosphereLutsShader indexes $volumeAccess outside the samplers block") }
}
# Both shaders must compile the same static sampler mode.
$skyMips = [regex]::Match($skyText, 'private const int CLOUD_MIPS_STATIC = (\d+);').Groups[1].Value
$lutsMips = [regex]::Match($lutsText, 'private const int CLOUD_MIPS_STATIC = (\d+);').Groups[1].Value
if ($skyMips -ne $lutsMips -or ($skyMips -ne '0' -and $skyMips -ne '1')) {
    $failures.Add("CLOUD_MIPS_STATIC differs or invalid between shaders (sky=$skyMips, luts=$lutsMips)")
}

Compare-ParityBlock 'weather'
Compare-ParityBlock 'families'
Compare-ParityBlock 'light-tau'
Compare-ParityBlock 'light'
Compare-ParityBlock 'union'

# Shared CloudGenera policy calls that both shaders must make (single source of truth).
$requiredInBoth = @(
    'CloudGenera.Cdf(', 'CloudGenera.Cover(', 'CloudGenera.WindFrame(', 'CloudGenera.Footprint(',
    'CloudGenera.LodVisible(', 'CloudGenera.DetailHi(', 'CloudGenera.WispHi(',
    'CloudGenera.WispMix(', 'CloudGenera.DeckTypeCellMix(', 'CloudGenera.DeckBaseSoft(',
    'CloudGenera.DeckTypeTopSoft(', 'CloudGenera.LightConeTaps(', 'CloudGenera.DefaultSteps(',
    'CloudGenera.CloudSphereRange(', 'CloudGenera.WORLEY_MEAN',
    'CloudGenera.WISP_MEAN', 'CloudGenera.WISP_TILE', 'CloudGenera.CUMULUS_VERT_STRETCH',
    'CloudGenera.ErodeValue(', 'CloudGenera.DETAIL2_TILE_MUL', 'CloudGenera.CURL_FREQ', 'CloudGenera.DETAIL_CURL_WARP',
    'CloudGenera.DETAIL2_MIX', 'SampleCloudCurl(', 'cloudCurlNoise',
    'CloudGenera.WeatherStreetUV(', 'CloudGenera.WeatherCoverageMul(',
    'CloudGenera.SpeciesWeights(', 'CloudGenera.BlendShape(', 'CloudGenera.DeckTypeCellMix(',
    'CloudGenera.DeckTypeTopSoft(', 'CloudGenera.DECK_STREAK_STRETCH', 'CloudGenera.DECK_STREAK_CELL_SCALE',
    'CloudGenera.DeckWispMix(', 'CloudGenera.InsideCloudMaxSpan(',
   'CloudGenera.ShapeAmplitude(', 'CloudGenera.CumulusTopSlab(', 'CloudGenera.ErodeValueV2(', 'CloudGenera.DetailCurlFade(',
   'CloudGenera.AltocumulusTopSlab(', 'CloudGenera.ALTOCUMULUS_VERT_STRETCH',
   'CloudGenera.StratocumulusTopSlab(', 'CloudGenera.StratocumulusCellMix(',
   'CloudGenera.StratocumulusWispMix(', 'CloudGenera.STRATOCUMULUS_VERT_STRETCH',
   'CloudGenera.STRATOCUMULUS_BASE_SOFT', 'CloudGenera.STRATUS_BASE_SOFT',
   'CloudGenera.StratusTopSlab(', 'CloudGenera.StratusCellMix(',
   'CloudGenera.StratusWispMix(', 'CloudGenera.STRATUS_VERT_STRETCH',
   'CloudGenera.CirrusVolumeTopSlab(', 'CloudGenera.CirrusVolumeWispMix(',
   'CloudGenera.CIRRUS_VOLUME_VERT_STRETCH', 'CloudGenera.CIRRUS_VOLUME_BASE_SOFT',
   'CloudGenera.CIRRUS_VOLUME_SHEET_SCALE', 'CloudGenera.CIRRUS_VOLUME_STRAND_DRIFT',
   'CloudGenera.CIRRUS_VOLUME_FIBRE_BASE', 'CloudGenera.CIRRUS_VOLUME_FIBRE_GAIN',
   'CloudGenera.CumulonimbusTopSlab(', 'CloudGenera.CumulonimbusCapMask(',
   'CloudGenera.CumulonimbusUnion(',
   'CloudGenera.CUMULONIMBUS_VERT_STRETCH', 'CloudGenera.CUMULONIMBUS_BASE_SOFT',
   'CloudGenera.CUMULONIMBUS_CAP_SCALE', 'CloudGenera.CUMULONIMBUS_CAP_MASK_LOW',
   'CloudGenera.CUMULONIMBUS_CAP_COVERAGE_MUL',
   'PrepareCloudLayer(', 'CountActiveCloudLayers(', 'IntegrateCloudLayerUnion(',
   'CloudUnionSunTrans(', 'cloudLayerUnion', 'Pick4(',
   'CLOUD_MIPS_STATIC', 'private const int CLOUD_MIPS_STATIC = ',
   'cloudBaseNoise.SampleLevel(', 'cloudDetailNoise.SampleLevel(', 'cloudWispNoise.SampleLevel('
)
foreach ($symbol in $requiredInBoth) {
    if (-not $skyText.Contains($symbol)) { $failures.Add("SkyDetailShader is missing shared call/constant: $symbol") }
    if (-not $lutsText.Contains($symbol)) { $failures.Add("AtmosphereLutsShader is missing shared call/constant: $symbol") }
}

# Doc 03 light transport: both shaders must call the shared two-octave light helper and
# carry the debug legacy switch; no old inline phase lobes may survive.
$lightSymbols = @(
    'CloudGenera.CloudLightSource(', 'CloudGenera.CloudLightSourceLegacy(',
    'CloudGenera.LightErosionComp(',
    'CloudGenera.DETAIL_LIGHT_TAPS', 'CloudGenera.DETAIL_LIGHT_VIEW_KM', 'cloudLightLegacy',
    'CloudGenera.CloudHorizonFade(', 'CloudGenera.AmbientOcclusion(', 'cloudAo',
    'cloudShapeV2', 'cloudLayerUnion'
)
foreach ($symbol in $lightSymbols) {
    if (-not $skyText.Contains($symbol)) { $failures.Add("SkyDetailShader is missing doc-03 light symbol: $symbol") }
    if (-not $lutsText.Contains($symbol)) { $failures.Add("AtmosphereLutsShader is missing doc-03 light symbol: $symbol") }
}

# Old hard km fades and the old per-kind height gradient must be gone from both shaders.
foreach ($forbidden in @('detailFade', 'wispFade', 'CloudHeightGradient', 'phaseBroad', 'phaseMs')) {
    if ($skyText.Contains($forbidden)) { $failures.Add("SkyDetailShader still contains removed symbol: $forbidden") }
    if ($lutsText.Contains($forbidden)) { $failures.Add("AtmosphereLutsShader still contains removed symbol: $forbidden") }
}
if ($skyText.Contains('CloudHash')) { $failures.Add('SkyDetailShader still contains the dead CloudHash helper') }
if (-not $lutsText.Contains('CloudHash')) { $failures.Add('AtmosphereLutsShader lost CloudHash (the LUT jitter streams use it)') }

# The family block must dispatch through CloudGenera, not branch on kind itself.
$familyBlock = Get-NormalizedBlock -Text $skyText -Name 'families'
if ($null -ne $familyBlock -and $familyBlock.Contains('layer.kind ==')) {
    $failures.Add('families block branches on layer.kind; policy belongs in CloudGenera')
}
foreach ($fn in @('private float CumulusDensity(', 'private float DeckDensity(', 'private float CirrusDensity(', 'private float AltocumulusDensity(', 'private float StratocumulusDensity(', 'private float StratusDensity(', 'private float CirrusVolumeDensity(', 'private float CumulonimbusDensity(')) {
    if ($null -eq $familyBlock -or -not $familyBlock.Contains($fn)) {
        $failures.Add("families block is missing $fn")
    }
}

# CloudGenera must stay in the DivisionCompute shader dialect.
if ($generaText.Contains('static readonly')) { $failures.Add('CloudGenera.cs contains static readonly fields (translator allows const only)') }
if ($generaText.Contains('=>')) { $failures.Add('CloudGenera.cs contains an expression body or lambda; use block-bodied static methods') }
if ($generaText.Contains('SampleCloud')) { $failures.Add('CloudGenera.cs references a sampler; resources must stay in the shader structs') }
if ($generaText -match '(?m)^\s*(private|public|internal)\s+(?:static\s+)?(?:Texture|RWTexture|StructuredBuffer|Buffer|Sampler)') {
    $failures.Add('CloudGenera.cs declares a shader resource; helper classes must stay resource-free')
}
$requiredApi = @('Cdf', 'Cover', 'WindFrame', 'Footprint', 'LodWeight', 'LodVisible', 'DetailHi', 'WispHi',
    'Erode', 'WispMix', 'DeckCellMix', 'DeckBaseSoft', 'DeckTopSoft', 'LightConeTaps', 'DefaultSteps',
    'CloudPhase', 'CloudSphereRange', 'SpeciesWeights', 'BlendShape', 'DeckTypeCellMix', 'DeckTypeTopSoft',
    'CloudTwoOctaveMs', 'CloudPowder', 'CloudAmbient', 'CloudLightSource', 'CloudLightSourceLegacy',
    'LightErosionComp', 'DeckWispMix', 'ErodeValue', 'InsideCloudMaxSpan', 'AmbientOcclusion',
    'ShapeAmplitude', 'CumulusTopSlab', 'ErodeValueV2', 'DetailCurlFade', 'AltocumulusTopSlab',
    'StratocumulusTopSlab', 'StratocumulusCellMix', 'StratocumulusWispMix', 'StratusTopSlab',
    'StratusCellMix', 'StratusWispMix', 'CirrusVolumeTopSlab', 'CirrusVolumeWispMix',
    'CumulonimbusTopSlab', 'CumulonimbusCapMask', 'CumulonimbusUnion')
foreach ($api in $requiredApi) {
    if ($generaText -notmatch ('public static [^\r\n]*\b' + $api + '\s*\(')) {
        $failures.Add("CloudGenera.cs does not declare public static $api(...)")
    }
}
foreach ($constant in @('WORLEY_MEAN', 'PERLIN_MEAN', 'WISP_MEAN', 'LOD_SIGMA', 'STEP_FOOTPRINT', 'WISP_TILE', 'CUMULUS_VERT_STRETCH', 'DECK_STREAK_STRETCH', 'DECK_STREAK_CELL_SCALE', 'DECK_TYPE_CELL_AMOUNT', 'DECK_TYPE_TOP_SOFT_AMOUNT',
    'MS_FACTOR', 'MS_ECCENTRICITY', 'MS_ECCENTRICITY_SOFT', 'MS_LIGHT_GAIN', 'SOFT_MS_GAIN', 'SOFT_SUN_GAIN', 'SOFT_AMB_GAIN',
    'POWDER_DENSITY_SCALE', 'POWDER_SATURATE', 'POWDER_INTENSITY', 'LIGHT_EROSION_COMP', 'DETAIL_LIGHT_VIEW_KM',
    'DECK_WISP_DEFAULT', 'DETAIL2_TILE_MUL', 'DETAIL2_MIX', 'CURL_FREQ', 'DETAIL_CURL_WARP', 'VALUE_EROSION_GAMMA', 'VALUE_EROSION_GAIN',
    'INSIDE_CLOUD_SPAN_THICKNESS_MULTIPLE', 'INSIDE_CLOUD_MIN_SPAN_KM', 'INSIDE_CLOUD_SPAN_FADE_START',
    'AO_BASE', 'AO_HEIGHT_POW', 'AO_DENSITY_STRENGTH', 'AO_COOL_R', 'AO_COOL_G', 'AO_COOL_B')) {
    if ($generaText -notmatch ('public const float ' + $constant + '\b')) {
        $failures.Add("CloudGenera.cs does not declare public const float $constant")
    }
}
foreach ($constant in @('COVERAGE_TO_SHAPE', 'CUMULUS_TOP_LOW', 'CUMULUS_TOP_SOFT', 'VALUE_EROSION_GAMMA_V2', 'VALUE_EROSION_GAIN_V2', 'EROSION_COVERAGE_SCALE', 'EROSION_COVERAGE_WEIGHT', 'DETAIL_CURL_HEIGHT_FADE', 'ALTOCUMULUS_VERT_STRETCH', 'ALTOCUMULUS_TOP_LOW', 'ALTOCUMULUS_TOP_SOFT',
    'STRATOCUMULUS_VERT_STRETCH', 'STRATOCUMULUS_TOP_LOW', 'STRATOCUMULUS_TOP_SOFT', 'STRATOCUMULUS_BASE_SOFT', 'STRATOCUMULUS_CELL_MIX',
    'STRATUS_VERT_STRETCH', 'STRATUS_TOP_LOW', 'STRATUS_TOP_SOFT', 'STRATUS_BASE_SOFT', 'STRATUS_CELL_MIX', 'STRATUS_WISP_SCALE',
    'CIRRUS_VOLUME_VERT_STRETCH', 'CIRRUS_VOLUME_TOP_LOW', 'CIRRUS_VOLUME_TOP_SOFT', 'CIRRUS_VOLUME_BASE_SOFT',
    'CIRRUS_VOLUME_SHEET_SCALE', 'CIRRUS_VOLUME_STRAND_DRIFT', 'CIRRUS_VOLUME_FIBRE_BASE', 'CIRRUS_VOLUME_FIBRE_GAIN',
    'CUMULONIMBUS_VERT_STRETCH', 'CUMULONIMBUS_TOP_LOW', 'CUMULONIMBUS_TOP_SOFT', 'CUMULONIMBUS_TOP_CORE_LOW', 'CUMULONIMBUS_TOP_CORE_HIGH', 'CUMULONIMBUS_BASE_SOFT',
    'CUMULONIMBUS_CAP_SCALE', 'CUMULONIMBUS_CAP_TOP_LOW', 'CUMULONIMBUS_CAP_TOP_SOFT',
    'CUMULONIMBUS_CAP_MASK_LOW', 'CUMULONIMBUS_CAP_MASK_HIGH', 'CUMULONIMBUS_CAP_COVERAGE_MUL')) {
    if ($generaText -notmatch ('public const float ' + $constant + '\b')) {
        $failures.Add("CloudGenera.cs does not declare public const float $constant")
    }
}

if ($failures.Count -gt 0) {
    Write-Host "cloud-parity: FAILED ($($failures.Count) violation(s))"
    foreach ($f in $failures) { Write-Host ("  - " + $f) }
    exit 1
}
Write-Host 'cloud-parity: PASS (samplers + families + light-tau + light identical, shared CloudGenera policy in use, old fades gone)'
exit 0
