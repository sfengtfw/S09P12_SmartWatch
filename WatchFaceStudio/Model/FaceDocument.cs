using System.Drawing;
using WatchFaceStudio.Codec;

namespace WatchFaceStudio.Model;

public enum DialType { Digital, Analog }

public sealed class FaceImage
{
    public Bitmap Bitmap;
    public byte[]? OriginalBlob;
    public bool Modified;
    // 新版帧（ezip/WFB）本轮无解码器：Load 生成的是空白占位图，不是可编辑像素。
    // 该标记保证占位像素绝不会被当作真实像素重新编码写回。
    public bool IsPlaceholder;

    public FaceImage(Bitmap bmp, byte[]? original = null, bool modified = false)
    {
        Bitmap = bmp;
        OriginalBlob = original;
        Modified = modified;
    }
}

public sealed class FaceElement
{
    public byte Type;
    public byte Gravity = 9;
    public byte IgnoreBlack = 4;
    public ushort Zero;
    public ushort W, H, X, Y;
    public List<FaceImage> Images = new();

    public bool IsPointer => WatchFaceCodec.IsPointerType(Type);
    public bool HasAlpha => (Type & 0x80) != 0;
    public int BaseType => Type & 0x7F;
    public int Count => Images.Count;

    public string TypeName => BaseType switch
    {
        0x01 => "预览图",
        0x02 => "背景",
        0x03 => "时针",
        0x04 => "分针",
        0x05 => "秒针",
        0x07 => "月份",
        0x08 => "日期",
        0x09 => "小时",
        0x0A => "分钟",
        0x0B => "秒数字",
        0x0C => "上午/下午",
        0x0D => "星期",
        0x0E => "步数",
        0x0F => "心率",
        0x10 => "卡路里",
        0x11 => "距离",
        0x12 => "年份",
        0x16 => "动态组件",
        0x17 => "组件0x17",
        0x18 => "电量",
        0x19 => "天气图标",
        0x1A => "温度",
        0x1E => "环状仪表",
        0x20 => "条状仪表",
        0x21 => "仪表动画",
        0x2D => "控件标记",
        _ => $"类型0x{BaseType:X2}"
    };

    // 指针元素的 zero 字段：高字节 = 支点在图片内的左偏移，低字节 = 支点距图片底部的偏移
    public int PivotLeft => Zero == 0 ? W / 2 : (Zero >> 8);
    public int PivotTop => Zero == 0 ? H / 2 : H - (Zero & 0xFF);
    public void CenterPivot() => Zero = (ushort)(((W / 2) & 0xFF) << 8 | ((H - H / 2) & 0xFF));

    public Rectangle NormalBounds => new(X, Y, W, H);
    public Rectangle PointerBounds => new(X - PivotLeft, Y - PivotTop, W, H);
    public Rectangle Bounds => IsPointer ? PointerBounds : NormalBounds;

    public FaceElement CloneMeta()
    {
        return new FaceElement
        {
            Type = Type, Gravity = Gravity, IgnoreBlack = IgnoreBlack, Zero = Zero,
            W = W, H = H, X = X, Y = Y
        };
    }
}

public sealed class FaceDocument : IDisposable
{
    public ushort PreviewW = 280, PreviewH = 280;
    public ushort Reserved8, Reserved14, Reserved16;
    public List<FaceElement> Elements = new();
    public string? SourcePath;

    /// <summary>官方预览动图（纯展示层，不参与 BuildBin）。</summary>
    public GifCover? Cover;

    public DialType DialType =>
        Elements.Any(e => e.IsPointer) ? DialType.Analog : DialType.Digital;

    public FaceElement? Background =>
        Elements.FirstOrDefault(e => e.BaseType == 0x02 && e.Images.Count > 0);

    public FaceElement? Preview =>
        Elements.FirstOrDefault(e => e.BaseType == 0x01 && e.Images.Count > 0);

