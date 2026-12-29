using AwAUI.Svg;
using AwAUI.UI;
using AvaStudio.Models;
using L = AwAUI.Icons.Lucide.LucideIcons;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

internal sealed partial class StudioShell
{
    private const int FullPane = 240;
    private const int IconPane = 56;
    private int PageWidth => _width - (Rail ? IconPane : FullPane) - (Compact ? 36 : 80);
    private bool CanReturn => _back.Count > 0 || _drawer || _immersive;
    private Page Section => Current switch
    {
        Page.Albums or Page.Artists or Page.Album or Page.Artist => Page.Tracks,
        Page.Folders => Page.Videos,
        Page.Playlist => Page.Playlists,
        _ => Current,
    };

    private Div Browser()
    {
        var main = Box("workspace",
            Caption(false),
            Box("page", PageHeader(), PageBody()),
            CurrentItem is not null ? PlayerBar(false) : null);
        var browser = Box("browser", Navigation(Rail), main);
        if (_drawer)
        {
            var backdrop = Box("scrim");
            backdrop.OnClick = _ => TogglePanel();
            browser.Children.Add(Box("drawer-layer", backdrop, Navigation(false)));
        }

        return browser;
    }

    private Div Navigation(bool rail)
    {
        Node Entry(Page page, SvgDocument icon, string label)
        {
            var selected = Section == page;
            var entry = Press(label, "nav" + (selected ? " selected" : ""), () => Go(page),
                selected ? Box("selection-mark") : null, Glyph(icon, 19), rail ? null : Label(label, "grow"),
                !rail && page == Page.Queue && Player.Queue.Count > 0 ? Label($"{Player.Queue.Count}", "counter") : null);
            entry.Attributes["title"] = label;
            entry.Attributes["aria-current"] = selected ? "page" : null;
            return entry;
        }

        var back = Tool(L.ArrowLeft, "返回 (Alt+←)", Back);
        back.Disabled = !CanReturn;
        var brand = Box("brand", back, rail ? null : new Image
        {
            Source = ImageSource.FromBitmap(AppResources.Logo),
            Class = "app-icon",
            Alt = "",
        }, rail ? null : Label("AvaStudio", "brand-title"));
        brand.Attributes["data-window-region"] = "caption";
        back.Attributes["data-window-region"] = "client";
        var search = rail
            ? (Node)Tool(L.Search, "搜索 (Ctrl+F)", FocusSearch, "rail-search")
            : Box("search" + (Current == Page.Search ? " active" : ""),
                new Input
                {
                    Id = "search",
                    Ref = _search,
                    AriaLabel = "搜索资料库和队列",
                    Value = _searchText,
                    Placeholder = "搜索",
                    OnInput = e => Search(e.Value),
                    OnSubmit = e => Search(e.Value, true),
                },
                string.IsNullOrEmpty(_searchText)
                    ? Tool(L.Search, "搜索 (Ctrl+F)", FocusSearch, "small", 16)
                    : Tool(L.X, "清除搜索", () => Search("", true), "small", 15));

        return Box(rail ? "pane rail" : "pane", brand,
            Box("nav-stack",
                Tool(L.Menu, rail ? "展开导航" : "收起导航", TogglePanel, "pane-toggle", 20),
                search,
                Entry(Page.Home, L.House, "主页"),
                Entry(Page.Tracks, Symbols.Note, "音乐"),
                Entry(Page.Videos, Symbols.Film, "视频"),
                Entry(Page.Network, L.Server, "网络"),
                Box("nav-rule"),
                Entry(Page.Queue, Symbols.Queue, "播放队列"),
                Entry(Page.Playlists, Symbols.Playlist, "播放列表")),
            Box("pane-bottom", Entry(Page.Settings, L.Settings, "设置")));
    }

    private Div Caption(bool immersive)
    {
        var window = HostWindow;
        var caption = Box(immersive ? "caption stage-caption" : "caption");
        caption.Attributes["data-window-region"] = "caption";
        if (immersive && CurrentItem is { } item)
        {
            var actions = Box("row", Tool(L.ChevronDown, "收起播放器", () => SetImmersive(false), "", 21),
                Tool(Symbols.Queue, "播放队列", () => Go(Page.Queue)));
            actions.Attributes["data-window-region"] = "client";
            caption.Children.Add(actions);
            caption.Children.Add(Box("stack grow",
                Label(item.DisplayTitle, "strong ellipsis"),
                Label(item.Kind == MediaItemKind.Video ? Path.GetFileName(item.Path) : item.DisplayMeta, "muted ellipsis")));
        }
        else
        {
            caption.Children.Add(Box("grow"));
        }

        if (window is not null && !Fullscreen && !OperatingSystem.IsMacOS())
        {
            void AddButton(string region, SvgDocument icon, string name, Action action)
            {
                var button = Tool(icon, name, action, "window-button " + region, 15);
                button.Attributes["data-window-region"] = region;
                caption.Children.Add(button);
            }

            AddButton("minimize", L.Minus, "最小化", () => window.Minimize());
            AddButton("maximize", window.IsMaximized ? Symbols.Restore : L.Square,
                window.IsMaximized ? "还原" : "最大化", () => window.ToggleMaximize());
            AddButton("close", L.X, "关闭", window.Close);
        }

        return caption;
    }

