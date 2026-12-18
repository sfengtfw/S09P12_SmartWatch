using System.Drawing;
using System.Drawing.Drawing2D;
using WatchFaceStudio.Codec;

namespace WatchFaceStudio.Model;

/// <summary>把文档按手表固件的语义合成成一张图（画布预览 / 280x280 预览图共用）。</summary>
public static class DialRenderer
{
    public static Bitmap Render(FaceDocument doc, DateTime time, int outW, int outH, bool includePreview = false)
    {
        var bmp = new Bitmap(outW, outH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Black);
        float sx = outW / (float)WatchFaceCodec.ScreenSize;
        float sy = outH / (float)WatchFaceCodec.ScreenSize;
        foreach (var el in doc.Elements)
        {
            if (!includePreview && el.BaseType == 0x01) continue;
            DrawElement(g, el, time, sx, sy);
        }
        return bmp;
    }

    public static void DrawElement(Graphics g, FaceElement el, DateTime time, float sx, float sy)
    {
        if (el.Images.Count == 0) return;
        if (el.BaseType == 0x2D) return;
        if (el.IsPointer)
        {
            float angle = el.BaseType switch
            {
                0x03 => (time.Hour % 12) * 30f + time.Minute * 0.5f,
                0x04 => time.Minute * 6f + time.Second * 0.1f,
                0x05 => time.Second * 6f,
                _ => 0f
            };
            var img = el.Images[0].Bitmap;
            int left = el.Zero == 0 ? img.Width / 2 : (el.Zero >> 8);
            int pivotTop = el.Zero == 0 ? img.Height / 2 : img.Height - (el.Zero & 0xFF);
            var state = g.Save();
            g.TranslateTransform(el.X * sx, el.Y * sy);
            g.RotateTransform(angle);
            g.DrawImage(img, -left * sx, -pivotTop * sy, img.Width * sx, img.Height * sy);
            g.Restore(state);
            return;
        }

        switch (el.BaseType)
        {
            case 0x01:
            case 0x02:
            case 0x16:
            case 0x17:
                DrawImageAt(g, el.Images[0].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x18:
                DrawImageAt(g, el.Images[Math.Min(3, el.Images.Count - 1)].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x19:
                DrawImageAt(g, el.Images[Math.Min(1, el.Images.Count - 1)].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x1E:
            case 0x20:
            case 0x21:
                DrawImageAt(g, el.Images[Math.Min(el.Images.Count / 2, el.Images.Count - 1)].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x1A:
                if (el.Images.Count >= 12)
                {
                    DrawImageAt(g, el.Images[2].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                    DrawImageAt(g, el.Images[3].Bitmap, el.X + el.W, el.Y, el.W, el.H, sx, sy);
                    DrawImageAt(g, el.Images[10].Bitmap, el.X + el.W * 2, el.Y, el.W, el.H, sx, sy);
                }
                else DrawImageAt(g, el.Images[0].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x09:
                DrawDigits(g, el, time.Hour.ToString("00"), sx, sy);
                return;
            case 0x0A:
                DrawDigits(g, el, time.Minute.ToString("00"), sx, sy);
                return;
            case 0x0B:
                DrawDigits(g, el, time.Second.ToString("00"), sx, sy);
                return;
            case 0x08:
                DrawDigits(g, el, time.Day.ToString("00"), sx, sy);
                return;
            case 0x07:
                if (el.Images.Count == 12)
                    DrawImageAt(g, el.Images[time.Month - 1].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                else
                    DrawDigits(g, el, time.Month.ToString("00"), sx, sy);
                return;
            case 0x0C:
                if (el.Images.Count >= 2)
                    DrawImageAt(g, el.Images[time.Hour < 12 ? 0 : 1].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x0D:
                if (el.Images.Count >= 7)
                    DrawImageAt(g, el.Images[(int)time.DayOfWeek].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
            case 0x0E:
                DrawDigits(g, el, "8888", sx, sy);
                return;
            case 0x0F:
                DrawDigits(g, el, "72", sx, sy);
                return;
            case 0x10:
                DrawDigits(g, el, "168", sx, sy);
                return;
            case 0x11:
                DrawDigits(g, el, "32", sx, sy);
                return;
            case 0x12:
                DrawDigits(g, el, time.Year.ToString(), sx, sy);
                return;
            default:
                DrawImageAt(g, el.Images[0].Bitmap, el.X, el.Y, el.W, el.H, sx, sy);
                return;
        }
    }

    private static void DrawDigits(Graphics g, FaceElement el, string text, float sx, float sy)
    {
        if (el.Images.Count < 10) { DrawImageAt(g, el.Images[0].Bitmap, el.X, el.Y, el.W, el.H, sx, sy); return; }
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] < '0' || text[i] > '9') continue;
            int idx = text[i] - '0';
            DrawImageAt(g, el.Images[idx].Bitmap, el.X + i * el.W, el.Y, el.W, el.H, sx, sy);
        }
    }

    private static void DrawImageAt(Graphics g, Bitmap bmp, int x, int y, int w, int h, float sx, float sy)
    {
        g.DrawImage(bmp, x * sx, y * sy, w * sx, h * sy);
    }

    /// <summary>在画布上绘制选中元素的虚线框。</summary>
    public static void DrawSelection(Graphics g, FaceElement el, float sx, float sy, bool forPointer)
    {
        var r = el.Bounds;
        using var pen = new Pen(Color.DeepSkyBlue, 1.5f) { DashStyle = DashStyle.Dash };
        var rect = new RectangleF(r.X * sx, r.Y * sy, r.Width * sx, r.Height * sy);
        g.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
        if (el.IsPointer)
        {
            using var cross = new Pen(Color.OrangeRed, 1.5f);
            float cx = el.X * sx, cy = el.Y * sy;
            g.DrawLine(cross, cx - 8, cy, cx + 8, cy);
            g.DrawLine(cross, cx, cy - 8, cx, cy + 8);
        }
    }
}
