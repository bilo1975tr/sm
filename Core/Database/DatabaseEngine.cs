using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using StreamMesh.Models;
using StreamMesh.Core.Utils;
using StreamMesh.Core.Media;
using StreamMesh.Core.Network;
using StreamMesh.Core.Database.Repositories;

namespace StreamMesh.Core.Database
{
    public class DatabaseEngine
    {
        private readonly string _dbPath;
        private string ConnectionString => $"Data Source={_dbPath};Default Timeout=10;Pooling=True;";

        private static readonly System.Threading.SemaphoreSlim AsyncDbLock = new System.Threading.SemaphoreSlim(1, 1);
        private static readonly object _suppressLock = new object();
        private static int _suppressDepth = 0;
        private static bool _hasPendingUpdate = false;
        public static bool SuppressEvents
        {
            get { lock (_suppressLock) return _suppressDepth > 0; }
            set
            {
                bool shouldNotify = false;
                lock (_suppressLock)
                {
                    if (value)
                    {
                        _suppressDepth++;
                    }
                    else
                    {
                        if (_suppressDepth > 0) _suppressDepth--;
                        if (_suppressDepth == 0 && _hasPendingUpdate)
                        {
                            _hasPendingUpdate = false;
                            shouldNotify = true;
                        }
                    }
                }
                if (shouldNotify) NotifyDatabaseUpdated();
            }
        }

        private readonly SettingsRepository _settings;
        private readonly ChannelRepository _channels;
        private readonly EpgRepository _epg;
        private readonly MetadataRepository _metadata;
        private readonly SourceRepository _sources;
        private readonly IptvRepository _iptv;
        private readonly LogoRepository _logo;

        private static readonly object _initLock = new object();
        private static readonly TaskCompletionSource<bool> _initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static Task? _initTask;

        private static readonly Lazy<DatabaseEngine> _lazy = new(() => new DatabaseEngine());
        public static DatabaseEngine Instance => _lazy.Value;

        public DatabaseEngine()
        {
            _dbPath = ResolveWritableDatabasePath();
            _settings = new SettingsRepository(ConnectionString);
            _channels = new ChannelRepository(ConnectionString, AsyncDbLock);
            _epg = new EpgRepository(ConnectionString, AsyncDbLock);
            _metadata = new MetadataRepository(ConnectionString, AsyncDbLock);
            _sources = new SourceRepository(ConnectionString);
            _iptv = new IptvRepository(ConnectionString);
            _logo = new LogoRepository(ConnectionString);
        }

        private static string ResolveWritableDatabasePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string portablePath = Path.Combine(baseDir, "database_v2.db");
            string localDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh");
            string localPath = Path.Combine(localDir, "database_v2.db");

            if (IsDirectoryWritable(baseDir))
            {
                return portablePath;
            }

            try
            {
                if (!Directory.Exists(localDir)) Directory.CreateDirectory(localDir);
                if (File.Exists(portablePath) && !File.Exists(localPath))
                {
                    File.Copy(portablePath, localPath, overwrite: false);
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"DatabaseEngine: LocalAppData fallback hazırlığı uyarısı: {ex.Message}");
            }

            LogService.LogInfo($"DatabaseEngine: Uygulama dizini yazılabilir değil, veritabanı konumu olarak '{localPath}' kullanılıyor.");
            return localPath;
        }

        private static bool IsDirectoryWritable(string dirPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return false;
                string probePath = Path.Combine(dirPath, $".write_probe_{Guid.NewGuid():N}.tmp");
                using (File.Create(probePath, 1, FileOptions.DeleteOnClose)) { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public Task InitializeAsync()
        {
            lock (_initLock)
            {
                if (_initTask == null || _initTask.IsFaulted)
                {
                    _initTask = InitializeCoreAsync();
                }
                return _initTask;
            }
        }

        private async Task InitializeCoreAsync()
        {
            try
            {
                await InitializeDatabase().ConfigureAwait(false);
                _initTcs.TrySetResult(true);
                // Background heavy maintenance
                _ = Task.Run(() => PostStartupMaintenanceAsync());
            }
            catch (Exception ex)
            {
                LogService.LogError("DatabaseEngine: Global Init Failed", ex);
                _initTcs.TrySetException(ex);
                throw;
            }
        }

        public static Task WaitForInitAsync() => _initTcs.Task;

        private async Task InitializeDatabase()
        {
            var directory = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory)) Directory.CreateDirectory(directory);

            using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await DatabaseSchemaMigrator.InitializeSchemaAsync(connection).ConfigureAwait(false);
        }

