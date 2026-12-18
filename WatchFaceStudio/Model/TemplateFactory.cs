using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using WatchFaceStudio.Codec;

namespace WatchFaceStudio.Model;

public static class TemplateFactory
{
    public const int Screen = WatchFaceCodec.ScreenSize;

    public static FaceDocument Create(DialType type, Bitmap? background = null)
        => type == DialType.Analog ? CreateAnalog(background) : CreateDigital(background);

    public static FaceDocument CreateDigital(Bitmap? background)
    {
        var doc = new FaceDocument();
        doc.Elements.Add(MakeElement(0x01, 280, 280, 0, 0, new[] { Blank(280, 280, Color.Black) }));
        doc.Elements.Add(MakeElement(0x02, Screen, Screen, 0, 0, new[] { background != null ? Resize(background, Screen, Screen) : DefaultBackground() }));

        doc.Elements.Add(MakeElement(0x89, 100, 140, 30, 150, DigitSet(100, 140, 118)));
        doc.Elements.Add(MakeElement(0x8A, 100, 140, 236, 150, DigitSet(100, 140, 118)));

        doc.Elements.Add(MakeElement(0x87, 34, 50, 150, 340, DigitSet(34, 50, 42)));
        doc.Elements.Add(MakeElement(0x88, 34, 50, 250, 340, DigitSet(34, 50, 42)));

        doc.Elements.Add(MakeElement(0x8D, 56, 40, 140, 400, WeekdaySet(56, 40, 26)));
        doc.Elements.Add(MakeElement(0x8C, 70, 36, 340, 340,
            new[] { TextBitmap("AM", 70, 36, 24, Color.LightSkyBlue), TextBitmap("PM", 70, 36, 24, Color.Orange) }));
        doc.UpdatePreview();
        return doc;
    }

    public static FaceDocument CreateAnalog(Bitmap? background)
    {
        var doc = new FaceDocument();
        doc.Elements.Add(MakeElement(0x01, 280, 280, 0, 0, new[] { Blank(280, 280, Color.Black) }));
        doc.Elements.Add(MakeElement(0x02, Screen, Screen, 0, 0, new[] { background != null ? Resize(background, Screen, Screen) : DefaultBackground() }));
        doc.Elements.Add(MakePointer(0x83, 24, 180, 233, 233, Hand(24, 180, Color.White, 10, 150, 8, 12), 12, 12));
        doc.Elements.Add(MakePointer(0x84, 18, 220, 233, 233, Hand(18, 220, Color.White, 8, 185, 8, 12), 9, 12));
        doc.Elements.Add(MakePointer(0x85, 10, 240, 233, 233, SecondHand(10, 240, 12), 5, 12));

        doc.Elements.Add(MakeElement(0x88, 34, 50, 336, 330, DigitSet(34, 50, 42)));
        doc.Elements.Add(MakeElement(0x8D, 56, 40, 76, 330, WeekdaySet(56, 40, 26)));
        doc.Elements.Add(MakeElement(0x8C, 70, 36, 336, 400,
            new[] { TextBitmap("AM", 70, 36, 24, Color.LightSkyBlue), TextBitmap("PM", 70, 36, 24, Color.Orange) }));
        doc.UpdatePreview();
        return doc;
    }

