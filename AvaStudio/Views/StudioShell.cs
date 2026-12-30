using System.Collections.Specialized;
using AwAUI.Platform;
using AwAUI.UI;
using AvaStudio.Models;
using AvaStudio.Platform;
using AvaStudio.Playback;
using AvaStudio.Services;
using AvaStudio.Services.Library;
using AvaStudio.Services.Playback;
using AvaStudio.Services.Settings;
using AvaStudio.Services.Shell;
using L = AwAUI.Icons.Lucide.LucideIcons;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

internal enum Page
{
    Home, Tracks, Albums, Artists, Album, Artist, Videos, Folders,
    Network, Queue, Playlists, Playlist, Search, Settings,
}

internal readonly record struct Location(Page Page, string? Key = null);

/// <summary>窗口、导航与服务的生命周期。播放进度只由 Timeline 订阅。</summary>
internal sealed partial class StudioShell(AppSettingsService settings, string[] args) : Component
{
    private readonly Stack<Location> _back = [];
    private readonly Ref<Element> _search = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _selection = new(MediaPath.Comparer);
    private Action<Action> _post = null!;
    private AppServices _services = null!;
    private IVideoOutput? _output;
    private IAppearancePreference? _appearance;
    private int _width = 1160;
    private int _height = 760;
    private bool _collapsed;
    private bool _drawer;
    private bool _closing;
    private bool _canClose;
    private bool _immersive;
    private bool _selecting;
    private bool _showingControls = true;
    private bool _controlsHovered;
    private bool _playing;
    private bool _loading;
    private PlaybackPhase _previousPhase = PlaybackPhase.Idle;
    private bool _querying;
    private string _searchText = "";
    private string? _notice;
    private Action? _noticeAction;
    private string _noticeLabel = "";
    private int _noticeId;
    private int _searchRevision;
    private Location _location = new(Page.Home);
    private Page Current => _location.Page;
    private bool Compact => _width < 880;
    private bool Narrow => _width < 680;
    private bool Short => _height < 560;
    private bool Rail => _collapsed || Compact;
    private bool Dark => settings.Theme == "dark" || (settings.Theme != "light" && (_appearance?.PrefersDark ?? true));
    private bool Fullscreen => HostWindow?.WindowState == WindowState.FullScreen;
    private PlaybackCoordinator Player => _services.Playback;
    private LibraryService Library => _services.Library;
    private LibrarySnapshot Catalog => Library.Snapshot;
    private MediaItem? CurrentItem => Player.CurrentItem;
    private bool NativeVideo => _output?.UsesNativeSurface == true && Player.IsVideo;
    private CancellationTokenSource? _query;
    private MediaItem[] _tracks = [];
    private MediaOrder _musicOrder;
    private MediaOrder _videoOrder;
    private bool _musicDescending;
    private bool _videoDescending;
    private bool VideoPage => Current is Page.Videos or Page.Folders;
    private MediaOrder Order => VideoPage ? _videoOrder : _musicOrder;
    private bool Descending => VideoPage ? _videoDescending : _musicDescending;

    protected override string GlobalStyleSheet => AppResources.Styles;

    protected override void OnMount()
    {
        var host = Root!.Host ?? throw new InvalidOperationException("AwAUI 宿主尚未就绪");
        host.EnableSynchronizationContext();
        _post = host.Dispatcher!.Post;
        _appearance = host.Window.GetFeature<IAppearancePreference>();
        if (_appearance is not null)
        {
            _appearance.PrefersDarkChanged += AppearanceChanged;
        }

        _services = new AppServices(settings, GetVideoOutput, _post, BringToFront, () => HostWindow?.Close());
        Library.Changed += LibraryChanged;
        Library.RecentChanged += RecentChanged;
        Library.ScanStateChanged += Refresh;
        _services.Playlists.Changed += Refresh;
        Player.Queue.CollectionChanged += QueueChanged;
        Player.CurrentItemChanged += ItemChanged;
        Player.StateChanged += PlaybackChanged;
        Player.StatusReported += ReportError;
        Root.LayoutCompleted += Resized;
        Root.Images.Loaded += ImageLoaded;
        Root.Input.PreviewKeyDown += KeyDown;
        if (HostWindow is { } window)
        {
            window.Closing += Closing;
            window.StateChanged += WindowChanged;
            ApplyTheme();
        }

        Invalidate();
        Run(InitializeAsync);
    }

    // 仅在首次播放前创建原生子窗口。挂载期间首个布局尚未完成。
    private IVideoOutput GetVideoOutput() =>
        _output ??= VideoOutputFactory.Create(HostWindow, settings, _post, () => Invalidate(),
            Root?.GpuInterop, () => Run(Player.RecoverVideoAsync));

    private async Task InitializeAsync()
    {
        await _services.InitializeAsync(_lifetime.Token);
        if (_closing)
        {
            return;
        }

        SingleInstanceService.ArgumentsReceived += Activate;
        await OpenArgumentsAsync(args);
        foreach (var pending in SingleInstanceService.DrainPending())
        {
            await OpenArgumentsAsync(pending);
        }
    }

