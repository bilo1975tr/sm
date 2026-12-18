import { FALLBACK_B64 } from './constants.js';
import { appState } from './state.js';
import { showToast, escapeHtml } from './ui.js';
import { updateActiveFavButton } from './favorites.js';
import { switchMediaTab } from './categoryFilter.js';

let videoEventsBound = false;
let lastSavedProgressAt = 0;
let activePlaybackToken = 0;
let syncWatchdogTimer = null;

const CONTINUE_STORAGE_KEY = 'streammesh_continue_watching';
const DIRECT_MEDIA_EXT_REGEX = /\.(mp4|m4v|mkv|webm|mov|avi|ogg)(\?|$)/i;

export function initContinueWatching() {
    try {
        const raw = localStorage.getItem(CONTINUE_STORAGE_KEY);
        const list = raw ? JSON.parse(raw) : [];
        appState.continueWatchingMap = new Map();
        if (Array.isArray(list)) {
            list.forEach((entry) => {
                if (entry && entry.id) {
                    appState.continueWatchingMap.set(entry.id, {
                        id: entry.id,
                        timestamp: Number(entry.timestamp) || Date.now(),
                        lastTimeSec: Number(entry.lastTimeSec) || 0
                    });
                }
            });
        }
    } catch {
        appState.continueWatchingMap = new Map();
    }
}

function persistContinueWatching() {
    try {
        const list = [...appState.continueWatchingMap.values()]
            .sort((a, b) => b.timestamp - a.timestamp)
            .slice(0, 30);
        appState.continueWatchingMap = new Map(list.map((e) => [e.id, e]));
        localStorage.setItem(CONTINUE_STORAGE_KEY, JSON.stringify(list));
    } catch {}
}

function recordWatchHistory(ch, timeSec = null) {
    if (!ch || !ch.id || String(ch.id).startsWith('manual_')) return;
    const prev = appState.continueWatchingMap.get(ch.id);
    const nextSec = typeof timeSec === 'number' && !Number.isNaN(timeSec)
        ? Math.floor(timeSec)
        : (prev ? prev.lastTimeSec : 0);
    appState.continueWatchingMap.set(ch.id, {
        id: ch.id,
        timestamp: Date.now(),
        lastTimeSec: nextSec
    });
    persistContinueWatching();
}

/**
 * Gets video element safely.
 */
function getVideoElement() {
    return document.getElementById('playerVideo');
}

function stopSyncWatchdog() {
    if (syncWatchdogTimer !== null) {
        clearInterval(syncWatchdogTimer);
        syncWatchdogTimer = null;
    }
}

function clearTransientVideoHandlers(video) {
    if (!video) return;
    video.onloadeddata = null;
    video.onloadedmetadata = null;
    video.onerror = null;
}

function syncTransportButtons(video) {
    const playPauseBtn = document.getElementById('playPauseBtn');
    const muteBtn = document.getElementById('muteBtn');
    if (playPauseBtn && video) {
        playPauseBtn.innerText = video.paused ? '▶ Oynat' : '⏸ Duraklat';
    }
    if (muteBtn && video) {
        muteBtn.innerText = (video.muted || video.volume === 0) ? '🔇 Sessiz' : '🔊 Ses';
    }
}

function bindVideoStateEvents(video) {
    if (!video || videoEventsBound) return;
    videoEventsBound = true;
    video.addEventListener('play', () => syncTransportButtons(video));
    video.addEventListener('pause', () => syncTransportButtons(video));
    video.addEventListener('volumechange', () => syncTransportButtons(video));
}

function isDirectMediaFile(streamUrl, channel) {
    const cleanUrl = (streamUrl || '').split('#')[0];
    if (DIRECT_MEDIA_EXT_REGEX.test(cleanUrl) && !cleanUrl.toLowerCase().includes('.m3u8')) {
        return true;
    }
    if (channel && !channel.isLive && channel.url && DIRECT_MEDIA_EXT_REGEX.test(channel.url) && !channel.url.toLowerCase().includes('.m3u8')) {
        return true;
    }
    return false;
}