    /// <summary>按类型目录新建一个元素（带默认图片/几何），供“新增图层”使用。</summary>
    public static FaceElement CreateElement(LayerTypeInfo info, bool useAlpha)
    {
        bool alpha = info.ForceAlpha || (info.SupportsAlpha && useAlpha);
        if (!info.SupportsAlpha) alpha = false;
        byte type = (byte)(info.BaseType | (alpha ? 0x80 : 0));
        var el = new FaceElement
        {
            Type = type,
            Gravity = 9,
            IgnoreBlack = info.BaseType is 0x03 or 0x04 or 0x05 ? (byte)0 : (byte)4,
            W = (ushort)info.W,
            H = (ushort)info.H,
            X = (ushort)info.X,
            Y = (ushort)info.Y
        };
        int w = info.W, h = info.H;
        var imgs = new List<Bitmap>();
        switch (info.BaseType)
        {
            case 0x01:
                imgs.Add(Blank(w, h, Color.Black));
                break;
            case 0x02:
                imgs.Add(DefaultBackground());
                break;
            case 0x03:
                imgs.Add(Hand(w, h, Color.White, Math.Max(6, w * 0.33f), h - 30, 8, 12));
                el.Zero = (ushort)(((w / 2) & 0xFF) << 8 | 12);
                break;
            case 0x04:
                imgs.Add(Hand(w, h, Color.White, Math.Max(5, w * 0.35f), h - 35, 8, 12));
                el.Zero = (ushort)(((w / 2) & 0xFF) << 8 | 12);
                break;
            case 0x05:
                imgs.Add(SecondHand(w, h, 12));
                el.Zero = (ushort)(((w / 2) & 0xFF) << 8 | 12);
                break;
            case 0x07:
            case 0x08:
            case 0x09:
            case 0x0A:
            case 0x0B:
            case 0x0E:
            case 0x0F:
            case 0x10:
            case 0x12:
                for (int i = 0; i < Math.Min(info.Count, 10); i++)
                    imgs.Add(TextBitmap(i.ToString(), w, h, Math.Max(10, h * 0.8f), Color.White));
                break;
            case 0x11:
                for (int i = 0; i < 10; i++)
                    imgs.Add(TextBitmap(i.ToString(), w, h, Math.Max(10, h * 0.8f), Color.White));
                imgs.Add(TextBitmap(".", w, h, Math.Max(10, h * 0.8f), Color.White));
                break;
            case 0x1A:
                for (int i = 0; i < 10; i++)
                    imgs.Add(TextBitmap(i.ToString(), w, h, Math.Max(10, h * 0.8f), Color.White));
                imgs.Add(TextBitmap("°", w, h, Math.Max(10, h * 0.8f), Color.White));
                imgs.Add(TextBitmap("-", w, h, Math.Max(10, h * 0.8f), Color.White));
                break;
            case 0x0C:
                imgs.Add(TextBitmap("AM", w, h, Math.Max(10, h * 0.7f), Color.LightSkyBlue));
                imgs.Add(TextBitmap("PM", w, h, Math.Max(10, h * 0.7f), Color.Orange));
                break;
            case 0x0D:
                foreach (var d in new[] { "SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT" })
                    imgs.Add(TextBitmap(d, w, h, Math.Max(8, h * 0.62f), Color.White));
                break;
            case 0x18:
                foreach (var t in new[] { "0%", "20%", "40%", "60%", "80%", "100%" })
                    imgs.Add(TextBitmap(t, w, h, Math.Max(8, h * 0.3f), Color.White));
                break;
            case 0x19:
                foreach (var t in new[] { "OTH", "SUN", "CLD", "OVC", "RAIN", "THN", "TSH", "WIND", "SNOW", "FOG", "SAND", "HAZE" })
                    imgs.Add(TextBitmap(t, w, h, Math.Max(7, h * 0.25f), Color.White));
                break;
            case 0x2D:
                break;
            default:
                for (int i = 0; i < Math.Max(1, info.Count); i++)
                    imgs.Add(Placeholder($"{info.Hex} {i + 1}/{Math.Max(1, info.Count)}", w, h, alpha));
                break;
        }
        foreach (var b in imgs) el.Images.Add(new FaceImage(b, null, true));
        return el;
    }

    private static Bitmap Placeholder(string text, int w, int h, bool alpha)
    {
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(alpha ? Color.Transparent : Color.Black);
        using var pen = new Pen(Color.FromArgb(alpha ? 210 : 130, 0, 200, 255), 1.5f) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(pen, 1, 1, Math.Max(1, w - 2), Math.Max(1, h - 2));
        using var txt = TextBitmap(text, Math.Max(2, w - 4), Math.Max(2, h - 4),
            Math.Max(7, Math.Min(w, h) / 5f), alpha ? Color.Cyan : Color.White);
        g.DrawImage(txt, 2, 2);
        return bmp;
    }

    private static Bitmap[] DigitSet(int w, int h, float fontPx)
        => Enumerable.Range(0, 10).Select(d => TextBitmap(d.ToString(), w, h, fontPx, Color.White)).ToArray();

    private static Bitmap[] WeekdaySet(int w = 56, int h = 40, float font = 26)
        => new[] { "SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT" }
            .Select(s => TextBitmap(s, w, h, font, Color.Gainsboro)).ToArray();

    public static ushort CenterZero(int w, int h)
        => (ushort)(((w / 2) & 0xFF) << 8 | ((h - h / 2) & 0xFF));

    private static FaceElement MakePointer(byte type, int w, int h, int x, int y, Bitmap image,
        int pivotLeft, int pivotBottom)
    {
        var el = MakeElement(type, w, h, x, y, new[] { image });
        el.Zero = (ushort)(((pivotLeft & 0xFF) << 8) | (pivotBottom & 0xFF));
        el.IgnoreBlack = 0;
        el.Gravity = 9;
        return el;
    }

