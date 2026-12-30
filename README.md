# PixCakeMemExport

Windows 本地工具：读取正在运行的 **PixCake（像素蛋糕）** 主进程内存，按原图签名和完整帧检查匹配当前编辑后的最新预览，并保存为无损 PNG。

预览水印的处理分两层：两个**运行时 Hook** 覆盖旧的 AI 水印与自定义可见水印的绘制入口；PixCake 10.0.5 在部分账号的预览上还会额外叠加菱形网格/Logo 保护水印，该水印由**单独的预览显示副本**产生，不经过这两个入口（PixCake 自身也注明“水印仅在预览显示”）。内存中同时存在同一编辑状态的干净帧和带水印副本，扫描器会识别并输出干净帧，而不是靠 Hook 或像素修复去水印。先打开 PixCake，再打开本程序：如果打开本程序时 PixCake 进程已经存在，程序会自动同时注入两个 Hook；提取器直接读取内存中的最新完整编辑帧，**程序内不做任何去水印、模板反算或像素修复**。关闭本程序时会自动卸载全部 Hook。

> PixCake 带完整性自检。后台守护或频繁重装 Hook 曾触发 `File corrupted! This program has been manipulated...` 并导致程序退出，因此本工具**不常驻守护、不循环注入**：只在启动时自动注入一次，并在关闭本程序时强制自动卸载。

验证环境：**PixCake 10.0.5.0（10.0.5-199）**。不升级 PixCake、不改安装目录文件；HOOK 只在当前进程内修改两个入口字节，可即时恢复。

## 当前版本

- UI：`PixCakeMemExport.exe` 3.2.11.0
- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` 3.2.11.0

界面标题为 `PixCake 编辑图提取 v3.2.11.0`。

`build.ps1` 只编译 `PixCakeMemExport.exe`，**不会再编译或生成 `PixCakeRuntimeHook.exe`**。手动注入/卸载逻辑已内置在界面中。

## 快速开始

```powershell
.\build.ps1
.\PixCakeMemExport.exe
```

1. 先启动 PixCake，等主界面、当前照片和预览加载完成。
2. 打开 `PixCakeMemExport.exe`。**如果此时 `pixcake.exe` 已经存在，程序会自动注入双入口 HOOK**，状态区显示绿色“HOOK 状态：已注入（2/2 个水印入口，PID ...）”。
3. 如果打开本程序时 PixCake 尚未运行，程序不会自动注入；请先启动 PixCake，再点击“注入HOOK”。
4. 选择/拖入当前照片对应的原图，点击“内存扫描”或“开始监控”。结果为最新完整编辑帧。
5. 关闭本程序时会自动卸载两个 HOOK。若卸载失败，程序会取消关闭、保持打开并显示原因，避免把注入状态留在 PixCake 中。

本程序只检查一次启动时的 PixCake 进程，不在后台等待后续启动的 PixCake。

## 界面功能

### HOOK 控制

- **启动自动注入**：界面首次刷新时，如果已有受支持的 `pixcake.exe`，自动同时注入两个入口一次。已有两个 HOOK 时重复调用为幂等操作。
- **关闭自动卸载**：关闭界面时会对所有已注入进程执行双入口卸载，并重新读取两个入口字节验证；仍有任意入口处于注入状态时取消关闭。
- **注入HOOK**：在当前已启动的受支持 `pixcake.exe` 中同时定位 `GLFilterWaterMark::Blend` 与 `GLFilterCustomizeWatermark::Blend`，将两个入口首字节从 `0x55` 改为 `0xC3`。只有两个入口都写入并验证成功才报告成功；没有运行中的 PixCake 时只提示，不写入。
- **卸载HOOK**：将两个入口恢复为 `0x55`。PixCake 已关闭时也可以点击，此时提示“HOOK 已随进程退出，无需恢复”，不报错。
- 状态区第一行显示 HOOK 状态：`已注入（2/2 个水印入口）`、`未注入（原始入口）`、`未注入（PixCake 未运行）`、`不支持当前 PixCake` 或 `部分注入`。

### 内存扫描与监控

- **内存扫描**：立即执行一轮并发扫描（单次模式），不启动后台循环。
- **开始监控**：按“扫描间隔 ms”循环扫描并刷新最新结果；点“停止”保留当前结果。
- **匹配阈值 %**：原图签名误差上限，默认 15%。
- **保存 PNG...**：保存当前预览结果。
- **导出日志**：导出包含环境、原图、阈值、PixCake PID、快照变化和结果记录的 UTF-8 日志。

## 内存匹配逻辑

1. 从原图生成 48×36 签名，推算 PixCake 预览尺寸（最长边 3000）。
2. 并行检索六种受支持的缓存布局：RGB24、RGBA32、BGRA32、RGBX32、BGRX32、ARGB32。
3. 通过接缝质量、签名误差、通道别名消歧和整帧完整性检查过滤错位、撕裂与未完成帧。
4. 排除与当前原图几乎一致的原图缓存（原图误差 < 0.5%）。
5. 在完整编辑帧中先选与原图误差最低的像素格式（避免地址更高但画面畸变的 RGBA 合成/中间纹理），再取该格式中缓冲地址最高的一帧作为当前预览。
6. 若最新预览帧与另一个同格式帧只相差一小部分分布在各象限的单向增亮像素（预览水印覆盖），则改用其中原图误差更低的干净孪生帧。该替换只针对最新帧进行，较旧状态的干净帧不会被用来覆盖新的编辑状态。

两个 Hook 只影响它们各自对应的水印效果链。当前账号的菱形网格/Logo 是**预览专用显示水印**：PixCake 原生预览仍会显示它，但扫描结果会选择同一编辑状态下的干净帧。如果内存中还没有该状态的干净帧（例如预览刚完成渲染），结果仍可能带水印，等 PixCake 刷新预览后重新扫描。**未注入 HOOK 或只注入了部分入口时仍可扫描；本工具不会在程序内去除任何像素水印。**

## Hook 注入实现

- 目标函数 `GLFilterWaterMark::Blend` 与 `GLFilterCustomizeWatermark::Blend` 分别覆盖旧的 AI 水印和自定义/可见水印效果链的叠加；当前版本的相关调用点不使用过滤器的返回值。它们不控制 10.0.5 部分账号的预览专用保护水印（菱形网格/Logo），后者由扫描器的干净帧选择处理。
- 注入把两个入口首字节 `0x55`（`push rbp`）改为 `0xC3`（`ret`），函数被调用时直接返回。
- 通过 **28 字节和 46 字节入口特征码**在进程主模块内存中同时定位两个入口，分别接受原始 `0x55` 和已注入的 `0xC3`；不依赖 PID、安装目录、加载基址或固定绝对地址。
- 只修改当前主 `pixcake.exe` 进程，不改磁盘文件；`pix-worker.exe` 不在目标范围内。
- 当前只验证了同时带有这两条入口特征的 PixCake 10.0.5.x。任一特征不匹配时界面显示“不支持当前 PixCake”，不会盲写未知函数。
- 环境变量 `PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN=1` 可跳过已知 RVA 快路径，强制完整特征扫描。

## PixCake 关闭时

HOOK 是进程内内存修改；PixCake 退出后自动消失。此时界面状态会刷新为“未注入（PixCake 未运行）”，点击“卸载HOOK”只显示提示，无需恢复。下次启动 PixCake 是干净程序。

## 可选 HTTP API

API 源码保留，当前 `build.ps1` 不生成；测试脚本会临时编译：

```powershell
powershell -File .\tests\build_test_api.ps1
.\tests\bin\PixCakeMemExport.Api.exe --listen http://127.0.0.1:5187/
```

API 进程本身不自动注入 HOOK；需要 Hook 路径时，先在界面中打开程序（或手动点击“注入HOOK”），再使用 API。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/health` | 健康检查（3.2.11） |
| GET | `/` | 列出接口 |
| GET | `/v1/sessions` | 列出会话 |
| POST | `/v1/sessions` | 创建会话，JSON 含 `originalPath`、`thresholdPercent`、`intervalMs`、`waitMs` |
| GET | `/v1/sessions/{id}` | 会话快照 |
| GET | `/v1/sessions/{id}/image?waitMs=20000` | 最新编辑图 PNG，支持 `If-None-Match` |
| DELETE | `/v1/sessions/{id}` | 删除会话 |

