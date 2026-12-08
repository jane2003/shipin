# shipin (CropResize)

一款极简、独立单文件的 Windows 桌面视频裁剪（Crop）与缩放（Resize）工具，基于 .NET 8 WPF 开发，直接调用本机 FFmpeg 进行 H.264 / H.265 重新编码。

## 主要特性

- **完全独立运行**：可打包为单文件 `CropResize.exe`，无需安装 .NET 运行时，无需脚本启动，零 Vulkan 驱动兼容问题。
- **可视化画面裁剪 (Crop)**：
  - 支持鼠标拖放打开任意中文路径视频。
  - 外围半透明遮罩 + 三分线辅助网格 + 8 方向缩放手柄 + 框内整体拖拽。
  - 支持自由、原比例、16:9、9:16、4:3、3:4、1:1 宽高比锁定及像素级数值微调。
  - 自动偶数像素对齐，避免 H.264 / H.265 编码器分辨率报错。
- **灵活缩放 (Resize)**：
  - 支持不缩放、按高度等比、按宽度等比、按百分比、自定义宽高，内置 4K / 1080p / 720p / 480p / 75% / 50% 快捷预设，采用高质量 `lanczos` 算法。
- **FFmpeg H.264 / H.265 重编码**：
  - 支持软件编码 `libx264` / `libx265` 及 Intel 核显硬件加速 `h264_qsv` / `hevc_qsv`。
  - 支持 CRF 画质滑块、编码速度预设、音频无损复制 / AAC 重编码 / 静音。
  - 实时进度条、编码速度倍率、预计剩余时间，支持随时取消并清理半成品文件。
- **原目录导出 & 自由重命名**：默认输出到原始视频所在文件夹，不占用 C 盘，支持自由修改文件名与目录，并可一键复制完整 FFmpeg 命令。

## 运行依赖

需要本机已安装 [FFmpeg](https://ffmpeg.org/)（确保 `ffmpeg.exe` 与 `ffprobe.exe` 已加入系统 `PATH`，或直接放在 `CropResize.exe` 同目录下）。

## 本地编译与打包

```powershell
dotnet publish CropResize.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -o dist
```
