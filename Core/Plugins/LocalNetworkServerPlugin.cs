using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Plugins
{
    public class LocalNetworkServerPlugin : BasePlugin
    {
        public override string Id => "local_network_server";
        public override string Name => "Yerel Ağ Medya Sunucusu & Smart TV Keşfi (HTTP / SSDP)";
        public override string Description => "Ev ağınızdaki Smart TV (Samsung, LG, Android TV), Apple TV, VLC ve telefonlara kanalları canlı aktaran dahili HTTP/HLS proxy sunucusu, M3U dağıtıcısı ve otomatik UPnP/SSDP cihaz keşfi.";
        public override string Category => "Ağ & Paylaşım";
        public override string Author => "StreamMesh Network Lab";
        public override string Version => "2.2.0";
        public override string Icon => "🌐";

        private SsdpService? _ssdp;

        public LocalNetworkServerPlugin()
        {
            AddSetting("ServerPort", "Sunucu Dinleme Portu", "8088", PluginSettingType.Number, "Yerel ağdaki istemcilerin bağlanacağı TCP portu.");
            AddSetting("EnableCors", "Evrensel CORS Başlıkları", "true", PluginSettingType.Boolean, "Web tarayıcılarının cross-origin yayın isteklerini engellemesini önler.");
            AddSetting("MaxConcurrentStreams", "Maksimum Eşzamanlı Cihaz / Yayın", "20", PluginSettingType.Number, "Ağ bant genişliğini korumak için eşzamanlı aktif istemci sınırı.");
            AddSetting("AutoStartOnLaunch", "Uygulama Açıldığında Otomatik Başlat", "true", PluginSettingType.Boolean, "StreamMesh açılır açılmaz medya sunucusunu devreye sokar.");
            AddSetting("EnableDirectM3uExport", "Doğrudan M3U Yayını Sağla (/playlist.m3u)", "true", PluginSettingType.Boolean, "Diğer IPTV oynatıcıları için hazır M3U linki oluşturur.");
            AddSetting("EnableSsdpDiscovery", "Smart TV / UPnP (SSDP) Cihaz Keşfini Etkinleştir", "true", PluginSettingType.Boolean, "Yerel ağdaki Smart TV ve DLNA oynatıcıların StreamMesh'i otomatik görmesini sağlar.");
            AddSetting("DeviceFriendlyName", "Ağda Görünen Cihaz Adı", "StreamMesh Home Media Center", PluginSettingType.Text, "Smart TV ekranında görünecek sunucu ismi.");
            AddSetting("AnnounceIntervalSeconds", "SSDP Bildirim Sıklığı (Saniye)", "30", PluginSettingType.Number, "Ağdaki cihazlara varlık bildirimi gönderme aralığı.");
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "Medya sunucusu ve Smart TV keşfi kapalı.");
                return Task.CompletedTask;
            }

            int port = GetInt("ServerPort", 8088);
            bool ssdpOn = GetBool("EnableSsdpDiscovery", true);
            if (ssdpOn)
            {
                try
                {
                    int srvPort = StreamMesh.App.Server?.Port ?? port;
                    if (StreamMesh.App.Ssdp != null)
                    {
                        _ssdp = StreamMesh.App.Ssdp;
                    }
                    else
                    {
                        _ssdp = new SsdpService();
                        _ssdp.Start(srvPort);
                        StreamMesh.App.Ssdp = _ssdp;
                    }
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"[LocalNetworkServerPlugin] SSDP init note: {ex.Message}");
                }
            }

            SetStatus("Aktif", ssdpOn
                ? $"Medya sunucusu (Port {port}) ve Smart TV SSDP keşfi hazır."
                : $"Medya sunucusu port {port} üzerinde hazır.");
            return Task.CompletedTask;
        }

        public override Task ShutdownAsync()
        {
            try
            {
                _ssdp?.Stop();
                if (ReferenceEquals(StreamMesh.App.Ssdp, _ssdp))
                    StreamMesh.App.Ssdp = null;
                _ssdp = null;
                StreamMesh.App.Server?.Stop();
            }
            catch { }
            return base.ShutdownAsync();
        }

        public override Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();
            if (actionName == "BroadcastNow" || actionName == "PingNetwork")
            {
                try
                {
                    int srvPort = StreamMesh.App.Server?.Port ?? GetInt("ServerPort", 8088);
                    _ssdp?.Stop();
                    if (StreamMesh.App.Ssdp != null && !ReferenceEquals(StreamMesh.App.Ssdp, _ssdp))
                        StreamMesh.App.Ssdp.Stop();
                    _ssdp = new SsdpService();
                    _ssdp.Start(srvPort);
                    StreamMesh.App.Ssdp = _ssdp;
                    SetStatus("Aktif", $"Tüm yerel ağa SSDP varlık paketi gönderildi (Port {srvPort}).");
                    return Task.FromResult($"✅ SSDP/UPnP varlık paketi yerel ağa anons edildi (HTTP Port {srvPort}).");
                }
                catch (Exception ex)
                {
                    return Task.FromResult($"❌ SSDP hatası: {ex.Message}");
                }
            }

            if (actionName == "TestPortAvailability" || actionName == "TestPort")
            {
                int port = GetInt("ServerPort", 8088);
                if (StreamMesh.App.Server != null && StreamMesh.App.Server.IsRunning && StreamMesh.App.Server.Port == port)
                {
                    string modeMsg = StreamMesh.App.Server.IsLanAccessible
                        ? $"Medya Sunucusu TCP Port {port} üzerinde aktif ve yerel ağdan erişilebilir."
                        : $"Medya Sunucusu TCP Port {port} üzerinde yalnızca localhost olarak aktif.";
                    SetStatus("Aktif", modeMsg);
                    return Task.FromResult($"✅ {modeMsg}");
                }
                try
                {
                    using var testListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
                    testListener.Start();
                    testListener.Stop();
                    SetStatus("Aktif", $"Port {port} boş ve kullanıma uygun.");
                    return Task.FromResult($"✅ TCP Port {port} boş ve tamamen erişilebilir!");
                }
                catch (Exception ex)
                {
                    SetStatus("Uyarı", $"Port {port} meşgul veya engelleniyor: {ex.Message}");
                    return Task.FromResult($"⚠️ Port {port} kullanılamıyor veya başka bir uygulama tarafından dinleniyor: {ex.Message}");
                }
            }

            return base.ExecuteActionAsync(actionName, parameters);
        }

        public override Dictionary<string, string> GetStatistics()
        {
            var stats = base.GetStatistics();
            stats["Port"] = GetString("ServerPort", "8088");
            stats["Smart TV (SSDP)"] = GetBool("EnableSsdpDiscovery", true) ? "Aktif" : "Kapalı";
            stats["CORS Durumu"] = GetBool("EnableCors") ? "Etkin" : "Kapalı";
            stats["Maksimum İstemci"] = GetString("MaxConcurrentStreams", "20");
            return stats;
        }
    }
}
