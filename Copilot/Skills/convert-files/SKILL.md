---
name: convert-files
description: Find an installed plugin command that matches selected local files and run the existing conversion workflow after approval.
---

# 转换文件

1. 用 `plugin.list` 查看已安装插件和命令；从能力目录查询对应的 `plugin.command:` ID 与参数。
2. 内置文件转换支持四大类本地转换与批量处理：
   - **图片**：`PNG / JPG / HEIC / WebP / TIFF / BMP / GIF / SVG / ICO / ICNS / 相机 RAW` 互转（`to-png` / `to-jpg` / `to-webp`）、合并为 PDF（`images-to-pdf`），以及通过 `configure` 自定义画质、尺寸、去 EXIF 或导出 ICO/ICNS。
   - **PDF**：合并多个 PDF（`merge-pdf`）、逐页导出 PNG（`pdf-to-png`）、提取文字含扫描件 OCR（`pdf-to-txt`）、压缩瘦身（`compress-pdf`）。
   - **办公与数据文档**：文本/MD/Word/RTF/HTML/ODT 转 PDF/DOCX（`to-pdf` / `to-docx`）、DOCX 转 Markdown（`to-md`）、MD 转独立 HTML（`to-html`）、Excel/CSV/TSV 互转（`to-csv` / `to-xlsx` / `to-json`）、JSON/YAML/XML 互转（`to-json` / `to-yaml` / `to-xml`），以及通过 `configure` 统一转 UTF-8。
   - **原生音视频**：视频转 MP4（`to-mp4`）、提取 M4A 音频（`extract-audio`）、转 GIF（`to-gif`）、音频转 M4A/WAV（`to-m4a` / `to-wav`）。
3. 只对本地、实际存在、与插件匹配的文件创建操作预览。确认卡片必须显示输入文件、插件命令和生成位置。
4. 执行使用应用原有插件命令执行器。查看回执中的输出与警告；失败时报告插件错误，不猜测输出文件已经生成。
5. 插件未安装时可先查询 `plugin.market-list`；安装需另建 `plugin.market-install` 计划，向用户展示来源与校验信息并单独批准。
