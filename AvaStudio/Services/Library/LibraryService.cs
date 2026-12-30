using AvaStudio.Helpers;
using System.Text.Json;
using System.Text.Json.Serialization;
using AvaStudio.Models;
using AvaStudio.Services.Settings;

namespace AvaStudio.Services.Library;

/// <summary>
/// 本地资料库：枚举配置目录、读取标签、缓存元数据并按歌曲/专辑/艺术家/视频文件夹聚合。
/// 扫描在后台线程完成；完成后的不可变 <see cref="Snapshot"/> 在 UI 线程替换，
/// AwAUI 页面只消费快照，不直接访问文件系统。
/// </summary>
public sealed class LibraryService
{
    /// <summary>资料库缓存文件名。</summary>
    private const string CacheFileName = "library-cache.json";

    // v4 为 NativeAOT 显式选择解析器，并以标题拼音排序。v3 可先显示，在下次扫描时重读标签。
    private const int CacheVersion = 4;

    /// <summary>最近播放记录文件名。</summary>
    private const string RecentFileName = "recent.json";

    /// <summary>最近播放最多保留的条目数。</summary>
    private const int MaxRecentItems = 30;

    /// <summary>并发读取标签的最大文件数。</summary>
    private const int MetadataParallelism = 4;

    /// <summary>扫描时跳过的系统/隐藏文件属性。</summary>
    private const FileAttributes SkippedAttributes =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    private readonly AppSettingsService _settings;
    private readonly MediaMetadataReader _reader;
    private readonly string _cacheFilePath;
    private readonly string _recentFilePath;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private List<MediaItem> _recentItems = [];
    private bool _upgradeCache;
    private int _historyRevision;
    private CancellationTokenSource? _scanCancellation;
    private LibrarySnapshot _snapshot = LibrarySnapshot.Empty;