快照中保留 `hookActive` 表示本轮扫描时的 HOOK 状态；图片元数据包含 `address`、`addresses`、`originalErrorPercent`、`sha256` 等字段，不再包含去水印来源字段。

## 构建与测试

```powershell
.\build.ps1
.\tests\unit_regression.ps1

$env:PIXCAKE_TEST_ORIGINAL = 'C:\path\to\current-original.jpg'
.\tests\run_full_regression.ps1
```

`build.ps1` 仅生成 `PixCakeMemExport.exe`；不再打包水印模板资源，不再编译独立 Hook EXE。`release.ps1` 负责版本号、构建、核心测试、提交和推送。

## 项目结构

```text
PixCakeMemExport.exe           WinForms 界面（含手动 HOOK 注入/卸载）
src/RuntimeWatermarkHook.cs    双 Blend 特征定位、入口读写、HOOK 状态
src/UserInterface.cs           选图、内存扫描/监控、注入/卸载 HOOK、保存、日志
src/ExtractionService.cs       会话、结果发布、HOOK 状态传递
src/ImageScanner.cs            并行内存检索、签名/接缝/完整性筛选、最新帧选择
src/MemoryReader.cs            进程枚举、只读内存访问
src/PixelImage.cs              原图加载、签名、PNG 与像素格式转换
src/ApiServer.cs               可选 HTTP API
src/Program.cs                 可选 API 入口
tests/RegressionTests.cs       特征容错、进程枚举、HOOK 反馈状态、整帧完整性、干净帧选择与最新状态测试
tests/unit_regression.ps1      新的核心回归测试入口
tests/api_regression.py        新的真实 API 回归测试
tests/run_full_regression.ps1  新的完整回归入口
```

## 已知限制

- PixCake 的完整性自检可能拒绝运行时修改代码入口。请只在 PixCake 完全启动后打开本程序；本程序只在启动时注入一次、关闭时自动卸载，不使用后台守护或循环重装。
- 手工注入属于运行时内存修改；如出现完整性提示，立即卸载并关闭/重启 PixCake。安装目录文件不会被本工具改写。
- 读写其它进程通常需要与 PixCake 相同的完整性级别；建议以管理员身份运行。
- Windows 专用；不提供 Linux/macOS。
- 仅适配当前验证过的 `GLFilterWaterMark::Blend` 与 `GLFilterCustomizeWatermark::Blend` 两条入口特征；PixCake 升级后若二进制变化，会显示不支持且不修改。
- 本工具用于处理用户本机上已获得授权的图片，请遵守 PixCake 许可协议和当地法律。
