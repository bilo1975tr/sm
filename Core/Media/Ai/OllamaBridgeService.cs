using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media.Ai
{
    public class OllamaItemPrompt
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string GroupTitle { get; set; } = "";
        public string UrlHint { get; set; } = "";
        public string CurrentCategory { get; set; } = "";
        public string CurrentLanguage { get; set; } = "";
    }

    public class OllamaItemDecision
    {
        public string Id { get; set; } = "";
        public string Category { get; set; } = "";
        public string Language { get; set; } = "";
        public string SeriesName { get; set; } = "";
    }

    public sealed class OllamaBridgeService
    {
        private static readonly HttpClient _client = new()
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        public async Task<(bool ok, List<string> models, string message)> ProbeAsync(string? baseUrl, CancellationToken ct = default)
        {
            string url = NormalizeEndpoint(baseUrl);
            try
            {
                using var resp = await _client.GetAsync($"{url}/api/tags", ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, new List<string>(), $"Ollama yanıt kodu: {(int)resp.StatusCode}");
                }

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var obj = JObject.Parse(json);
                var models = new List<string>();
                if (obj["models"] is JArray arr)
                {
                    foreach (var m in arr)
                    {
                        string name = m["name"]?.ToString()?.Trim() ?? "";
                        if (!string.IsNullOrEmpty(name)) models.Add(name);
                    }
                }

                if (models.Count == 0)
                {
                    return (true, models, "Ollama çalışıyor ancak yüklü model bulunamadı (örn: 'ollama pull qwen2.5:3b').");
                }

                return (true, models, $"Ollama bağlantısı başarılı ({models.Count} model hazır: {string.Join(", ", models.Take(4))}).");
            }
            catch (Exception ex)
            {
                return (false, new List<string>(), $"Yerel Ollama'ya erişilemedi ({url}): {ex.Message}");
            }
        }

        public async Task<Dictionary<string, OllamaItemDecision>> ClassifyBatchAsync(
            string? baseUrl,
            string? modelName,
            List<OllamaItemPrompt> items,
            CancellationToken ct = default)
        {
            var result = new Dictionary<string, OllamaItemDecision>(StringComparer.OrdinalIgnoreCase);
            if (items == null || items.Count == 0) return result;

            string endpoint = NormalizeEndpoint(baseUrl);
            string resolvedModel = (modelName ?? "").Trim();

            if (string.IsNullOrEmpty(resolvedModel))
            {
                var probe = await ProbeAsync(endpoint, ct).ConfigureAwait(false);
                if (!probe.ok || probe.models.Count == 0) return result;
                resolvedModel = probe.models[0];
            }

            const int batchSize = 25;
            for (int i = 0; i < items.Count; i += batchSize)
            {
                if (ct.IsCancellationRequested) break;
                var chunk = items.Skip(i).Take(batchSize).ToList();
                try
                {
                    var batchDecisions = await SendSingleBatchAsync(endpoint, resolvedModel, chunk, ct).ConfigureAwait(false);
                    foreach (var kvp in batchDecisions)
                    {
                        result[kvp.Key] = kvp.Value;
                    }
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"[OllamaBridge] Batch classification skipped: {ex.Message}");
                    break;
                }
            }

            return result;
        }

        private static async Task<Dictionary<string, OllamaItemDecision>> SendSingleBatchAsync(
            string endpoint,
            string model,
            List<OllamaItemPrompt> chunk,
            CancellationToken ct)
        {
            var output = new Dictionary<string, OllamaItemDecision>(StringComparer.OrdinalIgnoreCase);

            string systemPrompt =
                "You classify IPTV/media entries. Return ONLY valid JSON with key \"results\" containing an array of objects: " +
                "{\"id\":\"...\",\"category\":\"TV|Film|Dizi|Radyo|Kamera\",\"language\":\"2-letter ISO-639-1 code like tr,de,en,fr,es,it,ru,ar,az,tk or und\",\"seriesName\":\"optional series title if category is Dizi else empty\"}. " +
                "Rules: traffic/security webcams -> Kamera; audio/FM/radio -> Radyo; episodic shows/cartoons/series -> Dizi; standalone VOD movies -> Film; live TV channels -> TV. " +
                "Infer real language from title/group if clear (e.g. Turkish words -> tr, German -> de, US/UK/traffic cams -> en, Turkmenistan -> tk).";

            var compactItems = chunk.Select(x => new
            {
                id = x.Id,
                name = x.Name,
                group = x.GroupTitle,
                urlHint = x.UrlHint,
                curCat = x.CurrentCategory,
                curLang = x.CurrentLanguage
            }).ToList();

            var payload = new
            {
                model = model,
                stream = false,
                format = "json",
                options = new { temperature = 0.1 },
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = JsonConvert.SerializeObject(compactItems) }
                }
            };

            using var content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json");
            using var resp = await _client.PostAsync($"{endpoint}/api/chat", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return output;

            string rawResp = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var root = JObject.Parse(rawResp);
            string assistantJson = root["message"]?["content"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(assistantJson)) return output;

            // Strip optional markdown code fences
            assistantJson = assistantJson.Trim();
            if (assistantJson.StartsWith("```"))
            {
                int firstNewLine = assistantJson.IndexOf('\n');
                if (firstNewLine > 0) assistantJson = assistantJson.Substring(firstNewLine + 1);
                if (assistantJson.EndsWith("```")) assistantJson = assistantJson.Substring(0, assistantJson.Length - 3);
                assistantJson = assistantJson.Trim();
            }

            JArray? arr = null;
            if (assistantJson.StartsWith("["))
            {
                arr = JArray.Parse(assistantJson);
            }
            else
            {
                var parsed = JObject.Parse(assistantJson);
                arr = parsed["results"] as JArray ?? parsed["items"] as JArray;
            }

            if (arr == null) return output;

            foreach (var item in arr.OfType<JObject>())
            {
                string id = item["id"]?.ToString()?.Trim() ?? "";
                if (string.IsNullOrEmpty(id)) continue;

                string cat = NormalizeCategoryName(item["category"]?.ToString());
                string lang = OfflineLanguageDetector.NormalizeLanguageInput(item["language"]?.ToString());
                string series = item["seriesName"]?.ToString()?.Trim() ?? "";

                output[id] = new OllamaItemDecision
                {
                    Id = id,
                    Category = cat,
                    Language = lang,
                    SeriesName = series
                };
            }

            return output;
        }

        private static string NormalizeCategoryName(string? raw)
        {
            string c = (raw ?? "").Trim().ToLowerInvariant();
            return c switch
            {
                "tv" or "live" or "canlı tv" or "canli tv" => "TV",
                "film" or "movie" or "movies" or "vod" => "Film",
                "dizi" or "series" or "show" or "episode" => "Dizi",
                "radyo" or "radio" or "audio" => "Radyo",
                "kamera" or "camera" or "cam" or "webcam" or "traffic" or "cctv" => "Kamera",
                _ => ""
            };
        }

        private static string NormalizeEndpoint(string? baseUrl)
        {
            string url = (baseUrl ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(url)) return "http://localhost:11434";
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "http://" + url;
            }
            return url;
        }
    }
}
