using AwAUI.Platform;
using AwAUI.UI;
using AvaStudio.Models;
using AvaStudio.Platform;
using AvaStudio.Services.Playback;
using L = AwAUI.Icons.Lucide.LucideIcons;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

internal sealed partial class StudioShell
{
    private WindowState _restoreState;
    private long _lastPointerActivity;
    private bool _hideScheduled;
    private bool _shuffle;
    private RepeatMode _repeat;
    private int _clickSequence;
    private readonly Ref<Element> _playingCover = new();
    private string? _coverStyle;
    private (string Path, bool Dark)? _coverKey;

    private void ImageLoaded(ImageSource source, Exception? error)
    {
        if (error is null && _playingCover.Current is ImageElement image && image.Source == source
            && ReadPalette())
        {
            Invalidate();
        }
    }

    private bool ReadPalette()
    {
        if (_immersive || Narrow || CurrentItem?.ArtworkPath is not { } path || _coverKey == (path, Dark)
            || _playingCover.Current is not ImageElement { Content.Bitmap: { } bitmap } image
            || image.Source != ImageSource.FromFile(path))
        {
            return false;
        }

        _coverStyle = CoverPalette.GetStyle(bitmap, Dark);
        _coverKey = (path, Dark);
        return true;
    }

    private void SetImmersive(bool open)
    {
        if (open && CurrentItem is null)
        {
            return;
        }

        if (!open && Fullscreen && HostWindow is { } window)
        {
            window.WindowState = _restoreState;
        }

        if (_immersive != open)
        {
            _immersive = open;
            _controlsHovered = false;
            _showingControls = true;
            if (open)
            {
                WakeControls();
            }

            Invalidate();
        }
    }

    private void ToggleFullscreen()
    {
        if (HostWindow is not { } window || CurrentItem is null)
        {
            return;
        }

        SetImmersive(true);
        if (Fullscreen)
        {
            window.WindowState = _restoreState;
        }
        else
        {
            _restoreState = window.WindowState;
            window.WindowState = WindowState.FullScreen;
        }

        WakeControls();
        Invalidate();
    }

    private void WakeControls()
    {
        _lastPointerActivity = Environment.TickCount64;
        if (!_showingControls)
        {
            _showingControls = true;
            Invalidate();
        }

        if (!_hideScheduled && _immersive && _playing && Player.IsVideo)
        {
            _hideScheduled = true;
            Run(HideControlsAsync);
        }
    }

    private async Task HideControlsAsync()
    {
        try
        {
            while (_immersive && _playing && Player.IsVideo)
            {
                var remaining = 2500 - (Environment.TickCount64 - _lastPointerActivity);
                if (remaining > 0)
                {
                    await Task.Delay((int)remaining, _lifetime.Token);
                    continue;
                }

                if (!_controlsHovered && _dialog is null && Root?.Input.HasActivePointers != true)
                {
                    _showingControls = false;
                    Invalidate();
                }

                break;
            }
        }
        finally
        {
            _hideScheduled = false;
        }
    }

    private void HoverControls(Div controls)
    {
        controls.OnPointerEnter = _ => { _controlsHovered = true; WakeControls(); };
        controls.OnPointerLeave = _ => { _controlsHovered = false; WakeControls(); };
    }

    private void VideoClick(PointerEvent e)
    {
        var click = ++_clickSequence;
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            return;
        }

