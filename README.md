# PixCakeMemExport

Windows 本地工具：读取正在运行的 **PixCake（像素蛋糕）** 主进程内存，按原图签名和完整帧检查匹配当前编辑后的最新预览，并保存为无损 PNG。

预览去水印只通过**手动运行时 Hook**完成：先打开 PixCake，再在界面点击“注入HOOK”，PixCake 原生预览不再绘制水印；提取器直接读取内存中的最新完整编辑帧，**程序内不做任何去水印、模板反算或像素修复**。完成后点击“卸载HOOK”恢复。

> PixCake 带完整性自检。自动、后台或频繁重装 Hook 曾触发 `File corrupted! This program has been manipulated...` 并导致程序退出，因此本工具不再自动注入、不再常驻守护。请严格手动操作，并在结束前卸载 HOOK。

验证环境：**PixCake 10.0.5.0（10.0.5-199）**。不升级 PixCake、不改安装目录文件；HOOK 只在当前进程内修改一个入口字节，可即时恢复。

## 当前版本

- UI：`PixCakeMemExport.exe` 3.2.8.0
- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` 3.2.8.0

界面标题为 `PixCake 无水印图片提取 v3.2.8.0`。

`build.ps1` 只编译 `PixCakeMemExport.exe`，**不会再编译或生成 `PixCakeRuntimeHook.exe`**。手动注入/卸载逻辑已内置在界面中。

## 快速开始

```powershell
.\build.ps1
.\PixCakeMemExport.exe
```

1. 先启动 PixCake，等主界面、当前照片和预览加载完成。
2. 打开 `PixCakeMemExport.exe`。状态区显示“HOOK 状态：未注入（PixCake ...，原始入口）”。
3. 点击“注入HOOK”。成功后显示绿色“HOOK 状态：已注入（PID ...）”。
4. 选择/拖入当前照片对应的原图，点击“内存扫描”或“开始监控”。结果为最新完整编辑帧。
5. 完成后点击“卸载HOOK”恢复原始入口，再关闭程序。关闭界面时若 HOOK 仍在注入状态，程序会询问是否先卸载。

不要先启动本工具或先注入 HOOK 再启动 PixCake；不要在后台持续注入。

## 界面功能

### HOOK 控制

- **注入HOOK**：在当前已启动的受支持 `pixcake.exe` 中定位 `GLFilterWaterMark::Blend`，将入口首字节从 `0x55` 改为 `0xC3`。没有运行中的 PixCake 时只提示，不写入。
- **卸载HOOK**：将入口恢复为 `0x55`。PixCake 已关闭时也可以点击，此时提示“HOOK 已随进程退出，无需恢复”，不报错。
- 状态区第一行显示 HOOK 状态：`已注入`、`未注入（原始入口）`、`未注入（PixCake 未运行）`、`不支持当前 PixCake` 或 `部分注入`。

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
5. 在剩余完整编辑帧中按最高缓冲地址选取最新分配的帧，直接输出内存像素。

如果已注入 HOOK 且当前预览确实重新渲染过，输出通常不含预览水印；如果缓存是在注入前生成的，需切换图片或重新做一次微小编辑来刷新预览。**未注入 HOOK 时仍可扫描，但结果可能包含预览水印，本工具不会再在程序内去除。**

## 手动注入实现

- 目标函数 `GLFilterWaterMark::Blend` 负责把水印纹理叠加到预览帧；当前版本的两个直接调用点都不使用其返回值。
- 注入只把入口首字节 `0x55`（`push rbp`）改成 `0xC3`（`ret`），函数被调用时直接返回。
- 通过 **28 字节入口特征码**在进程主模块内存中定位，同时接受原始 `0x55` 和已注入的 `0xC3`；不依赖 PID、安装目录、加载基址或固定绝对地址。
- 只修改当前主 `pixcake.exe` 进程，不改磁盘文件；`pix-worker.exe` 不在目标范围内。
- 当前只验证了带有该 28 字节特征的 PixCake 10.0.5.x。特征不匹配时界面显示“不支持当前 PixCake”，不会盲写未知函数。
- 环境变量 `PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN=1` 可跳过已知 RVA 快路径，强制完整特征扫描。

## PixCake 关闭时

HOOK 是进程内内存修改；PixCake 退出后自动消失。此时界面状态会刷新为“未注入（PixCake 未运行）”，点击“卸载HOOK”只显示提示，无需恢复。下次启动 PixCake 是干净程序。

## 可选 HTTP API

API 源码保留，当前 `build.ps1` 不生成；测试脚本会临时编译：

```powershell
powershell -File .\tests\build_api_for_tests.ps1
.\tests\bin\PixCakeMemExport.Api.exe --listen http://127.0.0.1:5187/
```

API 不自动注入 HOOK。需要无预览水印的内存路径时，先在界面手动注入。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/health` | 健康检查（3.2.8） |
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
.\tests\run_core_tests.ps1

$env:PIXCAKE_TEST_ORIGINAL = 'C:\path\to\current-original.jpg'
.\tests\run_all_tests.ps1
```

`build.ps1` 仅生成 `PixCakeMemExport.exe`；不再打包水印模板资源，不再编译独立 Hook EXE。`release.ps1` 负责版本号、构建、核心测试、提交和推送。

## 项目结构

```text
PixCakeMemExport.exe           WinForms 界面（含手动 HOOK 注入/卸载）
src/RuntimeWatermarkHook.cs    Blend 特征定位、入口读写、HOOK 状态
src/UserInterface.cs           选图、内存扫描/监控、注入/卸载 HOOK、保存、日志
src/ExtractionService.cs       会话、结果发布、HOOK 状态传递
src/ImageScanner.cs            并行内存检索、签名/接缝/完整性筛选、最新帧选择
src/MemoryReader.cs            进程枚举、只读内存访问
src/PixelImage.cs              原图加载、签名、PNG 与像素格式转换
src/ApiServer.cs               可选 HTTP API
src/Program.cs                 可选 API 入口
tests/CoreTests.cs             特征容错、进程枚举和整帧完整性测试
tests/test_api.py              真实 API 集成测试
```

## 已知限制

- PixCake 的完整性自检可能拒绝运行时修改代码入口。请只在 PixCake 完全启动后手动注入，并在结束或关闭界面前卸载；不要使用自动守护或反复重装。
- 手工注入属于运行时内存修改；如出现完整性提示，立即卸载并关闭/重启 PixCake。安装目录文件不会被本工具改写。
- 读写其它进程通常需要与 PixCake 相同的完整性级别；建议以管理员身份运行。
- Windows 专用；不提供 Linux/macOS。
- 仅适配当前验证过的 `GLFilterWaterMark::Blend` 特征；PixCake 升级后若二进制变化，会显示不支持且不修改。
- 本工具用于处理用户本机上已获得授权的图片，请遵守 PixCake 许可协议和当地法律。