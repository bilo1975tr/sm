// StreamMesh Plugins & Settings Manager

import { state } from './state.js';
import { openModal, closeModal, showToast } from './ui.js';

const ACTION_LABELS = {
    epg_guide: { action: 'CleanOldData', label: 'EPG Kontrol Et' },
    local_network_server: { action: 'TestPortAvailability', label: 'Portu Test Et' },
    p2p_stats: { action: 'TestEngine', label: 'Motoru Test Et' },
    metadata_enricher: { action: 'TestMetadataConnection', label: 'Bağlantıyı Test Et' },
    auto_updater: { action: 'CheckForUpdates', label: 'Güncelleme Denetle' },
    system_maintenance: { action: 'RunMaintenance', label: 'Durumu Doğrula' },
    user_auth: { action: 'TestPin', label: 'PIN Doğrula' },
    xtream_client: { action: 'TestAllAccounts', label: 'Hesapları Test Et' },
    github_sync: { action: 'StartSync', label: 'Şimdi Senkronize Et' },
    stream_resolution: { action: 'ResetBuffer', label: 'Tamponu Sıfırla' }
};

function updatePluginBadge() {
    const badge = document.getElementById('pluginBadgeCount');
    const summary = document.getElementById('pluginsSummaryText');
    const total = state.allPlugins.length;
    const active = state.allPlugins.filter((p) => p.isEnabled).length;
    if (badge) badge.textContent = total > 0 ? `${active}/${total}` : '—';
    if (summary) summary.textContent = total > 0 ? `${active} / ${total} eklenti aktif` : 'Eklenti bulunamadı';
}

function renderPluginCategories() {
    const bar = document.getElementById('pluginCategoryTabs');
    if (!bar) return;
    bar.innerHTML = '';

    const cats = ['Tümü', ...Array.from(new Set(state.allPlugins.map((p) => p.category || 'Genel')))];
    cats.forEach((cat) => {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = `filter-tab${state.activePluginCategory === cat ? ' active' : ''}`;
        btn.textContent = cat;
        btn.addEventListener('click', () => {
            state.activePluginCategory = cat;
            renderPluginCategories();
            renderPluginsList(document.getElementById('pluginSearchInput')?.value || '');
        });
        bar.appendChild(btn);
    });
}

function setReadOnlyNotice(message) {
    const banner = document.getElementById('pluginNoticeBanner');
    if (!banner) return;
    if (!message) {
        banner.classList.add('hidden');
        banner.textContent = '';
        return;
    }
    banner.textContent = message;
    banner.classList.remove('hidden');
}

export async function loadWebPlugins() {
    try {
        const res = await fetch('/api/plugins', { cache: 'no-store' });
        if (!res.ok) return;
        const data = await res.json();
        state.allPlugins = Array.isArray(data?.plugins) ? data.plugins : [];
        updatePluginBadge();
        renderPluginCategories();
        renderPluginsList(document.getElementById('pluginSearchInput')?.value || '');
    } catch {
        // Leave badge as dash if offline
    }
}

export function openPluginsModal() {
    openModal('pluginsModal');
    loadWebPlugins();
}

export function closePluginsModal() {
    closeModal('pluginsModal');
}

async function togglePlugin(pluginId, enabled) {
    try {
        const res = await fetch('/api/plugins/toggle', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ id: pluginId, enabled })
        });
        const data = await res.json();
        if (res.status === 403) {
            state.pluginsReadOnly = true;
            setReadOnlyNotice(data?.error || 'Eklenti değişiklikleri yalnızca yerel ana cihazdan yapılabilir.');
            loadWebPlugins();
            return;
        }
        if (!res.ok) {
            showToast(data?.error || 'Eklenti durumu değiştirilemedi.');
            loadWebPlugins();
            return;
        }
        setReadOnlyNotice('');
        const idx = state.allPlugins.findIndex((p) => p.id === pluginId);
        if (idx >= 0 && data.plugin) state.allPlugins[idx] = data.plugin;
        updatePluginBadge();
        renderPluginsList(document.getElementById('pluginSearchInput')?.value || '');
        showToast(`${data.plugin?.name || pluginId} ${enabled ? 'etkinleştirildi' : 'devre dışı bırakıldı'}.`);
    } catch {
        showToast('Sunucu ile bağlantı kurulamadı.');
        loadWebPlugins();
    }
}