        private async Task PostStartupMaintenanceAsync()
        {
            if (GetSetting("FixLiveTvCategoryAndPollutedLogosV4Done", "") != "true")
            {
                await Task.Delay(8000);
                await CleanupPollutedTvLogosAsync().ConfigureAwait(false);
                SetSetting("FixLiveTvCategoryAndPollutedLogosV4Done", "true");
            }

            if (GetSetting("InitialStartupMaintenanceV2Done", "false") == "true")
            {
                if (GetSetting("IptvDiscoveryV5Done", "false") != "true")
                {
                    await Task.Delay(12000).ConfigureAwait(false);
                    try
                    {
                        await DiscoverAndSyncAccountsFromChannelsAsync().ConfigureAwait(false);
                        SetSetting("IptvDiscoveryV2Done", "true");
                        SetSetting("IptvDiscoveryV3Done", "true");
                        SetSetting("IptvDiscoveryV4Done", "true");
                        SetSetting("IptvDiscoveryV5Done", "true");
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"DatabaseEngine: Startup IPTV discovery V5 warning: {ex.Message}");
                    }
                }
                return; // Bakım daha önce yapılmış, her açılışta sistemi yorma
            }

            await Task.Delay(30000); // Kullanıcı arayüzle rahatça etkileşime geçsin diye 30 saniye bekle
            
