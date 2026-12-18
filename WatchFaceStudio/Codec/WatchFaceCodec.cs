using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace WatchFaceStudio.Codec;

/// <summary>图片编码格式（与 Python watchface_codec.sniff_image 的取值一一对应）。</summary>
public enum ImageFormat { Rle, EzipFrame, Wfb, Unknown }

/// <summary>
/// AM05_S09 表盘 bin 容器 + 图片编解码（与 Python watchface_codec.py 字节级兼容）。
/// 颜色为字节交换的 RGB565（大端 u16）；元素条目 k 的 w/h/x/y 描述元素 k+1 的几何。
/// </summary>
public static class WatchFaceCodec
{
    public const int ScreenSize = 466;
    public const int PreviewSize = 280;

    public sealed class Element
    {
        public byte Count;
        public byte Type;
        public byte Gravity;
        public byte IgnoreBlack;
        public ushort Zero;
        public uint BlockEnd;
        public ushort EndImageIdx;
        // 注意：解析后这里存的是“本元素”的几何（由前一条目提供），写回时写入前一条目
        public ushort W, H, X, Y;
    }

    public sealed class Container
    {
        public ushort TotalImages;
        public ushort Header2;
        public uint DataStart;
        public ushort PreviewW = PreviewSize, PreviewH = PreviewSize;
        public ushort Reserved8, Reserved14, Reserved16;
        public List<Element> Elements = new();
        public uint[] Sizes = Array.Empty<uint>();
        public List<byte[]> Blobs = new();
    }

