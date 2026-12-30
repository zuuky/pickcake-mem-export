$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$hookOut = Join-Path $root "PixCakeRuntimeHook.exe"
$hookWasRunning = @(Get-Process -Name "PixCakeRuntimeHook" -ErrorAction SilentlyContinue).Count -gt 0
if ($hookWasRunning -and (Test-Path -LiteralPath $hookOut)) {
    # A running helper locks its exe. Stop it and restore the entry byte first;
    # the freshly built helper is started again after compilation.
    & $hookOut uninstall | Out-Host
}
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "Missing .NET Framework 4.x x64 csc.exe: $csc" }
$manifest = Join-Path $root "src\app.manifest"
$alpha = Join-Path $root "watermark_templates\generic_watermark_alpha_3000x4500.png"
if (-not (Test-Path -LiteralPath $alpha)) { throw "Missing universal alpha template: $alpha" }
$gridAlpha = Join-Path $root "watermark_templates\generic_watermark_alpha_grid_3000x4500.png"
if (-not (Test-Path -LiteralPath $gridAlpha)) { throw "Missing warm grid alpha template: $gridAlpha" }
$resources = @("$alpha,PixCakeMemExport.watermark_alpha_3000x4500.png", "$gridAlpha,PixCakeMemExport.watermark_alpha_grid_3000x4500.png")
$allSources = @(Get-ChildItem -LiteralPath (Join-Path $root "src") -Filter "*.cs" -File | Sort-Object Name | ForEach-Object { $_.FullName })
$apiProgram = Join-Path $root "src\Program.cs"
$apiServer = Join-Path $root "src\ApiServer.cs"
$hookProgram = Join-Path $root "src\RuntimeHookMain.cs"
$uiSources = @($allSources | Where-Object { $_ -ne $apiProgram -and $_ -ne $apiServer -and $_ -ne $hookProgram })

# End-user UI (WinForms) only. The optional local HTTP API is not built by default.
$uiOut = Join-Path $root "PixCakeMemExport.exe"
$uiArgs = @("/nologo", "/target:winexe", "/platform:x64", "/optimize+", "/codepage:65001", "/win32manifest:$manifest", "/out:$uiOut", "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll", "/r:System.Numerics.dll")
foreach ($resource in $resources) { $uiArgs += "/resource:$resource" }
& $csc $uiArgs $uiSources
if ($LASTEXITCODE -ne 0) { throw "UI compilation failed with exit code $LASTEXITCODE" }
& icacls $uiOut /setintegritylevel Medium | Out-Null

# Standalone signature-located native preview-watermark hook helper. It has its
# own entry point and intentionally does not pull in the WinForms/UI code.
$hookSources = @((Join-Path $root "src\RuntimeWatermarkHook.cs"), (Join-Path $root "src\RuntimeHookMain.cs"), (Join-Path $root "src\MemoryReader.cs"))
$hookArgs = @("/nologo", "/target:exe", "/platform:x64", "/optimize+", "/codepage:65001", "/out:$hookOut", "/r:System.dll", "/r:System.Core.dll")
& $csc $hookArgs $hookSources
if ($LASTEXITCODE -ne 0) { throw "Hook helper compilation failed with exit code $LASTEXITCODE" }
& icacls $hookOut /setintegritylevel Medium | Out-Null

$exe = Get-Item -LiteralPath $uiOut
Write-Host ("Built: " + $exe.FullName)
Write-Host ("Bytes: " + $exe.Length)
Write-Host ("SHA256: " + (Get-FileHash -LiteralPath $uiOut -Algorithm SHA256).Hash)
$helper = Get-Item -LiteralPath $hookOut
Write-Host ("Built: " + $helper.FullName)
Write-Host ("Bytes: " + $helper.Length)
Write-Host ("SHA256: " + (Get-FileHash -LiteralPath $hookOut -Algorithm SHA256).Hash)
if ($hookWasRunning) {
    Start-Process -FilePath $hookOut -ArgumentList "--background" -WindowStyle Hidden | Out-Null
    Write-Host "Restarted: PixCakeRuntimeHook.exe --background"
}
