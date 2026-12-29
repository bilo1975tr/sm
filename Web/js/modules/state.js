// StreamMesh Web Portal Centralized State

const STORAGE_FAVS = 'streammesh_favs';
const STORAGE_WATCH = 'streammesh_watch_positions';

function readJsonStorage(key, fallback) {
    try {
        const raw = localStorage.getItem(key);
        return raw ? JSON.parse(raw) : fallback;
    } catch {
        return fallback;
    }
}

export const state = {
    allChannels: [],
    filteredChannels: [],
    currentTab: 'TV',
    currentSubFilter: 'Tümü',
    selectedSeries: null,
    selectedSourceIndex: 0,
    searchQuery: '',
    currentPage: 1,
    activeChannel: null,
    favorites: new Set(readJsonStorage(STORAGE_FAVS, [])),
    watchPositions: readJsonStorage(STORAGE_WATCH, {}),
    epgBatch: {},
    unlockedAllLocked: false,
    hlsInstance: null,
    mpegtsInstance: null,
    // 0: 16:9 contain, 1: cover (zoom), 2: fill (stretch), 3: none (native)
    aspectMode: 0,
    allPlugins: [],
    activePluginCategory: 'Tümü',
    pluginsReadOnly: false,
    epgGuideItems: [],
    pendingPinCallback: null,
    lastAttemptUsedDirect: false,
    progressSaveTimer: null,
    channelsSignature: '',
    channelsRefreshTimer: null,
    isUsingFallbackCatalog: false,
    serverCapabilities: { dvr: true },
    dvrPollTimer: null,
    dvrState: {
        active: false,
        hasDvrWindow: false,
        isPaused: false,
        earliestSec: 0,
        latestSec: 0,
        windowSec: 0,
        seekOffsetSec: -1
    }
};

export function persistFavorites() {
    try {
        localStorage.setItem(STORAGE_FAVS, JSON.stringify(Array.from(state.favorites)));
    } catch {
        // Ignore storage quota errors
    }
}

export function persistWatchPositions() {
    try {
        localStorage.setItem(STORAGE_WATCH, JSON.stringify(state.watchPositions));
    } catch {
        // Ignore storage quota errors
    }
}
