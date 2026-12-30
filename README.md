# PixCakeMemExport

Windows 本地图片提取工具：读取正在运行的 **PixCake（像素蛋糕）** 主进程内存，从预览/编辑缓存中取出当前编辑后的最新图片，并保存为无损 PNG。

当前主路径不再对内存图片做程序侧去水印：工具通过一个独立的小程序 `PixCakeRuntimeHook.exe`，在运行时替换 PixCake 原生预览水印函数 `GLFilterWaterMark::Blend` 的入口，跳过水印绘制。内存里的编辑预览因此直接是干净的，提取时只做匹配、完整性筛选和保存。

> 验证范围：本机 **PixCake 10.0.5.0（10.0.5-199）**。不升级 PixCake、不改安装目录文件；Hook 只在当前进程内把一个入口字节从 `0x55` 改为 `0xC3`，可即时恢复。

## 当前版本

- UI：`PixCakeMemExport.exe` 3.2.6.0
- Hook：`PixCakeRuntimeHook.exe` 3.2.6.0
- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` 3.2.6.0

界面标题为 `PixCake 无水印图片提取 v3.2.6.0`。

## 快速开始

```powershell
# 编译 UI 和 Hook 自动守护
.\build.ps1

# 打开界面
.\PixCakeMemExport.exe
```

界面启动时会自动在后台拉起 `PixCakeRuntimeHook.exe --background`。状态区第一行应显示类似：

```text
Hook：已生效（PID 40468 · PixCake 10,0,5,0）｜自动守护运行中
```

随后选择/拖入 PixCake 当前照片对应的原图，点击「内存扫描」或「开始监控」。当 Hook 已生效时，结果详情显示：

```text
水印：无（Hook 已生效）｜方式：PixCake 原生预览 Hook
```

并直接保存得到最新完整编辑帧，不再调用 A/D/C 反算、水印模板或盲去水印。

如果 PixCake 中当前图片的预览在 Hook 生效**之前**就已经渲染并缓存带水印，可切换一下图片再切回来，或重新做一次很小的编辑来重新生成预览。

## 独立运行 Hook

也可以不打开 UI，直接单独使用 Hook 程序：

```powershell
# 启动自动守护（推荐）：立即应用 Hook，并持续监视后续启动的 PixCake
.\PixCakeRuntimeHook.exe

# 只对当前 PixCake 应用一次，然后退出
.\PixCakeRuntimeHook.exe install

# 查看自动守护以及每个 PixCake 的 Hook 状态
.\PixCakeRuntimeHook.exe status

# 停止自动守护并恢复 Blend 原始入口字节
.\PixCakeRuntimeHook.exe uninstall
```

`PixCakeRuntimeHook.exe --background` 与无参数自动守护相同，但不打印控制台日志，供主界面/API 自动启动。

自动守护在 PixCake 重启后会重新 Hook。关闭控制台窗口本身不会恢复入口；需要恢复时运行 `uninstall`。

### Hook 的实现

- 目标函数是 `GLFilterWaterMark::Blend`，只负责把水印纹理叠加到当前帧；它在当前版本中的两个直接调用点都不使用返回值。
- Hook 只把函数入口首字节由 `0x55`（`push rbp`）改成 `0xC3`（`ret`），因此调用时直接返回，不执行任何水印绘制。
- 函数通过 **28 字节入口特征码**在当前进程的主模块内存中定位；定位器同时接受原始首字节 `0x55` 和已 Hook 的 `0xC3`，所以新的守护进程能够接管已有 Hook。
- 不依赖 PID、安装目录、映像加载基址或固定绝对地址；换一台电脑、换安装路径或启用 ASLR 后仍按特征码定位。
- 只修改运行中的主 `pixcake.exe` 进程，不改磁盘文件；`pix-worker.exe` 不在此 Hook 的目标内。
- 当前只验证了带有该 28 字节特征码的 PixCake 10.0.5.x。其它版本若二进制特征不同，Hook 会报告“未支持”并保留旧的程序内去水印回退路径，而不会盲写未知函数。
- 设置环境变量 `PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN=1` 可以跳过已知 RVA 快路径，强制对整块主模块做完整特征扫描，用于验证不同构建的定位。

## 界面操作

1. 打开 `PixCakeMemExport.exe`；程序启动时默认尝试提权。取消 UAC、提权失败或加 `--no-elevate` 时，仍以当前权限继续运行。
2. 查看状态区第一行的 `Hook：` 状态。它由自动守护和当前所有 `pixcake.exe` 进程的入口字节实时汇总。
3. 选择或拖入要提取的原始图片。切换原图会停止旧会话，但不会自动开始扫描。
4. 点击「内存扫描」执行一次并发扫描；点击「开始监控」创建后台循环会话。
5. Hook 生效时，结果为最新完整编辑帧，直接显示在右侧；点击「保存 PNG...」保存。
6. 「备用去水印」是旧版/兼容回退功能，仅在 Hook 不可用时要处理当前原图时使用；它不参与 Hook 生效时的内存提取。
7. 底部状态区显示原图信息、Hook 状态、结果尺寸、水印状态、匹配方式和原图误差；「导出日志」可保存 UTF-8 排查日志。

界面参数：

- **匹配阈值 %**：原图签名误差上限，默认 15.0。工具仍会自动检测合理的高阈值近失候选，但上限限制在 15%。
- **扫描间隔 ms**：仅监控模式使用，默认 1500。
- `--no-elevate`：不尝试自动提权。
- `--no-hook`：不自动启动 Hook 守护（诊断或兼容回退用）。

## 内存扫描在 Hook 生效时如何选图

1. 仍按原图签名、接缝质量并行检索所有受支持的像素布局（RGB24、RGBA32、BGRA32、RGBX32、BGRX32、ARGB32）。
2. 同一张图可能有多个历史快照和渲染中间帧。先去掉与当前原图几乎完全相同的未编辑缓存（原图误差 < 0.5%），再过滤整帧完整性检查不合格的撕裂/未完成帧。
3. 在剩余完整编辑帧中，选取**最高缓冲地址**的版本作为当前分配的最新编辑帧，直接输出；不再读取或清理水印，也不使用 D 参考图或静态 alpha 模板。
4. 结果元数据为 `watermarkRemoved=false`、`watermarkSource=hook`，会话快照新增 `hookActive=true`。

Hook 未生效（例如不支持的版本、守护未启动、进程访问被拒绝或 `--no-hook`）时，会话会自动回退到旧版 A/D/C 与模板反算路径，并保留原有「备用去水印」手动处理。

## 可选 HTTP API

当前 `build.ps1` 只编译 UI 和 Hook。API 源码仍在 `src/`，并由测试脚本临时编译：

```powershell
powershell -File .\tests\build_api_for_tests.ps1
.\tests\bin\PixCakeMemExport.Api.exe --listen http://127.0.0.1:5187/
```

API 启动时同样会自动启动 Hook 自动守护；`--no-hook` 可关闭。

常用接口：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/health` | 健康检查（3.2.6） |
| GET | `/` | 列出接口 |
| GET | `/v1/sessions` | 列出会话 |
| POST | `/v1/sessions` | 创建会话，JSON 含 `originalPath`、`thresholdPercent`、`intervalMs`、`waitMs` |
| GET | `/v1/sessions/{id}` | 会话快照 |
| GET | `/v1/sessions/{id}/image?waitMs=20000` | 最新编辑图 PNG，支持 `If-None-Match` |
| DELETE | `/v1/sessions/{id}` | 删除会话 |

