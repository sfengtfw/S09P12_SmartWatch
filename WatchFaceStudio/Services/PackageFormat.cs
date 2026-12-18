using System.Text;
using System.Text.RegularExpressions;

namespace WatchFaceStudio.Services;

/// 官方包文件的头部校验。返回结果对象而不是抛异常, 便于自检直接断言正反例。
public static class PackageFormat
{
    /// 版本与打包时间**连写**时的完整切分: 三段版本号 + 定宽 8 位日期_6 位时间, 且必须吃满整串。
    /// 真正起拦截作用的是"定宽第二组 + `$` 锚定"(不是 `\d+?` 本身); 因此这里**不做**
    /// "只取前导数字与点"的退化兜底 —— 那会把连写切成 0.0.220260130 这种假版本。
    public static readonly Regex UiVersion =
        new(@"^(\d+\.\d+\.\d+?)(\d{8}_\d{6})$", RegexOptions.Compiled);

    /// .ufw 校验: 头两字节必须是 5A 5A。
    /// tail **必须是文件末 64 字节** —— 实现只在这段里找 `JLUFW` 标记且在 tail 内任意位置
    /// 命中即通过(不比较它在 tail 中的偏移); 若调用方误传文件开头, 等于没校验尾部。
    public static UfwCheck CheckUfw(byte[] head, byte[] tail, long size)
    {
        if (head.Length < 2 || head[0] != 0x5A || head[1] != 0x5A)
        {
            var got = head.Length >= 2 ? $"{head[0]:X2} {head[1]:X2}" : head.Length == 1 ? $"{head[0]:X2}" : "空";
            return new UfwCheck(false, $"不是 .ufw: 头两字节 {got}，应为 5A 5A", size);
        }
        if (Encoding.ASCII.GetString(tail).IndexOf("JLUFW", StringComparison.Ordinal) < 0)
            return new UfwCheck(false, "尾部没有 JLUFW 标记, 包可能被截断", size);
        return new UfwCheck(true, "", size);
    }

    /// UI 包布局(真机包实测): 'U''I'\0 + 机型串\0 + 填充 + 0x13 处版本与打包时间**连写**。
    /// 注意: **Ok 只代表头两字节是 "UI"**, 不代表机型与设备兼容, 也不代表版本区可读
    /// (版本区不可读时 Version/BuildStamp 为空但 Ok 仍为 true)。
    /// 真正的安全门是 `Ok && UiModelMatchesDevice(Model, 设备固件标识)`。
    public static UiPackCheck CheckUiPack(byte[] head, long size)
    {
        if (head.Length < 2 || head[0] != (byte)'U' || head[1] != (byte)'I')
        {
            var got = head.Length >= 2 ? $"{head[0]:X2}{head[1]:X2}" : head.Length == 1 ? $"{head[0]:X2}" : "空";
            return new UiPackCheck(false, "", "", "", $"不是 UI 包: 头两字节 {got}, 应为 5549(\"UI\")", size);
        }

        // 机型串从下标 3 开始(**'U''I'\0' 之后**), 所以找机型串的 NUL 终止符必须从 3 起:
        // 真包 head[2] 本身就是那个分隔 0, 从 2 起找会得到 end=2 与长度 -1 而抛异常。
        int end = head.Length > 3 ? Array.IndexOf(head, (byte)0, 3) : -1;
        var model = head.Length <= 3
            ? ""
            : Encoding.ASCII.GetString(head, 3, (end < 0 ? head.Length : end) - 3);
        var sb = new StringBuilder();
        for (int i = 0x13; i < Math.Min(0x30, head.Length); i++)
            if (head[i] >= 0x20 && head[i] < 0x7f) sb.Append((char)head[i]);
        var runs = sb.ToString();
        string version = "", stamp = "";
        var m = UiVersion.Match(runs);
        if (m.Success) { version = m.Groups[1].Value; stamp = m.Groups[2].Value; }
        // 匹配不上就留空(Ok 仍为 true): 头部确实是 UI 包, 但版本区不可读 ——
        // 例如只读到 32 字节头时这里是 "0.0.220260130", 没有 _HHMMSS 就不许编出版本号。
        return new UiPackCheck(true, model, version, stamp, "", size);
    }

    /// 包内机型串与设备标识按 '_' 边界匹配(实测 "S09_V2" ⊂ "AC05W_C035_S09_V2")。
    /// 不能直接 EndsWith(packModel): "AC05W_C035_XS09_V2" 也以 "S09_V2" 结尾, 会被误放行。
    public static bool UiModelMatchesDevice(string packModel, string deviceFirmwareFlag) =>
        !string.IsNullOrEmpty(packModel)
        && (deviceFirmwareFlag == packModel
            || deviceFirmwareFlag.EndsWith("_" + packModel, StringComparison.Ordinal));

    public readonly record struct UfwCheck(bool Ok, string Error, long Size);
    public readonly record struct UiPackCheck(bool Ok, string Model, string Version,
        string BuildStamp, string Error, long Size);
}