async function savePluginSettings(pluginId, cardEl) {
    const inputs = cardEl.querySelectorAll('[data-setting-key]');
    const settings = [];
    inputs.forEach((input) => {
        const key = input.getAttribute('data-setting-key');
        const value = input.type === 'checkbox' ? (input.checked ? 'true' : 'false') : input.value;
        settings.push({ key, value });
    });

    try {
        const res = await fetch('/api/plugins/settings', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ id: pluginId, settings })
        });
        const data = await res.json();
        if (res.status === 403) {
            setReadOnlyNotice(data?.error || 'Ayar değişiklikleri yalnızca yerel ana cihazdan yapılabilir.');
            return;
        }
        if (!res.ok) {
            showToast(data?.error || 'Ayarlar kaydedilemedi.');
            return;
        }
        setReadOnlyNotice('');
        const idx = state.allPlugins.findIndex((p) => p.id === pluginId);
        if (idx >= 0 && data.plugin) state.allPlugins[idx] = data.plugin;
        showToast(data.message || 'Ayarlar kaydedildi.');
        renderPluginsList(document.getElementById('pluginSearchInput')?.value || '');
    } catch {
        showToast('Ayarlar kaydedilirken bağlantı hatası oluştu.');
    }
}

async function runPluginAction(pluginId, actionName) {
    try {
        const res = await fetch('/api/plugins/action', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ id: pluginId, action: actionName })
        });
        const data = await res.json();
        if (res.status === 403) {
            setReadOnlyNotice(data?.error || 'İşlem yalnızca yerel ana cihazdan çalıştırılabilir.');
            return;
        }
        if (!res.ok) {
            showToast(data?.error || 'İşlem çalıştırılamadı.');
            return;
        }
        setReadOnlyNotice('');
        const idx = state.allPlugins.findIndex((p) => p.id === pluginId);
        if (idx >= 0 && data.plugin) state.allPlugins[idx] = data.plugin;
        showToast(data.result || 'İşlem tamamlandı.', 4000);
        renderPluginsList(document.getElementById('pluginSearchInput')?.value || '');
    } catch {
        showToast('İşlem sırasında bağlantı hatası oluştu.');
    }
}

