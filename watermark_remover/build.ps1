$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$shared = Join-Path $root "builder"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "未找到 .NET Framework 4.x 的 csc.exe：$csc" }
$sources = @(
  (Join-Path $here "DewatermarkProgram.cs"),
  (Join-Path $here "DewatermarkEngine.cs"),
  (Join-Path $here "DewatermarkForm.cs"),
  (Join-Path $here "GenericWatermarkRemover.cs"),
  (Join-Path $shared "NativeMemory.cs"),
  (Join-Path $shared "ImageModel.cs"),
  (Join-Path $shared "PixCakeMeta.cs"),
  (Join-Path $shared "AutoScanner.cs"),
  (Join-Path $shared "ScreenReference.cs"),
  (Join-Path $shared "OriginalReference.cs")
)
$out = Join-Path $root "PixCakeDewatermark.exe"
$mask = Join-Path $root "watermark_templates\generic_dark_watermark_mask_2000x3000.png"
$resource = $mask + ",PixCakeMemExport.watermark_mask_2000x3000.png"
$mask2 = Join-Path $root "watermark_templates\generic_dark_watermark_mask_2160x2880.png"
$resource2 = $mask2 + ",PixCakeMemExport.watermark_mask_2160x2880.png"
$alpha = Join-Path $root "watermark_templates\generic_watermark_alpha_2000x3000.png"
$resource3 = $alpha + ",PixCakeMemExport.watermark_alpha_2000x3000.png"
& $csc /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /out:$out /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Numerics.dll "/resource:$resource" "/resource:$resource2" "/resource:$resource3" $sources
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
& icacls $out /setintegritylevel Medium | Out-Null
$exe = Get-Item -LiteralPath $out
Write-Host ("已生成：" + $exe.FullName)
Write-Host ("大小：" + $exe.Length + " 字节，SHA256：" + (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash)
