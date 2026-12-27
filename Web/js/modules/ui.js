// StreamMesh Web Portal UI & Security Helpers

const MONOGRAM_COLORS = [
    '#1D4ED8', '#0F766E', '#6D28D9', '#B45309',
    '#BE123C', '#0369A1', '#4338CA', '#047857'
];

let toastTimer = null;

export function showToast(msg, durationMs = 2800) {
    const el = document.getElementById('toast');
    if (!el) return;
    el.textContent = String(msg ?? '');
    el.classList.remove('hidden');
    if (toastTimer) clearTimeout(toastTimer);
    toastTimer = setTimeout(() => {
        el.classList.add('hidden');
    }, durationMs);
}

export function escapeHtml(str) {
    return String(str ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

export function sanitizeMediaUrl(rawUrl) {
    const trimmed = String(rawUrl ?? '').trim();
    if (!trimmed) return '';
    if (trimmed.startsWith('/')) return trimmed;
    try {
        const parsed = new URL(trimmed);
        if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
            return parsed.href;
        }
        return '';
    } catch {
        return '';
    }
}

export function getMonogramMeta(name) {
    const clean = String(name || 'SM').replace(/[^a-zA-Z0-9ğüşöçıİĞÜŞÖÇ\s]/g, ' ').trim();
    const parts = clean.split(/\s+/).filter(Boolean);
    let initials = 'SM';
    if (parts.length >= 2) {
        initials = (parts[0][0] + parts[1][0]).toUpperCase();
    } else if (parts.length === 1) {
        initials = parts[0].slice(0, 2).toUpperCase();
    }

    let hash = 0;
    for (let i = 0; i < clean.length; i++) {
        hash = ((hash << 5) - hash) + clean.charCodeAt(i);
        hash |= 0;
    }
    const color = MONOGRAM_COLORS[Math.abs(hash) % MONOGRAM_COLORS.length];
    return { initials, color };
}

export function createLogoElement(name, logoUrl) {
    const wrapper = document.createElement('div');
    const mono = getMonogramMeta(name);
    const safeUrl = sanitizeMediaUrl(logoUrl);

    const buildMonogram = () => {
        wrapper.innerHTML = '';
        const span = document.createElement('span');
        span.className = 'monogram';
        span.style.backgroundColor = mono.color;
        span.textContent = mono.initials;
        wrapper.appendChild(span);
    };

    if (!safeUrl) {
        buildMonogram();
        return wrapper;
    }

    const img = document.createElement('img');
    img.src = safeUrl;
    img.alt = String(name || '');
    img.loading = 'lazy';
    img.decoding = 'async';
    img.addEventListener('error', buildMonogram, { once: true });
    wrapper.appendChild(img);
    return wrapper;
}

export function populateLogoSlot(container, name, logoUrl) {
    if (!container) return;
    container.innerHTML = '';
    const el = createLogoElement(name, logoUrl);
    el.style.width = '100%';
    el.style.height = '100%';
    el.style.display = 'flex';
    el.style.alignItems = 'center';
    el.style.justifyContent = 'center';
    container.appendChild(el);
}

export function formatDurationMs(ms) {
    const totalSec = Math.max(0, Math.floor((Number(ms) || 0) / 1000));
    const h = Math.floor(totalSec / 3600);
    const m = Math.floor((totalSec % 3600) / 60);
    const s = totalSec % 60;
    const pad = (n) => String(n).padStart(2, '0');
    return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}

export function computeEpgProgress(timeRange) {
    const match = String(timeRange || '').match(/(\d{1,2}):(\d{2})\s*-\s*(\d{1,2}):(\d{2})/);
    if (!match) return 0;
    const now = new Date();
    const nowMin = now.getHours() * 60 + now.getMinutes();
    const startMin = Number(match[1]) * 60 + Number(match[2]);
    let endMin = Number(match[3]) * 60 + Number(match[4]);
    let adjNow = nowMin;
    if (endMin <= startMin) {
        endMin += 1440;
        if (adjNow < startMin) adjNow += 1440;
    }
    const span = endMin - startMin;
    if (span <= 0) return 0;
    return Math.max(0, Math.min(100, Math.round(((adjNow - startMin) / span) * 100)));
}

export function openModal(id) {
    const el = document.getElementById(id);
    if (!el) return;
    el.classList.remove('hidden');
}

export function closeModal(id) {
    const el = document.getElementById(id);
    if (!el) return;
    el.classList.add('hidden');
}

export function closeAllModals() {
    document.querySelectorAll('.modal-backdrop').forEach((m) => m.classList.add('hidden'));
}
