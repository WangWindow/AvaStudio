using AvaStudio.Models;
using AvaStudio.Services.Library;
using AvaStudio.Services.Playback;
using AvaStudio.Services.Playlists;
using AvaStudio.Services.Settings;
using Xunit;

namespace AvaStudio.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("avastudio-tests-").FullName;
    private readonly AppSettingsService _settings;
    private readonly LibraryService _library;

    public LibraryTests()
    {
        _settings = new AppSettingsService(Path.Combine(_directory, "settings"));
        _library = CreateLibrary();
    }

    private LibraryService CreateLibrary() => new(_settings, new ArtworkStore(_settings.SettingsDirectory));

    [Fact]
    public async Task PlaybackFillsMissingDurationInHistoryAndPreservesKnownDuration()
    {
        var clip = Item(Path.Combine(_directory, "clip.mkv"));
        File.WriteAllText(clip.Path, "");
        var duration = TimeSpan.FromSeconds(6);
        _library.MarkPlayed(clip, duration);
        var restored = CreateLibrary();
        await restored.InitializeAsync();
        Assert.Equal(duration, Assert.Single(restored.RecentItems).Duration);
        Assert.Equal(TimeSpan.Zero, clip.Duration);
        _library.MarkPlayed(clip with { Duration = duration }, TimeSpan.FromSeconds(5));
        Assert.Equal(duration, Assert.Single(_library.RecentItems).Duration);
    }

    private static MediaItem Item(string name)
    {
        // Match the real library. Music can start without constructing a video output.
        MediaFileTypes.TryClassify(name, out var kind);
        return new MediaItem { Path = name, Title = name, Kind = kind };
    }

    [Fact]
    public async Task BatchAppendDeduplicatesInOrderAndNotifiesOnce()
    {
        await using var playback = new PlaybackCoordinator(_library, _settings, () => null);
        var changes = 0;
        playback.Queue.CollectionChanged += (_, _) => changes++;
        var items = Enumerable.Range(0, 10_000).Select(i => Item($"{i}.mp3")).ToArray();

        Assert.Equal(items.Length, playback.AddToQueue(items.Concat(items)));
        Assert.Equal(0, playback.AddToQueue(items));
        Assert.Equal(1, changes);
        Assert.Equal(items, playback.Queue);
        Assert.Same(items[0], playback.CurrentItem);
    }

    [Fact]
    public async Task DistinctLinuxPathsArePreservedInQueueAndPlaylist()
    {
        var items = new[] { Item("A.mp3"), Item("a.mp3"), Item("A.mp3") };
        var expected = OperatingSystem.IsWindows() ? 1 : 2;
        await using var playback = new PlaybackCoordinator(_library, _settings, () => null);
        Assert.Equal(expected, playback.AddToQueue(items));

        var store = new PlaylistStore(_settings);
        var list = store.Create("收藏");
        Assert.Equal(expected, store.AddItems(list, items));
        Assert.Equal(0, store.AddItems(list, items));
        var restored = Assert.Single(new PlaylistStore(_settings).Playlists);
        Assert.Equal("收藏", restored.Name);
        Assert.Equal(expected, restored.Items.Count);
    }

    [Fact]
    public async Task OverlappingRootsAndNestedFoldersSurviveScanAndCacheReload()
    {
        var root = Path.Combine(_directory, "media");
        var nested = Directory.CreateDirectory(Path.Combine(root, "series", "season")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        var video = Path.Combine(nested, "one.mp4");
        var song = Path.Combine(root, "two.flac");
        File.WriteAllText(video, "unreadable metadata");
        File.WriteAllText(song, "unreadable metadata");
        File.WriteAllText(Path.Combine(root, "ignored.txt"), "");
        _settings.AddMusicFolder(root);
        _settings.AddVideoFolder(root);

        var result = await _library.RefreshAsync();
        Assert.Null(result.Error);
        Assert.Equal(2, result.TotalItems);
        Assert.Equal(video, Assert.Single(_library.Snapshot.VideoItems).Path);
        Assert.Equal(song, Assert.Single(_library.Snapshot.MusicItems).Path);
        var tree = Assert.Single(_library.Snapshot.VideoRoots);
        Assert.Contains(tree.Children, child => child.Name == "empty" && child.IsEmpty);
        Assert.Equal(1, tree.TotalVideoCount);
        Assert.Equal(File.GetLastWriteTimeUtc(video).Ticks, tree.LatestModifiedTicks);
        Assert.Equal(video, Assert.Single(_library.Snapshot.Directories[nested].Videos).Path);

        var restored = CreateLibrary();
        await restored.InitializeAsync();
        Assert.Equal(video, restored.Snapshot.VideoRoots.Single().Children.Single()
            .Children.Single().Videos.Single().Path);
        Assert.Equal(1, (await restored.RefreshAsync()).ReusedItems);
        File.Delete(video);
        await restored.RefreshAsync();
        Assert.Empty(restored.Snapshot.VideoItems);
        Assert.Null(restored.Find(video));
    }

    [Fact]
    public async Task CancellingScanPreservesThePublishedSnapshot()
    {
        _settings.AddMusicFolder(_directory);
        File.WriteAllText(Path.Combine(_directory, "one.mp3"), "");
        await _library.RefreshAsync();
        var previous = _library.Snapshot;
        _library.ScanStateChanged += (_, _) =>
        {
            if (_library.IsScanning)
            {
                _library.CancelScan();
            }
        };
        var cancelled = await _library.RefreshAsync();
        Assert.True(cancelled.WasCancelled);
        Assert.Same(previous, _library.Snapshot);
        Assert.False(_library.IsScanning);
    }

    [Fact]
    public async Task DisablingHistoryRemovesFileAndPreventsNewEntries()
    {
        var item = Item(Path.Combine(_directory, "sample.mp3"));
        File.WriteAllText(item.Path, "");
        var recent = Path.Combine(_settings.SettingsDirectory, "recent.json");
        _library.MarkPlayed(item);
        Assert.True(File.Exists(recent));
        _settings.SetRecordRecentPlayback(false);
        Assert.Empty(_library.RecentItems);
        _library.MarkPlayed(item);
        Assert.False(File.Exists(recent));
        var restored = CreateLibrary();
        await restored.InitializeAsync();
        Assert.Empty(restored.RecentItems);
    }

    [Fact]
    public async Task MissingRuntimeCanBeRetriedAndDoesNotAddToHistory()
    {
        var attempts = 0;
        await using var player = new PlaybackCoordinator(_library, _settings, () =>
        {
            attempts++;
            throw new DllNotFoundException();
        });
        var path = Path.Combine(_directory, "one.mp4");
        File.WriteAllText(path, "broken");
        await player.PlayAsync(Item(path) with { AddedUtc = DateTimeOffset.UnixEpoch });
        Assert.Contains("libmpv", player.PlaybackError);
        File.WriteAllText(path, "different content");
        await player.PlayCurrentAsync();
        Assert.Equal(2, attempts);
        Assert.Equal(new FileInfo(path).Length, player.CurrentItem!.FileSize);
        Assert.Equal(DateTimeOffset.UnixEpoch, player.CurrentItem.AddedUtc);
        Assert.Same(player.CurrentItem, Assert.Single(player.Queue));
        Assert.Empty(_library.RecentItems);
        await player.ClearQueueAsync();
        Assert.Null(player.PlaybackError);
    }

    [Fact]
    public async Task CancelledOpenDoesNotInitializeTheEngineOrShowAnError()
    {
        var requests = 0;
        await using var player = new PlaybackCoordinator(_library, _settings, () => { requests++; return null; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            player.PlayAsync(Item("one.mp4"), cancellationToken: new CancellationToken(true)));
        Assert.Equal(0, requests);
        Assert.Null(player.PlaybackError);
        Assert.Empty(_library.RecentItems);
    }

    [Fact]
    public async Task RemovingSelectedEntriesAdvancesOnceWithoutStartingAnIdleEngine()
    {
        var requested = 0;
        await using var player = new PlaybackCoordinator(_library, _settings, () => { requested++; return null; });
        var changes = 0;
        player.CurrentItemChanged += (_, _) => changes++;
        var items = new[] { Item("1.mp3"), Item("2.mp3"), Item("3.mp3"), Item("4.mp3") };
        player.AddToQueue(items);
        Assert.Equal(1, changes);
        await player.RemoveSelectedAsync(new HashSet<string> { "2.mp3" });
        Assert.Same(items[0], player.CurrentItem);
        Assert.Equal(1, changes);
        await player.RemoveSelectedAsync(new HashSet<string> { "1.mp3", "3.mp3" });
        Assert.Same(items[3], player.CurrentItem);
        Assert.Equal(0, player.CurrentIndex);
        Assert.Equal(2, changes);
        await player.RemoveSelectedAsync(new HashSet<string> { "4.mp3" });
        Assert.Empty(player.Queue);
        Assert.Null(player.CurrentItem);
        Assert.Equal(-1, player.CurrentIndex);
        Assert.Equal(0, requested);
    }

    [Fact]
    public async Task FolderArtworkCanBeAddedAndRemovedWithoutRetaggingTracks()
    {
        var root = Directory.CreateDirectory(Path.Combine(_directory, "music")).FullName;
        _settings.AddMusicFolder(root);
        var song = Path.Combine(root, "track.flac");
        var cover = Path.Combine(root, "cover.png");
        File.WriteAllText(song, "untagged");
        Assert.Equal(1, (await _library.RefreshAsync()).UpdatedItems);
        var added = _library.Find(song)!.AddedUtc;
        Assert.Null(_library.Find(song)!.ArtworkPath);
        File.WriteAllBytes(cover, [1, 2, 3]);
        Assert.Equal(1, (await _library.RefreshAsync()).UpdatedItems);
        Assert.Equal(cover, _library.Find(song)!.ArtworkPath);
        Assert.Equal(1, (await _library.RefreshAsync()).ReusedItems);
        File.Delete(cover);
        await _library.RefreshAsync();
        Assert.Null(_library.Find(song)!.ArtworkPath);
        Assert.Equal(added, _library.Find(song)!.AddedUtc);
        var restored = CreateLibrary();
        await restored.InitializeAsync();
        Assert.Null(Assert.Single(restored.Snapshot.Items).ArtworkPath);
    }

    [Fact]
    public async Task VersionThreeCacheIsDisplayedThenReindexedOnce()
    {
        var root = Directory.CreateDirectory(Path.Combine(_directory, "wav")).FullName;
        _settings.AddMusicFolder(root);
        var song = Path.Combine(root, "one.wav");
        using (var output = new BinaryWriter(File.Create(song)))
        {
            output.Write("RIFF"u8);
            output.Write(8036);
            output.Write("WAVEfmt "u8);
            output.Write(16);
            output.Write((short)1);
            output.Write((short)1);
            output.Write(8000);
            output.Write(8000);
            output.Write((short)1);
            output.Write((short)8);
            output.Write("data"u8);
            output.Write(8000);
            output.Write(new byte[8000]);
        }

        var old = new LibraryCacheDocument
        {
            Version = 3,
            Items = [Item(song) with
            {
                Title = "previous",
                AddedUtc = DateTimeOffset.UnixEpoch,
                FileSize = new FileInfo(song).Length,
                FileModifiedTicks = File.GetLastWriteTimeUtc(song).Ticks,
            }],
        };

        File.WriteAllText(Path.Combine(_settings.SettingsDirectory, "library-cache.json"),
            System.Text.Json.JsonSerializer.Serialize(old, LibraryJsonContext.Default.LibraryCacheDocument));
        await _library.InitializeAsync();
        Assert.Equal("previous", _library.Find(song)!.Title);
        Assert.Equal(1, (await _library.RefreshAsync()).UpdatedItems);
        var item = _library.Find(song)!;
        Assert.Equal("one", item.Title);
        Assert.Equal(TimeSpan.FromSeconds(1), item.Duration);
        Assert.Equal(DateTimeOffset.UnixEpoch, item.AddedUtc);
        var restored = CreateLibrary();
        await restored.InitializeAsync();
        Assert.Equal(1, (await restored.RefreshAsync()).ReusedItems);
        Assert.Equal(item, restored.Find(song));
    }

    [Fact]
    public void ConcurrentArtworkWritesProduceOneCompleteFile()
    {
        var bytes = new byte[64 * 1024];
        new Random(1).NextBytes(bytes);
        var paths = new string?[32];
        Parallel.For(0, paths.Length, i =>
        {
            paths[i] = new ArtworkStore(_directory).Save(bytes, "image/png");
        });
        var path = Assert.Single(paths.Distinct());
        Assert.NotNull(path);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.Combine(_directory, "artwork"))));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task BulkImportPreservesInputOrderAndAvoidsOneDecoderPerVideo()
    {
        var thumbs = new TestThumbnails();
        var library = new LibraryService(_settings, new ArtworkStore(_directory), thumbs);
        var files = new[] { "z.mkv", "a.MP4", "other.txt", "b.flac" }
            .Select(name => Path.Combine(_directory, name)).ToArray();
        foreach (var file in files)
        {
            File.WriteAllText(file, "test");
        }

        var expanded = LocalMediaFiles.Expand([files[0], _directory, files[1]], default);
        Assert.Equal([files[0], files[1], files[3]], expanded);
        var items = await library.LoadItemsAsync(expanded);
        Assert.Equal(expanded, items.Select(item => item.Path));
        Assert.Equal(0, thumbs.Calls);
        var single = Assert.Single(await library.LoadItemsAsync([files[0]]));
        Assert.Equal(1, thumbs.Calls);
        Assert.True(File.Exists(single.ArtworkPath));
        library.MarkPlayed(single);
        File.Delete(files[0]);
        Assert.Empty(await library.LoadItemsAsync([files[0]]));
        Assert.Throws<OperationCanceledException>(() => LocalMediaFiles.Expand(files, new CancellationToken(true)));
    }

    private sealed class TestThumbnails : IVideoThumbnailProvider
    {
        public int Calls;
        public byte[] GetThumbnail(string videoPath, int width, int height)
        {
            Interlocked.Increment(ref Calls);
            return [1, 2, 3];
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
