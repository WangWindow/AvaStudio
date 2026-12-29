# 播放测试素材

`colors.mp4` 是 6 秒的无声变色网格，160 × 90、24 fps、H.264。只使用 FFmpeg 的合成图形，不含外部图片、音频或媒体素材。可用下面的命令重新生成。

```sh
ffmpeg -f lavfi -i 'color=c=0x1b4965:s=160x90:r=24:d=6,drawgrid=w=20:h=18:t=2:c=0x62b6cb,hue=h=60*t' -c:v libx264 -preset medium -crf 24 -pix_fmt yuv420p -movflags +faststart -an colors.mp4
```

在 Windows 的一次性 CI 运行器中，将同一视频复制到三个不同路径，作为启动参数传给 NativeAOT 程序。播放器只有在 libmpv 报告开始播放后才会写历史记录，检查三项记录的顺序、路径、时长和进程退出状态可发现运行库加载、片尾自动切换、元数据读取和关闭时的回归。它不检查显卡硬件解码或逐像素输出。
