using System.Buffers.Binary;
using System.Text.Json;

namespace WatchFaceStudio.Weather;

public sealed record WeatherDay(DateTime Date, int MaxC, int MinC, int Code, int WindKmh, int Humidity, int Uv, int PrecipMm);

public sealed class WeatherNow
{
    public DateTime Time = DateTime.Now;
    public int TempC;
    public int Code;
    public int WindKmh;
    public int Humidity;
    public int VisibilityKm;
    public int Uv;
    public int PrecipMm;
    public List<WeatherDay> Days = new();
    public string City = "";
    public double Latitude, Longitude;

    public string Description => WeatherService.Describe(Code);
}

public static class WeatherService
{
    // BleWeather 常量（来自 APK dexdump）
    public const int SUNNY = 1, CLOUDY = 2, OVERCAST = 3, RAINY = 4, THUNDER = 5,
        THUNDERSHOWER = 6, HIGH_WINDY = 7, SNOWY = 8, FOGGY = 9, SAND_STORM = 10, HAZE = 11, OTHER = 0;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static int FromWmo(int wmo) => wmo switch
    {
        0 => SUNNY,
        1 or 2 => CLOUDY,
        3 => OVERCAST,
        45 or 48 => FOGGY,
        51 or 53 or 55 or 56 or 57 => RAINY,
        61 or 63 or 65 or 66 or 67 => RAINY,
        71 or 73 or 75 or 77 => SNOWY,
        80 or 81 or 82 => RAINY,
        85 or 86 => SNOWY,
        95 => THUNDER,
        96 or 99 => THUNDERSHOWER,
        _ => OTHER
    };

    public static string Describe(int code) => code switch
    {
        SUNNY => "晴",
        CLOUDY => "多云",
        OVERCAST => "阴",
        RAINY => "雨",
        THUNDER => "雷阵雨",
        THUNDERSHOWER => "雷雨",
        HIGH_WINDY => "大风",
        SNOWY => "雪",
        FOGGY => "雾",
        SAND_STORM => "沙尘",
        HAZE => "霾",
        _ => "未知"
    };

    public static async Task<(double lat, double lon, string name)> GeocodeAsync(string city, CancellationToken ct = default)
    {
        var url = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=zh&format=json&name=" +
                  Uri.EscapeDataString(city);
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            throw new InvalidOperationException($"找不到城市：{city}");
        var r = results[0];
        string name = r.TryGetProperty("name", out var n) ? n.GetString() ?? city : city;
        return (r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble(), name);
    }

    public static async Task<WeatherNow> FetchAsync(string city, CancellationToken ct = default)
    {
        var (lat, lon, name) = await GeocodeAsync(city, ct);
        return await FetchAsync(lat, lon, name, ct);
    }

    public static async Task<WeatherNow> FetchAsync(double lat, double lon, string city, CancellationToken ct = default)
    {
        var url = $"https://api.open-meteo.com/v1/forecast?latitude={lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                  $"&longitude={lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                  "&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m,visibility" +
                  "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_sum,uv_index_max,wind_speed_10m_max" +
                  "&timezone=auto&forecast_days=4";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
        var root = doc.RootElement;
        var now = new WeatherNow
        {
            City = city, Latitude = lat, Longitude = lon,
            Time = DateTime.Now
        };
        if (root.TryGetProperty("current", out var cur))
        {
            now.TempC = (int)Math.Round(GetDouble(cur, "temperature_2m"));
            now.Humidity = (int)Math.Round(GetDouble(cur, "relative_humidity_2m"));
            now.Code = FromWmo((int)Math.Round(GetDouble(cur, "weather_code")));
            now.WindKmh = (int)Math.Round(GetDouble(cur, "wind_speed_10m"));
            now.VisibilityKm = (int)Math.Round(GetDouble(cur, "visibility") / 1000.0);
        }
        if (root.TryGetProperty("daily", out var daily))
        {
            var times = daily.GetProperty("time");
            var codes = daily.GetProperty("weather_code");
            var maxs = daily.GetProperty("temperature_2m_max");
            var mins = daily.GetProperty("temperature_2m_min");
            var prec = daily.GetProperty("precipitation_sum");
            var uvs = daily.GetProperty("uv_index_max");
            var winds = daily.GetProperty("wind_speed_10m_max");
            int n = Math.Min(3, times.GetArrayLength());
            for (int i = 0; i < n; i++)
            {
                var date = DateTime.TryParse(times[i].GetString(), out var d) ? d : DateTime.Today.AddDays(i);
                now.Days.Add(new WeatherDay(date,
                    (int)Math.Round(maxs[i].GetDouble()),
                    (int)Math.Round(mins[i].GetDouble()),
                    FromWmo(codes[i].GetInt32()),
                    (int)Math.Round(winds[i].GetDouble()),
                    now.Humidity,
                    (int)Math.Round(uvs[i].GetDouble()),
                    (int)Math.Round(prec[i].GetDouble())));
            }
            if (now.Days.Count > 0) now.Uv = now.Days[0].Uv;
        }
        return now;
    }

    private static double GetDouble(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    public static byte[] BuildRealtimePayload(WeatherNow w)
    {
        var time = w.Time == default ? DateTime.Now : w.Time;
        var p = new byte[16];
        WriteTime(p.AsSpan(0), time);
        p[6] = ClampI8(w.TempC);
        p[7] = 0;
        p[8] = 0;
        p[9] = ClampI8(w.Code);
        p[10] = ClampI8(w.WindKmh);
        p[11] = ClampI8(w.Humidity);
        p[12] = ClampI8(w.VisibilityKm);
        p[13] = ClampI8(w.Uv);
        BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(14), (short)Math.Clamp(w.PrecipMm, 0, 32767));
        return p;
    }

    public static byte[] BuildForecastPayload(WeatherNow w)
    {
        var time = w.Time == default ? DateTime.Now : w.Time;
        var p = new byte[36];
        WriteTime(p.AsSpan(0), time);
        for (int i = 0; i < 3; i++)
        {
            var d = i < w.Days.Count ? w.Days[i] : new WeatherDay(time.Date.AddDays(i), 0, 0, OTHER, 0, 0, 0, 0);
            int off = 6 + i * 10;
            p[off] = 0;
            p[off + 1] = ClampI8(d.MaxC);
            p[off + 2] = ClampI8(d.MinC);
            p[off + 3] = ClampI8(d.Code);
            p[off + 4] = ClampI8(d.WindKmh);
            p[off + 5] = ClampI8(d.Humidity);
            p[off + 6] = 0;
            p[off + 7] = ClampI8(d.Uv);
            BinaryPrimitives.WriteInt16LittleEndian(p.AsSpan(off + 8), (short)Math.Clamp(d.PrecipMm, 0, 32767));
        }
        return p;
    }

    public static void WriteTime(Span<byte> dst, DateTime t)
    {
        dst[0] = (byte)(t.Year - 2000);
        dst[1] = (byte)t.Month;
        dst[2] = (byte)t.Day;
        dst[3] = (byte)t.Hour;
        dst[4] = (byte)t.Minute;
        dst[5] = (byte)t.Second;
    }

    private static byte ClampI8(int v) => (byte)(sbyte)Math.Clamp(v, -128, 127);
}
