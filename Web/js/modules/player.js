// StreamMesh Unified HTML5 / HLS / P2P / Radio Player

import { state, persistWatchPositions } from './state.js';
import {
    showToast,
    sanitizeMediaUrl,
    populateLogoSlot,
    getMonogramMeta,
    formatDurationMs,
    computeEpgProgress,
    openModal,
    closeModal
} from './ui.js';
import { updateFavoriteButtonUI } from './favorites.js';
import { updateNavCounts } from './categoryFilter.js';

const ASPECT_MODES = [
    { label: '16:9', fit: 'contain' },
    { label: 'Kapla', fit: 'cover' },
    { label: 'Doldur', fit: 'fill' },
    { label: 'Orijinal', fit: 'none' }
];

function getVideo() {
    return document.getElementById('videoPlayer');
}

function detectFormatLabel(ch, resolvedUrl = '') {
    const src = String(ch?.routerType || ch?.sourceType || '').toUpperCase();
    if (src === 'ACESTREAM' || String(ch?.url || '').startsWith('acestream://')) return 'P2P';
    if (ch?.category === 'Radyo') return 'RADYO';
    const check = String(resolvedUrl || ch?.url || '').toLowerCase();
    if (check.includes('.m3u8')) return 'HLS';
    if (check.includes('.mkv')) return 'MKV';
    if (check.includes('.avi')) return 'AVI';
    if (check.includes('.webm')) return 'WEBM';
    if (check.includes('.mp3') || check.includes('.aac')) return 'SES';
    if (check.includes('.mp4')) return 'MP4';
    if (src === 'YOUTUBE') return 'YT';
    return ch?.isLive ? 'HLS' : 'VOD';
}

let playGeneration = 0;

function stopDvrPolling({ resetOffset = true } = {}) {
    if (state.dvrPollTimer) {
        clearInterval(state.dvrPollTimer);
        state.dvrPollTimer = null;
    }
    state.dvrState = {
        active: false,
        hasDvrWindow: false,
        isPaused: false,
        earliestSec: 0,
        latestSec: 0,
        windowSec: 0,
        seekOffsetSec: resetOffset ? -1 : state.dvrState.seekOffsetSec
    };
    if (resetOffset) {
        const goLiveBtn = document.getElementById('btnGoLive');
        goLiveBtn?.classList.add('hidden');
    }
}

function getDvrQueryParams(ch) {
    if (!ch) return '';
    const src = String(ch.routerType || ch.sourceType || '').toUpperCase();
    if (src === 'ACESTREAM' || String(ch.url || '').startsWith('acestream://')) {
        const match = String(ch.url || '').match(/([a-fA-F0-9]{40})/);
        if (match) return `infohash=${encodeURIComponent(match[1].toLowerCase())}`;
    }
    if (ch.id) return `id=${encodeURIComponent(ch.id)}`;
    return '';
}

function updateLiveIndicator() {
    const video = getVideo();
    const meta = document.getElementById('playbackTimeText');
    const goLiveBtn = document.getElementById('btnGoLive');
    if (!meta || !video || !state.activeChannel) return;

    if (!state.activeChannel.isLive && Number.isFinite(video.duration)) {
        meta.classList.remove('behind');
        goLiveBtn?.classList.add('hidden');
        meta.textContent = `${formatDurationMs(video.currentTime * 1000)} / ${formatDurationMs(video.duration * 1000)}`;
        return;
    }

    let behindSec = 0;
    if (video.seekable && video.seekable.length > 0) {
        const liveEdge = video.seekable.end(video.seekable.length - 1);
        if (Number.isFinite(liveEdge) && Number.isFinite(video.currentTime)) {
            behindSec = Math.max(0, liveEdge - video.currentTime);
        }
    }

    const inServerSeek = state.dvrState.seekOffsetSec >= 0;
    const isBehind = inServerSeek || behindSec > 12 || video.paused;

    if (video.paused && state.activeChannel.isLive) {
        meta.textContent = 'DURAKLATILDI';
        meta.classList.add('behind');
        goLiveBtn?.classList.remove('hidden');
    } else if (isBehind) {
        if (inServerSeek && state.dvrState.latestSec > state.dvrState.seekOffsetSec) {
            const diff = Math.max(0, state.dvrState.latestSec - state.dvrState.seekOffsetSec);
            meta.textContent = `GERİDE (-${formatDurationMs(diff * 1000)})`;
        } else if (behindSec > 2) {
            meta.textContent = `GERİDE (-${formatDurationMs(behindSec * 1000)})`;
        } else {
            meta.textContent = 'DVR';
        }
        meta.classList.add('behind');
        goLiveBtn?.classList.remove('hidden');
    } else {
        meta.textContent = state.dvrState.active ? 'CANLI · DVR' : 'CANLI';
        meta.classList.remove('behind');
        goLiveBtn?.classList.add('hidden');
    }
}

