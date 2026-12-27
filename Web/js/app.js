// StreamMesh Web Portal Entrypoint (Zero inline handlers)

import { state } from './modules/state.js';
import { openModal, closeModal, showToast } from './modules/ui.js';
import { loadChannelData, startChannelAutoRefresh } from './modules/dataLoader.js';
import {
    switchMediaTab,
    handleSearch,
    closeSeriesGroup,
    applyFilters
} from './modules/categoryFilter.js';
import { changePage } from './modules/channelList.js';
import {
    initPlayerListeners,
    playMedia,
    playManualStream,
    resumeActivePlayback,
    retryActivePlayback,
    togglePlayPause,
    seekVideo,
    toggleMute,
    cycleAspectRatio,
    togglePiP,
    toggleFullscreen,
    copyCurrentStreamUrl,
    handlePinSubmit,
    goLive
} from './modules/player.js';
import { toggleFavoriteActive } from './modules/favorites.js';
import { openEpgGuideModal, filterEpgGuide } from './modules/epgGuide.js';
import { loadWebPlugins, openPluginsModal, filterWebPlugins } from './modules/pluginsManager.js';
import { initKeyHandler } from './modules/keyHandler.js';

function updateM3uUrls() {
    const category = document.getElementById('m3uCategoryFilter')?.value || '';
    const excludeLocked = Boolean(document.getElementById('m3uExcludeLocked')?.checked);
    const params = new URLSearchParams();
    if (category) params.set('category', category);
    if (excludeLocked) params.set('excludeLocked', '1');
    const qs = params.toString() ? `?${params.toString()}` : '';

    const origin = window.location.origin;
    const smartUrl = `${origin}/playlist.m3u${qs}`;
    const directUrl = `${origin}/direct.m3u${qs}`;

    const smartInput = document.getElementById('m3uSmartUrl');
    const directInput = document.getElementById('m3uDirectUrl');
    const smartDl = document.getElementById('m3uSmartDownload');
    const directDl = document.getElementById('m3uDirectDownload');

    if (smartInput) smartInput.value = smartUrl;
    if (directInput) directInput.value = directUrl;
    if (smartDl) smartDl.href = `/playlist.m3u${qs}`;
    if (directDl) directDl.href = `/direct.m3u${qs}`;
}

function openM3uModal() {
    updateM3uUrls();
    openModal('m3uModal');
}

