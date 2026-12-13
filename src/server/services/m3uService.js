import { INITIAL_CHANNELS } from '../data/initialChannels.js';

function sanitizeAttr(val) {
  return String(val ?? '').replace(/"/g, "'").replace(/[\r\n]+/g, ' ').trim();
}

function sanitizeTitle(val) {
  return String(val ?? '').replace(/[\r\n]+/g, ' ').trim();
}

/**
 * Generates an M3U playlist string containing all channels.
 */
export function generateM3uContent(host, channels = INITIAL_CHANNELS) {
  let m3u = '#EXTM3U name="StreamMesh Web Playlist"\n';
  channels.forEach(ch => {
    const playUrl = (ch.url && ch.url.startsWith('http')) ? ch.url : `http://${host}/stream/${ch.id}`;
    const safeUrl = String(playUrl).replace(/[\r\n]+/g, '').trim();
    m3u += `#EXTINF:-1 tvg-id="${sanitizeAttr(ch.id)}" tvg-name="${sanitizeAttr(ch.name)}" tvg-logo="${sanitizeAttr(ch.logo)}" group-title="${sanitizeAttr(ch.group || ch.category)}",${sanitizeTitle(ch.name)}\n`;
    m3u += `${safeUrl}\n`;
  });
  return m3u;
}
