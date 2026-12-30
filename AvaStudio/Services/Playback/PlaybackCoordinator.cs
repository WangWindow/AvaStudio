using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AvaStudio.Models;
using AvaStudio.Playback;
using AvaStudio.Playback.Mpv;
using AvaStudio.Platform;
using AvaStudio.Services.Library;
using AvaStudio.Services.Settings;

namespace AvaStudio.Services.Playback;

/// <summary>循环模式。</summary>
public enum RepeatMode
{
    /// <summary>不循环，播放到队尾停止。</summary>
    None,

    /// <summary>循环整个队列。</summary>
    All,

    /// <summary>单曲循环。</summary>
    One,
}

/// <summary>
/// 播放协调层：维护运行时的播放队列，把队列操作映射到单文件 <see cref="IPlaybackSession"/>，
/// 并把引擎快照转换成界面可消费的状态。媒体核心仍然只认识单个文件；
/// 队列、随机、循环和自动下一首都在这里完成。
/// </summary>
public sealed class PlaybackCoordinator : IAsyncDisposable
{
    /// <summary>上一首时回到开头的判定阈值。</summary>
    private static readonly TimeSpan PreviousRestartThreshold = TimeSpan.FromSeconds(3);

    private readonly LibraryService _library;
    private readonly AppSettingsService _settings;
    private readonly Func<IVideoOutput?> _videoOutputAccessor;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly Random _random = new();
    private readonly Timer _volumeSaveTimer;
    private readonly Action<Action> _post;
    private readonly CancellationTokenSource _lifetime = new();

    private MpvSession? _session;
    private bool _audioOnly;
    private long _lastSnapshotRevision = -1;
    private long _lastPlayedGeneration = -1;
    private bool _disposed;
    private bool _autoAdvancePending;
    private MediaItem? _currentItem;
    private int _currentIndex = -1;
    private PlaybackSnapshot _snapshot = PlaybackSnapshot.Initial;
    private bool _shuffle;
    private RepeatMode _repeatMode = RepeatMode.None;
    private double _volume = AppSettingsService.DefaultVolume;
    private bool _isMuted;

    public PlaybackCoordinator(
        LibraryService library,
        AppSettingsService settings,
        Func<IVideoOutput?> videoOutputAccessor,
        Action<Action>? post = null)
    {
        var context = SynchronizationContext.Current ?? new SynchronizationContext();
        _post = post ?? (action => context.Post(_ => action(), null));
        _library = library;
        _settings = settings;
        _videoOutputAccessor = videoOutputAccessor;
        _volume = settings.Volume;
        _isMuted = settings.IsMuted;

        // 拖动音量滑块时只更新引擎；停止拖动 500ms 后再写设置文件，避免频繁写盘。
        _volumeSaveTimer = new Timer(_ => _post(() =>
        {
            if (!_disposed)
            {
                _settings.SetVolume(_volume);
            }
        }));
    }

    /// <summary>当前运行时队列。</summary>
    public ObservableCollection<MediaItem> Queue => _queue;

    private readonly PlaybackQueue _queue = [];

    /// <summary>当前播放条目；没有媒体时为 null。</summary>
    public MediaItem? CurrentItem => _currentItem;

    /// <summary>当前条目在队列中的索引；不在队列中时为 -1。</summary>
    public int CurrentIndex => _currentIndex;

    /// <summary>当前引擎快照。</summary>
    public PlaybackSnapshot Snapshot => _snapshot;

    /// <summary>当前媒体的打开或播放错误，回收空闲会话后仍可重试。</summary>
    public string? PlaybackError { get; private set; }

    /// <summary>是否随机播放。</summary>
    public bool IsShuffle => _shuffle;

    /// <summary>循环模式。</summary>
    public RepeatMode RepeatMode => _repeatMode;

    /// <summary>当前音量 0..100。</summary>
    public double Volume => _volume;

    /// <summary>是否静音。</summary>
    public bool IsMuted => _isMuted;

    /// <summary>当前媒体是否为视频。</summary>
    public bool IsVideo => _currentItem?.Kind == MediaItemKind.Video;

    /// <summary>播放器状态或队列发生变化。</summary>
    public event EventHandler? StateChanged;

    /// <summary>当前媒体发生变化（包括切歌与停止）。</summary>
    public event EventHandler? CurrentItemChanged;

    /// <summary>需要向用户展示的状态消息。</summary>
    public event Action<string>? StatusReported;

