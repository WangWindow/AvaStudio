using System.Collections;
using AwAUI.UI;
using AvaStudio.Helpers;
using AvaStudio.Models;
using AvaStudio.Services.Library;
using L = AwAUI.Icons.Lucide.LucideIcons;
using Repeater = AwAUI.Controls.ItemsRepeater;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

internal sealed partial class StudioShell
{
    private AlbumGroup? Album => Catalog.Albums.FirstOrDefault(group => group.Key == _location.Key);
    private ArtistGroup? Artist => Catalog.Artists.FirstOrDefault(group => group.Name == _location.Key);
    private PlaylistModel? Playlist => _services.Playlists.Playlists.FirstOrDefault(list => list.Id == _location.Key);

    private VideoDirectoryNode? Folder
    {
        get
        {
            if (_location.Key is not { } path)
            {
                return null;
            }

            var pending = new Stack<VideoDirectoryNode>(Catalog.VideoRoots);
            while (pending.TryPop(out var node))
            {
                if (MediaPath.Comparer.Equals(node.Path, path))
                {
                    return node;
                }

                foreach (var child in node.Children)
                {
                    pending.Push(child);
                }
            }

            return null;
        }
    }

    private Repeater Grid<T>(IReadOnlyList<T> source, Func<T, Node> template, bool wide = false)
    {
        var gap = Compact ? 12 : 16;
        var columns = Math.Max(2, (PageWidth + gap) / ((wide ? 204 : 152) + gap));
        var width = (PageWidth - gap * (columns - 1)) / (double)columns;
        var height = Math.Ceiling(width * (wide ? 9.0 / 16 : 1)) + 52;
        return new Repeater
        {
            Key = _location,
            Class = "media-grid",
            Plain = true,
            Lanes = columns,
            ItemHeight = height,
            RowGap = 16,
            ColumnGap = gap,
            Overscan = 1,
            ItemsSource = source as IList ?? source.ToArray(),
            ItemTemplate = value => template((T)value!),
        };
    }

    private Button MediaCard(MediaItem item, IReadOnlyList<MediaItem> items)
    {
        var current = CurrentItem is not null && MediaPath.Comparer.Equals(item.Path, CurrentItem.Path);
        var video = item.Kind == MediaItemKind.Video;
        var art = Artwork(item, "cover", 42);
        art.Children.Add(Box(current ? "play-chip current" : "play-chip",
            Glyph(current && _playing ? L.Pause : L.Play, 17)));
        var subtitle = video ? DurationFormatter.Format(item.Duration) : item.DisplayArtist;
        var card = Press($"播放 {item.DisplayTitle}", "card" + (current ? " current" : ""),
            () => Play(item, items), art, Label(item.DisplayTitle, "card-title ellipsis"),
            Label(subtitle, "muted ellipsis"));
        card.Attributes["title"] = item.DisplayTitle;
        return card;
    }

    private Repeater TrackList(IReadOnlyList<MediaItem> items)
    {
        return new Repeater
        {
            Key = _location,
            Class = "tracks",
            AriaLabel = "媒体列表",
            ItemsSource = items as IList ?? items.ToArray(),
            ItemHeight = 60,
            Plain = true,
            Overscan = 3,
            ItemTemplate = value => TrackRow((MediaItem)value!, items),
        };
    }

