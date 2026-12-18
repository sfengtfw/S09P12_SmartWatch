using System.Drawing;
using WatchFaceStudio.Model;

namespace WatchFaceStudio.Editor;

/// <summary>图片替换逻辑（画布拖放、图层拖放、导入按钮、CLI 共用）。</summary>
public static class DocumentEditor
{
    /// <summary>把图片应用到元素。slotIndex &lt; 0 表示整组，多图时逐个替换；返回实际替换张数。</summary>
    public static int ReplaceImages(FaceElement el, IReadOnlyList<Bitmap> bitmaps, int slotIndex)
    {
        if (bitmaps.Count == 0) return 0;
        int replaced = 0;
        if (el.IsPointer)
        {
            var bmp = bitmaps[0];
            // 固件对指针图尺寸有限制（实测 320 高不显示，240 高正常），统一缩到最长边 240
            const int maxSide = 240;
            int maxDim = Math.Max(bmp.Width, bmp.Height);
            if (maxDim > maxSide)
            {
                double k = maxSide / (double)maxDim;
                int nw = Math.Max(1, (int)Math.Round(bmp.Width * k));
                int nh = Math.Max(1, (int)Math.Round(bmp.Height * k));
                var scaled = TemplateFactory.Resize(bmp, nw, nh);
                bmp.Dispose();
                bitmaps = new[] { scaled };
                bmp = scaled;
            }
            el.W = (ushort)Math.Clamp(bmp.Width, 1, 1024);
            el.H = (ushort)Math.Clamp(bmp.Height, 1, 1024);
            // 指针图默认底部支点（手形图）；圆盘可用“支点居中”按钮
            el.Zero = (ushort)(((el.W / 2) & 0xFF) << 8 | Math.Min(12, el.H / 4));
            el.IgnoreBlack = 0;
            if (el.Images.Count == 0) el.Images.Add(new FaceImage(bmp, null, true));
            else Set(el.Images[0], bmp);
            replaced = 1;
        }
        else if (el.Images.Count > 1 && bitmaps.Count == 1)
        {
            int slot = Math.Clamp(slotIndex < 0 ? 0 : slotIndex, 0, el.Images.Count - 1);
            Set(el.Images[slot], TemplateFactory.Resize(bitmaps[0], el.W, el.H));
            replaced = 1;
        }
        else if (el.Images.Count > 1)
        {
            int n = Math.Min(bitmaps.Count, el.Images.Count);
            for (int i = 0; i < n; i++)
                Set(el.Images[i], TemplateFactory.Resize(bitmaps[i], el.W, el.H));
            replaced = n;
        }
        else
        {
            var resized = TemplateFactory.Resize(bitmaps[0], el.W, el.H);
            if (el.Images.Count == 0) el.Images.Add(new FaceImage(resized, null, true));
            else Set(el.Images[0], resized);
            replaced = 1;
        }
        return replaced;
    }

    /// <summary>删除元素（预览图元素受保护，不能删）。返回是否删除成功。</summary>
    public static bool DeleteElement(FaceDocument doc, int index)
    {
        if (index < 0 || index >= doc.Elements.Count) return false;
        if (index == 0) return false; // 首层（预览/系统层）固定
        var el = doc.Elements[index];
        doc.Elements.RemoveAt(index);
        foreach (var img in el.Images) img.Bitmap.Dispose();
        el.Images.Clear();
        return true;
    }

    /// <summary>移动图层到最终下标 dest（dest=0 不允许，首层固定）。</summary>
    public static bool MoveElement(FaceDocument doc, int src, int dest)
    {
        int n = doc.Elements.Count;
        if (src <= 0 || src >= n || dest <= 0 || dest >= n) return false;
        if (src == dest) return true;
        var el = doc.Elements[src];
        doc.Elements.RemoveAt(src);
        dest = Math.Clamp(dest, 1, doc.Elements.Count);
        doc.Elements.Insert(dest, el);
        return true;
    }

    private static void Set(FaceImage img, Bitmap bmp)
    {
        img.Bitmap.Dispose();
        img.Bitmap = bmp;
        img.Modified = true;
        img.OriginalBlob = null;
    }
}
