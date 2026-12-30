using AwAUI.Svg;
using AwAUI.UI;
using AvaStudio.Helpers;
using AvaStudio.Models;
using AvaStudio.Services.Settings;
using L = AwAUI.Icons.Lucide.LucideIcons;
using Toggle = AwAUI.Controls.ToggleSwitch;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

internal sealed partial class StudioShell
{
    private Div QueuePage()
    {
        var items = Player.Queue;
        if (items.Count == 0)
        {
            return Empty("队列为空", "拖入文件或选择要播放的媒体。",
                Command(L.FolderPlus, "添加文件夹", () => PickFolder(enqueue: true), "accent"), Symbols.Queue);
        }

        void Select()
        {
            _selecting = !_selecting;
            _selection.Clear();
            Invalidate();
        }

        var tools = Box("subhead",
            Label(_selecting ? $"已选 {_selection.Count} 项" : $"{items.Count} 项", "summary grow ellipsis"),
            Tool(_selecting ? L.X : L.CircleCheck, _selecting ? "退出选择" : "选择多个项目", Select, "button-bg"));
        if (_selecting)
        {
            tools.Children.Add(Tool(L.Check, "全选", () =>
            {
                _selection.UnionWith(items.Select(item => item.Path));
                Invalidate();
            }, "button-bg"));
            if (_selection.Count > 0)
            {
                tools.Children.Add(Tool(L.Trash2, "移除选中项", () =>
                {
                    var selected = _selection.ToHashSet(MediaPath.Comparer);
                    Select();
                    Run(() => Player.RemoveSelectedAsync(selected));
                }, "button-bg"));
            }
        }
        else
        {
            tools.Children.Add(Tool(L.Trash2, "清空队列",
                () => Confirm("清空播放队列", "停止播放并移除队列中的所有项目，保留本地文件。",
                    "清空", () => Run(() => Player.ClearQueueAsync())), "button-bg"));
        }

        if (!_selecting || _selection.Count > 0)
        {
            tools.Children.Add(Tool(Symbols.Playlist, "添加到播放列表", () =>
                ChoosePlaylist((_selecting ? items.Where(item => _selection.Contains(item.Path)) : items).ToArray()),
                "button-bg"));
        }

        return Box("page-body", tools, TrackList(items));
    }

    private Div PlaylistsPage()
    {
        if (Current == Page.Playlist && Playlist is { } playlist)
        {
            if (playlist.Items.Count == 0)
            {
                return Empty("列表为空", "从歌曲的“更多操作”或播放队列添加媒体。",
                    Command(Symbols.Queue, "打开播放队列", () => Go(Page.Queue)), Symbols.Playlist);
            }

            return TrackPage(playlist.Items, $"{playlist.Items.Count} 项 · {DurationFormatter.FormatLong(playlist.TotalDuration)}");
        }

        var lists = _services.Playlists.Playlists;
        if (lists.Count == 0)
        {
            return Empty("创建第一个播放列表", "将喜欢的音乐和视频放在一起。",
                Command(L.Plus, "新建播放列表", () => EditPlaylist(), "accent"), Symbols.Playlist);
        }

        return Box("page-body", Grid(lists, list =>
            Press(list.Name, "card", () => Go(Page.Playlist, list.Id),
                list.Items.FirstOrDefault(item => item.ArtworkPath is not null) is { } item
                    ? Artwork(item, "cover") : Box("cover folder-cover", Glyph(Symbols.Playlist, 48)),
                Label(list.Name, "card-title ellipsis"), Label($"{list.Items.Count} 项", "muted"))));
    }

