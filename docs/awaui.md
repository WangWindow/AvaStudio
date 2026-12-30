# AwAUI 桌面版迁移与实测

## 设计依据

[Screenbox](https://github.com/huynhsontung/Screenbox) 把资料库浏览和播放控制放在同一个窗口内。AvaStudio 参考了它的侧栏、最近播放封面、常驻底栏和沉浸播放之间的关系，用 C# 组件和 CSS 重新实现。项目沿用自己的图标和媒体数据，截图使用本地合成的演示素材。

| 需求 | 实现与取舍 |
| --- | --- |
| 在浏览时保持播放 | 240 像素导航栏可折叠为 56 像素图标栏。窄窗口改用抽屉，播放栏保留核心控制。 |
| 大型资料库滚动 | AwAUI 的 `ItemsRepeater` 按可见区域创建行和卡片。进度、时间和音量分别更新，播放时不反复构建资料库。 |
| 播放栏随封面变化 | 在已解码位图上采样 8 × 8 个点，分别计算两种底色，切歌或切换主题时更新。 |
| 非阻塞播放 | 继续使用私有 libmpv 及其事件线程。软件路径在后台交替写入两块位图，合并重复的帧请求。播放界面收起后跳过不必要的帧转换。 |
| 视频与控件 | [Windows](windows-video.md) 通过共享纹理或位图把视频和控件合成在同一窗口。Linux X11 的 GLX 路径仍在专用线程上绘制到子窗口，显示控制栏时为其留出空间。 |

界面使用 [AwAUI 0.3.32](https://www.nuget.org/packages/AwAUI/0.3.32)。视频路径对应这个版本的 [GpuViewport](https://github.com/AwAUI/AwAUI/blob/fcfd2bfaa01a3bb81a24bc522a16bae57586f450/src/AwAUI.UI/Nodes/GpuViewport.cs)、[NativeViewHost](https://github.com/AwAUI/AwAUI/blob/fcfd2bfaa01a3bb81a24bc522a16bae57586f450/src/AwAUI.UI/Nodes/NativeViewHost.cs) 和 [libmpv 渲染 API](https://github.com/mpv-player/mpv/blob/v0.42.0/include/mpv/render.h)。

## 本地数据

应用继续使用 Windows 的 `%LOCALAPPDATA%\AvaStudio` 或 Linux 的 `$XDG_DATA_HOME/AvaStudio`（通常为 `~/.local/share/AvaStudio`）。无需移动媒体文件。设置、播放列表和最近播放沿用原有格式。

- v3 资料库缓存会先显示。首次刷新重新读取标签并保留原加入时间，解决旧 NativeAOT 构建中按反射加载解析器时可能缺失的字段。之后使用 v4 缓存。
- 刷新时按文件大小和修改时间复用标签，单独检查外置封面变化。新增或丢失的封面无需修改音频文件。临时文件写完再替换，同一封面按内容去重。
- Windows 文件路径忽略大小写，Linux 区分大小写。批量加入队列时保持输入顺序，每批只发送一次集合变更通知。
- 最近播放最多记录 30 项，文件成功开始播放后才写入。停用记录会清空列表并删除 `recent.json`。资料库索引、已保存的播放列表和媒体原文件不受影响。

## 首次迁移的性能对比

比较 [原版 b1bf6a5](https://github.com/WangWindow/AvaStudio/commit/b1bf6a53f3ff31a28d30913e73e0aa3db9f344ee) 和 [AwAUI 版 2f102fb](https://github.com/WangWindow/AvaStudio/commit/2f102fbba692c6e06cf5e17f526b17aa4e07f9b8) 的播放器代码。测试使用 Debian 13 x64、.NET SDK 11.0.101、4 核 CPU 配额和无硬件图形设备的 Xvfb 桌面。下表为本次同机中位数，具体结果随主机、驱动、媒体内容和文件系统变化。

| 指标 | 原版 | AwAUI 版 |
| --- | ---: | ---: |
| 首次批量添加 10,000 项 | 389.647 ms | 1.027 ms |
| 重复添加相同的 10,000 项 | 387.188 ms | 1.112 ms |
| 刷新 1,511 个空目录 | 207.307 ms | 19.383 ms |
| NativeAOT 发布文件体积，剔除同一份 libmpv | 44.37 MiB | 15.62 MiB |
| 空资料库首次出现可见窗口 | 195.4 ms | 120.9 ms |
| 窗口可见后 3 秒的进程 RSS | 127.9 MiB | 40.4 MiB |
| 软件播放 CPU，100% 表示占用一个逻辑核心 | 62.0% | 26.3% |
| 软件播放进程 RSS | 199.7 MiB | 108.2 MiB |

### 复现队列与目录测试

在 Linux 上使用同一个[基准程序](../scripts/benchmarks/Program.cs)分别引用两个版本。程序创建独立的临时配置和目录树，结束后清理。下面的命令假定仓库包含原版提交，且相邻的 `AvaStudio-before` 目录尚不存在。

```sh
git worktree add --detach ../AvaStudio-before b1bf6a53f3ff31a28d30913e73e0aa3db9f344ee
dotnet run --project scripts/benchmarks/LibraryBench.csproj -c Release \
  -p:AvaStudioRoot="$PWD/../AvaStudio-before" --artifacts-path "$PWD/artifacts/bench-before"
dotnet run --project scripts/benchmarks/LibraryBench.csproj -c Release \
  -p:AvaStudioRoot="$PWD" --artifacts-path "$PWD/artifacts/bench-after"
```

预热一轮后记录七轮。每轮创建空队列，依次追加一万条唯一的内存记录、重加同一批记录，然后刷新一个根目录、十个子目录和一千五百个叶子目录。结果会核对条目数和目录层级。此测试不计入媒体解码、标签读取和界面绘制。

### 复现桌面测试

1. 在同一台机器用 `dotnet publish AvaStudio.Desktop/AvaStudio.Desktop.csproj -c Release -r linux-x64 --self-contained true -p:PublishAot=true` 构建两个版本，使用同一份 [libmpv v0.42.0](https://github.com/WangWindow/libmpv-bundles/releases/tag/v0.42.0)。发布体积统计可执行文件与所需的渲染库，排除两边相同的 `libmpv/`。
2. 使用 1600 × 1000、24 位色深的 Xvfb 和关闭合成的 Xfwm4。为两版分别指定独立的 `XDG_DATA_HOME`，使用相同字体、深色主题和空资料库，交替颠倒启动顺序。各预热一次，记录九次。用单调时钟从创建进程计到 `xdotool search --onlyvisible --name AvaStudio` 首次命中（约每 10 ms 检查一次），3 秒后读 `/proc/<pid>/status` 的 `VmRSS`，再正常关闭。首次可见仅表示窗口出现，完整首帧和可交互时间未测量。
3. 用同一段 960 × 540、24 fps、H.264、无音轨的 60 秒合成测试图案作为启动参数。设置 `AVASTUDIO_LINUX_VIDEO=software`，界面使用各版本的默认合成方式，窗口统一调整为 1160 × 760。等待 MPRIS 报告 `Playing`，把指针移到窗口外，预热至少 3.2 秒。每版各测五轮，每轮采样 10 秒。用 `/proc/<pid>/stat` 中用户态与内核态 CPU 时间增量之和除以实际经过时间，并记录末尾 RSS。所有轮次的播放位置均前进约 10 秒。
4. 单独以每秒 100 次的频率采样新版画面左上角的动态时间码，8 秒观察到 192 次变化，与 24 fps 片源相符。这个检查用于排除画面停滞，不能代替硬件掉帧统计。

可用 FFmpeg 生成同规格测试片。

```sh
ffmpeg -f lavfi -i 'testsrc2=size=960x540:rate=24:duration=60' -an \
  -c:v libx264 -preset ultrafast -crf 20 -threads 3 -pix_fmt yuv420p test.mp4
```

首次调试时，Mesa 的 llvmpipe 在没有显卡的环境中仍能创建 EGL 上下文。用 CPU 模拟 GPU 做每帧合成的成本很高，因此增加了无图形设备时的自动选择。上述软件播放结果不能推算 Windows、Wayland、4K、HDR、真实 GPU 或硬件解码性能。

## 回归检查

- `dotnet test AvaStudio.slnx -c Release` 覆盖队列去重与删除、缓存升级、并发写封面、历史开关、取消、音频时长、视频像素等行为。
- [PR 检查](../.github/workflows/desktop.yml)在 Windows 和 Linux x64 构建 NativeAOT。Windows 运行发布后的程序，检查[合成视频](../AvaStudio.Tests/Fixtures/README.md)在窗口缩放、全屏、暂停和恢复时的实际画面，同时校验私有运行库、连续三项的播放顺序、时长及退出状态。
- Linux X11 手工与脚本检查包括播放暂停、进度与音量、MPRIS、全屏切换、GLX 和无 GLX 回退、搜索、播放列表、历史开关、损坏文件恢复和快速退出。