    /// <summary>
    /// 播放一个媒体条目。提供 <paramref name="context"/> 时用它替换运行时队列；
    /// 不提供时保留当前队列，仅在条目不存在时追加。
    /// </summary>
    public async Task PlayAsync(
        MediaItem item,
        IReadOnlyList<MediaItem>? context = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ThrowIfDisposed();

        if (context is not null)
        {
            ReplaceQueue(context, item);
        }
        else
        {
            var index = IndexOf(item);
            if (index < 0)
            {
                Queue.Add(item);
                index = Queue.Count - 1;
            }

            SetCurrentIndex(index);
        }

        await PlayCurrentAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>播放队列中当前条目；用于播放/暂停按钮与自动续播。</summary>
    public async Task PlayCurrentAsync(CancellationToken cancellationToken = default)
    {
        var item = _currentItem;
        if (item is null)
        {
            return;
        }

        try
        {
            if (PlaybackError is not null)
            {
                var refreshed = await _library.ReloadItemAsync(item, cancellationToken).ConfigureAwait(true);
                if (_disposed || !ReferenceEquals(item, _currentItem))
                {
                    return;
                }

                item = refreshed;
                _queue[_currentIndex] = item;
                SetCurrentIndex(_currentIndex);
            }

            var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(true);
            if (_disposed || !ReferenceEquals(_currentItem, item))
            {
                return;
            }

            await session.OpenAsync(new LocalMediaSource(item.Path), cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (!_disposed && ReferenceEquals(item, _currentItem))
            {
                PlaybackError = exception.Message;
                ReportStatus(PlaybackError);
            }
        }
    }

    /// <summary>切换播放/暂停。没有当前条目时尝试播放队列第一项。</summary>
    public async Task TogglePlayPauseAsync(CancellationToken cancellationToken = default)
    {
        if (_currentItem is null)
        {
            if (Queue.Count > 0)
            {
                SetCurrentIndex(0);
                await PlayCurrentAsync(cancellationToken).ConfigureAwait(true);
            }

            return;
        }

        try
        {
            // 队列首次加入条目时当前项已存在但引擎尚未加载；此时按播放应打开当前文件。
            if (PlaybackError is not null || _snapshot.Phase == PlaybackPhase.Idle ||
                !MediaPath.Comparer.Equals(_snapshot.Source?.Path, _currentItem.Path))
            {
                await PlayCurrentAsync(cancellationToken).ConfigureAwait(true);
                return;
            }

            var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(true);
            switch (_snapshot.Phase)
            {
                case PlaybackPhase.Playing:
                    await session.PauseAsync(cancellationToken).ConfigureAwait(true);
                    break;
                case PlaybackPhase.Paused:
                case PlaybackPhase.Stopped:
                case PlaybackPhase.Ended:
                case PlaybackPhase.Failed:
                case PlaybackPhase.Idle:
                    await session.PlayAsync(cancellationToken).ConfigureAwait(true);
                    break;
                case PlaybackPhase.Opening:
                case PlaybackPhase.Closing:
                default:
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportStatus($"播放控制失败：{exception.Message}");
        }
    }

    /// <summary>播放下一首；自动续播时遵循循环模式。</summary>
    public async Task NextAsync(bool automatic = false, CancellationToken cancellationToken = default)
    {
        if (Queue.Count == 0)
        {
            return;
        }

        if (automatic && _repeatMode == RepeatMode.One)
        {
            await PlayCurrentAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        var nextIndex = GetNextIndex(automatic);
        if (nextIndex < 0)
        {
            return;
        }

        SetCurrentIndex(nextIndex);
        await PlayCurrentAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>播放上一首；播放超过阈值时先回到开头。</summary>
    public async Task PreviousAsync(CancellationToken cancellationToken = default)
    {
        if (Queue.Count == 0)
        {
            return;
        }

        if (_snapshot.Position > PreviousRestartThreshold)
        {
            await SeekAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(true);
            return;
        }

        var previousIndex = _currentIndex <= 0 ? Queue.Count - 1 : _currentIndex - 1;
        SetCurrentIndex(previousIndex);
        await PlayCurrentAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>跳转到指定位置；未创建播放会话时忽略。</summary>
    public async Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            await _session.SeekAsync(position, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportStatus($"跳转失败：{exception.Message}");
        }
    }

    /// <summary>设置音量并持久化。</summary>
    public async Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        _volume = Math.Clamp(volume, 0, 100);
        _volumeSaveTimer.Change(500, Timeout.Infinite);
        if (_session is not null)
        {
            try
            {
                await _session.SetVolumeAsync(_volume, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ReportStatus($"音量设置失败：{exception.Message}");
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>切换静音并持久化。</summary>
    public async Task ToggleMuteAsync(CancellationToken cancellationToken = default)
    {
        _isMuted = !_isMuted;
        _settings.SetMuted(_isMuted);
        if (_session is not null)
        {
            try
            {
                await _session.SetMutedAsync(_isMuted, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ReportStatus($"静音设置失败：{exception.Message}");
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>切换随机播放。</summary>
    public void ToggleShuffle()
    {
        _shuffle = !_shuffle;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>设置随机播放（系统媒体控制使用）。</summary>
    public void SetShuffle(bool shuffle)
    {
        if (_shuffle == shuffle)
        {
            return;
        }

        _shuffle = shuffle;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>按“不循环 → 全部循环 → 单曲循环”的顺序切换。</summary>
    public void CycleRepeatMode()
    {
        _repeatMode = _repeatMode switch
        {
            RepeatMode.None => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.None,
        };
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>设置循环模式（系统媒体控制使用）。</summary>
    public void SetRepeatMode(RepeatMode repeatMode)
    {
        if (_repeatMode == repeatMode)
        {
            return;
        }

        _repeatMode = repeatMode;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>向队列追加条目，跳过已存在的路径。</summary>
    public int AddToQueue(IEnumerable<MediaItem> items)
    {
        var added = _queue.AddRange(items);
        if (_currentIndex < 0 && Queue.Count > 0)
        {
            SetCurrentIndex(0);
        }

        if (added > 0)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return added;
    }

    /// <summary>从队列移除条目；移除当前项时顺延到下一项。</summary>
    public bool RemoveFromQueue(MediaItem item)
    {
        var index = IndexOf(item);
        if (index < 0)
        {
            return false;
        }

        var wasCurrent = index == _currentIndex;
        Queue.RemoveAt(index);
        if (wasCurrent)
        {
            if (Queue.Count == 0)
            {
                SetCurrentIndex(-1);
                _ = StopAsync();
            }
            else
            {
                SetCurrentIndex(Math.Min(index, Queue.Count - 1));
                if (Snapshot.Source is not null)
                {
                    _ = PlayCurrentAsync();
                }
            }
        }
        else if (index < _currentIndex)
        {
            _currentIndex--;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>批量移除只替换一次队列，避免连跳多首或在移除过程中意外播放。</summary>
    public async Task RemoveSelectedAsync(IReadOnlySet<string> selected)
    {
        if (_currentItem is null || selected.Count == 0)
        {
            return;
        }

        var retained = Queue.Where(item => !selected.Contains(item.Path)).ToArray();
        if (retained.Length == 0)
        {
            await ClearQueueAsync().ConfigureAwait(true);
            return;
        }

        var removedCurrent = selected.Contains(_currentItem.Path);
        var successor = Queue.Skip(_currentIndex).FirstOrDefault(item => !selected.Contains(item.Path));
        ReplaceQueue(retained, successor ?? retained[^1]);
        if (removedCurrent && Snapshot.Source is not null)
        {
            await PlayCurrentAsync().ConfigureAwait(true);
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>清空队列并停止当前播放。</summary>
    public async Task ClearQueueAsync(CancellationToken cancellationToken = default)
    {
        Queue.Clear();
        SetCurrentIndex(-1);
        if (_session is not null)
        {
            try
            {
                await _session.StopAsync(cancellationToken).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ReportStatus($"停止播放失败：{exception.Message}");
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 播放结束/停止后延迟释放 libmpv 会话和最后一帧；4K 解码/缩放缓冲
    /// 会一直占用到会话销毁，自动切歌时则因进入 Opening 而跳过。
    /// </summary>
    public void ScheduleIdleTrim()
    {
        if (!_disposed)
        {
            _ = TrimAfterDelayAsync(_lifetime.Token);
        }
    }

    private async Task TrimAfterDelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1500, token).ConfigureAwait(true);
            await TrimIdleSessionAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    /// <summary>在播放未继续时释放会话；与 EnsureSession 共用会话锁。</summary>
    private async Task TrimIdleSessionAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _sessionGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_session is null)
            {
                return;
            }

            if (_snapshot.Phase is PlaybackPhase.Opening
                or PlaybackPhase.Playing
                or PlaybackPhase.Paused)
            {
                return;
            }

            try
            {
                await CloseSessionAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"[Playback] 关闭空闲播放会话失败：{exception.Message}");
            }

            // 会话已销毁，保留 CurrentItem 但把引擎快照恢复为空闲；
            // 下次按播放时 TogglePlayPause 会走 PlayCurrent 重新加载文件。
            _snapshot = PlaybackSnapshot.Initial;
            if (!_audioOnly)
            {
                _videoOutputAccessor()?.ReleaseFrame();
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>停止当前播放但保留队列与当前条目，允许重新播放。</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            await _session.StopAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportStatus($"停止播放失败：{exception.Message}");
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>按路径查找队列索引。</summary>
    public int IndexOf(MediaItem item)
    {
        for (var index = 0; index < Queue.Count; index++)
        {
            if (MediaPath.Comparer.Equals(Queue[index].Path, item.Path))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>关闭播放会话并释放原生上下文。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _volumeSaveTimer.Dispose();
        _settings.SetVolume(_volume);
        await _sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
            _lifetime.Dispose();
        }
    }

    // 调用者持有 _sessionGate。MpvSession 负责先停止事件线程，再释放其独占的运行时。
    private async Task CloseSessionAsync()
    {
        if (_session is not { } session)
        {
            return;
        }

        _session = null;
        session.SnapshotChanged -= OnSnapshotChanged;
        await session.CloseAsync().ConfigureAwait(false);
    }

    // libmpv 释放正在使用的渲染上下文会关闭视频轨。重建整个会话，保留队列、
    // 音量、静音和当前进度。只允许硬件到软件的单向回退，不循环重试损坏的媒体。
    internal async Task RecoverVideoAsync()
    {
        if (_disposed || _currentItem is not { } item)
        {
            return;
        }

        var token = _lifetime.Token;
        PlaybackSnapshot snapshot;
        await _sessionGate.WaitAsync(token).ConfigureAwait(true);
        try
        {
            if (_disposed || _session is null || _videoOutputAccessor() is not CompositedVideoOutput output)
            {
                return;
            }

            snapshot = _session.Snapshot;
            await CloseSessionAsync().ConfigureAwait(true);
            output.ReleaseFrame();
        }
        finally
        {
            _sessionGate.Release();
        }

        if (_disposed || !ReferenceEquals(item, _currentItem)
            || snapshot.Phase is not (PlaybackPhase.Opening or PlaybackPhase.Playing or PlaybackPhase.Paused)
            || snapshot.Source is not { } source || !MediaPath.Comparer.Equals(item.Path, source.Path))
        {
            return;
        }

        var session = await EnsureSessionAsync(token).ConfigureAwait(true);
        if (!_disposed && ReferenceEquals(item, _currentItem) && session.Snapshot.Source is null)
        {
            await session.LoadAsync(source, token, snapshot.Position, snapshot.Phase == PlaybackPhase.Paused);
        }
    }

    /// <summary>确保播放会话已创建；libmpv 缺失或初始化失败时抛出带中文说明的异常。</summary>
    private async Task<MpvSession> EnsureSessionAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        MpvRuntime? runtime = null;
        try
        {
            ThrowIfDisposed();
            if (_session is not null)
            {
                if (!_audioOnly || !IsVideo)
                {
                    return _session;
                }

                await CloseSessionAsync().ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
            }

            // 纯音乐启动时避免为封面分配完整的 D3D11 播放设备。
            _audioOnly = !IsVideo;
            var output = _audioOnly ? null : _videoOutputAccessor();
            runtime = await Task.Run(() => MpvRuntime.Create(output), cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            var session = new MpvSession(runtime, _post);
            _session = session;
            _lastSnapshotRevision = -1;
            _lastPlayedGeneration = -1;
            session.SnapshotChanged += OnSnapshotChanged;
            await session.SetVolumeAsync(_volume, cancellationToken).ConfigureAwait(true);
            await session.SetMutedAsync(_isMuted, cancellationToken).ConfigureAwait(true);
            return session;
        }
        catch (Exception exception)
        {
            if (_session is not null)
            {
                await CloseSessionAsync().ConfigureAwait(false);
            }
            else if (runtime is not null)
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }

            if (exception is OperationCanceledException or ObjectDisposedException)
            {
                throw;
            }

            var message = exception is FileNotFoundException or DllNotFoundException or BadImageFormatException
                ? "无法加载 libmpv。请检查应用目录下的 libmpv 文件夹和系统依赖。"
                : $"无法初始化播放引擎。{exception.Message}";
            throw new InvalidOperationException(message, exception);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>把外部提供的集合替换为运行时队列，并定位当前条目。</summary>
    private void ReplaceQueue(IReadOnlyList<MediaItem> context, MediaItem current)
    {
        SetCurrentIndex(_queue.Replace(context, current));
    }

    /// <summary>更新当前索引并通知界面。</summary>
    private void SetCurrentIndex(int index)
    {
        _currentIndex = index;
        var item = index >= 0 && index < Queue.Count ? Queue[index] : null;
        var changed = !ReferenceEquals(_currentItem, item);
        _currentItem = item;
        if (changed)
        {
            PlaybackError = null;
            CurrentItemChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>计算下一首索引；自动播放到队尾且不循环时返回 -1。</summary>
    private int GetNextIndex(bool automatic)
    {
        if (Queue.Count == 0)
        {
            return -1;
        }

        if (_shuffle)
        {
            if (Queue.Count == 1)
            {
                return automatic && _repeatMode == RepeatMode.None ? -1 : 0;
            }

            var candidate = _currentIndex;
            while (candidate == _currentIndex)
            {
                candidate = _random.Next(Queue.Count);
            }

            return candidate;
        }

        if (_currentIndex < Queue.Count - 1)
        {
            return _currentIndex + 1;
        }

        if (_repeatMode == RepeatMode.All || !automatic)
        {
            return 0;
        }

        return -1;
    }

    /// <summary>处理引擎快照；该回调已经被调度到 UI 线程。</summary>
    private void OnSnapshotChanged(object? sender, PlaybackSnapshotChangedEventArgs e)
    {
        // 播放命令和 mpv 回调可能来自不同线程。较晚到达的旧快照不能撤销换片或恢复。
        if (_disposed || !ReferenceEquals(sender, _session) || e.Snapshot.Revision < _lastSnapshotRevision)
        {
            return;
        }

        _lastSnapshotRevision = e.Snapshot.Revision;
        var previous = _snapshot.Phase;
        _snapshot = e.Snapshot;
        if (previous != _snapshot.Phase)
        {
            VideoDiagnostics.Write($"playback generation={_snapshot.Generation} index={_currentIndex} phase={_snapshot.Phase} position={_snapshot.Position}");
        }

        if (_snapshot.Phase is PlaybackPhase.Opening or PlaybackPhase.Playing)
        {
            PlaybackError = null;
        }

        // 只在文件真正开始播放后写入一次历史。加载失败、暂停后继续或已切走的文件都不应重复写盘。
        if (_snapshot.Phase == PlaybackPhase.Playing && _snapshot.Generation != _lastPlayedGeneration
            && _currentItem is { } item && MediaPath.Comparer.Equals(_snapshot.Source?.Path, item.Path))
        {
            _lastPlayedGeneration = _snapshot.Generation;
            _library.MarkPlayed(item, _snapshot.Duration.GetValueOrDefault());
        }

        if (previous != _snapshot.Phase && _snapshot.Phase is PlaybackPhase.Ended or PlaybackPhase.Stopped or PlaybackPhase.Failed)
        {
            ScheduleIdleTrim();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);

        if (previous != PlaybackPhase.Failed && _snapshot.Phase == PlaybackPhase.Failed &&
            _snapshot.Failure is { } failure && _currentItem is not null &&
            MediaPath.Comparer.Equals(_snapshot.Source?.Path, _currentItem.Path))
        {
            PlaybackError = failure.Message.Equals("unrecognized file format", StringComparison.OrdinalIgnoreCase)
                ? "无法识别文件格式，请检查文件是否完整或尝试其他媒体。"
                : failure.Message;
            ReportStatus(PlaybackError);
        }
        else if (previous != PlaybackPhase.Ended && _snapshot.Phase == PlaybackPhase.Ended && !_autoAdvancePending)
        {
            _autoAdvancePending = true;
            _ = AdvanceAfterEndedAsync();
        }
    }

    /// <summary>播放结束后按循环/随机规则自动切歌。</summary>
    private async Task AdvanceAfterEndedAsync()
    {
        try
        {
            await Task.Yield();

            // 关闭“自动播放下一项”后停在当前条目；单曲循环仍是显式循环模式，继续工作。
            if (_disposed || _snapshot.Phase != PlaybackPhase.Ended || (!_settings.AutoAdvance && _repeatMode != RepeatMode.One))
            {
                return;
            }

            await NextAsync(automatic: true).ConfigureAwait(true);
        }
        finally
        {
            _autoAdvancePending = false;
        }
    }

    /// <summary>向界面报告可展示的状态。</summary>
    private void ReportStatus(string message)
    {
        StatusReported?.Invoke(message);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
