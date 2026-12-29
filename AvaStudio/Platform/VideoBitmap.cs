using System.Numerics;
using System.Runtime.InteropServices;
using AwAUI.Graphics;

namespace AvaStudio.Platform;

/// <summary>libmpv bgr0 和 Windows DIB 的第 4 字节未定义，AwAUI 需要预乘 Alpha。</summary>
internal static class VideoBitmap
{
    public static void MakeOpaque(Bitmap bitmap)
    {
        var mask = new Vector<uint>(0xff000000);
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = MemoryMarshal.Cast<byte, uint>(bitmap.GetRow(y));
            var vectors = MemoryMarshal.Cast<uint, Vector<uint>>(row);
            for (var i = 0; i < vectors.Length; i++)
            {
                vectors[i] |= mask;
            }

            for (var i = vectors.Length * Vector<uint>.Count; i < row.Length; i++)
            {
                row[i] |= 0xff000000;
            }
        }

        bitmap.Invalidate();
    }
}