function wireEvents() {
    // Sidebar category navigation
    document.querySelectorAll('.nav-item[data-tab]').forEach((btn) => {
        btn.addEventListener('click', () => {
            const tab = btn.getAttribute('data-tab');
            if (tab) switchMediaTab(tab);
        });
    });

    // Mobile drawer controls
    const sidebar = document.getElementById('sidebar');
    const backdrop = document.getElementById('sidebarBackdrop');
    document.getElementById('btnOpenSidebar')?.addEventListener('click', () => {
        sidebar?.classList.add('open');
        backdrop?.classList.add('open');
    });
    const closeDrawer = () => {
        sidebar?.classList.remove('open');
        backdrop?.classList.remove('open');
    };
    document.getElementById('btnCloseSidebar')?.addEventListener('click', closeDrawer);
    backdrop?.addEventListener('click', closeDrawer);

    // Tool triggers
    document.getElementById('navBtnEpg')?.addEventListener('click', () => { closeDrawer(); openEpgGuideModal(); });
    document.getElementById('btnTopEpg')?.addEventListener('click', openEpgGuideModal);
    document.getElementById('btnIdleGuide')?.addEventListener('click', openEpgGuideModal);
    document.getElementById('navBtnM3u')?.addEventListener('click', () => { closeDrawer(); openM3uModal(); });
    document.getElementById('btnTopM3u')?.addEventListener('click', openM3uModal);
    document.getElementById('navBtnPlugins')?.addEventListener('click', () => { closeDrawer(); openPluginsModal(); });

    // Search
    document.getElementById('searchInput')?.addEventListener('input', (e) => {
        handleSearch(e.target.value);
    });

    // Player idle & overlay controls
    document.getElementById('btnIdlePlay')?.addEventListener('click', () => {
        if (state.allChannels.length > 0) playMedia(state.allChannels[0]);
    });
    document.getElementById('btnRetryPlay')?.addEventListener('click', () => retryActivePlayback(false));
    document.getElementById('btnTryDirect')?.addEventListener('click', () => retryActivePlayback(true));
    document.getElementById('btnResumeOverlay')?.addEventListener('click', resumeActivePlayback);

    // Video bar controls
    document.getElementById('btnPlayPause')?.addEventListener('click', togglePlayPause);
    document.getElementById('btnSeekBack')?.addEventListener('click', () => seekVideo(-15));
    document.getElementById('btnSeekFwd')?.addEventListener('click', () => seekVideo(15));
    document.getElementById('btnGoLive')?.addEventListener('click', goLive);
    document.getElementById('btnMute')?.addEventListener('click', toggleMute);
    document.getElementById('btnAspect')?.addEventListener('click', cycleAspectRatio);
    document.getElementById('btnPiP')?.addEventListener('click', togglePiP);
    document.getElementById('btnFullscreen')?.addEventListener('click', toggleFullscreen);
    document.getElementById('btnToggleFav')?.addEventListener('click', () => toggleFavoriteActive(applyFilters));
    document.getElementById('btnCopyUrl')?.addEventListener('click', copyCurrentStreamUrl);

    document.getElementById('sourceSelect')?.addEventListener('change', (e) => {
        if (!state.activeChannel) return;
        const idx = Number.parseInt(e.target.value, 10) || 0;
        playMedia(state.activeChannel, { sourceIndex: idx });
    });

    // Manual AceStream / URL panel
    document.getElementById('btnPlayManual')?.addEventListener('click', playManualStream);
    document.getElementById('manualStreamInput')?.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') playManualStream();
    });
    document.querySelectorAll('[data-sample]').forEach((btn) => {
        btn.addEventListener('click', () => {
            const input = document.getElementById('manualStreamInput');
            if (input) input.value = btn.getAttribute('data-sample') || '';
        });
    });

    // Series back & pagination
    document.getElementById('btnSeriesBack')?.addEventListener('click', closeSeriesGroup);
    document.getElementById('btnPrevPage')?.addEventListener('click', () => changePage(-1));
    document.getElementById('btnNextPage')?.addEventListener('click', () => changePage(1));

    // Modal close buttons & backdrop clicks
    document.querySelectorAll('[data-close]').forEach((btn) => {
        btn.addEventListener('click', () => {
            const id = btn.getAttribute('data-close');
            if (id) closeModal(id);
        });
    });
    document.querySelectorAll('.modal-backdrop').forEach((overlay) => {
        overlay.addEventListener('click', (e) => {
            if (e.target === overlay) overlay.classList.add('hidden');
        });
    });

    // EPG & Plugins search
    document.getElementById('epgSearchInput')?.addEventListener('input', (e) => filterEpgGuide(e.target.value));
    document.getElementById('pluginSearchInput')?.addEventListener('input', (e) => filterWebPlugins(e.target.value));

    // M3U filter builder & copy buttons
    document.getElementById('m3uCategoryFilter')?.addEventListener('change', updateM3uUrls);
    document.getElementById('m3uExcludeLocked')?.addEventListener('change', updateM3uUrls);
    document.querySelectorAll('[data-copy-target]').forEach((btn) => {
        btn.addEventListener('click', async () => {
            const targetId = btn.getAttribute('data-copy-target');
            const inp = targetId ? document.getElementById(targetId) : null;
            if (!inp) return;
            try {
                await navigator.clipboard.writeText(inp.value);
                showToast('M3U adresi panoya kopyalandı.');
            } catch {
                inp.select();
                showToast('Kopyalama için adres seçildi.');
            }
        });
    });

    // Parental PIN form
    document.getElementById('pinForm')?.addEventListener('submit', handlePinSubmit);
}

window.addEventListener('DOMContentLoaded', () => {
    wireEvents();
    initPlayerListeners();
    initKeyHandler();
    loadChannelData();
    startChannelAutoRefresh();
    loadWebPlugins();
});
