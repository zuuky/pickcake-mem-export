# PixCakeMemExport

Windows 本地工具：读取正在运行的 **PixCake（像素蛋糕）** 主进程内存，按原图签名和完整帧检查匹配当前编辑后的最新预览，并保存为无损 PNG。

预览水印的处理分三层：三个**运行时 Hook** 分别覆盖旧的 AI 水印、自定义可见水印和 PixCake 10.0.5 的预览网格/Logo 水印绘制入口。第三条入口 `RenderWcpu` 只负责在已完成的 CPU 合成帧上叠加网格/Logo；绕过它不会改变同一编辑状态的其余像素（验证中干净帧与带水印帧 96.6% 的像素完全一致，差异只在网格/Logo 覆盖处）。程序只识别进程名精确为 `pixcake.exe` 的进程：启动时已存在的进程会注入三入口 Hook，运行期间出现的新 PID 也会自动注入一次（每个进程生命周期只尝试一次，不循环重装）。之后 PixCake 下一次重渲染预览时不再绘制网格/Logo。若当前预览是注入前缓存的带水印帧，扫描器继续提供干净孪生帧候选；若该状态还没有干净副本，触发一次编辑重渲染后重新扫描即可。提取器直接读取内存中的完整编辑帧，**程序内不做任何去水印、模板反算或像素修复**。关闭本程序时会自动卸载全部 Hook。

> PixCake 带完整性自检。后台守护或频繁重装 Hook 曾触发 `File corrupted! This program has been manipulated...` 并导致程序退出，因此本工具**不常驻守护、不循环注入**：每个 PixCake 进程生命周期只自动注入一次，并在关闭本程序时强制自动卸载。

验证环境：**PixCake 10.0.5.0（10.0.5-199）**。不升级 PixCake、不改安装目录文件；HOOK 只在当前进程内修改三个入口字节，可即时恢复。

## 当前版本