    private void Activate(string[] paths) => _post(() =>
    {
        BringToFront();
        Run(() => OpenArgumentsAsync(paths));
    });

    private void BringToFront() => HostWindow?.BringToFront();

    private bool Closing()
    {
        if (_canClose)
        {
            return true;
        }

        if (!_closing)
        {
            _ = CloseAsync();
        }

        return false;
    }

    private async Task CloseAsync()
    {
        _closing = true;
        _lifetime.Cancel();
        _query?.Cancel();
        SingleInstanceService.ArgumentsReceived -= Activate;
        // 先让 NativeViewHost 把XID 从裁剪容器摘下，保持父窗口和消息循环存活。
        Invalidate();
        try
        {
            await _services.DisposeAsync();
        }
        finally
        {
            _output?.Dispose();
            _canClose = true;
            _post(() => HostWindow?.Close());
        }
    }

    protected override void OnUnmount()
    {
        Root!.LayoutCompleted -= Resized;
        Root.Images.Loaded -= ImageLoaded;
        Root.Input.PreviewKeyDown -= KeyDown;
        if (HostWindow is { } window)
        {
            window.Closing -= Closing;
            window.StateChanged -= WindowChanged;
        }

        if (_appearance is not null)
        {
            _appearance.PrefersDarkChanged -= AppearanceChanged;
        }

        SingleInstanceService.ArgumentsReceived -= Activate;
        Library.Changed -= LibraryChanged;
        Library.RecentChanged -= RecentChanged;
        Library.ScanStateChanged -= Refresh;
        _services.Playlists.Changed -= Refresh;
        Player.Queue.CollectionChanged -= QueueChanged;
        Player.CurrentItemChanged -= ItemChanged;
        Player.StateChanged -= PlaybackChanged;
        Player.StatusReported -= ReportError;
        if (!_closing)
        {
            _closing = true;
            _lifetime.Cancel();
            _query?.Cancel();
            _ = _services.DisposeAsync();
        }

        _lifetime.Dispose();
    }

    private void Resized(UIRoot root)
    {
        if (_focusDialog && _dialogInput.Current is { } dialogInput)
        {
            _focusDialog = false;
            _post(() => dialogInput.Focus());
        }

        if (_focusSearch && _search.Current is { } input)
        {
            _focusSearch = false;
            _post(() => input.Focus());
        }

        // 缓存命中的图片不再触发 Loaded。
        if (ReadPalette())
        {
            InvalidateFromLayout();
        }

        var width = (int)root.ViewportSize.Width;
        var height = (int)root.ViewportSize.Height;
        if (width > 0 && height > 0 && (_width != width || _height != height))
        {
            _width = width;
            _height = height;
            if (!Compact)
            {
                _drawer = false;
            }

            InvalidateFromLayout();
        }
    }

    private void WindowChanged(Window _) => Invalidate();
    private void AppearanceChanged(bool _) => Invalidate();
    private void Refresh(object? sender, EventArgs e) => Invalidate();

    private void ApplyTheme()
    {
        if (HostWindow is { } window)
        {
            window.Theme = settings.Theme switch
            {
                "dark" => WindowTheme.Dark,
                "light" => WindowTheme.Light,
                _ => WindowTheme.System,
            };
        }

        Invalidate();
    }

    private void LibraryChanged(object? sender, EventArgs e)
    {
        UpdateTracks();
        Invalidate();
    }

    private void RecentChanged(object? sender, EventArgs e)
    {
        if (Current == Page.Home)
        {
            Invalidate();
        }
    }

