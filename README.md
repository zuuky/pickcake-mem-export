# PixCakeMemExport

Windows 本地工具：读取正在运行的 **PixCake（像素蛋糕）** 主进程内存，按原图签名和完整帧检查匹配当前编辑后的最新预览，并保存为无损 PNG。

预览水印的处理分三层：三个**运行时 Hook** 分别覆盖旧的 AI 水印、自定义可见水印和 PixCake 10.0.5 的预览网格/Logo 水印绘制入口。第三条入口 `RenderWcpu` 只负责在已完成的 CPU 合成帧上叠加网格/Logo；绕过它不会改变同一编辑状态的其余像素（验证中干净帧与带水印帧 96.6% 的像素完全一致，差异只在网格/Logo 覆盖处）。先打开 PixCake，再打开本程序：如果打开本程序时 PixCake 进程已经存在，程序会自动同时注入三个 Hook；之后 PixCake 下一次重渲染预览时不再绘制网格/Logo。若当前预览是在注入前缓存的带水印帧，扫描器会继续优先选用同一编辑状态的干净孪生帧；若该状态还没有干净副本，触发一次编辑重渲染后重新扫描即可。提取器直接读取内存中的最新完整编辑帧，**程序内不做任何去水印、模板反算或像素修复**。关闭本程序时会自动卸载全部 Hook。

> PixCake 带完整性自检。后台守护或频繁重装 Hook 曾触发 `File corrupted! This program has been manipulated...` 并导致程序退出，因此本工具**不常驻守护、不循环注入**：只在启动时自动注入一次，并在关闭本程序时强制自动卸载。

验证环境：**PixCake 10.0.5.0（10.0.5-199）**。不升级 PixCake、不改安装目录文件；HOOK 只在当前进程内修改三个入口字节，可即时恢复。

## 当前版本

- UI：`PixCakeMemExport.exe` 3.2.13.0
- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` 3.2.13.0

界面标题为 `PixCake 编辑图提取 v3.2.13.0`。

`build.ps1` 只编译 `PixCakeMemExport.exe`，**不会再编译或生成 `PixCakeRuntimeHook.exe`**。手动注入/卸载逻辑已内置在界面中。

## 快速开始

```powershell
.\build.ps1
.\PixCakeMemExport.exe
```

1. 先启动 PixCake，等主界面、当前照片和预览加载完成。
2. 打开 `PixCakeMemExport.exe`。**如果此时 `pixcake.exe` 已经存在，程序会自动注入三入口 HOOK**，状态区显示绿色“HOOK 状态：已注入（3/3 个水印入口，PID ...）”。
3. 如果打开本程序时 PixCake 尚未运行，程序不会自动注入；请先启动 PixCake，再点击“注入HOOK”。
4. 选择/拖入当前照片对应的原图，点击“内存扫描”或“开始监控”。结果为最新完整编辑帧。
5. 关闭本程序时会自动卸载三个 HOOK。若卸载失败，程序会取消关闭、保持打开并显示原因，避免把注入状态留在 PixCake 中。

本程序只检查一次启动时的 PixCake 进程，不在后台等待后续启动的 PixCake。

## 界面功能

### HOOK 控制

- **启动自动注入**：界面首次刷新时，如果已有受支持的 `pixcake.exe`，自动同时注入三个入口一次。已有三个 HOOK 时重复调用为幂等操作。
- **关闭自动卸载**：关闭界面时会对所有已注入进程执行三入口卸载，并重新读取三个入口字节验证；仍有任意入口处于注入状态时取消关闭。
- **注入HOOK**：在当前已启动的受支持 `pixcake.exe` 中同时定位 `GLFilterWaterMark::Blend`、`GLFilterCustomizeWatermark::Blend` 与 `RenderWcpu`（预览网格/Logo 水印），将三个入口首字节从 `0x55` 改为 `0xC3`。只有三个入口都写入并验证成功才报告成功；没有运行中的 PixCake 时只提示，不写入。
- **卸载HOOK**：将三个入口恢复为 `0x55`。PixCake 已关闭时也可以点击，此时提示“HOOK 已随进程退出，无需恢复”，不报错。
- 状态区第一行显示 HOOK 状态：`已注入（3/3 个水印入口）`、`未注入（原始入口）`、`未注入（PixCake 未运行）`、`不支持当前 PixCake` 或 `部分注入`。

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

三个 Hook 只影响它们各自对应的水印叠加链。`RenderWcpu` 在当前 10.0.5 上只绘制预览网格/Logo 图层：Hook 生效后，让 PixCake 重渲染一次（例如改动滑块或再次进入图片），其原生预览即不再显示网格/Logo。若当前预览是注入前缓存的带水印帧且尚未重新渲染，扫描器仍会优先选择同一编辑状态的干净孪生帧；若该状态尚无干净副本，结果可能带水印，触发重渲染后重新扫描即可。**未注入 HOOK 或只注入了部分入口时仍可扫描；本工具不会在程序内去除任何像素水印。**

## Hook 注入实现

- 目标函数 `GLFilterWaterMark::Blend`、`GLFilterCustomizeWatermark::Blend` 与 `RenderWcpu` 分别覆盖旧的 AI 水印、自定义/可见水印和 10.0.5 的预览网格/Logo 水印；当前版本的相关调用点不使用前两个过滤器的返回值，`RenderWcpu` 跳过只省略水印图层，不影响普通修图合成。
- 注入把三个入口首字节 `0x55`（`push rbp`）改为 `0xC3`（`ret`），函数被调用时直接返回。
- 通过 **28、46 和 64 字节入口特征码**在进程主模块内存中同时定位三个入口，分别接受原始 `0x55` 和已注入的 `0xC3`；不依赖 PID、安装目录、加载基址或固定绝对地址。
- 只修改当前主 `pixcake.exe` 进程，不改磁盘文件；`pix-worker.exe` 不在目标范围内。
- 当前只验证了同时带有这三条入口特征的 PixCake 10.0.5.x。任一特征不匹配时界面显示“不支持当前 PixCake”，不会盲写未知函数。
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
| GET | `/health` | 健康检查（3.2.13） |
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
src/RuntimeWatermarkHook.cs    三入口特征定位、入口读写、HOOK 状态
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
- 仅适配当前验证过的 `GLFilterWaterMark::Blend`、`GLFilterCustomizeWatermark::Blend` 与 `RenderWcpu` 三条入口特征；PixCake 升级后若二进制变化，会显示不支持且不修改。
- 本工具用于处理用户本机上已获得授权的图片，请遵守 PixCake 许可协议和当地法律。
