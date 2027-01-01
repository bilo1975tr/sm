using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using StreamMesh.Models;
using StreamMesh.Core.Utils;
using StreamMesh.Core.Media;

namespace StreamMesh.Core.Database.Repositories
{
    public class ChannelRepository
    {
        private readonly string _connectionString;
        private readonly SemaphoreSlim _dbLock;

        public ChannelRepository(string connectionString, SemaphoreSlim dbLock)
        {
            _connectionString = connectionString;
            _dbLock = dbLock;
        }

        private const string FullChannelSelectColumns = "Id, Name, Url, LogoUrl, GroupTitle, Category, Language, IsFavorite, AddedDate, SourceType, PlaylistUrl, ImdbId, Overview, BackdropUrl, [Cast], PersonalWatchCount, ViewersCount, EpgId, EpgUrl, UrlSpeeds, PreferredNameIndex, PreferredUrlIndex, PreferredLogoIndex, PreferredEpgIndex, IsWatched, IsVerified, LastPositionMs, IsEpgLocked, M3uLineNumber, RawM3uBlock, IsLocked, Notes, IsPremium, HttpUserAgent, HttpReferer, HttpCookie, HttpOrigin, ImdbRating, ReleaseYear";
        private const string LightweightChannelSelectColumns = "Id, Name, Url, LogoUrl, GroupTitle, Category, Language, IsFavorite, AddedDate, SourceType, PlaylistUrl, ImdbId, Overview, BackdropUrl, [Cast], PersonalWatchCount, ViewersCount, EpgId, EpgUrl, UrlSpeeds, PreferredNameIndex, PreferredUrlIndex, PreferredLogoIndex, PreferredEpgIndex, IsWatched, IsVerified, LastPositionMs, IsEpgLocked, M3uLineNumber, '' AS RawM3uBlock, IsLocked, Notes, IsPremium, HttpUserAgent, HttpReferer, HttpCookie, HttpOrigin, ImdbRating, ReleaseYear";

        public Task<List<Channel>> GetAllChannelsAsync() => GetChannelsInternalAsync(lightweight: false);

        public Task<List<Channel>> GetLightweightChannelsAsync() => GetChannelsInternalAsync(lightweight: true);

        public async Task<List<string>> GetExistingStreamUrlsAsync()
        {
            var urls = new List<string>();
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT Url FROM Channels WHERE Url IS NOT NULL AND Url != ''";
                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    if (!reader.IsDBNull(0))
                        urls.Add(reader.GetString(0));
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetExistingStreamUrlsAsync failed", ex);
            }
            return urls;
        }

        private async Task<List<Channel>> GetChannelsInternalAsync(bool lightweight)
        {
            var list = new List<Channel>();
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    string cols = lightweight ? LightweightChannelSelectColumns : FullChannelSelectColumns;
                    cmd.CommandText = $"SELECT {cols} FROM Channels ORDER BY PersonalWatchCount DESC, AddedDate DESC";

                    using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        try
                        {
                            var ch = MapReaderToChannel(reader);
                            list.Add(ch);
                        }
                        catch (Exception innerEx)
                        {
                            LogService.LogError("ChannelRepository: Error mapping single channel row", innerEx);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetAllChannelsAsync failed", ex);
            }
            return list;
        }

