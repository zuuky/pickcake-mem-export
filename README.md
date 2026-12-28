# pickcake-mem-export

Windows 工具：从正在运行的 PixCake（像素蛋糕）主进程内存里读取当前图片的预览/编辑缓存，自动去除当前版本预览水印，并导出为无损 PNG。

> 仓库名按创建时指定的 `pickcake-mem-export` 命名；程序本身叫 `PixCakeMemExport.exe`。

## 支持的 PixCake 版本

**只支持当前降级后的 PixCake 10.0.5.x（本机为 10.0.5.0）。** 其它版本（包括 10.2.5 的带水印预览/干净层逻辑）不再支持。

## 当前版本 v2.11.2

- **每次点击扫描都自动刷新进程**：重新枚举 `pixcake.exe`、更新进程列表并重新打开只读句柄。
- **候选按改动量从大到小排序**：已编辑排最上面，改动越大越靠上；编辑前原图在底部对照。
- **自动去除预览水印**：用同一次扫描中的无水印原图(A)、带水印原图(D)、带水印编辑预览(C)，按白色半透明叠加模型反算无水印编辑像素。
- **v2.10.2 行为修正**：去水印判断只看候选是否检测到当前预览水印模板（与带水印原图参照的相关性），**不看改动像素多少、改动面积或改动大小**。任何检测到该水印的编辑候选都会执行还原；本身无水印的原图不会强行反算。
- **v2.10.3 修复**：继续编辑时 PixCake 会复用并覆盖“带水印原图 D”的内存地址，导致后续扫描找不到 D 而跳过还原、再次导出带水印图。现在首次发现 D 时会按“原图文件 SHA-256 + 尺寸”保存到 `watermark_templates`；D 被覆盖后自动改用已保存模板，去水印照常执行。
- **v2.11 扫描回退**：如果在 RGB24 布局里只找到未编辑原图，程序会自动继续检查 RGBA32、BGRA32、RGBX32、BGRX32、ARGB32 布局，避免同版本换电脑/不同编辑功能时把后续编辑缓存漏掉。若所有布局都找不到编辑版，才回退到原图。
- **v2.11.1 自动诊断**：如果扫描仍然拿不到编辑版（只剩原图），程序会自动收集并打印本机诊断：程序/系统/原图/PixCake 路径与版本/PID、扫描过的每个像素布局及候选误差、原图确认状态，以及 PixCake 缓存 `info`（`cacheLevels`、原图尺寸、缓存文件列表）。报告同时写入输出目录的 `pixcake_export_diagnostics.log`，直接把日志发回即可。
- **v2.11.2 增强诊断**：失败时额外列出每个布局中“快速筛选命中”的原图误差最小前 15 个原始候选（包括最终没有入组的），并给出它们的 `SeamMax`、`Prom`、`Grad` 缝线指标。这能判断是真实编辑版差异过大，还是 1MB 网格读到了错位窗口（0x……地址与实际图像边界未对齐）。
- **另附独立去水印程序 `PixCakeDewatermark.exe`**：对已导出的带水印 PNG，结合原图和 PixCake 内存中的 A/D 参照，专门反算无水印像素。

## 主程序用法

1. 在 PixCake 10.0.5.x 里打开要导出的图片，完成编辑并点击“确认”。
2. 运行 `PixCakeMemExport.exe`（Windows 10/11 x64、.NET Framework 4.x）。
3. 点击“上传原图...”，选择当前图片对应的原图（JPG / PNG / BMP / TIFF / GIF）。
4. 点击“扫描识别”。程序先自动刷新进程并重新连接；第一行默认是改动最大的“已编辑（已去水印，推荐）”。
5. 核对右侧“内存预览”后点击“导出图片”。

注意：换图后要重新上传新图原图；在 PixCake 里确认编辑后再点扫描；改动较大时调高“阈值(%)”（默认 10）；原图为必选；程序不读取缓存目录/元数据，也不联网。

命令行：

```text
PixCakeMemExport.exe --auto --original "D:\原图.jpg" --original-threshold 10 --out "D:\导出目录"
```

## 独立去水印程序

```text
PixCakeDewatermark.exe --input "带水印导出.png" --original "原图.jpg" --out "无水印.png"
```

- 针对当前版本的预览水印形状/白色半透明叠加样式。
- 必须保持 PixCake 打开当前图片：程序从内存读取 A（无水印原图）和 D（带水印原图），不会修改内存。
- 可选 `--threshold N`（默认 10）与 `--pid N`。输入图片尺寸需与当前内存原图一致。
- 源码在 `watermark_remover`，说明见 `PixCakeDewatermark_使用说明.md`。

## 自动去水印说明与限制

- 叠加模型 `W(x) = 255 − (255−x)×(1−α)`；反算公式 `E = 255 − (255−C)×(255−A)/(255−D)`。
- 需要同一次内存扫描中存在 A、D、C 三个参照层；若缺少 A/D，或匹配阈值没把编辑版纳入，无法自动还原。
- 导出的 PNG 是当前版本内存预览/编辑缓存（直接读取或像素还原后保存），不是 PixCake 官方全分辨率成片。
- 只支持 Windows 10/11 x64、PixCake 10.0.5.x；不修改 PixCake 数据，不联网。

## 文件与校验

- `PixCakeMemExport.exe` — v2.11.2.0（123,392 字节），SHA-256 `01DFC7763E4A018205378730425C70C59332D317B2FB862A942DB4E6B08212DC`
- `PixCakeDewatermark.exe` — 独立去水印 v1.0.3.0（44,544 字节），SHA-256 `2D6E12B0E52323B6C220D913D7A9E5EB33C41F48E6301E51CD316DF759C8A96B`
- `builder/` — 主程序 C# 源码、图标、manifest、build.ps1
- `watermark_remover/` — 独立去水印源码和 build.ps1
- `watermark_templates/` — 当前照片的已保存带水印原图参照（按原图哈希+尺寸自动匹配；丢失内存 D 时使用）
- `使用说明.md`、`PixCakeDewatermark_使用说明.md` — 使用说明与验证记录

## 构建（Windows PowerShell）

```powershell
powershell -ExecutionPolicy Bypass -File .\builder\build.ps1
powershell -ExecutionPolicy Bypass -File .\watermark_remover\build.ps1
```

使用系统自带 .NET Framework 4.x csc.exe，编译 x64 程序。
