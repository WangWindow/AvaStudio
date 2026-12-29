using AwAUI.Graphics;

namespace AvaStudio.Views;

/// <summary>从 AwAUI 已解码的封面取样。只在切歌或切换主题时计算，不再打开图片或模糊大位图。</summary>
internal static class CoverPalette
{
    public static string GetStyle(Bitmap bitmap, bool dark)
    {
        string Tint(int start, int end)
        {
            double red = 0, green = 0, blue = 0, weights = 0;
            for (var y = start; y < end; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var pixel = bitmap.GetPixel((2 * x + 1) * bitmap.Width / 16, (2 * y + 1) * bitmap.Height / 16);
                    var saturation = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)) - Math.Min(pixel.R, Math.Min(pixel.G, pixel.B));
                    var weight = pixel.A * (0.15 + saturation);
                    red += pixel.R * weight;
                    green += pixel.G * weight;
                    blue += pixel.B * weight;
                    weights += weight;
                }
            }

            // 限制混入量以保证浅色、深色两种主题中都能读清播放进度和曲目信息。
            weights = Math.Max(weights, 0.001);
            var average = (red + green + blue) / 3;
            int Channel(double sum)
            {
                var channel = Math.Clamp((sum + (sum - average) * 0.4) / weights, 0, 1);
                return dark ? (int)(24 + 70 * channel) : (int)(209 + 45 * channel);
            }

            return $"#{Channel(red):x2}{Channel(green):x2}{Channel(blue):x2}";
        }

        return $"--dock: {Tint(0, 4)}; --dock-end: {Tint(4, 8)};";
    }
}
