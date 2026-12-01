using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using PaperWeatherWidget.Models;

namespace PaperWeatherWidget.Services
{
    public sealed class WeatherFetchResult
    {
        public bool Success { get; set; }
        public WeatherSnapshot Snapshot { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// Native C# weather engine:
    /// - Primary: Open-Meteo (GZip-only to avoid .NET 4.8 zlib-deflate bug, lean 48h hourly + 14d daily payload).
    /// - Fallback: wttr.in (with full per-day weatherCode, 3-hourly forecast slots, WindGustKmph, and near-term rain).
    /// - Respects Windows system proxy policy, rejects redirects, enforces strict response byte/time limits, and sanitizes parsed metrics.
    /// </summary>
    public sealed class WeatherService
    {
        public const int MaxResponseBytes = 2 * 1024 * 1024;
        public const int MaxDiskSnapshotBytes = 512 * 1024;
        private const int RequestTimeoutMs = 10000;
        private const int TotalRequestDeadlineMs = 16000;
        private const int SnapshotStaleHours = 24;
        private const int RawCacheMaxAgeMinutes = 25;
        private const int MaxHourlyItems = 256;
        private const int MaxDailyItems = 30;

        private const string OpenMeteoCurrentFields =
            "temperature_2m,relative_humidity_2m,apparent_temperature,is_day,precipitation,rain,showers,weather_code,cloud_cover,surface_pressure,wind_speed_10m,wind_gusts_10m";
        private const string OpenMeteoHourlyFields =
            "temperature_2m,relative_humidity_2m,apparent_temperature,precipitation_probability,precipitation,rain,showers,weather_code,cloud_cover,surface_pressure,wind_speed_10m,wind_gusts_10m,is_day";
        private const string OpenMeteoDailyFields =
            "weather_code,temperature_2m_max,temperature_2m_min,apparent_temperature_max,apparent_temperature_min,precipitation_sum,precipitation_probability_max,wind_speed_10m_max,wind_gusts_10m_max";

        private readonly object cacheLock = new object();
        private readonly object requestLock = new object();
        private RawForecastBundle cachedBundle;
        private HttpWebRequest activeRequest;
        private int activeRequestGeneration;
        private string activeRequestLocationKey;
        private bool activeRequestRunning;

        static WeatherService()
        {
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
                ServicePointManager.DefaultConnectionLimit = 4;
            }
            catch
            {
            }
        }

        public static List<ForecastSlotDefinition> GetAllSlots()
        {
            var list = new List<ForecastSlotDefinition>(19);
            for (var d = 0; d < 14; d++)
            {
                list.Add(new ForecastSlotDefinition { Key = "Day" + d.ToString(CultureInfo.InvariantCulture), IsDaySlot = true, Offset = d });
            }
            var hours = new[] { 1, 3, 6, 12, 24 };
            for (var i = 0; i < hours.Length; i++)
            {
                list.Add(new ForecastSlotDefinition { Key = "Hour+" + hours[i].ToString(CultureInfo.InvariantCulture) + "h", IsDaySlot = false, Offset = hours[i] });
            }
            return list;
        }

        public WeatherSnapshot TryProjectFromMemoryCache(DistrictItem district, string slotKey)
        {
            if (district == null) { return null; }
            RawForecastBundle bundle;
            lock (cacheLock)
            {
                bundle = cachedBundle;
            }
            if (bundle == null
                || !String.Equals(bundle.LocationKey, district.LocationKey, StringComparison.OrdinalIgnoreCase)
                || (DateTime.UtcNow - bundle.FetchedAtUtc).TotalMinutes > RawCacheMaxAgeMinutes)
            {
                return null;
            }
            return ProjectBundle(bundle, district, slotKey, false);
        }

        public WeatherSnapshot TryLoadDiskSnapshot(DistrictItem district, string slotKey)
        {
            if (district == null) { return null; }
            try
            {
                var path = SettingsService.GetSnapshotPath();
                var text = SettingsService.TryReadBoundedText(path, MaxDiskSnapshotBytes);
                if (String.IsNullOrWhiteSpace(text)) { return null; }

                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = MaxDiskSnapshotBytes;
                serializer.RecursionLimit = 32;
                var env = serializer.DeserializeObject(text) as Dictionary<string, object>;
                if (env == null) { return null; }
                if ((GetInt(env, "schema") ?? 0) != 1) { return null; }

                var locationKey = GetString(env, "locationKey");
                if (!String.Equals(locationKey, district.LocationKey, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                DateTime savedAtUtc;
                if (!DateTime.TryParse(GetString(env, "savedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out savedAtUtc))
                {
                    return null;
                }
                savedAtUtc = savedAtUtc.ToUniversalTime();

                var payload = GetDict(env, "payload");
                if (payload == null || !String.Equals(GetString(payload, "status"), "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var snap = new WeatherSnapshot
                {
                    LocationKey = locationKey,
                    LocationLabelZh = LocalizationService.FormatFullLocation("zh", district),
                    LocationLabelEn = LocalizationService.FormatFullLocation("en", district),
                    ShortLocationZh = LocalizationService.FormatShortLocation("zh", district),
                    ShortLocationEn = LocalizationService.FormatShortLocation("en", district),
                    Source = NonEmpty(GetString(env, "source"), GetString(payload, "source")),
                    SlotKey = NonEmpty(GetString(payload, "slot_key"), slotKey ?? "Day0"),
                    FetchedAtUtc = savedAtUtc,
                    FromCache = true,
                    IsStale = (DateTime.UtcNow - savedAtUtc).TotalHours >= SnapshotStaleHours,
                    WeatherCode = GetInt(payload, "weather_code"),
                    IsDay = GetInt(payload, "is_day"),
                    RawConditionFallback = GetString(payload, "condition"),
                    Temperature = SanitizeTemperature(GetDouble(payload, "temp")),
                    FeelsLike = SanitizeTemperature(GetDouble(payload, "feels_like")),
                    TempMax = SanitizeTemperature(GetDouble(payload, "temp_max")),
                    TempMin = SanitizeTemperature(GetDouble(payload, "temp_min")),
                    RainNow = SanitizeNonNegative(GetDouble(payload, "rain"), 2000.0),
                    TodayRain = SanitizeNonNegative(GetDouble(payload, "today_rain"), 5000.0),
                    RainProbability = SanitizeNonNegative(GetDouble(payload, "rain_probability"), 100.0),
                    Humidity = SanitizeNonNegative(GetDouble(payload, "humidity"), 100.0),
                    Cloud = SanitizeNonNegative(GetDouble(payload, "cloud"), 100.0),
                    Pressure = SanitizeNonNegative(GetDouble(payload, "pressure"), 1200.0),
                    Wind = SanitizeNonNegative(GetDouble(payload, "wind"), 500.0),
                    Gust = SanitizeNonNegative(GetDouble(payload, "gust"), 600.0),
                    NearTermKey = InferNearTermKey(GetString(payload, "near_term_key"), GetString(payload, "near_term"))
                };

                var dailyArr = GetArray(payload, "daily_preview");
                var dailyCap = Math.Min(dailyArr.Length, MaxDailyItems);
                for (var i = 0; i < dailyCap; i++)
                {
                    var dDict = dailyArr[i] as Dictionary<string, object>;
                    if (dDict == null) { continue; }
                    DateTime dt;
                    if (!DateTime.TryParse(GetString(dDict, "date"), CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                    {
                        dt = DateTime.Today.AddDays(i);
                    }
                    snap.DailyForecast.Add(new DailyForecastItem
                    {
                        Date = dt,
                        WeatherCode = GetInt(dDict, "code"),
                        TempMax = SanitizeTemperature(GetDouble(dDict, "max")),
                        TempMin = SanitizeTemperature(GetDouble(dDict, "min")),
                        PrecipProbMax = GetInt(dDict, "prob"),
                        SlotKey = "Day" + i.ToString(CultureInfo.InvariantCulture)
                    });
                }

                return snap;
            }
            catch
            {
                return null;
            }
        }

        public void CancelActiveRequest()
        {
            HttpWebRequest reqToAbort;
            lock (requestLock)
            {
                activeRequestGeneration++;
                reqToAbort = activeRequest;
                activeRequest = null;
                activeRequestRunning = false;
                activeRequestLocationKey = null;
            }
            AbortQuietly(reqToAbort);
        }

        public void FetchWeatherAsync(DistrictItem district, string slotKey, bool forceNetwork, bool useFixture, Action<WeatherFetchResult> onCompleted)
        {
            FetchWeatherAsync(district, slotKey, forceNetwork, useFixture, false, onCompleted);
        }

        public bool FetchWeatherAsync(DistrictItem district, string slotKey, bool forceNetwork, bool useFixture, bool isAutoRefresh, Action<WeatherFetchResult> onCompleted)
        {
            if (district == null)
            {
                district = RegionCatalogService.CreateDefaultFallback();
            }
            var locKey = district.LocationKey ?? String.Empty;
            int myGeneration;
            HttpWebRequest prevRequest = null;

            lock (requestLock)
            {
                // Avoid stacking duplicate background fetches when an auto-refresh for the same location is already in flight.
                if (isAutoRefresh && activeRequestRunning && String.Equals(activeRequestLocationKey, locKey, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                myGeneration = ++activeRequestGeneration;
                prevRequest = activeRequest;
                activeRequest = null;
                activeRequestLocationKey = locKey;
                activeRequestRunning = true;
            }

            AbortQuietly(prevRequest);

            ThreadPool.QueueUserWorkItem(delegate
            {
                WeatherFetchResult result = null;
                try
                {
                    result = FetchWeatherSyncCore(district, slotKey, forceNetwork, useFixture, myGeneration);
                }
                catch (Exception ex)
                {
                    result = new WeatherFetchResult { Success = false, ErrorMessage = ex.Message };
                }
                finally
                {
                    lock (requestLock)
                    {
                        if (activeRequestGeneration == myGeneration)
                        {
                            activeRequest = null;
                            activeRequestRunning = false;
                        }
                    }
                }

                if (onCompleted != null && !IsGenerationStale(myGeneration))
                {
                    onCompleted(result);
                }
            });
            return true;
        }

        public WeatherFetchResult FetchWeatherSync(DistrictItem district, string slotKey, bool forceNetwork, bool useFixture)
        {
            return FetchWeatherSyncCore(district, slotKey, forceNetwork, useFixture, 0);
        }

        private WeatherFetchResult FetchWeatherSyncCore(DistrictItem district, string slotKey, bool forceNetwork, bool useFixture, int generation)
        {
            if (district == null)
            {
                district = RegionCatalogService.CreateDefaultFallback();
            }
            slotKey = SettingsService.NormalizeSlotKey(slotKey);

            if (useFixture)
            {
                var fixtureBundle = BuildFixtureBundle(district);
                lock (cacheLock) { cachedBundle = fixtureBundle; }
                return new WeatherFetchResult
                {
                    Success = true,
                    Snapshot = ProjectBundle(fixtureBundle, district, slotKey, false)
                };
            }

            if (!forceNetwork)
            {
                var mem = TryProjectFromMemoryCache(district, slotKey);
                if (mem != null)
                {
                    return new WeatherFetchResult { Success = true, Snapshot = mem };
                }
            }

            if (generation > 0 && IsGenerationStale(generation))
            {
                return new WeatherFetchResult { Success = false, ErrorMessage = "Cancelled" };
            }

            string openMeteoError = null;
            try
            {
                var url = BuildOpenMeteoUrl(district.Lat, district.Lon);
                var body = HttpGetString(url, generation);
                var bundle = ParseOpenMeteo(body, district);
                if (bundle != null)
                {
                    var snap = ProjectBundle(bundle, district, slotKey, false);
                    lock (cacheLock) { cachedBundle = bundle; }
                    if (generation > 0) { SaveDiskSnapshot(snap, district); }
                    return new WeatherFetchResult { Success = true, Snapshot = snap };
                }
            }
            catch (OperationCanceledException)
            {
                return new WeatherFetchResult { Success = false, ErrorMessage = "Cancelled" };
            }
            catch (Exception ex)
            {
                openMeteoError = ex.Message;
            }

            if (generation > 0 && IsGenerationStale(generation))
            {
                return new WeatherFetchResult { Success = false, ErrorMessage = "Cancelled" };
            }

            // Fallback: wttr.in
            try
            {
                var wttrUrl = String.Format(
                    CultureInfo.InvariantCulture,
                    "https://wttr.in/{0},{1}?format=j1",
                    district.Lat.ToString("0.######", CultureInfo.InvariantCulture),
                    district.Lon.ToString("0.######", CultureInfo.InvariantCulture));
                var body = HttpGetString(wttrUrl, generation);
                var bundle = ParseWttr(body, district);
                if (bundle != null)
                {
                    var snap = ProjectBundle(bundle, district, slotKey, false);
                    lock (cacheLock) { cachedBundle = bundle; }
                    if (generation > 0) { SaveDiskSnapshot(snap, district); }
                    return new WeatherFetchResult { Success = true, Snapshot = snap };
                }
            }
            catch (OperationCanceledException)
            {
                return new WeatherFetchResult { Success = false, ErrorMessage = "Cancelled" };
            }
            catch (Exception ex)
            {
                return new WeatherFetchResult
                {
                    Success = false,
                    ErrorMessage = NonEmpty(openMeteoError, ex.Message)
                };
            }

            return new WeatherFetchResult
            {
                Success = false,
                ErrorMessage = NonEmpty(openMeteoError, "Weather service unavailable")
            };
        }

        private static string BuildOpenMeteoUrl(double lat, double lon)
        {
            // Lean 48h hourly + 14d daily (~6 KB total, responds fast with full 5-14 day forecasts)
            return String.Format(
                CultureInfo.InvariantCulture,
                "https://api.open-meteo.com/v1/forecast?latitude={0}&longitude={1}&current={2}&hourly={3}&daily={4}&timezone=auto&forecast_days=14&forecast_hours=48&temperature_unit=celsius&wind_speed_unit=kmh&precipitation_unit=mm",
                lat.ToString("0.######", CultureInfo.InvariantCulture),
                lon.ToString("0.######", CultureInfo.InvariantCulture),
                OpenMeteoCurrentFields,
                OpenMeteoHourlyFields,
                OpenMeteoDailyFields);
        }

        public static bool IsApprovedWeatherUri(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) { return false; }
            if (!String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) { return false; }
            if (!String.IsNullOrEmpty(uri.UserInfo)) { return false; }
            if (!uri.IsDefaultPort) { return false; }
            var host = uri.Host ?? String.Empty;
            return String.Equals(host, "api.open-meteo.com", StringComparison.OrdinalIgnoreCase)
                || String.Equals(host, "wttr.in", StringComparison.OrdinalIgnoreCase);
        }

        public static HttpWebRequest CreateWeatherRequest(Uri uri, int timeoutMs)
        {
            if (!IsApprovedWeatherUri(uri))
            {
                throw new InvalidOperationException("Unapproved weather provider URI.");
            }
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "PaperWeatherWidget/4.2";
            // CRITICAL: Use GZip only — .NET Framework 4.8 DeflateStream fails on Open-Meteo zlib-deflate headers!
            req.AutomaticDecompression = DecompressionMethods.GZip;
            // Disallow redirects so requests never leave the approved HTTPS origin or downgrade to HTTP.
            req.AllowAutoRedirect = false;
            req.KeepAlive = false;
            // Honor Windows system proxy settings without silently bypassing them.
            return req;
        }

        public static string ReadBoundedUtf8(Stream stream, int maxBytes, int deadlineMs, Func<bool> shouldCancel)
        {
            if (stream == null) { throw new InvalidDataException("Empty weather response stream."); }
            if (maxBytes <= 0) { throw new ArgumentOutOfRangeException("maxBytes"); }
            if (deadlineMs <= 0) { throw new ArgumentOutOfRangeException("deadlineMs"); }

            var sw = Stopwatch.StartNew();
            var buffer = new byte[8192];
            using (var ms = new MemoryStream())
            {
                int total = 0;
                while (true)
                {
                    if (shouldCancel != null && shouldCancel())
                    {
                        throw new OperationCanceledException("Weather request cancelled.");
                    }
                    if (sw.ElapsedMilliseconds > deadlineMs)
                    {
                        throw new TimeoutException("Weather response exceeded total read deadline.");
                    }

                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0) { break; }

                    if (sw.ElapsedMilliseconds > deadlineMs)
                    {
                        throw new TimeoutException("Weather response exceeded total read deadline.");
                    }

                    total += read;
                    if (total > maxBytes)
                    {
                        throw new InvalidDataException("Weather response exceeded maximum allowed byte size.");
                    }
                    ms.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }

        public static string ExecuteValidatedRequest(HttpWebRequest req, int maxBytes, int deadlineMs, Func<bool> shouldCancel)
        {
            if (req == null) { throw new ArgumentNullException("req"); }
            if (req.AllowAutoRedirect)
            {
                throw new InvalidOperationException("Auto-redirect must be disabled on weather requests.");
            }

            var timedOut = 0;
            using (var deadlineTimer = new Timer(delegate
            {
                Interlocked.Exchange(ref timedOut, 1);
                AbortQuietly(req);
            }, null, deadlineMs, Timeout.Infinite))
            {
                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        var status = (int)resp.StatusCode;
                        if (status >= 300 && status < 400)
                        {
                            throw new InvalidOperationException("Weather provider redirect rejected (HTTP " + status.ToString(CultureInfo.InvariantCulture) + ").");
                        }
                        if (status < 200 || status >= 300)
                        {
                            throw new InvalidOperationException("Weather provider returned HTTP " + status.ToString(CultureInfo.InvariantCulture) + ".");
                        }
                        if (resp.ContentLength > maxBytes)
                        {
                            throw new InvalidDataException("Weather response Content-Length exceeded maximum allowed size.");
                        }
                        using (var stream = resp.GetResponseStream())
                        {
                            return ReadBoundedUtf8(stream, maxBytes, deadlineMs, shouldCancel);
                        }
                    }
                }
                catch (WebException)
                {
                    if (Interlocked.CompareExchange(ref timedOut, 0, 0) == 1)
                    {
                        throw new TimeoutException("Weather request exceeded total deadline.");
                    }
                    if (shouldCancel != null && shouldCancel())
                    {
                        throw new OperationCanceledException("Weather request cancelled.");
                    }
                    throw;
                }
            }
        }

        private string HttpGetString(string url, int generation)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                throw new InvalidOperationException("Invalid weather URI.");
            }
            var req = CreateWeatherRequest(uri, RequestTimeoutMs);
            if (generation > 0)
            {
                lock (requestLock)
                {
                    if (activeRequestGeneration != generation)
                    {
                        throw new OperationCanceledException("Weather request superseded.");
                    }
                    activeRequest = req;
                }
            }
            try
            {
                return ExecuteValidatedRequest(req, MaxResponseBytes, TotalRequestDeadlineMs, delegate
                {
                    return generation > 0 && IsGenerationStale(generation);
                });
            }
            finally
            {
                if (generation > 0)
                {
                    lock (requestLock)
                    {
                        if (ReferenceEquals(activeRequest, req))
                        {
                            activeRequest = null;
                        }
                    }
                }
            }
        }

        private bool IsGenerationStale(int generation)
        {
            lock (requestLock)
            {
                return activeRequestGeneration != generation;
            }
        }

        private static void AbortQuietly(HttpWebRequest req)
        {
            if (req == null) { return; }
            try { req.Abort(); } catch { }
        }

        public static RawForecastBundle ParseOpenMeteo(string jsonText, DistrictItem district)
        {
            if (String.IsNullOrWhiteSpace(jsonText) || jsonText.Length > MaxResponseBytes) { return null; }
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = MaxResponseBytes;
            serializer.RecursionLimit = 32;
            var root = serializer.DeserializeObject(jsonText) as Dictionary<string, object>;
            if (root == null) { return null; }

            var current = GetDict(root, "current");
            var hourly = GetDict(root, "hourly");
            var daily = GetDict(root, "daily");
            if (current == null && hourly == null) { return null; }

            var bundle = new RawForecastBundle
            {
                LocationKey = district.LocationKey,
                Source = "Open-Meteo",
                FetchedAtUtc = DateTime.UtcNow,
                BaseTimeLocal = DateTime.Now
            };

            if (current != null)
            {
                DateTime parsedBase;
                if (DateTime.TryParse(GetString(current, "time"), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedBase))
                {
                    bundle.BaseTimeLocal = BoundForecastReferenceTime(parsedBase, bundle.BaseTimeLocal);
                }
                bundle.Current = new HourlyForecastItem
                {
                    Time = bundle.BaseTimeLocal,
                    WeatherCode = GetInt(current, "weather_code"),
                    IsDay = GetInt(current, "is_day"),
                    Temp = SanitizeTemperature(GetDouble(current, "temperature_2m")),
                    FeelsLike = SanitizeTemperature(GetDouble(current, "apparent_temperature")),
                    RainNow = ComputeRainAmount(GetDouble(current, "precipitation"), GetDouble(current, "rain"), GetDouble(current, "showers")),
                    Humidity = SanitizeNonNegative(GetDouble(current, "relative_humidity_2m"), 100.0),
                    Cloud = SanitizeNonNegative(GetDouble(current, "cloud_cover"), 100.0),
                    Pressure = SanitizeNonNegative(GetDouble(current, "surface_pressure"), 1200.0),
                    Wind = SanitizeNonNegative(GetDouble(current, "wind_speed_10m"), 500.0),
                    Gust = SanitizeNonNegative(GetDouble(current, "wind_gusts_10m"), 600.0)
                };
            }

            if (hourly != null)
            {
                var times = GetArray(hourly, "time");
                var codes = GetArray(hourly, "weather_code");
                var isDays = GetArray(hourly, "is_day");
                var temps = GetArray(hourly, "temperature_2m");
                var feels = GetArray(hourly, "apparent_temperature");
                var precips = GetArray(hourly, "precipitation");
                var rains = GetArray(hourly, "rain");
                var showers = GetArray(hourly, "showers");
                var probs = GetArray(hourly, "precipitation_probability");
                var hums = GetArray(hourly, "relative_humidity_2m");
                var clouds = GetArray(hourly, "cloud_cover");
                var pressures = GetArray(hourly, "surface_pressure");
                var winds = GetArray(hourly, "wind_speed_10m");
                var gusts = GetArray(hourly, "wind_gusts_10m");

                var hourlyCap = Math.Min(times.Length, MaxHourlyItems);
                for (var i = 0; i < hourlyCap; i++)
                {
                    DateTime t;
                    var ts = times[i] == null ? String.Empty : Convert.ToString(times[i], CultureInfo.InvariantCulture);
                    if (!DateTime.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                    {
                        continue;
                    }
                    bundle.Hourly.Add(new HourlyForecastItem
                    {
                        Time = t,
                        WeatherCode = ArrInt(codes, i),
                        IsDay = ArrInt(isDays, i),
                        Temp = SanitizeTemperature(ArrDouble(temps, i)),
                        FeelsLike = SanitizeTemperature(ArrDouble(feels, i)),
                        RainNow = ComputeRainAmount(ArrDouble(precips, i), ArrDouble(rains, i), ArrDouble(showers, i)),
                        RainProbability = ArrInt(probs, i),
                        Humidity = SanitizeNonNegative(ArrDouble(hums, i), 100.0),
                        Cloud = SanitizeNonNegative(ArrDouble(clouds, i), 100.0),
                        Pressure = SanitizeNonNegative(ArrDouble(pressures, i), 1200.0),
                        Wind = SanitizeNonNegative(ArrDouble(winds, i), 500.0),
                        Gust = SanitizeNonNegative(ArrDouble(gusts, i), 600.0)
                    });
                }
            }

            if (daily != null)
            {
                var dates = GetArray(daily, "time");
                var codes = GetArray(daily, "weather_code");
                var maxs = GetArray(daily, "temperature_2m_max");
                var mins = GetArray(daily, "temperature_2m_min");
                var fMaxs = GetArray(daily, "apparent_temperature_max");
                var fMins = GetArray(daily, "apparent_temperature_min");
                var sums = GetArray(daily, "precipitation_sum");
                var probs = GetArray(daily, "precipitation_probability_max");
                var wMaxs = GetArray(daily, "wind_speed_10m_max");
                var gMaxs = GetArray(daily, "wind_gusts_10m_max");

                var dailyCap = Math.Min(dates.Length, MaxDailyItems);
                for (var i = 0; i < dailyCap; i++)
                {
                    DateTime d;
                    var ds = dates[i] == null ? String.Empty : Convert.ToString(dates[i], CultureInfo.InvariantCulture);
                    if (!DateTime.TryParse(ds, CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                    {
                        d = DateTime.Today.AddDays(i);
                    }
                    bundle.Daily.Add(new DailyForecastItem
                    {
                        Date = d,
                        WeatherCode = ArrInt(codes, i),
                        TempMax = SanitizeTemperature(ArrDouble(maxs, i)),
                        TempMin = SanitizeTemperature(ArrDouble(mins, i)),
                        FeelsMax = SanitizeTemperature(ArrDouble(fMaxs, i)),
                        FeelsMin = SanitizeTemperature(ArrDouble(fMins, i)),
                        PrecipSum = SanitizeNonNegative(ArrDouble(sums, i), 5000.0),
                        PrecipProbMax = ArrInt(probs, i),
                        WindMax = SanitizeNonNegative(ArrDouble(wMaxs, i), 500.0),
                        GustMax = SanitizeNonNegative(ArrDouble(gMaxs, i), 600.0),
                        SlotKey = "Day" + i.ToString(CultureInfo.InvariantCulture)
                    });
                }
            }

            bundle.NearTermKey = ComputeNearTermKey(bundle.Hourly, bundle.BaseTimeLocal);
            return bundle;
        }

        public static RawForecastBundle ParseWttr(string jsonText, DistrictItem district)
        {
            if (String.IsNullOrWhiteSpace(jsonText) || jsonText.Length > MaxResponseBytes) { return null; }
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = MaxResponseBytes;
            serializer.RecursionLimit = 32;
            var root = serializer.DeserializeObject(jsonText) as Dictionary<string, object>;
            if (root == null) { return null; }

            var ccArr = GetArray(root, "current_condition");
            if (ccArr.Length == 0) { return null; }
            var cur = ccArr[0] as Dictionary<string, object>;
            if (cur == null) { return null; }

            var now = DateTime.Now;
            var bundle = new RawForecastBundle
            {
                LocationKey = district.LocationKey,
                Source = "wttr.in",
                FetchedAtUtc = DateTime.UtcNow,
                BaseTimeLocal = now,
                NearTermKey = "unavailable"
            };

            var descArr = GetArray(cur, "weatherDesc");
            if (descArr.Length > 0)
            {
                var descDict = descArr[0] as Dictionary<string, object>;
                bundle.RawConditionFallback = GetString(descDict, "value");
            }

            var rainNow = SanitizeNonNegative(GetDouble(cur, "precipMM"), 2000.0) ?? 0.0;
            bundle.Current = new HourlyForecastItem
            {
                Time = now,
                WeatherCode = MapWttrCodeToWmo(GetInt(cur, "weatherCode")),
                IsDay = (now.Hour >= 6 && now.Hour < 19) ? 1 : 0,
                Temp = SanitizeTemperature(GetDouble(cur, "temp_C")),
                FeelsLike = SanitizeTemperature(GetDouble(cur, "FeelsLikeC")),
                RainNow = rainNow,
                Humidity = SanitizeNonNegative(GetDouble(cur, "humidity"), 100.0),
                Cloud = SanitizeNonNegative(GetDouble(cur, "cloudcover"), 100.0),
                Pressure = SanitizeNonNegative(GetDouble(cur, "pressure"), 1200.0),
                Wind = SanitizeNonNegative(GetDouble(cur, "windspeedKmph"), 500.0),
                Gust = SanitizeNonNegative(GetDouble(cur, "WindGustKmph"), 600.0)
            };

            var weatherDays = GetArray(root, "weather");
            var dayCap = Math.Min(weatherDays.Length, MaxDailyItems);
            for (var i = 0; i < dayCap; i++)
            {
                var dayDict = weatherDays[i] as Dictionary<string, object>;
                if (dayDict == null) { continue; }
                DateTime dt;
                if (!DateTime.TryParse(GetString(dayDict, "date"), CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                {
                    dt = DateTime.Today.AddDays(i);
                }

                double sumRain = 0.0;
                int maxProb = 0;
                double maxWind = 0.0;
                double maxGust = 0.0;
                int? middayCode = null;

                var hrs = GetArray(dayDict, "hourly");
                var hrCap = Math.Min(hrs.Length, 48);
                for (var h = 0; h < hrCap; h++)
                {
                    var hd = hrs[h] as Dictionary<string, object>;
                    if (hd == null) { continue; }
                    var hrPrecip = SanitizeNonNegative(GetDouble(hd, "precipMM"), 2000.0) ?? 0.0;
                    var hrProb = GetInt(hd, "chanceofrain") ?? 0;
                    var hrWind = SanitizeNonNegative(GetDouble(hd, "windspeedKmph"), 500.0);
                    var hrGust = SanitizeNonNegative(GetDouble(hd, "WindGustKmph"), 600.0);
                    var hrWmo = MapWttrCodeToWmo(GetInt(hd, "weatherCode"));
                    var timeRaw = GetInt(hd, "time") ?? (h * 300);
                    var hrClock = Math.Max(0, Math.Min(23, timeRaw / 100));

                    sumRain += hrPrecip;
                    if (hrProb > maxProb) { maxProb = hrProb; }
                    if (hrWind.HasValue && hrWind.Value > maxWind) { maxWind = hrWind.Value; }
                    if (hrGust.HasValue && hrGust.Value > maxGust) { maxGust = hrGust.Value; }
                    if (hrClock == 12 || (middayCode == null && h == hrCap / 2))
                    {
                        middayCode = hrWmo;
                    }

                    bundle.Hourly.Add(new HourlyForecastItem
                    {
                        Time = dt.Date.AddHours(hrClock),
                        WeatherCode = hrWmo,
                        IsDay = (hrClock >= 6 && hrClock < 19) ? 1 : 0,
                        Temp = SanitizeTemperature(GetDouble(hd, "tempC")),
                        FeelsLike = SanitizeTemperature(GetDouble(hd, "FeelsLikeC")),
                        RainNow = hrPrecip,
                        RainProbability = hrProb,
                        Humidity = SanitizeNonNegative(GetDouble(hd, "humidity"), 100.0),
                        Cloud = SanitizeNonNegative(GetDouble(hd, "cloudcover"), 100.0),
                        Pressure = SanitizeNonNegative(GetDouble(hd, "pressure"), 1200.0),
                        Wind = hrWind,
                        Gust = hrGust
                    });
                }

                bundle.Daily.Add(new DailyForecastItem
                {
                    Date = dt,
                    WeatherCode = middayCode ?? bundle.Current.WeatherCode,
                    TempMax = SanitizeTemperature(GetDouble(dayDict, "maxtempC")),
                    TempMin = SanitizeTemperature(GetDouble(dayDict, "mintempC")),
                    PrecipSum = SanitizeNonNegative(sumRain, 5000.0),
                    PrecipProbMax = maxProb,
                    WindMax = maxWind > 0 ? (double?)maxWind : null,
                    GustMax = maxGust > 0 ? (double?)maxGust : null,
                    SlotKey = "Day" + i.ToString(CultureInfo.InvariantCulture)
                });
            }

            // Fill missing current gust from nearest hourly slot if wttr current_condition omitted it
            if (!bundle.Current.Gust.HasValue && bundle.Hourly.Count > 0)
            {
                var nearest = FindNearestHourly(bundle.Hourly, now);
                if (nearest != null) { bundle.Current.Gust = nearest.Gust; }
            }
            bundle.NearTermKey = ComputeNearTermKey(bundle.Hourly, now);
            return bundle;
        }

        public static WeatherSnapshot ProjectBundle(RawForecastBundle bundle, DistrictItem district, string slotKey, bool fromCache)
        {
            slotKey = SettingsService.NormalizeSlotKey(slotKey);
            var isCurrent = String.Equals(slotKey, "Day0", StringComparison.OrdinalIgnoreCase);
            var targetTime = ResolveTargetTime(slotKey, bundle.BaseTimeLocal);
            DailyForecastItem dailyMatch = FindDailyForDate(bundle.Daily, targetTime.Date);

            HourlyForecastItem sample = null;
            if (isCurrent && bundle.Current != null)
            {
                sample = bundle.Current;
            }
            else if (bundle.Hourly.Count > 0)
            {
                var nearest = FindNearestHourly(bundle.Hourly, targetTime);
                if (nearest != null && Math.Abs((nearest.Time - targetTime).TotalHours) <= 12.0)
                {
                    sample = nearest;
                }
            }

            // For days beyond the 48h hourly horizon (Day2..Day13), project cleanly from DailyForecastItem!
            if (sample == null && dailyMatch != null)
            {
                double? midTemp = (dailyMatch.TempMax.HasValue && dailyMatch.TempMin.HasValue)
                    ? (double?)Math.Round((dailyMatch.TempMax.Value + dailyMatch.TempMin.Value) / 2.0, 1)
                    : (dailyMatch.TempMax ?? dailyMatch.TempMin);
                double? midFeels = (dailyMatch.FeelsMax.HasValue && dailyMatch.FeelsMin.HasValue)
                    ? (double?)Math.Round((dailyMatch.FeelsMax.Value + dailyMatch.FeelsMin.Value) / 2.0, 1)
                    : midTemp;
                sample = new HourlyForecastItem
                {
                    Time = targetTime,
                    WeatherCode = dailyMatch.WeatherCode,
                    IsDay = 1,
                    Temp = midTemp,
                    FeelsLike = midFeels,
                    RainNow = dailyMatch.PrecipSum,
                    RainProbability = dailyMatch.PrecipProbMax,
                    Wind = dailyMatch.WindMax,
                    Gust = dailyMatch.GustMax
                };
            }
            if (sample == null)
            {
                sample = bundle.Current ?? new HourlyForecastItem();
            }

            double? rainProb = sample.RainProbability.HasValue
                ? (double?)sample.RainProbability.Value
                : (dailyMatch != null && dailyMatch.PrecipProbMax.HasValue ? (double?)dailyMatch.PrecipProbMax.Value : 0.0);

            if (isCurrent && dailyMatch != null && dailyMatch.PrecipProbMax.HasValue)
            {
                rainProb = dailyMatch.PrecipProbMax.Value;
            }

            var snap = new WeatherSnapshot
            {
                LocationKey = district.LocationKey,
                LocationLabelZh = LocalizationService.FormatFullLocation("zh", district),
                LocationLabelEn = LocalizationService.FormatFullLocation("en", district),
                ShortLocationZh = LocalizationService.FormatShortLocation("zh", district),
                ShortLocationEn = LocalizationService.FormatShortLocation("en", district),
                Source = bundle.Source,
                SlotKey = slotKey,
                FetchedAtUtc = bundle.FetchedAtUtc,
                FromCache = fromCache,
                IsStale = false,
                WeatherCode = sample.WeatherCode,
                IsDay = sample.IsDay,
                RawConditionFallback = bundle.RawConditionFallback,
                Temperature = sample.Temp,
                FeelsLike = sample.FeelsLike,
                TempMax = dailyMatch != null ? dailyMatch.TempMax : null,
                TempMin = dailyMatch != null ? dailyMatch.TempMin : null,
                RainNow = sample.RainNow ?? 0.0,
                TodayRain = dailyMatch != null && dailyMatch.PrecipSum.HasValue ? dailyMatch.PrecipSum.Value : (sample.RainNow ?? 0.0),
                RainProbability = rainProb,
                Humidity = sample.Humidity,
                Cloud = sample.Cloud,
                Pressure = sample.Pressure,
                Wind = sample.Wind,
                Gust = sample.Gust,
                NearTermKey = bundle.NearTermKey
            };

            var previewCount = Math.Min(5, bundle.Daily.Count);
            for (var i = 0; i < previewCount; i++)
            {
                snap.DailyForecast.Add(bundle.Daily[i]);
            }

            return snap;
        }

        private static RawForecastBundle BuildFixtureBundle(DistrictItem district)
        {
            var now = DateTime.Now;
            var bundle = new RawForecastBundle
            {
                LocationKey = district.LocationKey,
                Source = "Open-Meteo",
                FetchedAtUtc = DateTime.UtcNow,
                BaseTimeLocal = now,
                NearTermKey = "none"
            };
            bundle.Current = new HourlyForecastItem
            {
                Time = now,
                WeatherCode = 2,
                IsDay = 1,
                Temp = 24.6,
                FeelsLike = 25.8,
                RainNow = 0.0,
                RainProbability = 35,
                Humidity = 68.0,
                Cloud = 45.0,
                Pressure = 1013.0,
                Wind = 12.0,
                Gust = 21.0
            };
            for (var h = 0; h <= 48; h++)
            {
                bundle.Hourly.Add(new HourlyForecastItem
                {
                    Time = now.AddHours(h),
                    WeatherCode = h % 6 == 0 ? 61 : (h % 3 == 0 ? 2 : 1),
                    IsDay = (now.AddHours(h).Hour >= 6 && now.AddHours(h).Hour < 19) ? 1 : 0,
                    Temp = 24.6 + Math.Sin(h / 4.0) * 3.2,
                    FeelsLike = 25.4 + Math.Sin(h / 4.0) * 3.2,
                    RainNow = h % 6 == 0 ? 0.8 : 0.0,
                    RainProbability = h % 6 == 0 ? 60 : 25,
                    Humidity = 65.0 + (h % 10),
                    Cloud = 35.0 + (h % 5) * 10,
                    Pressure = 1013.0,
                    Wind = 11.0 + (h % 5),
                    Gust = 19.0 + (h % 6)
                });
            }
            var codes = new[] { 2, 61, 1, 0, 80, 2, 1 };
            for (var d = 0; d < 14; d++)
            {
                bundle.Daily.Add(new DailyForecastItem
                {
                    Date = DateTime.Today.AddDays(d),
                    WeatherCode = codes[d % codes.Length],
                    TempMax = 27.5 + (d % 3),
                    TempMin = 19.2 + (d % 2),
                    FeelsMax = 28.0 + (d % 3),
                    FeelsMin = 18.8 + (d % 2),
                    PrecipSum = d % 2 == 1 ? 3.4 : 1.2,
                    PrecipProbMax = d % 2 == 1 ? 65 : 35,
                    WindMax = 14.0 + (d % 4),
                    GustMax = 22.0 + (d % 5),
                    SlotKey = "Day" + d.ToString(CultureInfo.InvariantCulture)
                });
            }
            return bundle;
        }

        private static void SaveDiskSnapshot(WeatherSnapshot snap, DistrictItem district)
        {
            if (snap == null || district == null) { return; }
            try
            {
                var payload = new Dictionary<string, object>();
                payload["status"] = "ok";
                payload["source"] = snap.Source ?? "Open-Meteo";
                payload["slot_key"] = snap.SlotKey ?? "Day0";
                payload["locationKey"] = snap.LocationKey;
                payload["location"] = snap.LocationLabelZh;
                payload["weather_code"] = snap.WeatherCode;
                payload["is_day"] = snap.IsDay;
                payload["condition"] = snap.RawConditionFallback ?? String.Empty;
                payload["temp"] = snap.Temperature;
                payload["feels_like"] = snap.FeelsLike;
                payload["temp_max"] = snap.TempMax;
                payload["temp_min"] = snap.TempMin;
                payload["rain"] = snap.RainNow;
                payload["today_rain"] = snap.TodayRain;
                payload["rain_probability"] = snap.RainProbability;
                payload["humidity"] = snap.Humidity;
                payload["cloud"] = snap.Cloud;
                payload["pressure"] = snap.Pressure;
                payload["wind"] = snap.Wind;
                payload["gust"] = snap.Gust;
                payload["near_term_key"] = snap.NearTermKey ?? "unavailable";

                var dailyList = new List<Dictionary<string, object>>();
                if (snap.DailyForecast != null)
                {
                    for (var i = 0; i < snap.DailyForecast.Count && i < 5; i++)
                    {
                        var item = snap.DailyForecast[i];
                        var dd = new Dictionary<string, object>();
                        dd["date"] = item.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        dd["code"] = item.WeatherCode;
                        dd["max"] = item.TempMax;
                        dd["min"] = item.TempMin;
                        dd["prob"] = item.PrecipProbMax;
                        dailyList.Add(dd);
                    }
                }
                payload["daily_preview"] = dailyList;

                var envelope = new Dictionary<string, object>();
                envelope["schema"] = 1;
                envelope["savedAt"] = snap.FetchedAtUtc.ToString("o", CultureInfo.InvariantCulture);
                envelope["source"] = snap.Source ?? "Open-Meteo";
                envelope["locationKey"] = snap.LocationKey;
                envelope["locationLabel"] = snap.LocationLabelZh;
                envelope["payload"] = payload;

                var serializer = new JavaScriptSerializer();
                SettingsService.WriteTextAtomic(SettingsService.GetSnapshotPath(), serializer.Serialize(envelope));
            }
            catch
            {
            }
        }

        private static DateTime BoundForecastReferenceTime(DateTime received, DateTime now)
        {
            // Provider timestamps are local to the requested region. Allow time-zone drift,
            // but exclude dates that cannot reasonably anchor a current weather forecast.
            return (received - now).Duration() <= TimeSpan.FromDays(2) ? received : now;
        }

        private static DateTime ResolveTargetTime(string slotKey, DateTime baseTime)
        {
            if (String.IsNullOrWhiteSpace(slotKey) || String.Equals(slotKey, "Day0", StringComparison.OrdinalIgnoreCase))
            {
                return baseTime;
            }
            if (slotKey.StartsWith("Day", StringComparison.OrdinalIgnoreCase))
            {
                int day;
                if (Int32.TryParse(slotKey.Substring(3), out day) && day > 0)
                {
                    return baseTime.Date.AddDays(day).AddHours(12);
                }
            }
            if (slotKey.StartsWith("Hour+", StringComparison.OrdinalIgnoreCase) && slotKey.EndsWith("h", StringComparison.OrdinalIgnoreCase))
            {
                int hrs;
                var num = slotKey.Substring(5, slotKey.Length - 6);
                if (Int32.TryParse(num, out hrs) && hrs > 0)
                {
                    return baseTime.AddHours(hrs);
                }
            }
            return baseTime;
        }

        private static HourlyForecastItem FindNearestHourly(List<HourlyForecastItem> list, DateTime target)
        {
            HourlyForecastItem best = null;
            var bestDiff = Double.MaxValue;
            for (var i = 0; i < list.Count; i++)
            {
                var diff = Math.Abs((list[i].Time - target).TotalMinutes);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = list[i];
                }
            }
            return best;
        }

        private static DailyForecastItem FindDailyForDate(List<DailyForecastItem> list, DateTime date)
        {
            if (list == null || list.Count == 0) { return null; }
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Date.Date == date.Date)
                {
                    return list[i];
                }
            }
            return list[0];
        }

        private static string ComputeNearTermKey(List<HourlyForecastItem> hourly, DateTime now)
        {
            if (hourly == null || hourly.Count == 0) { return "unavailable"; }
            double maxRain = 0.0;
            int maxProb = 0;
            bool any = false;
            var limit = now.AddHours(3.5);
            for (var i = 0; i < hourly.Count; i++)
            {
                var item = hourly[i];
                if (item.Time < now.AddMinutes(-90) || item.Time > limit) { continue; }
                any = true;
                if (item.RainNow.HasValue && item.RainNow.Value > maxRain) { maxRain = item.RainNow.Value; }
                if (item.RainProbability.HasValue && item.RainProbability.Value > maxProb) { maxProb = item.RainProbability.Value; }
            }
            if (!any) { return "unavailable"; }
            if (maxRain >= 8.0 || maxProb >= 80) { return "heavy"; }
            if (maxRain > 0.0 || maxProb >= 40) { return "possible"; }
            return "none";
        }

        private static string InferNearTermKey(string explicitKey, string legacyText)
        {
            if (!String.IsNullOrWhiteSpace(explicitKey)) { return explicitKey; }
            if (String.IsNullOrWhiteSpace(legacyText)) { return "unavailable"; }
            if (legacyText.IndexOf("强降雨", StringComparison.Ordinal) >= 0 || legacyText.IndexOf("heavy", StringComparison.OrdinalIgnoreCase) >= 0) { return "heavy"; }
            if (legacyText.IndexOf("可能", StringComparison.Ordinal) >= 0 || legacyText.IndexOf("possible", StringComparison.OrdinalIgnoreCase) >= 0) { return "possible"; }
            if (legacyText.IndexOf("暂无", StringComparison.Ordinal) >= 0 || legacyText.IndexOf("No near", StringComparison.OrdinalIgnoreCase) >= 0) { return "none"; }
            return "unavailable";
        }

        public static double? SanitizeTemperature(double? value)
        {
            if (!value.HasValue) { return null; }
            var v = value.Value;
            if (Double.IsNaN(v) || Double.IsInfinity(v) || v < -100.0 || v > 100.0)
            {
                return null;
            }
            return v;
        }

        private static double? SanitizeNonNegative(double? value, double maxAllowed)
        {
            if (!value.HasValue) { return null; }
            var v = value.Value;
            if (Double.IsNaN(v) || Double.IsInfinity(v) || v < 0.0 || v > maxAllowed)
            {
                return null;
            }
            return v;
        }

        private static double ComputeRainAmount(double? precip, double? rain, double? showers)
        {
            var p = SanitizeNonNegative(precip, 2000.0) ?? 0.0;
            var rs = (SanitizeNonNegative(rain, 2000.0) ?? 0.0) + (SanitizeNonNegative(showers, 2000.0) ?? 0.0);
            return Math.Max(p, rs);
        }

        private static int? MapWttrCodeToWmo(int? wttrCode)
        {
            if (!wttrCode.HasValue) { return 2; }
            var c = wttrCode.Value;
            if (c == 113) { return 0; }
            if (c == 116) { return 2; }
            if (c == 119 || c == 122) { return 3; }
            if (c == 143 || c == 248 || c == 260) { return 45; }
            if (c >= 386) { return 95; }
            if (c >= 323 && c <= 338) { return 73; }
            if (c >= 302 && c <= 359) { return 63; }
            if (c >= 176 && c <= 301) { return 61; }
            return 2;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            return (d != null && d.TryGetValue(key, out v)) ? v as Dictionary<string, object> : null;
        }

        private static object[] GetArray(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) { return new object[0]; }
            var arr = v as object[];
            if (arr != null) { return arr; }
            var en = v as IEnumerable;
            if (en == null || v is string) { return new object[0]; }
            var list = new List<object>();
            foreach (var x in en) { list.Add(x); }
            return list.ToArray();
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            return (d != null && d.TryGetValue(key, out v) && v != null) ? Convert.ToString(v, CultureInfo.InvariantCulture) : String.Empty;
        }

        private static double? GetDouble(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) { return null; }
            try
            {
                var parsed = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (Double.IsNaN(parsed) || Double.IsInfinity(parsed)) { return null; }
                return parsed;
            }
            catch
            {
                return null;
            }
        }

        private static int? GetInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) { return null; }
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return null; }
        }

        private static double? ArrDouble(object[] arr, int i)
        {
            if (arr == null || i < 0 || i >= arr.Length || arr[i] == null) { return null; }
            try
            {
                var parsed = Convert.ToDouble(arr[i], CultureInfo.InvariantCulture);
                if (Double.IsNaN(parsed) || Double.IsInfinity(parsed)) { return null; }
                return parsed;
            }
            catch
            {
                return null;
            }
        }

        private static int? ArrInt(object[] arr, int i)
        {
            if (arr == null || i < 0 || i >= arr.Length || arr[i] == null) { return null; }
            try { return Convert.ToInt32(arr[i], CultureInfo.InvariantCulture); } catch { return null; }
        }

        private static string NonEmpty(string a, string b)
        {
            return String.IsNullOrWhiteSpace(a) ? (b ?? String.Empty) : a;
        }
    }
}