    private Div SettingsPage()
    {
        var content = Box("settings scroll",
            Label("资料库", "section-title"),
            Label(Library.ScanStatus, "muted"),
            FoldersSetting(MediaItemKind.Audio),
            FoldersSetting(MediaItemKind.Video),
            Label("外观", "section-title"),
            Setting(L.Palette, "主题", null, Box("segment",
                ThemeButton("system", "系统"), ThemeButton("light", "浅色"), ThemeButton("dark", "深色"))),
            Label("播放与隐私", "section-title"),
            Switch(L.Play, "自动播放下一项", settings.AutoAdvance, settings.SetAutoAdvance),
            Switch(L.Clock, "记录最近播放", settings.RecordRecentPlayback, settings.SetRecordRecentPlayback,
                "关闭后立即删除本机播放记录。"));

        if (OperatingSystem.IsWindows())
        {
            content.Children.Add(Switch(L.Layers, "允许多个实例", settings.MultiInstance,
                settings.SetMultiInstance, "重启后生效。"));
            var detail = settings.VideoRendering switch
            {
                VideoRenderingMode.HighQuality => "GPU 缩放、去色带和 HDR 色调映射。",
                VideoRenderingMode.Software => "软件解码和位图合成，适合排查黑屏或闪烁。",
                _ => "优先使用 D3D11 共享纹理。",
            };
            content.Children.Add(Setting(L.Cpu, "视频渲染", detail + "重启后生效。", Box("segment",
                VideoButton(VideoRenderingMode.Automatic, "自动"),
                VideoButton(VideoRenderingMode.HighQuality, "高画质"),
                VideoButton(VideoRenderingMode.Software, "兼容"))));
        }

        content.Children.Add(Label("关于", "section-title"));
        content.Children.Add(Setting(L.Info, "AvaStudio", $"版本 {typeof(App).Assembly.GetName().Version?.ToString(3)} · AwAUI · libmpv",
            Tool(L.FolderOpen, "显示设置文件", () => Reveal(settings.SettingsFilePath))));
        return content;
    }

    private Button VideoButton(VideoRenderingMode mode, string name) =>
        Press(name, settings.VideoRendering == mode ? "segment-tab active" : "segment-tab", () =>
        {
            settings.SetVideoRendering(mode);
            Invalidate();
        }, Label(name));

    private Button ThemeButton(string theme, string name) =>
        Press(name, settings.Theme == theme ? "segment-tab active" : "segment-tab", () =>
        {
            settings.SetTheme(theme);
            ApplyTheme();
        }, Label(name));

    private static Div Setting(SvgDocument icon, string title, string? subtitle, Node control) =>
        Box("setting", Glyph(icon, 19),
            Box("stack grow", Label(title, "strong"),
                subtitle is null ? null : Label(subtitle, "muted")), control);

    private Div Switch(SvgDocument icon, string name, bool value, Action<bool> save, string? subtitle = null) =>
        Setting(icon, name, subtitle, new Toggle
        {
            AriaLabel = name,
            IsChecked = value,
            IsCheckedChanged = enabled =>
            {
                save(enabled);
                Invalidate();
            },
        });

    private Div FoldersSetting(MediaItemKind kind)
    {
        var video = kind == MediaItemKind.Video;
        var paths = video ? settings.VideoFolders : settings.MusicFolders;
        var group = Box("settings-group", Setting(video ? Symbols.Film : Symbols.Note,
            video ? "视频文件夹" : "音乐文件夹",
            video ? $"{Catalog.VideoItems.Count} 个视频" : $"{Catalog.MusicItems.Count} 首歌曲",
            Tool(L.FolderPlus, "添加文件夹", () => PickFolder(kind), "button-bg")));
        foreach (var path in paths)
        {
            group.Children.Add(Box("folder-setting", Glyph(L.Folder, 16), Label(path, "grow ellipsis"),
                Tool(L.X, "从资料库移除文件夹", () =>
                {
                    if (video ? settings.RemoveVideoFolder(path) : settings.RemoveMusicFolder(path))
                    {
                        Run(RefreshLibraryAsync);
                    }
                    else
                    {
                        Notice("无法保存文件夹设置。");
                    }
                }, "small", 15)));
        }

        return group;
    }

    private Div NetworkPage()
    {
        return Empty("网络设备", "可以从已挂载的共享目录中打开音频和视频。",
            Box("actions", Command(L.FolderOpen, "打开共享文件夹", () => PickFolder(), "accent"),
                OperatingSystem.IsWindows()
                    ? Command(L.Settings, "设备设置", () => Run(async () =>
                    {
                        if (!await Platform.Launcher.LaunchUriAsync(new Uri("ms-settings:connecteddevices")))
                        {
                            Notice("无法打开系统设备设置。");
                        }
                    })) : null), L.Server);
    }
}
