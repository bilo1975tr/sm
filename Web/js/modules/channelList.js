// StreamMesh Paginated Channel Grid & Series Grouping Renderer

import { PAGE_SIZE } from './constants.js';
import { state } from './state.js';
import { createLogoElement, formatDurationMs } from './ui.js';
import { playMedia } from './player.js';
import { openSeriesGroup } from './categoryFilter.js';

function buildSeriesCards(channels) {
    const groups = new Map();
    for (const ch of channels) {
        const key = ch.seriesBaseName || ch.name;
        if (!groups.has(key)) {
            groups.set(key, {
                title: key,
                logo: ch.logo,
                group: ch.group,
                seasons: new Set(),
                episodes: [],
                isLocked: false
            });
        }
        const entry = groups.get(key);
        if (!entry.logo && ch.logo) entry.logo = ch.logo;
        if (ch.seasonNumber > 0) entry.seasons.add(ch.seasonNumber);
        if (ch.isLocked) entry.isLocked = true;
        entry.episodes.push(ch);
    }
    return Array.from(groups.values());
}

export function renderChannelList() {
    const grid = document.getElementById('channelGrid');
    const pagination = document.getElementById('paginationBar');
    const indicator = document.getElementById('pageIndicator');
    const prevBtn = document.getElementById('btnPrevPage');
    const nextBtn = document.getElementById('btnNextPage');
    const viewCountLabel = document.getElementById('viewCountLabel');
    const metaText = document.getElementById('catalogMetaText');

    if (!grid) return;
    grid.innerHTML = '';

    const isSeriesOverview = state.currentTab === 'Diziler' && !state.selectedSeries && !state.searchQuery.trim();
    const items = isSeriesOverview ? buildSeriesCards(state.filteredChannels) : state.filteredChannels;

    const totalItems = items.length;
    const totalPages = Math.max(1, Math.ceil(totalItems / PAGE_SIZE));
    if (state.currentPage > totalPages) state.currentPage = totalPages;
    if (state.currentPage < 1) state.currentPage = 1;

    if (viewCountLabel) {
        viewCountLabel.textContent = isSeriesOverview ? `${totalItems} dizi` : `${totalItems} içerik`;
    }
    if (metaText) {
        metaText.textContent = totalItems > 0 ? `Sayfa ${state.currentPage} / ${totalPages}` : '';
    }

    if (totalItems === 0) {
        const empty = document.createElement('div');
        empty.className = 'empty-state';
        const title = document.createElement('strong');
        const desc = document.createElement('span');

        if (state.searchQuery.trim()) {
            title.textContent = 'Aramanızla eşleşen içerik bulunamadı';
            desc.textContent = 'Farklı bir anahtar kelime deneyin veya arama kutusunu temizleyin.';
        } else if (state.currentTab === 'FAVORİLER') {
            title.textContent = 'Henüz favori eklenmedi';
            desc.textContent = 'Oynatıcıdaki yıldız simgesine tıklayarak kanalları buraya kaydedebilirsiniz.';
        } else if (state.currentTab === 'DEVAM_ET') {
            title.textContent = 'Kayıtlı izleme geçmişi yok';
            desc.textContent = 'İzlediğiniz film veya dizi bölümleri burada otomatik görünür.';
        } else if (state.currentTab === 'Radyo') {
            title.textContent = 'Radyo kanalı bulunamadı';
            desc.textContent = 'Masaüstü StreamMesh uygulamasında Radyo kategorisindeki akışlar burada listelenir.';
        } else if (state.currentTab === 'Kamera') {
            title.textContent = 'Kamera yayını bulunamadı';
            desc.textContent = 'Masaüstü StreamMesh uygulamasında Kamera kategorisindeki canlı akışlar burada listelenir.';
        } else {
            title.textContent = 'Bu kategoride içerik yok';
            desc.textContent = 'Başka bir kategori seçebilir veya M3U listenizi güncelleyebilirsiniz.';
        }

        empty.appendChild(title);
        empty.appendChild(desc);
        grid.appendChild(empty);
        pagination?.classList.add('hidden');
        return;
    }

    const start = (state.currentPage - 1) * PAGE_SIZE;
    const pageItems = items.slice(start, start + PAGE_SIZE);

    if (isSeriesOverview) {
        pageItems.forEach((series) => {
            const card = document.createElement('button');
            card.type = 'button';
            card.className = 'channel-card';
            card.addEventListener('click', () => openSeriesGroup(series.title));

            const logoWrap = document.createElement('div');
            logoWrap.className = 'card-logo';
            logoWrap.appendChild(createLogoElement(series.title, series.logo));

            const body = document.createElement('div');
            body.className = 'card-body';

            const titleRow = document.createElement('div');
            titleRow.className = 'card-title-row';
            const titleEl = document.createElement('span');
            titleEl.className = 'card-title';
            titleEl.textContent = series.title;
            titleRow.appendChild(titleEl);
            if (series.isLocked) {
                const lockEl = document.createElement('span');
                lockEl.className = 'card-lock';
                lockEl.textContent = 'Kilitli';
                titleRow.appendChild(lockEl);
            }

            const epCountText = `${series.episodes.length} bölüm`;
            const seasonText = series.seasons.size > 0 ? `${series.seasons.size} sezon · ` : '';
            const epgEl = document.createElement('span');
            epgEl.className = 'card-epg';
            epgEl.textContent = `${seasonText}${epCountText}`;

            const metaEl = document.createElement('span');
            metaEl.className = 'card-meta';
            metaEl.textContent = series.group || 'Dizi';

            body.append(titleRow, epgEl, metaEl);
            card.append(logoWrap, body);
            grid.appendChild(card);
        });
    } else {
        pageItems.forEach((ch) => {
            const card = document.createElement('button');
            card.type = 'button';
            const isActive = state.activeChannel?.id === ch.id;
            card.className = `channel-card${isActive ? ' active' : ''}`;
            card.setAttribute('data-channel-id', ch.id);
            card.addEventListener('click', () => playMedia(ch));

            const logoWrap = document.createElement('div');
            logoWrap.className = 'card-logo';
            logoWrap.appendChild(createLogoElement(ch.name, ch.logo));

            const body = document.createElement('div');
            body.className = 'card-body';

            const titleRow = document.createElement('div');
            titleRow.className = 'card-title-row';

            const titleEl = document.createElement('span');
            titleEl.className = 'card-title';
            titleEl.textContent = ch.name;
            titleRow.appendChild(titleEl);

            if (ch.isLocked && !state.unlockedAllLocked) {
                const lockEl = document.createElement('span');
                lockEl.className = 'card-lock';
                lockEl.textContent = 'PIN';
                titleRow.appendChild(lockEl);
            }
            if (state.favorites.has(ch.id)) {
                const favEl = document.createElement('span');
                favEl.className = 'card-fav';
                favEl.textContent = '★';
                favEl.setAttribute('aria-label', 'Favori');
                titleRow.appendChild(favEl);
            }

            const batchEpg = state.epgBatch[ch.id];
            const epgTitle = batchEpg?.title || ch.epg || (ch.isLive ? 'Canlı Yayın' : ch.group);
            const epgEl = document.createElement('span');
            epgEl.className = 'card-epg';
            epgEl.textContent = epgTitle;

            const metaParts = [ch.group || ch.category];
            if (ch.quality) metaParts.push(ch.quality);
            if (ch.sourcesCount > 1) metaParts.push(`${ch.sourcesCount} kaynak`);
            if (ch.routerType === 'ACESTREAM') metaParts.push('P2P');
            if (ch.imdbRating) metaParts.push(`IMDb ${ch.imdbRating}`);
            if (ch.releaseYear) metaParts.push(ch.releaseYear);
            const savedPos = state.watchPositions[ch.id];
            if (savedPos?.posMs > 0) metaParts.push(`Kaldığın yer: ${formatDurationMs(savedPos.posMs)}`);

            const metaEl = document.createElement('span');
            metaEl.className = 'card-meta';
            metaEl.textContent = metaParts.join(' · ');

            body.append(titleRow, epgEl, metaEl);

            if (savedPos?.durationMs > 0 && savedPos?.posMs > 0) {
                const pct = Math.min(100, Math.round((savedPos.posMs / savedPos.durationMs) * 100));
                const prog = document.createElement('div');
                prog.className = 'card-progress-line';
                const fill = document.createElement('span');
                fill.style.width = `${pct}%`;
                prog.appendChild(fill);
                body.appendChild(prog);
            }

            card.append(logoWrap, body);
            grid.appendChild(card);
        });
    }

    if (pagination) {
        pagination.classList.toggle('hidden', totalPages <= 1);
    }
    if (indicator) {
        indicator.textContent = `${state.currentPage} / ${totalPages}`;
    }
    if (prevBtn) prevBtn.disabled = state.currentPage <= 1;
    if (nextBtn) nextBtn.disabled = state.currentPage >= totalPages;
}

export function changePage(delta) {
    state.currentPage += delta;
    renderChannelList();
    document.getElementById('catalogSection')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
}