/**
 * Initiates playback with intelligent candidate failover and A/V sync stabilization.
 */
export function playMedia(ch) {
    const playbackToken = ++activePlaybackToken;
    stopSyncWatchdog();

    appState.activeChannel = ch;
    recordWatchHistory(ch);
    if (window.renderChannelList) window.renderChannelList();
    updateActiveFavButton();

    const video = getVideoElement();
    if (!video) return;
    bindVideoStateEvents(video);

    const overlay = document.getElementById('playerOverlay');
    const icon = document.getElementById('overlayIcon');
    const spinner = document.getElementById('overlaySpinner');
    const title = document.getElementById('overlayTitle');
    const desc = document.getElementById('overlayDesc');
    const btn = document.getElementById('overlayBtn');

    const activeTitle = document.getElementById('activeTitle');
    const activeLogo = document.getElementById('activeLogo');
    const activeSub = document.getElementById('activeSub');
    const liveTagText = document.getElementById('liveTagText');
    const resolutionBadge = document.getElementById('resolutionBadge');
    const epgNowTitle = document.getElementById('epgNowTitle');
    const epgNowTime = document.getElementById('epgNowTime');
    const epgNextTitle = document.getElementById('epgNextTitle');

    if (activeTitle) activeTitle.innerText = ch.name;
    if (activeLogo) {
        activeLogo.onerror = () => {
            if (activeLogo.src !== FALLBACK_B64) activeLogo.src = FALLBACK_B64;
        };
        activeLogo.src = ch.logo && ch.logo.trim() !== '' ? ch.logo : FALLBACK_B64;
    }
    if (activeSub) {
        activeSub.innerHTML = `Kategori: <strong>${escapeHtml(ch.group || ch.category)}</strong> • ${escapeHtml(ch.quality)} • ${escapeHtml(ch.sourceType)}`;
    }
    if (liveTagText) liveTagText.innerText = ch.isLive ? 'CANLI YAYIN' : 'VOD VİDEO';
    if (resolutionBadge) resolutionBadge.innerText = ch.quality + ' · ' + (ch.url && DIRECT_MEDIA_EXT_REGEX.test(ch.url) ? 'MP4' : 'HLS/VOD');

    if (epgNowTitle) epgNowTitle.innerText = ch.epg || (ch.isLive ? 'Canlı Yayın' : ch.name);
    if (epgNowTime) epgNowTime.innerText = ch.epgTime ? `(${ch.epgTime})` : '';
    if (epgNextTitle) {
        epgNextTitle.innerText = ch.nextEpg
            ? `Sonraki: ${ch.nextEpg}`
            : (ch.isLive ? 'Sonraki: Yayın Akışı' : 'İsteğe Bağlı İçerik (VOD)');
    }

    // Clean previous Hls.js instance and transient handlers
    if (appState.hlsInstance) {
        try { appState.hlsInstance.destroy(); } catch {}
        appState.hlsInstance = null;
    }

    clearTransientVideoHandlers(video);
    video.pause();
    video.playbackRate = 1.0;
    video.removeAttribute('src');
    video.load();
    syncTransportButtons(video);

    // Display loading overlay without clickable error/resume trap
    if (overlay) {
        overlay.style.display = 'flex';
        overlay.style.cursor = 'default';
        overlay.onclick = null;
    }
    if (icon) icon.style.display = 'none';
    if (spinner) spinner.style.display = 'block';
    if (btn) btn.style.display = 'none';
    if (title) title.innerText = 'Yayın Başlatılıyor...';
    if (desc) desc.innerText = `${ch.name} akış kaynağı hazırlanıyor...`;

    // Build priority stream candidates list (deduplicated)
    const candidates = [];
    const seenCandidates = new Set();
    const addCandidate = (u) => {
        if (!u || typeof u !== 'string') return;
        const trimmed = u.trim();
        if (!trimmed || seenCandidates.has(trimmed)) return;
        seenCandidates.add(trimmed);
        candidates.push(trimmed);
    };

    const isLoopbackClient = window.location.hostname === '127.0.0.1' || window.location.hostname === 'localhost';
    const isHttpsPage = window.location.protocol === 'https:';

    if (ch.sourceType === 'ACESTREAM' || (ch.url && ch.url.startsWith('acestream://'))) {
        let hash = (ch.url || '').replace('acestream://', '').trim();
        if (hash.includes('infohash=')) {
            hash = hash.split('infohash=')[1].split('&')[0];
        }
        addCandidate(ch.streamUrl);
        if (isLoopbackClient && hash) {
            addCandidate(`http://127.0.0.1:6878/ace/getstream?infohash=${encodeURIComponent(hash)}`);
        }
    } else {
        const rawUrl = (ch.url || '').trim();
        const isDirectHttps = rawUrl.startsWith('https://') && !rawUrl.includes('127.0.0.1') && !rawUrl.includes('localhost');
        const isSafeDirect = rawUrl && (!isHttpsPage || isDirectHttps) && !rawUrl.includes('127.0.0.1');

        // Prefer direct HTTPS CDN when CORS is open (eliminates proxy jitter & double buffering hop)
        if (isDirectHttps) {
            addCandidate(rawUrl);
        }
        addCandidate(ch.streamUrl);
        if (isSafeDirect) {
            addCandidate(rawUrl);
        }
        if (rawUrl && !rawUrl.startsWith('/') && (!ch.streamUrl || !ch.streamUrl.startsWith('/stream/'))) {
            addCandidate(`/api/proxy?url=${encodeURIComponent(rawUrl)}`);
        }
    }

    let candidateIndex = 0;
    let hasAppliedInitialResume = false;

    function isStale() {
        return playbackToken !== activePlaybackToken;
    }

    function hideOverlay() {
        if (isStale()) return;
        const ov = document.getElementById('playerOverlay');
        if (ov) {
            ov.style.display = 'none';
            ov.onclick = null;
        }
    }

    video.onplaying = () => {
        if (isStale()) return;
        hideOverlay();
        syncTransportButtons(video);
        if (!hasAppliedInitialResume) {
            hasAppliedInitialResume = true;
            const saved = appState.continueWatchingMap.get(ch.id);
            if (saved && !ch.isLive && saved.lastTimeSec > 5 && video.currentTime < 2 && Number.isFinite(video.duration) && saved.lastTimeSec < video.duration - 10) {
                try { video.currentTime = saved.lastTimeSec; } catch {}
            }
        }
    };
    video.oncanplay = () => {
        if (!isStale()) hideOverlay();
    };
    video.ontimeupdate = () => {
        if (isStale()) return;
        if (video.currentTime > 0) hideOverlay();
        if (!ch.isLive && video.currentTime > 5) {
            const nowMs = Date.now();
            if (nowMs - lastSavedProgressAt >= 5000) {
                lastSavedProgressAt = nowMs;
                recordWatchHistory(ch, video.currentTime);
            }
        }
    };

    function startPlaybackWithGracefulFallback() {
        if (isStale()) return;
        video.play().then(() => {
            if (isStale()) return;
            hideOverlay();
            syncTransportButtons(video);
        }).catch(err => {
            if (isStale()) return;
            console.warn('[StreamMesh Player] Sesli otomatik oynatma kısıtlandı, sessiz deneniyor...', err);
            video.muted = true;
            syncTransportButtons(video);
            video.play().then(() => {
                if (isStale()) return;
                hideOverlay();
                syncTransportButtons(video);
                showToast('Otomatik oynatma için ses kısıldı. Açmak için [🔊 Ses] butonuna dokunun.');
            }).catch(() => {
                if (!isStale()) handleAutoplayBlock();
            });
        });
    }

    function startSyncWatchdog(hlsInstance) {
        stopSyncWatchdog();
        let lastObservedTime = -1;
        let stalledTicks = 0;

        syncWatchdogTimer = setInterval(() => {
            if (isStale() || !video) {
                stopSyncWatchdog();
                return;
            }
            if (video.paused || video.seeking) {
                stalledTicks = 0;
                lastObservedTime = video.currentTime;
                return;
            }

            const nowTime = video.currentTime;
            const buffered = video.buffered;

            // Jump cleanly over small MSE buffer holes that otherwise freeze video while audio moves
            if (buffered && buffered.length > 0) {
                let insideBufferedRange = false;
                let nextRangeStart = null;
                let maxBufferedEnd = 0;

                for (let i = 0; i < buffered.length; i++) {
                    const start = buffered.start(i);
                    const end = buffered.end(i);
                    if (end > maxBufferedEnd) maxBufferedEnd = end;
                    if (nowTime >= start - 0.05 && nowTime <= end + 0.05) {
                        insideBufferedRange = true;
                    } else if (start > nowTime && (nextRangeStart === null || start < nextRangeStart)) {
                        nextRangeStart = start;
                    }
                }

                if (!insideBufferedRange && nextRangeStart !== null && (nextRangeStart - nowTime) < 2.0) {
                    try {
                        video.currentTime = nextRangeStart + 0.05;
                        stalledTicks = 0;
                        return;
                    } catch {}
                }

                // Detect live-edge stall when buffered frames exist ahead
                if (Math.abs(nowTime - lastObservedTime) < 0.01 && video.readyState >= 2) {
                    stalledTicks++;
                    if (stalledTicks >= 2 && maxBufferedEnd > nowTime + 0.3) {
                        try {
                            const jumpTarget = ch.isLive && hlsInstance?.liveSyncPosition
                                ? Math.min(maxBufferedEnd - 0.5, Math.max(nowTime + 0.25, hlsInstance.liveSyncPosition))
                                : Math.min(maxBufferedEnd - 0.2, nowTime + 0.25);
                            video.currentTime = jumpTarget;
                            stalledTicks = 0;
                        } catch {}
                    }
                } else {
                    stalledTicks = 0;
                }
            }

            lastObservedTime = nowTime;
        }, 1500);
    }

    function loadDirectVideo(streamUrl, onFail) {
        if (isStale()) return;
        clearTransientVideoHandlers(video);
        let loaded = false;
        let failed = false;

        video.onloadeddata = () => {
            if (isStale() || failed) return;
            loaded = true;
            hideOverlay();
            startPlaybackWithGracefulFallback();
        };

        video.onerror = () => {
            if (isStale() || failed) return;
            const err = video.error;
            const msg = err ? `Hata Kodu: ${err.code}` : 'Video yüklenemedi';
            console.warn('[Native Video Error]', msg);
            if (!loaded) {
                failed = true;
                onFail(msg);
            }
        };

        video.src = streamUrl;
        video.load();
    }

    function loadStreamUrl(streamUrl, onFail) {
        if (isStale()) return;
        stopSyncWatchdog();
        clearTransientVideoHandlers(video);

        if (appState.hlsInstance) {
            try { appState.hlsInstance.destroy(); } catch {}
            appState.hlsInstance = null;
        }

        const directFile = isDirectMediaFile(streamUrl, ch);
        const shouldUseHls = !directFile && window.Hls && window.Hls.isSupported();

        if (shouldUseHls) {
            let hasResolved = false;
            let hasFailed = false;
            let networkRetries = 0;
            let mediaRetries = 0;
            let initialAudioSampleRate = null;
            let sampleRateSwitchCount = 0;
            let lastMediaRecoverAt = 0;
            const MAX_FATAL_RETRIES = 3;

            const hls = new window.Hls({
                enableWorker: true,
                lowLatencyMode: false,
                capLevelToPlayerSize: true,
                abrEwmaDefaultEstimate: 8500000,
                abrBandWidthFactor: 0.9,
                abrBandWidthUpFactor: 0.7,
                stretchShortVideoTrack: true,
                maxAudioFramesDrift: 1,
                forceKeyFrameOnDiscontinuity: true,
                liveSyncDurationCount: 3,
                liveMaxLatencyDurationCount: 8,
                backBufferLength: 45,
                maxBufferLength: 24,
                maxMaxBufferLength: 45,
                maxBufferHole: 0.4,
                highBufferWatchdogPeriod: 2,
                nudgeOffset: 0.1,
                nudgeMaxRetry: 5,
                appendErrorMaxRetry: 4,
                manifestLoadingMaxRetry: 3,
                manifestLoadingRetryDelay: 600,
                fragLoadingMaxRetry: 4
            });
            appState.hlsInstance = hls;

            const failOnce = (reason) => {
                if (hasFailed || isStale()) return;
                hasFailed = true;
                stopSyncWatchdog();
                if (appState.hlsInstance === hls) {
                    appState.hlsInstance = null;
                }
                try { hls.destroy(); } catch {}
                onFail(reason);
            };

            hls.on(window.Hls.Events.MANIFEST_PARSED, (event, data) => {
                if (isStale() || hasFailed) return;
                hasResolved = true;

                // Cap preview decoding at 1080p (prevents 1440p 50fps decode frame drops in preview)
                // and pick a consistent initial level (avoiding 360p 44.1kHz -> 1080p 48kHz sample-rate jumps)
                const levels = data?.levels || hls.levels || [];
                if (levels.length > 1) {
                    let max1080Idx = -1;
                    let bestHeight = -1;
                    let bestBitrate = -1;
                    for (let i = 0; i < levels.length; i++) {
                        const h = levels[i]?.height || 0;
                        const bw = levels[i]?.bitrate || 0;
                        if (h > 0 && h <= 1080) {
                            if (h > bestHeight || (h === bestHeight && bw > bestBitrate)) {
                                bestHeight = h;
                                bestBitrate = bw;
                                max1080Idx = i;
                            }
                        }
                    }
                    if (max1080Idx >= 0) {
                        hls.autoLevelCapping = max1080Idx;
                        hls.startLevel = max1080Idx;
                        hls.loadLevel = max1080Idx;
                    }
                }

                startSyncWatchdog(hls);
                startPlaybackWithGracefulFallback();
            });

            hls.on(window.Hls.Events.FRAG_PARSING_INIT_SEGMENT, (event, data) => {
                if (isStale() || hasFailed) return;
                const audioTrack = data?.tracks?.audio;
                const sr = audioTrack?.metadata?.sampleRate || audioTrack?.sampleRate || null;
                if (!sr) return;
                if (initialAudioSampleRate === null) {
                    initialAudioSampleRate = sr;
                } else if (sr !== initialAudioSampleRate) {
                    sampleRateSwitchCount++;
                    initialAudioSampleRate = sr;
                    const now = Date.now();
                    if (sampleRateSwitchCount >= 2 && hls.currentLevel >= 0) {
                        // Prevent repeated 44.1kHz <-> 48kHz ABR ping-pong on streams with inconsistent variant audio
                        hls.autoLevelCapping = hls.currentLevel;
                        hls.nextLevel = hls.currentLevel;
                    }
                    if (now - lastMediaRecoverAt > 10000) {
                        lastMediaRecoverAt = now;
                        try { hls.recoverMediaError(); } catch {}
                    }
                }
            });

            hls.on(window.Hls.Events.FRAG_BUFFERED, () => {
                if (isStale() || hasFailed) return;
                hasResolved = true;
                networkRetries = 0;
                mediaRetries = 0;
            });

            hls.on(window.Hls.Events.FRAG_LOADED, () => {
                if (!isStale()) hasResolved = true;
            });

            hls.on(window.Hls.Events.ERROR, (event, data) => {
                if (isStale() || hasFailed) return;

                if (!data.fatal) {
                    if (data.details === 'bufferStalledError' && video.readyState >= 2 && video.buffered?.length > 0 && !video.paused) {
                        const end = video.buffered.end(video.buffered.length - 1);
                        if (end > video.currentTime + 0.35) {
                            try { video.currentTime = Math.min(end - 0.15, video.currentTime + 0.25); } catch {}
                        }
                    }
                    return;
                }

                switch (data.type) {
                    case window.Hls.ErrorTypes.NETWORK_ERROR:
                        if (!hasResolved || networkRetries >= MAX_FATAL_RETRIES) {
                            failOnce(data.details || 'Ağ Hatası');
                        } else {
                            networkRetries++;
                            hls.startLoad();
                        }
                        break;
                    case window.Hls.ErrorTypes.MEDIA_ERROR:
                        if (mediaRetries >= MAX_FATAL_RETRIES) {
                            failOnce(data.details || 'Medya Çözümleme Hatası');
                        } else {
                            mediaRetries++;
                            if (mediaRetries === 2) {
                                try { hls.swapAudioCodec(); } catch {}
                            }
                            hls.recoverMediaError();
                        }
                        break;
                    default:
                        if (data.details === 'manifestParsingError' && !streamUrl.toLowerCase().includes('.m3u8')) {
                            if (appState.hlsInstance === hls) {
                                appState.hlsInstance = null;
                            }
                            try { hls.destroy(); } catch {}
                            hasFailed = true;
                            loadDirectVideo(streamUrl, onFail);
                            return;
                        }
                        failOnce(data.details || 'HLS Akış Hatası');
                        break;
                }
            });

            hls.attachMedia(video);
            hls.loadSource(streamUrl);
        } else if (video.canPlayType('application/vnd.apple.mpegurl') && !directFile) {
            video.onloadedmetadata = () => {
                if (isStale()) return;
                hideOverlay();
                startSyncWatchdog(null);
                startPlaybackWithGracefulFallback();
            };
            video.onerror = () => {
                if (!isStale()) onFail('Safari HLS Hatası');
            };
            video.src = streamUrl;
            video.load();
        } else {
            loadDirectVideo(streamUrl, onFail);
        }
    }

    function tryNextCandidate(reason) {
        if (isStale()) return;
        if (candidateIndex >= candidates.length) {
            console.error('All playback candidates exhausted for channel:', ch.name);
            showOverlayError('Yayın Akışı Alınamadı', `${ch.name} kaynağı yanıt vermedi. (${reason || 'Hata'}).`);
            return;
        }

        const currentUrl = candidates[candidateIndex++];
        if (desc) desc.innerText = `Kaynak [${candidateIndex}/${candidates.length}] bağlanıyor...`;

        loadStreamUrl(currentUrl, (errReason) => {
            if (isStale()) return;
            console.warn(`Candidate failed (${errReason}), switching to next...`);
            tryNextCandidate(errReason);
        });
    }

    tryNextCandidate('İlk Başlatma');
}