function startDvrPolling(ch) {
    stopDvrPolling({ resetOffset: false });
    if (!ch || !ch.isLive || ch.category === 'Radyo') return;
    if (state.serverCapabilities && state.serverCapabilities.dvr === false) return;

    const query = getDvrQueryParams(ch);
    if (!query) return;

    const pollOnce = async () => {
        if (!state.activeChannel || state.activeChannel.id !== ch.id) return;
        try {
            const res = await fetch(`/api/dvr/status?${query}`, { cache: 'no-store' });
            if (!res.ok) return;
            const data = await res.json();
            if (!state.activeChannel || state.activeChannel.id !== ch.id) return;
            state.dvrState = {
                ...state.dvrState,
                active: Boolean(data?.active),
                hasDvrWindow: Boolean(data?.hasDvrWindow),
                isPaused: Boolean(data?.isPaused),
                earliestSec: Number(data?.earliestSec || 0),
                latestSec: Number(data?.latestSec || 0),
                windowSec: Number(data?.windowSec || 0)
            };
            updateLiveIndicator();
        } catch {
            // Optional DVR status telemetry
        }
    };

    pollOnce();
    state.dvrPollTimer = setInterval(pollOnce, 5000);
}

async function syncServerDvrPause(paused) {
    const ch = state.activeChannel;
    if (!ch || !ch.isLive || !state.dvrState.active) return;
    try {
        const payload = { paused: Boolean(paused) };
        const src = String(ch.routerType || ch.sourceType || '').toUpperCase();
        if (src === 'ACESTREAM' || String(ch.url || '').startsWith('acestream://')) {
            const match = String(ch.url || '').match(/([a-fA-F0-9]{40})/);
            if (match) payload.infohash = match[1].toLowerCase();
        }
        if (ch.id) payload.id = ch.id;
        await fetch('/api/dvr/pause', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
    } catch {
        // Ignore if running against remote preview server
    }
}

function destroyActiveEngines() {
    if (state.hlsInstance) {
        try {
            state.hlsInstance.destroy();
        } catch {
            // Ignore cleanup errors
        }
        state.hlsInstance = null;
    }
    if (state.mpegtsInstance) {
        try {
            state.mpegtsInstance.pause();
            state.mpegtsInstance.unload();
            state.mpegtsInstance.detachMediaElement();
            state.mpegtsInstance.destroy();
        } catch {
            // Ignore cleanup errors
        }
        state.mpegtsInstance = null;
    }
}

function destroyHls() {
    destroyActiveEngines();
}

function setOverlays({ idle = false, loading = false, error = false, resume = false, radio = false }) {
    document.getElementById('playerIdle')?.classList.toggle('hidden', !idle);
    document.getElementById('loadingOverlay')?.classList.toggle('hidden', !loading);
    document.getElementById('errorOverlay')?.classList.toggle('hidden', !error);
    document.getElementById('resumeOverlay')?.classList.toggle('hidden', !resume);
    document.getElementById('radioStage')?.classList.toggle('hidden', !radio);
}

function showError(title, message) {
    const t = document.getElementById('errorTitle');
    const m = document.getElementById('errorMessage');
    if (t) t.textContent = title;
    if (m) m.textContent = message;
    setOverlays({ error: true });
}

function updateActiveCardHighlight(channelId) {
    document.querySelectorAll('.channel-card').forEach((card) => {
        card.classList.toggle('active', card.getAttribute('data-channel-id') === channelId);
    });
}

function renderSourceSelector(ch) {
    const select = document.getElementById('sourceSelect');
    if (!select) return;
    if (!ch || (ch.sourcesCount || 1) <= 1) {
        select.classList.add('hidden');
        select.innerHTML = '';
        return;
    }
    select.innerHTML = '';
    const labels = Array.isArray(ch.sourceLabels) && ch.sourceLabels.length > 0
        ? ch.sourceLabels
        : Array.from({ length: ch.sourcesCount }, (_, i) => `Kaynak ${i + 1}`);
    labels.forEach((label, idx) => {
        const opt = document.createElement('option');
        opt.value = String(idx);
        opt.textContent = label;
        opt.selected = idx === state.selectedSourceIndex;
        select.appendChild(opt);
    });
    select.classList.remove('hidden');
}

function updateInfoPanel(ch, formatLabel) {
    const titleEl = document.getElementById('activeTitle');
    const metaEl = document.getElementById('activeMetaLine');
    const overviewEl = document.getElementById('activeOverview');
    const badgeEl = document.getElementById('formatBadge');
    const logoSlot = document.getElementById('activeLogoSlot');

    if (titleEl) titleEl.textContent = ch.name;
    if (badgeEl) badgeEl.textContent = formatLabel;
    populateLogoSlot(logoSlot, ch.name, ch.logo);
    updateFavoriteButtonUI(ch);

    const parts = [ch.group || ch.category];
    if (ch.quality) parts.push(ch.quality);
    if (ch.releaseYear) parts.push(ch.releaseYear);
    if (ch.imdbRating) parts.push(`IMDb ${ch.imdbRating}`);
    if (ch.hasCustomHeaders) parts.push('Özel Başlık');
    if (ch.isStreamMeshRequired && ch.routerType && ch.routerType !== 'DIRECT') {
        parts.push(`Router: ${ch.routerType}`);
    }
    if (metaEl) metaEl.textContent = parts.filter(Boolean).join(' · ');

    if (overviewEl) {
        const extra = ch.cast ? `${ch.overview ? ch.overview + ' — ' : ''}Oyuncular: ${ch.cast}` : ch.overview;
        overviewEl.textContent = extra || '';
        overviewEl.classList.toggle('hidden', !extra);
    }

    const epgNow = state.epgBatch[ch.id];
    const curTitle = epgNow?.title || ch.epg || (ch.isLive ? 'Canlı Yayın' : ch.group);
    const curTime = epgNow?.time || ch.epgTime || '';
    const curTitleEl = document.getElementById('epgCurrentTitle');
    const curTimeEl = document.getElementById('epgCurrentTime');
    const nextTitleEl = document.getElementById('epgNextTitle');
    const progFill = document.getElementById('epgProgressFill');

    if (curTitleEl) curTitleEl.textContent = curTitle;
    if (curTimeEl) curTimeEl.textContent = curTime;
    if (nextTitleEl) nextTitleEl.textContent = ch.nextEpg || (ch.isLive ? 'Bilgi bekleniyor' : '—');
    if (progFill) progFill.style.width = `${computeEpgProgress(curTime)}%`;

    renderSourceSelector(ch);
}

async function fetchLiveEpgForChannel(ch) {
    try {
        const res = await fetch(`/api/epg?id=${encodeURIComponent(ch.id)}`, { cache: 'no-store' });
        if (!res.ok) return;
        const data = await res.json();
        if (state.activeChannel?.id !== ch.id || data?.disabled) return;

        const curTitleEl = document.getElementById('epgCurrentTitle');
        const curTimeEl = document.getElementById('epgCurrentTime');
        const nextTitleEl = document.getElementById('epgNextTitle');
        const progFill = document.getElementById('epgProgressFill');

        if (data?.current) {
            if (curTitleEl) curTitleEl.textContent = data.current.title || ch.epg || 'Canlı Yayın';
            const tr = data.current.timeRange || '';
            if (curTimeEl) curTimeEl.textContent = tr;
            if (progFill) progFill.style.width = `${computeEpgProgress(tr)}%`;
        }
        if (data?.next && nextTitleEl) {
            const nt = data.next.timeRange ? `${data.next.timeRange.split('-')[0].trim()} ${data.next.title}` : data.next.title;
            nextTitleEl.textContent = nt || '—';
        }
    } catch {
        // Optional live EPG enrichment
    }
}

export function prepareIdleChannel(ch) {
    if (!ch || state.activeChannel) return;
    const titleEl = document.getElementById('idleTitle');
    const descEl = document.getElementById('idleDesc');
    const kickerEl = document.getElementById('idleKicker');
    const backdropEl = document.getElementById('idleBackdrop');
    if (kickerEl) kickerEl.textContent = `${ch.category === 'TV' ? 'Canlı TV' : ch.category} · ${ch.group || 'Genel'}`;
    if (titleEl) titleEl.textContent = ch.name;
    if (descEl) descEl.textContent = ch.overview || ch.epg || 'Yayını başlatmak için aşağıdaki düğmeye tıklayın veya listeden başka bir içerik seçin.';
    const safeBackdrop = sanitizeMediaUrl(ch.backdropUrl || ch.logo);
    if (backdropEl && safeBackdrop) {
        backdropEl.style.backgroundImage = `url("${safeBackdrop.replace(/"/g, '%22')}")`;
    }
    updateInfoPanel(ch, detectFormatLabel(ch));
}

function startWatchProgressSync(ch, video) {
    if (state.progressSaveTimer) {
        clearInterval(state.progressSaveTimer);
        state.progressSaveTimer = null;
    }
    if (ch.isLive || ch.category === 'Radyo') return;

    state.progressSaveTimer = setInterval(async () => {
        if (!video || video.paused || !state.activeChannel || state.activeChannel.id !== ch.id) return;
        const posMs = Math.floor((video.currentTime || 0) * 1000);
        const durMs = Number.isFinite(video.duration) ? Math.floor(video.duration * 1000) : 0;
        if (posMs < 2000) return;

        state.watchPositions[ch.id] = { posMs, durationMs: durMs };
        persistWatchPositions();
        updateNavCounts();

        try {
            await fetch('/api/watch/progress', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ id: ch.id, positionMs: posMs })
            });
        } catch {
            // Keep local progress if remote/offline
        }
    }, 10000);
}

