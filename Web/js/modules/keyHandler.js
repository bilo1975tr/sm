// StreamMesh Keyboard & TV Box D-Pad Navigation

import { closeAllModals } from './ui.js';
import { togglePlayPause, toggleFullscreen, toggleMute } from './player.js';

export function initKeyHandler() {
    document.addEventListener('keydown', (e) => {
        const tag = (e.target?.tagName || '').toLowerCase();
        const isTyping = tag === 'input' || tag === 'textarea' || tag === 'select';

        if (e.key === 'Escape') {
            closeAllModals();
            const sidebar = document.getElementById('sidebar');
            const backdrop = document.getElementById('sidebarBackdrop');
            sidebar?.classList.remove('open');
            backdrop?.classList.remove('open');
            return;
        }

        if (isTyping) return;

        if (e.key === '/') {
            e.preventDefault();
            document.getElementById('searchInput')?.focus();
            return;
        }

        if (e.key === ' ') {
            e.preventDefault();
            togglePlayPause();
            return;
        }

        if (e.key === 'f' || e.key === 'F') {
            toggleFullscreen();
            return;
        }

        if (e.key === 'm' || e.key === 'M') {
            toggleMute();
            return;
        }

        // TV Box D-pad arrow focus movement between channel cards
        if (e.key === 'ArrowRight' || e.key === 'ArrowLeft' || e.key === 'ArrowDown' || e.key === 'ArrowUp') {
            const cards = Array.from(document.querySelectorAll('.channel-card'));
            if (cards.length === 0) return;
            const currentIdx = cards.indexOf(document.activeElement);
            if (currentIdx === -1) return;

            e.preventDefault();
            let nextIdx = currentIdx;
            if (e.key === 'ArrowRight' || e.key === 'ArrowDown') {
                nextIdx = Math.min(cards.length - 1, currentIdx + 1);
            } else {
                nextIdx = Math.max(0, currentIdx - 1);
            }
            cards[nextIdx]?.focus();
        }
    });
}