    private void QueueChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Current == Page.Search)
        {
            UpdateTracks();
        }

        if (_selection.Count > 0)
        {
            _selection.IntersectWith(Player.Queue.Select(item => item.Path));
        }

        Invalidate();
    }

    private void ItemChanged(object? sender, EventArgs e)
    {
        if (CurrentItem is null)
        {
            SetImmersive(false);
        }

        Invalidate();
    }

    private void PlaybackChanged(object? sender, EventArgs e)
    {
        var snapshot = Player.Snapshot;
        // 续播会直接进入 Opening。只有停止或片尾确实回收会话后才收起视频页。
        if (_immersive && Player.IsVideo && (snapshot.Phase == PlaybackPhase.Stopped ||
            _previousPhase == PlaybackPhase.Ended && snapshot.Phase == PlaybackPhase.Idle))
        {
            SetImmersive(false);
        }

        _previousPhase = snapshot.Phase;
        var playing = snapshot.Phase == PlaybackPhase.Playing;
        var loading = snapshot.Phase == PlaybackPhase.Opening;
        if (playing != _playing || loading != _loading || _shuffle != Player.IsShuffle || _repeat != Player.RepeatMode)
        {
            _shuffle = Player.IsShuffle;
            _repeat = Player.RepeatMode;
            _playing = playing;
            _loading = loading;
            WakeControls();
            Invalidate();
        }
    }

    private void Go(Page page, string? key = null, bool remember = true)
    {
        var next = new Location(page, key);
        if (remember && next != _location)
        {
            _back.Push(_location);
        }

        _location = next;
        _drawer = _selecting = false;
        _selection.Clear();
        _dialog = null;
        _searchRevision++;
        _searchText = page == Page.Search ? key ?? "" : "";

        SetImmersive(false);
        UpdateTracks();
        Invalidate();
    }

    private void Back()
    {
        if (_dialog is not null)
        {
            Dismiss();
        }
        else if (_drawer)
        {
            _drawer = false;
        }
        else if (Fullscreen)
        {
            ToggleFullscreen();
        }
        else if (_immersive)
        {
            SetImmersive(false);
        }
        else if (_back.TryPop(out var previous))
        {
            Go(previous.Page, previous.Key, remember: false);
        }

        Invalidate();
    }

    private void Search(string value, bool immediate = false)
    {
        _searchText = value;
        var revision = ++_searchRevision;
        Invalidate();
        Run(async () =>
        {
            if (!immediate)
            {
                await Task.Delay(180, _lifetime.Token);
            }

            if (revision != _searchRevision)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                if (Current == Page.Search)
                {
                    Back();
                }

                return;
            }

            // 窄窗口输入期间保持抽屉打开，按回车才收起。
            var keepDrawer = _drawer && !immediate;
            Go(Page.Search, value, remember: Current != Page.Search);
            _drawer = keepDrawer;
        });
    }

    private void UpdateTracks()
    {
        _query?.Cancel();
        _tracks = [];
        _querying = false;
        IEnumerable<MediaItem>? source = Current switch
        {
            Page.Tracks => Catalog.MusicItems,
            Page.Videos => Catalog.VideoItems,
            Page.Folders when Folder is { } folder => folder.Videos,
            Page.Search => Catalog.Items.Concat(Player.Queue.ToArray()),
            _ => null,
        };
        if (source is null)
        {
            return;
        }

        var order = Order;
        var descending = Descending;
        var search = Current == Page.Search ? _searchText : null;
        // 文件夹及歌曲/视频数组在扫描时已按标题拼音排序。
        if (search is null && order == MediaOrder.Title && !descending && source is MediaItem[] sorted)
        {
            _tracks = sorted;
            return;
        }

        var pending = _query = new CancellationTokenSource();
        var token = pending.Token;
        _querying = true;
        Run(async () =>
        {
            try
            {
                var result = await Task.Run(() => MediaQuery.Select(source, order, descending, search, token), token);
                if (!token.IsCancellationRequested)
                {
                    _tracks = result;
                }
            }
            finally
            {
                if (ReferenceEquals(_query, pending))
                {
                    _query = null;
                    _querying = false;
                    Invalidate();
                }

                pending.Dispose();
            }
        });
    }

    private void ReportError(string message)
    {
        if (_immersive && message == Player.PlaybackError)
        {
            WakeControls();
            Invalidate();
            return;
        }

        Notice(message);
    }

    private void Notice(string message, Action? action = null, string label = "")
    {
        var id = ++_noticeId;
        _notice = message;
        _noticeAction = action;
        _noticeLabel = label;
        Invalidate();
        Run(async () =>
        {
            await Task.Delay(4500, _lifetime.Token);
            if (_noticeId == id)
            {
                _notice = null;
                Invalidate();
            }
        });
    }

    // 统一处理 AwAUI 同步事件发起的异步命令，取消操作不显示失败通知。
    private async void Run(Func<Task> action)
    {
        if (_closing)
        {
            return;
        }

        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!_closing)
            {
                Notice(exception.Message);
            }
        }
    }

    protected override Node Build()
    {
        if (_services is null || _closing)
        {
            return Box("studio " + (Dark ? "dark" : "light"));
        }

        var mode = (Dark || _immersive ? " dark" : " light") + (Compact ? " compact" : "") + (Narrow ? " narrow" : "")
            + (Short ? " short" : "");
        var body = _immersive ? Stage() : Browser();
        body.Attributes["inert"] = _dialog is null ? null : "";
        var root = Box("studio" + mode, body, _dialog?.Invoke(), Toast());
        root.OnDragOver = e => e.Effect = e.AllowedEffects & DragDropEffects.Copy;
        root.OnDrop = Drop;
        return root;
    }

    private Div? Toast()
    {
        if (_notice is null)
        {
            return null;
        }

        return Box(_immersive && NativeVideo ? "toast-wrap native-notice" : "toast-wrap", Box("toast", Glyph(L.Info, 16), Label(_notice, "ellipsis grow"),
            _noticeAction is { } action ? Press(_noticeLabel, "link",
                () => { _notice = null; action(); }, Label(_noticeLabel)) : null,
            Tool(L.X, "关闭提示", () => { _notice = null; Invalidate(); }, "small", 15)));
    }
}