function requestPinUnlock(ch, onUnlocked) {
    state.pendingPinCallback = onUnlocked;
    const nameEl = document.getElementById('pinChannelName');
    const errEl = document.getElementById('pinError');
    const input = document.getElementById('pinInput');
    if (nameEl) nameEl.textContent = `'${ch.name}' kilitli. Devam etmek için 4 haneli PIN girin.`;
    if (errEl) errEl.classList.add('hidden');
    if (input) {
        input.value = '';
        setTimeout(() => input.focus(), 80);
    }
    openModal('pinModal');
}

export async function handlePinSubmit(event) {
    event.preventDefault();
    const input = document.getElementById('pinInput');
    const errEl = document.getElementById('pinError');
    const pin = String(input?.value || '').trim();
    if (!/^\d{4}$/.test(pin)) {
        if (errEl) {
            errEl.textContent = 'Lütfen 4 haneli rakam girin.';
            errEl.classList.remove('hidden');
        }
        return;
    }

    try {
        const res = await fetch('/api/pin/verify', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ pin })
        });
        const data = await res.json();
        if (res.ok && data?.valid) {
            state.unlockedAllLocked = true;
            closeModal('pinModal');
            const cb = state.pendingPinCallback;
            state.pendingPinCallback = null;
            if (typeof cb === 'function') cb();
        } else {
            if (errEl) {
                errEl.textContent = 'Geçersiz PIN kodu.';
                errEl.classList.remove('hidden');
            }
        }
    } catch {
        if (errEl) {
            errEl.textContent = 'PIN doğrulama servisine ulaşılamadı.';
            errEl.classList.remove('hidden');
        }
    }
}

