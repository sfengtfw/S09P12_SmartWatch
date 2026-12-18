using System.Drawing;
using System.Drawing.Imaging;

namespace WatchFaceStudio.Model;

/// <summary>官方预览动图帧序列（纯展示层，不参与 bin 打包）。</summary>
public sealed class GifCover : IDisposable
{
    private readonly List<Bitmap> _frames = new();
    private readonly List<int> _delaysMs = new();
    private int _index;

    public bool IsAnimated => _frames.Count > 1;
    public int FrameCount => _frames.Count;
    public int Width { get; }
    public int Height { get; }
    public string SourceFile { get; }
    public Bitmap CurrentFrame => _frames[_index];
    public int CurrentDelayMs => _delaysMs[_index];

    private GifCover(int width, int height, string sourceFile)
    {
        Width = width;
        Height = height;
        SourceFile = sourceFile;
    }

    /// <summary>按 bin 同目录同名查找 .gif/.png/.jpg/.jpeg 并读成帧序列；失败返回 null。</summary>
    public static GifCover? TryLoad(string binPath)
    {
        string? file = null;
        foreach (var ext in new[] { ".gif", ".png", ".jpg", ".jpeg" })
        {
            var candidate = Path.ChangeExtension(binPath, ext);
            if (File.Exists(candidate)) { file = candidate; break; }
        }
        if (file == null) return null;
        try
        {
            using var img = Image.FromFile(file);
            int count = 1;
            try { count = Math.Max(1, img.GetFrameCount(FrameDimension.Time)); }
            catch { /* 非多帧图按单帧处理 */ }
            var cover = new GifCover(img.Width, img.Height, Path.GetFileName(file));
            int[] delays = ReadDelays(img, count);
            for (int k = 0; k < count; k++)
            {
                try
                {
                    if (count > 1) img.SelectActiveFrame(FrameDimension.Time, k);
                    cover._frames.Add(new Bitmap(img));   // 复制，避免持有文件锁 / 后续帧污染
                    cover._delaysMs.Add(delays[k] < 20 ? 100 : delays[k]);
                }
                catch { /* 单帧失败：保留已成功帧，跳过该帧 */ }
            }
            if (cover._frames.Count == 0) { cover.Dispose(); return null; }
            return cover;
        }
        catch { return null; }
    }

    /// <summary>读 GIF 帧延迟（PropertyItem 0x5100，单位 1/100 秒）；读不到返回全 100 ms。</summary>
    private static int[] ReadDelays(Image img, int count)
    {
        var result = new int[count];
        Array.Fill(result, 100);
        try
        {
            var prop = img.GetPropertyItem(0x5100);
            if (prop?.Value == null) return result;
            int items = prop.Value.Length / 4;
            if (items <= 0) return result;
            for (int k = 0; k < count; k++)
            {
                int v = BitConverter.ToInt32(prop.Value, Math.Min(k, items - 1) * 4);
                result[k] = v <= 0 ? 100 : v * 10;
            }
        }
        catch { /* 用兜底值 */ }
        return result;
    }

    /// <summary>前进一帧，循环；单帧时无操作。</summary>
    public void Advance()
    {
        if (_frames.Count > 1) _index = (_index + 1) % _frames.Count;
    }

    public void Dispose()
    {
        foreach (var b in _frames) b.Dispose();
        _frames.Clear();
        _delaysMs.Clear();
    }
}
