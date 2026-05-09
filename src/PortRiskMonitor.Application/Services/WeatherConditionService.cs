using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PortRiskMonitor.Application.Interfaces;
using PortRiskMonitor.Infrastructure.Data;
using PortRiskMonitor.Infrastructure.Entities;

namespace PortRiskMonitor.Application.Services;

public class WeatherConditionService : IWeatherConditionService
{

    // ── Klaipėda-specific operational thresholds ──────────────────────────────
    private const float MaxWindForCraneOps = 35f;  // knots — above this cranes halt
    private const float MaxWaveForOperations = 40f;  // dm (4.0m) — terminal closure

    // ── Score thresholds ──────────────────────────────────────────────────────
    public const float GreenMax = 33f;
    public const float YellowMax = 66f;

    // ── Open-Meteo API base URLs (no key required) ────────────────────────────
    private const string MarineApiUrl = "https://marine-api.open-meteo.com/v1/marine";
    private const string ForecastApiUrl = "https://api.open-meteo.com/v1/forecast";

    private readonly HttpClient _httpClient;
    private readonly IRiskScoreEngine _riskCalculator;
    private readonly AppDbContext _db;
    private readonly ILogger<WeatherConditionService> _logger;

    // Cached response to avoid hammering the API on every GetScoreValue() call
    // Cache expires every 10 minutes (weather changes slowly)
    private WeatherSnapshot? _cachedSnapshot;
    private DateTime _cacheExpiry = DateTime.MinValue;

    public WeatherConditionService(
        HttpClient httpClient,
        IRiskScoreEngine riskCalculator,
        AppDbContext db,
        ILogger<WeatherConditionService> logger)
    {
        _httpClient = httpClient;
        _riskCalculator = riskCalculator;
        _db = db;
        _logger = logger;
    }

    // ── IIndicatorScore<float> implementation ─────────────────────────────────

    public float GetScoreValue()
    {
        var snapshot = GetCachedSnapshot();
        return CalculateScore(snapshot);
    }

    public string FormatScore(float score)
    {
        var level = _riskCalculator.Evaluate(score, GreenMax, YellowMax);
        var snapshot = GetCachedSnapshot();
        return $"Weather Risk: {score:F0}/100 ({level}) | " +
               $"Wind: {snapshot.WindSpeedKts}kt | " +
               $"Wave: {snapshot.WaveHeightDm / 10f:F1}m | " +
               $"{snapshot.Conditions}";
    }

    public ICollection<(DateTime Timestamp, float Score)> GetScores(
        DateTime? from = null,
        DateTime? to = null)
    {
        // TODO: Query KriReadings table filtered to Weather KRI definition ID
        // return _db.KriReadings
        //     .Where(r => r.KriDefinitionId == _indicator.Id
        //              && r.Timestamp >= (from ?? DateTime.UtcNow.AddDays(-30))
        //              && r.Timestamp <= (to ?? DateTime.UtcNow))
        //     .OrderBy(r => r.Timestamp)
        //     .Select(r => (r.Timestamp, (float)r.Value))
        //     .ToList();
        throw new NotImplementedException("TODO: wire up KRI definition ID");
    }

    // ── IWeatherConditionService implementation ───────────────────────────────

    public ushort GetWindSpeedKts() => GetCachedSnapshot().WindSpeedKts;
    public ushort GetWaveHeightDm() => GetCachedSnapshot().WaveHeightDm;
    public sbyte GetTemperatureC() => GetCachedSnapshot().TemperatureC;
    public byte GetHumidityPercent() => GetCachedSnapshot().HumidityPercent;
    public string GetConditions() => GetCachedSnapshot().Conditions;

    // ── Formula ───────────────────────────────────────────────────────────────

    private static float CalculateScore(WeatherSnapshot s)
    {
        // Wind component (50% weight)
        // 35 knots = crane operations suspended at Klaipėda port
        var windScore = Math.Min(s.WindSpeedKts / MaxWindForCraneOps * 100f, 100f);

        // Wave height component (30% weight)
        // 40dm (4.0m) = terminal closure threshold
        var waveScore = Math.Min(s.WaveHeightDm / MaxWaveForOperations * 100f, 100f);

        // Condition component (20% weight)
        // WMO weather codes mapped to operational risk
        var conditionScore = MapConditionToScore(s.Conditions);

        return windScore * 0.50f + waveScore * 0.30f + conditionScore * 0.20f;
    }

    private static float MapConditionToScore(string conditions) => conditions switch
    {
        // 100: Extreme / All operations suspended
        "thunderstorm" or "isolated-thunderstorms" or "thunderstorms" or "heavy-snow"
            => 100f,

        // 65: High / Crane operations slowed
        "heavy-rain" or "heavy-sleet"
            => 65f,

        // 55: Medium-High / Navigation restricted (Visibility focus)
        "fog"
            => 55f,

        // 30: Medium / Minor slowdowns
        "rain" or "sleet" or "snow" or "light-rain" or "light-sleet" or "light-snow"
            => 30f,

        // 5: Low / Minimal impact
        "cloudy" or "overcast" or "cloudy-with-sunny-intervals" or "partly-cloudy" or "isolated-clouds"
            => 5f,

        // 0: Negligible
        "clear" or _
            => 0f
    };