export function handleAutoplayBlock() {
    const overlay = document.getElementById('playerOverlay');
    const icon = document.getElementById('overlayIcon');
    const spinner = document.getElementById('overlaySpinner');
    const title = document.getElementById('overlayTitle');
    const desc = document.getElementById('overlayDesc');
    const btn = document.getElementById('overlayBtn');

    if (overlay) {
        overlay.style.display = 'flex';
        overlay.style.cursor = 'pointer';
        overlay.onclick = resumeActivePlayback;
    }
    if (icon) {
        icon.style.display = 'block';
        icon.innerText = '▶';
    }
    if (spinner) spinner.style.display = 'none';
    if (btn) {
        btn.style.display = 'inline-block';
        btn.innerText = 'Oynat';
        btn.onclick = (e) => {
            if (e && e.stopPropagation) e.stopPropagation();
            resumeActivePlayback();
        };
    }
    if (title) title.innerText = 'Oynatmak İçin Dokunun';
    if (desc) desc.innerText = 'Tarayıcı güvenlik kısıtı nedeniyle yayını başlatmak için lütfen ekrana veya butona tıklayın.';
}

export function resumeActivePlayback() {
    const video = getVideoElement();
    const overlay = document.getElementById('playerOverlay');
    if (overlay) {
        overlay.style.display = 'none';
        overlay.onclick = null;
    }
    if (video) {
        video.muted = false;
        video.play().then(() => syncTransportButtons(video)).catch(() => {
            video.muted = true;
            video.play().then(() => syncTransportButtons(video)).catch(() => {});
        });
    }
}