    private static FaceElement MakeElement(byte type, int w, int h, int x, int y, IEnumerable<Bitmap> images)    {
        var el = new FaceElement { Type = type, Gravity = 9, IgnoreBlack = 4, W = (ushort)w, H = (ushort)h, X = (ushort)x, Y = (ushort)y };
        foreach (var b in images) el.Images.Add(new FaceImage(b, null, true));
        return el;
    }

    public static Bitmap Blank(int w, int h, Color color)
    {
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(color);
        return bmp;
    }

    public static Bitmap Resize(Bitmap src, int w, int h)
    {
        if (src.Width == w && src.Height == h) return new Bitmap(src);
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Black);
        g.DrawImage(src, 0, 0, w, h);
        return bmp;
    }

    public static Bitmap DefaultBackground()
    {
        var bmp = new Bitmap(Screen, Screen, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, Screen, Screen),
                   Color.FromArgb(28, 32, 40), Color.FromArgb(6, 8, 12), 55f))
            g.FillRectangle(bg, 0, 0, Screen, Screen);
        using var ring = new Pen(Color.FromArgb(70, 120, 160), 2f);
        g.DrawEllipse(ring, 20, 20, Screen - 40, Screen - 40);
        var center = new PointF(Screen / 2f, Screen / 2f);
        for (int i = 0; i < 60; i++)
        {
            double a = i * Math.PI / 30;
            bool major = i % 5 == 0;
            float r1 = major ? 198 : 208, r2 = 218;
            using var pen = new Pen(Color.FromArgb(major ? 210 : 90, 200, 220, 240), major ? 3f : 1.5f);
            g.DrawLine(pen,
                center.X + (float)Math.Sin(a) * r1, center.Y - (float)Math.Cos(a) * r1,
                center.X + (float)Math.Sin(a) * r2, center.Y - (float)Math.Cos(a) * r2);
        }
        return bmp;
    }

    public static Bitmap TextBitmap(string text, int w, int h, float fontPx, Color color)
    {
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        using var brush = new SolidBrush(color);
        using var fmt = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        float size = fontPx;
        Font? font = null;
        try
        {
            while (size >= 6)
            {
                font?.Dispose();
                font = new Font("Arial", size, FontStyle.Bold, GraphicsUnit.Pixel);
                var measured = g.MeasureString(text, font, int.MaxValue, fmt);
                if (measured.Width <= w * 0.96f && measured.Height <= h * 0.96f) break;
                size -= 1;
            }
            font ??= new Font("Arial", 6, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString(text, font, brush, new RectangleF(0, 0, w, h), fmt);
        }
        finally { font?.Dispose(); }
        return bmp;
    }

    /// <summary>指针图：支点在图片底部附近（与真实表盘一致），向上延伸 150~190 px。</summary>
    public static Bitmap Hand(int w, int h, Color color, float halfBase, float length, float tail, int pivotBottom = 12)
    {
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        float cx = w / 2f, cy = h - pivotBottom;
        float top = cy - length;
        using var path = new GraphicsPath();
        path.AddPolygon(new[]
        {
            new PointF(cx, top),
            new PointF(cx + halfBase, cy - length * 0.2f),
            new PointF(cx + halfBase * 0.5f, cy + tail),
            new PointF(cx - halfBase * 0.5f, cy + tail),
            new PointF(cx - halfBase, cy - length * 0.2f),
        });
        using var fill = new SolidBrush(color);
        g.FillPath(fill, path);
        using var edge = new Pen(Color.FromArgb(180, 60, 70, 85), 1f);
        g.DrawPath(edge, path);
        using var hub = new SolidBrush(Color.FromArgb(255, 70, 78, 92));
        g.FillEllipse(hub, cx - halfBase * 1.4f, cy - halfBase * 1.4f, halfBase * 2.8f, halfBase * 2.8f);
        using var hub2 = new SolidBrush(color);
        g.FillEllipse(hub2, cx - halfBase * 0.6f, cy - halfBase * 0.6f, halfBase * 1.2f, halfBase * 1.2f);
        return bmp;
    }

    public static Bitmap SecondHand(int w, int h, int pivotBottom = 12)
    {
        var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        float cx = w / 2f, cy = h - pivotBottom;
        using var pen = new Pen(Color.FromArgb(255, 235, 70, 70), 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, cx, cy - (h - pivotBottom - 6), cx, cy + pivotBottom - 2);
        using var counter = new SolidBrush(Color.FromArgb(255, 235, 70, 70));
        g.FillEllipse(counter, cx - 4, cy + 2, 8, 8);
        using var hub = new SolidBrush(Color.FromArgb(255, 235, 235, 235));
        g.FillEllipse(hub, cx - 3, cy - 3, 6, 6);
        return bmp;
    }
}