export function renderPluginsList(query = '') {
    const body = document.getElementById('pluginsGridBody');
    if (!body) return;
    body.innerHTML = '';

    const q = String(query).trim().toLowerCase();
    const list = state.allPlugins.filter((p) => {
        if (state.activePluginCategory !== 'Tümü' && p.category !== state.activePluginCategory) return false;
        if (!q) return true;
        return `${p.name} ${p.description} ${p.category}`.toLowerCase().includes(q);
    });

    if (list.length === 0) {
        body.innerHTML = '<div class="empty-state"><strong>Eklenti bulunamadı</strong><span>Filtreyi veya arama terimini değiştirin.</span></div>';
        return;
    }

    list.forEach((p) => {
        const card = document.createElement('div');
        card.className = 'plugin-card';

        const head = document.createElement('div');
        head.className = 'plugin-head';

        const titleWrap = document.createElement('div');
        const title = document.createElement('div');
        title.className = 'plugin-title';
        title.textContent = p.name;

        const meta = document.createElement('div');
        meta.className = 'plugin-meta';
        meta.textContent = `${p.category || 'Genel'} · v${p.version || '1.0'} · ${p.isEnabled ? 'Aktif' : 'Devre Dışı'}`;
        titleWrap.append(title, meta);

        const switchLabel = document.createElement('label');
        switchLabel.className = 'toggle-switch';
        const toggle = document.createElement('input');
        toggle.type = 'checkbox';
        toggle.checked = Boolean(p.isEnabled);
        toggle.setAttribute('aria-label', `${p.name} durumunu değiştir`);
        toggle.addEventListener('change', () => togglePlugin(p.id, toggle.checked));
        const slider = document.createElement('span');
        slider.className = 'toggle-slider';
        switchLabel.append(toggle, slider);

        head.append(titleWrap, switchLabel);

        const desc = document.createElement('p');
        desc.className = 'plugin-desc';
        desc.textContent = p.description || '';

        card.append(head, desc);

        if (p.stats && typeof p.stats === 'object') {
            const entries = Object.entries(p.stats).filter(([, v]) => v !== undefined && v !== null && String(v) !== '');
            if (entries.length > 0) {
                const statsEl = document.createElement('div');
                statsEl.className = 'plugin-stats';
                statsEl.textContent = entries.map(([k, v]) => `${k}: ${v}`).join(' · ');
                card.appendChild(statsEl);
            }
        }

        if (Array.isArray(p.settings) && p.settings.length > 0) {
            const settingsGrid = document.createElement('div');
            settingsGrid.className = 'plugin-settings';

            p.settings.forEach((s) => {
                const row = document.createElement('div');
                row.className = 'setting-row';

                if (s.type === 'boolean') {
                    const cbLabel = document.createElement('label');
                    cbLabel.className = 'checkbox-row';
                    const cb = document.createElement('input');
                    cb.type = 'checkbox';
                    cb.checked = String(s.value).toLowerCase() === 'true';
                    cb.setAttribute('data-setting-key', s.key);
                    const span = document.createElement('span');
                    span.textContent = s.label;
                    cbLabel.append(cb, span);
                    row.appendChild(cbLabel);
                } else if (s.type === 'select' && Array.isArray(s.options)) {
                    const lbl = document.createElement('label');
                    lbl.textContent = s.label;
                    const sel = document.createElement('select');
                    sel.setAttribute('data-setting-key', s.key);
                    s.options.forEach((optVal) => {
                        const opt = document.createElement('option');
                        opt.value = optVal;
                        opt.textContent = optVal;
                        opt.selected = optVal === s.value;
                        sel.appendChild(opt);
                    });
                    row.append(lbl, sel);
                } else {
                    const lbl = document.createElement('label');
                    lbl.textContent = s.label;
                    const inp = document.createElement('input');
                    inp.type = s.type === 'password' ? 'password' : (s.type === 'number' ? 'number' : 'text');
                    inp.value = s.value ?? '';
                    inp.setAttribute('data-setting-key', s.key);
                    if (s.type === 'password') inp.placeholder = 'Değiştirmek için yeni değer';
                    row.append(lbl, inp);
                }

                settingsGrid.appendChild(row);
            });

            card.appendChild(settingsGrid);
        }

        const actions = document.createElement('div');
        actions.className = 'plugin-actions';

        const actionMeta = ACTION_LABELS[p.id] || { action: 'test', label: 'Doğrula' };
        const actBtn = document.createElement('button');
        actBtn.type = 'button';
        actBtn.className = 'btn btn-ghost small';
        actBtn.textContent = actionMeta.label;
        actBtn.addEventListener('click', () => runPluginAction(p.id, actionMeta.action));
        actions.appendChild(actBtn);

        if (Array.isArray(p.settings) && p.settings.length > 0) {
            const saveBtn = document.createElement('button');
            saveBtn.type = 'button';
            saveBtn.className = 'btn btn-primary small';
            saveBtn.textContent = 'Kaydet';
            saveBtn.addEventListener('click', () => savePluginSettings(p.id, card));
            actions.appendChild(saveBtn);
        }

        card.appendChild(actions);
        body.appendChild(card);
    });
}

export function filterWebPlugins(query) {
    renderPluginsList(query);
}
