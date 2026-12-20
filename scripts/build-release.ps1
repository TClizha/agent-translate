param(
    [Parameter(Mandatory = $false)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version = "0.2.0",
    [switch]$SkipTests,
    [switch]$PortableOnly
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "src\TranslateApp\TranslateApp.csproj"
$testProj = Join-Path $repoRoot "tests\TranslateApp.Tests\TranslateApp.Tests.csproj"
$issPath = Join-Path $repoRoot "installer\AgentTranslate.iss"
$noticesPath = Join-Path $repoRoot "THIRD-PARTY-NOTICES.txt"
$licensesDir = Join-Path $repoRoot "licenses"

if (-not (Test-Path $noticesPath) -or -not (Test-Path $licensesDir)) {
    throw "Missing THIRD-PARTY-NOTICES.txt or licenses/ directory required for compliant binary redistribution."
}

$releaseDir = Join-Path $repoRoot "release"
$buildTmpDir = Join-Path $releaseDir "build-tmp"
$publishDir = Join-Path $buildTmpDir "publish-singlefile"
$portableStage = Join-Path $buildTmpDir "portable-stage"
$portableZip = Join-Path $releaseDir "AgentTranslate-v$Version-win-x64-portable.zip"
$setupExe = Join-Path $releaseDir "AgentTranslate-v$Version-win-x64-setup.exe"
$checksumPath = Join-Path $releaseDir "SHA256SUMS.txt"

Write-Host "=== AgentTranslate v$Version Release Builder ===" -ForegroundColor Cyan

if (-not $SkipTests) {
    Write-Host "[1/5] Running unit tests..." -ForegroundColor Yellow
    dotnet test $testProj -c Release
    if ($LASTEXITCODE -ne 0) { throw "Unit tests failed." }
}

Write-Host "[2/5] Checking transitive package vulnerabilities (JSON audit)..." -ForegroundColor Yellow
$vulnJsonRaw = dotnet list $csproj package --vulnerable --include-transitive --format json 2>&1 | Out-String
if ($LASTEXITCODE -ne 0) {
    Write-Host $vulnJsonRaw
    throw "NuGet vulnerability audit command failed (exit code $LASTEXITCODE)."
}
if ($vulnJsonRaw -match "NU190[0-9]") {
    Write-Host $vulnJsonRaw
    throw "NuGet vulnerability audit emitted NU190x warning/error (audit source unavailable or vulnerability detected)."
}
try {
    $vulnReport = $vulnJsonRaw | ConvertFrom-Json -ErrorAction Stop
} catch {
    Write-Host $vulnJsonRaw
    throw "Failed to parse JSON output from dotnet package vulnerability audit."
}
if ($null -eq $vulnReport.projects -or @($vulnReport.projects).Count -eq 0) {
    Write-Host $vulnJsonRaw
    throw "Unexpected empty project list in NuGet vulnerability audit JSON."
}
if ($vulnReport.problems -and @($vulnReport.problems).Count -gt 0) {
    Write-Host $vulnJsonRaw
    throw "NuGet vulnerability audit reported problems."
}
$foundVulns = @()
foreach ($proj in @($vulnReport.projects)) {
    if ($proj.problems -and @($proj.problems).Count -gt 0) {
        Write-Host $vulnJsonRaw
        throw "NuGet vulnerability audit reported project-level problems."
    }
    foreach ($fw in @($proj.frameworks)) {
        foreach ($pkg in (@($fw.topLevelPackages) + @($fw.transitivePackages))) {
            if ($pkg -and $pkg.vulnerabilities -and @($pkg.vulnerabilities).Count -gt 0) {
                $foundVulns += "$($pkg.id)@$($pkg.resolvedVersion)"
            }
        }
    }
}
if ($foundVulns.Count -gt 0) {
    Write-Host $vulnJsonRaw
    throw "Vulnerable NuGet package(s) detected: $($foundVulns -join ', '). Resolve before release."
}
Write-Host "  -> 0 vulnerable packages across all top-level and transitive dependencies." -ForegroundColor Green

# Only clean isolated build temp folder & target version output files (never delete user runtime folders inside release/)
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
if (Test-Path $buildTmpDir) { Remove-Item $buildTmpDir -Recurse -Force }
foreach ($oldFile in @($portableZip, $setupExe, $checksumPath)) {
    if (Test-Path $oldFile) { Remove-Item $oldFile -Force }
}
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

# Compute assembly version (major.minor.patch.0) from SemVer prefix
$baseSemVer = ($Version -split '-')[0]
$asmVersion = "$baseSemVer.0"

Write-Host "[3/5] Publishing self-contained win-x64 single-file binary (.NET 10 LTS)..." -ForegroundColor Yellow
dotnet publish $csproj -c Release -r win-x64 `
    --self-contained true `
    -p:Version=$Version `
    -p:AssemblyVersion=$asmVersion `
    -p:FileVersion=$asmVersion `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "[4/5] Packaging portable ZIP with third-party notices & licenses..." -ForegroundColor Yellow
New-Item -ItemType Directory -Force -Path $portableStage | Out-Null
Copy-Item (Join-Path $publishDir "AgentTranslate.exe") (Join-Path $portableStage "AgentTranslate.exe")
Set-Content -Path (Join-Path $portableStage "portable.flag") -Value "Portable mode enabled: settings and history are stored in ./data/" -Encoding UTF8
Copy-Item (Join-Path $repoRoot "LICENSE") (Join-Path $portableStage "LICENSE")
Copy-Item $noticesPath (Join-Path $portableStage "THIRD-PARTY-NOTICES.txt")
Copy-Item (Join-Path $repoRoot "README.md") (Join-Path $portableStage "README.md")
Copy-Item $licensesDir (Join-Path $portableStage "licenses") -Recurse

Compress-Archive -Path (Join-Path $portableStage "*") -DestinationPath $portableZip -CompressionLevel Optimal
Write-Host "  -> Created: $portableZip" -ForegroundColor Green

$expectedArtifacts = @($portableZip)

if (-not $PortableOnly) {
    Write-Host "[5/5] Building user-level Inno Setup installer..." -ForegroundColor Yellow
    $isccCandidates = @(
        (Get-Command "ISCC.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    ) | Where-Object { $_ -and (Test-Path $_) }

    $iscc = $isccCandidates | Select-Object -First 1
    if (-not $iscc) {
        throw "ISCC.exe (Inno Setup 6) not found. Install Inno Setup 6 or pass -PortableOnly explicitly."
    }

    & $iscc "/DAppVersion=$Version" "/DPublishDir=$publishDir" "/DOutputDir=$releaseDir" $issPath
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }
    if (-not (Test-Path $setupExe)) { throw "Expected installer was not produced: $setupExe" }
    Write-Host "  -> Created: $setupExe" -ForegroundColor Green
    $expectedArtifacts += $setupExe
} else {
    Write-Host "[5/5] Skipped Inno Setup installer (-PortableOnly specified)." -ForegroundColor Yellow
}

# Generate SHA256SUMS.txt strictly for this version's expected artifacts
$checksumLines = foreach ($f in $expectedArtifacts) {
    $item = Get-Item $f
    $hash = (Get-FileHash $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($item.Name)"
}
Set-Content -Path $checksumPath -Value $checksumLines -Encoding UTF8

# Clean temp staging directory after packaging completes
Remove-Item $buildTmpDir -Recurse -Force

Write-Host "`n=== Release Artifacts ===" -ForegroundColor Cyan
($expectedArtifacts + $checksumPath) | ForEach-Object { Get-Item $_ } |
    Format-Table Name, @{Label="SizeMB";Expression={[math]::Round($_.Length/1MB,2)}} -AutoSize
