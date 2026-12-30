$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$bin = Join-Path $tests "bin"
New-Item -ItemType Directory -Path $bin -Force | Out-Null
$out = Join-Path $bin "RegressionTests.exe"
$sources = @(
    (Join-Path $root "src\PixelImage.cs"),
    (Join-Path $root "src\MemoryReader.cs"),
    (Join-Path $root "src\RuntimeWatermarkHook.cs"),
    (Join-Path $root "src\AutoHookPolicy.cs"),
    (Join-Path $root "src\HookFeedbackTracker.cs"),
    (Join-Path $root "src\ImageScanner.cs"),
    (Join-Path $root "src\LivePreviewMatcher.cs"),
    (Join-Path $tests "RegressionTests.cs")
)
& $csc /nologo /target:exe /platform:x64 /optimize+ /warn:4 /codepage:65001 /out:"$out" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Numerics.dll $sources
if ($LASTEXITCODE -ne 0) { throw "Regression test compilation failed." }
& icacls $out /setintegritylevel Medium | Out-Null
& $out
if ($LASTEXITCODE -ne 0) { throw "Regression tests failed." }
