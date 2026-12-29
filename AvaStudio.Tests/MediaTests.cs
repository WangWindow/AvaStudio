using System.Buffers.Binary;
using System.Numerics;
using AwAUI;
using AwAUI.Graphics;
using AvaStudio.Models;
using AvaStudio.Platform;
using AvaStudio.Services.Library;
using AvaStudio.Services.Playback;
using Xunit;

namespace AvaStudio.Tests;

public sealed class MediaTests
{
    [Fact]
    public void ReplaceCanReadFromTheSameQueueOrAddAMissingCurrentItem()
    {
        var first = new MediaItem { Path = "A.mp3" };
        var second = new MediaItem { Path = "B.mp3" };
        var missing = new MediaItem { Path = "C.mp3" };
        var queue = new PlaybackQueue { first, second, first };
        var changes = 0;
        queue.CollectionChanged += (_, _) => changes++;
        Assert.Equal(1, queue.Replace(queue, second));
        Assert.Equal([first, second], queue.ToArray());
        Assert.Equal(2, queue.Replace(queue, missing));
        Assert.Same(missing, queue[2]);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void SearchMatchesTagsAndKeepsTheCatalogVersionOfDuplicates()
    {
        var first = new MediaItem { Path = "a.mp3", Artist = "An Artist", Title = "北风", FileModifiedTicks = 1 };
        var second = new MediaItem { Path = "b.mp3", Genre = "art", Title = "安静", FileModifiedTicks = 3 };
        var third = new MediaItem { Path = "c.mp3", Album = "Geometry", Title = "Autumn" };
        MediaItem[] source = [first, second, third, first with { Title = "Old" }];
        Assert.Equal([second, first], MediaQuery.Select(source, MediaOrder.Title, false, " ART "));
        Assert.Equal([first, second], MediaQuery.Select(source, MediaOrder.Title, true, "art"));
        Assert.Equal([second, first], MediaQuery.Select(source, MediaOrder.Modified, true, "art"));
        Assert.Same(third, Assert.Single(MediaQuery.Select(source, MediaOrder.Album, false, "geometry")));
        Assert.Same(first, Assert.Single(MediaQuery.Select(source, MediaOrder.Artist, false, "北风")));
        Assert.Throws<OperationCanceledException>(() =>
            MediaQuery.Select(source, MediaOrder.Modified, false, token: new CancellationToken(true)));
    }

    [Theory]
    [InlineData("Xing", "LAME")]
    [InlineData("Info", "Lavc")]
    public void MpegDurationUsesFrameCountAndExcludesPadding(string header, string encoder)
    {
        // MPEG-1 Layer III, 44.1 kHz, 193 frames. 193 × 1152 − 576 − 1260 = 220500 samples.
        Span<byte> data = stackalloc byte[80];
        data.Clear();
        data[0] = 0xff;
        data[1] = 0xfb;
        data[2] = 0x50;
        var info = data[36..];
        System.Text.Encoding.ASCII.GetBytes(header, info);
        BinaryPrimitives.WriteUInt32BigEndian(info[4..], 1);
        BinaryPrimitives.WriteUInt32BigEndian(info[8..], 193);
        System.Text.Encoding.ASCII.GetBytes(encoder, info[12..]);
        info[33] = 0x24;
        info[34] = 0x04;
        info[35] = 0xec;
        Assert.Equal(5, AudioDuration.Mpeg(data), precision: 6);
        Assert.Equal(0, AudioDuration.Mpeg(data[..47]));
        info[7] = 0;
        Assert.Equal(0, AudioDuration.Mpeg(data));
    }

    [Fact]
    public void AdtsEstimatesFromCompleteFramesAndRejectsInvalidHeaders()
    {
        byte[] frame = [0xff, 0xf1, 0x50, 0x80, 0x01, 0x1f, 0xfc, 0];
        Assert.Equal(10240d / 44100, AudioDuration.Adts([.. frame, .. frame, .. frame[..7]], 80), 6);
        Assert.Equal(0, AudioDuration.Adts(frame[..6], 80));
        frame[2] = 0x7c;
        Assert.Equal(0, AudioDuration.Adts(frame, 80));
        frame[2] = 0x50;
        frame[4] = 0;
        Assert.Equal(0, AudioDuration.Adts(frame, 80));
    }

    [Fact]
    public void SoftwareFramePreservesColorAndMakesEveryPixelOpaque()
    {
        // Exercise both vectorized pixels and the unaligned tail on every row.
        using var bitmap = new Bitmap(new PixelSize(Vector<uint>.Count + 3, 3), PixelFormat.Bgra8888);
        for (var y = 0; y < bitmap.Height; y++)
        {
            bitmap.GetRow(y).Fill((byte)(10 + y));
        }

        VideoBitmap.MakeOpaque(bitmap);
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.GetRow(y);
            for (var i = 0; i < row.Length; i++)
            {
                Assert.Equal((byte)(i % 4 == 3 ? 255 : 10 + y), row[i]);
            }
        }
    }
}