function attachStreamSource(url, ch, useDirect) {
    const video = getVideo();
    if (!video) return;

    const gen = ++playGeneration;
    const isCurrent = () => gen === playGeneration && state.activeChannel?.id === ch.id;

    destroyHls();
    const isRadio = ch.category === 'Radyo';
    setOverlays({ loading: true, radio: isRadio });

    const formatLabel = detectFormatLabel(ch, url);
    updateInfoPanel(ch, formatLabel);

    if (isRadio) {
        const mono = getMonogramMeta(ch.name);
        const rm = document.getElementById('radioMonogram');
        const rt = document.getElementById('radioTitle');
        const rs = document.getElementById('radioSub');
        if (rm) {
            rm.textContent = mono.initials;
            rm.style.backgroundColor = mono.color;
        }
        if (rt) rt.textContent = ch.name;
        if (rs) rs.textContent = ch.epg || 'Canlı radyo yayını';
    }

    const applyResumeIfNeeded = () => {
        if (!isCurrent()) return;
        const savedPos = state.watchPositions[ch.id]?.posMs ?? ch.lastPositionMs ?? 0;
        if (!ch.isLive && savedPos > 3000 && Number.isFinite(video.duration) && savedPos / 1000 < video.duration - 10) {
            if (video.currentTime < 2) {
                video.currentTime = savedPos / 1000;
                showToast(`Kaldığınız yerden devam ediliyor: ${formatDurationMs(savedPos)}`);
            }
        }
    };

    const onPlaySuccess = () => {
        if (!isCurrent()) return;
        setOverlays({ radio: isRadio });
        if (Number.isFinite(video.duration) && video.duration > 0) {
            applyResumeIfNeeded();
        } else if (!ch.isLive) {
            video.addEventListener('loadedmetadata', applyResumeIfNeeded, { once: true });
        }
        startWatchProgressSync(ch, video);
    };

    const tryPlay = (allowSilentAbort = false) => {
        if (!isCurrent()) return;
        const p = video.play();
        if (p && typeof p.then === 'function') {
            p.then(onPlaySuccess).catch((err) => {
                if (!isCurrent()) return;
                if (allowSilentAbort && (err?.name === 'AbortError' || err?.name === 'NotSupportedError')) {
                    return;
                }
                if (err?.name === 'NotAllowedError') {
                    setOverlays({ resume: true, radio: isRadio });
                } else {
                    showError('Oynatma başlatılamadı', 'Kaynak desteklenmiyor veya erişilemiyor olabilir.');
                }
            });
        }
    };

    const isAceChannel =
        formatLabel === 'P2P' ||
        String(ch.routerType || '').toUpperCase() === 'ACESTREAM' ||
        url.includes('/stream/ace');

    const isRawTsFile = /\.ts(\?|$)/i.test(url) && !url.includes('.m3u8');

    const isExplicitVodOrAudio = /^(MP4|MKV|AVI|WEBM|SES|RADYO)$/.test(formatLabel);

    const playWithMpegTs = (streamUrl) => {
        let resolvedUrl = streamUrl;
        try {
            resolvedUrl = new URL(streamUrl, window.location.href).href;
        } catch {
            resolvedUrl = streamUrl;
        }
        const loadingEl = document.getElementById('loadingText');
        if (loadingEl) {
            loadingEl.textContent = isAceChannel
                ? 'AceStream P2P akışı başlatılıyor…'
                : 'Yayın bağlanıyor…';
        }
        if (typeof window.mpegts === 'undefined' || !window.mpegts.isSupported()) {
            video.src = resolvedUrl;
            video.load();
            tryPlay(false);
            return;
        }
        destroyActiveEngines();
        const player = window.mpegts.createPlayer(
            {
                type: 'mpegts',
                isLive: Boolean(ch.isLive || isAceChannel),
                url: resolvedUrl,
                cors: true
            },
            {
                enableWorker: true,
                enableStashBuffer: true,
                stashInitialSize: 256 * 1024,
                autoCleanupSourceBuffer: true,
                liveBufferLatencyChasing: false
            }
        );
        state.mpegtsInstance = player;
        let hasRenderedFrame = false;
        let playAttempted = false;
        let stallTimer = null;

        const clearStallTimer = () => {
            if (stallTimer) {
                clearTimeout(stallTimer);
                stallTimer = null;
            }
        };

        const markPlaying = () => {
            clearStallTimer();
            if (!isCurrent() || state.mpegtsInstance !== player) return;
            hasRenderedFrame = true;
            onPlaySuccess();
        };

        video.addEventListener('playing', markPlaying, { once: true });
        video.addEventListener('canplay', () => {
            if (!isCurrent() || state.mpegtsInstance !== player) return;
            if (!playAttempted) {
                playAttempted = true;
                tryPlay(true);
            }
        }, { once: true });
        video.addEventListener('loadeddata', () => {
            if (!isCurrent() || state.mpegtsInstance !== player) return;
            if (!playAttempted) {
                playAttempted = true;
                tryPlay(true);
            }
        }, { once: true });

        stallTimer = setTimeout(() => {
            if (!isCurrent() || state.mpegtsInstance !== player || hasRenderedFrame) return;
            if (!video.paused && video.readyState >= 2 && video.currentTime > 0) {
                markPlaying();
                return;
            }
            if (video.seekable && video.seekable.length > 0 && video.seekable.end(video.seekable.length - 1) > 3 && video.readyState < 3) {
                showError(
                    'Yayın tarayıcıda çözümlenemedi',
                    'Veri geliyor ancak görüntü başlatılamadı. Yayının kodeği (ör. H.265/HEVC veya AC3) tarayıcı tarafından desteklenmiyor olabilir.'
                );
            }
        }, 18000);

        player.attachMediaElement(video);
        player.on(window.mpegts.Events.ERROR, (_type, detail) => {
            clearStallTimer();
            if (!isCurrent()) return;
            destroyActiveEngines();
            showError(
                isAceChannel ? 'AceStream P2P akışı başlatılamadı' : 'Yayın bağlantısı kurulamadı',
                isAceChannel
                    ? 'AceStream Engine açık olmalı ve P2P eşleri bağlantıya izin vermelidir.'
                    : `Kaynak yanıt vermiyor (${detail || 'akış hatası'}).`
            );
        });
        player.load();
    };

    const playWithHlsDvr = (streamUrl) => {
        const hls = new window.Hls({
            enableWorker: true,
            lowLatencyMode: false,
            backBufferLength: 600,
            maxBufferLength: 45,
            maxMaxBufferLength: 120,
            liveSyncDurationCount: 3,
            liveMaxLatencyDurationCount: 12,
            manifestLoadingTimeOut: isAceChannel ? 28000 : 18000,
            manifestLoadingMaxRetry: isAceChannel ? 3 : 2,
            levelLoadingTimeOut: 20000
        });
        state.hlsInstance = hls;
        hls.loadSource(streamUrl);
        hls.attachMedia(video);
        hls.on(window.Hls.Events.MANIFEST_PARSED, () => {
            if (!isCurrent()) return;
            if (isAceChannel) {
                const badgeEl = document.getElementById('formatBadge');
                if (badgeEl) badgeEl.textContent = 'P2P · HLS';
            }
            tryPlay(false);
            startDvrPolling(ch);
        });
        hls.on(window.Hls.Events.ERROR, (_evt, data) => {
            if (!data?.fatal || !isCurrent()) return;
            if (data.type === window.Hls.ErrorTypes.NETWORK_ERROR) {
                const httpCode = Number(data?.response?.code || 0);
                // Only fall back to mpegts.js when the server actually responded with non-HLS bytes (not 404/502)
                if (data.details === 'manifestParsingError' && httpCode < 400 && !useDirect && ch.isLive) {
                    playWithMpegTs(streamUrl);
                    return;
                }
                // Automatic direct-URL fallback when router/proxy fails (guard against HTTPS mixed content)
                const isMixedContent = window.location.protocol === 'https:' && /^http:\/\//i.test(ch.url || '');
                if (!useDirect && ch.url && /^https?:\/\//i.test(ch.url) && !isAceChannel && !isMixedContent) {
                    state.lastAttemptUsedDirect = true;
                    attachStreamSource(ch.url, ch, true);
                    return;
                }
                showError(
                    isAceChannel ? 'AceStream P2P akışı başlatılamadı' : 'Yayın bağlantısı kurulamadı',
                    isAceChannel
                        ? 'AceStream Engine açık olmalı ve P2P eşlerinden veri alınabilmelidir.'
                        : (isMixedContent ? 'HTTPS sayfasında HTTP akışı proxy üzerinden başlatılamadı.' : 'Sunucu veya CDN yanıt vermiyor.')
                );
            } else if (data.type === window.Hls.ErrorTypes.MEDIA_ERROR) {
                hls.recoverMediaError();
            } else {
                destroyHls();
                showError('Medya çözümlenemedi', 'Tarayıcı bu yayın kodeğini desteklemiyor olabilir.');
            }
        });
    };

    if (isRawTsFile) {
        playWithMpegTs(url);
        return;
    }

    if (!isExplicitVodOrAudio && (ch.isLive || isAceChannel || formatLabel === 'HLS' || url.includes('.m3u8'))) {
        if (typeof window.Hls !== 'undefined' && window.Hls.isSupported()) {
            const loadingEl = document.getElementById('loadingText');
            if (loadingEl) {
                loadingEl.textContent = isAceChannel
                    ? 'AceStream P2P DVR proxy üzerinden hazırlanıyor…'
                    : 'Yayın bağlanıyor…';
            }
            playWithHlsDvr(url);
            return;
        }
        // Native HLS (Safari / iOS)
        video.src = url;
        video.load();
        tryPlay(false);
        startDvrPolling(ch);
        return;
    }

    video.src = url;
    video.load();
    tryPlay(false);
}

