// StreamMesh Data Loader (Version, Channels, EPG Batch)

import { DEFAULT_CATALOG } from './constants.js';
import { state, persistFavorites, persistWatchPositions } from './state.js';
import { normalizeChannel } from './channelNormalizer.js';
import { applyFilters } from './categoryFilter.js';
import { prepareIdleChannel } from './player.js';
import { showToast } from './ui.js';

export async function loadVersionInfo() {
    try {
        const res = await fetch('/api/version', { cache: 'no-store' });
        if (!res.ok) return;
        const data = await res.json();
        const badge = document.getElementById('appVersionBadge');
        if (badge && data?.version) {
            badge.textContent = `v${data.version}`;
        }
        const note = document.getElementById('serverModeNote');
        if (note && data?.engine) {
            note.textContent = data.engine.includes('Mirror') ? 'Web Portalı Modu' : 'Yerel Medya Sunucusu';
        }
        if (data?.capabilities && typeof data.capabilities === 'object') {
            state.serverCapabilities = {
                ...state.serverCapabilities,
                ...data.capabilities
            };
        }
    } catch {
        // Keep default badge text
    }
}

export async function loadEpgBatch() {
    try {
        const res = await fetch('/api/epg/batch', { cache: 'no-store' });
        if (!res.ok) return;
        const data = await res.json();
        if (data && typeof data === 'object') {
            state.epgBatch = data;
            // Re-render current list cleanly with updated EPG titles without jumping pages
            const active = state.activeChannel;
            if (active && data[active.id]) {
                const curTitleEl = document.getElementById('epgCurrentTitle');
                const curTimeEl = document.getElementById('epgCurrentTime');
                if (curTitleEl && (!curTitleEl.textContent || curTitleEl.textContent === '—')) {
                    curTitleEl.textContent = data[active.id].title || 'Canlı Yayın';
                }
                if (curTimeEl && !curTimeEl.textContent) {
                    curTimeEl.textContent = data[active.id].time || '';
                }
            }
            applyFilters({ preservePage: true });
        }
    } catch {
        // EPG batch is optional
    }
}

async function fetchChannelsSignature() {
    try {
        const res = await fetch('/api/channels/signature', { cache: 'no-store' });
        if (!res.ok) return null;
        return await res.json();
    } catch {
        return null;
    }
}

function mergeServerChannelState(loaded) {
    let favChanged = false;
    let posChanged = false;
    for (const ch of loaded) {
        if (ch.isFavorite && !state.favorites.has(ch.id)) {
            state.favorites.add(ch.id);
            favChanged = true;
        } else if (!ch.isFavorite && state.favorites.has(ch.id)) {
            state.favorites.delete(ch.id);
            favChanged = true;
        }
        if (ch.lastPositionMs > 0) {
            const existing = state.watchPositions[ch.id];
            if (!existing || ch.lastPositionMs > (existing.posMs || 0)) {
                state.watchPositions[ch.id] = {
                    posMs: ch.lastPositionMs,
                    durationMs: existing?.durationMs || 0
                };
                posChanged = true;
            }
        }
    }
    if (favChanged) persistFavorites();
    if (posChanged) persistWatchPositions();
}

export async function loadChannelData(options = {}) {
    const silent = Boolean(options?.silent);
    const prevCount = state.allChannels.length;
    const wasFallback = state.isUsingFallbackCatalog;

    let loaded = [];
    let usedFallback = false;
    try {
        const res = await fetch('/api/channels', { cache: 'no-store' });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const json = await res.json();
        const rawList = Array.isArray(json) ? json : (Array.isArray(json?.channels) ? json.channels : []);
        loaded = rawList.map(normalizeChannel).filter((c) => c.id);
    } catch {
        if (silent && state.allChannels.length > 0 && !wasFallback) {
            // Keep existing real channels during transient network blips
            return;
        }
        usedFallback = true;
        loaded = DEFAULT_CATALOG.map((item) => ({
            ...normalizeChannel(item),
            isFallbackDemo: true
        }));
        if (!silent) {
            showToast('Sunucuya ulaşılamadı, çevrimdışı katalog gösteriliyor.');
        }
    }

    state.isUsingFallbackCatalog = usedFallback;
    state.allChannels = loaded;

    if (!usedFallback) {
        mergeServerChannelState(loaded);
        const sigData = await fetchChannelsSignature();
        if (sigData?.signature) {
            state.channelsSignature = String(sigData.signature);
        }
    }

    applyFilters({ preservePage: silent });

    if (!silent && loaded.length > 0 && !state.activeChannel) {
        prepareIdleChannel(loaded[0]);
    }

    if (silent && !usedFallback) {
        const delta = loaded.length - prevCount;
        if (wasFallback && loaded.length > 0) {
            showToast(`Sunucu bağlandı, ${loaded.length} içerik yüklendi.`);
        } else if (delta > 0) {
            showToast(`Kanal listesi güncellendi (+${delta} yeni).`);
        } else if (delta !== 0) {
            showToast('Kanal listesi güncellendi.');
        }
    }

    if (!silent) {
        loadVersionInfo();
        loadEpgBatch();
    }
}

let isCheckingRefresh = false;

async function checkForChannelUpdates() {
    if (isCheckingRefresh || document.hidden) return;
    isCheckingRefresh = true;
    try {
        if (state.isUsingFallbackCatalog) {
            await loadChannelData({ silent: true });
            return;
        }
        const sigData = await fetchChannelsSignature();
        if (!sigData?.signature) return;
        const nextSig = String(sigData.signature);
        if (!state.channelsSignature) {
            state.channelsSignature = nextSig;
            return;
        }
        if (nextSig !== state.channelsSignature) {
            state.channelsSignature = nextSig;
            await loadChannelData({ silent: true });
        }
    } finally {
        isCheckingRefresh = false;
    }
}

export function startChannelAutoRefresh() {
    if (state.channelsRefreshTimer) {
        clearInterval(state.channelsRefreshTimer);
    }
    state.channelsRefreshTimer = setInterval(checkForChannelUpdates, 10000);
    window.addEventListener('focus', checkForChannelUpdates);
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden) checkForChannelUpdates();
    });
}
