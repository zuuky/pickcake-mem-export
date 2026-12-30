# 仓库改动规则

- 每次修改（代码、资源或文档）完成后，必须自动更新版本号，并提交、推送到 GitHub 的 `main` 分支。
- 发布统一使用 `release.ps1`，不要手改单个版本引用：

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\release.ps1 -Message "本轮改动摘要"
  ```

- `release.ps1` 默认把修订号加一（例如 `3.2.1.0` → `3.2.2.0`），同步 `src/UserInterface.cs`、`src/Program.cs`、`src/ApiServer.cs`、`src/app.manifest`、`tests/api_regression.py` 和 README 中的当前版本引用；随后重新构建 UI、运行核心测试和实机 Hook 门禁（有运行中的 PixCake 时强制执行），并执行 `git add -A`、`git commit`、`git push origin HEAD`。任一构建/测试/门禁失败会停止，不提交。
- 版本号唯一来源是 `src/UserInterface.cs` 中的 `AssemblyVersion`。可用 `-Version 3.3.0.0` 指定版本。
- 运行 `release.ps1` 前先关闭正在运行的 `PixCakeMemExport.exe`（脚本会检查并拒绝继续）。
- 有 PixCake 运行时，提交前应运行包含实机 Hook 门禁的完整回归。API 默认关闭；仅当显式传入 `-IncludeApi` 且提供当前原图时，才编译/运行可选 API 回归：

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\run_full_regression.ps1

  # 可选 API 回归（默认不构建/不启动）
  $env:PIXCAKE_TEST_ORIGINAL = 'C:\path\to\original.jpg'
  powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\run_full_regression.ps1 -IncludeApi
  ```

- 不要提交 `_diag*`、`_test*`、`tests/bin`、`导出结果` 等临时或本地输出；`.gitignore` 已忽略它们。