export function playMedia(channel, options = {}) {
    if (!channel) return;

    if (channel.isLocked && !state.unlockedAllLocked && !options.pinVerified) {
        requestPinUnlock(channel, () => playMedia(channel, { ...options, pinVerified: true }));
        return;
    }

    state.activeChannel = channel;
    state.selectedSourceIndex = typeof options.sourceIndex === 'number' ? options.sourceIndex : 0;
    updateActiveCardHighlight(channel.id);

    const forceDirect = Boolean(options.forceDirect);
    const hasHttpDirect = /^https?:\/\//i.test(channel.url || '');
    const routerUrl = sanitizeMediaUrl(channel.streamUrl || `/stream/${encodeURIComponent(channel.id)}`);

    let targetUrl = routerUrl;
    let useDirect = false;

    if ((forceDirect || channel.isFallbackDemo) && hasHttpDirect) {
        targetUrl = channel.url;
        useDirect = true;
    } else if (!routerUrl && hasHttpDirect) {
        targetUrl = channel.url;
        useDirect = true;
    } else {
        const params = [];
        if (state.selectedSourceIndex > 0 && routerUrl.startsWith('/stream/')) {
            params.push(`sourceIndex=${state.selectedSourceIndex}`);
        }
        if (typeof options.startSec === 'number' && options.startSec >= 0 && routerUrl.startsWith('/stream/')) {
            params.push(`start=${Math.floor(options.startSec)}`);
        }
        if (params.length > 0) {
            const sep = routerUrl.includes('?') ? '&' : '?';
            targetUrl = `${routerUrl}${sep}${params.join('&')}`;
        }
    }

    if (typeof options.startSec === 'number' && options.startSec >= 0) {
        state.dvrState.seekOffsetSec = Math.floor(options.startSec);
    } else {
        stopDvrPolling();
    }

    state.lastAttemptUsedDirect = useDirect;
    attachStreamSource(targetUrl, channel, useDirect);
    fetchLiveEpgForChannel(channel);
}