        Run(async () =>
        {
            await Task.Delay(250, _lifetime.Token);
            if (_immersive && click == _clickSequence)
            {
                await Player.TogglePlayPauseAsync();
            }
        });
    }

    private Div Stage()
    {
        var item = CurrentItem!;
        var video = Player.IsVideo;
        var stage = Box("stage" + (NativeVideo && _showingControls ? " native" : ""));
        stage.OnPointerMove = _ => WakeControls();
        stage.OnWheel = e =>
        {
            VolumeBy(-Math.Sign(e.DeltaY) * 3);
            e.PreventDefault();
        };
        if (Player.PlaybackError is { } error)
        {
            stage.Children.Add(Box("playback-error", Empty("无法播放此文件", error, Box("actions",
                Command(L.RefreshCw, "重试", () => Run(() => Player.PlayCurrentAsync(_lifetime.Token)), "accent"),
                Command(L.FolderOpen, "打开其他文件", () => PickFiles())), L.CircleAlert)));
        }
        else if (video)
        {
            var picture = Box("video-stage");
            if (!NativeVideo || _dialog is null)
            {
                var output = GetVideoOutput();
                // GLX 初始化可能在首次布局后回退。即使输出对象相同，也必须卸载原生子窗口。
                picture.Children.Add(new VideoSurface { Key = output.UsesNativeSurface, Output = output });
            }

            picture.OnClick = VideoClick;
            stage.Children.Add(picture);
        }
        else
        {
            if (item.ArtworkPath is { } path)
            {
                stage.Children.Add(new Image { Source = ImageSource.FromFile(path), Class = "stage-backdrop", Alt = "" });
            }

            stage.Children.Add(Box("audio-stage", Artwork(item, "album-art", 96),
                Label(item.DisplayTitle, "song-title ellipsis"), Label(item.DisplayMeta, "song-artist ellipsis")));
        }

        if (_showingControls || !video)
        {
            var header = Caption(true);
            HoverControls(header);
            stage.Children.Add(header);
            stage.Children.Add(PlayerBar(true));
        }

        return stage;
    }

    private Div PlayerBar(bool immersive)
    {
        var item = CurrentItem!;
        var width = immersive ? _width - 48 : PageWidth - (Narrow ? 0 : 120);
        var narrow = width < 630;
        var bar = Box(immersive ? "player stage-player" : "player mini-player");
        if (!immersive && !Narrow)
        {
            bar.Children.Add(Press("展开播放器", "cover-button", () => SetImmersive(true),
                Artwork(item.ArtworkPath, item.Kind == MediaItemKind.Video, "player-art", 32, _playingCover),
                Box("expand-art", Glyph(L.Maximize2, 18))));
            if (item.ArtworkPath is { } path && _coverKey == (path, Dark))
            {
                bar.Style = _coverStyle;
            }
        }

        var body = Box("player-body");
        if (!immersive)
        {
            body.Children.Add(Press("展开播放器", "now", () => SetImmersive(true),
                Label(item.DisplayTitle, "now-title ellipsis"),
                Label(_loading ? "正在打开…" : Player.IsVideo ? Path.GetFileName(item.Path) : item.DisplayArtist, "now-artist ellipsis")));
        }

        body.Children.Add(new SeekBar { Player = Player, Seek = position => Run(() => Player.SeekAsync(position)) });
        var controls = Box("transport",
            Tool(Symbols.Previous, "上一项 (P)", () => Run(() => Player.PreviousAsync()), "", 19),
            Tool(_playing ? L.Pause : L.Play, _playing ? "暂停 (空格)" : "播放 (空格)",
                () => Run(() => Player.TogglePlayPauseAsync()), "play-button", 20),
            Tool(Symbols.Next, "下一项 (N)", () => Run(() => Player.NextAsync()), "", 19),
            new PlaybackTime { Player = Player, Short = Narrow },
            Box("grow"),
            new VolumeControl
            {
                Player = Player,
                Narrow = narrow,
                SetVolume = value => Run(() => SetVolumeAsync(value)),
                Toggle = () => Run(() => Player.ToggleMuteAsync())
            },
            Narrow ? null : Tool(Symbols.Shuffle, Player.IsShuffle ? "关闭随机播放" : "随机播放",
                Player.ToggleShuffle, Player.IsShuffle ? "on" : ""),
            Narrow ? null : Tool(Player.RepeatMode == RepeatMode.One ? Symbols.RepeatOne : Symbols.Repeat,
                Player.RepeatMode switch { RepeatMode.All => "循环全部", RepeatMode.One => "单曲循环", _ => "不循环" },
                Player.CycleRepeatMode, Player.RepeatMode == RepeatMode.None ? "" : "on"),
            narrow ? null : Tool(Symbols.Queue, "播放队列", () => Go(Page.Queue)),
            HostWindow is null ? null : Tool(Fullscreen ? L.Minimize2 : Symbols.Fullscreen,
                Fullscreen ? "退出全屏 (F)" : "全屏 (F)", ToggleFullscreen),
            Tool(L.Ellipsis, "更多播放选项", PlayerMenu));
        body.Children.Add(controls);
        bar.Children.Add(body);
        if (immersive)
        {
            HoverControls(bar);
        }

        return bar;
    }

    private void PlayerMenu()
    {
        if (CurrentItem is not { } item)
        {
            return;
        }

        Menu(item.DisplayTitle,
            Option(L.FolderOpen, "打开文件", () => PickFiles()),
            Option(L.Info, "媒体信息", () => ShowProperties(item)),
            Option(Symbols.Playlist, "添加到播放列表", () => ChoosePlaylist([item])),
            Option(Symbols.Queue, "播放队列", () => Go(Page.Queue)),
            Narrow ? Option(Symbols.Shuffle, "随机播放", Player.ToggleShuffle, Player.IsShuffle) : null,
            Narrow ? Option(Symbols.Repeat, "切换循环模式", Player.CycleRepeatMode, Player.RepeatMode != RepeatMode.None) : null,
            Option(L.Square, "停止播放", () => Run(() => Player.StopAsync())));
    }
}

internal sealed partial class VideoSurface : Component
{
    public IVideoOutput Output { get; set; } = null!;

    protected override Node Build() => Output.Surface;

    protected override void OnUnmount() => Output.Hide();
}
