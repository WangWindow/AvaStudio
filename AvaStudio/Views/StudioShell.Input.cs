using AwAUI.Platform;
using AwAUI.UI;
using AvaStudio.Models;
using AvaStudio.Services.Library;
using AvaStudio.Services.Settings;

namespace AvaStudio.Views;

internal sealed partial class StudioShell
{
    private void TogglePanel()
    {
        if (Compact)
        {
            _drawer = !_drawer;
        }
        else
        {
            _collapsed = !_collapsed;
        }

        Invalidate();
    }

    private void FocusSearch()
    {
        SetImmersive(false);
        _collapsed = false;
        _drawer = Compact;
        _focusSearch = true;
        Invalidate();
    }

    private bool _focusSearch;

    private void KeyDown(KeyEvent e)
    {
        if (e.IsComposing || e.DefaultPrevented || _closing)
        {
            return;
        }

        var key = e.Key.ToLowerInvariant();
        if (key == "escape")
        {
            Back();
        }
        else if (_dialog is not null)
        {
            return;
        }
        else if (key == "arrowleft" && e.Modifiers == KeyModifiers.Alt)
        {
            Back();
        }
        else if (e.HasPrimaryModifier)
        {
            switch (key)
            {
                case "o": PickFiles(); break;
                case "l": EnterPath(); break;
                case "f": FocusSearch(); break;
                case "e": TogglePanel(); break;
                case "q": Go(Page.Queue); break;
                case "a" when _selecting:
                    _selection.UnionWith(Player.Queue.Select(item => item.Path));
                    Invalidate();
                    break;
                default: return;
            }
        }
        else if (CurrentItem is not null && e.Target?.Tag != "input")
        {
            // 仅把方向键留给有焦点的滑块。拖动进度后依然允许全屏、静音等快捷键。
            if (e.Target?.Role == Role.Slider && key.StartsWith("arrow", StringComparison.Ordinal))
            {
                return;
            }

            switch (key)
            {
                case " ":
                case "k":
                    if (!e.IsRepeat)
                    {
                        Run(() => Player.TogglePlayPauseAsync());
                    }
                    break;
                case "arrowleft": SeekBy(-5); break;
                case "arrowright": SeekBy(5); break;
                case "j": SeekBy(-10); break;
                case "l": SeekBy(10); break;
                case "arrowup": VolumeBy(5); break;
                case "arrowdown": VolumeBy(-5); break;
                case "m":
                    if (!e.IsRepeat)
                    {
                        Run(() => Player.ToggleMuteAsync());
                    }
                    break;
                case "f":
                case "f11":
                    if (!e.IsRepeat)
                    {
                        ToggleFullscreen();
                    }
                    break;
                case "n": Run(() => Player.NextAsync()); break;
                case "p": Run(() => Player.PreviousAsync()); break;
                default: return;
            }
        }
        else
        {
            return;
        }

        e.StopPropagation();
        e.PreventDefault();
    }

    private void SeekBy(double seconds)
    {
        var current = Player.Snapshot;
        var target = Math.Clamp(current.Position.TotalSeconds + seconds, 0,
            (current.Duration ?? CurrentItem?.Duration ?? TimeSpan.Zero).TotalSeconds);
        Run(() => Player.SeekAsync(TimeSpan.FromSeconds(target)));
        WakeControls();
    }

    private void VolumeBy(double delta)
    {
        Run(async () =>
        {
            await SetVolumeAsync(Player.Volume + delta);
            WakeControls();
        });
    }

    private async Task SetVolumeAsync(double value)
    {
        if (Player.IsMuted && value > 0)
        {
            await Player.ToggleMuteAsync();
        }

        await Player.SetVolumeAsync(value);
    }

    private void Drop(DragEvent e)
    {
        e.Effect = e.AllowedEffects & DragDropEffects.Copy;
        var files = e.Data.Files.Select(file => file.Path)
            .Concat(e.Data.Uris.Where(uri => uri.IsFile).Select(uri => uri.LocalPath)).ToArray();
        Run(() => OpenPathsAsync(files, play: Current != Page.Queue, immersive: _immersive));
    }

    private Task OpenArgumentsAsync(string[] arguments)
    {
        var paths = arguments.Where(arg => !arg.StartsWith("--", StringComparison.Ordinal)).ToArray();
        return paths.Length == 0 ? Task.CompletedTask : OpenPathsAsync(paths, play: true, immersive: true);
    }

    private void PickFiles(bool enqueue = false) => Run(async () =>
    {
        var media = new FilePickerFileType("音频和视频");
        foreach (var pattern in MediaFileTypes.PickerPatterns)
        {
            media.Patterns.Add(pattern);
        }

        var result = await Platform.Files.PickFilesAsync(new FilePickerOptions
        {
            AllowMultiple = true,
            Title = enqueue ? "添加到播放队列" : "打开文件",
            FileTypes = { media },
        }, _lifetime.Token);
        if (result.Value is { Count: > 0 } files)
        {
            await OpenPathsAsync(files.Select(file => file.Path).ToArray(), !enqueue, immersive: _immersive);
        }
        else
        {
            OfferPath(result.Status, null, enqueue);
        }
    });

