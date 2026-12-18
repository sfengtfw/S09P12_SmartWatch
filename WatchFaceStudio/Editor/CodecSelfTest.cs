using System.Drawing;
using System.Text;
using WatchFaceStudio.Codec;
using WatchFaceStudio.Model;

namespace WatchFaceStudio.Editor;

public static class CodecSelfTest
{
    /// <summary>编码嗅探四路自检：自包含字节样本，不依赖外部表盘文件。</summary>
    public static List<string> RunSniffSelfTest()
    {
        var lines = new List<string>();
        var cases = new (string Name, byte[] Blob, ImageFormat Expect)[]
        {
            ("ezip_a_ts0x6001", new byte[] {
                0x01,0x60,0x04,0x23, 0x00,0x00,0x00,0x18, 0x48,0x10,0x20,0x00,
                0x01,0x18,0x01,0x18, 0x00,0x00,0x00,0x00, 0x00,0x04,0x00,0x46,
                0x00,0x00,0x00,0x00 }, ImageFormat.EzipFrame),
            ("ezip_b_ts0x4801", new byte[] {
                0x01,0x48,0x47,0x3a, 0x00,0x00,0x00,0x18, 0x43,0x08,0x20,0x00,
                0x01,0xd2,0x01,0xd2, 0x00,0x00,0x00,0x00, 0x06,0x07,0x04,0xff,
                0x00,0x00,0x00,0x00 }, ImageFormat.EzipFrame),
            ("rle", new byte[] {
                0x60,0x04,0x40,0x04, 0x82,0x04,0x00,0x07, 0x00,0x00,0x00,0x00,
                0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00,
                0x00,0x00,0x00,0x00 }, ImageFormat.Rle),
            ("wfb", new byte[] {
                0x57,0x46,0x42,0x00, 0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00,
                0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00,
                0x00,0x00,0x00,0x00 }, ImageFormat.Wfb),
            ("unknown", new byte[] {
                0x12,0x34,0x56,0x78, 0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00,
                0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00,
                0x00,0x00,0x00,0x00 }, ImageFormat.Unknown),
            // 边界样本：覆盖 SniffImage 的 null / 空 / 长度<4 / 长度<24 分支
            ("null 输入", null!, ImageFormat.Unknown),
            ("空数组", new byte[0], ImageFormat.Unknown),
            ("长度 1~3", new byte[] { 0x12, 0x34, 0x56 }, ImageFormat.Unknown),
            ("长度 4~23", new byte[] {
                0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00 }, ImageFormat.Unknown),
        };
        int bad = 0;
        foreach (var (name, blob, expect) in cases)
        {
            var got = WatchFaceCodec.SniffImage(blob);
            bool ok = got == expect;
            if (!ok) bad++;
            lines.Add($"{(ok ? "PASS" : "FAIL")} {name}: 期望 {expect}, 实得 {got}");
        }
        lines.Add(bad == 0 ? $"嗅探自检: {cases.Length}/{cases.Length} 通过"
                           : $"嗅探自检: {bad} 项失败");
        return lines;
    }

    public static List<string> Run(IEnumerable<string> files)
    {
        var lines = new List<string>();
        int pass = 0, fail = 0;
        foreach (var f in files)
        {
            try
            {
                var data = File.ReadAllBytes(f);
                var c = WatchFaceCodec.Parse(data);
                // 1) 原始数据重打包，必须字节级一致
                var rebuilt = WatchFaceCodec.Build(c.Elements, c.Blobs, c.PreviewW, c.PreviewH,
                    c.Header2, c.Reserved8, c.Reserved14, c.Reserved16);
                bool byteEqual = rebuilt.AsSpan().SequenceEqual(data);
                // 2) 每张图解码→重编码→再解码，像素必须完全一致
                int imgOk = 0, imgBad = 0, skipped = 0;
                int gi = 0;
                foreach (var el in c.Elements)
                {
                    for (int j = 0; j < el.Count; j++)
                    {
                        var blob = c.Blobs[gi++];
                        // 指针图无行表但仍走原有 decode/encode/decode 校验；
                        // 只有「非指针图且非 RLE」才跳过（本轮无解码器）。
                        if (!WatchFaceCodec.IsPointerType(el.Type) &&
                            WatchFaceCodec.SniffImage(blob) != ImageFormat.Rle)
                        {
                            skipped++;
                            continue;
                        }
                        try
                        {
                            Bitmap a, b;
                            if (WatchFaceCodec.IsPointerType(el.Type))
                            {
                                a = WatchFaceCodec.DecodePointerImage(blob, el.W, el.H);
                                var enc = WatchFaceCodec.EncodePointerImage(a);
                                b = WatchFaceCodec.DecodePointerImage(enc, el.W, el.H);
                            }
                            else
                            {
                                a = WatchFaceCodec.DecodeImage(blob, (el.Type & 0x80) != 0, out _, out _);
                                var enc = WatchFaceCodec.EncodeImage(a, (el.Type & 0x80) != 0);
                                b = WatchFaceCodec.DecodeImage(enc, (el.Type & 0x80) != 0, out _, out _);
                            }
                            if (SamePixels(a, b)) imgOk++;
                            else imgBad++;
                            a.Dispose(); b.Dispose();
                        }
                        catch (Exception ex)
                        {
                            imgBad++;
                            lines.Add($"  ! 元素{el.Type:X2} 图{j}: {ex.Message}");
                        }
                    }
                }
                bool docEqual = false;
                try
                {
                    using var doc = FaceDocument.Load(f);
                    var docBytes = doc.BuildBin(false);
                    docEqual = docBytes.AsSpan().SequenceEqual(data);
                }
                catch (Exception ex) { lines.Add("  ! 文档层重打包失败: " + ex.Message); }
                bool ok = byteEqual && imgBad == 0 && docEqual;
                if (ok) pass++; else fail++;
                lines.Add($"{(ok ? "PASS" : "FAIL")} {Path.GetFileName(f)}: " +
                          $"字节一致={byteEqual}, 文档层一致={docEqual}, 重编码像素 {imgOk} 张通过/{imgBad} 失败, " +
                          $"跳过非RLE帧 {skipped} 张, {data.Length:N0} 字节, {c.Elements.Count} 元素");
            }
            catch (Exception ex)
            {
                fail++;
                lines.Add($"FAIL {Path.GetFileName(f)}: {ex.Message}");
            }
        }
        lines.Add($"合计: {pass} 通过, {fail} 失败");
        return lines;
    }

