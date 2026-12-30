$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$bin = Join-Path $tests "bin"
New-Item -ItemType Directory -Path $bin -Force | Out-Null
$out = Join-Path $bin "CoreTests.exe"
$sources = @((Join-Path $root "src\PixelImage.cs"), (Join-Path $root "src\WatermarkCleaner.cs"), (Join-Path $root "src\UniversalWatermarkFallback.cs"), (Join-Path $root "src\MemoryReader.cs"), (Join-Path $root "src\RuntimeWatermarkHook.cs"), (Join-Path $root "src\ImageScanner.cs"), (Join-Path $tests "CoreTests.cs"))
$alpha = Join-Path $root "watermark_templates\generic_watermark_alpha_3000x4500.png"
$gridAlpha = Join-Path $root "watermark_templates\generic_watermark_alpha_grid_3000x4500.png"
$resource = "$alpha,PixCakeMemExport.watermark_alpha_3000x4500.png"
$gridResource = "$gridAlpha,PixCakeMemExport.watermark_alpha_grid_3000x4500.png"
& $csc /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /out:"$out" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Numerics.dll "/resource:$resource" "/resource:$gridResource" $sources
if ($LASTEXITCODE -ne 0) { throw "Core test compilation failed." }
& icacls $out /setintegritylevel Medium | Out-Null
& $out $alpha $gridAlpha
if ($LASTEXITCODE -ne 0) { throw "Core tests failed." }
