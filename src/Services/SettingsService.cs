using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using PaperWeatherWidget.Models;

namespace PaperWeatherWidget.Services
{
    public sealed class SettingsService
    {
        private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupValueName = "PaperWeatherWidget";
        public const int MaxLocalJsonBytes = 512 * 1024;

        private readonly JavaScriptSerializer serializer = CreateSafeSerializer();

        private static string CatalogCacheVersion
        {
            get { return typeof(RegionCatalogService).Assembly.GetName().Version.ToString(); }
        }

        private static JavaScriptSerializer CreateSafeSerializer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = MaxLocalJsonBytes;
            s.RecursionLimit = 32;
            return s;
        }

        public static string GetDataRoot()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrWhiteSpace(localAppData))
            {
                var envDir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (!String.IsNullOrWhiteSpace(envDir) && Path.IsPathRooted(envDir))
                {
                    localAppData = envDir;
                }
            }
            if (String.IsNullOrWhiteSpace(localAppData))
            {
                return String.Empty;
            }
            return Path.Combine(localAppData, "PaperWeatherWidget");
        }

        public static string GetSettingsPath()
        {
            var root = GetDataRoot();
            return String.IsNullOrWhiteSpace(root) ? String.Empty : Path.Combine(root, "LonghuaWeatherWidget.settings.json");
        }

        public static string GetPlacementPath()
        {
            var root = GetDataRoot();
            return String.IsNullOrWhiteSpace(root) ? String.Empty : Path.Combine(root, "launcher-settings.json");
        }

        public static string GetSnapshotPath()
        {
            var root = GetDataRoot();
            return String.IsNullOrWhiteSpace(root) ? String.Empty : Path.Combine(root, "weather-snapshot.json");
        }

        public static bool IsReparsePointPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) { return false; }
            try
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
                }
            }
            catch
            {
                return true;
            }
            return false;
        }

        public static string TryReadBoundedText(string path, int maxBytes)
        {
            if (String.IsNullOrWhiteSpace(path) || maxBytes <= 0) { return null; }
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (IsReparsePointPath(dir) || IsReparsePointPath(path))
                {
                    return null;
                }
                if (!File.Exists(path)) { return null; }
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > maxBytes) { return null; }

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var ms = new MemoryStream((int)Math.Min(info.Length, maxBytes)))
                {
                    var buf = new byte[8192];
                    int total = 0;
                    int read;
                    while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += read;
                        if (total > maxBytes) { return null; }
                        ms.Write(buf, 0, read);
                    }
                    return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                }
            }
            catch
            {
                return null;
            }
        }

        public AppSettings Load()
        {
            var settings = new AppSettings();
            try
            {
                var text = TryReadBoundedText(GetSettingsPath(), MaxLocalJsonBytes);
                if (!String.IsNullOrWhiteSpace(text))
                {
                    var dict = serializer.DeserializeObject(text) as Dictionary<string, object>;
                    if (dict != null)
                    {
                        var lang = GetString(dict, "Language");
                        if (String.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) || String.Equals(lang, "zh", StringComparison.OrdinalIgnoreCase))
                        {
                            settings.Language = lang.ToLowerInvariant();
                        }

                        var theme = GetString(dict, "ThemeMode");
                        if (String.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)
                            || String.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase)
                            || String.Equals(theme, "auto", StringComparison.OrdinalIgnoreCase))
                        {
                            settings.ThemeMode = theme.ToLowerInvariant();
                        }

                        var glassMode = GetString(dict, "GlassOpacityMode");
                        if (String.Equals(glassMode, "airy", StringComparison.OrdinalIgnoreCase)
                            || String.Equals(glassMode, "balanced", StringComparison.OrdinalIgnoreCase)
                            || String.Equals(glassMode, "rich", StringComparison.OrdinalIgnoreCase))
                        {
                            settings.GlassOpacityMode = glassMode.ToLowerInvariant();
                        }

                        var pKey = NormalizeLegacyKey(GetString(dict, "ProvinceKey"));
                        var cKey = NormalizeLegacyKey(GetString(dict, "CityKey"));
                        var dKey = NormalizeLegacyKey(GetString(dict, "DistrictKey"));
                        if (!String.IsNullOrWhiteSpace(pKey)) { settings.ProvinceKey = pKey; }
                        if (!String.IsNullOrWhiteSpace(cKey)) { settings.CityKey = cKey; }
                        if (!String.IsNullOrWhiteSpace(dKey)) { settings.DistrictKey = dKey; }

                        var cachedKey = GetString(dict, "CachedLocationKey");
                        if (String.Equals(cachedKey, settings.LocationKey, StringComparison.OrdinalIgnoreCase)
                            && String.Equals(GetString(dict, "CachedCatalogVersion"), CatalogCacheVersion, StringComparison.Ordinal))
                        {
                            settings.CachedProvinceZh = GetString(dict, "CachedProvinceZh");
                            settings.CachedProvinceEn = GetString(dict, "CachedProvinceEn");
                            settings.CachedCityZh = GetString(dict, "CachedCityZh");
                            settings.CachedCityEn = GetString(dict, "CachedCityEn");
                            settings.CachedDistrictZh = GetString(dict, "CachedDistrictZh");
                            settings.CachedDistrictEn = GetString(dict, "CachedDistrictEn");
                            var lat = GetDouble(dict, "CachedLat");
                            var lon = GetDouble(dict, "CachedLon");
                            if (lat.HasValue && lat.Value >= 3.0 && lat.Value <= 54.5
                                && lon.HasValue && lon.Value >= 73.0 && lon.Value <= 136.0)
                            {
                                settings.CachedLat = lat;
                                settings.CachedLon = lon;
                            }
                        }

                        var refresh = GetInt(dict, "RefreshSeconds");
                        if (refresh.HasValue && (refresh.Value == 60 || refresh.Value == 900 || refresh.Value == 3600 || refresh.Value == 86400))
                        {
                            settings.RefreshSeconds = refresh.Value;
                        }

                        var slot = GetString(dict, "ForecastSlotKey");
                        if (!String.IsNullOrWhiteSpace(slot))
                        {
                            settings.ForecastSlotKey = NormalizeSlotKey(slot);
                        }

                        var topmost = GetBool(dict, "Topmost");
                        if (topmost.HasValue) { settings.Topmost = topmost.Value; }

                        var details = GetBool(dict, "DetailsExpanded");
                        if (details.HasValue) { settings.DetailsExpanded = details.Value; }
                    }
                }
            }
            catch
            {
            }

            try
            {
                var text = TryReadBoundedText(GetPlacementPath(), MaxLocalJsonBytes);
                if (!String.IsNullOrWhiteSpace(text))
                {
                    var dict = serializer.DeserializeObject(text) as Dictionary<string, object>;
                    if (dict != null)
                    {
                        settings.WindowLeft = GetDouble(dict, "left");
                        settings.WindowTop = GetDouble(dict, "top");
                        var expanded = GetBool(dict, "drawerExpanded");
                        if (expanded.HasValue) { settings.DrawerExpanded = expanded.Value; }
                        var edge = GetString(dict, "drawerEdge");
                        if (String.Equals(edge, "Left", StringComparison.OrdinalIgnoreCase) || String.Equals(edge, "Right", StringComparison.OrdinalIgnoreCase))
                        {
                            settings.DrawerEdge = edge;
                        }
                    }
                }
            }
            catch
            {
            }

            return settings;
        }

        public void SaveSettings(AppSettings settings)
        {
            if (settings == null) { return; }
            try
            {
                var dict = new Dictionary<string, object>();
                dict["Language"] = settings.Language;
                dict["ThemeMode"] = settings.ThemeMode;
                dict["GlassOpacityMode"] = settings.GlassOpacityMode ?? "airy";
                dict["ProvinceKey"] = settings.ProvinceKey;
                dict["CityKey"] = settings.CityKey;
                dict["DistrictKey"] = settings.DistrictKey;
                dict["CachedLocationKey"] = settings.LocationKey;
                dict["CachedCatalogVersion"] = CatalogCacheVersion;
                dict["CachedProvinceZh"] = settings.CachedProvinceZh ?? String.Empty;
                dict["CachedProvinceEn"] = settings.CachedProvinceEn ?? String.Empty;
                dict["CachedCityZh"] = settings.CachedCityZh ?? String.Empty;
                dict["CachedCityEn"] = settings.CachedCityEn ?? String.Empty;
                dict["CachedDistrictZh"] = settings.CachedDistrictZh ?? String.Empty;
                dict["CachedDistrictEn"] = settings.CachedDistrictEn ?? String.Empty;
                if (settings.CachedLat.HasValue) { dict["CachedLat"] = settings.CachedLat.Value; }
                if (settings.CachedLon.HasValue) { dict["CachedLon"] = settings.CachedLon.Value; }
                dict["RefreshSeconds"] = settings.RefreshSeconds;
                dict["ForecastSlotKey"] = settings.ForecastSlotKey;
                dict["Topmost"] = settings.Topmost;
                dict["DetailsExpanded"] = settings.DetailsExpanded;
                dict["SavedAt"] = DateTime.Now.ToString("s", CultureInfo.InvariantCulture);

                WriteTextAtomic(GetSettingsPath(), serializer.Serialize(dict));
            }
            catch
            {
            }
        }

        public void SavePlacement(AppSettings settings)
        {
            if (settings == null || !settings.WindowLeft.HasValue || !settings.WindowTop.HasValue) { return; }
            try
            {
                var dict = new Dictionary<string, object>();
                dict["left"] = settings.WindowLeft.Value;
                dict["top"] = settings.WindowTop.Value;
                dict["drawerExpanded"] = settings.DrawerExpanded;
                dict["drawerEdge"] = settings.DrawerEdge ?? "Right";
                dict["drawerTop"] = settings.WindowTop.Value;
                dict["savedAt"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

                WriteTextAtomic(GetPlacementPath(), serializer.Serialize(dict));
            }
            catch
            {
            }
        }

        public static bool IsStartupCommandMatch(string registryValue, string executablePath)
        {
            var regExe = ExtractSingleCommandExecutable(registryValue);
            var curExe = NormalizeFullPath(executablePath);
            return !String.IsNullOrWhiteSpace(regExe)
                && !String.IsNullOrWhiteSpace(curExe)
                && String.Equals(regExe, curExe, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsOwnedByPaperWeather(string registryValue, string executablePath)
        {
            if (IsStartupCommandMatch(registryValue, executablePath)) { return true; }
            var regExe = ExtractSingleCommandExecutable(registryValue);
            if (String.IsNullOrWhiteSpace(regExe)) { return false; }
            var fileName = Path.GetFileName(regExe);
            return !String.IsNullOrWhiteSpace(fileName)
                && fileName.StartsWith("PaperWeatherWidget", StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractSingleCommandExecutable(string command)
        {
            if (String.IsNullOrWhiteSpace(command)) { return String.Empty; }
            var trimmed = command.Trim();
            string rawPath;
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                var endQuote = trimmed.IndexOf('"', 1);
                if (endQuote <= 1 || endQuote != trimmed.Length - 1)
                {
                    return String.Empty;
                }
                rawPath = trimmed.Substring(1, endQuote - 1);
            }
            else
            {
                if (trimmed.IndexOf('"') >= 0) { return String.Empty; }
                rawPath = trimmed;
            }
            return NormalizeFullPath(rawPath);
        }

        private static string NormalizeFullPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) { return String.Empty; }
            try
            {
                var trimmed = path.Trim();
                if (!Path.IsPathRooted(trimmed)) { return String.Empty; }
                return Path.GetFullPath(trimmed);
            }
            catch
            {
                return String.Empty;
            }
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, false))
                {
                    if (key == null) { return false; }
                    var val = Convert.ToString(key.GetValue(StartupValueName), CultureInfo.InvariantCulture);
                    var exePath = GetExecutablePath();
                    return IsStartupCommandMatch(val, exePath);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool SetStartupEnabled(bool enabled)
        {
            try
            {
                var exePath = NormalizeFullPath(GetExecutablePath());
                if (String.IsNullOrWhiteSpace(exePath)) { return false; }

                using (var key = enabled
                    ? Registry.CurrentUser.CreateSubKey(StartupRegistryPath)
                    : Registry.CurrentUser.OpenSubKey(StartupRegistryPath, true))
                {
                    if (key == null) { return false; }
                    var existing = Convert.ToString(key.GetValue(StartupValueName), CultureInfo.InvariantCulture);
                    if (!String.IsNullOrWhiteSpace(existing) && !IsOwnedByPaperWeather(existing, exePath))
                    {
                        // Preserve unrelated Run entries owned by another program under the same value name.
                        return false;
                    }
                    if (enabled)
                    {
                        key.SetValue(StartupValueName, "\"" + exePath + "\"", RegistryValueKind.String);
                    }
                    else
                    {
                        if (!String.IsNullOrWhiteSpace(existing))
                        {
                            key.DeleteValue(StartupValueName, false);
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string GetExecutablePath()
        {
            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    return proc.MainModule.FileName;
                }
            }
            catch
            {
                var entry = Assembly.GetEntryAssembly();
                return entry != null ? entry.Location : String.Empty;
            }
        }

        public static void WriteTextAtomic(string path, string content)
        {
            if (String.IsNullOrWhiteSpace(path)) { return; }
            var dir = Path.GetDirectoryName(path);
            if (!String.IsNullOrWhiteSpace(dir))
            {
                if (IsReparsePointPath(dir))
                {
                    throw new IOException("Refusing to write to reparse-point directory.");
                }
                Directory.CreateDirectory(dir);
                if (IsReparsePointPath(dir))
                {
                    throw new IOException("Refusing to write to reparse-point directory.");
                }
            }
            if (IsReparsePointPath(path))
            {
                throw new IOException("Refusing to overwrite reparse-point file.");
            }

            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var bytes = new UTF8Encoding(false).GetBytes(content ?? String.Empty);
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, null);
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch
            {
                try { if (File.Exists(tmp)) { File.Delete(tmp); } } catch { }
                throw;
            }
        }

        private static string NormalizeLegacyKey(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) { return String.Empty; }
            var t = value.Trim();
            switch (t)
            {
                case "Guangdong":
                case "广东省": return "440000";
                case "Shenzhen":
                case "深圳市": return "440300";
                case "Longhua":
                case "龙华区": return "440309";
                case "Luohu":
                case "罗湖区": return "440303";
                default: return t;
            }
        }

        public static string NormalizeSlotKey(string slot)
        {
            if (String.IsNullOrWhiteSpace(slot)) { return "Day0"; }
            switch (slot.Trim())
            {
                case "Now": return "Day0";
                case "+1h": return "Hour+1h";
                case "+3h": return "Hour+3h";
                case "+6h": return "Hour+6h";
                case "+12h": return "Hour+12h";
                case "+24h": return "Hour+24h";
                case "Tonight": return "Hour+12h";
                case "Tomorrow": return "Day1";
                default: return slot.Trim();
            }
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            return (d != null && d.TryGetValue(key, out v) && v != null)
                ? Convert.ToString(v, CultureInfo.InvariantCulture)
                : String.Empty;
        }

        private static int? GetInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) { return null; }
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { return null; }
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

        private static bool? GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) { return null; }
            try { return Convert.ToBoolean(v, CultureInfo.InvariantCulture); } catch { return null; }
        }
    }
}