    private Div TrackRow(MediaItem item, IReadOnlyList<MediaItem> items)
    {
        var current = CurrentItem is not null && MediaPath.Comparer.Equals(item.Path, CurrentItem.Path);
        var queue = Current == Page.Queue;
        var selecting = queue && _selecting;
        var selected = selecting && _selection.Contains(item.Path);
        var row = Box("track" + (current ? " current" : "") + (selected ? " picked" : ""));
        var details = Box("stack grow",
            Label(item.DisplayTitle, "strong ellipsis"),
            Label(item.Kind == MediaItemKind.Video ? Path.GetFileName(item.Path) : item.DisplayArtist, "muted ellipsis"));
        var play = Press(selecting ? $"选择 {item.DisplayTitle}" : $"播放 {item.DisplayTitle}", "track-main", () =>
        {
            if (selecting)
            {
                if (!_selection.Add(item.Path))
                {
                    _selection.Remove(item.Path);
                }

                Invalidate();
            }
            else
            {
                Play(item, queue ? null : items);
            }
        },
            selecting ? Glyph(selected ? L.CircleCheck : L.Circle, 17) : null,
            Artwork(item, "thumb", 19), details,
            !Compact && item.Kind == MediaItemKind.Audio ? Label(item.DisplayAlbum, "album-column ellipsis") : null,
            current && _playing ? Glyph(L.Pause, 14) : null,
            Label(DurationFormatter.Format(item.Duration), "duration"));
        play.Attributes["title"] = item.DisplayTitle;
        row.Children.Add(play);
        if (!selecting)
        {
            if (queue)
            {
                row.Children.Add(Tool(L.X, "从队列移除", () => Player.RemoveFromQueue(item), "small", 16));
            }
            else if (Current == Page.Playlist && Playlist is { } list)
            {
                row.Children.Add(Tool(L.X, "从列表移除", () => _services.Playlists.RemoveItem(list, item), "small", 16));
            }
            else
            {
                row.Children.Add(Tool(L.Plus, "加入队列", () => Enqueue([item]), "small", 16));
            }

            row.Children.Add(Tool(L.Ellipsis, "更多操作", () => ItemMenu(item), "small", 16));
        }

        return row;
    }

    private Div MusicPage()
    {
        if (Current == Page.Album && Album is { } album)
        {
            return TrackPage(album.Items, $"{album.Artist} · {album.Count} 首歌曲");
        }

        if (Current == Page.Artist && Artist is { } artist)
        {
            return TrackPage(artist.Items, $"{artist.AlbumCount} 张专辑 · {artist.Count} 首歌曲");
        }

        var tabs = Box("tabs", Tab(Page.Tracks, "歌曲"), Tab(Page.Albums, "专辑"), Tab(Page.Artists, "艺术家"));
        if (Catalog.MusicItems.Count == 0)
        {
            return Box("page-body", tabs, NoLibrary(MediaItemKind.Audio));
        }

        switch (Current)
        {
            case Page.Albums:
                return Box("page-body", tabs, Grid(Catalog.Albums, group =>
                    Press(group.Name, "card", () => Go(Page.Album, group.Key),
                        Artwork(group.ArtworkPath, false, "cover"),
                        Label(group.Name, "card-title ellipsis"), Label(group.Artist, "muted ellipsis"))));
            case Page.Artists:
                return Box("page-body", tabs, Grid(Catalog.Artists, group =>
                    Press(group.Name, "card artist", () => Go(Page.Artist, group.Name),
                        Artwork(group.ArtworkPath, false, "cover round"),
                        Label(group.Name, "card-title ellipsis"),
                        Label($"{group.AlbumCount} 张专辑", "muted ellipsis"))));
            default:
                return Box("page-body", tabs, TrackPage(_tracks, $"{Catalog.MusicItems.Count} 首歌曲"));
        }
    }

    private Button Tab(Page target, string text)
    {
        var button = Press(text, target == Current ? "tab active" : "tab", () => Go(target), Label(text));
        button.Attributes["aria-pressed"] = target == Current ? "true" : "false";
        return button;
    }

