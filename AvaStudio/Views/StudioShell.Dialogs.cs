using AwAUI.Svg;
using AwAUI.UI;
using AvaStudio.Helpers;
using AvaStudio.Models;
using AvaStudio.Services.Library;
using L = AwAUI.Icons.Lucide.LucideIcons;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

internal sealed partial class StudioShell
{
    private Func<Node>? _dialog;
    private readonly Ref<Element> _dialogInput = new();
    private bool _focusDialog;

    private void Dismiss()
    {
        _dialog = null;
        _focusDialog = false;
        WakeControls();
        Invalidate();
    }

    private void ShowDialog(string title, Func<Node> content)
    {
        _dialog = () =>
        {
            var backdrop = Box("scrim");
            backdrop.OnClick = _ => Dismiss();
            var panel = Box("dialog", Box("dialog-heading", Label(title, "section-title grow ellipsis"),
                Tool(L.X, "关闭", Dismiss, "small", 16)), content());
            panel.Role = Role.Dialog;
            panel.AriaLabel = title;
            panel.Attributes["aria-modal"] = "true";
            return Box("modal", backdrop, panel);
        };
        Invalidate();
    }

    private Button Option(SvgDocument icon, string label, Action action, bool active = false)
    {
        return Press(label, "option", () =>
        {
            Dismiss();
            action();
        }, Glyph(icon, 18), Label(label, "grow ellipsis"), active ? Glyph(L.Check, 16) : null);
    }

    private void Menu(string title, params Node?[] options) =>
        ShowDialog(title, () => Box("menu scroll", options));

    private void OpenMenu(bool enqueue) => Menu(enqueue ? "添加到队列" : "打开",
        Option(L.File, "选择文件", () => PickFiles(enqueue)),
        Option(L.Folder, "选择文件夹", () => PickFolder(enqueue: enqueue)),
        Option(L.Pencil, "输入路径", () => EnterPath(enqueue: enqueue)),
        Option(L.FolderPlus, "管理资料库", () => Go(Page.Settings)));

    private void LibraryMenu() => Menu("添加到资料库",
        Option(Symbols.Note, "音乐文件夹", () => PickFolder(MediaItemKind.Audio)),
        Option(Symbols.Film, "视频文件夹", () => PickFolder(MediaItemKind.Video)));

    private void RecentMenu() => Menu("最近播放",
        Option(L.Trash2, "清空播放记录", () => Confirm("清空播放记录",
            "此操作会删除本机的最近播放记录。", "清空", Library.ClearRecent)),
        Option(L.Settings, "管理播放记录", () => Go(Page.Settings)));

    private void SortMenu()
    {
        Button SortOption(MediaOrder order, string name) => Option(L.ArrowUpDown, name, () =>
        {
            if (VideoPage)
            {
                _videoOrder = order;
            }
            else
            {
                _musicOrder = order;
            }

            UpdateTracks();
            Invalidate();
        }, Order == order);

        Menu("排序方式", SortOption(MediaOrder.Title, VideoPage ? "名称" : "标题"),
            VideoPage ? SortOption(MediaOrder.Modified, "修改时间") : SortOption(MediaOrder.Artist, "艺术家"),
            VideoPage ? null : SortOption(MediaOrder.Album, "专辑"));
    }

    private void Confirm(string title, string description, string confirm, Action action) =>
        ShowDialog(title, () => Box("form",
            Label(description, "dialog-description"),
            Box("actions end", Press("取消", "command", Dismiss, Label("取消")),
                Press(confirm, "command accent", () => { Dismiss(); action(); }, Label(confirm)))));

    private void Reveal(string path) => Run(async () =>
    {
        if (!await Platform.Launcher.RevealAsync(path))
        {
            Notice("无法在文件管理器中显示此路径。");
        }
    });