export function showOverlayError(titleText, descText) {
    const overlay = document.getElementById('playerOverlay');
    const icon = document.getElementById('overlayIcon');
    const spinner = document.getElementById('overlaySpinner');
    const title = document.getElementById('overlayTitle');
    const desc = document.getElementById('overlayDesc');
    const btn = document.getElementById('overlayBtn');

    if (overlay) {
        overlay.style.display = 'flex';
        overlay.style.cursor = 'default';
        overlay.onclick = null;
    }
    if (icon) {
        icon.style.display = 'block';
        icon.innerText = '⚠️';
    }
    if (spinner) spinner.style.display = 'none';
    if (btn) {
        btn.style.display = 'inline-block';
        btn.innerText = 'Yeniden Dene';
        btn.onclick = (e) => {
            if (e && e.stopPropagation) e.stopPropagation();
            if (appState.activeChannel) playMedia(appState.activeChannel);
        };
    }
    if (title) title.innerText = titleText;
    if (desc) desc.innerText = descText;
}

export function togglePlayPause() {
    const video = getVideoElement();
    if (!video) return;
    if (video.paused) {
        video.play().catch(handleAutoplayBlock);
    } else {
        video.pause();
    }
    syncTransportButtons(video);
}

export function seekVideo(seconds) {
    const video = getVideoElement();
    if (!video) return;
    const hasFiniteDuration = Number.isFinite(video.duration) && video.duration > 0;
    const hasSeekable = video.seekable && video.seekable.length > 0;
    if (!hasFiniteDuration && !hasSeekable) {
        showToast('Bu canlı yayında ileri/geri sarma desteklenmiyor.');
        return;
    }
    let minSeek = 0;
    let maxSeek = hasFiniteDuration ? video.duration : Infinity;
    if (hasSeekable) {
        minSeek = video.seekable.start(0);
        maxSeek = video.seekable.end(video.seekable.length - 1);
    }
    if (!Number.isFinite(maxSeek) || maxSeek <= minSeek) {
        showToast('Bu yayında sarma aralığı mevcut değil.');
        return;
    }
    const target = Math.min(maxSeek, Math.max(minSeek, video.currentTime + seconds));
    video.currentTime = target;
    showToast(`${seconds > 0 ? '+' : ''}${seconds}s`);
}

