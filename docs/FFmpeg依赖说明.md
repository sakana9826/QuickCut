# FFmpeg 与 LibVLC 依赖说明

QuickCut 的媒体探测、片段导出、缩略图生成依赖 **FFmpeg / FFprobe**；内嵌预览播放依赖 **LibVLC（LibVLCSharp）**。本文说明它们的用途、版本、查找规则、随包分发方式与许可。

## 1. FFmpeg / FFprobe 的用途

| 工具 | 用途 | 关键调用 |
|---|---|---|
| `ffprobe.exe` | 分析视频：时长、分辨率、帧率、是否 VFR、编码格式、音轨数量；枚举**真实逐帧时间戳**与**关键帧位置**；导出后校验临时文件（编码未变、时长、媒体包数量） | `-show_format -show_streams`、`-show_frames`/`-show_entries frame=pts_time,key_frame`、`-count_packets` |
| `ffmpeg.exe` | 片段导出（**只用 Stream Copy，绝不重新编码**）、生成片段缩略图、版本检测 | 导出参数见下 |

### 导出参数（Stream Copy）

```
ffmpeg -hide_banner -loglevel error -nostats -progress pipe:1 -y
  -ss <关键帧时间，秒，3 位小数> -i <原视频>
  -map 0:v:0 -map 0:a:0?
  -c copy -sn -dn -map_chapters -1
  -frames:v <真实帧数 + 前导帧> -shortest
  [-movflags +faststart]   # 仅 MP4/MOV/M4V
  <输出目录>\<片段名>.quickcut-tmp-<guid>.<扩展名>
```

- 全程没有 `-c:v` / `-c:a` / 编码器名，因此不存在“悄悄重新编码”的可能（单元测试 `FfmpegArguments_ArePureStreamCopy_NoReencode` 断言参数中不包含任何编码选项）。
- `-ss` 放在 `-i` 之前并使用已规划好的关键帧时间点做快速定位；`-frames:v` 按真实帧时间戳统计并补偿开放 GOP 前导帧，避免按 DTS 截断产生多余帧；`-shortest` 让音频随视频结束；不使用 `-avoid_negative_ts make_zero`（会在含 B 帧的 MP4/MOV 上造成音画不同步）。
- 不兼容时 FFmpeg 以非 0 退出码结束，软件保留任务、显示 FFmpeg 的原始错误摘要（并识别“磁盘空间不足”给出中文明确原因），不生成伪成功文件、不改原视频、不自动改为重编码。

## 2. 版本要求与本次验证环境

| 组件 | 本次构建/验证所用版本 |
|---|---|
| FFmpeg / FFprobe | 本机验证：`N-124426-g5bbc00c05d-20260510`（`C:\githubapp\ffmpeg\bin\`，Gyan 风格构建）；GitHub Actions 自动打包：BtbN `FFmpeg-Builds` 的 `ffmpeg-master-latest-win64-gpl.zip`（win64 静态构建，含 `ffmpeg.exe` / `ffprobe.exe`） |
| LibVLC | 3.0.24（`VideoLAN.LibVLC.Windows` NuGet 包） |
| LibVLCSharp.WPF | 3.10.2 |
| .NET | .NET 10 SDK（`10.0.x`），WPF (`net10.0-windows`) |
| 系统 | Windows 11 x64 |

一般要求：

- FFmpeg 4.x 及以上、带 `ffprobe.exe` 即可；需要目标容器/编码的 muxer/demuxer 在构建中可用（如 MP4/MOV/MKV、H.264/HEVC/AAC 等）。
- 若你分发自己的 FFmpeg 构建，请保证 `ffmpeg.exe`、`ffprobe.exe` 及同目录依赖的 DLL 一起提供。
- LibVLC 运行时由 NuGet 包 `VideoLAN.LibVLC.Windows` 携带（`libvlc\win-x64\`），发布时会一并复制。

## 3. 程序如何找到 FFmpeg / FFprobe

启动时及保存设置后，`FfmpegTools` 按以下优先级解析路径：

1. **设置里手动指定的路径**（`设置 → FFmpeg 路径 / FFprobe 路径`，可填绝对路径或 PATH 中的命令名）。
2. **随应用分发（内置）**，按顺序查找应用目录下：
   - `tools\ffmpeg\bin\ffmpeg.exe` ← 发布脚本放置的位置
   - `tools\ffmpeg\ffmpeg.exe`
   - `ffmpeg\bin\ffmpeg.exe`
   - `ffmpeg.exe`
   - `ffprobe` 默认优先取 ffmpeg 同目录的 `ffprobe.exe`。
3. **系统 PATH**。

首页会显示检测结果：成功时显示 `ffmpeg 版本 / ffprobe 版本` 并标注是否使用内置版本；失败时红字提示并引导到设置中检查路径。设置窗的「检测」按钮会实际执行 `ffmpeg -version` / `ffprobe -version` 并校验输出。

## 4. 随包分发（发布脚本）

`scripts\publish.ps1` 会在 `dotnet publish` 之后：

1. 把 `-FfmpegDir`（默认 `C:\githubapp\ffmpeg\bin`，GitHub Actions 中传入 CI 下载解压后的 FFmpeg `bin` 目录）下的 `ffmpeg.exe`、`ffprobe.exe` 及其同目录全部 `.dll` 复制到：

   ```
   artifacts\publish\win-x64\tools\ffmpeg\bin\
   ```

2. 把 `-YtDlpExe`（或自动探测到的本机 / GitHub 官方最新版 `yt-dlp.exe`）复制到：

   ```
   artifacts\publish\win-x64\tools\yt-dlp\yt-dlp.exe
   ```

   yt-dlp 是在线视频模块的解析/下载引擎（独立子进程，可单独更新，见 [在线视频说明.md](在线视频说明.md)）。在线下载遇到 DASH 等音视频分离格式时，yt-dlp 会调用随包 FFmpeg（通过 `--ffmpeg-location` 指向 `ffmpeg.exe` 所在目录）做无损合并；合并失败或 FFmpeg 缺失时会给出中文提示。
3. 复制说明文档（`README.md`、`docs\使用说明.md`、`docs\在线视频说明.md`、`docs\FFmpeg依赖说明.md`）到发布目录。
4. 校验 `QuickCut.exe` 与 `libvlc\win-x64\libvlc.dll` 存在。

替换随包 FFmpeg 的方式：重新运行脚本并传入自定义目录，或直接替换发布目录下 `tools\ffmpeg\bin\` 里的文件，或在软件设置里指定外部路径。

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -FfmpegDir "D:\tools\ffmpeg\bin" -YtDlpExe "D:\tools\yt-dlp.exe"
```

