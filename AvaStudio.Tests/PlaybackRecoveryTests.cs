using System.Collections.Concurrent;
using System.Diagnostics;
using AwAUI;
using AwAUI.UI;
using AvaStudio.Models;
using AvaStudio.Platform;
using AvaStudio.Playback;
using AvaStudio.Services.Library;
using AvaStudio.Services.Playback;
using AvaStudio.Services.Settings;
using Xunit;

namespace AvaStudio.Tests;

/// <summary>使用应用私有 libmpv。仅模拟图形设备，真实执行打开、定位、释放和恢复。</summary>
public sealed class PlaybackRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("avastudio-recovery-");
    private readonly ConcurrentQueue<Action> _events = new();

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DeviceFailureKeepsQueueAndPlaybackState(bool failAtStartup, bool pause)
    {
        var settings = new AppSettingsService(_directory.FullName);
        var library = new LibraryService(settings, new ArtworkStore(_directory.FullName));
        var clip = new MediaItem
        {
            Kind = MediaItemKind.Video,
            Path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "colors.mp4"),
        };
        var attempts = 0;
        var recoveries = 0;
        Task? recovery = null;
        PlaybackCoordinator? controller = null;
        using var output = new CompositedVideoOutput(_events.Enqueue, () =>
        {
            attempts++;
            return failAtStartup ? throw new NotSupportedException("Simulated device failure") : new TestDevice();
        }, recover: () =>
        {
            recoveries++;
            recovery = controller!.RecoverVideoAsync();
        });
        await using var player = new PlaybackCoordinator(library, settings, () => output, _events.Enqueue);
        controller = player;
        var viewport = (GpuViewport)output.Surface;
        await player.SetVolumeAsync(39);
        await player.ToggleMuteAsync();
        await player.PlayAsync(clip);
        await UntilAsync(player, s => s.Phase == PlaybackPhase.Playing && s.Position.TotalSeconds > 0.2);
        if (pause)
        {
            await player.TogglePlayPauseAsync();
            await UntilAsync(player, s => s.Phase == PlaybackPhase.Paused);
        }

        await player.SeekAsync(TimeSpan.FromSeconds(2));
        await UntilAsync(player, s => !s.IsBusy && s.Position.TotalSeconds >= 1.9);
        var before = player.Snapshot.Position;
        TimeSpan? restartPosition = null;
        if (!failAtStartup)
        {
            player.StateChanged += (_, _) =>
            {
                if (player.Snapshot.Phase == PlaybackPhase.Opening)
                {
                    restartPosition = player.Snapshot.Position;
                }
            };
            viewport.OnContextLost!();
            viewport.OnContextLost!();
            Assert.NotNull(recovery);
            await recovery.WaitAsync(TimeSpan.FromSeconds(10));
            if (pause)
            {
                await UntilAsync(player, s => s.Phase == PlaybackPhase.Paused && !s.IsBusy);
                Assert.InRange((player.Snapshot.Position - before).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(100));
                await player.TogglePlayPauseAsync();
            }
        }

        await UntilAsync(player, s => s.Phase == PlaybackPhase.Playing && s.Position > before + TimeSpan.FromMilliseconds(200));
        if (!failAtStartup)
        {
            Assert.NotNull(restartPosition);
            Assert.True(restartPosition >= before - TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(1, attempts);
        Assert.Equal(failAtStartup ? 0 : 1, recoveries);
        Assert.False(output.Accelerated);
        Assert.Same(clip, Assert.Single(player.Queue));
        Assert.Equal(clip.Path, player.Snapshot.Source?.Path);
        Assert.Equal(39, player.Snapshot.Volume);
        Assert.True(player.Snapshot.IsMuted);
    }

    private async Task UntilAsync(PlaybackCoordinator player, Func<PlaybackSnapshot, bool> ready)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            while (_events.TryDequeue(out var action))
            {
                action();
            }

            Assert.Null(player.PlaybackError);
            if (ready(player.Snapshot))
            {
                return;
            }

            await Task.Delay(20);
        } while (timer.Elapsed < TimeSpan.FromSeconds(8));

        Assert.Fail($"Playback timed out at {player.Snapshot}");
    }

    public void Dispose() => _directory.Delete(true);

    private sealed class TestDevice : IVideoDevice
    {
        // 零句柄让 libmpv 使用软件渲染上下文，测试不要求真实显卡。
        public nint Handle => 0;
        public IVideoFrame CreateFrame(PixelSize size) => new BitmapFrame(size);
        public void Dispose() { }
    }
}
