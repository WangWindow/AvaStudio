# AvaStudio

AvaStudio 是一款面向 Windows 和 Linux 的本地音乐、视频播放器，使用 **.NET 11、AwAUI 和 libmpv**。可以直接打开文件，也可以把常用文件夹加入资料库。

![AvaStudio 深色主页，显示最近播放的封面和底部播放栏](assets/screenshot.png)

| 音乐资料库 | 沉浸播放 |
| --- | --- |
| ![按歌曲浏览、搜索和排序](assets/music.png) | ![带专辑封面的沉浸播放界面](assets/now-playing.png) |

## 使用

- 在主页打开文件、文件夹或输入路径。直接拖放可以播放，拖到播放队列页面则追加到队尾。
- 在设置中添加本机或已挂载的共享目录。音乐可按歌曲、专辑或艺术家浏览，视频可按文件夹浏览。搜索会匹配标题、艺术家、专辑和流派。
- 底部播放栏会从封面取色。点击封面可展开播放器。播放视频时，移动鼠标会唤回自动隐藏的控件。
- 支持队列多选、保存播放列表、随机与循环播放、亮色和深色主题。关闭“记录最近播放”会清空本机历史。
- Windows 支持系统媒体控制（SMTC）和单实例转发。Linux 支持 MPRIS。

### 键盘操作

| 快捷键 | 功能 |
| --- | --- |
| Ctrl + O / Ctrl + L | 选择文件 / 输入本地路径 |
| Ctrl + F / Ctrl + Q | 搜索 / 播放队列 |
| Ctrl + E | 展开或收起导航 |
| 空格 / K | 播放或暂停 |
| P / N | 上一项 / 下一项 |
| ← / →，J / L | 后退或快进 5 秒、10 秒 |
| ↑ / ↓，M | 调节音量、静音 |
| F / F11，Esc | 切换全屏、逐级返回 |

## 从源码运行

安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)。从 [libmpv-bundles v0.42.0](https://github.com/WangWindow/libmpv-bundles/releases/tag/v0.42.0) 下载与系统架构匹配的压缩包，把内容解压到对应目录。只需当前平台的一份。

| 平台 | 仓库中的主库路径 |
| --- | --- |
| Windows x64 | `runtimes/libmpv/win-x64/libmpv-2.dll` |
| Windows Arm64 | `runtimes/libmpv/win-arm64/libmpv-2.dll` |
| Linux x64 | `runtimes/libmpv/linux-x64/libmpv.so.2` |
| Linux Arm64 | `runtimes/libmpv/linux-arm64/libmpv.so.2` |

构建时会将这些文件复制到输出目录的 `libmpv/<rid>/`。播放引擎只加载应用私有目录中的 libmpv。构建、单元测试和浏览空界面可以在没有 libmpv 的环境中进行。

在仓库根目录执行以下命令。

```sh
dotnet restore AvaStudio.slnx
dotnet build AvaStudio.slnx -c Release --no-restore
dotnet test AvaStudio.slnx -c Release --no-build
dotnet run --project AvaStudio.Desktop -c Release --no-build
```

### 视频渲染

**Windows** 在“设置 → 视频渲染”中选择模式，重启应用后生效。三种模式共用随应用分发的 libmpv。

| 模式 | 适用场景 |
| --- | --- |
| 自动（默认） | 优先通过 D3D11 共享纹理在 AwAUI 中合成视频。没有可用显卡或共享纹理不可用时使用位图。 |
| 高画质 | 在 GPU 上进行高质量缩放、去色带和 HDR 到 SDR 色调映射。对显卡的要求较高。 |
| 兼容 | 关闭视频硬件解码和 D3D11 共享纹理，通过位图显示视频。遇到黑屏或闪烁时可先试此模式。 |

如果整个窗口都闪烁，可临时指定 `AWAUI_RENDERER=software` 并重新启动。参阅[Windows 视频排查与测试](docs/windows-video.md)了解操作步骤和日志位置。

**Linux** 在可用的 X11 图形设备上使用 GLX，初始化失败时回退到软件合成。无图形设备的会话默认使用软件合成，避免用 CPU 模拟 GPU。可分别指定视频与界面的渲染方式。

```sh
# 使用软件视频输出和软件界面合成
AVASTUDIO_LINUX_VIDEO=software AWAUI_RENDERER=software dotnet run --project AvaStudio.Desktop

# 在 X11 上尝试 GLX 视频输出
AVASTUDIO_LINUX_VIDEO=gpu dotnet run --project AvaStudio.Desktop
```

如果 Linux 下无法加载引擎，先用 `ldd runtimes/libmpv/linux-x64/libmpv.so.2` 检查缺少的动态库，例如 `libva-wayland.so.2`。根据系统架构替换路径。没有系统文件选择器时，可用 Ctrl + L 输入路径。

### 发布与验证

桌面版 Release 配置启用 NativeAOT，需要安装对应平台的 [原生编译工具链](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)。在目标系统运行，例如 Linux x64 使用以下命令。

```sh
dotnet publish AvaStudio.Desktop/AvaStudio.Desktop.csproj -c Release -r linux-x64 --self-contained true
```

[桌面检查](.github/workflows/desktop.yml)验证 Windows x64 与 Linux x64。[打包流程](.github/workflows/release.yml)生成 Windows ZIP、MSI 和 Linux AppImage。Android、iOS 和浏览器目录为可选启动项目，未纳入桌面解决方案和发布流程。

[界面调研、迁移说明和性能实测](docs/awaui.md)记录了设计依据、缓存兼容性、基准程序与测量限制。

## 许可证

本项目采用 [MIT 许可证](LICENSE)。AwAUI、图标库、libmpv 及其依赖遵循各自的许可证。
