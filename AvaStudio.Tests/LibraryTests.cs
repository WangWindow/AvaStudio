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

    private static MediaItem Item(string name) => new() { Path = name, Title = name };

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

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
