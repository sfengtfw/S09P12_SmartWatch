using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using WatchFaceStudio.Codec;
using WatchFaceStudio.Model;

namespace WatchFaceStudio.Editor;

public sealed class CanvasControl : Control
{
    private FaceDocument? _doc;
    private int _selected = -1;
    private bool _dragging;
    private Point _dragStart;
    private int _dragOrigX, _dragOrigY;
    private bool _showGrid = true;
    // 用完全限定名，避免与 System.Threading.Timer 歧义
    private readonly System.Windows.Forms.Timer _coverTimer;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Browsable(false)]
    public DateTime PreviewTime { get; set; } = DateTime.Now;

    public event Action<int>? SelectionChanged;
    public event Action? DocumentChanged;
    public event Action<List<string>, Point>? FilesDropped;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Browsable(false)]
    public FaceDocument? Document
    {
        get => _doc;
        set
        {
            _coverTimer.Stop();
            _doc = value;
            _selected = -1;
            if (_doc?.Cover?.IsAnimated == true)
            {
                _coverTimer.Interval = _doc.Cover.CurrentDelayMs;
                _coverTimer.Start();
            }
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [Browsable(false)]
    public int SelectedIndex
    {
        get => _selected;
        set { _selected = value; Invalidate(); SelectionChanged?.Invoke(value); }
    }

    public new float Scale => Math.Min(ClientSize.Width, ClientSize.Height) / (float)WatchFaceCodec.ScreenSize;

    public CanvasControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, true);
        TabStop = true;
        AllowDrop = true;
        BackColor = Color.FromArgb(28, 28, 30);
        _coverTimer = new System.Windows.Forms.Timer();
        _coverTimer.Tick += (_, _) =>
        {
            if (_doc?.Cover?.IsAnimated != true) { _coverTimer.Stop(); return; }
            _doc.Cover.Advance();
            _coverTimer.Interval = _doc.Cover.CurrentDelayMs;
            Invalidate();
        };
    }

    private PointF Offset => new(
        (ClientSize.Width - WatchFaceCodec.ScreenSize * Scale) / 2f,
        (ClientSize.Height - WatchFaceCodec.ScreenSize * Scale) / 2f);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _coverTimer.Dispose();
        base.Dispose(disposing);
    }

    public Rectangle HitBounds(FaceElement el)
    {
        var r = el.Bounds;
        if (el.BaseType is 0x09 or 0x0A or 0x0B or 0x07 or 0x08)
        {
            int w = el.Images.Count >= 10 ? el.W * 2 : el.W;
            r = new Rectangle(el.X, el.Y, w, el.H);
        }
        return r;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        float scale = Scale;
        var off = Offset;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        int side = (int)(WatchFaceCodec.ScreenSize * scale);
        using (var shadow = new SolidBrush(Color.FromArgb(80, 0, 0, 0)))
            g.FillEllipse(shadow, off.X - 6, off.Y + 8, side + 12, side + 12);
        if (_doc != null)
        {
            if (_doc.Cover != null)
            {
                g.DrawImage(_doc.Cover.CurrentFrame, off.X, off.Y, side, side);
                DrawCoverNotice(g);
            }
            else
            {
                using var bmp = DialRenderer.Render(_doc, PreviewTime, side, side);
                g.DrawImage(bmp, off.X, off.Y, side, side);
            }
            if (_selected >= 0 && _selected < _doc.Elements.Count)
            {
                var el = _doc.Elements[_selected];
                var r = HitBounds(el);
                using var pen = new Pen(Color.DeepSkyBlue, 1.6f) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(pen, off.X + r.X * scale, off.Y + r.Y * scale, r.Width * scale, r.Height * scale);
                if (el.IsPointer)
                {
                    using var cross = new Pen(Color.OrangeRed, 1.6f);
                    float cx = off.X + el.X * scale, cy = off.Y + el.Y * scale;
                    g.DrawLine(cross, cx - 10, cy, cx + 10, cy);
                    g.DrawLine(cross, cx, cy - 10, cx, cy + 10);
                }
            }
        }
        using var border = new Pen(Color.FromArgb(90, 255, 255, 255), 1);
        g.DrawEllipse(border, off.X, off.Y, side, side);
        if (_showGrid)
        {
            using var gp = new Pen(Color.FromArgb(16, 255, 255, 255));
            for (int i = 1; i < 4; i++)
            {
                float x = off.X + side * i / 4f, y = off.Y + side * i / 4f;
                g.DrawLine(gp, x, off.Y, x, off.Y + side);
                g.DrawLine(gp, off.X, y, off.X + side, y);
            }
        }
    }

    /// <summary>封面是官方预览动图，不是 bin 的真实渲染结果，必须固定标注避免误导。</summary>
    private static void DrawCoverNotice(Graphics g)
    {
        const string text = "非表盘渲染结果";
        using var font = new Font("Microsoft YaHei", 9f);
        var size = g.MeasureString(text, font);
        var rect = new Rectangle(8, 8, (int)size.Width + 16, 24);
        using var bg = new SolidBrush(Color.FromArgb(180, 0, 0, 0));
        g.FillRectangle(bg, rect);
        g.DrawString(text, font, Brushes.White, 16, 11);
    }

    private int HitTest(Point p)
    {
        if (_doc == null) return -1;
        float scale = Scale;
        var off = Offset;
        var sp = new PointF((p.X - off.X) / scale, (p.Y - off.Y) / scale);
        for (int i = _doc.Elements.Count - 1; i >= 0; i--)
        {
            var el = _doc.Elements[i];
            if (el.BaseType == 0x01) continue;
            if (el.Images.Count == 0 && el.BaseType != 0x2D) continue;
            var r = HitBounds(el);
            if (r.Contains((int)sp.X, (int)sp.Y)) return i;
        }
        return -1;
    }

    public int HitTestAt(Point clientPoint) => HitTest(clientPoint);

    protected override bool IsInputKey(Keys keyData)
    {
        if (keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
            return true;
        return base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_doc == null || _selected < 0 || _selected >= _doc.Elements.Count) return;
        var el = _doc.Elements[_selected];
        // 背景/预览图层不参与方向键移动
        if (el.BaseType is 0x01 or 0x02) { e.Handled = true; return; }
        int step = e.Shift ? 10 : 1;
        int dx = 0, dy = 0;
        switch (e.KeyCode)
        {
            case Keys.Left: dx = -step; break;
            case Keys.Right: dx = step; break;
            case Keys.Up: dy = -step; break;
            case Keys.Down: dy = step; break;
            default: return;
        }
        int nx = Math.Clamp(el.X + dx, 0, 1100);
        int ny = Math.Clamp(el.Y + dy, 0, 1100);
        if (nx != el.X || ny != el.Y)
        {
            el.X = (ushort)nx;
            el.Y = (ushort)ny;
            DocumentChanged?.Invoke();
            Invalidate();
        }
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || _doc == null) return;
        Focus();
        int hit = HitTest(e.Location);
        if (hit != _selected)
        {
            _selected = hit;
            SelectionChanged?.Invoke(hit);
            Invalidate();
        }
        if (hit >= 0)
        {
            _dragging = true;
            _dragStart = e.Location;
            _dragOrigX = _doc.Elements[hit].X;
            _dragOrigY = _doc.Elements[hit].Y;
            Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging || _doc == null || _selected < 0 || _selected >= _doc.Elements.Count) return;
        float scale = Scale;
        int dx = (int)Math.Round((e.X - _dragStart.X) / scale);
        int dy = (int)Math.Round((e.Y - _dragStart.Y) / scale);
        var el = _doc.Elements[_selected];
        el.X = (ushort)Math.Clamp(_dragOrigX + dx, 0, 1100);
        el.Y = (ushort)Math.Clamp(_dragOrigY + dy, 0, 1100);
        DocumentChanged?.Invoke();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _dragging = false;
        Capture = false;
    }

    protected override void OnDragEnter(DragEventArgs drgevent)
    {
        if (drgevent.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            drgevent.Effect = DragDropEffects.Copy;
        else
            drgevent.Effect = DragDropEffects.None;
        base.OnDragEnter(drgevent);
    }

    protected override void OnDragDrop(DragEventArgs drgevent)
    {
        base.OnDragDrop(drgevent);
        if (drgevent.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var client = PointToClient(new Point(drgevent.X, drgevent.Y));
            FilesDropped?.Invoke(files.ToList(), client);
        }
    }

    public void RefreshPreview()
    {
        PreviewTime = DateTime.Now;
        Invalidate();
    }
}