export function toggleMute() {
    const video = getVideoElement();
    if (!video) return;
    video.muted = !video.muted;
    syncTransportButtons(video);
}

export function cycleAspectRatio() {
    const video = getVideoElement();
    if (!video) return;
    appState.aspectRatioMode = (appState.aspectRatioMode + 1) % 3;
    const btn = document.getElementById('aspectBtn');
    if (appState.aspectRatioMode === 0) {
        video.style.objectFit = 'contain';
        if (btn) btn.innerText = '📐 16:9';
        showToast('En-Boy: 16:9');
    } else if (appState.aspectRatioMode === 1) {
        video.style.objectFit = 'fill';
        if (btn) btn.innerText = '📐 Doldur';
        showToast('En-Boy: Ekrana Yay');
    } else {
        video.style.objectFit = 'cover';
        if (btn) btn.innerText = '📐 Zoom';
        showToast('En-Boy: Kırp / Büyüt');
    }
}

export async function togglePiP() {
    const video = getVideoElement();
    if (!video) return;
    try {
        if (document.pictureInPictureElement) {
            await document.exitPictureInPicture();
        } else if (document.pictureInPictureEnabled) {
            await video.requestPictureInPicture();
        }
    } catch (e) {
        showToast('PiP desteklenmiyor');
    }
}

