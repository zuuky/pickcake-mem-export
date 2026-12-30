# PixCakeMemExport

Windows 本地工具：在 **PixCake（像素蛋糕）** 已经启动的前提下，手动向当前进程注入一个运行时入口 Hook，让 PixCake 原生预览不再绘制水印；随后从内存中直接提取当前编辑后的最新完整图片并保存为无损 PNG。

> **重要：本工具不再自动注入，也不再常驻守护。** PixCake 自带完整性自检；自动、后台或频繁切换代码入口可能触发 `File corrupted! This program has been manipulated...` 并导致 PixCake 退出。请严格按“先启动 PixCake → 点注入HOOK → 提取 → 点卸载HOOK”的手动流程使用。

当前验证环境：**PixCake 10.0.5.0（10.0.5-199）**。不升级 PixCake、不改安装目录文件；HOOK 只在当前进程内把一个入口字节从 `0x55` 改为 `0xC3`，可即时恢复。

## 当前版本

- UI：`PixCakeMemExport.exe` 3.2.7.0
- Hook：`PixCakeRuntimeHook.exe` 3.2.7.0
- API（源码保留；当前 `build.ps1` 不生成）：`PixCakeMemExport.Api.exe` 3.2.7.0

界面标题为 `PixCake 无水印图片提取 v3.2.7.0`。

## 快速开始

```powershell
# 编译 UI 和手动 Hook 工具
.\build.ps1

# 先打开 PixCake，确认主界面和照片已经加载完成
# 然后打开本工具
.\PixCakeMemExport.exe
```

正确顺序：

1. **先打开 PixCake**，等主界面、当前照片和预览完全加载。
2. 打开 `PixCakeMemExport.exe`。界面状态区显示“HOOK 状态：未注入（PixCake 10.0.5.0，原始入口）”。
3. 点击“注入HOOK”。成功后状态变为绿色：“HOOK 状态：已注入（PID ...）”。
4. 选择/拖入当前照片对应的原图，点击“内存扫描”或“开始监控”。此时直接输出内存中的最新完整编辑帧，不做程序侧去水印。
5. 提取完成后，点击“卸载HOOK”恢复原始入口，再关闭程序。关闭界面时如果 HOOK 仍在注入状态，程序会再次确认是否卸载。

不要反过来做：不要先启动 Hook 工具、不要先注入再启动 PixCake、不要开着后台守护反复重装 Hook。

## 界面上的两个 HOOK 按钮

- **注入HOOK**：在当前已启动的所有受支持 `pixcake.exe` 进程中定位 `GLFilterWaterMark::Blend`，把入口首字节改为 `0xC3`。没有运行中的 PixCake 时只提示，不执行任何写入。
- **卸载HOOK**：把入口恢复为 `0x55`。即使 PixCake 已关闭也可以点击；此时只提示“HOOK 已随进程退出，无需恢复”，不会报错。

状态区第一行显示 HOOK 状态：

- `已注入（PID ...）`：入口字节为 `0xC3`，预览将跳过水印绘制。
- `未注入（PixCake ...，原始入口）`：找到 PixCake，入口仍是原始 `0x55`。
- `未注入（PixCake 未运行）`：当前没有 `pixcake.exe`。
- `不支持当前 PixCake` / `部分注入`：特征不匹配或进程混合状态，见界面说明。

## 独立命令行工具

`PixCakeRuntimeHook.exe` 现在只执行一次操作，不再常驻：

```powershell
# 对当前已启动的 PixCake 注入一次 HOOK，然后退出
.\PixCakeRuntimeHook.exe

# 等价于无参数
.\PixCakeRuntimeHook.exe install

# 查看状态（不修改任何数据）
.\PixCakeRuntimeHook.exe status

# 恢复原始入口；PixCake 已关闭时会提示无需恢复
.\PixCakeRuntimeHook.exe uninstall
```

旧的 `watch` / `--background` / `--once` 自动守护模式已停用，运行这些参数会得到明确提示并退出。

## HOOK 的实现

- 目标函数是 `GLFilterWaterMark::Blend`，负责把水印纹理叠加到当前帧；当前版本中的两个直接调用点都不使用它的返回值。
- 注入只把入口首字节从 `0x55`（`push rbp`）改成 `0xC3`（`ret`）。调用时直接返回，不执行任何水印绘制。
- 函数通过 **28 字节入口特征码**在当前进程的主模块内存中定位；定位器同时接受原始首字节 `0x55` 和已注入的 `0xC3`。
- 不依赖 PID、安装目录、加载基址或固定绝对地址；换一台电脑、换安装路径或启用 ASLR 后仍按特征码定位。
- 只修改运行中的主 `pixcake.exe` 进程，不改磁盘文件；`pix-worker.exe` 不是此 Hook 的目标。
- 当前只验证了带有该 28 字节特征码的 PixCake 10.0.5.x。其它版本若二进制特征不同，界面会显示“不支持”，不会盲写未知函数，并回退到旧版提取逻辑。
- 设置环境变量 `PIXCAKE_HOOK_FORCE_SIGNATURE_SCAN=1` 可以跳过已知 RVA 快路径，对整个主模块执行完整特征扫描。

## PixCake 已关闭时

HOOK 是进程内内存修改；PixCake 退出后，该修改自动消失，不需要也无法再“恢复”已退出进程。此时：

