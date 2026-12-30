param(
    [string]$Version = "",
    [string]$Message = "",
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [switch]$SkipPush
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root

if (-not $SkipBuild -and @(Get-Process -Name "PixCakeMemExport" -ErrorAction SilentlyContinue).Count -gt 0) {
    throw "PixCakeMemExport.exe 正在运行。请先关闭界面，再执行 release.ps1。"
}

function Read-Utf8([string]$path) { return [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) }
function Write-Utf8([string]$path, [string]$text) { [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false))) }
function Replace-Version([string]$relPath, [string]$old, [string]$new, [int]$minCount = 1) {
    $path = Join-Path $root $relPath
    $text = Read-Utf8 $path
    $count = ([regex]::Matches($text, [regex]::Escape($old))).Count
    if ($count -lt $minCount) { throw "版本替换失败：$relPath 中只找到 $count 处 '$old'（至少需要 $minCount 处）。" }
    if ($count -gt 0) {
        Write-Utf8 $path ($text.Replace($old, $new))
        Write-Host ("  {0}: {1} 处" -f $relPath, $count)
    }
}

$uiPath = Join-Path $root "src\UserInterface.cs"
$uiText = Read-Utf8 $uiPath
$match = [regex]::Match($uiText, 'AssemblyVersion\("(\d+)\.(\d+)\.(\d+)\.(\d+)"\)')
if (-not $match.Success) { throw "无法从 src\UserInterface.cs 读取 AssemblyVersion。" }
$oldMajor = [int]$match.Groups[1].Value
$oldMinor = [int]$match.Groups[2].Value
$oldPatch = [int]$match.Groups[3].Value
$oldBuild = [int]$match.Groups[4].Value
$oldFull = "$oldMajor.$oldMinor.$oldPatch.$oldBuild"
$oldShort = "$oldMajor.$oldMinor.$oldPatch"

if ($Version) {
    $parts = $Version.Trim().TrimStart('v', 'V') -split '\.'
    if ($parts.Count -eq 3) { $parts += '0' }
    if ($parts.Count -ne 4) { throw "版本号格式应为 x.y.z 或 x.y.z.w：$Version" }
    $parsed = @()
    foreach ($part in $parts) {
        $number = 0
        if (-not [int]::TryParse($part, [ref]$number) -or $number -lt 0) { throw "版本号包含无效数字：$part" }
        $parsed += $number
    }
    $newMajor = $parsed[0]; $newMinor = $parsed[1]; $newPatch = $parsed[2]; $newBuild = $parsed[3]
} else {
    $newMajor = $oldMajor; $newMinor = $oldMinor; $newPatch = $oldPatch + 1; $newBuild = 0
}
$newFull = "$newMajor.$newMinor.$newPatch.$newBuild"
$newShort = "$newMajor.$newMinor.$newPatch"
if ($newFull -eq $oldFull) { throw "版本号没有变化：$newFull" }
if (($newMajor * 1000000 + $newMinor * 1000 + $newPatch) -lt ($oldMajor * 1000000 + $oldMinor * 1000 + $oldPatch)) { throw "新版本 $newFull 低于当前版本 $oldFull。" }

Write-Host "版本：$oldFull -> $newFull"
Replace-Version "src\UserInterface.cs" ('AssemblyVersion("' + $oldFull + '")') ('AssemblyVersion("' + $newFull + '")')
Replace-Version "src\UserInterface.cs" ('AssemblyFileVersion("' + $oldFull + '")') ('AssemblyFileVersion("' + $newFull + '")')
Replace-Version "src\Program.cs" ('AssemblyVersion("' + $oldFull + '")') ('AssemblyVersion("' + $newFull + '")')
Replace-Version "src\Program.cs" ('AssemblyFileVersion("' + $oldFull + '")') ('AssemblyFileVersion("' + $newFull + '")')
Replace-Version "src\RuntimeHookMain.cs" ('AssemblyVersion("' + $oldFull + '")') ('AssemblyVersion("' + $newFull + '")')
Replace-Version "src\RuntimeHookMain.cs" ('AssemblyFileVersion("' + $oldFull + '")') ('AssemblyFileVersion("' + $newFull + '")')
Replace-Version "src\Program.cs" ('PixCakeMemExport API ' + $oldShort) ('PixCakeMemExport API ' + $newShort) 3
Replace-Version "src\ApiServer.cs" ('data["version"] = "' + $oldShort + '"') ('data["version"] = "' + $newShort + '"') 2
Replace-Version "src\app.manifest" ('version="' + $oldFull + '"') ('version="' + $newFull + '"')
Replace-Version "tests\test_api.py" ('== ' + [char]39 + $oldShort + [char]39) ('== ' + [char]39 + $newShort + [char]39)
Replace-Version "README.md" ('PixCake 无水印图片提取 v' + $oldFull) ('PixCake 无水印图片提取 v' + $newFull)
Replace-Version "README.md" ('健康检查（' + $oldShort + '）') ('健康检查（' + $newShort + '）')
Replace-Version "README.md" ('- UI：`PixCakeMemExport.exe` ' + $oldFull) ('- UI：`PixCakeMemExport.exe` ' + $newFull)
Replace-Version "README.md" ('- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` ' + $oldFull) ('- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` ' + $newFull)
Replace-Version "README.md" ('- Hook：`PixCakeRuntimeHook.exe` ' + $oldFull) ('- Hook：`PixCakeRuntimeHook.exe` ' + $newFull)

$leftovers = @()
foreach ($rel in @("src", "tests")) {
    Get-ChildItem -LiteralPath (Join-Path $root $rel) -Recurse -File | Where-Object { $_.Extension -in @('.cs', '.py', '.ps1', '.manifest') -and $_.FullName -notmatch '[\\/](bin|out|obj)[\\/]' } | ForEach-Object {
        $content = Read-Utf8 $_.FullName
        if ($content.Contains($oldFull) -or $content.Contains($oldShort)) { $leftovers += $_.FullName.Substring($root.Length + 1) }
    }
}
if ($leftovers.Count -gt 0) { throw ("仍有文件引用旧版本号，已停止发布：" + ($leftovers -join ', ')) }

if (-not $SkipBuild) {
    Write-Host "构建 UI..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "build.ps1")
    if ($LASTEXITCODE -ne 0) { throw "构建失败，未提交。" }
}
if (-not $SkipTests) {
    Write-Host "运行核心测试..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root "tests\run_core_tests.ps1")
    if ($LASTEXITCODE -ne 0) { throw "核心测试失败，未提交。" }
}

& git add -A
if ($LASTEXITCODE -ne 0) { throw "git add 失败。" }
$staged = @(& git diff --cached --name-only)
if ($staged.Count -eq 0) { Write-Host "没有可提交的改动。"; exit 0 }
if (-not $Message) { $Message = "Release v$newFull" }
& git commit -m ("$Message (v$newFull)")
if ($LASTEXITCODE -ne 0) { throw "git commit 失败。" }
if (-not $SkipPush) {
    $env:GIT_TERMINAL_PROMPT = "0"
    & git push origin HEAD
    if ($LASTEXITCODE -ne 0) { throw "git push 失败；提交已保留在本地，请检查 GitHub 认证与网络后重试。" }
    Write-Host "已推送 GitHub：$newFull"
}