export function toggleFullscreen() {
    const box = document.getElementById('videoBox');
    if (!box) return;
    if (!document.fullscreenElement) {
        box.requestFullscreen().catch(() => {});
    } else {
        document.exitFullscreen().catch(() => {});
    }
}

export function copyCurrentStreamUrl() {
    if (!appState.activeChannel) return;
    const fullUrl = appState.activeChannel.url || (window.location.origin + appState.activeChannel.streamUrl);
    if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(fullUrl).then(() => {
            showToast('Yayın URL kopyalandı 📋');
        }).catch(() => {
            showToast(fullUrl);
        });
    } else {
        showToast(fullUrl);
    }
}

export function playManualStream() {
    const aceInput = (document.getElementById('manualAceInput')?.value || '').trim();
    const urlInput = (document.getElementById('manualUrlInput')?.value || '').trim();

    if (aceInput) {
        let cleanHash = aceInput.replace(/^acestream:\/\//i, '').trim();
        if (cleanHash.includes('infohash=')) {
            cleanHash = cleanHash.split('infohash=')[1].split('&')[0];
        }
        cleanHash = cleanHash.replace(/[^a-fA-F0-9]/g, '').toLowerCase();
        if (!/^[a-f0-9]{40}$/.test(cleanHash)) {
            showToast('Geçersiz AceStream Hash! 40 haneli hex ID veya acestream:// linki girin.');
            return;
        }
        const localAceUrl = `http://127.0.0.1:6878/ace/getstream?infohash=${encodeURIComponent(cleanHash)}`;
        const customCh = {
            id: 'manual_ace_' + cleanHash.substring(0, 8),
            name: 'AceStream: ' + cleanHash.substring(0, 10) + '...',
            category: 'TV',
            group: 'AceStream Manuel',
            sourceType: 'ACESTREAM',
            quality: 'HD',
            url: `acestream://${cleanHash}`,
            streamUrl: `/api/proxy?url=${encodeURIComponent(localAceUrl)}`,
            epg: 'Kullanıcı Tanımlı AceStream Akışı',
            isLive: true,
            logo: FALLBACK_B64
        };
        appState.allChannels.unshift(customCh);
        switchMediaTab('TV');
        playMedia(customCh);
        showToast('AceStream akışı başlatılıyor ⚡');
    } else if (urlInput) {
        let parsedUrl;
        try {
            parsedUrl = new URL(urlInput);
        } catch {
            showToast('Geçersiz yayın URL adresi. http:// veya https:// ile başlamalıdır.');
            return;
        }
        if (parsedUrl.protocol !== 'http:' && parsedUrl.protocol !== 'https:') {
            showToast('Yalnızca http:// veya https:// yayın bağlantıları desteklenir.');
            return;
        }
        const normalizedUrl = parsedUrl.toString();
        const isDirectVod = DIRECT_MEDIA_EXT_REGEX.test(parsedUrl.pathname) && !normalizedUrl.toLowerCase().includes('.m3u8');
        const customCh = {
            id: 'manual_url_' + Math.random().toString(36).substring(2, 8),
            name: `Özel Akış (${isDirectVod ? 'VOD' : 'HLS'})`,
            category: isDirectVod ? 'Filmler' : 'TV',
            group: 'Manuel Link',
            sourceType: 'DIRECT',
            quality: 'HD',
            url: normalizedUrl,
            streamUrl: normalizedUrl,
            epg: 'Manuel Akış Yayını',
            isLive: !isDirectVod,
            logo: FALLBACK_B64
        };
        appState.allChannels.unshift(customCh);
        switchMediaTab(customCh.category);
        playMedia(customCh);
        showToast('Özel akış başlatılıyor 🚀');
    } else {
        showToast('Lütfen geçerli bir Hash veya URL girin.');
    }
}

export function loadSampleUrl(url) {
    const aceInput = document.getElementById('manualAceInput');
    const urlInput = document.getElementById('manualUrlInput');
    if (urlInput) urlInput.value = url;
    if (aceInput) aceInput.value = '';
}
