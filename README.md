# QuickCut · 视频粗剪工具

[![Build & Release](https://github.com/sakana9826/QuickCut/actions/workflows/build.yml/badge.svg)](https://github.com/sakana9826/QuickCut/actions/workflows/build.yml)
[![最新构建](https://img.shields.io/github/v/release/sakana9826/QuickCut?label=%E6%9C%80%E6%96%B0%E6%9E%84%E5%BB%BA)](https://github.com/sakana9826/QuickCut/releases/latest)

> 让用户只需要看视频、按快捷键、选标签，剩余工作（命名、编号、批量流复制导出、进入下一个视频、保存进度）全部交给软件。

QuickCut 是一个 Windows 桌面端的**视频粗剪 + 批量导出**工具：它不做好莱坞式的多轨剪辑，只专注于一件事——把长视频/旅拍素材快速浏览一遍，用快捷键标出要保留的片段，选好标签，然后一键把片段以 **FFmpeg Stream Copy（不重新编码）** 的方式批量导出成规范命名的独立文件。

当前版本：**1.3.3**（进度条平滑过渡、粗剪页移除「放弃当前视频」、设置自动预填 FFmpeg 路径、一键从浏览器获取 Cookie、精简界面文案）

> **下载安装包**：到 [Releases 页面](https://github.com/sakana9826/QuickCut/releases/latest) 下载 `QuickCut-win-x64.zip`，解压后双击 `QuickCut.exe` 即可（自包含，无需安装 .NET）。
> 固定下载链接：`https://github.com/sakana9826/QuickCut/releases/download/latest/QuickCut-win-x64.zip`

![粗剪页](docs/screenshots/02_粗剪页_已加入片段.png)

---

## 一、功能总览

| 模块 | 能力 |
|---|---|
| 侧边栏导航（v1.3.0 重构） | 左侧可折叠侧边栏（212px ↔ 64px 平滑动画）只保留 **全部任务（首页）**、**标签管理**、**设置** 三项与收起/展开按钮；不再有「本地视频」「在线视频」两个独立入口；当前页高亮、图标导航、悬停 Tooltip、记住收起状态；所有页面共享侧边栏，主区域自动调整宽度、不遮挡播放器 |
| 统一新建任务入口（v1.3.0 新增，v1.3.1 / v1.3.2 调整） | 首页右上角唯一的 **「＋ 新建任务」**：鼠标悬停或点击展开下拉菜单选择任务来源（本地视频 / 在线视频），菜单自动右对齐按钮且不会超出屏幕；选择后直接进入对应来源配置，只展示所选来源的选项（v1.3.2 起移除弹窗内多余的「返回上一步」，可随时「取消」后重新选择）；本地视频：选输入/输出文件夹、递归选项、扫描并展示结果、确认创建；在线视频：粘贴链接 → 用 yt-dlp 解析并展示标题/作者/平台/时长/清晰度 → 选视频或仅音频模式及对应格式（原始最佳 / MP3 / M4A / WAV）→ 确认创建；复用现有 `LocalTaskService` 与 `IMediaDownloadService`，创建后更新首页任务列表 |
| 右侧抽屉（v1.3.0 新增，v1.3.1 / v1.3.2 修复） | 标签管理与设置从侧边栏或页面内快捷入口打开时以右侧抽屉滑入（宽 700px，不占满窗口），带遮罩与关闭按钮，支持点击遮罩 / `Esc` / 关闭按钮关闭；**不导航、不销毁当前页面**，不丢失播放位置、任务状态与滚动位置；打开时临时隐藏 LibVLC 原生预览窗口，避免视频画面盖住抽屉；直接复用原有 `TagManagerViewModel` / `SettingsViewModel` 与保存读取逻辑 |
| 删除视频到回收站 / 确认免弹（v1.3.2 新增，v1.3.3 调整） | 粗剪页底部提供「删除视频」按钮：二次确认后把当前原始视频文件（在线任务为下载缓存文件）**移入 Windows 回收站**（可还原，不永久删除），清理未导出片段记录与缩略图、保留已成功导出的片段与磁盘文件，并自动加载下一个视频或返回首页；v1.3.3 起粗剪页不再显示「放弃当前视频」按钮（任务级「放弃任务」仍在首页任务卡片保留）。设置中新增「跳过二次确认弹窗」，任意确认弹窗也带「本次软件运行期间不再弹出确认提醒」勾选框；错误/结果提示不受影响 |
| 统一任务列表 | 首页「我的处理任务」纵向卡片列表：本地文件夹任务、旧版单一本地项目、在线视频与在线音频任务全部混排在同一列表，默认按最近操作时间倒序；顶部统计「全部 / 处理中 / 待继续 / 已完成」可点击筛选，排序支持「最近使用 / 创建时间 / 处理中优先 / 已完成优先」；卡片显示任务名、来源类型、本地路径或平台/作者、视频/音频数量、模式、当前处理状态、下载或粗剪进度、已完成片段数量、最近操作时间与「继续处理」按钮；状态覆盖等待处理、正在下载、下载完成、正在粗剪、等待导出、正在导出、已暂停、下载失败、导出失败、已完成、已放弃并以颜色区分；「继续处理」仅恢复该任务自己的视频列表/播放位置/未导出片段或在线缓存/模式/标签/待导出片段，不串用其它任务状态、不重复下载完整缓存、不覆盖已成功导出的文件；支持放弃任务、删除任务，允许多个未完成任务并存 |
| 文件夹导入 | 选择输入/输出文件夹、是否递归子文件夹；支持 MP4 / MOV / MKV / AVI；按自然排序（`1, 2, 10`）加载 |
| 在线视频解析 | 在线视频页：粘贴 YouTube（含 Shorts）/ Bilibili / 小红书 / 抖音 / TikTok 链接 → 自动识别平台 → yt-dlp 解析标题、作者、时长、封面与可用清晰度 → 选清晰度下载（默认最佳画质）→ 音视频分离时 FFmpeg 合并（优先保持原始编码）→ FFprobe 校验 → 自动进入**同一套**本地粗剪流程；支持多链接队列、下载进度/速度/剩余时间、取消与断点续传、失败重试、下载历史与重启恢复；独立缓存目录（`Cache/{Downloads,Thumbnails,Temp}`）与清理/容量上限；可选浏览器 Cookie 授权或 Cookie 文件（仅本地使用，不写日志）；本地粗剪不依赖该模块，断网可正常使用 |
| 在线视频 / 仅音频双模式（v1.2.0 新增） | 链接输入区可切换 `[视频模式] [仅音频模式]`（默认视频模式，先选模式再解析）；仅音频模式用 yt-dlp `bestaudio` 只下载最佳音频流，获取音频时长/标题/作者，显示格式/大小/进度/速度/剩余时间，支持取消/重试/缓存/任务恢复；音频格式支持「原始最佳音频（默认，保留原编码） / MP3 / M4A / WAV」，仅在选择转码格式时调用 FFmpeg 转换；同一链接的视频版与音频版各自独立成任务；设置中可配置默认音频格式 |
| 音频粗剪（v1.2.0 新增） | 仅音频任务下载后直接进入音频粗剪界面：沿用 `Space` / `I` / `O` / `Enter` / `Esc` / `←→` / `Shift+←→` 快捷键（←→ 步进 200ms），显示音频播放器信息、FFmpeg 生成的波形图（点击波形定位）、进度、入点、出点、片段时长与片段列表；片段命名复用标签系统 `原视频名称_标签1_标签2_编号.音频扩展名`，独立编号从 `001`；音频导出用 FFmpeg 截取并优先**音频流复制**（`-vn -c:a copy`），无法流复制时明确提示关键帧/编码帧限制，并预留 `IPreciseAudioExportService` 精确重编码扩展接口；共享片段/标签/任务调度框架，视频与音频分别使用适合自身媒体类型的播放与导出路径 |
| 首页 | 旧版单项目统计（待处理 / 已处理数量、已确认片段数、上次处理进度）仍保留并在「本地视频」作用域与空状态下显示；FFmpeg / FFprobe 版本检测与状态 |
| 视频播放 | LibVLC 内嵌播放（画面真正嵌在窗口预览区，不会弹独立窗口）；Space 播放/暂停、←/→ 逐帧、Shift+←/→ 快进/快退 1 秒、拖动时间轴、点击时间轴定位 |
| I/O 标记 | `I` 设入点、`O` 设出点、`Esc` 清除标记；鼠标拖动时间轴上的握柄可调整入/出点；实时显示起止时间与区间时长；入点/出点校验（无入点不能设出点、出点必须晚于入点、时长为正、不越界） |
| 片段确认 | `Enter` 打开确认窗：迷你预览、起止/时长、关键帧对齐后的实际导出行、自动文件名、标签多选/搜索/记住上次选择、重叠提示；确认后只入列，不立即导出 |
| 标签系统 | 11 个默认标签（Aload、Bload、风景、室内、室外、夜景、白天、活动、美食、人物、其他）；可多选、自定义增/删/改、颜色、排序、是否参与命名、预设组合 |
| 自动命名 | `原视频名称_标签1_标签2_编号.扩展名`；每个原视频独立编号从 `001` 按确认顺序递增；删除片段后编号不重排；过滤 Windows 非法字符 |
| 批量导出 | 「完成当前视频」自动按列表顺序批量导出；默认且**只用** FFmpeg Stream Copy；关键帧对齐并如实显示实际导出行；先写临时文件→校验→原子改名；不覆盖已有文件（重名自动追加 `_2`、`_3`…并提示）；失败不阻断其它片段；可随时安全取消；结束后显示成功/失败数量，失败/取消的片段可单独或一键重试 |
| 自动流转 | 当前视频全部片段导出成功后自动进入下一个视频并继续播放；没有片段的视频给出确认后可跳过；全部结束后回到首页展示统计 |
| 放弃当前视频（v1.2.0 新增，v1.3.3 移除入口） | 粗剪页底部不再显示「放弃当前视频」按钮（v1.3.3 按用户要求去掉，避免与「删除视频」混淆）；需要移除任务时可在首页任务卡片点击「放弃任务」：二次确认后取消未执行的导出、删除未导出片段记录与缩略图、**保留已成功导出的片段与原始视频文件**，在线任务同时释放缓存引用 |
| 持久化 | SQLite 保存输入/输出目录、视频列表与状态、当前视频、播放位置、进行中的入/出点、已确认片段、标签、文件名、导出任务状态与错误信息；异常退出后重启可恢复；v1.2.0 新增 `tasks` 任务表与 `videos.task_id` 任务归属，旧数据库启动时自动迁移（补列/建表/建索引），已有视频、片段、标签与设置保持不变 |
| 设置 | 默认输入/输出文件夹、递归扫描、默认标签预设、默认播放速度、默认音频格式、自动保存、界面主题（深色 / Midnight）、FFmpeg / FFprobe 路径（打开设置自动预填当前实际路径）与版本检测、在线视频（在线导出文件夹、浏览器 Cookie + **一键从浏览器获取 Cookie** / Cookie 文件、yt-dlp 路径、缓存上限、代理、清除 Cookie 配置） |
| 界面 | 深色现代风格 + 紫色强调色；适配 1920×1080 与 2560×1440；快捷键优先，同时所有主要操作都有明确视觉反馈（状态栏、Toast、平滑进度条、结果面板、任务状态颜色） |

**有意不做**：多轨道时间线、调色、转场、特效、字幕、AI 识别、云端同步、复杂转码参数、默认精确重编码截取（音频默认只做流复制，精确重编码仅预留扩展接口 `IPreciseAudioExportService`）。

---

## 二、快捷键（仅在粗剪工作状态生效）

| 按键 | 作用 |
|---|---|
| `Space` | 播放 / 暂停（暂停后直接再播放会从暂停位置继续） |
| `←` / `→` | 逐帧后退 / 前进（暂停时生效，使用真实帧时间戳，VFR 也不会假定固定帧率） |
| `Shift+←` / `Shift+→` | 快退 / 快进 1 秒 |
| `I` | 在当前位置设置入点 |
| `O` | 在当前位置设置出点（没有入点、或不晚于入点时会拒绝并提示） |
| `Enter` | 打开片段确认窗（无有效区间时提示，不弹窗） |
| `Esc` | 清除当前入点与出点（确认窗内为取消并关闭） |

粗剪页没有任何文本输入框，并且对粗剪视图禁用了输入法；首页/设置/标签管理里的文本框可正常使用中文输入法。导出进行中、结果面板打开、视频分析中时，快捷键不会误触发。

音频粗剪沿用同一套快捷键：`Space` 播放/暂停、`I` / `O` 设入点/出点、`Enter` 确认片段、`Esc` 清除标记；`←` / `→` 与 `Shift+←` / `Shift+→` 以 200ms 为步长微调定位（无视频帧概念）；点击波形图可直接定位播放位置。

---

## 三、快速开始

### 下载安装包（推荐，GitHub 自动打包）

1. 打开 [Releases 页面](https://github.com/sakana9826/QuickCut/releases/latest)，下载 `QuickCut-win-x64.zip`
   （固定链接：`https://github.com/sakana9826/QuickCut/releases/download/latest/QuickCut-win-x64.zip`）。
2. 解压到任意目录（例如 `D:\Tools\QuickCut\`），双击其中的 `QuickCut.exe`。
   这是自包含的 Windows x64 版本：已内置 .NET 运行时、LibVLC、FFmpeg / FFprobe 与 yt-dlp，**不需要安装任何依赖**。
3. 首页右上角点击唯一的 **「＋ 新建任务」**：先选「本地视频」或「在线视频」来源，再按来源填写配置：
   - 本地视频：选择输入/输出文件夹 → 扫描并查看结果 → 确认创建任务；
   - 在线视频：粘贴链接 → 解析视频信息 → 选择 `[视频模式]` 或 `[仅音频模式]` 与对应格式 → 确认创建任务。
   左侧侧边栏只保留「全部任务」「标签管理」「设置」，可收起为图标；标签管理与设置以右侧抽屉打开，不离开当前页面。
4. 在首页任务列表点击 **「继续处理」**：本地任务进入粗剪页并恢复播放位置与片段；在线任务先下载（若尚未下载）再进入对应的视频或音频粗剪界面（详见 [docs/在线视频说明.md](docs/在线视频说明.md)）。首页底部的「在线下载与缓存」为辅助入口，可查看下载队列、更新 yt-dlp 与清理缓存。
5. 边看边按 `I` / `O` 标记片段，`Enter` 确认并选择标签。
6. 全部标完后点击底部的「完成当前视频」，软件自动批量导出并进入下一个视频；不想继续当前视频时点击「放弃当前视频」，已成功导出的片段与原始文件都会保留。
7. 随时回到首页，在统一任务列表中查看各任务状态、进度与片段数，点击「继续处理」即可从上次进度恢复。

详细图文流程见 [docs/使用说明.md](docs/使用说明.md)。

> 自动打包说明：每次向 `main` 分支推送，GitHub Actions 都会重新编译、运行 137 项单元测试，并把新的自包含包上传到滚动更新的 **latest** Release（下载链接不变）；
> 打 `v*` 标签（如 `v1.1.0`）会额外生成带版本号的正式 Release（`QuickCut-v1.1.0-win-x64.zip`）。
> 每次构建的安装包也会作为 Actions 构建产物保留 30 天。想在本机复现同样的发布目录，执行 `powershell -ExecutionPolicy Bypass -File scripts\publish.ps1` 即可（会自动随包携带 FFmpeg 与 yt-dlp）。

### 从源码构建

环境要求：Windows 10/11 x64、.NET 10 SDK、FFmpeg/FFprobe（源码调试时可用系统已安装版本，发布版随包携带）；在线视频功能需要 yt-dlp（发布版随包携带，也可在设置中指定或用页面上的「更新 yt-dlp」独立升级）。

```powershell
# 编译
dotnet build QuickCut.sln -c Debug

# 运行单元测试（137 项）
dotnet test tests\QuickCut.Tests\QuickCut.Tests.csproj -c Debug

# 发布（自包含 + 随包携带 FFmpeg / yt-dlp）
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1

# 仅调试启动
dotnet run --project src\QuickCut.App\QuickCut.App.csproj
```

FFmpeg 来源与许可说明见 [docs/FFmpeg依赖说明.md](docs/FFmpeg依赖说明.md)。

---

## 四、项目结构

```
QuickCut.sln
├─ src/
│  ├─ QuickCut.Core/              纯业务逻辑（无 UI、无 IO 细节依赖）
│  │  ├─ Models/                  VideoItem、ClipItem、TagDefinition、AppSettings、MediaInfo、ProjectTask（任务/状态/TaskBoardItem）、枚举…
│  │  ├─ Abstractions/            仓储、导出器、分析器、对话框、波形、精确音频导出扩展等接口（Contracts.cs）
│  │  ├─ Services/                自然排序、合法性校验、命名服务、关键帧导出规划、音频区间规划（AudioClipPlanner）、路径安全、项目同步、本地任务服务（LocalTaskService）、任务看板投影（TaskBoardService）、默认标签…
│  │  └─ OnlineMedia/             在线视频模块（平台无关）
│  │     ├─ Models/               OnlineMediaInfo / MediaFormat / DownloadTask（含 MediaMode / AudioFormat）/ 平台与错误枚举
│  │     ├─ Resolver/             IOnlineMediaResolver（DetectPlatform / GetVideoInfo / GetAvailableFormats / DownloadAsync / CancelDownload / GetDownloadStatus）
│  │     ├─ Services/             IMediaDownloadService、IMediaQueueService、IMediaCacheService、IYtDlpTools 等接口
│  │     ├─ OnlineUrlParser.cs    链接提取与平台识别（YouTube / Bilibili / 小红书 / 抖音 / TikTok）
│  │     ├─ OnlineErrorMapper.cs  把 yt-dlp / FFmpeg 错误翻译成普通用户能看懂的提示（详情保留在日志）
│  │     └─ OnlineFileName.cs     文件名清理、下载状态文案
│  ├─ QuickCut.Infrastructure/    具体实现
│  │  ├─ Data/                    SQLite 仓储（WAL 模式、事务、迁移：videos.task_id / tasks 表）
│  │  ├─ Media/                   FFprobe 分析（支持纯音频）、FFmpeg Stream Copy 导出（视频/音频流复制）、波形生成（FfmpegWaveformService）、缩略图、FFmpeg 工具解析
│  │  ├─ OnlineMedia/             yt-dlp 解析器与进程封装（bestaudio / --extract-audio）、SqliteOnlineTaskStore、MediaDownloadService、MediaQueueService、MediaCacheService
│  │  └─ Processes/               进程封装（超时、取消、输出捕获）
│  └─ QuickCut.App/               WPF 客户端（MVVM + 依赖注入）
│     ├─ MainWindow.xaml          标题栏 + 可折叠侧边栏 + 页面宿主 + 右侧抽屉（遮罩与滑入动画）
│     ├─ ViewModels/              Home（统一任务列表）/ TaskCard / NewTaskDialog（两步式新建任务）/ Cut（视频与音频粗剪）/ ClipConfirm / Online / OnlineItem / Settings / TagManager…
│     ├─ Views/                   首页任务列表、粗剪页（含音频波形面板）、新建任务弹窗、设置面板/抽屉、标签管理面板/抽屉、在线队列辅助页、确认窗、消息窗
│     ├─ Services/                LibVLC 播放封装、预览嵌入、主题、对话框、自动演示/自测
│     ├─ Themes/                  Dark / Midnight 两套资源字典
│     └─ Infrastructure/          ObservableObject、命令、转换器（任务状态配色）、图片加载
├─ tests/
│  └─ QuickCut.Tests/             xUnit 单元/集成测试（137 项，含在线模块解析、错误映射、任务存储、下载/缓存/队列与缓存隔离，以及 v1.2 任务隔离/放弃/任务看板/旧库迁移/音频模式/音频导出参数）
├─ scripts/
│  ├─ make-test-media.sh          生成测试素材（本地 / CI 验证用）
│  └─ publish.ps1                 Windows 发布脚本（随包携带 FFmpeg 与 yt-dlp）
├─ .github/
│  └─ workflows/build.yml         GitHub Actions：编译 → 单元测试 → 自包含打包（含 FFmpeg/yt-dlp）→ 上传 Release
├─ docs/
│  ├─ 使用说明.md
│  ├─ 在线视频说明.md
│  ├─ FFmpeg依赖说明.md
│  ├─ 测试报告.md
│  └─ screenshots/                界面与流程截图
└─ artifacts/publish/win-x64/     发布产物（运行 scripts\publish.ps1 生成）
```

设计要点：

- **UI / 业务分离**：`Core` 不引用任何 UI 或 FFmpeg 细节；`Infrastructure` 通过接口注入；`App` 只做状态编排。
- **MVVM + DI**：所有服务在 `App.xaml.cs` 组合根注册；ViewModel 通过构造函数注入，便于测试与替换。
- **异步不阻塞 UI**：视频分析、缩略图、导出、FFmpeg 检测全部 `async`；导出进度通过 `IProgress` 回到 UI 线程。
- **播放与导出互不干扰**：导出使用独立的 FFmpeg 进程读取原视频，播放器只读同一文件，互不写冲突；导出期间暂停预览播放以节省资源。

---

## 五、数据与文件组织

- 数据目录：`%LOCALAPPDATA%\QuickCut\`（可用环境变量 `QUICKCUT_DATA_DIR` 覆盖）
  - `quickcut.db`：SQLite 数据库（视频、片段、标签、预设、设置、项目状态、任务 `tasks`、在线下载任务 `download_tasks`）
  - `thumbnails/`：片段缩略图缓存
  - `thumbnails/waveforms/`：音频波形 PNG 缓存（按文件路径/大小/修改时间哈希命名，可随时清理）
  - `logs/quickcut-YYYYMMDD.log`：Serilog 日志（不会记录 Cookie 内容）
  - `Cache/Downloads/`：在线视频 / 音频下载文件（按下载任务 ID 分子目录，完成后按视频标题命名）
  - `Cache/Thumbnails/`：在线视频封面缩略图缓存
  - `Cache/Temp/`：临时文件（yt-dlp 更新下载、合并中间文件等）
  - `tools/yt-dlp/yt-dlp.exe`：通过页面「更新 yt-dlp」下载的新版本（优先于随包版本）
- 在线视频与本地视频共用 `videos` 表（`source` 区分 `local` / `online`），因此粗剪、标签、编号、导出完全同一套逻辑；清理在线缓存时，**仍被粗剪项目或队列引用的文件不会被删除**。
- 多任务（v1.2.0）：新增 `tasks` 表（`id / name / task_type / media_type / source / output_dir / recursive / status / progress / current_item_id / last_error / created_at / updated_at / last_accessed_at`），`videos.task_id` 标记视频归属哪个本地文件夹任务。旧版「单一本地项目」（`task_id IS NULL` 的本地视频）保持原样并继续可用；`download_tasks` 新增 `media_mode` / `audio_format` 列。
- **数据库迁移**：启动时先执行 `CREATE TABLE IF NOT EXISTS`，再用 `PRAGMA table_info` 检查并 `ALTER TABLE ADD COLUMN` 补齐旧库缺失的列（`videos.source / online_task_id / platform / task_id`、`download_tasks.media_mode / audio_format`），随后创建依赖新列的索引（`idx_videos_task`）。旧数据库升级后原有视频、片段、标签、设置与在线任务全部保留，可直接继续使用。
- 导出片段统一放在输出文件夹根目录，**不建子文件夹**；原视频始终保留在输入文件夹，软件不会修改或删除原视频（「放弃当前视频」也不会删除原始文件或已成功导出的片段）。
- 输出文件夹不能与输入文件夹相同、也不能互相包含，防止覆盖原素材。
- 导出临时文件命名：`<片段名>.quickcut-tmp-<guid>.<扩展名>`，成功校验后原子改名为正式文件名；失败/取消时自动清理，不留下“伪成功文件”。
- 音频片段：文件名沿用 `原视频名称_标签1_标签2_编号.<音频扩展名>`，扩展名取自源音频（保留原始编码时）或所选转换格式（mp3 / m4a / wav）；导出以音频流复制为主，范围不做视频关键帧对齐。

### 任务状态

| 状态 | 含义 |
|---|---|
| 等待处理 | 已创建任务，尚未开始粗剪 / 下载 |
| 正在下载 | 在线任务由 yt-dlp 下载中（含合并、转换音频阶段） |
| 下载完成 | 在线任务已下载并通过 FFprobe 校验，等待进入粗剪 |
| 正在粗剪 | 正在处理该任务中的某个视频 / 音频 |
| 等待导出 | 片段已确认入列，等待批量导出 |
| 正在导出 | 正在导出片段 |
| 已暂停 | 上次异常退出或中途离开，可点击「继续处理」恢复 |
| 下载失败 | 在线下载失败，保留原因可重试 |
| 导出失败 | 存在导出失败的片段，可重试 |
| 已完成 | 所有视频均已处理且片段导出成功 |
| 已放弃 | 任务被放弃；已成功导出的片段与原始文件保留 |

### 片段状态

| 状态 | 含义 |
|---|---|
| 尚未导出 | 已确认入列，尚未导出 |
| 正在导出 | 正在或曾写入临时文件；若程序异常退出，重启后会恢复为「导出失败（上次导出被意外中断）」而不是误判为成功 |
| 已成功导出 | 文件已通过校验并改名到位；之后其它片段失败也不会删除它 |
| 导出失败 | 保留任务与具体原因，可重试 |
| 已取消 | 取消时尚未开始或正在执行并被安全中止；可重试 |

---

## 六、验证与测试

- **单元/集成测试**：137 项全部通过（真实 FFmpeg 导出校验、取消、失败不阻断、重名不覆盖、VFR、SQLite 持久化、恢复逻辑、命名规则，在线模块的链接识别、yt-dlp JSON 解析与清晰度选择、错误友好化、任务持久化与中断恢复、缓存命中复用、缓存清理保护、下载取消续传、统一媒体记录；v1.2 新增：多任务视频隔离、放弃任务只删未导出片段并保留已导出记录、任务看板投影与状态统计、旧库自动迁移、`download_tasks` 媒体模式迁移、音频格式归一化、音频区间规划不做关键帧对齐、音频导出参数使用音频流复制且不映射视频、仅音频模式下载生成纯音频视频记录、音频格式切换校验）。GitHub Actions 每次推送都会下载 FFmpeg / yt-dlp、生成测试素材并重跑全部单元测试，测试不通过则不会打包发布。
- **端到端自动化**（真实窗口 + 真实键盘注入 + 截图留证）：
  - `full` 场景 **98/98** 通过（完整主流程）
  - `dialog` 场景 **12/12** 通过（确认窗反复开关 + 预览播放器安全释放 + Shift 快进）
  - `cancel` 场景 **16/16** 通过（长视频 4 片段导出中途取消 → 结果面板 → 重试全部成功）
  - `crash_part1` + `crash_verify` 通过（强杀进程模拟断电 → 重启恢复视频、片段、进行中的入点、播放位置并继续播放）
  - `online` 场景（真实公开视频，Bilibili 单视频 **22/22**、Bilibili 双视频队列 **25/25**、TikTok **22/22**、YouTube（手动选 360p）**23/23**）：解析元数据/清晰度 → 下载/合并 → FFprobe 校验 → 进入同一粗剪页播放 → I/O/Enter 原有快捷键打点 → 原有命名与导出 → 自动下载并进入下一个视频
  - `settings_online` 场景 **10/10**（在线设置保存/回显/清除 Cookie）、`online_recover` 场景 **8/8**（重启后恢复队列、缩略图、缓存与粗剪队列）
  - `ui_v133` 场景 **14/14**（设置预填 FFmpeg / FFprobe 路径、一键从浏览器获取 Cookie 且明确选择的浏览器不会被自动切换、粗剪页移除「放弃当前视频」、粗剪页使用平滑进度条 `SmoothProgressBar`）
  - 发布版（`artifacts\publish\win-x64\QuickCut.exe`，使用随包 yt-dlp）复跑 `online` 22/22、`cancel` 16/16、`dialog` 12/12；从 GitHub Releases 下载解压的 `v1.1.0` 安装包同样通过 `online` 22/22、`dialog` 12/12、`cancel` 16/16
- 详细结果、截图清单与开发中定位/修复的典型问题见 [docs/测试报告.md](docs/测试报告.md)。

复现自动化测试（调试版，需先编译）：

```bash
set QUICKCUT_DATA_DIR=<临时数据目录>
set QUICKCUT_TEST_MEDIA=<测试素材目录>
QuickCut.exe --autotest full <输出目录>
```

---

## 七、已知边界与说明

- 导出采用 Stream Copy：视频入/出点会向外对齐到最近的关键帧（界面会显示实际导出行 `实际导出区间`），不会为了精确到帧而重新编码；这是规格要求的行为。
- 音频导出同样优先音频流复制（`-vn -map 0:a:0 -c:a copy`），截取精度受音频帧/容器限制；若所选容器无法流复制会明确提示失败原因，不偷偷重编码。需要帧级精确音频时可通过 `IPreciseAudioExportService` 扩展接入重编码实现（当前未启用）。
- 音频波形由 FFmpeg `showwavespic` 生成 PNG 并缓存到 `thumbnails/waveforms/`；生成失败（缺少 FFmpeg、极端损坏文件）时界面退化为无波形面板，不影响播放、打点与导出。
- 个别封装（例如某些特殊 MOV 编码）在流复制到目标容器时可能被 FFmpeg 拒绝，软件会显示 FFmpeg 的具体错误原因，保留任务供重试或更换处理方式，不会偷偷重新编码，也不会生成残缺的“成功”文件。
- 取消导出只取消尚未开始的任务，正在执行的片段会先尝试让 FFmpeg 优雅退出（发送 `q`），超时再结束进程树并清理临时文件。
- 极慢的磁盘/网络盘下分析视频可能需要数秒，此时界面显示“正在分析视频…”，快捷键暂不响应。
- 第一阶段不含字幕、转场、多轨、调色、AI 识别等能力。
- 在线视频能力由 yt-dlp 提供：仅支持公开内容，不绕过 DRM / 付费墙 / 访问权限；遇到平台登录或人机验证时，在设置中授权浏览器 Cookie 或导入 Cookie 文件后重试；部分平台在不同网络环境需要代理（设置中可选）。平台策略随时可能变化，可通过页面「更新 yt-dlp」或更新安装包获得最新解析能力。

---

## 八、许可与致谢

- 本项目代码：可自由用于个人与商业项目。
- 播放内核：[LibVLCSharp](https://github.com/videolan/libvlcsharp) + [VideoLAN LibVLC](https://www.videolan.org/vlc/)（LGPL-2.1+）。
- 媒体处理：[FFmpeg](https://ffmpeg.org/) / FFprobe（随包分发的版本及其许可请以 `ffmpeg -version` 输出为准，详见 [docs/FFmpeg依赖说明.md](docs/FFmpeg依赖说明.md)）。
- 数据库：[Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/)；日志：[Serilog](https://serilog.net/)。
