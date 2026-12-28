# PixCakeDewatermark.exe 使用说明（v1.1.1）

专门去除 PixCake 10.0.5.x 预览水印的独立程序（图形界面 + 命令行）。它处理已经导出的带水印图片（例如主程序在旧版本/导错候选时留下的水印图）。

## 原理（针对你截图里的菱形平铺水印）

PixCake 10.0.5.x 的编辑预览会在整张画面叠一层浅色半透明、平铺的预览水印。若还有：
- A：无水印原图（内存中）；
- D：带水印原图（内存中，或程序保存的 `watermark_templates` 模板）；
- C：带水印编辑预览（就是你要处理的输入图片）；

则叠加关系为 `W(x)=255−(255−x)(1−α)`，可反算：
`E = 255 − (255−C)×(255−A)/(255−D)`。
这就是本程序的去水印方法；它只针对该水印样式，不做通用 AI 修复，不改脸/不改颜色。

## 使用方法

### 图形界面（推荐）

1. 保持 PixCake 10.0.5.x 打开当前这张照片；内存中要有无水印原图 A。带水印原图 D 若已被 PixCake 覆盖，程序会自动使用 `watermark_templates` 中按原图 SHA-256+尺寸保存的模板。
2. 双击 `PixCakeDewatermark.exe`（不带参数）。
3. 点“上传带水印图片”，选择主程序导出的带水印 PNG（例如 2000×3000 预览尺寸）。
4. 点“上传原图”，选择这张照片的相机原图 JPG（例如 4000×6000）。程序会按原图自动推算预览层级尺寸，不再要求输入图等于原图尺寸。
5. 确认输出位置，点击“开始去除水印”。界面会实时打印日志：原图/扫描尺寸、输入尺寸、A/D 是否找到、错误原因；完整日志同时写到输出目录 `pixcake_dewatermark.log`。
6. 成功会生成无水印 PNG 并打印像素 SHA-256。失败时直接看运行日志：例如缺少带水印原图 D、缺少已保存模板、输入尺寸不对、输入图片不存在等。

### 命令行

```text
PixCakeDewatermark.exe --input "带水印的导出图.png" --original "原图.jpg" --out "无水印.png"
```

仍支持 `--input`、`--original`、`--out`、`--threshold N`（默认 15）、`--pid N`。命令行输出同样会写到输出目录的 `pixcake_dewatermark.log`。

## 限制

- 需要 PixCake 还在运行，且内存中能扫描到当前图片的无水印原图 A；带水印原图 D 可以来自内存，也可以来自随程序保存的 `watermark_templates` 模板。程序只读内存，不修改任何内容。
- 输入图片必须是 PixCake 的**预览层级尺寸**（程序按原图自动推算：最长边 3000；例如 4000×6000 原图 → 2000×3000 导出图）。原图只用于匹配，不是待去水印图。只支持 PixCake 10.0.5.x 的颜色 24-bit RGB 预览。
- 这是专门针对当前预览水印的像素反算，不是通用去水印；水印样式或叠加方式变了会失效。
- 若只拿到带水印图片而 PixCake 已关闭、内存参照已不存在，本程序无法处理（会提示缺少 A/D 参照）。

## 本机验证（2026-12-28）

- 输入：用户在 v2.10.0 下导出、仍带水印的 1080×1668 PNG。
- 最新验证：PixCake 的带水印原图 D 内存地址被后续编辑覆盖后，独立程序改用已保存模板仍成功去水印；与主程序 v2.12 输出的像素 SHA-256 完全一致：
  `bb20fd72b8627135888ac4db57f64311f4827d9539d4cd9a48dda2b3c2d4641a`。
- 2× 放大检查原水印位置：修复前可见菱形图标，修复后该区域干净。

## 文件与构建

- 版本：v1.1.1.0
- 文件：`PixCakeDewatermark.exe`（64,512 字节）
- SHA-256：`EE6D9BDCEB8D3EDBA6017CADDF217AA4B54E53F84CC4DE4D29D332259CC30BCB`
- 源码：`watermark_remover\DewatermarkProgram.cs`、`DewatermarkEngine.cs`、`DewatermarkForm.cs`，复用 `builder` 中只读扫描与还原核心。
- v1.1 修复：支持拖放/上传文件图形界面；按原图推算 2000×3000 扫描层级（不再误拿 4000×6000 原图尺寸去匹配）；输入尺寸不匹配/缺少 A/D 时打印明确原因并保存日志。
- v1.1.1 修复：输出目录拒绝写日志（例如被 Windows 保护的 Downloads）时不再抛 `UnauthorizedAccessException` 中止；自动改用时间戳日志名，依次回退到 `%LOCALAPPDATA%\PixCakeMemExport\pixcake_dewatermark.log`、临时目录、程序目录；界面和实际日志文件会显示最终写到哪里。输出 PNG 被拒绝时也会提示改选可写输出目录。
- 构建：`powershell -ExecutionPolicy Bypass -File .\watermark_remover\build.ps1`