    private void ShowProperties(MediaItem item)
    {
        ShowDialog("媒体信息", () => Box("form scroll", Label(item.DisplayTitle, "strong"),
            Label(item.Kind == MediaItemKind.Video ? "视频" : item.DisplayMeta, "muted"),
            Label($"{DurationFormatter.Format(item.Duration)} · {item.FileSize / 1048576d:0.##} MB", "muted"),
            new SelectableTextBlock(item.Path) { Class = "file-path" },
            Command(L.FolderOpen, "显示文件位置", () => { Dismiss(); Reveal(item.Path); })));
    }

    private void ItemMenu(MediaItem item)
    {
        var list = Current == Page.Playlist ? Playlist : null;
        var index = list?.Items.IndexOf(item) ?? -1;
        Menu(item.DisplayTitle,
            Option(L.Play, "播放", () => Run(() => PlayAsync(item, null))),
            Current != Page.Queue ? Option(L.Plus, "加入播放队列", () => Enqueue([item])) : null,
            Option(Symbols.Playlist, "添加到播放列表", () => ChoosePlaylist([item])),
            list is not null && index > 0 ? Option(L.ArrowUp, "上移",
                () => _services.Playlists.MoveItem(list, index, index - 1)) : null,
            list is not null && index >= 0 && index + 1 < list.Items.Count ? Option(L.ArrowDown, "下移",
                () => _services.Playlists.MoveItem(list, index, index + 1)) : null,
            Option(L.FolderOpen, "显示文件位置", () => Reveal(item.Path)),
            Option(L.Info, "媒体信息", () => ShowProperties(item)));
    }

    private void ChoosePlaylist(MediaItem[] items)
    {
        var options = new List<Node>
        {
            Option(L.Plus, "新建播放列表", () => EditPlaylist(items: items)),
        };
        foreach (var list in _services.Playlists.Playlists)
        {
            options.Add(Option(Symbols.Playlist, list.Name, () => AddToPlaylist(list, items)));
        }

        Menu("添加到播放列表", options.ToArray());
    }

    private void AddToPlaylist(PlaylistModel playlist, MediaItem[] items)
    {
        var added = _services.Playlists.AddItems(playlist, items);
        Notice(added == 0 ? "所选项目已在列表中" : $"已添加 {added} 项到“{playlist.Name}”");
    }

    private void EditPlaylist(PlaylistModel? existing = null, MediaItem[]? items = null)
    {
        Prompt(existing is null ? "新建播放列表" : "重命名播放列表", "播放列表名称",
            existing?.Name ?? "", existing is null ? "创建" : "保存", name =>
        {
            if (existing is not null)
            {
                _services.Playlists.Rename(existing, name);
                return;
            }

            var list = _services.Playlists.Create(name);
            if (items is not null)
            {
                AddToPlaylist(list, items);
            }
            else
            {
                Go(Page.Playlist, list.Id);
            }
        });
    }

    private void Prompt(string title, string placeholder, string value, string confirm, Action<string> submit)
    {
        void Save()
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                Dismiss();
                submit(value.Trim());
            }
        }

        _focusDialog = true;
        ShowDialog(title, () =>
        {
            var save = Press(confirm, "command accent", Save, Label(confirm));
            save.Disabled = string.IsNullOrWhiteSpace(value);
            return Box("form",
                new Input
                {
                    Class = "name-input",
                    Ref = _dialogInput,
                    Placeholder = placeholder,
                    AriaLabel = placeholder,
                    Value = value,
                    OnInput = e => { value = e.Value; Invalidate(); },
                    OnSubmit = _ => Save(),
                },
                Box("actions end", Press("取消", "command", Dismiss, Label("取消")), save));
        });
    }

    private void DeletePlaylist(PlaylistModel playlist) =>
        Confirm("删除播放列表", $"删除“{playlist.Name}”并保留本地媒体文件。", "删除", () =>
        {
            _services.Playlists.Delete(playlist);
            Go(Page.Playlists, remember: false);
        });
}