        public async Task<Channel?> GetChannelByIdAsync(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = $"SELECT {FullChannelSelectColumns} FROM Channels WHERE Id = @Id LIMIT 1";
                    cmd.Parameters.AddWithValue("@Id", id);

                    using var reader = await cmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        return MapReaderToChannel(reader);
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError($"ChannelRepository.GetChannelByIdAsync failed for Id: {id}", ex);
            }
            return null;
        }

        public async Task<List<Channel>> GetTopLiveTvChannelsAsync(int limit = 350)
        {
            var list = new List<Channel>();
            try
            {
                int safeLimit = Math.Clamp(limit, 1, 2000);
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                var cmd = connection.CreateCommand();
                cmd.CommandText = $@"
                    SELECT {LightweightChannelSelectColumns}
                    FROM Channels
                    WHERE Category IS NULL
                       OR trim(Category) = ''
                       OR lower(Category) IN ('tv', 'canlı tv', 'canli tv')
                    ORDER BY IsFavorite DESC, PersonalWatchCount DESC, AddedDate DESC
                    LIMIT @Limit";
                cmd.Parameters.AddWithValue("@Limit", safeLimit);

                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    try
                    {
                        list.Add(MapReaderToChannel(reader));
                    }
                    catch (Exception innerEx)
                    {
                        LogService.LogError("ChannelRepository: Error mapping top live TV row", innerEx);
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetTopLiveTvChannelsAsync failed", ex);
            }
            return list;
        }

        public async Task<List<Channel>> GetPendingMetadataChannelsAsync(int limit = 50)
        {
            var list = new List<Channel>();
            try
            {
                int sqlLimit = Math.Clamp(limit * 3, 50, 300);
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                var cmd = connection.CreateCommand();
                cmd.CommandText = $@"
                    SELECT {FullChannelSelectColumns}
                    FROM Channels
                    WHERE (Overview IS NULL OR trim(Overview) = '')
                      AND (
                          lower(Category) IN ('film', 'filmler', 'movie', 'movies', 'vod', 'dizi', 'diziler', 'series')
                          OR lower(Url) LIKE '%/movie/%' OR lower(Url) LIKE '%/movies/%'
                          OR lower(Url) LIKE '%/vod/%' OR lower(Url) LIKE '%/series/%'
                          OR lower(Url) LIKE '%.mkv%' OR lower(Url) LIKE '%.mp4%' OR lower(Url) LIKE '%.avi%'
                      )
                    LIMIT @Limit";
                cmd.Parameters.AddWithValue("@Limit", sqlLimit);

                using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    var ch = MapReaderToChannel(reader);
                    if (!MetadataEngine.IsLikelyLiveTv(ch))
                    {
                        list.Add(ch);
                        if (list.Count >= limit) break;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetPendingMetadataChannelsAsync failed", ex);
            }
            return list;
        }

        public async Task SaveChannelAsync(Channel ch, bool notifyUpdated = true)
        {
            await _dbLock.WaitAsync();
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = "INSERT INTO Channels (Id, Name, Url, LogoUrl, GroupTitle, Category, Language, IsFavorite, AddedDate, SourceType, PlaylistUrl, ImdbId, Overview, BackdropUrl, [Cast], PersonalWatchCount, ViewersCount, EpgId, EpgUrl, UrlSpeeds, PreferredNameIndex, PreferredUrlIndex, PreferredLogoIndex, PreferredEpgIndex, IsWatched, IsVerified, LastPositionMs, IsEpgLocked, M3uLineNumber, RawM3uBlock, IsLocked, Notes, IsPremium, HttpUserAgent, HttpReferer, HttpCookie, HttpOrigin, ImdbRating, ReleaseYear) VALUES (@Id, @Name, @Url, @Logo, @Group, @Cat, @Lang, @Fav, @Date, @Src, @Playlist, @Imdb, @Overview, @Backdrop, @Cast, @Pwc, @Vc, @EpgId, @EpgUrl, @Us, @Pni, @Pui, @Pli, @Pei, @Watched, @Verified, @Lp, @EpgL, @M3uLine, @RawM3u, @Locked, @Notes, @Premium, @Ua, @Ref, @Cookie, @Origin, @Rating, @Year) ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name, Url=excluded.Url, LogoUrl=excluded.LogoUrl, GroupTitle=excluded.GroupTitle, Category=excluded.Category, Language=excluded.Language, IsFavorite=excluded.IsFavorite, ImdbId=excluded.ImdbId, Overview=excluded.Overview, BackdropUrl=excluded.BackdropUrl, [Cast]=excluded.Cast, PersonalWatchCount=excluded.PersonalWatchCount, ViewersCount=excluded.ViewersCount, EpgId=excluded.EpgId, EpgUrl=excluded.EpgUrl, UrlSpeeds=excluded.UrlSpeeds, PreferredNameIndex=excluded.PreferredNameIndex, PreferredUrlIndex=excluded.PreferredUrlIndex, PreferredLogoIndex=excluded.PreferredLogoIndex, PreferredEpgIndex=excluded.PreferredEpgIndex, IsWatched=excluded.IsWatched, IsVerified=excluded.IsVerified, LastPositionMs=excluded.LastPositionMs, IsEpgLocked=excluded.IsEpgLocked, M3uLineNumber=excluded.M3uLineNumber, RawM3uBlock=excluded.RawM3uBlock, IsLocked=excluded.IsLocked, Notes=excluded.Notes, IsPremium=excluded.IsPremium, HttpUserAgent=excluded.HttpUserAgent, HttpReferer=excluded.HttpReferer, HttpCookie=excluded.HttpCookie, HttpOrigin=excluded.HttpOrigin, ImdbRating=excluded.ImdbRating, ReleaseYear=excluded.ReleaseYear";

                    AddChannelParameters(cmd, ch);
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            finally { _dbLock.Release(); }
            if (notifyUpdated)
            {
                DatabaseEngine.NotifyDatabaseUpdated();
            }
        }

        public async Task SaveChannelsBatchAsync(List<Channel> channels, bool clearFirst = false, bool notifyUpdated = true, Action<string, double>? progressCallback = null)
        {
            if (channels == null || channels.Count == 0)
            {
                LogService.LogWarning("SaveChannelsBatchAsync: Boş veya null kanal listesi alındı. Veritabanını silmek yerine mevcut kayıtlar korundu.");
                return;
            }
            await _dbLock.WaitAsync();
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    using var tx = connection.BeginTransaction();

                    if (clearFirst)
                    {
                        progressCallback?.Invoke("Eski liste temizleniyor...", 5);
                        var clearCmd = connection.CreateCommand();
                        clearCmd.Transaction = tx;
                        clearCmd.CommandText = "DELETE FROM Channels";
                        await clearCmd.ExecuteNonQueryAsync();
                    }

                    var cmd = connection.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO Channels (Id, Name, Url, LogoUrl, GroupTitle, Category, Language, IsFavorite, AddedDate, SourceType, PlaylistUrl, ImdbId, Overview, BackdropUrl, [Cast], PersonalWatchCount, ViewersCount, EpgId, EpgUrl, UrlSpeeds, PreferredNameIndex, PreferredUrlIndex, PreferredLogoIndex, PreferredEpgIndex, IsWatched, IsVerified, LastPositionMs, IsEpgLocked, M3uLineNumber, RawM3uBlock, IsLocked, Notes, IsPremium, HttpUserAgent, HttpReferer, HttpCookie, HttpOrigin, ImdbRating, ReleaseYear) VALUES (@Id, @Name, @Url, @Logo, @Group, @Cat, @Lang, @Fav, @Date, @Src, @Playlist, @Imdb, @Overview, @Backdrop, @Cast, @Pwc, @Vc, @EpgId, @EpgUrl, @Us, @Pni, @Pui, @Pli, @Pei, @Watched, @Verified, @Lp, @EpgL, @M3uLine, @RawM3u, @Locked, @Notes, @Premium, @Ua, @Ref, @Cookie, @Origin, @Rating, @Year) ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name, Url=excluded.Url, LogoUrl=excluded.LogoUrl, GroupTitle=excluded.GroupTitle, Category=excluded.Category, Language=excluded.Language, IsFavorite=excluded.IsFavorite, ImdbId=excluded.ImdbId, Overview=excluded.Overview, BackdropUrl=excluded.BackdropUrl, [Cast]=excluded.Cast, PersonalWatchCount=excluded.PersonalWatchCount, ViewersCount=excluded.ViewersCount, EpgId=excluded.EpgId, EpgUrl=excluded.EpgUrl, UrlSpeeds=excluded.UrlSpeeds, PreferredNameIndex=excluded.PreferredNameIndex, PreferredUrlIndex=excluded.PreferredUrlIndex, PreferredLogoIndex=excluded.PreferredLogoIndex, PreferredEpgIndex=excluded.PreferredEpgIndex, IsWatched=excluded.IsWatched, IsVerified=excluded.IsVerified, LastPositionMs=excluded.LastPositionMs, IsEpgLocked=excluded.IsEpgLocked, M3uLineNumber=excluded.M3uLineNumber, RawM3uBlock=excluded.RawM3uBlock, IsLocked=excluded.IsLocked, Notes=excluded.Notes, IsPremium=excluded.IsPremium, HttpUserAgent=excluded.HttpUserAgent, HttpReferer=excluded.HttpReferer, HttpCookie=excluded.HttpCookie, HttpOrigin=excluded.HttpOrigin, ImdbRating=excluded.ImdbRating, ReleaseYear=excluded.ReleaseYear";

                    var pId = cmd.Parameters.Add("@Id", SqliteType.Text);
                    var pName = cmd.Parameters.Add("@Name", SqliteType.Text);
                    var pUrl = cmd.Parameters.Add("@Url", SqliteType.Text);
                    var pLogo = cmd.Parameters.Add("@Logo", SqliteType.Text);
                    var pGroup = cmd.Parameters.Add("@Group", SqliteType.Text);
                    var pCat = cmd.Parameters.Add("@Cat", SqliteType.Text);
                    var pLang = cmd.Parameters.Add("@Lang", SqliteType.Text);
                    var pFav = cmd.Parameters.Add("@Fav", SqliteType.Integer);
                    var pDate = cmd.Parameters.Add("@Date", SqliteType.Integer);
                    var pSrc = cmd.Parameters.Add("@Src", SqliteType.Text);
                    var pPlaylist = cmd.Parameters.Add("@Playlist", SqliteType.Text);
                    var pImdb = cmd.Parameters.Add("@Imdb", SqliteType.Text);
                    var pOverview = cmd.Parameters.Add("@Overview", SqliteType.Text);
                    var pBackdrop = cmd.Parameters.Add("@Backdrop", SqliteType.Text);
                    var pCast = cmd.Parameters.Add("@Cast", SqliteType.Text);
                    var pPwc = cmd.Parameters.Add("@Pwc", SqliteType.Integer);
                    var pVc = cmd.Parameters.Add("@Vc", SqliteType.Integer);
                    var pEpgId = cmd.Parameters.Add("@EpgId", SqliteType.Text);
                    var pEpgUrl = cmd.Parameters.Add("@EpgUrl", SqliteType.Text);
                    var pUs = cmd.Parameters.Add("@Us", SqliteType.Text);
                    var pPni = cmd.Parameters.Add("@Pni", SqliteType.Integer);
                    var pPui = cmd.Parameters.Add("@Pui", SqliteType.Integer);
                    var pPli = cmd.Parameters.Add("@Pli", SqliteType.Integer);
                    var pPei = cmd.Parameters.Add("@Pei", SqliteType.Integer);
                    var pWatched = cmd.Parameters.Add("@Watched", SqliteType.Integer);
                    var pVerified = cmd.Parameters.Add("@Verified", SqliteType.Integer);
                    var pLp = cmd.Parameters.Add("@Lp", SqliteType.Integer);
                    var pEpgL = cmd.Parameters.Add("@EpgL", SqliteType.Integer);
                    var pM3uLine = cmd.Parameters.Add("@M3uLine", SqliteType.Integer);
                    var pRawM3u = cmd.Parameters.Add("@RawM3u", SqliteType.Text);
                    var pLocked = cmd.Parameters.Add("@Locked", SqliteType.Integer);
                    var pNotes = cmd.Parameters.Add("@Notes", SqliteType.Text);
                    var pPremium = cmd.Parameters.Add("@Premium", SqliteType.Integer);
                    var pUa = cmd.Parameters.Add("@Ua", SqliteType.Text);
                    var pRef = cmd.Parameters.Add("@Ref", SqliteType.Text);
                    var pCookie = cmd.Parameters.Add("@Cookie", SqliteType.Text);
                    var pOrigin = cmd.Parameters.Add("@Origin", SqliteType.Text);
                    var pRating = cmd.Parameters.Add("@Rating", SqliteType.Text);
                    var pYear = cmd.Parameters.Add("@Year", SqliteType.Text);

                    int batchCounter = 0;
                    int totalChannels = channels.Count;

                    foreach (var ch in channels)
                    {
                        pId.Value = ch.Id ?? Guid.NewGuid().ToString("N");
                        pName.Value = ch.Name ?? "";
                        pUrl.Value = ch.Url ?? "";
                        pLogo.Value = ch.LogoUrl ?? "";
                        pGroup.Value = ch.GroupTitle ?? "";
                        pCat.Value = ch.Category ?? "TV";
                        pLang.Value = ch.Language ?? "und";
                        pFav.Value = ch.IsFavorite ? 1 : 0;
                        long unixDate = (ch.CreatedAt > DateTime.MinValue && ch.CreatedAt.Year >= 1970)
                            ? new DateTimeOffset(ch.CreatedAt.ToUniversalTime()).ToUnixTimeSeconds()
                            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        pDate.Value = unixDate;
                        pSrc.Value = ch.SourceType ?? "M3U";
                        pPlaylist.Value = ch.PlaylistUrl ?? "";
                        pImdb.Value = ch.ImdbId ?? "";
                        pOverview.Value = ch.Overview ?? "";
                        pBackdrop.Value = ch.BackdropUrl ?? "";
                        pCast.Value = ch.Cast ?? "";
                        pPwc.Value = ch.PersonalWatchCount;
                        pVc.Value = ch.ViewersCount;
                        pEpgId.Value = ch.EpgId ?? "";
                        pEpgUrl.Value = ch.EpgUrl ?? "";
                        pUs.Value = ch.UrlSpeeds ?? "";
                        pPni.Value = ch.PreferredNameIndex;
                        pPui.Value = ch.PreferredUrlIndex;
                        pPli.Value = ch.PreferredLogoIndex;
                        pPei.Value = ch.PreferredEpgIndex;
                        pWatched.Value = ch.IsWatched ? 1 : 0;
                        pVerified.Value = ch.IsVerified ? 1 : 0;
                        pLp.Value = ch.LastPositionMs;
                        pEpgL.Value = ch.IsEpgLocked ? 1 : 0;
                        pM3uLine.Value = ch.M3uLineNumber;
                        pRawM3u.Value = ch.RawM3uBlock ?? "";
                        pLocked.Value = ch.IsLocked ? 1 : 0;
                        pNotes.Value = ch.Notes ?? "";
                        pPremium.Value = ch.IsPremium ? 1 : 0;
                        pUa.Value = ch.HttpUserAgent ?? "";
                        pRef.Value = ch.HttpReferer ?? "";
                        pCookie.Value = ch.HttpCookie ?? "";
                        pOrigin.Value = ch.HttpOrigin ?? "";
                        pRating.Value = ch.ImdbRatingValue ?? "";
                        pYear.Value = ch.ReleaseYear ?? "";

                        cmd.ExecuteNonQuery();
                        batchCounter++;
                        if (batchCounter % 4000 == 0 || batchCounter == totalChannels)
                        {
                            double pct = (double)batchCounter / totalChannels * 100.0;
                            progressCallback?.Invoke($"Veritabanına yazılıyor: {batchCounter:N0} / {totalChannels:N0}...", pct);
                        }
                    }
                    progressCallback?.Invoke("Kayıtlar onaylanıyor (COMMIT)...", 99);
                    tx.Commit();
                    LogService.LogInfo($"SaveChannelsBatchAsync: COMMIT başarılı. {channels.Count} kanal kaydedildi (clearFirst={clearFirst}).");
                }
            }
            finally { _dbLock.Release(); }
            if (notifyUpdated)
            {
                DatabaseEngine.NotifyDatabaseUpdated();
            }
        }

        public async Task DeleteAndUpsertChannelsBatchAsync(
            List<Channel> channelsToUpsert,
            List<string>? deleteIds = null,
            bool notifyUpdated = true,
            Action<string, double>? progressCallback = null)
        {
            var deletes = (deleteIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var upserts = channelsToUpsert ?? new List<Channel>();
            if (upserts.Count == 0 && deletes.Count == 0)
            {
                progressCallback?.Invoke("Değişiklik tespit edilmedi, kütüphane güncel.", 100);
                return;
            }

            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var tx = connection.BeginTransaction();

                if (deletes.Count > 0)
                {
                    progressCallback?.Invoke($"Birleştirilen / güncellenen {deletes.Count:N0} eski kayıt temizleniyor...", 15);
                    for (int i = 0; i < deletes.Count; i += 400)
                    {
                        var chunk = deletes.Skip(i).Take(400).ToList();
                        using var delCmd = connection.CreateCommand();
                        delCmd.Transaction = tx;
                        var ph = new List<string>(chunk.Count);
                        for (int j = 0; j < chunk.Count; j++)
                        {
                            string pn = $"@did{j}";
                            ph.Add(pn);
                            delCmd.Parameters.AddWithValue(pn, chunk[j]);
                        }
                        delCmd.CommandText = $"DELETE FROM Channels WHERE Id IN ({string.Join(",", ph)})";
                        await delCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }

                if (upserts.Count > 0)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO Channels (Id, Name, Url, LogoUrl, GroupTitle, Category, Language, IsFavorite, AddedDate, SourceType, PlaylistUrl, ImdbId, Overview, BackdropUrl, [Cast], PersonalWatchCount, ViewersCount, EpgId, EpgUrl, UrlSpeeds, PreferredNameIndex, PreferredUrlIndex, PreferredLogoIndex, PreferredEpgIndex, IsWatched, IsVerified, LastPositionMs, IsEpgLocked, M3uLineNumber, RawM3uBlock, IsLocked, Notes, IsPremium, HttpUserAgent, HttpReferer, HttpCookie, HttpOrigin, ImdbRating, ReleaseYear) VALUES (@Id, @Name, @Url, @Logo, @Group, @Cat, @Lang, @Fav, @Date, @Src, @Playlist, @Imdb, @Overview, @Backdrop, @Cast, @Pwc, @Vc, @EpgId, @EpgUrl, @Us, @Pni, @Pui, @Pli, @Pei, @Watched, @Verified, @Lp, @EpgL, @M3uLine, @RawM3u, @Locked, @Notes, @Premium, @Ua, @Ref, @Cookie, @Origin, @Rating, @Year) ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name, Url=excluded.Url, LogoUrl=excluded.LogoUrl, GroupTitle=excluded.GroupTitle, Category=excluded.Category, Language=excluded.Language, IsFavorite=excluded.IsFavorite, ImdbId=excluded.ImdbId, Overview=excluded.Overview, BackdropUrl=excluded.BackdropUrl, [Cast]=excluded.Cast, PersonalWatchCount=excluded.PersonalWatchCount, ViewersCount=excluded.ViewersCount, EpgId=excluded.EpgId, EpgUrl=excluded.EpgUrl, UrlSpeeds=excluded.UrlSpeeds, PreferredNameIndex=excluded.PreferredNameIndex, PreferredUrlIndex=excluded.PreferredUrlIndex, PreferredLogoIndex=excluded.PreferredLogoIndex, PreferredEpgIndex=excluded.PreferredEpgIndex, IsWatched=excluded.IsWatched, IsVerified=excluded.IsVerified, LastPositionMs=excluded.LastPositionMs, IsEpgLocked=excluded.IsEpgLocked, M3uLineNumber=excluded.M3uLineNumber, RawM3uBlock=excluded.RawM3uBlock, IsLocked=excluded.IsLocked, Notes=excluded.Notes, IsPremium=excluded.IsPremium, HttpUserAgent=excluded.HttpUserAgent, HttpReferer=excluded.HttpReferer, HttpCookie=excluded.HttpCookie, HttpOrigin=excluded.HttpOrigin, ImdbRating=excluded.ImdbRating, ReleaseYear=excluded.ReleaseYear";

                    var pId = cmd.Parameters.Add("@Id", SqliteType.Text);
                    var pName = cmd.Parameters.Add("@Name", SqliteType.Text);
                    var pUrl = cmd.Parameters.Add("@Url", SqliteType.Text);
                    var pLogo = cmd.Parameters.Add("@Logo", SqliteType.Text);
                    var pGroup = cmd.Parameters.Add("@Group", SqliteType.Text);
                    var pCat = cmd.Parameters.Add("@Cat", SqliteType.Text);
                    var pLang = cmd.Parameters.Add("@Lang", SqliteType.Text);
                    var pFav = cmd.Parameters.Add("@Fav", SqliteType.Integer);
                    var pDate = cmd.Parameters.Add("@Date", SqliteType.Integer);
                    var pSrc = cmd.Parameters.Add("@Src", SqliteType.Text);
                    var pPlaylist = cmd.Parameters.Add("@Playlist", SqliteType.Text);
                    var pImdb = cmd.Parameters.Add("@Imdb", SqliteType.Text);
                    var pOverview = cmd.Parameters.Add("@Overview", SqliteType.Text);
                    var pBackdrop = cmd.Parameters.Add("@Backdrop", SqliteType.Text);
                    var pCast = cmd.Parameters.Add("@Cast", SqliteType.Text);
                    var pPwc = cmd.Parameters.Add("@Pwc", SqliteType.Integer);
                    var pVc = cmd.Parameters.Add("@Vc", SqliteType.Integer);
                    var pEpgId = cmd.Parameters.Add("@EpgId", SqliteType.Text);
                    var pEpgUrl = cmd.Parameters.Add("@EpgUrl", SqliteType.Text);
                    var pUs = cmd.Parameters.Add("@Us", SqliteType.Text);
                    var pPni = cmd.Parameters.Add("@Pni", SqliteType.Integer);
                    var pPui = cmd.Parameters.Add("@Pui", SqliteType.Integer);
                    var pPli = cmd.Parameters.Add("@Pli", SqliteType.Integer);
                    var pPei = cmd.Parameters.Add("@Pei", SqliteType.Integer);
                    var pWatched = cmd.Parameters.Add("@Watched", SqliteType.Integer);
                    var pVerified = cmd.Parameters.Add("@Verified", SqliteType.Integer);
                    var pLp = cmd.Parameters.Add("@Lp", SqliteType.Integer);
                    var pEpgL = cmd.Parameters.Add("@EpgL", SqliteType.Integer);
                    var pM3uLine = cmd.Parameters.Add("@M3uLine", SqliteType.Integer);
                    var pRawM3u = cmd.Parameters.Add("@RawM3u", SqliteType.Text);
                    var pLocked = cmd.Parameters.Add("@Locked", SqliteType.Integer);
                    var pNotes = cmd.Parameters.Add("@Notes", SqliteType.Text);
                    var pPremium = cmd.Parameters.Add("@Premium", SqliteType.Integer);
                    var pUa = cmd.Parameters.Add("@Ua", SqliteType.Text);
                    var pRef = cmd.Parameters.Add("@Ref", SqliteType.Text);
                    var pCookie = cmd.Parameters.Add("@Cookie", SqliteType.Text);
                    var pOrigin = cmd.Parameters.Add("@Origin", SqliteType.Text);
                    var pRating = cmd.Parameters.Add("@Rating", SqliteType.Text);
                    var pYear = cmd.Parameters.Add("@Year", SqliteType.Text);

                    int batchCounter = 0;
                    int totalChannels = upserts.Count;

                    foreach (var ch in upserts)
                    {
                        pId.Value = ch.Id ?? Guid.NewGuid().ToString("N");
                        pName.Value = ch.Name ?? "";
                        pUrl.Value = ch.Url ?? "";
                        pLogo.Value = ch.LogoUrl ?? "";
                        pGroup.Value = ch.GroupTitle ?? "";
                        pCat.Value = ch.Category ?? "TV";
                        pLang.Value = ch.Language ?? "und";
                        pFav.Value = ch.IsFavorite ? 1 : 0;
                        long unixDate = (ch.CreatedAt > DateTime.MinValue && ch.CreatedAt.Year >= 1970)
                            ? new DateTimeOffset(ch.CreatedAt.ToUniversalTime()).ToUnixTimeSeconds()
                            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        pDate.Value = unixDate;
                        pSrc.Value = ch.SourceType ?? "M3U";
                        pPlaylist.Value = ch.PlaylistUrl ?? "";
                        pImdb.Value = ch.ImdbId ?? "";
                        pOverview.Value = ch.Overview ?? "";
                        pBackdrop.Value = ch.BackdropUrl ?? "";
                        pCast.Value = ch.Cast ?? "";
                        pPwc.Value = ch.PersonalWatchCount;
                        pVc.Value = ch.ViewersCount;
                        pEpgId.Value = ch.EpgId ?? "";
                        pEpgUrl.Value = ch.EpgUrl ?? "";
                        pUs.Value = ch.UrlSpeeds ?? "";
                        pPni.Value = ch.PreferredNameIndex;
                        pPui.Value = ch.PreferredUrlIndex;
                        pPli.Value = ch.PreferredLogoIndex;
                        pPei.Value = ch.PreferredEpgIndex;
                        pWatched.Value = ch.IsWatched ? 1 : 0;
                        pVerified.Value = ch.IsVerified ? 1 : 0;
                        pLp.Value = ch.LastPositionMs;
                        pEpgL.Value = ch.IsEpgLocked ? 1 : 0;
                        pM3uLine.Value = ch.M3uLineNumber;
                        pRawM3u.Value = ch.RawM3uBlock ?? "";
                        pLocked.Value = ch.IsLocked ? 1 : 0;
                        pNotes.Value = ch.Notes ?? "";
                        pPremium.Value = ch.IsPremium ? 1 : 0;
                        pUa.Value = ch.HttpUserAgent ?? "";
                        pRef.Value = ch.HttpReferer ?? "";
                        pCookie.Value = ch.HttpCookie ?? "";
                        pOrigin.Value = ch.HttpOrigin ?? "";
                        pRating.Value = ch.ImdbRatingValue ?? "";
                        pYear.Value = ch.ReleaseYear ?? "";

                        cmd.ExecuteNonQuery();
                        batchCounter++;
                        if (batchCounter % 2000 == 0 || batchCounter == totalChannels)
                        {
                            double pct = 15.0 + ((double)batchCounter / totalChannels) * 84.0;
                            progressCallback?.Invoke($"Değişiklikler yazılıyor: {batchCounter:N0} / {totalChannels:N0}...", pct);
                        }
                    }
                }

                progressCallback?.Invoke("Kayıtlar onaylanıyor (COMMIT)...", 99);
                tx.Commit();
                LogService.LogInfo($"DeleteAndUpsertChannelsBatchAsync: COMMIT başarılı ({upserts.Count} eklendi/güncellendi, {deletes.Count} silindi).");
            }
            finally { _dbLock.Release(); }

            if (notifyUpdated)
            {
                DatabaseEngine.NotifyDatabaseUpdated();
            }
        }

        private static (int H1, int H2, int LenSum) ComputeSyncSignature(Channel ch)
        {
            var h1 = new HashCode();
            h1.Add(ch.Name, StringComparer.Ordinal);
            h1.Add(ch.Url, StringComparer.Ordinal);
            h1.Add(ch.LogoUrl, StringComparer.Ordinal);
            h1.Add(ch.GroupTitle, StringComparer.Ordinal);
            h1.Add(ch.Category, StringComparer.Ordinal);
            h1.Add(ch.Language, StringComparer.Ordinal);
            h1.Add(ch.IsFavorite);
            h1.Add(ch.SourceType, StringComparer.Ordinal);
            h1.Add(ch.PlaylistUrl, StringComparer.Ordinal);
            h1.Add(ch.EpgId, StringComparer.Ordinal);
            h1.Add(ch.EpgUrl, StringComparer.Ordinal);
            h1.Add(ch.PreferredNameIndex);
            h1.Add(ch.PreferredUrlIndex);
            h1.Add(ch.PreferredLogoIndex);
            h1.Add(ch.PreferredEpgIndex);
            h1.Add(ch.IsWatched);
            h1.Add(ch.IsVerified);
            h1.Add(ch.IsLocked);
            h1.Add(ch.IsPremium);

            var h2 = new HashCode();
            h2.Add(ch.ImdbId, StringComparer.Ordinal);
            h2.Add(ch.Overview, StringComparer.Ordinal);
            h2.Add(ch.BackdropUrl, StringComparer.Ordinal);
            h2.Add(ch.Cast, StringComparer.Ordinal);
            h2.Add(ch.PersonalWatchCount);
            h2.Add(ch.ViewersCount);
            h2.Add(ch.LastPositionMs);
            h2.Add(ch.IsEpgLocked);
            h2.Add(ch.M3uLineNumber);
            h2.Add(ch.RawM3uBlock, StringComparer.Ordinal);
            h2.Add(ch.Notes, StringComparer.Ordinal);
            h2.Add(ch.HttpUserAgent, StringComparer.Ordinal);
            h2.Add(ch.HttpReferer, StringComparer.Ordinal);
            h2.Add(ch.HttpCookie, StringComparer.Ordinal);
            h2.Add(ch.HttpOrigin, StringComparer.Ordinal);
            h2.Add(ch.ImdbRatingValue, StringComparer.Ordinal);
            h2.Add(ch.ReleaseYear, StringComparer.Ordinal);

            int lenSum = (ch.Name?.Length ?? 0) + (ch.Url?.Length ?? 0) + (ch.LogoUrl?.Length ?? 0) + (ch.RawM3uBlock?.Length ?? 0);
            return (h1.ToHashCode(), h2.ToHashCode(), lenSum);
        }

        public async Task SyncIncomingChannelsAsync(List<Channel> incoming, Action<string, double>? progressCallback = null)
        {
            if (incoming == null || incoming.Count == 0) return;

            try
            {
                progressCallback?.Invoke("Mevcut kütüphane taranıyor...", 10);
                var existing = await GetAllChannelsAsync();
                LogService.LogInfo($"SyncIncomingChannelsAsync: DB'de {existing.Count} mevcut kanal var, {incoming.Count} yeni kanal ekleniyor...");

                var originalSignatures = new Dictionary<string, (int H1, int H2, int LenSum)>(existing.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var exCh in existing)
                {
                    if (!string.IsNullOrEmpty(exCh.Id) && !originalSignatures.ContainsKey(exCh.Id))
                    {
                        originalSignatures[exCh.Id] = ComputeSyncSignature(exCh);
                    }
                }

                progressCallback?.Invoke($"Yayınlar karşılaştırılıyor ({incoming.Count:N0} yeni içerik)...", 25);
                // Preserve existing LogoUrl & PreferredLogoIndex if incoming channel has empty LogoUrl
                var existingMapById = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);
                var existingMapByUrl = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);
                var existingMapByName = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);

                foreach (var exCh in existing)
                {
                    if (!string.IsNullOrEmpty(exCh.Id) && !existingMapById.ContainsKey(exCh.Id))
                    {
                        existingMapById[exCh.Id] = exCh;
                    }
                    foreach (var u in exCh.GetUrlList())
                    {
                        if (!existingMapByUrl.ContainsKey(u)) existingMapByUrl[u] = exCh;
                    }
                    string clean = ChannelUtils.GetCleanName(exCh.Name ?? "");
                    if (!string.IsNullOrEmpty(clean) && !existingMapByName.ContainsKey(clean))
                    {
                        existingMapByName[clean] = exCh;
                    }
                }

                var updatedFromIncoming = new HashSet<Channel>();
                var migratedLegacyRows = new HashSet<Channel>();
                bool hasBuiltInArtiIncoming = incoming.Any(c =>
                    string.Equals(c.PlaylistUrl, "webstream://tr_artidijitalmedya", StringComparison.OrdinalIgnoreCase));

                foreach (var inCh in incoming)
                {
                    Channel? match = null;
                    if (!string.IsNullOrEmpty(inCh.Id) && existingMapById.TryGetValue(inCh.Id, out var idCandidate))
                    {
                        if (StreamMesh.Core.Media.ChannelAggregator.AreNamesCompatibleForCleanMerge(idCandidate, inCh))
                        {
                            match = idCandidate;
                        }
                        else
                        {
                            // Eski SHA1 Id çakışması: farklı isimli alakasız kanalların üzerine yazmayı önle
                            string rawIdentity = (inCh.PrimaryUrl ?? inCh.Url ?? inCh.Name ?? "").Trim().ToLowerInvariant();
                            byte[] rawHash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(rawIdentity));
                            inCh.Id = Convert.ToHexString(rawHash).ToLowerInvariant();
                        }
                    }
                    if (match == null)
                    {
                        foreach (var u in inCh.GetUrlList())
                        {
                            if (existingMapByUrl.TryGetValue(u, out match)) break;
                        }
                    }

                    bool isVerifiedWebLive =
                        !string.IsNullOrWhiteSpace(inCh.PlaylistUrl) &&
                        inCh.PlaylistUrl.StartsWith("webstream://", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(inCh.Category, "TV", StringComparison.OrdinalIgnoreCase) &&
                        inCh.IsVerified;

                    if (match == null && isVerifiedWebLive)
                    {
                        string inClean = ChannelUtils.GetCleanName(inCh.Name ?? "");
                        if (!string.IsNullOrEmpty(inClean))
                        {
                            match = existing.FirstOrDefault(exCh =>
                                string.Equals(exCh.Category, "TV", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(exCh.PlaylistUrl) &&
                                exCh.PlaylistUrl.StartsWith("webstream://", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(ChannelUtils.GetCleanName(exCh.Name ?? ""), inClean, StringComparison.OrdinalIgnoreCase) &&
                                (string.Equals(exCh.PlaylistUrl, inCh.PlaylistUrl, StringComparison.OrdinalIgnoreCase) ||
                                 exCh.PlaylistUrl.StartsWith("webstream://custom_", StringComparison.OrdinalIgnoreCase) ||
                                 (hasBuiltInArtiIncoming && (exCh.GroupTitle ?? "").Contains("artidijitalmedya", StringComparison.OrdinalIgnoreCase))));
                        }
                    }

                    if (match != null)
                    {
                        if (!string.IsNullOrWhiteSpace(match.LogoUrl))
                        {
                            if (string.IsNullOrWhiteSpace(inCh.LogoUrl))
                            {
                                inCh.LogoUrl = match.LogoUrl;
                                inCh.PreferredLogoIndex = match.PreferredLogoIndex;
                            }
                            else
                            {
                                inCh.AddAlternativeLogo(match.LogoUrl);
                            }
                        }

                        // Preserve user state & modifications
                        if (match.IsFavorite) inCh.IsFavorite = true;
                        if (match.IsWatched) inCh.IsWatched = true;
                        if (match.IsVerified) inCh.IsVerified = true;
                        if (match.IsLocked) inCh.IsLocked = true;
                        if (match.IsPremium) inCh.IsPremium = true;
                        if (match.IsEpgLocked) inCh.IsEpgLocked = true;
                        if (match.PersonalWatchCount > inCh.PersonalWatchCount) inCh.PersonalWatchCount = match.PersonalWatchCount;
                        if (match.LastPositionMs > inCh.LastPositionMs) inCh.LastPositionMs = match.LastPositionMs;
                        if (!string.IsNullOrWhiteSpace(match.Notes) && string.IsNullOrWhiteSpace(inCh.Notes)) inCh.Notes = match.Notes;
                        if (!string.IsNullOrWhiteSpace(match.HttpUserAgent) && string.IsNullOrWhiteSpace(inCh.HttpUserAgent)) inCh.HttpUserAgent = match.HttpUserAgent;
                        if (!string.IsNullOrWhiteSpace(match.HttpReferer) && string.IsNullOrWhiteSpace(inCh.HttpReferer)) inCh.HttpReferer = match.HttpReferer;
                        if (!string.IsNullOrWhiteSpace(match.HttpCookie) && string.IsNullOrWhiteSpace(inCh.HttpCookie)) inCh.HttpCookie = match.HttpCookie;
                        if (!string.IsNullOrWhiteSpace(match.HttpOrigin) && string.IsNullOrWhiteSpace(inCh.HttpOrigin)) inCh.HttpOrigin = match.HttpOrigin;
                        if (!string.IsNullOrWhiteSpace(match.ImdbRatingValue) && string.IsNullOrWhiteSpace(inCh.ImdbRatingValue)) inCh.ImdbRatingValue = match.ImdbRatingValue;
                        if (!string.IsNullOrWhiteSpace(match.ReleaseYear) && string.IsNullOrWhiteSpace(inCh.ReleaseYear)) inCh.ReleaseYear = match.ReleaseYear;

                        // Refresh stale Category/Language/Group on unlocked DB rows (since AggregateChannels keeps 'existing' first)
                        if (!match.IsLocked)
                        {
                            bool isForcedIncoming = string.Equals(inCh.Notes, "FORCE_CAT", StringComparison.OrdinalIgnoreCase);
                            bool isFirstUpdateForMatch = updatedFromIncoming.Add(match);

                            if ((isForcedIncoming || isFirstUpdateForMatch) && !string.IsNullOrWhiteSpace(inCh.Category))
                            {
                                match.Category = inCh.Category;
                            }

                            if (!string.IsNullOrWhiteSpace(inCh.Language) &&
                                !string.Equals(inCh.Language, "und", StringComparison.OrdinalIgnoreCase) &&
                                (isFirstUpdateForMatch || string.Equals(match.Language, "und", StringComparison.OrdinalIgnoreCase)))
                            {
                                match.Language = inCh.Language;
                            }

                            if (!string.IsNullOrWhiteSpace(inCh.GroupTitle) &&
                                (isFirstUpdateForMatch || string.IsNullOrWhiteSpace(match.GroupTitle) || string.Equals(match.GroupTitle, "Genel", StringComparison.OrdinalIgnoreCase)))
                            {
                                match.GroupTitle = inCh.GroupTitle;
                            }

                            // Restore un-mangled bare movie names if previously prefixed as "{GroupTitle} - {Name}" (e.g. "❖ YABANCI ❖ TR DB - 65")
                            if (!string.IsNullOrWhiteSpace(inCh.Name) &&
                                !string.IsNullOrWhiteSpace(match.GroupTitle) &&
                                match.Name.StartsWith(match.GroupTitle + " - ", StringComparison.OrdinalIgnoreCase) &&
                                !inCh.Name.StartsWith(match.GroupTitle + " - ", StringComparison.OrdinalIgnoreCase))
                            {
                                match.Name = inCh.Name;
                            }

                            // Replace legacy multi-source or slow webstream:// Live TV links with the newly verified direct stream URL
                            if (isVerifiedWebLive && isFirstUpdateForMatch && !string.IsNullOrWhiteSpace(inCh.Url))
                            {
                                if (!string.IsNullOrWhiteSpace(inCh.Id) && !string.Equals(match.Id, inCh.Id, StringComparison.OrdinalIgnoreCase))
                                {
                                    match.Id = inCh.Id;
                                    existingMapById[inCh.Id] = match;
                                }
                                match.Url = inCh.Url;
                                match.PreferredUrlIndex = 0;
                                match.SourceType = inCh.SourceType;
                                match.PlaylistUrl = inCh.PlaylistUrl;
                                if (!string.IsNullOrWhiteSpace(inCh.GroupTitle)) match.GroupTitle = inCh.GroupTitle;
                                match.HttpUserAgent = inCh.HttpUserAgent;
                                match.HttpReferer = inCh.HttpReferer;
                                match.HttpOrigin = inCh.HttpOrigin;
                                match.HttpCookie = inCh.HttpCookie;
                                match.IsVerified = true;
                                migratedLegacyRows.Add(match);
                            }
                        }
                    }
                }

                IEnumerable<Channel> filteredExisting = existing;
                if (hasBuiltInArtiIncoming)
                {
                    filteredExisting = existing.Where(exCh =>
                        migratedLegacyRows.Contains(exCh) ||
                        exCh.IsLocked ||
                        !(exCh.PlaylistUrl != null &&
                          exCh.PlaylistUrl.StartsWith("webstream://custom_", StringComparison.OrdinalIgnoreCase) &&
                          (exCh.GroupTitle ?? "").Contains("artidijitalmedya", StringComparison.OrdinalIgnoreCase)));
                }

                var combined = filteredExisting.Concat(incoming).ToList();
                progressCallback?.Invoke("Mükerrer yayınlar ayıklanıyor ve birleştiriliyor...", 45);
                var aggregated = ChannelAggregator.Instance.AggregateChannels(combined);

                var finalIdSet = new HashSet<string>(
                    aggregated.Where(c => !string.IsNullOrEmpty(c.Id)).Select(c => c.Id),
                    StringComparer.OrdinalIgnoreCase);
                var deleteIds = originalSignatures.Keys.Where(id => !finalIdSet.Contains(id)).ToList();
                var dirtyOrNewChannels = aggregated.Where(ch =>
                    string.IsNullOrEmpty(ch.Id) ||
                    !originalSignatures.TryGetValue(ch.Id, out var oldSig) ||
                    oldSig != ComputeSyncSignature(ch)).ToList();

                LogService.LogInfo($"SyncIncomingChannelsAsync: Artımlı eşitleme -> Toplam: {aggregated.Count}, Yazılacak/Güncellenecek: {dirtyOrNewChannels.Count}, Silinecek: {deleteIds.Count}.");

                await DeleteAndUpsertChannelsBatchAsync(dirtyOrNewChannels, deleteIds, notifyUpdated: false, (msg, pct) =>
                {
                    double mappedPct = 45.0 + (pct / 100.0) * 55.0;
                    progressCallback?.Invoke(msg, mappedPct);
                });
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.SyncIncomingChannelsAsync failed", ex);
            }
        }

        public async Task<int> AutoAggregateDatabaseAsync()
        {
            var existing = await GetAllChannelsAsync();
            if (existing.Count <= 1) return 0;

            var aggregated = ChannelAggregator.Instance.AggregateChannels(existing);
            int mergedCount = existing.Count - aggregated.Count;

            if (mergedCount > 0)
            {
                await SaveChannelsBatchAsync(aggregated, true);
            }

            return mergedCount;
        }

        public async Task<List<Channel>> GetSeriesEpisodesAsync(string seriesBaseName)
        {
            var list = new List<Channel>();
            if (string.IsNullOrEmpty(seriesBaseName)) return list;

            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = $"SELECT {FullChannelSelectColumns} FROM Channels WHERE Category='Dizi' AND (Name LIKE @q OR Name LIKE @q2)";
                    cmd.Parameters.AddWithValue("@q", seriesBaseName + "%");
                    cmd.Parameters.AddWithValue("@q2", "%" + seriesBaseName + "%");

                    using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var ch = MapReaderToChannel(reader);
                        if (ch.SeriesBaseName == seriesBaseName)
                        {
                            list.Add(ch);
                        }
                    }
                }
            }
            catch { }
            return list.OrderBy(c => c.SeasonNumber).ThenBy(c => c.EpisodeNumber).ToList();
        }

        public async Task<int> GetTotalChannelCountAsync()
        {
            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync();
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Channels";
                var res = await cmd.ExecuteScalarAsync();
                return res != null ? Convert.ToInt32(res) : 0;
            }
        }

        public async Task<(int Count, long MaxAddedDate, string Signature)> GetChannelsSignatureAsync()
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT COUNT(*),
                       IFNULL(MAX(AddedDate), 0),
                       CAST(IFNULL(SUM(IsFavorite), 0) AS INTEGER),
                       CAST(IFNULL(SUM(IsLocked), 0) AS INTEGER),
                       CAST(IFNULL(SUM(LastPositionMs), 0) AS INTEGER)
                FROM Channels";

            using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                int count = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                long maxAdded = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                long favSum = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                long lockSum = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
                long posSum = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
                string sig = $"{count}:{maxAdded}:{favSum}:{lockSum}:{posSum}";
                return (count, maxAdded, sig);
            }

            return (0, 0, "0:0:0:0:0");
        }

        public int GetChannelCountBySource(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return 0;
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                var cmd = connection.CreateCommand();
                string trimmed = url.Trim();

                // 1. Direct indexed match first (uses idx_channels_playlisturl, instant)
                cmd.CommandText = "SELECT COUNT(*) FROM Channels WHERE PlaylistUrl = @Url";
                cmd.Parameters.AddWithValue("@Url", trimmed);
                var res = cmd.ExecuteScalar();
                int count = res != null ? Convert.ToInt32(res) : 0;
                if (count > 0) return count;

                // 2. Fallback only if direct match returned 0
                string fileName = System.IO.Path.GetFileName(trimmed.Split('?')[0]);
                if (string.IsNullOrEmpty(fileName)) fileName = trimmed;

                cmd.CommandText = @"SELECT COUNT(*) FROM Channels 
                                    WHERE PlaylistUrl LIKE @LikeUrl 
                                       OR PlaylistUrl LIKE @LikeFile";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@LikeUrl", "%" + trimmed + "%");
                cmd.Parameters.AddWithValue("@LikeFile", "%" + fileName + "%");
                res = cmd.ExecuteScalar();
                return res != null ? Convert.ToInt32(res) : 0;
            }
        }

        public Dictionary<string, int> GetAllChannelCountsByPlaylist()
        {
            var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT PlaylistUrl, COUNT(*) FROM Channels WHERE PlaylistUrl IS NOT NULL AND PlaylistUrl != '' GROUP BY PlaylistUrl";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string pl = reader.GetString(0);
                    int cnt = reader.GetInt32(1);
                    dict[pl] = cnt;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"GetAllChannelCountsByPlaylist error: {ex.Message}");
            }
            return dict;
        }

        public List<Channel> GetChannelsBySource(string url)
        {
            var list = new List<Channel>();
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                var cmd = connection.CreateCommand();
                string trimmed = url.Trim();
                string fileName = System.IO.Path.GetFileName(trimmed.Split('?')[0]);
                if (string.IsNullOrEmpty(fileName)) fileName = trimmed;

                cmd.CommandText = $@"SELECT {FullChannelSelectColumns} FROM Channels 
                                    WHERE PlaylistUrl = @Url 
                                       OR PlaylistUrl LIKE @LikeUrl 
                                       OR PlaylistUrl LIKE @LikeFile";
                cmd.Parameters.AddWithValue("@Url", trimmed);
                cmd.Parameters.AddWithValue("@LikeUrl", "%" + trimmed + "%");
                cmd.Parameters.AddWithValue("@LikeFile", "%" + fileName + "%");
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(MapReaderToChannel(reader));
                }
            }
            return list;
        }

        public void DeleteChannelById(string channelId)
        {
            if (string.IsNullOrEmpty(channelId)) return;
            _dbLock.Wait();
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "DELETE FROM Channels WHERE Id = @id";
                cmd.Parameters.AddWithValue("@id", channelId);
                cmd.ExecuteNonQuery();
            }
            finally { _dbLock.Release(); }
        }

        public async Task DeleteChannelByIdAsync(string channelId)
        {
            if (string.IsNullOrEmpty(channelId)) return;
            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "DELETE FROM Channels WHERE Id = @id";
                cmd.Parameters.AddWithValue("@id", channelId);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            finally { _dbLock.Release(); }
        }

        public async Task DeleteChannelsAsync(List<string> ids)
        {
            if (ids == null || ids.Count == 0) return;
            await _dbLock.WaitAsync();
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    using var tx = connection.BeginTransaction();

                    for (int i = 0; i < ids.Count; i += 500)
                    {
                        var chunk = ids.Skip(i).Take(500).ToList();
                        var cmd = connection.CreateCommand();
                        cmd.Transaction = tx;

                        var placeholders = new List<string>();
                        for (int j = 0; j < chunk.Count; j++)
                        {
                            string pName = $"@id{j}";
                            placeholders.Add(pName);
                            cmd.Parameters.AddWithValue(pName, chunk[j]);
                        }

                        cmd.CommandText = $"DELETE FROM Channels WHERE Id IN ({string.Join(",", placeholders)})";
                        await cmd.ExecuteNonQueryAsync();
                    }
                    tx.Commit();
                }
            }
            finally { _dbLock.Release(); }
        }

        public async Task SaveChannelLogoAndPosAsync(Channel ch, bool notifyUpdated = false)
        {
            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync().ConfigureAwait(false);
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = "UPDATE Channels SET LogoUrl = @Logo, LastPositionMs = @Lp WHERE Id = @Id";
                    cmd.Parameters.AddWithValue("@Logo", ch.LogoUrl ?? "");
                    cmd.Parameters.AddWithValue("@Lp", ch.LastPositionMs);
                    cmd.Parameters.AddWithValue("@Id", ch.Id);
                    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            catch { }
            finally { _dbLock.Release(); }
            if (notifyUpdated)
            {
                DatabaseEngine.NotifyDatabaseUpdated();
            }
        }

        public async Task<bool> UpdateChannelFavoriteAsync(string id, bool isFavorite)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE Channels SET IsFavorite = @Fav WHERE Id = @Id";
                cmd.Parameters.AddWithValue("@Fav", isFavorite ? 1 : 0);
                cmd.Parameters.AddWithValue("@Id", id);
                int affected = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                if (affected > 0)
                {
                    DatabaseEngine.NotifyDatabaseUpdated();
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                LogService.LogError($"ChannelRepository.UpdateChannelFavoriteAsync failed for Id: {id}", ex);
                return false;
            }
            finally { _dbLock.Release(); }
        }

        public async Task<bool> UpdateChannelPositionAsync(string id, long lastPositionMs)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            long safePos = Math.Max(0, lastPositionMs);
            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE Channels SET LastPositionMs = @Lp, IsWatched = CASE WHEN @Lp > 0 THEN 1 ELSE IsWatched END WHERE Id = @Id";
                cmd.Parameters.AddWithValue("@Lp", safePos);
                cmd.Parameters.AddWithValue("@Id", id);
                int affected = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                return affected > 0;
            }
            catch (Exception ex)
            {
                LogService.LogError($"ChannelRepository.UpdateChannelPositionAsync failed for Id: {id}", ex);
                return false;
            }
            finally { _dbLock.Release(); }
        }

        public async Task CleanupDuplicatesAsync()
        {
            LogService.LogInfo("ChannelRepository: Global aggregation and cleanup starting...");
            try
            {
                await _dbLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    await connection.OpenAsync().ConfigureAwait(false);
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = @"
                        DELETE FROM Channels
                        WHERE Url IS NULL
                           OR length(trim(Url)) < 5
                           OR Url LIKE '%<%'
                           OR Url LIKE '%>%'
                           OR Url LIKE '%{%'
                           OR Url LIKE '%}%'
                           OR Url LIKE '%;%'
                           OR Url LIKE '%var %'
                           OR Url LIKE '%function%';
                    ";
                    int purged = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    if (purged > 0)
                    {
                        LogService.LogInfo($"ChannelRepository: Purged {purged} corrupt/non-stream channels from database.");
                    }
                }
                finally { _dbLock.Release(); }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository: Error cleaning corrupt channel rows", ex);
            }

            int merged = await AutoAggregateDatabaseAsync();
            LogService.LogInfo($"ChannelRepository: Global aggregation cleanup completed. Merged {merged} channels into existing cards.");
        }

        private Channel MapReaderToChannel(SqliteDataReader reader)
        {
            var ch = new Channel
            {
                Id = reader.IsDBNull(0) ? Guid.NewGuid().ToString() : reader.GetString(0),
                Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Url = reader.IsDBNull(2) ? "" : reader.GetString(2),
                LogoUrl = reader.IsDBNull(3) ? "" : reader.GetString(3),
                GroupTitle = reader.IsDBNull(4) ? "" : reader.GetString(4),
                Category = reader.IsDBNull(5) ? "TV" : reader.GetString(5),
                Language = reader.IsDBNull(6) ? "und" : reader.GetString(6),
                IsFavorite = !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                SourceType = reader.IsDBNull(9) ? "M3U" : reader.GetString(9),
                PlaylistUrl = reader.IsDBNull(10) ? "" : reader.GetString(10),
                ImdbId = reader.IsDBNull(11) ? "" : reader.GetString(11),
                Overview = reader.IsDBNull(12) ? "" : reader.GetString(12),
                BackdropUrl = reader.IsDBNull(13) ? "" : reader.GetString(13),
                Cast = reader.IsDBNull(14) ? "" : reader.GetString(14),
                PersonalWatchCount = reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
                ViewersCount = reader.IsDBNull(16) ? 0 : reader.GetInt32(16),
                EpgId = reader.IsDBNull(17) ? "" : reader.GetString(17),
                EpgUrl = reader.IsDBNull(18) ? "" : reader.GetString(18),
                UrlSpeeds = reader.IsDBNull(19) ? "" : reader.GetString(19),
                PreferredNameIndex = reader.IsDBNull(20) ? 0 : reader.GetInt32(20),
                PreferredUrlIndex = reader.IsDBNull(21) ? 0 : reader.GetInt32(21),
                PreferredLogoIndex = reader.IsDBNull(22) ? 0 : reader.GetInt32(22),
                PreferredEpgIndex = reader.IsDBNull(23) ? 0 : reader.GetInt32(23),
                IsWatched = !reader.IsDBNull(24) && reader.GetInt32(24) == 1,
                IsVerified = !reader.IsDBNull(25) && reader.GetInt32(25) == 1,
                LastPositionMs = (reader.FieldCount > 26 && !reader.IsDBNull(26)) ? reader.GetInt64(26) : 0,
                IsEpgLocked = (reader.FieldCount > 27 && !reader.IsDBNull(27)) && reader.GetInt32(27) == 1,
                M3uLineNumber = (reader.FieldCount > 28 && !reader.IsDBNull(28)) ? reader.GetInt32(28) : 0,
                RawM3uBlock = (reader.FieldCount > 29 && !reader.IsDBNull(29)) ? reader.GetString(29) : "",
                IsLocked = (reader.FieldCount > 30 && !reader.IsDBNull(30)) && reader.GetInt32(30) == 1,
                Notes = (reader.FieldCount > 31 && !reader.IsDBNull(31)) ? reader.GetString(31) : "",
                IsPremium = (reader.FieldCount > 32 && !reader.IsDBNull(32)) && reader.GetInt32(32) == 1,
                HttpUserAgent = (reader.FieldCount > 33 && !reader.IsDBNull(33)) ? reader.GetString(33) : "",
                HttpReferer = (reader.FieldCount > 34 && !reader.IsDBNull(34)) ? reader.GetString(34) : "",
                HttpCookie = (reader.FieldCount > 35 && !reader.IsDBNull(35)) ? reader.GetString(35) : "",
                HttpOrigin = (reader.FieldCount > 36 && !reader.IsDBNull(36)) ? reader.GetString(36) : "",
                ImdbRatingValue = (reader.FieldCount > 37 && !reader.IsDBNull(37)) ? reader.GetString(37) : "",
                ReleaseYear = (reader.FieldCount > 38 && !reader.IsDBNull(38)) ? reader.GetString(38) : ""
            };
            if (!reader.IsDBNull(8)) { try { ch.CreatedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8)).DateTime; } catch { } }
            return ch;
        }

        public async Task<List<string>> GetAllStreamUrlsForDiscoveryAsync()
        {
            var uniqueUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);

                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = @"
                            SELECT DISTINCT Url, PlaylistUrl
                            FROM Channels
                            WHERE Url LIKE '%/%/%/%'
                               OR Url LIKE '%get.php%'
                               OR Url LIKE '%player_api%'
                               OR Url LIKE '%panel_api%'
                               OR Url LIKE '%xmltv.php%'
                               OR Url LIKE '%username=%'
                               OR PlaylistUrl LIKE '%get.php%'
                               OR PlaylistUrl LIKE '%player_api%'
                               OR PlaylistUrl LIKE '%panel_api%'
                               OR PlaylistUrl LIKE '%username=%'";
                        using var reader = await cmd.ExecuteReaderAsync();
                        while (await reader.ReadAsync())
                        {
                            if (!reader.IsDBNull(0))
                            {
                                string u = reader.GetString(0);
                                if (!string.IsNullOrWhiteSpace(u)) uniqueUrls.Add(u);
                            }
                            if (!reader.IsDBNull(1))
                            {
                                string pu = reader.GetString(1);
                                if (!string.IsNullOrWhiteSpace(pu)) uniqueUrls.Add(pu);
                            }
                        }
                    }

                    try
                    {
                        using var srcCmd = connection.CreateCommand();
                        srcCmd.CommandText = "SELECT Url FROM M3uSources WHERE Url LIKE '%get.php%' OR Url LIKE '%player_api%' OR Url LIKE '%panel_api%' OR Url LIKE '%username=%'";
                        using var srcReader = await srcCmd.ExecuteReaderAsync();
                        while (await srcReader.ReadAsync())
                        {
                            if (!srcReader.IsDBNull(0))
                            {
                                string su = srcReader.GetString(0);
                                if (!string.IsNullOrWhiteSpace(su)) uniqueUrls.Add(su);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetAllStreamUrlsForDiscoveryAsync failed", ex);
            }
            return uniqueUrls.ToList();
        }

        public async Task<List<(string Url, string PlaylistUrl, string RawM3uBlock)>> GetStreamDiscoveryEntriesAsync()
        {
            var entries = new List<(string Url, string PlaylistUrl, string RawM3uBlock)>();
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);

                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = @"
                            SELECT DISTINCT Url, PlaylistUrl, RawM3uBlock
                            FROM Channels
                            WHERE Url LIKE '%/%/%/%'
                               OR Url LIKE '%get.php%'
                               OR Url LIKE '%player_api%'
                               OR Url LIKE '%panel_api%'
                               OR Url LIKE '%xmltv.php%'
                               OR Url LIKE '%username=%'
                               OR PlaylistUrl LIKE '%get.php%'
                               OR PlaylistUrl LIKE '%player_api%'
                               OR PlaylistUrl LIKE '%panel_api%'
                               OR PlaylistUrl LIKE '%username=%'";
                        using var reader = await cmd.ExecuteReaderAsync();
                        while (await reader.ReadAsync())
                        {
                            string u = reader.IsDBNull(0) ? "" : reader.GetString(0);
                            string pu = reader.IsDBNull(1) ? "" : reader.GetString(1);
                            string raw = reader.IsDBNull(2) ? "" : reader.GetString(2);
                            if (!string.IsNullOrWhiteSpace(u) || !string.IsNullOrWhiteSpace(pu))
                            {
                                entries.Add((u, pu, raw));
                            }
                        }
                    }

                    try
                    {
                        using var srcCmd = connection.CreateCommand();
                        srcCmd.CommandText = "SELECT Url FROM M3uSources WHERE Url LIKE '%get.php%' OR Url LIKE '%player_api%' OR Url LIKE '%panel_api%' OR Url LIKE '%username=%'";
                        using var srcReader = await srcCmd.ExecuteReaderAsync();
                        while (await srcReader.ReadAsync())
                        {
                            if (!srcReader.IsDBNull(0))
                            {
                                string su = srcReader.GetString(0);
                                if (!string.IsNullOrWhiteSpace(su)) entries.Add((su, "", ""));
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetStreamDiscoveryEntriesAsync failed", ex);
            }
            return entries;
        }

        public async Task<int> CountChannelsByAccountAsync(string hostWithPort, string username)
        {
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM Channels WHERE (Url LIKE @Host OR PlaylistUrl LIKE @Host) AND (Url LIKE @User OR PlaylistUrl LIKE @User)";
                    cmd.Parameters.AddWithValue("@Host", $"%{hostWithPort}%");
                    cmd.Parameters.AddWithValue("@User", $"%{username}%");
                    var result = await cmd.ExecuteScalarAsync();
                    return Convert.ToInt32(result);
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.CountChannelsByAccountAsync failed", ex);
                return 0;
            }
        }

        public async Task<List<Channel>> GetChannelsByAccountAsync(string hostWithPort, string username)
        {
            var list = new List<Channel>();
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    await connection.OpenAsync();
                    await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = $"SELECT {FullChannelSelectColumns} FROM Channels WHERE (Url LIKE @Host OR PlaylistUrl LIKE @Host) AND (Url LIKE @User OR PlaylistUrl LIKE @User)";
                    cmd.Parameters.AddWithValue("@Host", $"%{hostWithPort}%");
                    cmd.Parameters.AddWithValue("@User", $"%{username}%");
                    using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        list.Add(MapReaderToChannel(reader));
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("ChannelRepository.GetChannelsByAccountAsync failed", ex);
            }
            return list;
        }

        private void AddChannelParameters(SqliteCommand cmd, Channel ch)
        {
            cmd.Parameters.AddWithValue("@Id", ch.Id); cmd.Parameters.AddWithValue("@Name", ch.Name); cmd.Parameters.AddWithValue("@Url", ch.Url);
            cmd.Parameters.AddWithValue("@Logo", ch.LogoUrl); cmd.Parameters.AddWithValue("@Group", ch.GroupTitle); cmd.Parameters.AddWithValue("@Cat", ch.Category);
            cmd.Parameters.AddWithValue("@Lang", ch.Language); cmd.Parameters.AddWithValue("@Fav", ch.IsFavorite ? 1 : 0);
            long unixDate = (ch.CreatedAt > DateTime.MinValue && ch.CreatedAt.Year >= 1970)
                ? new DateTimeOffset(ch.CreatedAt.ToUniversalTime()).ToUnixTimeSeconds()
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            cmd.Parameters.AddWithValue("@Date", unixDate); cmd.Parameters.AddWithValue("@Src", ch.SourceType);
            cmd.Parameters.AddWithValue("@Playlist", ch.PlaylistUrl); cmd.Parameters.AddWithValue("@Imdb", ch.ImdbId); cmd.Parameters.AddWithValue("@Overview", ch.Overview);
            cmd.Parameters.AddWithValue("@Backdrop", ch.BackdropUrl); cmd.Parameters.AddWithValue("@Cast", ch.Cast);
            cmd.Parameters.AddWithValue("@Pwc", ch.PersonalWatchCount); cmd.Parameters.AddWithValue("@Vc", ch.ViewersCount);
            cmd.Parameters.AddWithValue("@EpgId", ch.EpgId ?? ""); cmd.Parameters.AddWithValue("@EpgUrl", ch.EpgUrl ?? "");
            cmd.Parameters.AddWithValue("@Us", ch.UrlSpeeds ?? "");
            cmd.Parameters.AddWithValue("@Pni", ch.PreferredNameIndex);
            cmd.Parameters.AddWithValue("@Pui", ch.PreferredUrlIndex);
            cmd.Parameters.AddWithValue("@Pli", ch.PreferredLogoIndex);
            cmd.Parameters.AddWithValue("@Pei", ch.PreferredEpgIndex);
            cmd.Parameters.AddWithValue("@Watched", ch.IsWatched ? 1 : 0);
            cmd.Parameters.AddWithValue("@Verified", ch.IsVerified ? 1 : 0);
            cmd.Parameters.AddWithValue("@Lp", ch.LastPositionMs);
            cmd.Parameters.AddWithValue("@EpgL", ch.IsEpgLocked ? 1 : 0);
            cmd.Parameters.AddWithValue("@M3uLine", ch.M3uLineNumber);
            cmd.Parameters.AddWithValue("@RawM3u", ch.RawM3uBlock ?? "");
            cmd.Parameters.AddWithValue("@Locked", ch.IsLocked ? 1 : 0);
            cmd.Parameters.AddWithValue("@Notes", ch.Notes ?? "");
            cmd.Parameters.AddWithValue("@Premium", ch.IsPremium ? 1 : 0);
            cmd.Parameters.AddWithValue("@Ua", ch.HttpUserAgent ?? "");
            cmd.Parameters.AddWithValue("@Ref", ch.HttpReferer ?? "");
            cmd.Parameters.AddWithValue("@Cookie", ch.HttpCookie ?? "");
            cmd.Parameters.AddWithValue("@Origin", ch.HttpOrigin ?? "");
            cmd.Parameters.AddWithValue("@Rating", ch.ImdbRatingValue ?? "");
            cmd.Parameters.AddWithValue("@Year", ch.ReleaseYear ?? "");
        }

        private class ChannelBackupSnapshot
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Url { get; set; } = "";
            public string LogoUrl { get; set; } = "";
            public string GroupTitle { get; set; } = "";
            public string Category { get; set; } = "TV";
            public string Language { get; set; } = "und";
            public bool IsFavorite { get; set; }
            public long AddedDate { get; set; }
            public string SourceType { get; set; } = "M3U";
            public string PlaylistUrl { get; set; } = "";
            public string ImdbId { get; set; } = "";
            public string Overview { get; set; } = "";
            public string BackdropUrl { get; set; } = "";
            public string Cast { get; set; } = "";
            public int PersonalWatchCount { get; set; }
            public int ViewersCount { get; set; }
            public string EpgId { get; set; } = "";
            public string EpgUrl { get; set; } = "";
            public bool IsWatched { get; set; }
            public bool IsVerified { get; set; }
            public long LastPositionMs { get; set; }
            public bool IsEpgLocked { get; set; }
            public int M3uLineNumber { get; set; }
            public string RawM3uBlock { get; set; } = "";
            public bool IsLocked { get; set; }
            public string Notes { get; set; } = "";
            public bool IsPremium { get; set; }
            public string HttpUserAgent { get; set; } = "";
            public string HttpReferer { get; set; } = "";
            public string HttpCookie { get; set; } = "";
            public string HttpOrigin { get; set; } = "";
            public string ImdbRating { get; set; } = "";
            public string ReleaseYear { get; set; } = "";
        }

        public async Task<(int updated, int deleted)> ApplyClassificationBatchAsync(
            string batchId,
            List<Channel> updatedChannels,
            List<string> deleteIds,
            bool createBackup = true)
        {
            int updatedCount = 0;
            int deletedCount = 0;

            var updateList = updatedChannels ?? new List<Channel>();
            var removeList = (deleteIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (updateList.Count == 0 && removeList.Count == 0) return (0, 0);

            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);
                using var tx = connection.BeginTransaction();

                var allTargetIds = updateList.Select(c => c.Id)
                    .Concat(removeList)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (createBackup && allTargetIds.Count > 0)
                {
                    // Keep only last 3 batches to avoid DB bloat
                    using (var pruneCmd = connection.CreateCommand())
                    {
                        pruneCmd.Transaction = tx;
                        pruneCmd.CommandText = @"
                            DELETE FROM ChannelClassificationBackups
                            WHERE BatchId NOT IN (
                                SELECT BatchId FROM (
                                    SELECT BatchId, MAX(CreatedAt) AS MaxTs
                                    FROM ChannelClassificationBackups
                                    GROUP BY BatchId
                                    ORDER BY MaxTs DESC
                                    LIMIT 2
                                )
                            )";
                        await pruneCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }

                    long nowTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    using var insBak = connection.CreateCommand();
                    insBak.Transaction = tx;
                    insBak.CommandText = "INSERT OR REPLACE INTO ChannelClassificationBackups (BatchId, ChannelId, ChannelJson, CreatedAt) VALUES (@bid, @cid, @json, @ts)";
                    var pBid = insBak.Parameters.Add("@bid", SqliteType.Text);
                    var pCid = insBak.Parameters.Add("@cid", SqliteType.Text);
                    var pJson = insBak.Parameters.Add("@json", SqliteType.Text);
                    var pTs = insBak.Parameters.Add("@ts", SqliteType.Integer);

                    for (int i = 0; i < allTargetIds.Count; i += 400)
                    {
                        var chunk = allTargetIds.Skip(i).Take(400).ToList();
                        using var selCmd = connection.CreateCommand();
                        selCmd.Transaction = tx;
                        var ph = new List<string>();
                        for (int j = 0; j < chunk.Count; j++)
                        {
                            string pn = $"@id{j}";
                            ph.Add(pn);
                            selCmd.Parameters.AddWithValue(pn, chunk[j]);
                        }
                        selCmd.CommandText = $"SELECT {FullChannelSelectColumns} FROM Channels WHERE Id IN ({string.Join(",", ph)})";
                        using var reader = await selCmd.ExecuteReaderAsync().ConfigureAwait(false);
                        while (await reader.ReadAsync().ConfigureAwait(false))
                        {
                            var snap = new ChannelBackupSnapshot
                            {
                                Id = reader.IsDBNull(0) ? "" : reader.GetString(0),
                                Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                                Url = reader.IsDBNull(2) ? "" : reader.GetString(2),
                                LogoUrl = reader.IsDBNull(3) ? "" : reader.GetString(3),
                                GroupTitle = reader.IsDBNull(4) ? "" : reader.GetString(4),
                                Category = reader.IsDBNull(5) ? "TV" : reader.GetString(5),
                                Language = reader.IsDBNull(6) ? "und" : reader.GetString(6),
                                IsFavorite = !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                                AddedDate = reader.IsDBNull(8) ? nowTs : reader.GetInt64(8),
                                SourceType = reader.IsDBNull(9) ? "M3U" : reader.GetString(9),
                                PlaylistUrl = reader.IsDBNull(10) ? "" : reader.GetString(10),
                                ImdbId = reader.IsDBNull(11) ? "" : reader.GetString(11),
                                Overview = reader.IsDBNull(12) ? "" : reader.GetString(12),
                                BackdropUrl = reader.IsDBNull(13) ? "" : reader.GetString(13),
                                Cast = reader.IsDBNull(14) ? "" : reader.GetString(14),
                                PersonalWatchCount = reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
                                ViewersCount = reader.IsDBNull(16) ? 0 : reader.GetInt32(16),
                                EpgId = reader.IsDBNull(17) ? "" : reader.GetString(17),
                                EpgUrl = reader.IsDBNull(18) ? "" : reader.GetString(18),
                                IsWatched = !reader.IsDBNull(24) && reader.GetInt32(24) == 1,
                                IsVerified = !reader.IsDBNull(25) && reader.GetInt32(25) == 1,
                                LastPositionMs = (reader.FieldCount > 26 && !reader.IsDBNull(26)) ? reader.GetInt64(26) : 0,
                                IsEpgLocked = (reader.FieldCount > 27 && !reader.IsDBNull(27)) && reader.GetInt32(27) == 1,
                                M3uLineNumber = (reader.FieldCount > 28 && !reader.IsDBNull(28)) ? reader.GetInt32(28) : 0,
                                RawM3uBlock = (reader.FieldCount > 29 && !reader.IsDBNull(29)) ? reader.GetString(29) : "",
                                IsLocked = (reader.FieldCount > 30 && !reader.IsDBNull(30)) && reader.GetInt32(30) == 1,
                                Notes = (reader.FieldCount > 31 && !reader.IsDBNull(31)) ? reader.GetString(31) : "",
                                IsPremium = (reader.FieldCount > 32 && !reader.IsDBNull(32)) && reader.GetInt32(32) == 1,
                                HttpUserAgent = (reader.FieldCount > 33 && !reader.IsDBNull(33)) ? reader.GetString(33) : "",
                                HttpReferer = (reader.FieldCount > 34 && !reader.IsDBNull(34)) ? reader.GetString(34) : "",
                                HttpCookie = (reader.FieldCount > 35 && !reader.IsDBNull(35)) ? reader.GetString(35) : "",
                                HttpOrigin = (reader.FieldCount > 36 && !reader.IsDBNull(36)) ? reader.GetString(36) : "",
                                ImdbRating = (reader.FieldCount > 37 && !reader.IsDBNull(37)) ? reader.GetString(37) : "",
                                ReleaseYear = (reader.FieldCount > 38 && !reader.IsDBNull(38)) ? reader.GetString(38) : ""
                            };

                            pBid.Value = batchId;
                            pCid.Value = snap.Id;
                            pJson.Value = Newtonsoft.Json.JsonConvert.SerializeObject(snap);
                            pTs.Value = nowTs;
                            await insBak.ExecuteNonQueryAsync().ConfigureAwait(false);
                        }
                    }
                }

                if (updateList.Count > 0)
                {
                    using var updCmd = connection.CreateCommand();
                    updCmd.Transaction = tx;
                    updCmd.CommandText = @"
                        UPDATE Channels
                        SET Name = @name,
                            GroupTitle = @grp,
                            Category = @cat,
                            Language = @lang,
                            LogoUrl = @logo,
                            EpgId = @epg,
                            ReleaseYear = @year
                        WHERE Id = @id";
                    var pName = updCmd.Parameters.Add("@name", SqliteType.Text);
                    var pGrp = updCmd.Parameters.Add("@grp", SqliteType.Text);
                    var pCat = updCmd.Parameters.Add("@cat", SqliteType.Text);
                    var pLang = updCmd.Parameters.Add("@lang", SqliteType.Text);
                    var pLogo = updCmd.Parameters.Add("@logo", SqliteType.Text);
                    var pEpg = updCmd.Parameters.Add("@epg", SqliteType.Text);
                    var pYear = updCmd.Parameters.Add("@year", SqliteType.Text);
                    var pId = updCmd.Parameters.Add("@id", SqliteType.Text);

                    var deleteSet = new HashSet<string>(removeList, StringComparer.OrdinalIgnoreCase);
                    foreach (var ch in updateList)
                    {
                        if (string.IsNullOrWhiteSpace(ch.Id) || deleteSet.Contains(ch.Id)) continue;
                        pName.Value = ch.Name ?? "";
                        pGrp.Value = ch.GroupTitle ?? "Genel";
                        pCat.Value = ch.Category ?? "TV";
                        pLang.Value = string.IsNullOrWhiteSpace(ch.Language) ? "und" : ch.Language;
                        pLogo.Value = ch.LogoUrl ?? "";
                        pEpg.Value = ch.EpgId ?? "";
                        pYear.Value = ch.ReleaseYear ?? "";
                        pId.Value = ch.Id;
                        updatedCount += await updCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }

                if (removeList.Count > 0)
                {
                    for (int i = 0; i < removeList.Count; i += 400)
                    {
                        var chunk = removeList.Skip(i).Take(400).ToList();
                        using var delCmd = connection.CreateCommand();
                        delCmd.Transaction = tx;
                        var ph = new List<string>();
                        for (int j = 0; j < chunk.Count; j++)
                        {
                            string pn = $"@did{j}";
                            ph.Add(pn);
                            delCmd.Parameters.AddWithValue(pn, chunk[j]);
                        }
                        delCmd.CommandText = $"DELETE FROM Channels WHERE Id IN ({string.Join(",", ph)})";
                        deletedCount += await delCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }

                tx.Commit();
            }
            finally { _dbLock.Release(); }

            if (updatedCount > 0 || deletedCount > 0)
            {
                DatabaseEngine.NotifyDatabaseUpdated();
            }

            return (updatedCount, deletedCount);
        }

        public async Task<int> RollbackLastClassificationBatchAsync()
        {
            int restored = 0;
            await _dbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await DatabaseSchemaMigrator.ApplyConnectionPragmasAsync(connection).ConfigureAwait(false);

                string latestBatchId = "";
                using (var findCmd = connection.CreateCommand())
                {
                    findCmd.CommandText = "SELECT BatchId FROM ChannelClassificationBackups ORDER BY CreatedAt DESC LIMIT 1";
                    latestBatchId = findCmd.ExecuteScalar()?.ToString() ?? "";
                }

                if (string.IsNullOrWhiteSpace(latestBatchId)) return 0;

                var snapshots = new List<ChannelBackupSnapshot>();
                using (var readCmd = connection.CreateCommand())
                {
                    readCmd.CommandText = "SELECT ChannelJson FROM ChannelClassificationBackups WHERE BatchId = @bid";
                    readCmd.Parameters.AddWithValue("@bid", latestBatchId);
                    using var reader = await readCmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await reader.ReadAsync().ConfigureAwait(false))
                    {
                        string json = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        if (string.IsNullOrWhiteSpace(json)) continue;
                        try
                        {
                            var snap = Newtonsoft.Json.JsonConvert.DeserializeObject<ChannelBackupSnapshot>(json);
                            if (snap != null && !string.IsNullOrWhiteSpace(snap.Id))
                            {
                                snapshots.Add(snap);
                            }
                        }
                        catch { }
                    }
                }

                if (snapshots.Count == 0) return 0;

                using var tx = connection.BeginTransaction();
                using (var restoreCmd = connection.CreateCommand())
                {
                    restoreCmd.Transaction = tx;
                    restoreCmd.CommandText = @"
                        INSERT INTO Channels (Id, Name, Url, LogoUrl, GroupTitle, Category, Language, IsFavorite, AddedDate, SourceType, PlaylistUrl, ImdbId, Overview, BackdropUrl, [Cast], PersonalWatchCount, ViewersCount, EpgId, EpgUrl, IsWatched, IsVerified, LastPositionMs, IsEpgLocked, M3uLineNumber, RawM3uBlock, IsLocked, Notes, IsPremium, HttpUserAgent, HttpReferer, HttpCookie, HttpOrigin, ImdbRating, ReleaseYear)
                        VALUES (@Id, @Name, @Url, @Logo, @Group, @Cat, @Lang, @Fav, @Date, @Src, @Playlist, @Imdb, @Overview, @Backdrop, @Cast, @Pwc, @Vc, @EpgId, @EpgUrl, @Watched, @Verified, @Lp, @EpgL, @M3uLine, @RawM3u, @Locked, @Notes, @Premium, @Ua, @Ref, @Cookie, @Origin, @Rating, @Year)
                        ON CONFLICT(Id) DO UPDATE SET
                            Name = excluded.Name,
                            Url = excluded.Url,
                            LogoUrl = excluded.LogoUrl,
                            GroupTitle = excluded.GroupTitle,
                            Category = excluded.Category,
                            Language = excluded.Language,
                            IsFavorite = excluded.IsFavorite,
                            ImdbId = excluded.ImdbId,
                            Overview = excluded.Overview,
                            BackdropUrl = excluded.BackdropUrl,
                            [Cast] = excluded.Cast,
                            EpgId = excluded.EpgId,
                            ReleaseYear = excluded.ReleaseYear";

                    var pId = restoreCmd.Parameters.Add("@Id", SqliteType.Text);
                    var pName = restoreCmd.Parameters.Add("@Name", SqliteType.Text);
                    var pUrl = restoreCmd.Parameters.Add("@Url", SqliteType.Text);
                    var pLogo = restoreCmd.Parameters.Add("@Logo", SqliteType.Text);
                    var pGroup = restoreCmd.Parameters.Add("@Group", SqliteType.Text);
                    var pCat = restoreCmd.Parameters.Add("@Cat", SqliteType.Text);
                    var pLang = restoreCmd.Parameters.Add("@Lang", SqliteType.Text);
                    var pFav = restoreCmd.Parameters.Add("@Fav", SqliteType.Integer);
                    var pDate = restoreCmd.Parameters.Add("@Date", SqliteType.Integer);
                    var pSrc = restoreCmd.Parameters.Add("@Src", SqliteType.Text);
                    var pPlaylist = restoreCmd.Parameters.Add("@Playlist", SqliteType.Text);
                    var pImdb = restoreCmd.Parameters.Add("@Imdb", SqliteType.Text);
                    var pOverview = restoreCmd.Parameters.Add("@Overview", SqliteType.Text);
                    var pBackdrop = restoreCmd.Parameters.Add("@Backdrop", SqliteType.Text);
                    var pCast = restoreCmd.Parameters.Add("@Cast", SqliteType.Text);
                    var pPwc = restoreCmd.Parameters.Add("@Pwc", SqliteType.Integer);
                    var pVc = restoreCmd.Parameters.Add("@Vc", SqliteType.Integer);
                    var pEpgId = restoreCmd.Parameters.Add("@EpgId", SqliteType.Text);
                    var pEpgUrl = restoreCmd.Parameters.Add("@EpgUrl", SqliteType.Text);
                    var pWatched = restoreCmd.Parameters.Add("@Watched", SqliteType.Integer);
                    var pVerified = restoreCmd.Parameters.Add("@Verified", SqliteType.Integer);
                    var pLp = restoreCmd.Parameters.Add("@Lp", SqliteType.Integer);
                    var pEpgL = restoreCmd.Parameters.Add("@EpgL", SqliteType.Integer);
                    var pM3uLine = restoreCmd.Parameters.Add("@M3uLine", SqliteType.Integer);
                    var pRawM3u = restoreCmd.Parameters.Add("@RawM3u", SqliteType.Text);
                    var pLocked = restoreCmd.Parameters.Add("@Locked", SqliteType.Integer);
                    var pNotes = restoreCmd.Parameters.Add("@Notes", SqliteType.Text);
                    var pPremium = restoreCmd.Parameters.Add("@Premium", SqliteType.Integer);
                    var pUa = restoreCmd.Parameters.Add("@Ua", SqliteType.Text);
                    var pRef = restoreCmd.Parameters.Add("@Ref", SqliteType.Text);
                    var pCookie = restoreCmd.Parameters.Add("@Cookie", SqliteType.Text);
                    var pOrigin = restoreCmd.Parameters.Add("@Origin", SqliteType.Text);
                    var pRating = restoreCmd.Parameters.Add("@Rating", SqliteType.Text);
                    var pYear = restoreCmd.Parameters.Add("@Year", SqliteType.Text);

                    foreach (var s in snapshots)
                    {
                        pId.Value = s.Id;
                        pName.Value = s.Name ?? "";
                        pUrl.Value = s.Url ?? "";
                        pLogo.Value = s.LogoUrl ?? "";
                        pGroup.Value = s.GroupTitle ?? "Genel";
                        pCat.Value = s.Category ?? "TV";
                        pLang.Value = s.Language ?? "und";
                        pFav.Value = s.IsFavorite ? 1 : 0;
                        pDate.Value = s.AddedDate;
                        pSrc.Value = s.SourceType ?? "M3U";
                        pPlaylist.Value = s.PlaylistUrl ?? "";
                        pImdb.Value = s.ImdbId ?? "";
                        pOverview.Value = s.Overview ?? "";
                        pBackdrop.Value = s.BackdropUrl ?? "";
                        pCast.Value = s.Cast ?? "";
                        pPwc.Value = s.PersonalWatchCount;
                        pVc.Value = s.ViewersCount;
                        pEpgId.Value = s.EpgId ?? "";
                        pEpgUrl.Value = s.EpgUrl ?? "";
                        pWatched.Value = s.IsWatched ? 1 : 0;
                        pVerified.Value = s.IsVerified ? 1 : 0;
                        pLp.Value = s.LastPositionMs;
                        pEpgL.Value = s.IsEpgLocked ? 1 : 0;
                        pM3uLine.Value = s.M3uLineNumber;
                        pRawM3u.Value = s.RawM3uBlock ?? "";
                        pLocked.Value = s.IsLocked ? 1 : 0;
                        pNotes.Value = s.Notes ?? "";
                        pPremium.Value = s.IsPremium ? 1 : 0;
                        pUa.Value = s.HttpUserAgent ?? "";
                        pRef.Value = s.HttpReferer ?? "";
                        pCookie.Value = s.HttpCookie ?? "";
                        pOrigin.Value = s.HttpOrigin ?? "";
                        pRating.Value = s.ImdbRating ?? "";
                        pYear.Value = s.ReleaseYear ?? "";
                        restored += await restoreCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }

                using (var delBak = connection.CreateCommand())
                {
                    delBak.Transaction = tx;
                    delBak.CommandText = "DELETE FROM ChannelClassificationBackups WHERE BatchId = @bid";
                    delBak.Parameters.AddWithValue("@bid", latestBatchId);
                    await delBak.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                tx.Commit();
            }
            finally { _dbLock.Release(); }

            if (restored > 0) DatabaseEngine.NotifyDatabaseUpdated();
            return restored;
        }

        public bool HasAnyClassificationBackup()
        {
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM ChannelClassificationBackups";
                return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
