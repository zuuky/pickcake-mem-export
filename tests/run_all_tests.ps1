param(
    [string]$OriginalPath = $env:PIXCAKE_TEST_ORIGINAL,
    [switch]$SkipLive
)
$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests

Write-Host "=== build ==="
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "build.ps1")
if ($LASTEXITCODE -ne 0) { throw "Build failed." }
Write-Host "=== core tests ==="
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tests "run_core_tests.ps1")
if ($LASTEXITCODE -ne 0) { throw "Core tests failed." }
if (-not $SkipLive) {
    if ([string]::IsNullOrWhiteSpace($OriginalPath)) {
        Write-Host "Live API test skipped: pass -OriginalPath or set PIXCAKE_TEST_ORIGINAL."
    } else {
        Write-Host "=== live API tests ==="
        Write-Host "=== compile isolated live-test API ==="
        & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tests "build_api_for_tests.ps1")
        if ($LASTEXITCODE -ne 0) { throw "Test API build failed." }
        $env:PYTHONIOENCODING = "utf-8"
        & python -X utf8 (Join-Path $tests "test_api.py") --spawn --exe (Join-Path $tests "bin\PixCakeMemExport.Api.exe") --templates (Join-Path $root "watermark_templates") --original $OriginalPath
        if ($LASTEXITCODE -ne 0) { throw "Live API tests failed." }
    }
}
Write-Host "All requested tests passed."