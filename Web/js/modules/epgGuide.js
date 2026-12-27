// StreamMesh Live EPG Timeline Guide Modal

import { state } from './state.js';
import { openModal, closeModal, createLogoElement } from './ui.js';
import { playMedia } from './player.js';

export async function openEpgGuideModal() {
    openModal('epgModal');
    const body = document.getElementById('epgGuideBody');
    if (body) {
        body.innerHTML = '<div class="empty-state"><strong>Yayın akışı yükleniyor…</strong></div>';
    }

    try {
        const res = await fetch('/api/epg/guide', { cache: 'no-store' });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const data = await res.json();
        if (data?.disabled) {
            state.epgGuideItems = [];
            if (body) {
                body.innerHTML = '<div class="empty-state"><strong>EPG rehberi devre dışı</strong><span>Eklentiler menüsünden etkinleştirebilirsiniz.</span></div>';
            }
            return;
        }
        state.epgGuideItems = Array.isArray(data?.items) ? data.items : [];
        renderEpgGuideItems(document.getElementById('epgSearchInput')?.value || '');
    } catch {
        if (body) {
            body.innerHTML = '<div class="empty-state"><strong>EPG verisi alınamadı</strong><span>Sunucu bağlantısını kontrol edin.</span></div>';
        }
    }
}

export function closeEpgGuideModal() {
    closeModal('epgModal');
}

export function renderEpgGuideItems(query = '') {
    const body = document.getElementById('epgGuideBody');
    if (!body) return;
    body.innerHTML = '';

    const q = String(query).trim().toLowerCase();
    const list = q
        ? state.epgGuideItems.filter((item) =>
            `${item.name} ${item.group} ${item.currentTitle} ${item.nextTitle}`.toLowerCase().includes(q)
        )
        : state.epgGuideItems;

    if (list.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'empty-state';
        empty.innerHTML = '<strong>Eşleşen program bulunamadı</strong><span>Farklı bir kanal veya program adı deneyin.</span>';
        body.appendChild(empty);
        return;
    }

    list.forEach((item) => {
        const row = document.createElement('div');
        row.className = 'epg-guide-item';

        const left = document.createElement('div');
        left.className = 'epg-guide-left';

        const logoWrap = document.createElement('div');
        logoWrap.className = 'card-logo';
        logoWrap.appendChild(createLogoElement(item.name, item.logo));

        const info = document.createElement('div');
        info.className = 'epg-guide-info';

        const nameEl = document.createElement('div');
        nameEl.className = 'epg-guide-name';
        nameEl.textContent = `${item.name} · ${item.group || 'Genel'}`;

        const nowEl = document.createElement('div');
        nowEl.className = 'epg-guide-now';
        nowEl.textContent = `${item.currentTime && item.currentTime !== '--:--' ? item.currentTime + ' — ' : ''}${item.currentTitle || 'Canlı Yayın'}`;

        const nextEl = document.createElement('div');
        nextEl.className = 'epg-guide-next';
        nextEl.textContent = item.nextTitle && item.nextTitle !== '--:--' ? `Sonra: ${item.nextTitle}` : '';

        info.append(nameEl, nowEl);
        if (nextEl.textContent) info.appendChild(nextEl);
        left.append(logoWrap, info);

        const playBtn = document.createElement('button');
        playBtn.type = 'button';
        playBtn.className = 'btn btn-primary small';
        playBtn.textContent = 'İzle';
        playBtn.addEventListener('click', () => {
            const matched = state.allChannels.find((c) => c.id === item.id);
            closeEpgGuideModal();
            if (matched) playMedia(matched);
        });

        row.append(left, playBtn);
        body.appendChild(row);
    });
}

export function filterEpgGuide(query) {
    renderEpgGuideItems(query);
}
