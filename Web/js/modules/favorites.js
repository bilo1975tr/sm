// StreamMesh Favorites Management (Synced with Server when Permitted + localStorage fallback)

import { state, persistFavorites } from './state.js';
import { showToast } from './ui.js';

export function isChannelFavorite(channelId) {
    return state.favorites.has(channelId);
}

export function updateFavoriteButtonUI(channel) {
    const btn = document.getElementById('btnToggleFav');
    if (!btn) return;
    const fav = channel ? isChannelFavorite(channel.id) : false;
    btn.classList.toggle('fav-active', fav);
    btn.setAttribute('aria-pressed', fav ? 'true' : 'false');
    btn.title = fav ? 'Favorilerden çıkar' : 'Favorilere ekle';
}

export async function toggleFavoriteById(channelId, onUpdated) {
    const ch = state.allChannels.find((c) => c.id === channelId);
    if (!ch) return;

    const nextFav = !state.favorites.has(channelId);
    if (nextFav) state.favorites.add(channelId);
    else state.favorites.delete(channelId);
    ch.isFavorite = nextFav;
    persistFavorites();
    updateFavoriteButtonUI(state.activeChannel);

    showToast(nextFav ? `${ch.name} favorilere eklendi.` : `${ch.name} favorilerden çıkarıldı.`);

    try {
        await fetch('/api/favorites/toggle', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ id: channelId, isFavorite: nextFav })
        });
    } catch {
        // Offline / read-only LAN fallback remains saved in localStorage
    }

    if (typeof onUpdated === 'function') onUpdated();
}

export function toggleFavoriteActive(onUpdated) {
    if (!state.activeChannel) {
        showToast('Önce bir yayın seçin.');
        return;
    }
    toggleFavoriteById(state.activeChannel.id, onUpdated);
}