- UI：`PixCakeMemExport.exe` 3.2.20.0
- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` 3.2.20.0

界面标题为 `PixCake 编辑图提取 v3.2.20.0`。

`build.ps1` 只编译 `PixCakeMemExport.exe`，**不会再编译或生成 `PixCakeRuntimeHook.exe`**。手动注入/卸载逻辑已内置在界面中。

## 快速开始

```powershell
.\build.ps1
.\PixCakeMemExport.exe
```

1. 先启动 PixCake，等主界面、当前照片和预览加载完成。
2. 打开 `PixCakeMemExport.exe`。**如果此时 `pixcake.exe` 已经存在，程序会自动注入三入口 HOOK**，状态区显示绿色“HOOK 状态：已注入（3/3 个水印入口，PID ...）”。
3. 如果打开本程序时 PixCake 尚未运行，PixCake 随后启动的新 PID 也会自动注入一次；也可以手动点击“注入HOOK”。
4. 选择/拖入当前照片对应的原图，点击“内存扫描”或“开始监控”。结果区会列出多个完整候选帧，默认优先选择与 PixCake 当前窗口画面最匹配的一帧；只有与当前画面一致的候选才会显示。窗口不可见/最小化、或内存候选与当前画面不一致时，工具不会输出未经确认的候选，而是提示恢复窗口或先在 PixCake 中应用编辑后重试。点击中间列可切换右侧结果与“保存所选 PNG...”。
5. 关闭本程序时会自动卸载三个 HOOK。若卸载失败，程序会取消关闭、保持打开并显示原因，避免把注入状态留在 PixCake 中。

本程序不常驻守护、不循环重装 Hook；每个新 `pixcake.exe` 进程只自动注入一次，同一进程手动卸载后不会自动重新注入。

## 界面功能

### HOOK 控制

- **自动注入（每个进程一次）**：定时状态刷新发现新的 `pixcake.exe` PID 时，自动同时注入三个入口一次；同一进程生命周期不重复尝试。手动“卸载HOOK”后该进程不会被自动重新注入。
- **关闭自动卸载**：关闭界面时会对所有已注入进程执行三入口卸载，并重新读取三个入口字节验证；仍有任意入口处于注入状态时取消关闭。
- **注入HOOK**：在当前已启动的受支持 `pixcake.exe` 中同时定位 `GLFilterWaterMark::Blend`、`GLFilterCustomizeWatermark::Blend` 与 `RenderWcpu`（预览网格/Logo 水印），将三个入口首字节从 `0x55` 改为 `0xC3`。只有三个入口都写入并验证成功才报告成功；没有运行中的 PixCake 时只提示，不写入。
- **卸载HOOK**：将三个入口恢复为 `0x55`。PixCake 已关闭时也可以点击，此时提示“HOOK 已随进程退出，无需恢复”，不报错。
- 状态区第一行显示 HOOK 状态：`已注入（3/3 个水印入口）`、`未注入（原始入口）`、`未注入（PixCake 未运行）`、`不支持当前 PixCake` 或 `部分注入`。

### 内存扫描与监控

- **内存扫描**：立即执行一轮并发扫描（单次模式），不启动后台循环。
- **开始监控**：按“扫描间隔 ms”循环扫描并刷新最新结果；点“停止”保留当前结果。
- **匹配阈值 %**：原图签名误差上限，默认 15%。
- **候选完整帧列**：在原图预览和结果图之间列出最多 8 个通过完整帧校验且已确认与 PixCake 当前画面一致的候选，默认首选最匹配的一帧；当前画面仍是未编辑原图或无法确认时不显示候选并给出原因。点击候选切换右侧结果，保存按钮保存当前选中的候选。
- **保存所选 PNG...**：保存当前选中的候选结果。
- **导出日志**：导出包含环境、原图、阈值、PixCake PID、快照变化和结果记录的 UTF-8 日志。

## 内存匹配逻辑

1. 从原图生成 48×36 签名，推算 PixCake 预览尺寸（最长边 3000）。
2. 并行检索六种受支持的缓存布局：RGB24、RGBA32、BGRA32、RGBX32、BGRX32、ARGB32。
3. 通过接缝质量、签名误差、通道别名消歧和整帧完整性检查过滤错位、撕裂与未完成帧。接缝预筛真正的错位判断依据是“最大列梯度及其相对邻列的突出度”，并且只在画面左右各约 1% 边框以内查找，避免把原图本身的深色边框误判为接缝；平均相邻像素梯度只作为细节护栏（严格轮 <25、高细节轮 <80），避免茅草、树叶、织物等高细节照片被误判为错位窗口。若严格轮只得到被完整性检查拒绝的中间帧，会继续执行高细节轮，而不是提前结束。
4. 排除与当前原图几乎一致的原图缓存（原图误差 < 0.5%）。
5. 在完整编辑帧中先选与原图误差最低的像素格式（避免地址更高但画面畸变的 RGBA 合成/中间纹理），再取该格式中缓冲地址最高的一帧作为当前预览。
6. 若最新预览帧与另一个同格式帧只相差一小部分分布在各象限的单向增亮像素（预览水印覆盖），则改用其中原图误差更低的干净孪生帧。该替换只针对最新帧进行，较旧状态的干净帧不会被用来覆盖新的编辑状态。
7. 扫描完成后，再只读抓取 PixCake 主窗口的当前画面（`PrintWindow`，线程级 DPI 感知，不改窗口状态），从画面中自动定位照片矩形；照片定位优先使用纹理连通域，若高细节照片的纹理与窗口 UI 连成一片，则改用深色画布上的亮度矩形兜底，并按候选宽高比校正显示边界。亮度兜底会在检测到的照片列中寻找最长的连续亮区作为垂直范围，因此用户缩放、平移导致照片偏离画布中央时也能定位。若照片被放大到超出画布，工具会用可见宽或高推导缩放，并在候选的顶部/底部（或左/右）裁切中比较可见部分；两个方向都被裁切而无法可靠确认时，会提示点击 PixCake 的“合适”让整张照片可见后重新扫描。然后把每个候选缩放到同一尺寸，按灰度结构相关、边缘结构相关和颜色残差评分，将与当前显示最匹配的候选排到第 1。只有当前画面与候选足够相似时才采用；若当前画面仍与未编辑原图基本一致（48×36 签名误差 ≤2%），说明 PixCake 尚未生成编辑预览，工具会提示先应用一次编辑；若画面与所有候选都不匹配，也不会输出这些帧。窗口最小化、被隐藏或无法定位照片时同样不输出未经确认的候选，并说明原因。抓图不触碰编辑状态，也不修改任何候选像素。
8. 同时把通过校验的不同完整编辑帧整理为候选列表：默认首选排第 1，后续候选优先同像素格式，再按缓冲地址由新到旧，最多 8 个；用户可在中间列确认并切换。
9. 候选列表会合并更旧的近似重复渲染副本：只有被比较帧的缓冲地址不高于已保留代表（即更旧），且所有像素通道差都不超过 48/255、全图平均最大通道差不超过 0.75 时，才视为同一效果的旧副本；缓冲地址更高（更新）的帧永远保留，避免掩盖最新编辑。**原图误差只是 48×36 抽样点对原图的平均绝对差（显示为两位小数），不能用来判断两张候选是否相同或效果一致。**

三个 Hook 只影响它们各自对应的水印叠加链。`RenderWcpu` 在当前 10.0.5 上只绘制预览网格/Logo 图层：Hook 生效后，让 PixCake 重渲染一次（例如改动滑块或再次进入图片），其原生预览即不再显示网格/Logo。若当前预览是注入前缓存的带水印帧且尚未重新渲染，扫描器仍会优先选择同一编辑状态的干净孪生帧；若该状态尚无干净副本，结果可能带水印，触发重渲染后重新扫描即可。**未注入 HOOK 或只注入了部分入口时仍可扫描；本工具不会在程序内去除任何像素水印。** 结果只显示已确认与 PixCake 当前画面一致的候选。当前画面仍是未编辑原图时，状态会提示先在 PixCake 中应用一次编辑；窗口被最小化或无法读取时，请保持窗口可见后重新扫描。

## Hook 注入实现

- 目标函数 `GLFilterWaterMark::Blend`、`GLFilterCustomizeWatermark::Blend` 与 `RenderWcpu` 分别覆盖旧的 AI 水印、自定义/可见水印和 10.0.5 的预览网格/Logo 水印；当前版本的相关调用点不使用前两个过滤器的返回值，`RenderWcpu` 跳过只省略水印图层，不影响普通修图合成。
- 注入把三个入口首字节 `0x55`（`push rbp`）改为 `0xC3`（`ret`），函数被调用时直接返回。
- 通过 **28、46 和 64 字节入口特征码**在进程主模块内存中同时定位三个入口，分别接受原始 `0x55` 和已注入的 `0xC3`；不依赖 PID、安装目录、加载基址或固定绝对地址。
- 只修改进程名精确为 `pixcake.exe` 的进程，不改磁盘文件；`pickcake.exe`、`pixcake-mcp.exe`、`pix-worker.exe` 不在目标范围内，窗口标题也不再用于识别进程。
- 当前只验证了同时带有这三条入口特征的 PixCake 10.0.5.x。任一特征不匹配时界面显示“不支持当前 PixCake”，不会盲写未知函数。
- 环境变量 `PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN=1` 可跳过已知 RVA 快路径，强制完整特征扫描；`tests/live_hook_gate.ps1` 始终用该模式验证实机三入口。

## PixCake 关闭时

HOOK 是进程内内存修改；PixCake 退出后自动消失。此时界面状态会刷新为“未注入（PixCake 未运行）”，点击“卸载HOOK”只显示提示，无需恢复。下次启动 PixCake 是干净程序。

## 可选 HTTP API（默认禁用）

API 源码保留，默认 `build.ps1`、`release.ps1`、`tests/run_full_regression.ps1` 都不编译、不启动、不测试 API。只有显式运行下面的脚本（编译时打开 `PIXCAKE_ENABLE_LOCAL_API`）才会生成临时测试 API；API 也不再发送通配 CORS 头：

```powershell
powershell -File .\tests\build_test_api.ps1
.\tests\bin\PixCakeMemExport.Api.exe --listen http://127.0.0.1:5187/
```

默认使用本地 `PixCakeMemExport.exe` UI；API 只是显式启用的额外测试工具，进程本身不自动注入 HOOK。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/health` | 健康检查（3.2.20） |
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
.\tests\live_hook_gate.ps1
.\tests\run_full_regression.ps1

