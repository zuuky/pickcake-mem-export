$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "未找到 .NET Framework 4.x 的 csc.exe：$csc" }
$sources = @("NativeMemory.cs","ImageModel.cs","PixCakeMeta.cs","AutoScanner.cs","ScreenReference.cs","OriginalReference.cs","ExportService.cs","MainForm.cs","MainForm.Logic.cs","Program.cs") | ForEach-Object { Join-Path $here $_ }
$sources += (Join-Path (Split-Path -Parent $here) "watermark_remover\GenericWatermarkRemover.cs")
$mask = Join-Path (Split-Path -Parent $here) "watermark_templates\generic_dark_watermark_mask_2000x3000.png"
$resource = $mask + ",PixCakeMemExport.watermark_mask_2000x3000.png"
$mask2 = Join-Path (Split-Path -Parent $here) "watermark_templates\generic_dark_watermark_mask_2160x2880.png"
$resource2 = $mask2 + ",PixCakeMemExport.watermark_mask_2160x2880.png"
$alpha = Join-Path (Split-Path -Parent $here) "watermark_templates\generic_watermark_alpha_2000x3000.png"
$resource3 = $alpha + ",PixCakeMemExport.watermark_alpha_2000x3000.png"
$out = Join-Path (Split-Path -Parent $here) "PixCakeMemExport.exe"
$resourceArgs = @("/resource:$resource", "/resource:$resource2", "/resource:$resource3")
$cacheDir = Join-Path (Split-Path -Parent $here) "watermark_templates"
Get-ChildItem -LiteralPath $cacheDir -File | Where-Object { $_.Name -match '^[0-9a-f]{64}_[0-9]+x[0-9]+\.png$' } | ForEach-Object { $resourceArgs += ("/resource:" + $_.FullName + ",PixCakeMemExport.cached_" + $_.Name) }
& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /win32manifest:"$here\app.manifest" /win32icon:"$here\app.ico" /out:$out /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Numerics.dll $resourceArgs $sources
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
# Work directories managed by sandboxed tools may inherit a Low integrity label.
# Set Medium so the exported exe can run normally and read the PixCake process.
& icacls $out /setintegritylevel Medium | Out-Null
$exe = Get-Item -LiteralPath $out
Write-Host ("已生成：" + $exe.FullName)
Write-Host ("大小：" + $exe.Length + " 字节，SHA256：" + (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash)