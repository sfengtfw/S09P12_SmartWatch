using System.Text;
using System.Text.Json;

namespace WatchFaceStudio.Services;

/// "服务器查不到" 与 "服务器没有包" 是两件事, 必须分开:
/// 前者抛 ApiException, 后者返回 null。上层据此给不同文案, 不能合并成一句误导提示。
/// 响应结构异常(缺 data 键 / 字段类型不对)同样属于"查询失败": 缺字段 ≠ 服务器说"没有包"。
public sealed class ApiException : Exception
{
    public ApiException(string msg) : base(msg) { }
}

public sealed record PackageInfo(string FileName, int FileSize, string FileUrl, string Version);

/// 厂商 HTTP 接口。两个接口语义相反, 别记混:
///   固件 /ble_firmware_version/latest      → version 传 "0" 才返回最新, data 是对象
///   UI   /ble_extra_pack_version/latest_ui → firmwareVersion 必须是设备上那串完整版本(精确匹配),
///                                            传 "0" 返回 data=[]; data 是数组, 官方只取第 0 项
/// BleInfo 请求头按 firmware_repair.py 已实测的形态发: 固件查询带 mac, UI 查询不带。
/// 30 秒超时由创建 HttpClient 的一方设置(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }),
/// 本类不自设; 只负责把"真超时"与"调用方取消"分开 —— 取消原样抛, 不包装成超时。
public sealed class ExtraPackageApi
{
    public const string DefaultServer = "https://ceshi.smawatch.cn/kotlinweb";
    private readonly HttpClient _http;
    private readonly string _server;

    public ExtraPackageApi(HttpClient http, string server = DefaultServer)
    {
        _http = http;
        _server = server.TrimEnd('/');
    }

    /// 与 firmware_repair.py 的 fetch_firmware 已实测请求一致: body 的 version 与
    /// BleInfo 的 bleVersion 都走"空则 0"口径(传 0 服务器才给最新), BleInfo 额外带 mac(去冒号大写)。
    public Task<PackageInfo?> GetFirmwareAsync(string bleName, string flag, string version,
        string mac, CancellationToken ct = default)
    {
        var ver = string.IsNullOrEmpty(version) ? "0" : version;
        var macText = mac.Replace(":", "").ToUpperInvariant();
        return PostAsync("/ble_firmware_version/latest", new Dictionary<string, string>
        {
            ["bleName"] = bleName, ["flag"] = flag, ["version"] = ver,
            ["androidVersion"] = "2.0.0", ["appPlatform"] = "0",
            ["macAddress"] = macText,
            ["projectId"] = "66", ["uiPackVersion"] = "0.0.0", ["valid"] = "0",
        }, bleName, flag, ver, macText, ParseFirmware, ct);
    }

    /// 与 firmware_repair.py 的 UI 查询已实测请求一致: BleInfo **不带 mac**,
    /// bleVersion 原样传完整版本串(服务器按版本精确匹配, 不能归一成 "0")。
    public Task<PackageInfo?> GetUiPackAsync(string bleName, string flag, string firmwareVersion,
        CancellationToken ct = default)
        => PostAsync("/ble_extra_pack_version/latest_ui", new Dictionary<string, string>
        {
            ["bleName"] = bleName, ["flag"] = flag, ["firmwareVersion"] = firmwareVersion, ["valid"] = "Y",
        }, bleName, flag, firmwareVersion, null, ParseUiPack, ct);

