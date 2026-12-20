using System;
using System.IO;
using StreamMesh.Core.Database;
using StreamMesh.Core.Plugins;

namespace StreamMesh.Core.Utils
{
    /// <summary>
    /// Single source of truth for core application settings.
    /// Keeps database keys and plugin mirrors synchronized and enforces safe bounds.
    /// </summary>
    public static class AppSettingsService
    {
        public const int DefaultServerPort = 8088;
        public const int DefaultMpvCacheMs = 3500;
        public const int MinMpvCacheMs = 500;
        public const int MaxMpvCacheMs = 30000;
        public const string DefaultUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

        private static DatabaseEngine Db => DatabaseEngine.Instance;

        public static string GetDefaultRecordingFolder()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "StreamMesh Recordings");
        }

        public static int GetServerPort()
        {
            var serverPlugin = PluginManager.Instance.GetPluginById("local_network_server") as LocalNetworkServerPlugin;
            string fallback = serverPlugin != null ? serverPlugin.GetString("ServerPort", DefaultServerPort.ToString()) : DefaultServerPort.ToString();
            string saved = Db.GetSetting("ServerPort", fallback);
            if (int.TryParse(saved, out int port) && port >= 1 && port <= 65535)
                return port;
            if (int.TryParse(fallback, out int pFallback) && pFallback >= 1 && pFallback <= 65535)
                return pFallback;
            return DefaultServerPort;
        }

        public static void SetServerPort(int port)
        {
            int validPort = Math.Clamp(port, 1, 65535);
            string portStr = validPort.ToString();
            Db.SetSetting("ServerPort", portStr);

            if (PluginManager.Instance.GetPluginById("local_network_server") is LocalNetworkServerPlugin serverPlugin)
            {
                serverPlugin.SetSettingValue("ServerPort", portStr);
                PluginManager.Instance.SavePluginSettings(serverPlugin);
            }
        }

        public static bool GetAutoStartMediaServer()
        {
            if (PluginManager.Instance.GetPluginById("local_network_server") is LocalNetworkServerPlugin serverPlugin)
            {
                return serverPlugin.IsEnabled && serverPlugin.GetBool("AutoStartOnLaunch", true);
            }
            return Db.GetSetting("AutoStartMediaServer", "true") == "true";
        }

        public static void SetAutoStartMediaServer(bool enabled)
        {
            Db.SetSetting("AutoStartMediaServer", enabled ? "true" : "false");
            if (PluginManager.Instance.GetPluginById("local_network_server") is LocalNetworkServerPlugin serverPlugin)
            {
                serverPlugin.SetSettingValue("AutoStartOnLaunch", enabled ? "true" : "false");
                PluginManager.Instance.SavePluginSettings(serverPlugin);
            }
        }

        public static bool GetEnableSsdpDiscovery()
        {
            if (PluginManager.Instance.GetPluginById("local_network_server") is LocalNetworkServerPlugin serverPlugin)
            {
                return serverPlugin.GetBool("EnableSsdpDiscovery", true);
            }
            return true;
        }

        public static void SetEnableSsdpDiscovery(bool enabled)
        {
            if (PluginManager.Instance.GetPluginById("local_network_server") is LocalNetworkServerPlugin serverPlugin)
            {
                serverPlugin.SetSettingValue("EnableSsdpDiscovery", enabled ? "true" : "false");
                PluginManager.Instance.SavePluginSettings(serverPlugin);
            }
        }

        public static int GetMpvCacheMs()
        {
            string raw = Db.GetSetting("MpvCache", DefaultMpvCacheMs.ToString());
            return int.TryParse(raw, out int parsed)
                ? Math.Clamp(parsed, MinMpvCacheMs, MaxMpvCacheMs)
                : DefaultMpvCacheMs;
        }

        public static void SetMpvCacheMs(int ms)
        {
            Db.SetSetting("MpvCache", Math.Clamp(ms, MinMpvCacheMs, MaxMpvCacheMs).ToString());
        }

        public static bool GetMpvHwAccel() => Db.GetSetting("MpvHwAccel", "true") == "true";
        public static void SetMpvHwAccel(bool enabled) => Db.SetSetting("MpvHwAccel", enabled ? "true" : "false");

        public static bool GetAudioNormEnabled() => Db.GetSetting("AudioNormEnabled", "false") == "true";
        public static void SetAudioNormEnabled(bool enabled) => Db.SetSetting("AudioNormEnabled", enabled ? "true" : "false");

        public static bool GetVideoEnhanceEnabled() => Db.GetSetting("VideoEnhanceEnabled", "false") == "true";
        public static void SetVideoEnhanceEnabled(bool enabled) => Db.SetSetting("VideoEnhanceEnabled", enabled ? "true" : "false");

        public static string GetMpvUserAgent() => Db.GetSetting("MpvUserAgent", "");
        public static void SetMpvUserAgent(string ua) => Db.SetSetting("MpvUserAgent", (ua ?? "").Trim());

        public static string GetEffectiveUserAgent()
        {
            string ua = GetMpvUserAgent();
            return string.IsNullOrWhiteSpace(ua) ? DefaultUserAgent : ua;
        }

        public static bool GetTvMode() => Db.GetSetting("TvMode", "false") == "true";
        public static void SetTvMode(bool enabled) => Db.SetSetting("TvMode", enabled ? "true" : "false");

        public static bool GetCloseToTray() => Db.GetSetting("CloseToTray", "true") == "true";
        public static void SetCloseToTray(bool enabled) => Db.SetSetting("CloseToTray", enabled ? "true" : "false");

        public static string GetAppLanguage()
        {
            string lang = Db.GetSetting("AppLanguage", "tr");
            return string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
        }

        public static void SetAppLanguage(string langCode)
        {
            string normalized = string.Equals(langCode, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
            Db.SetSetting("AppLanguage", normalized);
            LocalizationManager.Instance.CurrentLanguage = normalized;
        }

        public static bool GetGroupSidebarOpen() => Db.GetSetting("GroupSidebarOpen", "true") == "true";
        public static void SetGroupSidebarOpen(bool open) => Db.SetSetting("GroupSidebarOpen", open ? "true" : "false");

        public static string GetRecordingFolder()
        {
            string saved = Db.GetSetting("RecordingFolder", "");
            return string.IsNullOrWhiteSpace(saved) ? GetDefaultRecordingFolder() : saved.Trim();
        }

        public static void SetRecordingFolder(string folder)
        {
            Db.SetSetting("RecordingFolder", (folder ?? "").Trim());
        }

        public static string GetPreferredAudioLanguage() => Db.GetSetting("PreferredAudioLanguage", "");
        public static void SetPreferredAudioLanguage(string code) => Db.SetSetting("PreferredAudioLanguage", (code ?? "").Trim());

        public static string GetPreferredSubtitleLanguage() => Db.GetSetting("PreferredSubtitleLanguage", "");
        public static void SetPreferredSubtitleLanguage(string code) => Db.SetSetting("PreferredSubtitleLanguage", (code ?? "").Trim());
    }
}