    public LibraryService(
        AppSettingsService settings,
        ArtworkStore artworkStore,
        IVideoThumbnailProvider? videoThumbnailProvider = null)
    {
        _settings = settings;
        _reader = new MediaMetadataReader(artworkStore, videoThumbnailProvider);
        _cacheFilePath = Path.Combine(settings.SettingsDirectory, CacheFileName);
        _recentFilePath = Path.Combine(settings.SettingsDirectory, RecentFileName);
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>当前资料库快照；始终非 null。</summary>
    public LibrarySnapshot Snapshot => _snapshot;

    /// <summary>最近播放条目，最新的在前。</summary>
    public IReadOnlyList<MediaItem> RecentItems => _recentItems;

    /// <summary>是否正在扫描。</summary>
    public bool IsScanning { get; private set; }

    /// <summary>当前扫描状态文本，供状态栏/设置页显示。</summary>
    public string ScanStatus { get; private set; } = "尚未扫描资料库";

    /// <summary>资料库内容发生变化时触发。</summary>
    public event EventHandler? Changed;

    /// <summary>最近播放列表发生变化时触发。</summary>
    public event EventHandler? RecentChanged;

    /// <summary>扫描进度；事件在报告线程触发，订阅者应自行调度回 UI。</summary>
    public event EventHandler<LibraryScanProgress>? ScanProgressChanged;

    /// <summary>扫描开始/结束或状态文本变化时触发。</summary>
    public event EventHandler? ScanStateChanged;

    /// <summary>
    /// 读取本机缓存与最近播放记录。不会枚举目录，启动时可以先显示上次结果。
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            // 在 UI 线程捕获配置。后台读取期间用户可以继续操作和清空历史。
            var videoRoots = _settings.VideoFolders.ToArray();
            var hasLibrary = videoRoots.Length > 0 || _settings.MusicFolders.Count > 0;
            var recordRecent = _settings.RecordRecentPlayback;
            var revision = _historyRevision;
            var (snapshot, upgrade, recent) = await Task.Run(() =>
            {
                var cache = hasLibrary ? LoadCache() : null;
                var items = (cache?.Items ?? []).Where(static item => !string.IsNullOrWhiteSpace(item?.Path))
                    .DistinctBy(static item => item.Path, MediaPath.Comparer)
                    .ToArray();
                var history = recordRecent
                    ? (LoadRecent() ?? []).Where(static item => File.Exists(item?.Path)).ToList()
                    : [];
                var snapshot = BuildSnapshot(items, videoRoots, new HashSet<string>(MediaPath.Comparer));
                return (snapshot, cache is { Version: < CacheVersion }, history);
            }, cancellationToken).ConfigureAwait(true);

            cancellationToken.ThrowIfCancellationRequested();
            _snapshot = snapshot;
            _upgradeCache = upgrade;
            if (revision == _historyRevision && _settings.RecordRecentPlayback)
            {
                _recentItems = recent;
            }

            if (!_settings.RecordRecentPlayback)
            {
                DeleteRecentFile();
            }
        }
        finally
        {
            _refreshGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        RecentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>扫描全部已配置文件夹。取消时保留上一次成功的快照。</summary>
    public async Task<LibraryScanResult> RefreshAsync(
        IProgress<LibraryScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _scanCancellation = cancellation;
        try
        {
            var token = cancellation.Token;
            var musicFolders = _settings.MusicFolders.ToArray();
            var videoFolders = _settings.VideoFolders.ToArray();
            var previous = Snapshot;

            SetScanState(true, "正在枚举媒体文件…");
            ScanProgressChanged?.Invoke(this, new LibraryScanProgress(0, 0, string.Empty));

            var (snapshot, updated) = await Task.Run(() =>
            {
                _reader.ResetFolderArtwork();
                var tree = EnumerateMediaTree(musicFolders, videoFolders, token);
                var files = tree.Files;
                var results = new MediaItem[files.Count];
                var updatedCount = 0;
                var completed = 0;
                Parallel.For(0, files.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = MetadataParallelism,
                    CancellationToken = token,
                }, index =>
                {
                    var file = files[index];
                    var cached = previous.Find(file.Path);
                    try
                    {
                        if (cached is not null && !_upgradeCache && cached.Kind == file.Kind &&
                            IsUnchanged(cached, file.Info) && _reader.Reuse(cached) is { } usable)
                        {
                            results[index] = usable;
                        }
                        else
                        {
                            results[index] = _reader.Read(file.Info, cached);
                        }

                        if (!ReferenceEquals(results[index], cached))
                        {
                            Interlocked.Increment(ref updatedCount);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // 文件在枚举后被移动或失去访问权限，继续处理其它文件。
                    }

                    var done = Interlocked.Increment(ref completed);
                    if (done == files.Count || done % 64 == 0)
                    {
                        var value = new LibraryScanProgress(done, files.Count, file.Path);
                        ScanProgressChanged?.Invoke(this, value);
                        progress?.Report(value);
                    }
                });

                token.ThrowIfCancellationRequested();
                var changed = _upgradeCache || updatedCount > 0 || files.Count != previous.Items.Count
                    || Array.IndexOf(results, null) >= 0;
                var items = changed
                    ? MediaQuery.Select(results.OfType<MediaItem>(), MediaOrder.Title, false, token: token)
                    : previous.Items.ToArray();
                var next = BuildSnapshot(items, videoFolders, tree.VideoDirectories);
                token.ThrowIfCancellationRequested();
                // 空目录变动仍反映到新快照，未变更的媒体不重复排序或写盘。
                if (changed)
                {
                    SaveCache(items);
                }

                return (next, updatedCount);
            }, token).ConfigureAwait(true);

            _snapshot = snapshot;
            _upgradeCache = false;
            SetScanState(false, snapshot.Items.Count > 0
                ? $"资料库已更新：{snapshot.MusicItems.Count} 首歌曲，{snapshot.VideoItems.Count} 个视频"
                : musicFolders.Length + videoFolders.Length == 0
                    ? "尚未添加资料库文件夹"
                    : "资料库中没有可用的媒体文件");
            Changed?.Invoke(this, EventArgs.Empty);
            return new LibraryScanResult(snapshot.Items.Count, updated, snapshot.Items.Count - updated, false, null);
        }
        catch (OperationCanceledException)
        {
            SetScanState(false, "已取消资料库扫描");
            return new LibraryScanResult(Snapshot.Items.Count, 0, 0, true, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetScanState(false, $"资料库扫描失败：{exception.Message}");
            return new LibraryScanResult(Snapshot.Items.Count, 0, 0, false, exception);
        }
        finally
        {
            _scanCancellation = null;
            _refreshGate.Release();
        }
    }

    public void CancelScan() => _scanCancellation?.Cancel();

    /// <summary>更新扫描状态并通知订阅者。</summary>
    private void SetScanState(bool isScanning, string status)
    {
        IsScanning = isScanning;
        ScanStatus = status;
        ScanStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>根据路径查找资料库中的条目。</summary>
    public MediaItem? Find(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return _snapshot.Find(path);
    }

    /// <summary>批量导入只投递一次后台工作，保持顺序，避免每个文件切回 UI。</summary>
    public Task<MediaItem[]> LoadItemsAsync(string[] paths, CancellationToken token = default)
    {
        var snapshot = Snapshot;
        var recent = RecentItems.ToArray();
        return Task.Run(() =>
        {
            var items = new MediaItem?[paths.Length];
            Parallel.For(0, paths.Length, new ParallelOptions
            {
                MaxDegreeOfParallelism = MetadataParallelism,
                CancellationToken = token,
            }, index =>
            {
                try
                {
                    var path = paths[index];
                    var info = new FileInfo(path);
                    var cached = snapshot.Find(path)
                        ?? recent.FirstOrDefault(item => MediaPath.Comparer.Equals(item.Path, path));
                    items[index] = cached is not null && IsUnchanged(cached, info)
                        ? cached
                        : _reader.Read(info, cached, extractThumbnail: paths.Length == 1);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // 文件在选择后可能已经失效。
                }
            });
            return items.OfType<MediaItem>().ToArray();
        }, token);
    }

    /// <summary>失败后重试时文件可能已修复。重新读取元数据，保留首次加入时间。</summary>
    internal Task<MediaItem> ReloadItemAsync(MediaItem item, CancellationToken token) =>
        Task.Run(() => _reader.Read(item.Path, item), token);

    /// <summary>记录一次播放，并更新最近播放列表。</summary>
    public void MarkPlayed(MediaItem item, TimeSpan playbackDuration = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        // 关闭“记录最近播放”后不保留任何播放历史。
        if (!_settings.RecordRecentPlayback)
        {
            return;
        }

        _historyRevision++;
        var played = item.WithLastPlayed(DateTimeOffset.UtcNow);
        // 部分 MKV 的标签没有提供时长。复用 libmpv 打开文件时已取得的值，避免再读文件。
        if (played.Duration == TimeSpan.Zero && playbackDuration > TimeSpan.Zero)
        {
            played = played with { Duration = playbackDuration };
        }

        _recentItems.RemoveAll(existing =>
            MediaPath.Comparer.Equals(existing.Path, played.Path));
        _recentItems.Insert(0, played);
        if (_recentItems.Count > MaxRecentItems)
        {
            _recentItems.RemoveRange(MaxRecentItems, _recentItems.Count - MaxRecentItems);
        }

        // 最近播放是轻量数据，直接写盘可以保证异常退出时仍可恢复。
        SaveRecent();
        RecentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>清空最近播放记录并删除记录文件。</summary>
    public void ClearRecent()
    {
        _historyRevision++;
        _recentItems.Clear();
        DeleteRecentFile();
        RecentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>重新生成歌曲/专辑/艺术家/视频文件夹聚合快照。</summary>
    private static LibrarySnapshot BuildSnapshot(
        MediaItem[] items,
        string[] roots,
        HashSet<string> directories)
    {
        // 扫描和持久化的列表已经按标题排序。过滤、分组可保留原顺序。
        var musicItems = items.Where(static item => item.Kind == MediaItemKind.Audio).ToArray();
        var videoItems = items.Where(static item => item.Kind == MediaItemKind.Video).ToArray();
        var byDirectory = videoItems.ToLookup(
            static item => Path.GetDirectoryName(item.Path) ?? string.Empty, MediaPath.Comparer);
        var videoFolders = byDirectory
            .Where(static group => !string.IsNullOrWhiteSpace(group.Key))
            .Select(static group => new VideoFolderGroup(group.Key, group.ToArray()))
            .OrderBy(static group => group.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        // 只读缓存时补齐中间目录；一次按父路径建索引，避免每个节点遍历整棵树。
        foreach (var group in byDirectory)
        {
            var path = group.Key;
            while (!string.IsNullOrEmpty(path) && directories.Add(path))
            {
                path = Path.GetDirectoryName(path);
            }
        }

        var children = directories.ToLookup(static path => Path.GetDirectoryName(path), MediaPath.Comparer);
        var nodes = new Dictionary<string, VideoDirectoryNode>(directories.Count, MediaPath.Comparer);
        VideoDirectoryNode BuildNode(string path)
        {
            if (nodes.TryGetValue(path, out var node))
            {
                return node;
            }

            var subfolders = children[path]
                .OrderBy(static child => Path.GetFileName(child), StringComparer.CurrentCultureIgnoreCase)
                .Select(BuildNode)
                .ToArray();
            return nodes[path] = new VideoDirectoryNode(path, subfolders, byDirectory[path].ToArray());
        }

        var videoRoots = roots.Where(Directory.Exists)
            .Select(static root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
            .Distinct(MediaPath.Comparer)
            .Select(BuildNode)
            .OrderBy(static node => node.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        return new LibrarySnapshot(items, musicItems, videoItems, BuildAlbums(musicItems),
            BuildArtists(musicItems), videoFolders, videoRoots)
        { Directories = nodes };
    }

    /// <summary>按专辑名与专辑艺术家聚合音频。</summary>
    private static AlbumGroup[] BuildAlbums(IReadOnlyList<MediaItem> musicItems)
    {
        return musicItems
            .GroupBy(
                static item => $"{item.DisplayAlbum}\u001F{item.DisplayAlbumArtist}",
                StringComparer.CurrentCultureIgnoreCase)
            .Select(
                static group =>
                {
                    var items = group
                        .OrderBy(static item => item.TrackNumber ?? uint.MaxValue)
                        .ThenBy(static item => item.DisplayTitle, StringComparer.CurrentCultureIgnoreCase)
                        .ToArray();
                    var first = items[0];
                    var artwork = items.Select(static item => item.ArtworkPath)
                        .FirstOrDefault(static path => !string.IsNullOrWhiteSpace(path));
                    return new AlbumGroup(
                        group.Key,
                        first.DisplayAlbum,
                        first.DisplayAlbumArtist,
                        artwork,
                        items);
                })
            .OrderBy(static album => album.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static album => album.Artist, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>按曲目艺术家聚合音频，并附带其专辑。</summary>
    private static ArtistGroup[] BuildArtists(IReadOnlyList<MediaItem> musicItems)
    {
        return musicItems
            .GroupBy(static item => item.DisplayArtist, StringComparer.CurrentCultureIgnoreCase)
            .Select(
                static group =>
                {
                    var items = group
                        .OrderBy(static item => item.DisplayAlbum, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(static item => item.TrackNumber ?? uint.MaxValue)
                        .ThenBy(static item => item.DisplayTitle, StringComparer.CurrentCultureIgnoreCase)
                        .ToArray();
                    var albums = BuildAlbums(items);
                    return new ArtistGroup(group.Key, albums, items);
                })
            .OrderBy(static artist => artist.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// 递归枚举所有资料库文件夹中的媒体文件。隐藏、系统与重解析点会被跳过，
    /// 单个目录不可访问不会影响其它目录。
    /// </summary>
    private static ScannedTree EnumerateMediaTree(
        string[] musicFolders, string[] videoFolders, CancellationToken cancellationToken)
    {
        var results = new List<ScannedFile>();
        var videoDirectories = new HashSet<string>(MediaPath.Comparer);
        var seen = new HashSet<string>(MediaPath.Comparer);
        var pending = new Stack<(string Path, bool Video)>();
        // 视频根先出栈，即使音乐根与视频根重叠也只枚举一次。
        foreach (var path in musicFolders)
        {
            pending.Push((path, false));
        }

        foreach (var path in videoFolders)
        {
            pending.Push((path, true));
        }

        var options = new EnumerationOptions { AttributesToSkip = SkippedAttributes, IgnoreInaccessible = true };
        while (pending.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(folder.Path))
            {
                continue;
            }

            try
            {
                var directory = new DirectoryInfo(folder.Path);
                if (folder.Video)
                {
                    videoDirectories.Add(directory.FullName);
                }

                foreach (var entry in directory.EnumerateFileSystemInfos("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo)
                    {
                        pending.Push((entry.FullName, folder.Video));
                    }
                    else if (entry is FileInfo file && MediaFileTypes.TryClassify(entry.FullName, out var kind))
                    {
                        results.Add(new ScannedFile(file, kind));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 目录可能在遍历期间被删除。
            }
        }

        return new ScannedTree(results, videoDirectories);
    }

    /// <summary>判断缓存条目是否仍与磁盘文件一致。</summary>
    private static bool IsUnchanged(MediaItem cached, FileInfo info) =>
        info.Exists && cached.FileSize == info.Length && cached.FileModifiedTicks == info.LastWriteTimeUtc.Ticks;

    /// <summary>读取资料库缓存；失败时返回 null。</summary>
    private LibraryCacheDocument? LoadCache()
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return null;
            }

            using var json = File.OpenRead(_cacheFilePath);
            var document = JsonSerializer.Deserialize(json, LibraryJsonContext.Default.LibraryCacheDocument);
            return document is { Version: >= 3 and <= CacheVersion } ? document : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>原子写入资料库缓存。</summary>
    private void SaveCache(MediaItem[] items)
    {
        try
        {
            Directory.CreateDirectory(_settings.SettingsDirectory);
            var document = new LibraryCacheDocument
            {
                Version = CacheVersion,
                SavedUtc = DateTimeOffset.UtcNow,
                Items = [.. items],
            };
            AtomicFile.Write(_cacheFilePath, stream =>
                JsonSerializer.Serialize(stream, document, LibraryJsonContext.Default.LibraryCacheDocument));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 缓存写入失败只影响下次启动速度，不影响当前会话。
        }
    }

    /// <summary>读取最近播放记录；失败时返回空列表。</summary>
    private List<MediaItem>? LoadRecent()
    {
        try
        {
            if (!File.Exists(_recentFilePath))
            {
                return null;
            }

            var json = File.ReadAllText(_recentFilePath);
            var document = JsonSerializer.Deserialize(json, LibraryJsonContext.Default.RecentDocument);
            return document?.Items?.Take(MaxRecentItems).ToList();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>原子写入最近播放记录；关闭记录功能时改为删除文件。</summary>
    private void SaveRecent()
    {
        if (!_settings.RecordRecentPlayback)
        {
            DeleteRecentFile();
            return;
        }

        try
        {
            Directory.CreateDirectory(_settings.SettingsDirectory);
            var document = new RecentDocument { Items = [.. _recentItems] };
            AtomicFile.Write(_recentFilePath, stream =>
                JsonSerializer.Serialize(stream, document, LibraryJsonContext.Default.RecentDocument));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 最近播放记录不是关键数据，写入失败时保持内存状态。
        }
    }

    /// <summary>删除最近播放记录文件；文件不存在或无法删除时保持静默。</summary>
    private void DeleteRecentFile()
    {
        try
        {
            if (File.Exists(_recentFilePath))
            {
                File.Delete(_recentFilePath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 隐私开关已经生效；删除失败时不能让它阻断资料库操作。
        }
    }

    /// <summary>设置变化时立即响应“关闭最近播放记录”，清空内存并删除文件。</summary>
    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_settings.RecordRecentPlayback)
        {
            return;
        }

        if (_recentItems.Count == 0 && !File.Exists(_recentFilePath))
        {
            return;
        }

        _historyRevision++;
        _recentItems.Clear();
        DeleteRecentFile();
        RecentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>扫描到的文件及其推断类型。</summary>
    private readonly record struct ScannedFile(FileInfo Info, MediaItemKind Kind)
    {
        public string Path => Info.FullName;
    }

    /// <summary>一次目录枚举的结果：媒体文件与视频目录集合。</summary>
    private sealed record ScannedTree(List<ScannedFile> Files, HashSet<string> VideoDirectories);
}

/// <summary>一次扫描的结果摘要。</summary>
public sealed record LibraryScanResult(
    int TotalItems,
    int UpdatedItems,
    int ReusedItems,
    bool WasCancelled,
    Exception? Error);

/// <summary>资料库缓存 JSON 文档。</summary>
internal sealed class LibraryCacheDocument
{
    public int Version { get; set; }

    public DateTimeOffset SavedUtc { get; set; }

    public List<MediaItem> Items { get; set; } = [];
}

/// <summary>最近播放 JSON 文档。</summary>
internal sealed class RecentDocument
{
    public List<MediaItem> Items { get; set; } = [];
}

/// <summary>NativeAOT 友好的资料库 JSON 序列化上下文。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(LibraryCacheDocument))]
[JsonSerializable(typeof(RecentDocument))]
[JsonSerializable(typeof(List<MediaItem>))]
internal sealed partial class LibraryJsonContext : JsonSerializerContext
{
}