export function playManualStream() {
    const input = document.getElementById('manualStreamInput');
    const raw = String(input?.value || '').trim();
    if (!raw) {
        showToast('Lütfen bir AceStream hash veya yayın adresi girin.');
        return;
    }

    let aceHash = '';
    if (/^[a-fA-F0-9]{40}$/.test(raw)) {
        aceHash = raw.toLowerCase();
    } else if (/^acestream:\/\//i.test(raw)) {
        const extracted = raw.replace(/^acestream:\/\//i, '').trim();
        if (/^[a-fA-F0-9]{40}$/.test(extracted)) aceHash = extracted.toLowerCase();
    }

    if (aceHash) {
        const manualCh = {
            id: `ace_${aceHash.slice(0, 8)}`,
            name: `AceStream (${aceHash.slice(0, 8)}…)`,
            category: 'TV',
            group: 'AceStream P2P',
            sourceType: 'ACESTREAM',
            routerType: 'ACESTREAM',
            url: `acestream://${aceHash}`,
            streamUrl: `/stream/ace?infohash=${encodeURIComponent(aceHash)}`,
            isLive: true,
            isStreamMeshRequired: true,
            sourcesCount: 1,
            epg: 'P2P Canlı Akış'
        };
        playMedia(manualCh);
        return;
    }

    const safeUrl = sanitizeMediaUrl(raw);
    if (!safeUrl || (!safeUrl.startsWith('http://') && !safeUrl.startsWith('https://'))) {
        showToast('Geçersiz adres. 40 haneli AceStream hash veya HTTP/HTTPS URL girin.');
        return;
    }

    const manualCh = {
        id: `manual_${Date.now()}`,
        name: 'Manuel Yayın',
        category: 'TV',
        group: 'Doğrudan URL',
        sourceType: 'DIRECT',
        routerType: 'DIRECT',
        url: safeUrl,
        streamUrl: `/api/proxy?url=${encodeURIComponent(safeUrl)}`,
        isLive: safeUrl.includes('.m3u8'),
        sourcesCount: 1,
        epg: safeUrl
    };
    playMedia(manualCh, { forceDirect: false });
}

export function resumeActivePlayback() {
    const video = getVideo();
    if (!video) return;
    video.play()
        .then(() => setOverlays({ radio: state.activeChannel?.category === 'Radyo' }))
        .catch(() => showToast('Oynatma başlatılamadı.'));
}

export function retryActivePlayback(forceAlternative = false) {
    if (!state.activeChannel) return;
    playMedia(state.activeChannel, { forceDirect: forceAlternative ? !state.lastAttemptUsedDirect : state.lastAttemptUsedDirect });
}

export function togglePlayPause() {
    const video = getVideo();
    if (!video) return;
    if (!state.activeChannel) {
        if (state.allChannels.length > 0) playMedia(state.allChannels[0]);
        return;
    }
    if (video.paused) {
        syncServerDvrPause(false);
        video.play().catch(() => {});
    } else {
        syncServerDvrPause(true);
        video.pause();
    }
    updateLiveIndicator();
}

export function goLive() {
    const ch = state.activeChannel;
    const video = getVideo();
    if (!ch) return;
    syncServerDvrPause(false);
    if (state.dvrState.seekOffsetSec >= 0) {
        state.dvrState.seekOffsetSec = -1;
        playMedia(ch, { sourceIndex: state.selectedSourceIndex, startSec: -1 });
        showToast('Canlı yayına dönülüyor.');
        return;
    }
    if (video && video.seekable && video.seekable.length > 0) {
        const liveEdge = video.seekable.end(video.seekable.length - 1);
        if (Number.isFinite(liveEdge)) {
            video.currentTime = Math.max(0, liveEdge - 2);
            video.play().catch(() => {});
            showToast('Canlı yayına dönüldü.');
            updateLiveIndicator();
            return;
        }
    }
    playMedia(ch, { sourceIndex: state.selectedSourceIndex });
}

export function seekVideo(seconds) {
    const video = getVideo();
    const ch = state.activeChannel;
    if (!video || !Number.isFinite(video.currentTime)) return;

    if (!ch?.isLive || !video.seekable || video.seekable.length === 0) {
        video.currentTime = Math.max(0, video.currentTime + seconds);
        updateLiveIndicator();
        return;
    }

    const bufStart = video.seekable.start(0);
    const bufEnd = video.seekable.end(video.seekable.length - 1);
    const target = video.currentTime + seconds;

    if (target >= bufStart && target <= bufEnd - 1) {
        video.currentTime = target;
        updateLiveIndicator();
        return;
    }

    // If seeking past browser's buffer into server-side DVR window, request timeshift playlist
    if (state.dvrState.active && state.dvrState.hasDvrWindow) {
        const baseSec = state.dvrState.seekOffsetSec >= 0
            ? state.dvrState.seekOffsetSec
            : state.dvrState.latestSec;
        const serverTarget = Math.max(
            state.dvrState.earliestSec,
            Math.min(state.dvrState.latestSec, baseSec + seconds)
        );
        if (seconds > 0 && serverTarget >= state.dvrState.latestSec - 6) {
            goLive();
            return;
        }
        state.dvrState.seekOffsetSec = Math.floor(serverTarget);
        playMedia(ch, { sourceIndex: state.selectedSourceIndex, startSec: state.dvrState.seekOffsetSec });
        showToast(`DVR: ${seconds < 0 ? `${Math.abs(seconds)} sn geri` : `${seconds} sn ileri`}`);
        return;
    }

    video.currentTime = Math.max(bufStart, Math.min(bufEnd - 1, target));
    updateLiveIndicator();
}

export function toggleMute() {
    const video = getVideo();
    if (!video) return;
    video.muted = !video.muted;
    showToast(video.muted ? 'Ses kapatıldı.' : 'Ses açıldı.');
}

export function cycleAspectRatio() {
    const video = getVideo();
    const btn = document.getElementById('btnAspect');
    state.aspectMode = (state.aspectMode + 1) % ASPECT_MODES.length;
    const mode = ASPECT_MODES[state.aspectMode];
    if (video) video.style.objectFit = mode.fit;
    if (btn) btn.textContent = mode.label;
}

export async function togglePiP() {
    const video = getVideo();
    if (!video) return;
    try {
        if (document.pictureInPictureElement) {
            await document.exitPictureInPicture();
        } else if (video.requestPictureInPicture) {
            await video.requestPictureInPicture();
        } else {
            showToast('Tarayıcınız resim içinde resim modunu desteklemiyor.');
        }
    } catch {
        showToast('Resim içinde resim başlatılamadı.');
    }
}

export function toggleFullscreen() {
    const container = document.getElementById('videoContainer');
    if (!container) return;
    if (document.fullscreenElement) {
        document.exitFullscreen().catch(() => {});
    } else if (container.requestFullscreen) {
        container.requestFullscreen().catch(() => {});
    }
}

export async function copyCurrentStreamUrl() {
    const ch = state.activeChannel;
    if (!ch) {
        showToast('Önce bir yayın seçin.');
        return;
    }
    const url = `${window.location.origin}${ch.streamUrl || `/stream/${encodeURIComponent(ch.id)}`}`;
    try {
        await navigator.clipboard.writeText(url);
        showToast('Yayın adresi kopyalandı.');
    } catch {
        showToast('Kopyalama desteklenmiyor.');
    }
}

export function initPlayerListeners() {
    const video = getVideo();
    if (!video) return;

    const updatePlayIcon = () => {
        const icon = document.getElementById('iconPlayPause');
        if (!icon) return;
        icon.innerHTML = video.paused
            ? '<path d="M8 5v14l11-7z"/>'
            : '<path d="M6 5h4v14H6zM14 5h4v14h-4z"/>';
    };

    const hideLoadingIfPlaying = () => {
        if (!state.activeChannel) return;
        const loadingOverlay = document.getElementById('loadingOverlay');
        if (loadingOverlay && !loadingOverlay.classList.contains('hidden')) {
            setOverlays({ radio: state.activeChannel.category === 'Radyo' });
        }
    };

    video.addEventListener('play', () => {
        updatePlayIcon();
        updateLiveIndicator();
    });
    video.addEventListener('playing', () => {
        updatePlayIcon();
        updateLiveIndicator();
        hideLoadingIfPlaying();
    });
    video.addEventListener('pause', () => {
        updatePlayIcon();
        updateLiveIndicator();
    });
    video.addEventListener('timeupdate', () => {
        updateLiveIndicator();
        if (!video.paused && video.currentTime > 0.1) {
            hideLoadingIfPlaying();
        }
    });
    video.addEventListener('error', () => {
        if (!state.activeChannel) return;
        const errOverlay = document.getElementById('errorOverlay');
        if (errOverlay && !errOverlay.classList.contains('hidden')) return;
        if (!video.error) return;
        showError('Yayın yüklenemedi', 'Kaynak yanıt vermiyor veya biçim desteklenmiyor.');
    });
}
