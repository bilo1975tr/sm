using System;
using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Database.Repositories
{
    public class SettingsRepository
    {
        private readonly string _connectionString;
        private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _writeLock = new();

        public SettingsRepository(string connectionString)
        {
            _connectionString = connectionString;
        }

        public string GetSetting(string key, string defaultValue = "")
        {
            if (string.IsNullOrEmpty(key)) return defaultValue;
            if (_cache.TryGetValue(key, out string? cachedValue))
            {
                return cachedValue;
            }

            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT Value FROM AppSettings WHERE Key=@k";
                cmd.Parameters.AddWithValue("@k", key);
                var res = cmd.ExecuteScalar();
                if (res != null && res != DBNull.Value)
                {
                    string val = res.ToString() ?? defaultValue;
                    _cache[key] = val;
                    return val;
                }
                return defaultValue;
            }
            catch (Exception ex)
            {
                if (!ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                {
                    LogService.LogError($"SettingsRepository: Error getting setting '{key}'", ex);
                }
                return defaultValue;
            }
        }

        public void SetSetting(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return;
            string safeVal = value ?? "";
            try
            {
                lock (_writeLock)
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "INSERT INTO AppSettings (Key, Value) VALUES (@k, @v) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
                    cmd.Parameters.AddWithValue("@k", key);
                    cmd.Parameters.AddWithValue("@v", safeVal);
                    cmd.ExecuteNonQuery();
                    _cache[key] = safeVal;
                }
            }
            catch (Exception ex)
            {
                LogService.LogError($"SettingsRepository: Error setting '{key}'", ex);
            }
        }

        public (int count, DateTime date) GetDailyQueryStats()
        {
            string dateStr = GetSetting("DailyQueryDate", DateTime.Today.ToString("o"));
            int count = 0;
            int.TryParse(GetSetting("DailyQueryCount", "0"), out count);

            if (DateTime.TryParse(dateStr, out DateTime parsedDate) && parsedDate.Date != DateTime.Today)
            {
                count = 0;
                SetSetting("DailyQueryDate", DateTime.Today.ToString("o"));
                SetSetting("DailyQueryCount", "0");
            }
            return (count, DateTime.Today);
        }

        public void IncrementDailyQueryCount()
        {
            var stats = GetDailyQueryStats();
            SetSetting("DailyQueryCount", (stats.count + 1).ToString());
        }
    }
}