GitHub Actions（`.github/workflows/build.yml`）自动打包时会先下载 BtbN `FFmpeg-Builds` 的 `ffmpeg-master-latest-win64-gpl.zip` 与 `yt-dlp.exe` 最新版，分别通过 `-FfmpegDir` / `-YtDlpExe` 交给 `publish.ps1` 随包携带，再打成 `QuickCut-win-x64.zip` 上传到 Release。因此从 GitHub 下载的安装包里的 FFmpeg 是 GPL 构建。

## 5. 许可说明

- **FFmpeg / FFprobe**：由 FFmpeg 项目提供，遵循 LGPL/GPL（取决于具体构建启用的组件）。本机验证使用 `C:\githubapp\ffmpeg\bin` 的构建，GitHub 自动打包使用 BtbN `FFmpeg-Builds` 的 win64-gpl 构建（GPL）；其 `ffmpeg.exe -version` 输出中包含配置项与许可信息；如需再分发，请遵守对应构建的许可条款（LGPL 需保留版权声明、提供可替换的库/说明；GPL 构建则分发物整体受 GPL 约束）。QuickCut 仅以独立进程方式调用 `ffmpeg.exe` / `ffprobe.exe`，未修改 FFmpeg。
- **yt-dlp**（在线视频模块）：由 yt-dlp 项目提供（Unlicense），以独立 `yt-dlp.exe` 子进程方式调用，随包携带并可在软件内单独更新；仅用于解析/下载用户有权访问的公开内容，不绕过 DRM 或访问权限。
- **LibVLC / LibVLCSharp**：LibVLC 由 VideoLAN 提供，遵循 LGPL-2.1+；LibVLCSharp 为 MIT/LGPL 双许可（详见其 NuGet 包内 LICENSE）。QuickCut 通过 NuGet 包引用，未修改其二进制。
- **QuickCut 自身**：仅调用上述外部工具与库，不包含其源代码。

## 6. 常见问题

**提示“找不到 FFmpeg”/版本检测失败？**
在设置里点「检测」查看具体错误；确认 `ffmpeg.exe` 与 `ffprobe.exe` 在同一目录且能独立运行（CMD 里执行 `ffmpeg -version` 有输出）；发布版请确认 `tools\ffmpeg\bin\` 里的文件完整（含 DLL）。

**能否只指定 ffmpeg 不指定 ffprobe？**
可以。此时 ffprobe 默认取 ffmpeg 同目录的 `ffprobe.exe`。

**导出的片段比输入还大？**
Stream Copy 不重新编码，仅重新封装；由于封装头、索引等差异，文件大小略有波动属正常。若明显异常，检查是否使用 `-movflags +faststart`（会重写文件尾部索引）以及源文件时长。