    private void PickFolder(MediaItemKind? library = null, bool enqueue = false) => Run(async () =>
    {
        var result = await Platform.Files.PickFolderAsync(new FilePickerOptions
        {
            Title = library switch
            {
                MediaItemKind.Audio => "添加音乐文件夹",
                MediaItemKind.Video => "添加视频文件夹",
                _ => "打开文件夹",
            },
        }, _lifetime.Token);
        if (result.Value is { } folder)
        {
            await UsePathAsync(folder.Path, library, enqueue);
        }
        else
        {
            OfferPath(result.Status, library, enqueue);
        }
    });

    private void OfferPath(PickerStatus status, MediaItemKind? library, bool enqueue)
    {
        if (status is PickerStatus.Unsupported or PickerStatus.Failed)
        {
            EnterPath(library, enqueue);
        }
        else if (OperatingSystem.IsLinux())
        {
            // AwAUI 的 portal、zenity、kdialog 均不可用时也会返回 Cancelled。
            // 不在用户关闭原生选择器后再弹出窗口，只提供可选的路径入口。
            Notice("未选择文件或文件夹", action: () => EnterPath(library, enqueue), label: "输入路径");
        }
    }

    private void EnterPath(MediaItemKind? library = null, bool enqueue = false)
    {
        var title = library switch
        {
            MediaItemKind.Audio => "添加音乐文件夹",
            MediaItemKind.Video => "添加视频文件夹",
            _ => enqueue ? "添加到队列" : "打开文件或文件夹",
        };
        Prompt(title, library is null ? "本地文件或文件夹路径" : "文件夹路径", "",
            library is null && !enqueue ? "打开" : "添加",
            value => Run(() => UsePathAsync(value.Trim().Trim('"'), library, enqueue)));
    }

    private async Task UsePathAsync(string path, MediaItemKind? library, bool enqueue)
    {
        if (library is null)
        {
            await OpenPathsAsync([path], !enqueue, immersive: _immersive);
            return;
        }

        var result = library == MediaItemKind.Audio
            ? settings.AddMusicFolder(path)
            : settings.AddVideoFolder(path);
        if (result == SettingsAddResult.Added)
        {
            await RefreshLibraryAsync();
        }
        else
        {
            Notice(result == SettingsAddResult.Duplicate ? "此文件夹已在资料库中。" : "无法添加文件夹，请检查目录和写入权限。");
        }
    }

    private async Task RefreshLibraryAsync()
    {
        Library.CancelScan();
        var result = await Library.RefreshAsync(cancellationToken: _lifetime.Token);
        if (!result.WasCancelled)
        {
            Notice(Library.ScanStatus);
        }
    }

    private async Task OpenPathsAsync(IEnumerable<string> paths, bool play, bool immersive = false)
    {
        var token = _lifetime.Token;
        var files = await Task.Run(() => LocalMediaFiles.Expand(paths, token), token);
        if (files.Length == 0)
        {
            Notice("没有可打开的媒体文件，请检查文件格式与路径。");
            return;
        }

        var items = await Library.LoadItemsAsync(files, token);
        if (items.Length == 0 || _closing)
        {
            Notice("无法读取所选媒体。");
            return;
        }

        if (play)
        {
            await PlayAsync(items[0], items, immersive);
        }
        else
        {
            Enqueue(items);
        }
    }

    private void Enqueue(IEnumerable<MediaItem> items)
    {
        var count = Player.AddToQueue(items);
        Notice(count == 0 ? "所选项目已在队列中" : $"已添加 {count} 项到播放队列",
            Current != Page.Queue ? () => Go(Page.Queue) : null, "打开队列");
    }

    private void Play(MediaItem item, IReadOnlyList<MediaItem>? context = null)
    {
        if (CurrentItem is not null && MediaPath.Comparer.Equals(item.Path, CurrentItem.Path)
            && Player.Snapshot.Source is not null)
        {
            if (Player.IsVideo)
            {
                SetImmersive(true);
                if (_playing)
                {
                    return;
                }
            }

            Run(() => Player.TogglePlayPauseAsync());
        }
        else
        {
            Run(() => PlayAsync(item, context));
        }
    }

    private async Task PlayAsync(MediaItem item, IReadOnlyList<MediaItem>? context, bool immersive = false)
    {
        var play = Player.PlayAsync(item, context, _lifetime.Token);
        if (immersive || item.Kind == MediaItemKind.Video)
        {
            SetImmersive(true);
        }

        await play;
        Invalidate();
    }
}