    public static List<string> RunTemplates(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var lines = new List<string>();
        foreach (var type in new[] { DialType.Digital, DialType.Analog })
        {
            try
            {
                using var doc = TemplateFactory.Create(type, null);
                var path = Path.Combine(outDir, type == DialType.Analog ? "template_analog.bin" : "template_digital.bin");
                var bytes = doc.BuildBin();
                File.WriteAllBytes(path, bytes);
                var c = WatchFaceCodec.Parse(bytes);
                int images = c.Elements.Sum(e => e.Count);
                // 检查每种元素图片都能按声明几何解码
                int gi = 0, bad = 0;
                foreach (var el in c.Elements)
                {
                    for (int j = 0; j < el.Count; j++)
                    {
                        try
                        {
                            if (WatchFaceCodec.IsPointerType(el.Type))
                                WatchFaceCodec.DecodePointerImage(c.Blobs[gi], el.W, el.H).Dispose();
                            else
                                WatchFaceCodec.DecodeImage(c.Blobs[gi], (el.Type & 0x80) != 0, out _, out _).Dispose();
                        }
                        catch { bad++; }
                        gi++;
                    }
                }
                lines.Add($"{(bad == 0 ? "PASS" : "FAIL")} 模板 {type}: {bytes.Length:N0} 字节, " +
                          $"{c.Elements.Count} 元素, {images} 图, 解码失败 {bad} -> {path}");
                using var round = FaceDocument.Load(path);
                var rebuilt = round.BuildBin(false);
                lines.Add($"{(rebuilt.AsSpan().SequenceEqual(bytes) ? "PASS" : "FAIL")} 模板 {type} 重新加载后字节一致");
                // 指针模板必须含 03/04/05
                if (type == DialType.Analog)
                {
                    var types = c.Elements.Select(e => (int)(e.Type & 0x7F)).ToHashSet();
                    lines.Add((types.Contains(3) && types.Contains(4) && types.Contains(5))
                        ? "PASS 指针模板包含 时针/分针/秒针 (0x03/0x04/0x05)"
                        : "FAIL 指针模板缺少指针元素");
                }
                else
                {
                    var types = c.Elements.Select(e => (int)(e.Type & 0x7F)).ToHashSet();
                    lines.Add((types.Contains(9) && types.Contains(10))
                        ? "PASS 数字模板包含 小时/分钟 (0x09/0x0A)"
                        : "FAIL 数字模板缺少数字元素");
                }
            }
            catch (Exception ex)
            {
                lines.Add($"FAIL 模板 {type}: {ex}");
            }
        }
        return lines;
    }

    public static bool SamePixels(Bitmap a, Bitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        int w = a.Width, h = a.Height;
        var ra = new Rectangle(0, 0, w, h);
        var da = a.LockBits(ra, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var db = b.LockBits(ra, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var ba = new byte[da.Stride * h];
            var bb = new byte[db.Stride * h];
            System.Runtime.InteropServices.Marshal.Copy(da.Scan0, ba, 0, ba.Length);
            System.Runtime.InteropServices.Marshal.Copy(db.Scan0, bb, 0, bb.Length);
            // 逐像素比较；两边 alpha 都为 0 时 RGB 无意义（指针图的透明像素常被写成白色）
            for (int i = 0; i < ba.Length; i += 4)
            {
                byte a1 = ba[i + 3], a2 = bb[i + 3];
                if (a1 == 0 && a2 == 0) continue;
                if (a1 != a2 || ba[i] != bb[i] || ba[i + 1] != bb[i + 1] || ba[i + 2] != bb[i + 2])
                    return false;
            }
            return true;
        }
        finally
        {
            a.UnlockBits(da); b.UnlockBits(db);
        }
    }
}
