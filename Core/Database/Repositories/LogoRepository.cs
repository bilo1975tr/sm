using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace StreamMesh.Core.Database.Repositories
{
    public class LogoRepository
    {
        private readonly string _connectionString;

        public LogoRepository(string connectionString)
        {
            _connectionString = connectionString;
        }

        public void UpdateLogoIndex(List<(string key, string file)> items)
        {
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var trans = connection.BeginTransaction();
                var cmd = connection.CreateCommand();
                cmd.CommandText = "INSERT OR REPLACE INTO LogoIndex (Key, FileName) VALUES (@k, @f)";
                var pk = cmd.Parameters.Add("@k", SqliteType.Text);
                var pf = cmd.Parameters.Add("@f", SqliteType.Text);
                foreach (var item in items) { pk.Value = item.key; pf.Value = item.file; cmd.ExecuteNonQuery(); }
                trans.Commit();
            }
        }

        public Dictionary<string, string> GetAllLogoIndex()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var connection = new SqliteConnection(_connectionString))
                {
                    connection.Open();
                    DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT Key, FileName FROM LogoIndex";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string k = reader.GetString(0);
                        string f = reader.GetString(1);
                        if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(f))
                        {
                            dict[k] = f;
                        }
                    }
                }
            }
            catch { }
            return dict;
        }

        public string? FindLogoInIndex(string key)
        {
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT FileName FROM LogoIndex WHERE Key = @k";
                cmd.Parameters.AddWithValue("@k", key);
                return cmd.ExecuteScalar()?.ToString();
            }
        }

        public void ReplaceIptvOrgChannels(List<IptvOrgChannelRecord> records)
        {
            if (records == null || records.Count == 0) return;

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
            using var trans = connection.BeginTransaction();

            using (var clearCmd = connection.CreateCommand())
            {
                clearCmd.Transaction = trans;
                clearCmd.CommandText = "DELETE FROM IptvOrgChannels";
                clearCmd.ExecuteNonQuery();
            }

            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = trans;
                cmd.CommandText = @"
                    INSERT OR REPLACE INTO IptvOrgChannels
                    (ChannelId, Name, AltNames, CountryCode, Languages, Category, Network, LogoUrl, IsRadio, IsNsfw, NormalizedKeys)
                    VALUES (@id, @name, @alts, @country, @langs, @cat, @net, @logo, @radio, @nsfw, @keys)";

                var pId = cmd.Parameters.Add("@id", SqliteType.Text);
                var pName = cmd.Parameters.Add("@name", SqliteType.Text);
                var pAlts = cmd.Parameters.Add("@alts", SqliteType.Text);
                var pCountry = cmd.Parameters.Add("@country", SqliteType.Text);
                var pLangs = cmd.Parameters.Add("@langs", SqliteType.Text);
                var pCat = cmd.Parameters.Add("@cat", SqliteType.Text);
                var pNet = cmd.Parameters.Add("@net", SqliteType.Text);
                var pLogo = cmd.Parameters.Add("@logo", SqliteType.Text);
                var pRadio = cmd.Parameters.Add("@radio", SqliteType.Integer);
                var pNsfw = cmd.Parameters.Add("@nsfw", SqliteType.Integer);
                var pKeys = cmd.Parameters.Add("@keys", SqliteType.Text);

                foreach (var r in records)
                {
                    if (string.IsNullOrWhiteSpace(r.ChannelId)) continue;
                    pId.Value = r.ChannelId;
                    pName.Value = r.Name ?? "";
                    pAlts.Value = r.AltNames ?? "";
                    pCountry.Value = r.CountryCode ?? "";
                    pLangs.Value = r.Languages ?? "";
                    pCat.Value = r.Category ?? "";
                    pNet.Value = r.Network ?? "";
                    pLogo.Value = r.LogoUrl ?? "";
                    pRadio.Value = r.IsRadio ? 1 : 0;
                    pNsfw.Value = r.IsNsfw ? 1 : 0;
                    pKeys.Value = r.NormalizedKeys ?? "";
                    cmd.ExecuteNonQuery();
                }
            }

            trans.Commit();
        }

        public List<IptvOrgChannelRecord> GetAllIptvOrgChannels()
        {
            var list = new List<IptvOrgChannelRecord>();
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT ChannelId, Name, AltNames, CountryCode, Languages, Category, Network, LogoUrl, IsRadio, IsNsfw, NormalizedKeys FROM IptvOrgChannels";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new IptvOrgChannelRecord
                    {
                        ChannelId = reader.IsDBNull(0) ? "" : reader.GetString(0),
                        Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                        AltNames = reader.IsDBNull(2) ? "" : reader.GetString(2),
                        CountryCode = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        Languages = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        Category = reader.IsDBNull(5) ? "" : reader.GetString(5),
                        Network = reader.IsDBNull(6) ? "" : reader.GetString(6),
                        LogoUrl = reader.IsDBNull(7) ? "" : reader.GetString(7),
                        IsRadio = !reader.IsDBNull(8) && reader.GetInt32(8) == 1,
                        IsNsfw = !reader.IsDBNull(9) && reader.GetInt32(9) == 1,
                        NormalizedKeys = reader.IsDBNull(10) ? "" : reader.GetString(10)
                    });
                }
            }
            catch { }
            return list;
        }

        public int GetIptvOrgChannelCount()
        {
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                DatabaseSchemaMigrator.ApplyConnectionPragmas(connection);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM IptvOrgChannels";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch
            {
                return 0;
            }
        }
    }

    public class IptvOrgChannelRecord
    {
        public string ChannelId { get; set; } = "";
        public string Name { get; set; } = "";
        public string AltNames { get; set; } = "";
        public string CountryCode { get; set; } = "";
        public string Languages { get; set; } = "";
        public string Category { get; set; } = "";
        public string Network { get; set; } = "";
        public string LogoUrl { get; set; } = "";
        public bool IsRadio { get; set; }
        public bool IsNsfw { get; set; }
        public string NormalizedKeys { get; set; } = "";
    }
}
