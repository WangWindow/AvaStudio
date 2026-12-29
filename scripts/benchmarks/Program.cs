using System.Diagnostics;
using AvaStudio.Models;
using AvaStudio.Services.Library;
using AvaStudio.Services.Playback;
using AvaStudio.Services.Settings;

// 在同一台 Linux 主机上比较重写前后的公开 API。旧版本的设置目录只能通过 XDG 切换。
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("This benchmark needs Linux for profile isolation.");
    return 1;
}

var profile = Directory.CreateTempSubdirectory("avastudio-bench-");
try
{
    Environment.SetEnvironmentVariable("XDG_DATA_HOME", profile.FullName);
    var settings = new AppSettingsService();
    if (Path.GetDirectoryName(settings.SettingsDirectory) != profile.FullName)
    {
        throw new InvalidOperationException("Could not isolate the settings directory.");
    }

    var items = Enumerable.Range(0, 10_000)
        .Select(i => new MediaItem { Path = $"/music/{i:D6}.flac", Title = $"Track {i}" })
        .ToArray();
    var root = Path.Combine(profile.FullName, "videos");
    for (var i = 0; i < 1500; i++)
    {
        Directory.CreateDirectory(Path.Combine(root, $"series-{i / 150}", $"season-{i}"));
    }

    settings.VideoFolders.Add(root);
    var library = new LibraryService(settings, new ArtworkStore(settings.SettingsDirectory));
    await library.InitializeAsync();

    const int runs = 7;
    var add = new double[runs];
    var repeat = new double[runs];
    var scan = new double[runs];
    var timer = new Stopwatch();
    Console.WriteLine("run,append_ms,reappend_ms,scan_ms");
    for (var i = -1; i < runs; i++)
    {
        await using var player = new PlaybackCoordinator(library, settings, () => null);
        timer.Restart();
        var added = player.AddToQueue(items);
        var append = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var duplicates = player.AddToQueue(items);
        var reappend = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var result = await library.RefreshAsync();
        var elapsed = timer.Elapsed.TotalMilliseconds;
        var roots = library.Snapshot.VideoRoots;
        if (added != items.Length || duplicates != 0 || player.Queue.Count != items.Length ||
            result.WasCancelled || result.Error is not null || roots.Count != 1 ||
            roots[0].Children.Count != 10 || roots[0].Children.Sum(child => child.Children.Count) != 1500)
        {
            throw new InvalidOperationException("Unexpected benchmark result.", result.Error);
        }

        if (i < 0) continue;
        add[i] = append;
        repeat[i] = reappend;
        scan[i] = elapsed;
        Console.WriteLine(FormattableString.Invariant($"{i + 1},{append:F3},{reappend:F3},{elapsed:F3}"));
    }

    static double Median(double[] times) => times.Order().ElementAt(times.Length / 2);
    Console.WriteLine(FormattableString.Invariant($"median,{Median(add):F3},{Median(repeat):F3},{Median(scan):F3}"));
    return 0;
}
finally
{
    profile.Delete(recursive: true);
}
