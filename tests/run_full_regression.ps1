param(
    [string]$OriginalPath = $env:PIXCAKE_TEST_ORIGINAL,
    [switch]$SkipLive
)
$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests

Write-Host "=== build UI ==="
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "build.ps1")
if ($LASTEXITCODE -ne 0) { throw "UI build failed." }

Write-Host "=== unit regression ==="
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tests "unit_regression.ps1")
if ($LASTEXITCODE -ne 0) { throw "Unit regression failed." }

if (-not $SkipLive) {
    if ([string]::IsNullOrWhiteSpace($OriginalPath)) {
        Write-Host "Live regression skipped: pass -OriginalPath or set PIXCAKE_TEST_ORIGINAL."
    } else {
        Write-Host "=== live API regression ==="
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tests "build_test_api.ps1")
        if ($LASTEXITCODE -ne 0) { throw "Test API build failed." }
        $env:PYTHONIOENCODING = "utf-8"
        & python -X utf8 (Join-Path $tests "api_regression.py") --spawn --exe (Join-Path $tests "bin\PixCakeMemExport.Api.exe") --original $OriginalPath
        if ($LASTEXITCODE -ne 0) { throw "Live API regression failed." }
    }
}
Write-Host "All requested regression tests passed."