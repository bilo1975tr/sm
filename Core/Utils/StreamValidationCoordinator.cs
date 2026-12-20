using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Models;

namespace StreamMesh.Core.Utils
{
    public class StreamValidationProgress
    {
        public int Total { get; set; }
        public int Processed { get; set; }
        public int Online { get; set; }
        public int Offline { get; set; }
        public TimeSpan Elapsed { get; set; }
        public TimeSpan EstimatedRemaining { get; set; }
        public List<string> NewLogs { get; set; } = new();
    }

    public class StreamValidationSummary
    {
        public int Total { get; set; }
        public int Processed { get; set; }
        public int Online { get; set; }
        public int Offline { get; set; }
        public int Deleted { get; set; }
        public bool WasCancelled { get; set; }
        public bool ReportOnly { get; set; }
        public List<string> DeadChannelIds { get; set; } = new();
    }

    /// <summary>
    /// Shared multi-threaded stream validation coordinator used by both HomeViewModel and SettingsView.
    /// Guarantees proper StreamValidator disposal, host interleaving, and optional report-only mode.
    /// </summary>
    public static class StreamValidationCoordinator
    {
        public static async Task<StreamValidationSummary> RunAsync(
            List<Channel> channelsToTest,
            ValidationLevel level,
            int concurrency,
            bool reportOnly,
            bool autoPurgeDeadAccounts,
            Action<StreamValidationProgress>? onProgress,
            CancellationToken cancellationToken)
        {
            var summary = new StreamValidationSummary
            {
                Total = channelsToTest?.Count ?? 0,
                ReportOnly = reportOnly
            };

            if (channelsToTest == null || channelsToTest.Count == 0)
                return summary;

            int safeConcurrency = Math.Clamp(concurrency, 1, 20);
            var interleaved = InterleaveByHost(channelsToTest);

            var startTime = DateTime.UtcNow;
            int totalToTest = interleaved.Count;
            int processed = 0;
            int online = 0;
            int offline = 0;

            var deadChannelIds = new ConcurrentBag<string>();
            var updatedChannels = new ConcurrentBag<Channel>();
            var logQueue = new ConcurrentQueue<string>();
            var deleteQueue = new ConcurrentQueue<string>();
            var accountFailureTracker = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var purgedAccountSignatures = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

            var db = DatabaseEngine.Instance;
            var allKnownChannels = autoPurgeDeadAccounts && !reportOnly ? await db.GetAllChannelsAsync().ConfigureAwait(false) : null;

            using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var progressTask = Task.Run(async () =>
            {
                while (!workerCts.Token.IsCancellationRequested)
                {
                    try { await Task.Delay(250, workerCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }

                    EmitProgress(onProgress, startTime, totalToTest, safeConcurrency, processed, online, offline, logQueue);
                }
            });

            var deleteTask = Task.Run(async () =>
            {
                if (reportOnly) return;

                while (!workerCts.Token.IsCancellationRequested || !deleteQueue.IsEmpty)
                {
                    var batch = new List<string>(20);
                    while (batch.Count < 20 && deleteQueue.TryDequeue(out var deadId))
                    {
                        batch.Add(deadId);
                    }

                    if (batch.Count > 0)
                    {
                        try
                        {
                            DatabaseEngine.SuppressEvents = true;
                            await db.DeleteChannelsAsync(batch).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            LogService.LogWarning($"[Validation] Batch delete failed: {ex.Message}");
                        }
                        finally
                        {
                            DatabaseEngine.SuppressEvents = false;
                        }
                    }
                    else
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                    }
                }
            });

            try
            {
                using var globalSemaphore = new SemaphoreSlim(safeConcurrency, safeConcurrency);
                var hostLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
                var urlCache = new ConcurrentDictionary<string, ValidationResult>(StringComparer.OrdinalIgnoreCase);

                var tasks = interleaved.Select(async ch =>
                {
                    if (cancellationToken.IsCancellationRequested) return;

                    string targetUrl = ch.GetOrderedUrlList().FirstOrDefault() ?? ch.GetUrlList().FirstOrDefault() ?? "";
                    var accInfo = IptvAccountHelper.ParseAccountFromUrl(targetUrl);

                    if (!reportOnly && accInfo != null && purgedAccountSignatures.ContainsKey(accInfo.SignatureKey))
                    {
                        Interlocked.Increment(ref processed);
                        return;
                    }

                    string hostKey = GetChannelHostKey(ch);
                    var hostSemaphore = hostLocks.GetOrAdd(hostKey, _ => new SemaphoreSlim(1, 1));

                    try
                    {
                        await globalSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        if (cancellationToken.IsCancellationRequested) return;
                        if (!reportOnly && accInfo != null && purgedAccountSignatures.ContainsKey(accInfo.SignatureKey)) return;

                        ValidationResult result;
                        if (!string.IsNullOrEmpty(targetUrl) && urlCache.TryGetValue(targetUrl, out var cached))
                        {
                            result = cached;
                        }
                        else
                        {
                            await hostSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                if (cancellationToken.IsCancellationRequested) return;
                                using var validator = new StreamValidator();
                                result = await validator.ValidateAsync(ch, level, null, cancellationToken).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(targetUrl)) urlCache[targetUrl] = result;
                            }
                            finally
                            {
                                hostSemaphore.Release();
                            }
                        }

                        if (result.IsOnline)
                        {
                            Interlocked.Increment(ref online);
                            ch.IsVerified = true;
                            updatedChannels.Add(ch);
                            logQueue.Enqueue($"{DateTime.Now:HH:mm:ss} - [OK] {ch.PrimaryName} ({result.Status})");
                            if (accInfo != null) accountFailureTracker[accInfo.SignatureKey] = 0;
                        }
                        else
                        {
                            ch.IsVerified = false;
                            deadChannelIds.Add(ch.Id);
                            Interlocked.Increment(ref offline);

                            if (reportOnly)
                            {
                                logQueue.Enqueue($"{DateTime.Now:HH:mm:ss} - [RAPOR] {ch.PrimaryName} erişilemiyor ({result.Status})");
                            }
                            else
                            {
                                deleteQueue.Enqueue(ch.Id);
                                logQueue.Enqueue($"{DateTime.Now:HH:mm:ss} - [SİLİNDİ] {ch.PrimaryName} ({result.Status})");

                                if (autoPurgeDeadAccounts && allKnownChannels != null && accInfo != null && !string.IsNullOrEmpty(accInfo.Username))
                                {
                                    int failCount = accountFailureTracker.AddOrUpdate(accInfo.SignatureKey, 1, (_, count) => count + 1);
                                    if (failCount >= 3 && purgedAccountSignatures.TryAdd(accInfo.SignatureKey, 1))
                                    {
                                        logQueue.Enqueue($"{DateTime.Now:HH:mm:ss} - [ÖLÜ HESAP] '{accInfo.Username}' (@{accInfo.HostWithPort}) ardışık {failCount} hata verdi; toplu temizlik başlatılıyor...");
                                        _ = Task.Run(async () =>
                                        {
                                            try
                                            {
                                                var purgeRes = await IptvAccountHelper.PurgeAccountFromDatabaseAsync(accInfo, allKnownChannels).ConfigureAwait(false);
                                                logQueue.Enqueue($"{DateTime.Now:HH:mm:ss} - [TEMİZLENDİ] '{accInfo.Username}': {purgeRes.TotalUrlsRemoved} link ({purgeRes.ChannelsDeletedEntirely} kanal) silindi.");
                                            }
                                            catch (Exception ex)
                                            {
                                                LogService.LogWarning($"[Validation] Auto-purge failed for {accInfo.Username}: {ex.Message}");
                                            }
                                        });
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        summary.WasCancelled = true;
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[Validation] Error validating {ch.PrimaryName}: {ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Increment(ref processed);
                        globalSemaphore.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                summary.WasCancelled = true;
            }
            finally
            {
                workerCts.Cancel();
                try { await progressTask.ConfigureAwait(false); } catch (Exception ex) { LogService.LogWarning($"[Validation] progressTask join warning: {ex.Message}"); }
                try { await deleteTask.ConfigureAwait(false); } catch (Exception ex) { LogService.LogWarning($"[Validation] deleteTask join warning: {ex.Message}"); }

                if (updatedChannels.Count > 0)
                {
                    DatabaseEngine.SuppressEvents = true;
                    try
                    {
                        await db.SaveChannelsBatchAsync(updatedChannels.ToList()).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[Validation] Save updated channels failed: {ex.Message}");
                    }
                    finally
                    {
                        DatabaseEngine.SuppressEvents = false;
                    }
                }

                EmitProgress(onProgress, startTime, totalToTest, safeConcurrency, processed, online, offline, logQueue);
                DatabaseEngine.NotifyDatabaseUpdated();
            }

            summary.Processed = processed;
            summary.Online = online;
            summary.Offline = offline;
            summary.DeadChannelIds = deadChannelIds.ToList();
            summary.Deleted = reportOnly ? 0 : summary.DeadChannelIds.Count;
            summary.WasCancelled = summary.WasCancelled || cancellationToken.IsCancellationRequested;
            return summary;
        }

        private static void EmitProgress(
            Action<StreamValidationProgress>? onProgress,
            DateTime startTime,
            int total,
            int concurrency,
            int processed,
            int online,
            int offline,
            ConcurrentQueue<string> logQueue)
        {
            if (onProgress == null) return;
            var logs = new List<string>();
            while (logQueue.TryDequeue(out var line)) logs.Add(line);

            var elapsed = DateTime.UtcNow - startTime;
            int remainingCount = Math.Max(0, total - processed);
            double avgMs = processed > 0 ? elapsed.TotalMilliseconds / processed : 0;
            var remaining = processed > 0
                ? TimeSpan.FromMilliseconds((avgMs * remainingCount) / Math.Max(1, concurrency))
                : TimeSpan.Zero;

            onProgress(new StreamValidationProgress
            {
                Total = total,
                Processed = processed,
                Online = online,
                Offline = offline,
                Elapsed = elapsed,
                EstimatedRemaining = remaining,
                NewLogs = logs
            });
        }

        private static List<Channel> InterleaveByHost(List<Channel> channels)
        {
            var grouped = channels
                .GroupBy(GetChannelHostKey)
                .Select(g => new Queue<Channel>(g))
                .ToList();

            var result = new List<Channel>(channels.Count);
            while (grouped.Count > 0)
            {
                for (int i = grouped.Count - 1; i >= 0; i--)
                {
                    var q = grouped[i];
                    if (q.Count > 0) result.Add(q.Dequeue());
                    if (q.Count == 0) grouped.RemoveAt(i);
                }
            }
            return result;
        }

        private static string GetChannelHostKey(Channel ch)
        {
            string url = ch.GetUrlList().FirstOrDefault() ?? "";
            if (string.IsNullOrWhiteSpace(url)) return "unknown";
            try
            {
                return new Uri(url).Host.ToLowerInvariant();
            }
            catch
            {
                return "unknown";
            }
        }
    }
}