关键字段：

- `hookActive`：当前会话这一轮扫描时，PixCake 的原生预览 Hook 是否生效。
- `image.watermarkSource`：`hook` 表示来自无预览水印的 Hook 路径；旧回退路径可能是 `live`、`cache`、`template`、`none`。
- `image.watermarkRemoved`：Hook 路径为 `false`（内存本身就没有画水印）；旧反算路径为 `true`。
- `image.address` / `image.addresses`：选中的内存缓冲地址。
- `image.originalErrorPercent`：相对原图的签名误差百分比。

## 构建与测试

```powershell
# 编译 UI 和 Hook 自动守护
.\build.ps1

# 核心单元测试（不依赖 PixCake）
.\tests\run_core_tests.ps1

# 真实 API + 当前 PixCake 回归（需要当前图片对应的原图）
$env:PIXCAKE_TEST_ORIGINAL = 'C:\path\to\current-original.jpg'
.\tests\run_all_tests.ps1
```

`run_all_tests.ps1` 会先构建 UI/Hook、运行核心测试，再临时编译隔离的 API，并按当前 PixCake 内存做真实会话、取图和重复扫描回归。

`release.ps1` 负责版本号、构建、核心测试、提交和推送。`build.ps1` 如果检测到正在运行的自动守护，会先停止它并恢复入口，编译后再用新程序重新启动；`release.ps1` 复用这一构建流程。

## 项目结构

```text
PixCakeMemExport.exe           WinForms 界面
PixCakeRuntimeHook.exe         独立 Hook 自动守护/控制程序
src/RuntimeWatermarkHook.cs    Blend 特征定位、内存入口读写、守护状态
src/RuntimeHookMain.cs         PixCakeRuntimeHook.exe 命令行入口与自动守护
src/UserInterface.cs           选图、内存扫描/监控、Hook 状态、保存、日志
src/ExtractionService.cs       会话、历史快照发布、Hook 状态传递
src/ImageScanner.cs            内存检索、签名/接缝/完整性筛选、Hook 干净模式选择
src/MemoryReader.cs            进程枚举、只读内存访问
src/PixelImage.cs              原图加载、PNG、签名与差分工具
src/UniversalWatermarkFallback.cs  旧版模板/反算回退与备用去水印
tests/CoreTests.cs             核心测试，含 Hook 特征容错和进程名过滤
tests/test_api.py              真实 API 集成测试
```

## 权限与已知限制

- 读写其它进程通常需要与 PixCake 相同的完整性级别；建议以管理员身份运行 `PixCakeRuntimeHook.exe`，UI 默认也会尝试提权。
- Linux、macOS 不支持。
- 只支持当前验证过的 `GLFilterWaterMark::Blend` 特征；PixCake 升级后如果二进制改变，Hook 会拒绝修改并回退。
- 原始预览在没有 Hook 时已经渲染并缓存为带水印版本；此时需要先让 PixCake 重新渲染预览。
- 旧版水印反算和备用去水印代码仍保留用于兼容其它机器/版本，但不是 Hook 生效时内存提取的必经步骤。

## 旧版回退说明

当 `hookActive=false` 时，提取器仍保留原有 A/D/C 反算、D 缓存、静态 alpha 模板与任意尺寸注册逻辑；「备用去水印」可用于不读取 PixCake 内存时手动处理一张原图。该路径不会在 Hook 生效时参与选图，也不会改变 Hook 路径输出的像素。

本工具的用途是处理用户本机上已获得授权的图片。请遵守 PixCake 的许可协议和当地法律。