- 界面状态会在 2 秒内刷新为“PixCake 未运行”；
- 点击“卸载HOOK”只会显示“PixCake 已关闭，HOOK 已随进程退出，无需恢复”；
- 下次启动 PixCake 时是干净的原始程序，需要再次使用时重新按正确顺序注入。

## 内存提取行为

### 注入 HOOK 时

1. 并行检索所有受支持的像素布局（RGB24、RGBA32、BGRA32、RGBX32、BGRX32、ARGB32）。
2. 排除原图快照（原图误差 < 0.5%）和整帧完整性检查不合格的撕裂/未完成帧。
3. 在剩余完整编辑帧中按最高缓冲地址选择最新编辑帧，直接输出内存像素。
4. 不再调用 A/D/C 反算、D 缓存、静态 alpha 模板或盲去水印。
5. 结果元数据为 `hookActive=true`、`watermarkSource=hook`、`watermarkRemoved=false`。

若某张预览在注入前已经渲染并缓存了旧水印，需要切换图片再切回来或重新做一次微小编辑，让 PixCake 重新生成预览。

### 没有注入 HOOK 时

提取器仍保留旧版 A/D/C 反算、D 缓存、静态 alpha 模板和盲去水印路径作为兼容回退；「备用去水印」按钮用于手动处理单张原图。这条路径不会修改 PixCake 代码。

## 可选 HTTP API

当前 `build.ps1` 只编译 UI 和手动 Hook 工具。API 源码仍在 `src/`，由测试脚本临时编译：

```powershell
powershell -File .\tests\build_api_for_tests.ps1
.\tests\bin\PixCakeMemExport.Api.exe --listen http://127.0.0.1:5187/
```

API 不再自动注入 HOOK。需要无去水印内存路径时，先用界面或 `PixCakeRuntimeHook.exe install` 手动注入，再使用 API。

常用接口：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/health` | 健康检查（3.2.7） |
| GET | `/` | 列出接口 |
| GET | `/v1/sessions` | 列出会话 |
| POST | `/v1/sessions` | 创建会话，JSON 含 `originalPath`、`thresholdPercent`、`intervalMs`、`waitMs` |
| GET | `/v1/sessions/{id}` | 会话快照 |
| GET | `/v1/sessions/{id}/image?waitMs=20000` | 最新编辑图 PNG，支持 `If-None-Match` |
| DELETE | `/v1/sessions/{id}` | 删除会话 |

快照关键字段：

- `hookActive`：本轮扫描时 HOOK 是否生效。
- `image.watermarkSource`：`hook` 表示内存本身无预览水印；旧路径可能是 `live`、`cache`、`template`、`none`。
- `image.watermarkRemoved`：HOOK 路径为 `false`；旧反算路径为 `true`。
- `image.address` / `image.addresses`：选中的内存缓冲地址。
- `image.originalErrorPercent`：相对原图的签名误差百分比。

## 构建与测试

```powershell
# 编译 UI 和手动 Hook 工具
.\build.ps1

# 核心单元测试（不依赖 PixCake）
.\tests\run_core_tests.ps1

# 真实 API + 当前 PixCake 回归（需要当前图片对应的原图）
$env:PIXCAKE_TEST_ORIGINAL = 'C:\path\to\current-original.jpg'
.\tests\run_all_tests.ps1
```

`run_all_tests.ps1` 会构建 UI/Hook、运行核心测试，再临时编译隔离的 API，并按当前 PixCake 内存做真实会话、取图和重复扫描回归。

`release.ps1` 负责版本号、构建、核心测试、提交和推送。

## 项目结构

```text
PixCakeMemExport.exe           WinForms 界面
PixCakeRuntimeHook.exe         手动一次性注入/卸载 HOOK 的命令行工具
src/RuntimeWatermarkHook.cs    特征定位、入口读写、HOOK 状态
src/RuntimeHookMain.cs         手动命令行入口（无后台守护）
src/UserInterface.cs           选图、内存扫描/监控、注入/卸载 HOOK 按钮、状态、保存、日志
src/ExtractionService.cs       会话、历史快照发布、HOOK 状态传递
src/ImageScanner.cs            内存检索、完整性筛选、HOOK 干净模式选择、旧版反算回退
src/MemoryReader.cs            进程枚举、只读内存访问
src/PixelImage.cs              原图加载、PNG、签名与差分工具
src/UniversalWatermarkFallback.cs  旧版模板/反算回退与备用去水印
tests/CoreTests.cs             核心测试，含 HOOK 特征容错和进程名过滤
tests/test_api.py              真实 API 集成测试
```

## 已知限制与注意事项

- PixCake 带完整性自检。该自检已经导致过一次 `File corrupted!` 弹窗并结束进程；因此禁止自动/后台守护，也不要反复重装。若出现完整性弹窗，先不要再使用 HOOK，优先点击卸载或重启 PixCake。
- 安装目录 `pixcake.exe` 不会被本工具改写；需要完全恢复干净启动时，关闭 PixCake 后重新打开即可（进程内补丁随进程消失）。
- 读写其它进程通常需要与 PixCake 相同的完整性级别；建议以管理员身份运行工具。
- Linux、macOS 不支持。
- 只支持当前验证过的 `GLFilterWaterMark::Blend` 特征；PixCake 升级后如果二进制改变，会报告不支持并回退。
- 旧版水印反算和备用去水印代码仍保留用于兼容其它机器/版本，但不是注入 HOOK 时内存提取的必经步骤。
- 本工具用于处理用户本机上已获得授权的图片，请遵守 PixCake 的许可协议和当地法律。