# 可选 API 测试（默认关闭）
$env:PIXCAKE_TEST_ORIGINAL = 'C:\path\to\current-original.jpg'
.\tests\run_full_regression.ps1 -IncludeApi
```

`build.ps1` 仅生成 `PixCakeMemExport.exe`；不再打包水印模板资源，不再编译独立 Hook EXE。`release.ps1` 负责版本号、构建、核心测试、实机 Hook 门禁、提交和推送。`tests/live_hook_gate.ps1` 在 PixCake 运行时强制扫描真实模块的三条入口特征，任一条缺失、状态部分注入或解析失败都会使门禁失败；没有运行 `pixcake.exe` 时明确跳过。

## 项目结构

```text
PixCakeMemExport.exe           WinForms 界面（含手动 HOOK 注入/卸载）
src/RuntimeWatermarkHook.cs    三入口特征定位、入口读写、HOOK 状态
src/AutoHookPolicy.cs          每个 PixCake 进程生命周期只自动注入一次的策略
src/UserInterface.cs           选图、候选列、内存扫描/监控、注入/卸载 HOOK、保存、日志
src/ExtractionService.cs       会话、结果发布、HOOK 状态传递
src/ImageScanner.cs            并行内存检索、签名/接缝/完整性筛选、最新帧选择
src/LivePreviewMatcher.cs      读取 PixCake 当前窗口画面、定位照片并排序候选
src/MemoryReader.cs            进程枚举、只读内存访问
src/PixelImage.cs              原图加载、签名、PNG 与像素格式转换
src/ApiServer.cs               可选 HTTP API
src/Program.cs                 可选 API 入口
tests/RegressionTests.cs       特征容错、精确进程枚举、自动注入策略、整帧完整性、候选列表、当前画面匹配与默认选择测试
tests\LiveHookGate.cs          实机三入口特征门禁
tests\live_hook_gate.ps1       实机门禁编译/运行入口
tests/unit_regression.ps1      核心回归测试入口
tests/api_regression.py        显式启用 API 时的可选 API 回归测试
tests/run_full_regression.ps1  默认 UI+单元+实机门禁回归入口（API 由 -IncludeApi 显式启用）
```

## 已知限制

- PixCake 的完整性自检可能拒绝运行时修改代码入口。本程序不常驻守护、不循环重装 Hook：每个新 `pixcake.exe` 进程生命周期只自动注入一次，同一进程手动卸载后不会自动重新注入；关闭时自动卸载。
- 手工注入属于运行时内存修改；如出现完整性提示，立即卸载并关闭/重启 PixCake。安装目录文件不会被本工具改写。
- 读写其它进程通常需要与 PixCake 相同的完整性级别；建议以管理员身份运行。
- Windows 专用；不提供 Linux/macOS。
- 当前画面确认依赖工具与 PixCake 处于同一桌面会话，且 PixCake 主窗口未最小化。窗口最小化、被隐藏、处于锁屏桌面或无法定位照片时，工具不会输出未经确认的候选，而是提示恢复窗口后重试；当前画面与未编辑原图基本一致时，会提示先在 PixCake 中应用一次编辑。照片放大后被画布裁切的常见情况会自动比对可见部分；若两个方向都被裁切、无法确定对应位置，会提示点击 PixCake 的“合适”让整张照片可见后重新扫描。
- 仅适配当前验证过的 `GLFilterWaterMark::Blend`、`GLFilterCustomizeWatermark::Blend` 与 `RenderWcpu` 三条入口特征；PixCake 升级后若二进制变化，会显示不支持且不修改。
- 本工具用于处理用户本机上已获得授权的图片，请遵守 PixCake 许可协议和当地法律。
