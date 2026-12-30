$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests
if (@(Get-Process -Name "pixcake" -ErrorAction SilentlyContinue).Count -eq 0) {
    Write-Host "Live hook gate skipped: no running pixcake.exe."
    exit 0
}
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "Missing .NET Framework 4.x x64 csc.exe: $csc" }
$bin = Join-Path $tests "bin"
New-Item -ItemType Directory -Path $bin -Force | Out-Null
$out = Join-Path $bin "LiveHookGate.exe"
$sources = @(
    (Join-Path $root "src\MemoryReader.cs"),
    (Join-Path $root "src\RuntimeWatermarkHook.cs"),
    (Join-Path $tests "LiveHookGate.cs")
)
& $csc /nologo /target:exe /platform:x64 /optimize+ /warn:4 /codepage:65001 /out:"$out" /r:System.dll /r:System.Core.dll $sources
if ($LASTEXITCODE -ne 0) { throw "Live hook gate compilation failed." }
& icacls $out /setintegritylevel Medium | Out-Null
& $out --force-scan
if ($LASTEXITCODE -ne 0) { throw "Live hook gate failed." }