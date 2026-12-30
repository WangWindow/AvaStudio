# Windows 视频播放与排查

## 选择渲染方式

日常播放建议使用“设置 → 视频渲染 → 自动”。如果视频区域黑屏或闪烁，选“兼容”，完全退出后重新打开。兼容模式关闭视频硬解和共享纹理，窗口本身仍可使用 GPU。高分辨率视频使用软件解码可能会增加 CPU 占用。高画质模式会增加缩放和着色器计算，低功耗显卡上卡顿时可切回自动。旧版原生窗口设置会迁移到自动，原有高画质偏好会保留。

如果整个界面也有显示问题，完全退出 AvaStudio，在解压后的程序目录中打开 PowerShell，临时让整个窗口使用软件合成。

```powershell
$env:AWAUI_RENDERER = 'software'
.\AvaStudio.exe
```

要排查自动选择的结果，先退出程序，另开一个 PowerShell 窗口，在同一目录运行下面的命令，然后打开有问题的视频。环境变量只影响当前终端及其启动的进程。源码构建的程序名为 `AvaStudio.Desktop.exe`。

```powershell
$env:AVASTUDIO_VIDEO_LOG = '1'
.\AvaStudio.exe
Get-Content "$env:LOCALAPPDATA\AvaStudio\logs\video.log" -Tail 40
```

日志默认关闭。开启时记录适配器标识、播放阶段、进度、尺寸和回退原因，不记录播放文件名。复现问题时可同时记下显卡和驱动版本、编码格式、分辨率、所选模式以及在哪一步出现异常。

| 日志内容 | 含义 |
| --- | --- |
| `present d3d11` | libmpv 已把画面渲染到 AwAUI 导入的 D3D11 共享纹理。 |
| `present bitmap` | 通过 CPU 可读的位图交给 AwAUI 合成。 |
| `hwdec=no` | libmpv 报告正在软件解码。`unknown` 表示读数暂不可用。解码方式和画面合成方式可以不同。 |
| `fallback` | 初始化或渲染设备出现错误，本次运行改用位图。 |

## 为什么保留 libmpv

AvaStudio 已随包分发 [libmpv 0.42.0](https://github.com/WangWindow/libmpv-bundles/releases/tag/v0.42.0)。复用这套引擎可以沿用现有 ZIP、MSI、音轨和队列逻辑，也能直接在发布程序里验证 HEVC、MKV 等媒体。没有增加新的播放器运行库。

本次也检查了 [AwAUI.Media.Win32 的实现](https://github.com/AwAUI/AwAUI/blob/fcfd2bfaa01a3bb81a24bc522a16bae57586f450/src/Media/AwAUI.Media.Win32/Win32MediaBackend.cs)。该版本通过 Media Foundation 的 MFPlay 接口和子窗口显示视频，可播放的格式取决于系统可用的解码器。微软的 [UpdateVideo 文档](https://learn.microsoft.com/windows/win32/api/mfplay/nf-mfplay-imfpmediaplayer-updatevideo)还要求在窗口重绘和尺寸变化时更新视频区域。切换引擎仍需处理子窗口布局与重绘，且会改变格式支持。本次直接改进共享纹理和位图合成。

## 渲染与恢复

- 在可用的 D3D11 硬件上，libmpv 通过 [D3D11 render API](https://github.com/mpv-player/mpv/blob/v0.42.0/include/mpv/render_d3d11.h) 在独立设备上绘制，AwAUI 通过 [GPU 互操作接口](https://github.com/AwAUI/AwAUI/blob/fcfd2bfaa01a3bb81a24bc522a16bae57586f450/src/AwAUI.Graphics/Interop/GpuInterop.cs) 导入双缓冲共享纹理。DXGI 键控互斥量协调读写，视频和浮动控件位于同一窗口。
- 没有硬件适配器时，默认避开用 CPU 模拟 D3D11 的 WARP。软件路径按片源显示尺寸与视口比例取较小尺寸，限制在 2560 × 1440 内。普通模式把放大交给合成器。高画质路径最多让 libmpv 放大到原宽高的四倍。
- 只保留一个待处理的渲染请求。收起播放界面时跳过帧转换，展开或暂停后缩放时可重绘。连续播放中的纯进度更新最多每秒十次，暂停、跳转完成和换片立即通知。仅播放音乐时不创建视频设备。
- D3D11 初始化失败时重新用软件选项启动 libmpv。播放中检测到设备丢失时只尝试一次软件恢复，保留队列、音量、静音、进度和暂停状态。如果用户已经换片，恢复逻辑不会重新加载旧文件。

## 验证范围

[1.0.3 基线检查](https://github.com/WangWindow/AvaStudio/actions/runs/52671492841)中，旧的原生子窗口在普通、缩放、全屏和还原四个阶段共 105 次采样全部为黑色，三条播放历史和时长却都正确。旧默认位图路径在相同测试中能够显示画面。

[改动后的同规格 H.264 检查](https://github.com/WangWindow/AvaStudio/actions/runs/52675151424)覆盖自动、强制共享纹理、兼容、高画质和强制软件窗口五种配置。首帧出现后，各阶段合计 594 次动态画面采样均未读到黑色。暂停后缩放能保留静止画面，恢复播放后颜色继续变化。

两次运行都在 Windows Server 2025 x64 托管虚拟机上，使用 NativeAOT 发布程序和 160 × 90、24 fps 的变色网格。普通窗口客户区为 944 × 612，默认模式下进程工作集从 171.8 MiB 降到 93.7 MiB。两次运行使用不同虚拟机，且新版自动避开了 CPU 模拟的 GPU。这些读数只反映该测试环境。

[持续集成脚本](../scripts/windows/Test-Playback.ps1)会检查实际像素、播放历史、渲染路径和退出状态。强制 D3D11 时可在 WARP 上验证共享纹理。单点采样不能排除短暂闪烁，也不能验证物理显卡的硬解、4K/HDR 实际负载、驱动重置或 Arm64 设备表现。详见[测试素材及复现方式](../AvaStudio.Tests/Fixtures/README.md)。

按照 [README](../README.md) 放置本机的私有 libmpv 后，运行 `dotnet test AvaStudio.slnx -c Release -p:TestPlayback=true` 可附加[播放恢复测试](../AvaStudio.Tests/PlaybackRecoveryTests.cs)。测试使用临时配置和真实播放会话，模拟设备创建失败、播放中失效和暂停时失效，检查恢复位置、音量、静音和队列。默认的单元测试无需安装 libmpv。