            try
            {
                SuppressEvents = true;

                // 1. Data Migration
                if (GetSetting("MigrationV2Done", "false") != "true")
                {
                    await EnsureDataMigrationAsync();
                }

                // 2. Legacy hard-coded SQL category/language overrides removed in favor of Unified Media Intelligence Engine
                SetSetting("FixTvMoviesAndLanguagesDone", "true");

                // 3. Cleanup Duplicates (Only once)
                if (GetSetting("InitialDeduplicationDone", "false") != "true")
                {
                    await CleanupDuplicatesAsync();
                    SetSetting("InitialDeduplicationDone", "true");
                }

                // 4. Discover IPTV Accounts (Re-run if V5 hasn't run yet or if no accounts have been discovered yet)
                if (GetSetting("IptvDiscoveryV5Done", "false") != "true" || GetAllIptvAccounts().Count == 0)
                {
                    await DiscoverAndSyncAccountsFromChannelsAsync().ConfigureAwait(false);
                    SetSetting("InitialIptvDiscoveryDone", "true");
                    SetSetting("IptvDiscoveryV2Done", "true");
                    SetSetting("IptvDiscoveryV3Done", "true");
                    SetSetting("IptvDiscoveryV4Done", "true");
                    SetSetting("IptvDiscoveryV5Done", "true");
                }

                SetSetting("InitialStartupMaintenanceV2Done", "true");
            }
            catch (Exception ex)
            {
                LogService.LogError("DatabaseEngine: PostStartupMaintenanceAsync error", ex);
            }
            finally
            {
                SuppressEvents = false;
            }
        }

        private async Task EnsureDataMigrationAsync()
        {
            try
            {
                string oldDbPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "database.db");
                if (!File.Exists(oldDbPath)) { SetSetting("MigrationV2Done", "true"); return; }

                var oldChannels = new List<Channel>();
                using (var oldConn = new SqliteConnection($"Data Source={oldDbPath}"))
                {
                    await oldConn.OpenAsync();
                    var cmd = oldConn.CreateCommand();
                    cmd.CommandText = "SELECT Id, Name, Url, GroupTitle, LogoUrl, SourceType, Category, Language, PlaylistUrl, IsFavorite FROM Channels";
                    using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        oldChannels.Add(new Channel {
                            Id = reader.GetString(0), Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                            Url = reader.IsDBNull(2) ? "" : reader.GetString(2), GroupTitle = reader.IsDBNull(3) ? "" : reader.GetString(3),
                            LogoUrl = reader.IsDBNull(4) ? "" : reader.GetString(4), SourceType = reader.IsDBNull(5) ? "" : reader.GetString(5),
                            Category = reader.IsDBNull(6) ? "TV" : reader.GetString(6), Language = reader.IsDBNull(7) ? "und" : reader.GetString(7),
                            PlaylistUrl = reader.IsDBNull(8) ? "" : reader.GetString(8), IsFavorite = !reader.IsDBNull(9) && reader.GetInt32(9) == 1
                        });
                    }
                }
                if (oldChannels.Count > 0) await SyncIncomingChannelsAsync(oldChannels);
                SetSetting("MigrationV2Done", "true");
            }
            catch (Exception ex)
            {
                LogService.LogError("DatabaseEngine: Data migration exception", ex);
            }
        }

        public void CleanupDuplicateIptvAccounts()
        {
            try
            {
                var allAccs = GetAllIptvAccounts();
                if (allAccs.Count <= 1) return;

                var seen = new Dictionary<string, IptvAccount>(StringComparer.OrdinalIgnoreCase);
                var toDelete = new List<string>();

                foreach (var a in allAccs)
                {
                    string host = IptvAccountHelper.ExtractHostAndPort(a.ServerUrl).ToLowerInvariant();
                    string user = (a.Username ?? "").Trim().ToLowerInvariant();
                    string key = $"{user}@{host}";

                    if (seen.TryGetValue(key, out var existing))
                    {
                        if (a.TotalLiveStreams > existing.TotalLiveStreams || a.LastChecked > existing.LastChecked)
                        {
                            toDelete.Add(existing.Id);
                            seen[key] = a;
                        }
                        else
                        {
                            toDelete.Add(a.Id);
                        }
                    }
                    else
                    {
                        seen[key] = a;
                    }
                }

                if (toDelete.Count > 0)
                {
                    LogService.LogInfo($"[DatabaseEngine] {toDelete.Count} adet mükerrer IPTV hesabı veritabanından temizleniyor...");
                    foreach (var id in toDelete)
                    {
                        RemoveIptvAccount(id);
                    }
                    NotifyDatabaseUpdated();
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("[DatabaseEngine] CleanupDuplicateIptvAccounts hatası", ex);
            }
        }

        public async Task<List<IptvAccount>> DiscoverAndSyncAccountsFromChannelsAsync(Action<string, double>? progressCallback = null)
        {
            try
            {
                CleanupDuplicateIptvAccounts();
                IptvAccountHelper.ClearTransientFailureCaches();

                progressCallback?.Invoke("Kayıtlı IPTV hesapları kontrol ediliyor...", 95.0);

                // Mevcut hesaplar geçici ağ kesintilerinde kaybolmaması için silinmez; yalnızca tekrar keşif sırasında durumları güncellenir.

                var existingAccs = GetAllIptvAccounts();
                var existingKeys = new HashSet<string>(existingAccs.Select(a => $"{a.Username?.Trim()}@{IptvAccountHelper.ExtractHostAndPort(a.ServerUrl)}".ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

                progressCallback?.Invoke("Veritabanındaki Xtream IPTV adayları ayrıştırılıyor...", 95.2);
                var discoveryEntries = await _channels.GetStreamDiscoveryEntriesAsync().ConfigureAwait(false);

                // 1. Host bazlı gruplama, tekrar sayısı takibi ve sıfır-istek Xtream sınıflandırması
                var hostCandidates = new Dictionary<string, Dictionary<string, (IptvAccountInfo Account, int Count)>>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in discoveryEntries)
                {
                    string hintUa = "";
                    if (!string.IsNullOrWhiteSpace(entry.RawM3uBlock))
                    {
                        var uaAttr = System.Text.RegularExpressions.Regex.Match(entry.RawM3uBlock, @"(?:tvg-agent|http-user-agent|user-agent)=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (uaAttr.Success) hintUa = uaAttr.Groups[1].Value.Trim();
                    }

                    var sourceStrings = new[] { entry.Url, entry.PlaylistUrl };
                    foreach (var u in sourceStrings)
                    {
                        if (string.IsNullOrWhiteSpace(u)) continue;
                        var split = u.Split(new[] { "||", ",", ";", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var raw in split)
                        {
                            var acc = IptvAccountHelper.ParseAccountFromUrl(raw);
                            if (acc == null || string.IsNullOrWhiteSpace(acc.Username)) continue;

                            if (string.IsNullOrWhiteSpace(acc.PreferredUserAgent) && !string.IsNullOrWhiteSpace(hintUa))
                            {
                                acc.PreferredUserAgent = hintUa;
                            }

                            string hostKey = IptvAccountHelper.ExtractHostAndPort(acc.HostWithPort).ToLowerInvariant();
                            if (string.IsNullOrWhiteSpace(hostKey) || IptvAccountHelper.IsIgnoredHost(hostKey)) continue;

                            string checkKey = $"{acc.Username.Trim()}@{hostKey}".ToLowerInvariant();
                            if (existingKeys.Contains(checkKey)) continue;

                            if (!hostCandidates.TryGetValue(hostKey, out var credMap))
                            {
                                credMap = new Dictionary<string, (IptvAccountInfo Account, int Count)>(StringComparer.OrdinalIgnoreCase);
                                hostCandidates[hostKey] = credMap;
                            }

                            if (credMap.TryGetValue(acc.SignatureKey, out var existingEntry))
                            {
                                if (acc.ConfidenceScore > existingEntry.Account.ConfidenceScore)
                                    existingEntry.Account.ConfidenceScore = acc.ConfidenceScore;
                                if (string.IsNullOrWhiteSpace(existingEntry.Account.PreferredUserAgent) && !string.IsNullOrWhiteSpace(acc.PreferredUserAgent))
                                    existingEntry.Account.PreferredUserAgent = acc.PreferredUserAgent;
                                credMap[acc.SignatureKey] = (existingEntry.Account, existingEntry.Count + 1);
                            }
                            else if (credMap.Count < 500)
                            {
                                credMap[acc.SignatureKey] = (acc, 1);
                            }
                        }
                    }
                }

                bool addedAny = false;
                var newlySavedAccounts = new List<IptvAccount>();

                if (hostCandidates.Count > 0)
                {
                    // Skor + kanal tekrar sayısına göre sırala (prefix-less :80 sağlayıcıları asla elenmez)
                    var candidatesToTest = hostCandidates
                        .Select(kvp =>
                        {
                            int maxScore = kvp.Value.Values.Max(x => x.Account.ConfidenceScore);
                            int totalOcc = kvp.Value.Values.Sum(x => x.Count);
                            int occBonus = totalOcc >= 20 ? 18 : (totalOcc >= 5 ? 12 : (totalOcc >= 2 ? 6 : 0));
                            return new
                            {
                                Host = kvp.Key,
                                Priority = maxScore + occBonus,
                                TotalOccurrences = totalOcc,
                                Credentials = kvp.Value.Values
                                    .OrderByDescending(x => x.Count)
                                    .ThenByDescending(x => x.Account.ConfidenceScore)
                                    .Take(25)
                                    .Select(x => x.Account)
                                    .ToList()
                            };
                        })
                        .OrderByDescending(x => x.Priority)
                        .ThenByDescending(x => x.TotalOccurrences)
                        .Take(2000)
                        .ToList();

                    LogService.LogInfo($"[DatabaseEngine] {candidatesToTest.Count} adet Xtream adayı sunucu tespit edildi (Toplam {discoveryEntries.Count} kayıt içinden filtrelendi). Doğrulama başlatılıyor...");
                    progressCallback?.Invoke($"Filtrelenen {candidatesToTest.Count} Xtream adayı sunucu test ediliyor...", 95.5);

                    var verifiedAccounts = new System.Collections.Concurrent.ConcurrentBag<IptvAccountInfo>();
                    int hostIndex = 0;
                    int totalHosts = candidatesToTest.Count;
                    int cntVerified = 0, cntExpiredXtream = 0, cntNotXtream = 0, cntUnreachable = 0;
                    using var sem = new System.Threading.SemaphoreSlim(12);

                    var testTasks = candidatesToTest.Select(async entry =>
                    {
                        await sem.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            int idx = System.Threading.Interlocked.Increment(ref hostIndex);
                            var accs = entry.Credentials;
                            double pct = 95.5 + ((double)idx / totalHosts) * 2.5;

                            progressCallback?.Invoke($"Xtream sunucusu doğrulanıyor ({idx}/{totalHosts}): {accs[0].HostWithPort}...", pct);

                            bool foundValid = false;
                            Core.Media.Iptv.HostProbeOutcome lastOutcome = Core.Media.Iptv.HostProbeOutcome.UnreachableOrTimeout;
                            int testedCount = 0;

                            foreach (var acc in accs)
                            {
                                testedCount++;
                                var probe = await IptvAccountHelper.ProbeHostAndVerifyAsync(acc, 4500).ConfigureAwait(false);
                                lastOutcome = probe.HostOutcome;

                                if (probe.HostOutcome == Core.Media.Iptv.HostProbeOutcome.ConfirmedNotXtream ||
                                    probe.HostOutcome == Core.Media.Iptv.HostProbeOutcome.UnreachableOrTimeout)
                                {
                                    // Sunucu Xtream değil veya şu an erişilemiyor -> diğer kimliklerle vakit kaybetme
                                    break;
                                }

                                if (probe.IsValidAccount)
                                {
                                    verifiedAccounts.Add(acc);
                                    foundValid = true;
                                    break;
                                }
                            }

                            if (foundValid)
                            {
                                System.Threading.Interlocked.Increment(ref cntVerified);
                            }
                            else if (lastOutcome == Core.Media.Iptv.HostProbeOutcome.ConfirmedXtreamHost)
                            {
                                System.Threading.Interlocked.Increment(ref cntExpiredXtream);
                                LogService.LogInfo($"[XtreamDiscovery] {entry.Host} Xtream sunucusu ancak tüm test edilen kimlikler ({testedCount}/{accs.Count}) süresi dolmuş/geçersiz.");
                            }
                            else if (lastOutcome == Core.Media.Iptv.HostProbeOutcome.ConfirmedNotXtream)
                            {
                                System.Threading.Interlocked.Increment(ref cntNotXtream);
                            }
                            else
                            {
                                System.Threading.Interlocked.Increment(ref cntUnreachable);
                                LogService.LogInfo($"[XtreamDiscovery] {entry.Host} erişilemedi veya zaman aşımı (denenen kimlik: {testedCount}).");
                            }
                        }
                        catch { }
                        finally { sem.Release(); }
                    });

                    await Task.WhenAll(testTasks).ConfigureAwait(false);
                    LogService.LogInfo($"[XtreamDiscovery] Tarama Özeti -> Doğrulanan: {cntVerified}, Süresi Dolmuş/Geçersiz Xtream: {cntExpiredXtream}, Xtream Değil: {cntNotXtream}, Erişilemedi/Timeout: {cntUnreachable}");

                    // Doğrulanan IPTV hesaplarını IptvAccounts tablosuna kaydet
                    foreach (var acc in verifiedAccounts)
                    {
                        string hostOnly = IptvAccountHelper.ExtractHostAndPort(acc.HostWithPort);
                        string checkKey = $"{(acc.Username ?? "").Trim()}@{hostOnly}".ToLowerInvariant();

                        if (!existingKeys.Contains(checkKey))
                        {
                            string schemePrefix = string.Equals(acc.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "https://" : "http://";
                            string serverUrl = (acc.HostWithPort.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                acc.HostWithPort.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                ? acc.HostWithPort.TrimEnd('/')
                                : $"{schemePrefix}{hostOnly}";

                            var newAcc = new IptvAccount
                            {
                                Id = Guid.NewGuid().ToString(),
                                Name = $"{acc.Username} ({hostOnly})",
                                ServerUrl = serverUrl,
                                Username = acc.Username ?? "",
                                Password = acc.Password ?? "",
                                Status = "Aktif",
                                ExpiryDate = DateTime.Now.AddYears(1)
                            };
                            SaveIptvAccount(newAcc);
                            existingKeys.Add(checkKey);
                            newlySavedAccounts.Add(newAcc);
                            addedAny = true;
                            LogService.LogInfo($"[DatabaseEngine] IPTV hesabı doğrulandı ve IptvAccounts tablosuna kaydedildi: {newAcc.Name}");
                        }
                    }
                }

                // Yeni keşfedilen hesapların kalan gün / kanal sayısı / VOD bilgilerini çek (hata durumunda hesabı silme)
                if (newlySavedAccounts.Count > 0)
                {
                    try
                    {
                        var xtream = new XtreamService();
                        foreach (var acc in newlySavedAccounts)
                        {
                            try { await xtream.SyncAccountAsync(acc, removeIfInvalid: false).ConfigureAwait(false); } catch { }
                        }
                    }
                    catch { }
                }

                if (addedAny)
                {
                    NotifyDatabaseUpdated();
                }

                return GetAllIptvAccounts();
            }
            catch (Exception ex)
            {
                LogService.LogError("DatabaseEngine: DiscoverAndSyncAccountsFromChannelsAsync hatası", ex);
                return GetAllIptvAccounts();
            }
        }

        // Settings delegators
        public string GetSetting(string key, string defaultValue = "") => _settings.GetSetting(key, defaultValue);
        public void SetSetting(string key, string value) => _settings.SetSetting(key, value);
        public (int count, DateTime date) GetDailyQueryStats() => _settings.GetDailyQueryStats();
        public void IncrementDailyQueryCount() => _settings.IncrementDailyQueryCount();

        // Channel delegators
        public async Task<List<Channel>> GetSeriesEpisodesAsync(string seriesBaseName) => await _channels.GetSeriesEpisodesAsync(seriesBaseName);
        public async Task<List<Channel>> GetAllChannelsAsync() => await _channels.GetAllChannelsAsync();
        public async Task<List<Channel>> GetLightweightChannelsAsync() => await _channels.GetLightweightChannelsAsync();
        public async Task<List<Channel>> GetTopLiveTvChannelsAsync(int limit = 350) => await _channels.GetTopLiveTvChannelsAsync(limit);
        public async Task<List<string>> GetExistingStreamUrlsAsync() => await _channels.GetExistingStreamUrlsAsync();
        public async Task<Channel?> GetChannelByIdAsync(string id) => await _channels.GetChannelByIdAsync(id);
        public async Task<List<Channel>> GetPendingMetadataChannelsAsync(int limit = 50) => await _channels.GetPendingMetadataChannelsAsync(limit);
        public async Task SaveChannelAsync(Channel ch, bool notifyUpdated = true) => await _channels.SaveChannelAsync(ch, notifyUpdated);
        public async Task SaveChannelsBatchAsync(List<Channel> channels, bool clearFirst = false, bool notifyUpdated = true, Action<string, double>? progressCallback = null) => await _channels.SaveChannelsBatchAsync(channels, clearFirst, notifyUpdated, progressCallback);
        public async Task SyncIncomingChannelsAsync(List<Channel> incoming, Action<string, double>? progressCallback = null) => await _channels.SyncIncomingChannelsAsync(incoming, progressCallback);
        public async Task<int> AutoAggregateDatabaseAsync() => await _channels.AutoAggregateDatabaseAsync();
        public async Task<int> GetTotalChannelCountAsync() => await _channels.GetTotalChannelCountAsync();
        public async Task<(int Count, long MaxAddedDate, string Signature)> GetChannelsSignatureAsync() => await _channels.GetChannelsSignatureAsync();
        public int GetChannelCountBySource(string url) => _channels.GetChannelCountBySource(url);
        public Dictionary<string, int> GetAllChannelCountsByPlaylist() => _channels.GetAllChannelCountsByPlaylist();
        public List<Channel> GetChannelsBySource(string url) => _channels.GetChannelsBySource(url);
        public void DeleteChannelById(string channelId) { _channels.DeleteChannelById(channelId); NotifyDatabaseUpdated(); }
        public async Task DeleteChannelByIdAsync(string channelId) { await _channels.DeleteChannelByIdAsync(channelId).ConfigureAwait(false); NotifyDatabaseUpdated(); }
        public async Task DeleteChannelsAsync(List<string> ids) { await _channels.DeleteChannelsAsync(ids); NotifyDatabaseUpdated(); }
        public async Task SaveChannelLogoAndPosAsync(Channel ch, bool notifyUpdated = false) => await _channels.SaveChannelLogoAndPosAsync(ch, notifyUpdated);
        public async Task<bool> UpdateChannelFavoriteAsync(string id, bool isFavorite) => await _channels.UpdateChannelFavoriteAsync(id, isFavorite);
        public async Task<bool> UpdateChannelPositionAsync(string id, long lastPositionMs) => await _channels.UpdateChannelPositionAsync(id, lastPositionMs);
        public async Task CleanupDuplicatesAsync() => await _channels.CleanupDuplicatesAsync();
        public async Task<int> CountChannelsByAccountAsync(string hostWithPort, string username) => await _channels.CountChannelsByAccountAsync(hostWithPort, username);
        public async Task<List<Channel>> GetChannelsByAccountAsync(string hostWithPort, string username) => await _channels.GetChannelsByAccountAsync(hostWithPort, username);

        // EPG delegators
        public async Task<int> GetEpgProgramsCountAsync() => await _epg.GetEpgProgramsCountAsync();
        public async Task SaveEpgProgramsAsync(List<EpgProgram> programs) => await _epg.SaveEpgProgramsAsync(programs);
        public async Task CleanupOldEpgProgramsAsync(int daysBack = 1) => await _epg.CleanupOldEpgProgramsAsync(daysBack);
        public async Task ClearEpgSourceDataAsync(string url) { await _epg.ClearEpgSourceDataAsync(url); EpgService.InvalidateCache(); }
        public async Task ReplaceEpgSourceStagingAsync(string targetUrl, string stagingUrl) { await _epg.ReplaceEpgSourceStagingAsync(targetUrl, stagingUrl); EpgService.InvalidateCache(); }
        public async Task SaveEpgChannelsBatchAsync(List<(string epgId, string name, string logo, string url)> channels) => await _epg.SaveEpgChannelsBatchAsync(channels);
        public async Task<List<(string EpgId, string Name)>> GetAllEpgChannelIndexAsync() => await _epg.GetAllEpgChannelIndexAsync();
        public async Task<List<EpgChannelSearchResult>> SearchEpgChannelsAsync(string query, bool allSources, bool includeCurrentProgram = true) => await _epg.SearchEpgChannelsAsync(query, allSources, GetEpgSources(), includeCurrentProgram);
        public async Task<List<EpgProgram>> GetCurrentEpgProgramsAsync() => await _epg.GetCurrentEpgProgramsAsync();
        public async Task<List<EpgProgram>> GetEpgProgramsInRangeAsync(DateTime start, DateTime end) => await _epg.GetEpgProgramsInRangeAsync(start, end);
        public async Task<List<EpgProgram>> GetEpgForChannelsAsync(List<string> channelNames) => await _epg.GetEpgForChannelsAsync(channelNames);
        public List<string> GetEpgSources() => _epg.GetEpgSources();
        public List<EpgSourceItem> GetEpgSourceItems() => _epg.GetEpgSourceItems();
        public void AddEpgSource(string url) => _epg.AddEpgSource(url);
        public void RemoveEpgSource(string url) { _epg.RemoveEpgSource(url); EpgService.InvalidateCache(); }
        public void UpdateEpgSourceStats(string url, string status, int channelCount, int programCount, long lastUpdated, string errorMessage) => _epg.UpdateEpgSourceStats(url, status, channelCount, programCount, lastUpdated, errorMessage);
        public void SetEpgSourceTimeShift(string url, int timeShiftHours) { _epg.SetEpgSourceTimeShift(url, timeShiftHours); EpgService.InvalidateCache(); }
        public int GetEpgSourceTimeShift(string url) => _epg.GetEpgSourceTimeShift(url);
        public async Task<List<(string EpgId, string Name, string LogoUrl)>> GetEpgLogoLookupAsync() => await _epg.GetEpgLogoLookupAsync();

        public async Task<int> CleanupPollutedTvLogosAsync()
        {
            int affected = 0;
            try
            {
                await AsyncDbLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    using var conn = new SqliteConnection(ConnectionString);
                    await conn.OpenAsync().ConfigureAwait(false);
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(conn).ConfigureAwait(false);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                    UPDATE Channels
                    SET LogoUrl = '', Overview = '', BackdropUrl = '', [Cast] = '', ImdbId = ''
                    WHERE lower(Category) IN ('tv', 'canli', 'live', 'radyo', 'radio', 'kamera', 'camera', 'genel')
                      AND (
                          lower(LogoUrl) LIKE '%m.media-amazon.com%'
                          OR lower(LogoUrl) LIKE '%image.tmdb.org%'
                          OR lower(LogoUrl) LIKE '%upload.wikimedia.org%'
                          OR lower(LogoUrl) LIKE '%tvmaze.com%'
                          OR lower(LogoUrl) LIKE '%clearbit.com%'
                      );

                    UPDATE Channels
                    SET Overview = '', BackdropUrl = '', [Cast] = '', ImdbId = ''
                    WHERE lower(Category) IN ('tv', 'canli', 'live', 'radyo', 'radio', 'kamera', 'camera', 'genel')
                      AND (
                          (Overview IS NOT NULL AND trim(Overview) != '')
                          OR (BackdropUrl IS NOT NULL AND trim(BackdropUrl) != '')
                          OR (ImdbId IS NOT NULL AND trim(ImdbId) != '')
                      );
                ";
                    affected = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
                finally
                {
                    AsyncDbLock.Release();
                }

                LogService.LogInfo($"[DatabaseEngine] Canlı TV kategori & kirli logo temizliği tamamlandı (Etkilenen: {affected}).");
                if (affected > 0)
                {
                    NotifyDatabaseUpdated();
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[DatabaseEngine] CleanupPollutedTvLogosAsync uyarısı: {ex.Message}");
            }
            return affected;
        }


        // Metadata delegators
        public async Task<List<MetadataResult>> GetMetadataPoolForQueryAsync(string query) => await _metadata.GetMetadataPoolForQueryAsync(query);
        public async Task SaveMetadataPoolResultsAsync(string query, List<MetadataResult> results) => await _metadata.SaveMetadataPoolResultsAsync(query, results);

        // Source delegators
        public List<string> GetM3uSources() => _sources.GetM3uSources();
        public List<M3uSourceEntity> GetAllM3uSources() => _sources.GetAllM3uSources();
        public void AddM3uSource(string url, bool isDefault = false) { _sources.AddM3uSource(url, isDefault); NotifyDatabaseUpdated(); }
        public void SaveM3uSourceWithOptions(string url, string forcedLanguage, string forcedCategory, string optionsJson, bool isDefault = false)
        {
            _sources.SaveM3uSourceWithOptions(url, forcedLanguage, forcedCategory, optionsJson, isDefault);
            NotifyDatabaseUpdated();
        }
        public void SetDefaultM3uSource(string url) { _sources.SetDefaultM3uSource(url); NotifyDatabaseUpdated(); }
        public string? GetDefaultM3uSource() => _sources.GetDefaultM3uSource();
        public void RemoveM3uSource(string url) { _sources.RemoveM3uSource(url); NotifyDatabaseUpdated(); }

        // IPTV delegators
        public List<IptvAccount> GetAllIptvAccounts() => _iptv.GetAllIptvAccounts();
        public void SaveIptvAccount(IptvAccount acc) => _iptv.SaveIptvAccount(acc);
        public void RemoveIptvAccount(string id) => _iptv.RemoveIptvAccount(id);

        // Logo & iptv-org delegators
        public void UpdateLogoIndex(List<(string key, string file)> items) => _logo.UpdateLogoIndex(items);
        public Dictionary<string, string> GetAllLogoIndex() => _logo.GetAllLogoIndex();
        public string? FindLogoInIndex(string key) => _logo.FindLogoInIndex(key);
        public void ReplaceIptvOrgChannels(List<IptvOrgChannelRecord> records) => _logo.ReplaceIptvOrgChannels(records);
        public List<IptvOrgChannelRecord> GetAllIptvOrgChannels() => _logo.GetAllIptvOrgChannels();
        public int GetIptvOrgChannelCount() => _logo.GetIptvOrgChannelCount();

        // Classification batch & rollback delegators
        public Task<(int updated, int deleted)> ApplyClassificationBatchAsync(string batchId, List<Channel> updatedChannels, List<string> deleteIds, bool createBackup = true)
            => _channels.ApplyClassificationBatchAsync(batchId, updatedChannels, deleteIds, createBackup);
        public Task<int> RollbackLastClassificationBatchAsync() => _channels.RollbackLastClassificationBatchAsync();
        public bool HasAnyClassificationBackup() => _channels.HasAnyClassificationBackup();

        // Utility
        public void ExecuteRawNonQuery(string sql)
        {
            AsyncDbLock.Wait();
            try
            {
                using var connection = new SqliteConnection(ConnectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            finally
            {
                AsyncDbLock.Release();
            }
            NotifyDatabaseUpdated();
        }

        public async Task ExecuteRawNonQueryAsync(string sql)
        {
            await AsyncDbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(ConnectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            finally
            {
                AsyncDbLock.Release();
            }
            NotifyDatabaseUpdated();
        }

        public static event EventHandler? OnDatabaseUpdated;
        public static void NotifyDatabaseUpdated()
        {
            lock (_suppressLock)
            {
                if (_suppressDepth > 0)
                {
                    _hasPendingUpdate = true;
                    return;
                }
                _hasPendingUpdate = false;
            }
            OnDatabaseUpdated?.Invoke(null, EventArgs.Empty);
        }

        public void ClearAllSources() { ExecuteRawNonQuery("DELETE FROM M3uSources; DELETE FROM EpgSources;"); }
        public void ClearAllContents() { ExecuteRawNonQuery("DELETE FROM Channels; DELETE FROM EpgPrograms;"); }
        public Task ClearAllSourcesAsync() => ExecuteRawNonQueryAsync("DELETE FROM M3uSources; DELETE FROM EpgSources;");
        public Task ClearAllContentsAsync() => ExecuteRawNonQueryAsync("DELETE FROM Channels; DELETE FROM EpgPrograms;");
        public void ClearChannelCache() { /* Cache removed */ }
    }
}
