# PixCakeDewatermark.exe 使用说明（v1.0.2）

专门去除 PixCake 10.0.5.x 预览水印的独立命令行程序。它处理已经导出的带水印图片（例如主程序在旧版本/导错候选时留下的水印图）。

## 原理（针对你截图里的菱形平铺水印）

PixCake 10.0.5.x 的编辑预览会在整张画面叠一层浅色半透明、平铺的预览水印。若还有：
- A：无水印原图（内存中）；
- D：带水印原图（内存中，或程序保存的 `watermark_templates` 模板）；
- C：带水印编辑预览（就是你要处理的输入图片）；

则叠加关系为 `W(x)=255−(255−x)(1−α)`，可反算：
`E = 255 − (255−C)×(255−A)/(255−D)`。
这就是本程序的去水印方法；它只针对该水印样式，不做通用 AI 修复，不改脸/不改颜色。

## 使用方法

1. 保持 PixCake 10.0.5.x 打开当前这张照片（内存中至少要有无水印原图 A；带水印原图 D 若已被 PixCake 覆盖，程序会自动使用 `watermark_templates` 中按原图 SHA-256+尺寸保存的模板）。
2. 打开 PowerShell 或 cmd，运行：

```text
PixCakeDewatermark.exe --input "带水印的导出图.png" --original "原图.jpg" --out "无水印.png"
```

3. 成功后会打印像素 SHA-256，并写出无损 PNG。

参数：
- `--input`：必填，已经导出的带水印图片（PNG/JPG/BMP）；
- `--original`：必填，原图 JPG/PNG 等；程序用它的尺寸和内容确认同一照片；
- `--out`：必填，输出的无水印 PNG；
- `--threshold N`：可选，默认 10；
- `--pid N`：可选，指定 `pixcake.exe`；默认选内存占用最大的。

## 限制

- 需要 PixCake 还在运行，且内存中能扫描到当前图片的无水印原图 A；带水印原图 D 可以来自内存，也可以来自随程序保存的 `watermark_templates` 模板。程序只读内存，不修改任何内容。
- 输入图片尺寸必须与当前内存中的原图一致。只支持 PixCake 10.0.5.x 的颜色 24-bit RGB 预览。
- 这是专门针对当前预览水印的像素反算，不是通用去水印；水印样式或叠加方式变了会失效。
- 若只拿到带水印图片而 PixCake 已关闭、内存参照已不存在，本程序无法处理（会提示缺少 A/D 参照）。

## 本机验证（2026-12-28）

- 输入：用户在 v2.10.0 下导出、仍带水印的 1080×1668 PNG。
- 最新验证：PixCake 的带水印原图 D 内存地址被后续编辑覆盖后，独立程序改用已保存模板仍成功去水印；与主程序 v2.10.3 输出的像素 SHA-256 完全一致：
  `bb20fd72b8627135888ac4db57f64311f4827d9539d4cd9a48dda2b3c2d4641a`。
- 2× 放大检查原水印位置：修复前可见菱形图标，修复后该区域干净。

## 文件与构建

- 版本：v1.0.2.0
- 文件：`PixCakeDewatermark.exe`（44,032 字节）
- SHA-256：`DF59D0654359914AAD076EE981572C9DEC1BFD128B15639D5F9BA64692DE55AF`
- 源码：`watermark_remover\DewatermarkProgram.cs`，复用 `builder` 中只读扫描与还原核心。
- 构建：`powershell -ExecutionPolicy Bypass -File .\watermark_remover\build.ps1`
