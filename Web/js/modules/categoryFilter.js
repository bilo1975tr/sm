// StreamMesh Category, Series & Search Filtering

import { state } from './state.js';
import { renderChannelList } from './channelList.js';

const TAB_TITLES = {
    TV: 'Canlı TV',
    Filmler: 'Filmler',
    Diziler: 'Diziler',
    Radyo: 'Radyo',
    Kamera: 'Kamera',
    DEVAM_ET: 'Devam Et',
    FAVORİLER: 'Favoriler',
    ACE: 'AceStream / Manuel URL'
};

let showAllSubFilters = false;

export function updateNavCounts() {
    const counts = {
        TV: 0,
        Filmler: 0,
        Diziler: 0,
        Radyo: 0,
        Kamera: 0,
        DEVAM_ET: 0,
        FAVORİLER: 0
    };

    const seriesSet = new Set();
    for (const ch of state.allChannels) {
        if (ch.category === 'TV') counts.TV++;
        else if (ch.category === 'Filmler') counts.Filmler++;
        else if (ch.category === 'Diziler') {
            seriesSet.add(ch.seriesBaseName || ch.name);
        } else if (ch.category === 'Radyo') counts.Radyo++;
        else if (ch.category === 'Kamera') counts.Kamera++;

        const pos = state.watchPositions[ch.id]?.posMs ?? ch.lastPositionMs ?? 0;
        if (pos > 0) counts.DEVAM_ET++;
        if (state.favorites.has(ch.id)) counts.FAVORİLER++;
    }
    counts.Diziler = seriesSet.size;

    document.querySelectorAll('[data-count]').forEach((el) => {
        const key = el.getAttribute('data-count');
        if (key && Object.prototype.hasOwnProperty.call(counts, key)) {
            el.textContent = String(counts[key]);
        }
    });
}

function getBaseTabChannels() {
    const tab = state.currentTab;
    return state.allChannels.filter((ch) => {
        if (tab === 'FAVORİLER') return state.favorites.has(ch.id);
        if (tab === 'DEVAM_ET') {
            const pos = state.watchPositions[ch.id]?.posMs ?? ch.lastPositionMs ?? 0;
            return pos > 0;
        }
        if (tab === 'ACE') {
            return ch.sourceType === 'ACESTREAM' || ch.routerType === 'ACESTREAM' || String(ch.url).startsWith('acestream://');
        }
        return ch.category === tab;
    });
}

export function renderSubFilters() {
    const bar = document.getElementById('subFilterBar');
    if (!bar) return;
    bar.innerHTML = '';

    if (state.currentTab === 'Diziler' && state.selectedSeries) {
        const seasons = new Set();
        for (const ch of state.allChannels) {
            if (ch.category === 'Diziler' && (ch.seriesBaseName || ch.name) === state.selectedSeries) {
                seasons.add(ch.seasonNumber > 0 ? `Sezon ${ch.seasonNumber}` : 'Bölümler');
            }
        }
        const options = ['Tümü', ...Array.from(seasons).sort()];
        options.forEach((opt) => {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = `filter-tab${state.currentSubFilter === opt ? ' active' : ''}`;
            btn.textContent = opt;
            btn.addEventListener('click', () => setSubFilter(opt));
            bar.appendChild(btn);
        });
        return;
    }

    const base = state.searchQuery.trim()
        ? state.filteredChannels
        : getBaseTabChannels();
    const groups = new Map();
    for (const ch of base) {
        const g = ch.group || 'Genel';
        groups.set(g, (groups.get(g) || 0) + 1);
    }

    const sortedGroups = Array.from(groups.keys()).sort((a, b) => a.localeCompare(b, 'tr'));
    if (sortedGroups.length <= 1) return;

    const MAX_VISIBLE = 14;
    const isExpanded = showAllSubFilters || (state.currentSubFilter !== 'Tümü' && sortedGroups.indexOf(state.currentSubFilter) >= MAX_VISIBLE);
    const visibleGroups = isExpanded ? sortedGroups : sortedGroups.slice(0, MAX_VISIBLE);
    const options = ['Tümü', ...visibleGroups];
    options.forEach((opt) => {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = `filter-tab${state.currentSubFilter === opt ? ' active' : ''}`;
        btn.textContent = opt;
        btn.addEventListener('click', () => setSubFilter(opt));
        bar.appendChild(btn);
    });

    if (sortedGroups.length > MAX_VISIBLE) {
        const toggleBtn = document.createElement('button');
        toggleBtn.type = 'button';
        toggleBtn.className = 'filter-tab';
        toggleBtn.textContent = isExpanded ? 'Daha Az' : `Tümünü Göster (+${sortedGroups.length - MAX_VISIBLE})`;
        toggleBtn.addEventListener('click', () => {
            showAllSubFilters = !isExpanded;
            renderSubFilters();
        });
        bar.appendChild(toggleBtn);
    }
}