    // ── HTTP fetching with 10-minute cache ────────────────────────────────────
    private WeatherSnapshot GetCachedSnapshot()
    {
        if (_cachedSnapshot != null && DateTime.UtcNow < _cacheExpiry)
            return _cachedSnapshot;

        try
        {
            _cachedSnapshot = FetchFromApiAsync().GetAwaiter().GetResult();
            _cacheExpiry = DateTime.UtcNow.AddMinutes(10);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to fetch weather data from Open-Meteo. Using last cached value or mock fallback.");

            // Fall back to last cached value, or a safe mock if never fetched
            _cachedSnapshot ??= GetMockFallback();
        }

        return _cachedSnapshot;
    }

    private async Task<WeatherSnapshot> FetchFromApiAsync()
    {
        // ── Step 1: Marine API — wave height ─────────────────────────────────
        var marineUrl = $"{MarineApiUrl}" +
            $"?latitude={Latitude}&longitude={Longitude}" +
            $"&current=wave_height,wind_wave_height" +
            $"&timezone=Europe%2FVilnius";

        var marineJson = await _httpClient.GetStringAsync(marineUrl);
        var marineData = JsonSerializer.Deserialize<OpenMeteoMarineResponse>(
            marineJson, JsonOptions);

        // ── Step 2: Forecast API — wind, temperature, weather code ────────────
        var forecastUrl = $"{ForecastApiUrl}" +
            $"?latitude={Latitude}&longitude={Longitude}" +
            $"&current=wind_speed_10m,wind_gusts_10m,weather_code," +
            $"temperature_2m,relative_humidity_2m" +
            $"&wind_speed_unit=kn" +
            $"&timezone=Europe%2FVilnius";

        var forecastJson = await _httpClient.GetStringAsync(forecastUrl);
        var forecastData = JsonSerializer.Deserialize<OpenMeteoForecastResponse>(
            forecastJson, JsonOptions);

        if (marineData?.Current == null || forecastData?.Current == null)
            throw new InvalidOperationException("Open-Meteo returned null current data");

        return new WeatherSnapshot
        {
            WindSpeedKts = (ushort)Math.Round(forecastData.Current.WindSpeedKn),
            WindGustsKts = (ushort)Math.Round(forecastData.Current.WindGustsKn),
            WaveHeightDm = (ushort)Math.Round(marineData.Current.WaveHeightM * 10),
            TemperatureC = (sbyte)Math.Round(forecastData.Current.Temperature),
            HumidityPercent = (byte)forecastData.Current.Humidity,
            Conditions = MapWmoCode(forecastData.Current.WeatherCode),
            FetchedAt = DateTime.UtcNow
        };
    }

    // ── Mock fallback (used if API unavailable) ───────────────────────────────
    // Based on Klaipėda Baltic Sea seasonal averages
    /*
    private static WeatherSnapshot GetMockFallback()
    {
        var hour = DateTime.UtcNow.Hour;
        // Baltic Sea: avg wind 12-15 kts, wave 0.5-1.5m, mild conditions
        return new WeatherSnapshot
        {
            WindSpeedKts    = (ushort)(12 + Random.Shared.Next(-3, 8)),
            WindGustsKts    = (ushort)(18 + Random.Shared.Next(-2, 6)),
            WaveHeightDm    = (ushort)(8  + Random.Shared.Next(-3, 5)),
            TemperatureC    = (sbyte)(DateTime.UtcNow.Month is >= 5 and <= 9 ? 16 : 3),
            HumidityPercent = (byte)(75 + Random.Shared.Next(-10, 15)),
            Conditions      = "Cloudy",
            FetchedAt       = DateTime.UtcNow
        };
    }
	*/

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
}

// ── Internal data classes ─────────────────────────────────────────────────────

internal record WeatherSnapshot
{
    public ushort WindSpeedKts { get; init; }
    public ushort WindGustsKts { get; init; }
    public ushort WaveHeightDm { get; init; }
    public sbyte TemperatureC { get; init; }
    public byte HumidityPercent { get; init; }
    public string Conditions { get; init; } = "Clear";
    public DateTime FetchedAt { get; init; }
}

// ── Open-Meteo JSON response shapes ──────────────────────────────────────────
// Only map the fields we actually use

internal class OpenMeteoMarineResponse
{
    [JsonPropertyName("current")]
    public MarineCurrent? Current { get; set; }
}

internal class MarineCurrent
{
    [JsonPropertyName("wave_height")]
    public double WaveHeightM { get; set; }

    [JsonPropertyName("wind_wave_height")]
    public double WindWaveHeightM { get; set; }
}

internal class OpenMeteoForecastResponse
{
    [JsonPropertyName("current")]
    public ForecastCurrent? Current { get; set; }
}

internal class ForecastCurrent
{
    [JsonPropertyName("wind_speed_10m")]
    public double WindSpeedKn { get; set; }

    [JsonPropertyName("wind_gusts_10m")]
    public double WindGustsKn { get; set; }

    [JsonPropertyName("weather_code")]
    public int WeatherCode { get; set; }

    [JsonPropertyName("temperature_2m")]
    public double Temperature { get; set; }

    [JsonPropertyName("relative_humidity_2m")]
    public int Humidity { get; set; }
}
