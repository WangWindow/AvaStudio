# 播放测试素材

`colors.mp4` 是 6 秒的无声变色网格，160 × 90、24 fps、H.264。只使用 FFmpeg 的合成图形，不含外部图片、音频或媒体素材。可用下面的命令重新生成。

```sh
ffmpeg -f lavfi -i 'color=c=0x1b4965:s=160x90:r=24:d=6,drawgrid=w=20:h=18:t=2:c=0x62b6cb,hue=h=60*t' -c:v libx264 -preset medium -crf 24 -pix_fmt yuv420p -movflags +faststart -an colors.mp4
```

`colors-1080p.mkv` 使用同样的色相变化，视频为 1920 × 1080、24 fps、HEVC Main 10 的无声合成色块。使用支持 10 位 libx265 的 FFmpeg 生成。

```sh
ffmpeg -nostdin -hide_banner -loglevel error -f lavfi -i 'color=c=0x1b4965:s=1920x1080:r=24:d=6,hue=h=60*t,format=yuv420p10le' -an -c:v libx265 -preset fast -crf 25 -x265-params 'pools=none:frame-threads=2:log-level=error:info=0' -map_metadata -1 -fflags +bitexact -flags:v +bitexact colors-1080p.mkv
```

[Windows 测试](../../scripts/windows/Test-Playback.ps1)只在具有交互式桌面和空白配置的一次性 Actions 运行器上执行。脚本把三个不同路径作为启动参数传给 NativeAOT 程序。默认模式和强制共享纹理模式的第二项使用 MKV，检查换片时编解码器和分辨率切换。通过历史记录检查播放顺序、路径和时长，退出后检查返回码和崩溃日志。

脚本还会读取播放器客户区内的一个点。变色网格在播放时应持续改变颜色，暂停后调整大小应保留静止画面。检查覆盖普通窗口、缩放、全屏、还原和恢复播放。采样能发现持续黑屏和冻结，但可能漏掉短暂闪烁，无法测出实际掉帧率或证明硬件解码已启用。