    async Task<PackageInfo?> PostAsync(string path, Dictionary<string, string> body,
        string bleName, string flag, string bleVersion, string? mac,
        Func<string, PackageInfo?> parse, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, _server + path);
        req.Content = new FormUrlEncodedContent(body);
        req.Headers.TryAddWithoutValidation("accept-language", "zh");
        var bleInfo = new Dictionary<string, object?>
        {
            ["uid"] = "", ["bleName"] = bleName, ["flag"] = flag, ["pid"] = "66",
            ["bleVersion"] = bleVersion,
        };
        if (!string.IsNullOrEmpty(mac)) bleInfo["mac"] = mac;   // 只有固件查询带(Python 实测形态), UI 查询没有
        bleInfo["pVersion"] = "2.0.0";
        bleInfo["phoneOs"] = 0;
        req.Headers.TryAddWithoutValidation("BleInfo", JsonSerializer.Serialize(bleInfo));
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 未取消却抛取消异常 = 构造方设置的 HttpClient 超时; 调用方主动取消时过滤条件不成立,
            // 异常原样上抛, 不能被说成"接口超时"。
            throw new ApiException(DescribeError(new TaskCanceledException()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ApiException(DescribeError(ex));
        }
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new ApiException($"接口 HTTP {(int)resp.StatusCode}: {Trunc(text)}");
            return parse(text);
        }
    }

    /// 五类失败各一句人话: code!=0/非 JSON( ApiException ) / 超时 / DNS-连接 / HTTP 状态。
    /// 纯函数, 便于离线断言"查询失败"不会被说成"没有包"。
    public static string DescribeError(Exception ex) => ex switch
    {
        ApiException a => a.Message,
        TaskCanceledException => "接口超时（30 秒）：检查网络，或用 --server 指定其它服",
        HttpRequestException { InnerException: System.Net.Sockets.SocketException se }
            => $"域名解析/连接失败: {se.SocketErrorCode}",
        HttpRequestException h => $"连接失败: {h.Message}",
        _ => ex.Message,
    };

    /// data 缺失/类型不对归"查询失败"(ApiException); 只有 data:null(固件) 才是服务器说"没有包"。
    public static PackageInfo? ParseFirmware(string json)
    {
        using var doc = Read(json);
        var data = DataElement(doc, json);
        return data.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Object => ToInfo(data),
            _ => throw new ApiException($"固件接口的 data 应为对象或 null, 实得 {data.ValueKind}: " + Trunc(json)),
        };
    }

    /// 同 ParseFirmware: 只有 data:null / data:[] 才是"没有包", 缺 data 键是响应结构不对。
    public static PackageInfo? ParseUiPack(string json)
    {
        using var doc = Read(json);
        var data = DataElement(doc, json);
        return data.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.Array => data.GetArrayLength() > 0 ? ToInfo(data[0]) : null,
            _ => throw new ApiException($"UI 包接口的 data 应为数组或 null, 实得 {data.ValueKind}: " + Trunc(json)),
        };
    }

    /// 缺 data 键 = 服务器给的响应结构不对(查询失败), 不许当成"没有包"返回 null。
    static JsonElement DataElement(JsonDocument doc, string json) =>
        doc.RootElement.TryGetProperty("data", out var d)
            ? d
            : throw new ApiException("接口返回缺少 data 字段: " + Trunc(json));

    static JsonDocument Read(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { throw new ApiException("接口返回不是 JSON: " + Trunc(json)); }
        try
        {
            if (doc.RootElement.TryGetProperty("code", out var code) && !IsOkCode(code))
                throw new ApiException($"接口返回 code={code.GetRawText()}, mesg={Mesg(doc.RootElement)}");
        }
        catch
        {
            doc.Dispose();   // 抛异常时调用方的 using 还没接上, 自己释放
            throw;
        }
        return doc;
    }

    /// code 非数字也算响应异常(code 必须是数字 0 才算成功), 不许以 InvalidOperationException 逃逸。
    static bool IsOkCode(JsonElement code) =>
        code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var c) && c == 0;

    static string Mesg(JsonElement root)
    {
        if (!root.TryGetProperty("mesg", out var m)) return "";
        if (m.ValueKind == JsonValueKind.String) return m.GetString() ?? "";
        return m.GetRawText();   // mesg 不是字符串时保留原文, 别让 GetString 抛出去
    }

    /// 包对象的必填字段缺失、类型不对一律归 ApiException(查询失败):
    /// 悄悄降级成空文件名 / 0 字节会把坏响应当成"有包", 到下载才炸。
    static PackageInfo ToInfo(JsonElement e) => new(
        RequiredString(e, "fileName"),
        OptionalInt(e, "fileSize"),
        RequiredString(e, "fileUrl"),
        OptionalString(e, "version"));

    static string RequiredString(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v))
            throw new ApiException($"接口返回缺少字段 {name}");
        if (v.ValueKind != JsonValueKind.String)
            throw new ApiException($"接口返回字段 {name} 不是字符串: {v.GetRawText()}");
        return v.GetString() ?? "";
    }

    static int OptionalInt(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n))
            throw new ApiException($"接口返回字段 {name} 不是整数: {v.GetRawText()}");
        return n;
    }

    static string OptionalString(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        if (v.ValueKind != JsonValueKind.String)
            throw new ApiException($"接口返回字段 {name} 不是字符串: {v.GetRawText()}");
        return v.GetString() ?? "";
    }

    /// 下载到 dir, 返回最终路径。已存在且大小一致直接复用; 半途失败只留 .part, 不污染正式文件。
    /// 网络/HTTP 失败一律转 ApiException(取消仍原样抛), 让"只 catch ApiException"的 GUI 守卫不漏。
    public async Task<string> DownloadAsync(PackageInfo info, string dir,
        IProgress<long>? progress, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, info.FileName);
        if (File.Exists(target) && new FileInfo(target).Length == info.FileSize)
        {
            progress?.Report(info.FileSize);
            return target;
        }
        var tmp = target + ".part";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            HttpResponseMessage resp;
            try { resp = await _http.GetAsync(info.FileUrl, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ApiException(DescribeError(new TaskCanceledException()));
            }
            catch (HttpRequestException ex)
            {
                throw new ApiException(DescribeError(ex));
            }
            using (resp)
            {
                // 不用 EnsureSuccessStatusCode: 它抛的 HttpRequestException 会被 DescribeError
                // 说成"连接失败"; 这里直接给 HTTP 状态, 与 PostAsync 口径一致。
                if (!resp.IsSuccessStatusCode)
                    throw new ApiException($"下载 HTTP {(int)resp.StatusCode}: {Trunc(resp.ReasonPhrase ?? "")}");
                try { await resp.Content.CopyToAsync(fs, ct); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new ApiException(DescribeError(new TaskCanceledException()));
                }
                catch (HttpRequestException ex)
                {
                    throw new ApiException(DescribeError(ex));
                }
            }
        }
        if (new FileInfo(tmp).Length != info.FileSize)
            throw new ApiException($"下载大小不符: 得到 {new FileInfo(tmp).Length}, 期望 {info.FileSize}");
        File.Move(tmp, target, overwrite: true);
        progress?.Report(info.FileSize);
        return target;
    }

    static string Trunc(string s) => s.Length <= 200 ? s : s[..200] + "...";
}
