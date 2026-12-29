using System.Buffers;
using System.Buffers.Binary;

namespace AvaStudio.Services.Library;

/// <summary>
/// TagLibSharp 对没有 Xing 标记的 MP3 和 ADTS 会按头一帧的码率估算整首歌。
/// 首帧常含编码器信息，大小与后续帧不同。只读取一个有界前缀，避免为估算时长扫描整首歌。
/// </summary>
internal static class AudioDuration
{
    internal static TimeSpan Read(TagLib.File file, string path)
    {
        var duration = file.Properties?.Duration ?? TimeSpan.Zero;
        if (file is not (TagLib.Mpeg.AudioFile or TagLib.Aac.File))
        {
            return duration;
        }

        var start = file.InvariantStartPosition;
        var length = file.InvariantEndPosition - start;
        if (start < 0 || length <= 0)
        {
            return duration;
        }

        var limit = file is TagLib.Aac.File ? 32768 : 256;
        var bytes = ArrayPool<byte>.Shared.Rent(limit);
        try
        {
            using var stream = File.OpenRead(path);
            stream.Position = start;
            var data = bytes.AsSpan(0, (int)Math.Min(length, limit));
            stream.ReadExactly(data);
            var seconds = file is TagLib.Aac.File ? Adts(data, length) : Mpeg(data);
            return seconds is > 0 and < 1e9 ? TimeSpan.FromSeconds(seconds) : duration;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return duration;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    internal static double Mpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xff || (data[1] & 0xe6) != 0xe2)
        {
            return 0;
        }

        // MPEG Layer III，版本和声道数决定 side information 长度。
        int version = (data[1] >> 3) & 3, rate = (data[2] >> 2) & 3;
        if (version == 1 || rate == 3)
        {
            return 0;
        }

        var mono = (data[3] >> 6) == 3;
        var offset = 4 + (version == 3 ? (mono ? 17 : 32) : (mono ? 9 : 17));
        if (data.Length < offset + 12)
        {
            return 0;
        }

        var info = data[offset..];
        if (!info.StartsWith("Info"u8) && !info.StartsWith("Xing"u8))
        {
            return 0;
        }

        var flags = BinaryPrimitives.ReadUInt32BigEndian(info[4..]);
        if ((flags & 1) == 0)
        {
            return 0;
        }

        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        var hz = rates[rate] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
        var frames = BinaryPrimitives.ReadUInt32BigEndian(info[8..]);
        long samples = frames * (version == 3 ? 1152L : 576L);
        var encoder = 12 + ((flags & 2) == 0 ? 0 : 4) + ((flags & 4) == 0 ? 0 : 100) + ((flags & 8) == 0 ? 0 : 4);
        if (info.Length >= encoder + 24 &&
            (info[encoder..].StartsWith("LAME"u8) || info[encoder..].StartsWith("Lavc"u8)))
        {
            var gap = info[(encoder + 21)..];
            samples -= (gap[0] << 4) | (gap[1] >> 4);
            samples -= ((gap[1] & 15) << 8) | gap[2];
        }

        return (double)samples / hz;
    }

    internal static double Adts(ReadOnlySpan<byte> data, long totalBytes)
    {
        ReadOnlySpan<int> rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
        var index = 0;
        double seconds = 0;
        while (index + 7 <= data.Length)
        {
            var header = data[index..];
            var rate = (header[2] >> 2) & 15;
            int length = ((header[3] & 3) << 11) | (header[4] << 3) | (header[5] >> 5);
            if (header[0] != 0xff || (header[1] & 0xf6) != 0xf0 || rate >= rates.Length || length < 7)
            {
                return 0;
            }

            if (index + length > data.Length)
            {
                break;
            }

            seconds += 1024d * (1 + (header[6] & 3)) / rates[rate];
            index += length;
        }

        return index == 0 ? 0 : seconds * totalBytes / index;
    }
}