    private Div TrackPage(IReadOnlyList<MediaItem> items, string summary,
        string emptyTitle = "这里还没有媒体", string emptyMessage = "添加文件后就可以播放了。")
    {
        if (_querying && Current is Page.Tracks or Page.Search)
        {
            return Box("page-body", Label("正在整理媒体…", "muted"));
        }

        if (items.Count == 0)
        {
            return Empty(emptyTitle, emptyMessage);
        }

        var subhead = Box("subhead", Label(summary, "summary ellipsis grow"),
            Tool(L.Play, "播放全部", () => Run(() => PlayAsync(items[0], items)), "button-bg"),
            Tool(Symbols.Shuffle, "随机播放", () =>
            {
                Player.SetShuffle(true);
                Run(() => PlayAsync(items[Random.Shared.Next(items.Count)], items));
            }, "button-bg"),
            Current is Page.Tracks or Page.Search ? SortTools() : null);
        return Box("page-body", subhead, TrackList(items));
    }

    private Div SortTools()
    {
        var name = Order switch
        {
            MediaOrder.Album => "专辑",
            MediaOrder.Artist => "艺术家",
            MediaOrder.Modified => "修改时间",
            _ => VideoPage ? "名称" : "标题",
        };
        return Box("row", Tool(Descending ? L.ArrowDown : L.ArrowUp,
            Descending ? "改为升序" : "改为降序", () =>
            {
                if (VideoPage)
                {
                    _videoDescending = !Descending;
                }
                else
                {
                    _musicDescending = !Descending;
                }

                UpdateTracks();
                Invalidate();
            }, "small", 16),
            Press("排序方式", "command", SortMenu, Label(name), Glyph(L.ChevronDown, 14)));
    }

    private Div NoLibrary(MediaItemKind kind)
    {
        var video = kind == MediaItemKind.Video;
        return Empty(Library.IsScanning ? "正在扫描" : video ? "暂无视频" : "暂无音乐",
            Library.IsScanning ? Library.ScanStatus : "添加文件夹后，这里的内容会自动更新。",
            Command(L.FolderPlus, "添加文件夹", () => PickFolder(kind), "accent"),
            video ? Symbols.Film : Symbols.Note);
    }

    private Div VideoPageBody()
    {
        var tabs = Box("tabs", Tab(Page.Videos, "所有视频"), Tab(Page.Folders, "文件夹"));
        if (Current == Page.Videos && Catalog.VideoItems.Count == 0
            || Current == Page.Folders && Catalog.VideoRoots.Count == 0)
        {
            return Box("page-body", tabs, NoLibrary(MediaItemKind.Video));
        }

        var folder = Current == Page.Folders ? Folder : null;
        var subhead = Box("subhead");
        if (Current == Page.Folders && folder is not null)
        {
            subhead.Children.Add(Tool(L.ArrowLeft, "上一级文件夹", Back, "small"));
        }

        subhead.Children.Add(Label(folder?.Name ?? (Current == Page.Videos
            ? $"{Catalog.VideoItems.Count} 个视频" : "视频文件夹"), "summary ellipsis grow"));
        subhead.Children.Add(SortTools());
        if (Current == Page.Videos)
        {
            return Box("page-body", tabs, subhead, Grid(_tracks, item => MediaCard(item, _tracks), true));
        }

        var folders = folder?.Children ?? Catalog.VideoRoots;
        if (folders.Count == 0 && _tracks.Length == 0 && !_querying)
        {
            return Box("page-body", tabs, subhead, Empty("文件夹为空", "此文件夹中没有视频。", icon: L.Folder));
        }

        var sorted = Descending
            ? folders.OrderByDescending(node => node.Name, StringComparer.CurrentCultureIgnoreCase)
            : folders.OrderBy(node => node.Name, StringComparer.CurrentCultureIgnoreCase);
        var source = sorted.Cast<object>().Concat(_tracks).ToArray();
        return Box("page-body", tabs, subhead, Grid(source, entry => entry is VideoDirectoryNode dir
            ? Press(dir.Name, "card", () => Go(Page.Folders, dir.Path),
                Box("cover folder-cover", Glyph(L.Folder, 45)), Label(dir.Name, "card-title ellipsis"),
                Label($"{dir.TotalVideoCount} 个视频", "muted ellipsis"))
            : MediaCard((MediaItem)entry, _tracks), true));
    }
}