    public static FaceDocument Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var c = WatchFaceCodec.Parse(bytes);
        var doc = new FaceDocument
        {
            PreviewW = c.PreviewW, PreviewH = c.PreviewH,
            Reserved8 = c.Reserved8, Reserved14 = c.Reserved14, Reserved16 = c.Reserved16,
            SourcePath = path
        };
        int gi = 0;
        foreach (var ce in c.Elements)
        {
            var el = new FaceElement
            {
                Type = ce.Type, Gravity = ce.Gravity, IgnoreBlack = ce.IgnoreBlack, Zero = ce.Zero,
                W = ce.W, H = ce.H, X = ce.X, Y = ce.Y
            };
            for (int j = 0; j < ce.Count; j++)
            {
                var blob = c.Blobs[gi++];
                Bitmap bmp;
                bool isPlaceholder = false;
                if (el.IsPointer)
                {
                    // 指针图是未压缩 A8+RGB565、无 RLE 行表，必须优先按元素类型解码
                    bmp = WatchFaceCodec.DecodePointerImage(blob, el.W, el.H);
                }
                else
                {
                    var fmt = WatchFaceCodec.SniffImage(blob);
                    if (fmt == ImageFormat.Rle)
                    {
                        bmp = WatchFaceCodec.DecodeImage(blob, el.HasAlpha, out _, out _);
                    }
                    else if (fmt == ImageFormat.EzipFrame || fmt == ImageFormat.Wfb)
                    {
                        // 本轮解不出像素：保留原始 blob + 占位图，不中断整个文件打开；
                        // 未修改时 BuildBin 用 OriginalBlob 字节级还原。
                        // W/H 取自条目字段，损坏数据下可达 65535：用屏幕物理上限夹紧，
                        // 且创建失败时退化为 1×1，保证单帧异常不中断整个文件打开。
                        int pw = Math.Clamp((int)el.W, 1, WatchFaceCodec.ScreenSize);
                        int ph = Math.Clamp((int)el.H, 1, WatchFaceCodec.ScreenSize);
                        try
                        {
                            bmp = new Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        }
                        catch
                        {
                            bmp = new Bitmap(1, 1, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        }
                        isPlaceholder = true;
                    }
                    else
                    {
                        int code = blob.Length >= 2 ? blob[0] | (blob[1] << 8) : 0;
                        throw new InvalidDataException($"不支持的图片编码: 0x{code:X4}");
                    }
                }
                el.Images.Add(new FaceImage(bmp, blob) { IsPlaceholder = isPlaceholder });
            }
            doc.Elements.Add(el);
        }
        // 只有含占位帧的文档才需要官方封面作视觉参考
        if (doc.Elements.Any(e => e.Images.Any(i => i.IsPlaceholder)))
            doc.Cover = GifCover.TryLoad(path);
        return doc;
    }

    public byte[] BuildBin(bool regeneratePreview = true)
    {
        if (regeneratePreview) UpdatePreview();
        var metas = new List<WatchFaceCodec.Element>();
        var blobs = new List<byte[]>();
        foreach (var el in Elements)
        {
            var meta = new WatchFaceCodec.Element
            {
                Count = (byte)el.Images.Count, Type = el.Type, Gravity = el.Gravity,
                IgnoreBlack = el.IgnoreBlack, Zero = el.Zero,
                W = el.W, H = el.H, X = el.X, Y = el.Y
            };
            metas.Add(meta);
            foreach (var img in el.Images)
            {
                // 占位帧不是可编辑像素：一旦被标脏（例如预览重渲染或逐帧编辑），
                // 明确拒绝重编码，绝不把空白占位图编码成 RLE 静默写回。
                if (img.IsPlaceholder && img.Modified)
                    throw new InvalidDataException("不支持改帧重编码：新版帧尚未实现解码，不能把预览占位图重新编码写回");
                if (!img.Modified && img.OriginalBlob != null)
                {
                    blobs.Add(img.OriginalBlob);
                }
                else
                {
                    blobs.Add(el.IsPointer
                        ? WatchFaceCodec.EncodePointerImage(img.Bitmap)
                        : WatchFaceCodec.EncodeImage(img.Bitmap, el.HasAlpha));
                }
            }
        }
        return WatchFaceCodec.Build(metas, blobs, PreviewW, PreviewH,
            reserved8: Reserved8, reserved14: Reserved14, reserved16: Reserved16);
    }

    public void SaveBin(string path, bool regeneratePreview = true)
    {
        var data = BuildBin(regeneratePreview);
        File.WriteAllBytes(path, data);
    }

    public void UpdatePreview()
    {
        // 含占位帧的文档无法渲染可信预览：重渲染会把空白占位图当像素，并把预览帧标脏，
        // 进而令 BuildBin 把占位像素重编码成 RLE 静默损坏数据。整体早退，
        // 使 BuildBin(true) 退化为全部 raw 原字节回写（与 BuildBin(false) 字节级一致）。
        if (Elements.Any(e => e.Images.Any(i => i.IsPlaceholder))) return;
        var preview = Preview;
        if (preview == null || preview.Images.Count == 0) return;
        var bmp = DialRenderer.Render(this, new DateTime(2026, 1, 1, 10, 10, 30), PreviewW, PreviewH,
            includePreview: false);
        preview.Images[0].Bitmap.Dispose();
        preview.Images[0].Bitmap = bmp;
        preview.Images[0].Modified = true;
        preview.Images[0].OriginalBlob = null;
    }

    public void Dispose()
    {
        foreach (var e in Elements)
            foreach (var i in e.Images)
                i.Bitmap.Dispose();
        Cover?.Dispose();
        Cover = null;
        Elements.Clear();
    }
}