    private Div PageHeader()
    {
        var title = Section switch
        {
            Page.Tracks => Current switch
            {
                Page.Artist => Artist?.Name ?? "艺术家",
                Page.Album => Album?.Name ?? "专辑",
                _ => "音乐",
            },
            Page.Videos => "视频",
            Page.Network => "网络",
            Page.Queue => "播放队列",
            Page.Playlists => Playlist?.Name ?? "播放列表",
            Page.Settings => "设置",
            Page.Search => $"搜索“{_searchText.Trim()}”",
            _ => "主页",
        };
        var header = Box("page-title", Label(title, "heading ellipsis"), Box("grow"));
        switch (Current)
        {
            case Page.Home:
            case Page.Queue:
                var enqueue = Current == Page.Queue;
                header.Children.Add(Box("split",
                    Command(enqueue ? L.FilePlus : L.FolderOpen, enqueue ? "添加文件" : "打开文件",
                        () => PickFiles(enqueue), "split-main"),
                    Tool(L.ChevronDown, "更多打开方式", () => OpenMenu(enqueue), "split-more", 14)));
                break;
            case Page.Tracks:
            case Page.Albums:
            case Page.Artists:
            case Page.Videos:
            case Page.Folders:
                var video = VideoPage;
                header.Children.Add(Command(L.FolderPlus, "添加文件夹",
                    () => PickFolder(video ? MediaItemKind.Video : MediaItemKind.Audio)));
                break;
            case Page.Playlists:
                header.Children.Add(Command(L.Plus, "新建播放列表", () => EditPlaylist()));
                break;
            case Page.Playlist when Playlist is { } playlist:
                header.Children.Add(Tool(L.Pencil, "重命名", () => EditPlaylist(playlist)));
                header.Children.Add(Tool(L.Trash2, "删除播放列表", () => DeletePlaylist(playlist)));
                break;
            case Page.Settings:
                header.Children.Add(Library.IsScanning
                    ? Command(L.X, "取消扫描", Library.CancelScan)
                    : Command(L.RefreshCw, "重新扫描", () => Run(RefreshLibraryAsync)));
                break;
        }

        return header;
    }

    private Div PageBody() => Current switch
    {
        Page.Home => Home(),
        Page.Settings => SettingsPage(),
        Page.Network => NetworkPage(),
        Page.Queue => QueuePage(),
        Page.Playlists or Page.Playlist => PlaylistsPage(),
        Page.Videos or Page.Folders => VideoPageBody(),
        Page.Search => TrackPage(_tracks, $"{_tracks.Length} 个结果", "没有找到匹配的媒体", "试试其他标题、艺术家、专辑或流派。"),
        _ => MusicPage(),
    };

    private Div Home()
    {
        var recent = Library.RecentItems;
        if (recent.Count > 0)
        {
            var items = recent.ToArray();
            return Box("page-body",
                Box("subhead", Label("最近播放", "section-title"), Box("grow"),
                    Tool(L.Ellipsis, "最近播放选项", RecentMenu)),
                Grid(items, item => MediaCard(item, items)));
        }

        if (Catalog.Items.Count > 0)
        {
            var newest = Catalog.RecentlyAdded;
            return Box("page-body",
                Box("subhead", Label("最近添加", "section-title")),
                Grid(newest, item => MediaCard(item, newest)));
        }

        return Empty(Library.IsScanning ? "正在整理资料库" : "打开你的媒体",
            Library.IsScanning ? Library.ScanStatus : "将音频、视频或文件夹拖到这里",
            Box("actions",
                Command(L.FolderOpen, "打开文件", () => PickFiles(), "accent"),
                Command(L.FolderPlus, "添加到资料库", LibraryMenu)), hero: true);
    }

    private static Div Empty(string title, string description, Node? actions = null,
        SvgDocument? icon = null, bool hero = false)
    {
        var illustration = hero
            ? Box("collection", Box("tile tile-left", Glyph(Symbols.Note, 44)),
                Box("tile tile-right", Glyph(Symbols.Film, 40)),
                Box("tile tile-play", Glyph(L.Play, 30)))
            : Box("empty-icon", Glyph(icon ?? L.Search, 42));

        return Box("empty",
            illustration, Label(title, "empty-title"),
            Label(description, "empty-description"), actions);
    }
}
