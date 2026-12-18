namespace WatchFaceStudio.Model;

/// <summary>新增图层可选的全部元素类型（语义与图片数来自 173 个官方表盘的实测表）。</summary>
public sealed record LayerTypeInfo(
    byte BaseType,
    string Name,
    int Count,
    int W,
    int H,
    int X,
    int Y,
    bool SupportsAlpha,
    bool ForceAlpha,
    string Note)
{
    public string Hex => $"0x{BaseType:X2}";
    public override string ToString()
        => $"{Hex}  {Name}    {Count}张  {W}×{H} @{X},{Y}";
}

public static class LayerCatalog
{
    public static readonly IReadOnlyList<LayerTypeInfo> All = new List<LayerTypeInfo>
    {
        new(0x01, "预览图", 1, 280, 280, 0, 0, false, false, "系统首层；280×280，建议只保留一个"),
        new(0x02, "背景", 1, 466, 466, 0, 0, false, false, "全屏背景 466×466"),
        new(0x03, "时针", 1, 24, 180, 233, 233, true, true, "支点默认底部，图片高≤240 px"),
        new(0x04, "分针", 1, 18, 220, 233, 233, true, true, "支点默认底部，图片高≤240 px"),
        new(0x05, "秒针", 1, 10, 240, 233, 233, true, true, "支点默认底部，图片高≤240 px"),
        new(0x07, "月份", 10, 34, 50, 150, 340, true, false, "10 张数字，或 12 张整月名"),
        new(0x08, "日期", 10, 34, 50, 250, 340, true, false, "两位数字，按 x+i*w 排版"),
        new(0x09, "小时", 10, 100, 140, 30, 150, true, false, "两位数字，按 x+i*w 排版"),
        new(0x0A, "分钟", 10, 100, 140, 236, 150, true, false, "两位数字，按 x+i*w 排版"),
        new(0x0B, "秒钟", 10, 34, 50, 340, 400, true, false, "两位数字"),
        new(0x0C, "上午/下午", 2, 70, 36, 340, 340, true, false, "2 张整图：AM / PM"),
        new(0x0D, "星期", 7, 56, 40, 140, 400, true, false, "7 张：SUN..SAT，元素位置即图片位置"),
        new(0x0E, "步数", 10, 34, 50, 40, 380, true, false, "数字组"),
        new(0x0F, "心率", 10, 34, 50, 100, 380, true, false, "数字组（也有表盘用 11 张）"),
        new(0x10, "卡路里", 10, 34, 50, 160, 380, true, false, "数字组"),
        new(0x11, "距离", 11, 34, 50, 220, 380, true, false, "11 张≈数字+小数点"),
        new(0x12, "年份", 10, 34, 50, 280, 380, true, false, "数字组"),
        new(0x16, "动态组件", 1, 100, 100, 183, 183, true, false, "整块动画/星球等，1 张"),
        new(0x17, "组件 0x17", 2, 100, 100, 183, 183, true, false, "官方表盘出现过的双图组件"),
        new(0x18, "电量", 6, 56, 56, 390, 50, true, false, "6 档整图，不是百分比数字"),
        new(0x19, "天气图标", 12, 56, 56, 205, 205, true, false,
            "12 张顺序=OTHER/SUNNY/CLOUDY/OVERCAST/RAINY/THUNDER/THUNDERSHOWER/HIGH_WINDY/SNOWY/FOGGY/SAND_STORM/HAZE"),
        new(0x1A, "温度", 12, 34, 50, 100, 300, true, false, "0-9 数字 + 第10张° + 第11张负号"),
        new(0x1E, "环状仪表", 11, 100, 100, 183, 183, true, false, "11 档整图"),
        new(0x20, "条状仪表", 11, 100, 100, 183, 183, true, false, "11 档整图"),
        new(0x21, "仪表动画", 11, 100, 100, 183, 183, true, false, "11 档整图"),
        new(0x2D, "控件标记", 0, 48, 48, 209, 209, false, false, "不渲染，仅携带参数"),
    };

    public static LayerTypeInfo? Find(byte baseType) => All.FirstOrDefault(t => t.BaseType == baseType);
}
