$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "Missing .NET Framework 4.x x64 csc.exe: $csc" }
$bin = Join-Path $tests "bin"
New-Item -ItemType Directory -Path $bin -Force | Out-Null
$out = Join-Path $bin "PixCakeMemExport.Api.exe"
$hookOut = Join-Path $bin "PixCakeRuntimeHook.exe"
$hookWasRunning = @(Get-Process -Name "PixCakeRuntimeHook" -ErrorAction SilentlyContinue).Count -gt 0
if ($hookWasRunning) {
    $runningHelper = Get-Process -Name "PixCakeRuntimeHook" -ErrorAction SilentlyContinue | Select-Object -First 1
    $runningPath = $null
    try { $runningPath = $runningHelper.Path } catch { }
    if ($runningPath -and (Test-Path -LiteralPath $runningPath)) { & $runningPath uninstall | Out-Host }
}
$manifest = Join-Path $bin "api.manifest"
$uiManifest = Join-Path $root "src\app.manifest"
$uiManifestText = [IO.File]::ReadAllText($uiManifest, [Text.Encoding]::UTF8)
$apiManifestText = $uiManifestText -replace 'requestedExecutionLevel[^>]*level="[^"]+"', 'requestedExecutionLevel level="asInvoker"'
if ($apiManifestText -notmatch 'level="asInvoker"') { throw "Could not derive an asInvoker test API manifest from the UI manifest." }
[IO.File]::WriteAllText($manifest, $apiManifestText, (New-Object Text.UTF8Encoding($false)))
$alpha = Join-Path $root "watermark_templates\generic_watermark_alpha_3000x4500.png"
$gridAlpha = Join-Path $root "watermark_templates\generic_watermark_alpha_grid_3000x4500.png"
$allSources = @(Get-ChildItem -LiteralPath (Join-Path $root "src") -Filter "*.cs" -File | Sort-Object Name | ForEach-Object { $_.FullName })
$uiFile = Join-Path $root "src\UserInterface.cs"
$hookProgram = Join-Path $root "src\RuntimeHookMain.cs"
$apiSources = @($allSources | Where-Object { $_ -ne $uiFile -and $_ -ne $hookProgram })
$apiArgs = @("/nologo", "/target:exe", "/platform:x64", "/optimize+", "/codepage:65001", "/win32manifest:$manifest", "/out:$out", "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Numerics.dll", "/r:System.Web.dll", "/r:System.Web.Extensions.dll")
$apiArgs += "/resource:$alpha,PixCakeMemExport.watermark_alpha_3000x4500.png"
$apiArgs += "/resource:$gridAlpha,PixCakeMemExport.watermark_alpha_grid_3000x4500.png"
& $csc $apiArgs $apiSources
if ($LASTEXITCODE -ne 0) { throw "Test API compilation failed with exit code $LASTEXITCODE" }
& icacls $out /setintegritylevel Medium | Out-Null
$hookSources = @((Join-Path $root "src\RuntimeWatermarkHook.cs"), (Join-Path $root "src\RuntimeHookMain.cs"), (Join-Path $root "src\MemoryReader.cs"))
$hookArgs = @("/nologo", "/target:exe", "/platform:x64", "/optimize+", "/codepage:65001", "/out:$hookOut", "/r:System.dll", "/r:System.Core.dll")
& $csc $hookArgs $hookSources
if ($LASTEXITCODE -ne 0) { throw "Test hook helper compilation failed with exit code $LASTEXITCODE" }
& icacls $hookOut /setintegritylevel Medium | Out-Null
Write-Host ("Test API built: " + $out)
Write-Host ("Test hook helper built: " + $hookOut)
if ($hookWasRunning) {
    Start-Process -FilePath $hookOut -ArgumentList "--background" -WindowStyle Hidden | Out-Null
    Write-Host "Restarted test hook helper: $hookOut"
}
