$ErrorActionPreference = "Stop"
$tests = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $tests
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "Missing .NET Framework 4.x x64 csc.exe: $csc" }
$bin = Join-Path $tests "bin"
New-Item -ItemType Directory -Path $bin -Force | Out-Null
$out = Join-Path $bin "PixCakeMemExport.Api.exe"
$manifest = Join-Path $bin "api.manifest"
$uiManifest = Join-Path $root "src\app.manifest"
$uiManifestText = [IO.File]::ReadAllText($uiManifest, [Text.Encoding]::UTF8)
if ($uiManifestText -notmatch 'level="requireAdministrator"') { throw "UI manifest no longer requests administrator; update the test API manifest derivation." }
$apiManifestText = $uiManifestText.Replace('level="requireAdministrator"', 'level="asInvoker"')
[IO.File]::WriteAllText($manifest, $apiManifestText, (New-Object Text.UTF8Encoding($false)))
$alpha = Join-Path $root "watermark_templates\generic_watermark_alpha_3000x4500.png"
$allSources = @(Get-ChildItem -LiteralPath (Join-Path $root "src") -Filter "*.cs" -File | Sort-Object Name | ForEach-Object { $_.FullName })
$uiFile = Join-Path $root "src\UserInterface.cs"
$apiSources = @($allSources | Where-Object { $_ -ne $uiFile })
$apiArgs = @("/nologo", "/target:exe", "/platform:x64", "/optimize+", "/codepage:65001", "/win32manifest:$manifest", "/out:$out", "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Numerics.dll", "/r:System.Web.dll", "/r:System.Web.Extensions.dll")
$apiArgs += "/resource:$alpha,PixCakeMemExport.watermark_alpha_3000x4500.png"
& $csc $apiArgs $apiSources
if ($LASTEXITCODE -ne 0) { throw "Test API compilation failed with exit code $LASTEXITCODE" }
& icacls $out /setintegritylevel Medium | Out-Null
Write-Host ("Test API built: " + $out)
