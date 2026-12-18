using System.Drawing;
using WatchFaceStudio.Model;

namespace WatchFaceStudio.Editor;

public sealed class AddLayerDialog : Form
{
    private readonly ListBox _list = new();
    private readonly CheckBox _alpha = new() { Text = "透明通道（bit7=1）", AutoSize = true };
    private readonly Label _note = new() { AutoSize = false, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(6) };

    public LayerTypeInfo SelectedType => (LayerTypeInfo)_list.SelectedItem!;

    public bool UseAlpha
    {
        get
        {
            var t = SelectedType;
            if (t.ForceAlpha) return true;
            if (!t.SupportsAlpha) return false;
            return _alpha.Checked;
        }
    }

    public AddLayerDialog()
    {
        Text = "新增图层";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(600, 520);
        Font = new Font("Microsoft YaHei UI", 9f);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(10)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

        root.Controls.Add(new Label
        {
            Text = "选择元素类型（全部来自官方表盘实测语义）：",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        _list.Dock = DockStyle.Fill;
        _list.IntegralHeight = false;
        _list.Font = new Font("Consolas", 10f);
        foreach (var t in LayerCatalog.All) _list.Items.Add(t);
        _list.SelectedIndexChanged += (_, _) => UpdateInfo();
        _list.DoubleClick += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        root.Controls.Add(_list, 0, 1);

        _note.Dock = DockStyle.Fill;
        root.Controls.Add(_note, 0, 2);

        _alpha.Dock = DockStyle.Fill;
        _alpha.Margin = new Padding(2, 4, 2, 2);
        root.Controls.Add(_alpha, 0, 3);

        root.Controls.Add(new Label
        {
            Text = "新增图层会插入到当前选中图层的下一层；首层预览固定在最前，不可移动/删除。",
            Dock = DockStyle.Fill,
            ForeColor = Color.DimGray
        }, 0, 4);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false
        };
        var ok = new Button { Text = "确定", Width = 90, Height = 30, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "取消", Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        root.Controls.Add(buttons, 0, 5);
        Controls.Add(root);
        AcceptButton = ok;
        CancelButton = cancel;

        var hour = LayerCatalog.All.First(t => t.BaseType == 0x09);
        _list.SelectedItem = hour;
        UpdateInfo();
    }

    private void UpdateInfo()
    {
        if (_list.SelectedItem is not LayerTypeInfo t) return;
        _note.Text = $"{t.Hex}  {t.Name}\r\n{t.Note}\r\n默认 {t.Count} 张图片，单张 {t.W}×{t.H}，位置 ({t.X},{t.Y})";
        _alpha.Enabled = t.SupportsAlpha && !t.ForceAlpha;
        _alpha.Checked = t.ForceAlpha || t.SupportsAlpha;
        if (!t.SupportsAlpha) _alpha.Checked = false;
    }
}