export function applyFilters(options = {}) {
    const preservePage = Boolean(options?.preservePage);
    const prevPage = state.currentPage;
    const q = state.searchQuery.trim().toLowerCase();
    let list = getBaseTabChannels();

    if (state.currentTab === 'Diziler' && state.selectedSeries) {
        list = list.filter((ch) => (ch.seriesBaseName || ch.name) === state.selectedSeries);
        if (state.currentSubFilter !== 'Tümü') {
            list = list.filter((ch) => {
                const label = ch.seasonNumber > 0 ? `Sezon ${ch.seasonNumber}` : 'Bölümler';
                return label === state.currentSubFilter;
            });
        }
        list.sort((a, b) => (a.seasonNumber - b.seasonNumber) || (a.episodeNumber - b.episodeNumber) || a.name.localeCompare(b.name, 'tr'));
    } else if (state.currentSubFilter !== 'Tümü') {
        list = list.filter((ch) => (ch.group || 'Genel') === state.currentSubFilter);
    }

    if (q) {
        list = state.allChannels.filter((ch) => {
            const epgTitle = state.epgBatch[ch.id]?.title || ch.epg || '';
            const hay = `${ch.name} ${ch.group} ${ch.category} ${ch.seriesBaseName} ${epgTitle} ${ch.overview}`.toLowerCase();
            return hay.includes(q);
        });
        if (state.currentSubFilter !== 'Tümü') {
            const existsInSearch = list.some((ch) => (ch.group || 'Genel') === state.currentSubFilter);
            if (!existsInSearch) state.currentSubFilter = 'Tümü';
            else list = list.filter((ch) => (ch.group || 'Genel') === state.currentSubFilter);
        }
    }

    state.filteredChannels = list;
    state.currentPage = preservePage ? prevPage : 1;

    const heading = document.getElementById('viewHeading');
    if (heading) {
        if (q) heading.textContent = 'Arama Sonuçları';
        else if (state.currentTab === 'Diziler' && state.selectedSeries) heading.textContent = state.selectedSeries;
        else heading.textContent = TAB_TITLES[state.currentTab] || 'Canlı TV';
    }

    const backBtn = document.getElementById('btnSeriesBack');
    if (backBtn) {
        backBtn.classList.toggle('hidden', !(state.currentTab === 'Diziler' && state.selectedSeries && !q));
    }

    const acePanel = document.getElementById('acePanel');
    if (acePanel) {
        acePanel.classList.toggle('hidden', state.currentTab !== 'ACE' || Boolean(q));
    }

    renderSubFilters();
    updateNavCounts();
    renderChannelList();
}

export function switchMediaTab(tab) {
    state.currentTab = tab;
    state.currentSubFilter = 'Tümü';
    state.selectedSeries = null;
    state.searchQuery = '';
    showAllSubFilters = false;
    const searchInput = document.getElementById('searchInput');
    if (searchInput) searchInput.value = '';

    document.querySelectorAll('.nav-item[data-tab]').forEach((btn) => {
        btn.classList.toggle('active', btn.getAttribute('data-tab') === tab);
    });

    const sidebar = document.getElementById('sidebar');
    const backdrop = document.getElementById('sidebarBackdrop');
    sidebar?.classList.remove('open');
    backdrop?.classList.remove('open');

    applyFilters();
}

export function setSubFilter(sub) {
    state.currentSubFilter = sub;
    applyFilters();
}

export function handleSearch(value) {
    state.searchQuery = String(value ?? '');
    applyFilters();
}

export function openSeriesGroup(seriesTitle) {
    state.selectedSeries = seriesTitle;
    state.currentSubFilter = 'Tümü';
    applyFilters();
}

export function closeSeriesGroup() {
    state.selectedSeries = null;
    state.currentSubFilter = 'Tümü';
    applyFilters();
}
