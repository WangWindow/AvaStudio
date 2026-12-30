using AwAUI;
using AwAUI.UI;
using AvaStudio.Platform;
using AvaStudio.Playback;
using AvaStudio.Playback.Mpv;
using AvaStudio.Services.Settings;
using Xunit;

namespace AvaStudio.Tests;

public sealed class VideoTests
{
    [Fact]
    public void DeviceLossFallsBackOnlyOnceEvenIfViewportIsRecreated()
    {
        var recoveries = 0;
        using var output = new CompositedVideoOutput(action => action(),
            () => throw new InvalidOperationException(), highQuality: true, recover: () => recoveries++);
        Assert.True(output.Accelerated);
        Assert.True(output.HighQuality);
        ((GpuViewport)output.Surface).OnContextLost!();
        ((GpuViewport)output.Surface).OnContextLost!();
        Assert.False(output.Accelerated);
        Assert.False(output.HighQuality);
        Assert.Equal(1, recoveries);
    }

    [Fact]
    public void SoftwareOutputDoesNotRestartOnDeviceLoss()
    {
        var recoveries = 0;
        using var output = new CompositedVideoOutput(action => action(), recover: () => recoveries++);
        ((GpuViewport)output.Surface).OnContextLost!();
        Assert.False(output.Accelerated);
        Assert.Equal(0, recoveries);
    }

    [Fact]
    public void PositionThrottleIgnoresRevisionButKeepsSeeksAndTrackChanges()
    {
        var playing = PlaybackSnapshot.Initial with { Phase = PlaybackPhase.Playing };
        var tick = playing with { Revision = 42, Position = TimeSpan.FromMilliseconds(41) };
        var soon = TimeSpan.FromMilliseconds(99);
        Assert.False(MpvSession.ShouldPublish(tick, playing, soon));
        Assert.True(MpvSession.ShouldPublish(tick, playing, TimeSpan.FromMilliseconds(100)));
        Assert.False(MpvSession.ShouldPublish(tick, tick, TimeSpan.FromSeconds(2)));
        Assert.True(MpvSession.ShouldPublish(tick with { Generation = 1 }, playing, soon));
        Assert.True(MpvSession.ShouldPublish(tick with { IsBusy = true }, playing, soon));
        Assert.True(MpvSession.ShouldPublish(tick with { Phase = PlaybackPhase.Ended }, playing, soon));
        var paused = playing with { Phase = PlaybackPhase.Paused };
        Assert.True(MpvSession.ShouldPublish(paused, playing, soon));
        Assert.True(MpvSession.ShouldPublish(paused with { Position = TimeSpan.FromSeconds(10) }, paused, soon));
    }

    [Theory]
    [InlineData(1160, 760, 160, 90, false, 160, 90)]
    [InlineData(1160, 760, 160, 90, true, 160, 90)]
    [InlineData(3840, 2160, 3840, 2160, false, 2560, 1440)]
    [InlineData(3840, 2160, 3840, 2160, true, 3840, 2160)]
    [InlineData(1600, 800, 1080, 1920, true, 450, 800)]
    [InlineData(800, 400, 0, 0, false, 0, 0)]
    [InlineData(3840, 2160, 0, 0, true, 0, 0)]
    [InlineData(0, 0, 3840, 2160, true, 0, 0)]
    public void FitOutputWithoutSoftwareUpscaling(int width, int height, int sourceWidth, int sourceHeight,
        bool accelerated, int expectedWidth, int expectedHeight)
    {
        var target = CompositedVideoOutput.TargetSize(new PixelSize(width, height),
            new PixelSize(sourceWidth, sourceHeight), accelerated, false);
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), target);
    }

    [Fact]
    public void OnlyHighQualityModeRunsUpscalingInMpv()
    {
        Assert.Equal(new PixelSize(1920, 1080),
            CompositedVideoOutput.TargetSize(new PixelSize(1920, 1200), new PixelSize(640, 360), true, true));
        Assert.Equal(new PixelSize(640, 360),
            CompositedVideoOutput.TargetSize(new PixelSize(3840, 2160), new PixelSize(160, 90), true, true));
    }

    [Theory]
    [InlineData(true, VideoRenderingMode.HighQuality)]
    [InlineData(false, VideoRenderingMode.Automatic)]
    public void LegacyWindowModeMigratesAndSoftwareOverridePersists(bool quality, VideoRenderingMode expected)
    {
        var directory = Directory.CreateTempSubdirectory("avastudio-video-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"),
                $$"""{"UseNativeVideoRendering":true,"UseGpuVideoRendering":{{(quality ? "true" : "false")}},"Volume":37}""");
            var settings = new AppSettingsService(directory.FullName);
            Assert.Equal(expected, settings.VideoRendering);
            settings.SetVideoRendering(VideoRenderingMode.Software);
            var reloaded = new AppSettingsService(directory.FullName);
            Assert.Equal(VideoRenderingMode.Software, reloaded.VideoRendering);
            Assert.Equal(37, reloaded.Volume);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