    public static Container Parse(byte[] data)
    {
        if (data.Length < 18) throw new InvalidDataException("文件太小");
        ushort total = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0));
        ushort hdr2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
        if ((hdr2 & 0xFF00) != 0x0200) throw new InvalidDataException($"格式标识错误: 0x{hdr2:X4}");
        int n = hdr2 & 0xFF;
        if (n == 0) throw new InvalidDataException("元素数为 0");
        uint dataStart = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        var c = new Container
        {
            TotalImages = total, Header2 = hdr2, DataStart = dataStart,
            Reserved8 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)),
            PreviewW = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10)),
            PreviewH = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12)),
            Reserved14 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14)),
            Reserved16 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16)),
        };
        int pos = 18;
        var raw = new List<Element>(n);
        for (int i = 0; i < n; i++)
        {
            if (i == n - 1)
            {
                var e = new Element
                {
                    Count = data[pos], Type = data[pos + 1], Gravity = data[pos + 2],
                    IgnoreBlack = data[pos + 3],
                    Zero = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 4)),
                };
                raw.Add(e);
                pos += 6;
            }
            else
            {
                var e = new Element
                {
                    Count = data[pos], Type = data[pos + 1], Gravity = data[pos + 2],
                    IgnoreBlack = data[pos + 3],
                    Zero = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 4)),
                    BlockEnd = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 6)),
                    EndImageIdx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 10)),
                    W = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 12)),
                    H = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 14)),
                    X = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 16)),
                    Y = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 18)),
                };
                raw.Add(e);
                pos += 20;
            }
        }
        if (total != raw.Sum(e => e.Count)) throw new InvalidDataException("图片总数与元素不符");
        if (dataStart != pos + 4 * total)
            throw new InvalidDataException($"数据区偏移不符: {dataStart} != {pos + 4 * total}");
        var sizes = new uint[total];
        for (int i = 0; i < total; i++)
            sizes[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4 * i));

        // 把条目 k 的几何移到元素 k+1（与服务器格式一致）
        var entryGeo = new (ushort w, ushort h, ushort x, ushort y)[n];
        pos = 18;
        for (int i = 0; i < n - 1; i++)
        {
            pos += 4;
            pos += 2; // zero
            pos += 4; // blockEnd
            pos += 2; // endIdx
            entryGeo[i] = (
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 4)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 6)));
            pos += 8;
        }
        for (int i = 0; i < n; i++)
        {
            if (i == 0) { raw[0].W = PreviewSize; raw[0].H = PreviewSize; raw[0].X = 0; raw[0].Y = 0; }
            else
            {
                raw[i].W = entryGeo[i - 1].w; raw[i].H = entryGeo[i - 1].h;
                raw[i].X = entryGeo[i - 1].x; raw[i].Y = entryGeo[i - 1].y;
            }
        }

        c.Elements = raw;
        c.Sizes = sizes;
        int off = (int)dataStart;
        foreach (var s in sizes)
        {
            if (off + s > data.Length) throw new InvalidDataException("图片数据越界");
            var blob = new byte[s];
            Array.Copy(data, off, blob, 0, (int)s);
            c.Blobs.Add(blob);
            off += (int)s;
        }
        // 校验块结束偏移
        off = (int)dataStart; int gi = 0;
        for (int i = 0; i < n - 1; i++)
        {
            for (int j = 0; j < raw[i].Count; j++) off += (int)sizes[gi++];
            if (off != raw[i].BlockEnd)
                throw new InvalidDataException($"元素 {i} 块结束偏移不符: {off} != {raw[i].BlockEnd}");
        }
        return c;
    }

    /// <summary>按元素的“有效几何”构建容器。elements[i].W/H/X/Y 表示元素 i 自己的位置。</summary>
    public static byte[] Build(IReadOnlyList<Element> elements, IReadOnlyList<byte[]> blobs,
        ushort previewW = PreviewSize, ushort previewH = PreviewSize,
        ushort header2 = 0, ushort reserved8 = 0, ushort reserved14 = 0, ushort reserved16 = 0)
    {
        int n = elements.Count;
        int total = blobs.Count;
        if (n == 0) throw new InvalidOperationException("没有元素");
        if (total != elements.Sum(e => e.Count)) throw new InvalidOperationException("图片数与元素计数不符");
        if (header2 == 0) header2 = (ushort)(0x0200 | n);
        if ((header2 & 0xFF) != n) throw new InvalidOperationException("header2 与元素数不符");

        int sizesOff = 18 + 20 * (n - 1) + 6;
        int dataStart = sizesOff + 4 * total;
        using var ms = new MemoryStream(dataStart + blobs.Sum(b => b.Length));
        using var w = new BinaryWriter(ms);
        w.Write((ushort)total);
        w.Write(header2);
        w.Write((uint)dataStart);
        w.Write(reserved8);
        w.Write(previewW);
        w.Write(previewH);
        w.Write(reserved14);
        w.Write(reserved16);

        int acc = dataStart, gi = 0;
        for (int i = 0; i < n; i++)
        {
            var e = elements[i];
            if (i == n - 1)
            {
                w.Write(e.Count); w.Write(e.Type); w.Write(e.Gravity); w.Write(e.IgnoreBlack); w.Write(e.Zero);
            }
            else
            {
                int sum = 0;
                for (int j = 0; j < e.Count; j++) sum += blobs[gi + j].Length;
                acc += sum;
                gi += e.Count;
                var next = elements[i + 1];
                w.Write(e.Count); w.Write(e.Type); w.Write(e.Gravity); w.Write(e.IgnoreBlack);
                w.Write(e.Zero);
                w.Write((uint)acc);
                w.Write((ushort)gi);
                w.Write(next.W); w.Write(next.H); w.Write(next.X); w.Write(next.Y);
            }
        }
        foreach (var b in blobs) w.Write((uint)b.Length);
        foreach (var b in blobs) w.Write(b);
        w.Flush();
        return ms.ToArray();
    }

    // ---------------- 普通图片（逐行 RLE） ----------------

    public static Bitmap DecodeImage(byte[] blob, bool alpha, out int width, out int height)
    {
        if (blob.Length < 4) throw new InvalidDataException("图片数据太小");
        int ts = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(0));
        int b0 = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(2));
        if (ts == 0 || ts % 4 != 0) throw new InvalidDataException($"行表长度非法: {ts}");
        height = ts / 4;
        var bs = new int[height];
        bs[0] = b0;
        for (int k = 1; k < height; k++)
            bs[k] = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(4 * k + 2));
        var pixels = new List<int>(height * 466);
        width = -1;
        int pos = ts;
        for (int k = 0; k < height; k++)
        {
            int ln = bs[k] >> 5;
            if (pos + ln > blob.Length) throw new InvalidDataException($"第 {k} 行截断");
            int rowStart = pixels.Count;
            DecodeRow(blob, pos, ln, alpha, pixels, k);
            int w = pixels.Count - rowStart;
            if (width < 0) width = w;
            else if (w != width) throw new InvalidDataException($"第 {k} 行宽度 {w} != {width}");
            pos += ln;
        }
        if (width <= 0 || width > 4096) throw new InvalidDataException("图片宽度非法");
        int pad = blob.Length - pos;
        if (pad < 0 || pad > 3) throw new InvalidDataException($"尾部填充非法 ({pad})");
        for (int i = pos; i < blob.Length; i++) if (blob[i] != 0) throw new InvalidDataException("尾部填充非零");
        return MakeBitmap(pixels.ToArray(), width, height);
    }

    private static void DecodeRow(byte[] blob, int start, int len, bool alpha, List<int> outPixels, int rowIndex)
    {
        int p = start, end = start + len;
        if (alpha)
        {
            while (p < end)
            {
                int code = blob[p++];
                if (code >= 0x80)
                {
                    int cnt = code & 0x7F;
                    int a = blob[p];
                    int col = (blob[p + 1] << 8) | blob[p + 2];
                    p += 3;
                    int argb = ToArgb(col, a);
                    for (int i = 0; i < cnt; i++) outPixels.Add(argb);
                }
                else
                {
                    for (int i = 0; i < code; i++)
                    {
                        int a = blob[p];
                        int col = (blob[p + 1] << 8) | blob[p + 2];
                        p += 3;
                        outPixels.Add(ToArgb(col, a));
                    }
                }
            }
        }
        else
        {
            while (p < end)
            {
                int code = blob[p++];
                if (code >= 0x80)
                {
                    int cnt = code & 0x7F;
                    int col = (blob[p] << 8) | blob[p + 1];
                    p += 2;
                    int argb = ToArgb(col, 255);
                    for (int i = 0; i < cnt; i++) outPixels.Add(argb);
                }
                else
                {
                    for (int i = 0; i < code; i++)
                    {
                        int col = (blob[p] << 8) | blob[p + 1];
                        p += 2;
                        outPixels.Add(ToArgb(col, 255));
                    }
                }
            }
        }
        if (p != end) throw new InvalidDataException($"第 {rowIndex} 行数据越界 {p - end} 字节");
    }

    public static byte[] EncodeImage(Bitmap bmp, bool alpha)
    {
        int w = bmp.Width, h = bmp.Height;
        var px = ExtractPixels(bmp, alpha);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        // 行表占位
        int ts = 4 * h;
        bw.Write((ushort)ts);
        var rowOffsets = new int[h];
        var rowLens = new int[h];
        using var data = new MemoryStream();
        int pos = ts;
        for (int y = 0; y < h; y++)
        {
            var enc = EncodeRow(px, y * w, w, alpha);
            rowOffsets[y] = pos;
            rowLens[y] = enc.Length;
            data.Write(enc);
            pos += enc.Length;
        }
        data.Flush();
        var dataBytes = data.ToArray();
        for (int y = 0; y < h; y++)
        {
            int ln = rowLens[y];
            if (y > 0) bw.Write((ushort)(rowOffsets[y] & 0xFFFF));
            // 官方约定: 低 5 位是行起始偏移的 64K 回绕次数 (pos >> 16),
            // 不是 0/1 布尔。写错会让固件按错误偏移取行 -> 花屏甚至看门狗重启。
            int flag = rowOffsets[y] >> 16;
            bw.Write((ushort)((ln << 5) | flag));
        }
        bw.Write(dataBytes);
        bw.Flush();
        var blob = ms.ToArray();
        int pad = (4 - blob.Length % 4) % 4;
        if (pad > 0) blob = blob.Concat(new byte[pad]).ToArray();
        return blob;
    }

    private static byte[] EncodeRow((ushort color, byte a)[] px, int start, int w, bool alpha)
    {
        using var outp = new MemoryStream();
        int i = 0;
        while (i < w)
        {
            int j = i;
            while (j < w && px[start + j].Equals(px[start + i])) j++;
            int run = j - i;
            if (run >= 3)
            {
                while (run > 0)
                {
                    int take = Math.Min(run, 0x7F);
                    var (col, a) = px[start + i];
                    outp.WriteByte((byte)(0x80 | take));
                    if (alpha) outp.WriteByte(a);
                    outp.WriteByte((byte)(col >> 8));
                    outp.WriteByte((byte)(col & 0xFF));
                    i += take;
                    run -= take;
                }
            }
            else
            {
                int runStart = i;
                while (i < w)
                {
                    int k = i;
                    while (k < w && px[start + k].Equals(px[start + i])) k++;
                    if (k - i >= 3) break;
                    if (i - runStart + (k - i) > 0x7F) break;
                    i = k;
                }
                int cnt = i - runStart;
                outp.WriteByte((byte)cnt);
                for (int t = runStart; t < i; t++)
                {
                    var (col, a) = px[start + t];
                    if (alpha) outp.WriteByte(a);
                    outp.WriteByte((byte)(col >> 8));
                    outp.WriteByte((byte)(col & 0xFF));
                }
            }
        }
        return outp.ToArray();
    }

    // ---------------- 指针图片（未压缩 A8 + RGB565，行尾 4 字节对齐） ----------------

    public static Bitmap DecodePointerImage(byte[] blob, int w, int h)
    {
        int stride = (w * 3 + 3) / 4 * 4;
        if (blob.Length != stride * h)
            throw new InvalidDataException($"指针图片尺寸不符: {blob.Length} != {stride * h} ({w}x{h})");
        var pixels = new int[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int p = row + x * 3;
                int a = blob[p];
                int col = (blob[p + 1] << 8) | blob[p + 2];
                pixels[y * w + x] = ToArgb(col, a);
            }
            for (int x = w * 3; x < stride; x++)
                if (blob[row + x] != 0) throw new InvalidDataException("指针图片行填充非零");
        }
        return MakeBitmap(pixels, w, h);
    }

    public static byte[] EncodePointerImage(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        int stride = (w * 3 + 3) / 4 * 4;
        var px = ExtractPixels(bmp, alpha: true);
        var blob = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                var (col, a) = px[y * w + x];
                int p = row + x * 3;
                blob[p] = a;
                // 真实表盘的指针图把全透明像素写成白色 (A=0,RGB565=0xFFFF)，保持一致
                ushort c = a == 0 ? (ushort)0xFFFF : col;
                blob[p + 1] = (byte)(c >> 8);
                blob[p + 2] = (byte)(c & 0xFF);
            }
        }
        return blob;
    }

    // ---------------- 工具 ----------------

    private static (ushort color, byte a)[] ExtractPixels(Bitmap bmp, bool alpha)
    {
        int w = bmp.Width, h = bmp.Height;
        var result = new (ushort, byte)[w * h];
        var rect = new Rectangle(0, 0, w, h);
        Bitmap src = bmp;
        Bitmap? tmp = null;
        if (bmp.PixelFormat != PixelFormat.Format32bppArgb)
        {
            tmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(tmp);
            g.DrawImage(bmp, 0, 0, w, h);
            src = tmp;
        }
        var data = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buf = new int[w * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            for (int i = 0; i < buf.Length; i++)
            {
                int v = buf[i];
                int a = (v >> 24) & 0xFF;
                int r = (v >> 16) & 0xFF;
                int g = (v >> 8) & 0xFF;
                int b = v & 0xFF;
                if (!alpha && a < 255)
                {
                    // 无 alpha 元素：把半透明像素压到黑底上（固件的 ignoreBlack 会把黑色当透明）
                    r = r * a / 255;
                    g = g * a / 255;
                    b = b * a / 255;
                    a = 255;
                }
                result[i] = ((ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3)), (byte)a);
            }
        }
        finally { src.UnlockBits(data); tmp?.Dispose(); }
        return result;
    }

    private static Bitmap MakeBitmap(int[] argb, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(argb, 0, data.Scan0, argb.Length); }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    private static int ToArgb(int rgb565, int a)
    {
        int r = ((rgb565 >> 11) & 0x1F) << 3;
        int g = ((rgb565 >> 5) & 0x3F) << 2;
        int b = (rgb565 & 0x1F) << 3;
        r |= r >> 5; g |= g >> 6; b |= b >> 5;
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    /// <summary>判定图片编码；未知格式返回 Unknown，调用方必须显式报错，
    /// 绝不回退到 RLE 猜测（silent 花屏曾导致手表看门狗重启）。
    /// 新版帧压缩判据是结构性的：24 字节头里偏移 4 的大端 u32 恰为 blob 长度 - 4；
    /// 首 2 字节 u16 随图片几何变化，不能作白名单。</summary>
    public static ImageFormat SniffImage(byte[] blob)
    {
        if (blob == null || blob.Length == 0) return ImageFormat.Unknown;
        if (blob.Length >= 4 && blob[0] == (byte)'W' && blob[1] == (byte)'F' &&
            blob[2] == (byte)'B' && blob[3] == 0) return ImageFormat.Wfb;
        if (blob.Length < 24) return ImageFormat.Unknown;
        ushort ts = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(0));
        if (ts != 0 && ts % 4 == 0 && ts <= 4 * ScreenSize) return ImageFormat.Rle;
        uint declared = BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(4));
        if (declared == (uint)(blob.Length - 4)) return ImageFormat.EzipFrame;
        return ImageFormat.Unknown;
    }

    public static bool IsPointerType(byte type) => (type & 0x7F) is 3 or 4 or 5;

    public static (int w, int h) ImageSizeOf(Container c, int elemIndex)
    {
        if (elemIndex <= 0) return (c.PreviewW, c.PreviewH);
        var e = c.Elements[elemIndex - 1];
        return (e.W, e.H);
    }
}
