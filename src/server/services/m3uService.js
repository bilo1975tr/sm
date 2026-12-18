import { INITIAL_CHANNELS } from '../data/initialChannels.js';

function sanitizeAttr(val) {
  return String(val ?? '').replace(/"/g, "'").replace(/[\r\n]+/g, ' ').trim();
}

function sanitizeTitle(val) {
  return String(val ?? '').replace(/[\r\n]+/g, ' ').trim();
}

function isPublicHttpUrl(rawUrl) {
  if (!rawUrl || typeof rawUrl !== 'string') return false;
  try {
    const parsed = new URL(rawUrl.trim());
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return false;
    const host = parsed.hostname.replace(/^\[|\]$/g, '').toLowerCase();
    if (!host || host === 'localhost' || host === '0.0.0.0' || host === '::' || host === '::1') {
      return false;
    }
    if (host.startsWith('127.')) return false;
    return true;
  } catch {
    return false;
  }
}

/**
 * Generates an M3U playlist string containing all channels.
 */
export function generateM3uContent(host, channels = INITIAL_CHANNELS, protocol = 'http') {
  const safeProto = protocol === 'https' ? 'https' : 'http';
  let m3u = '#EXTM3U name="StreamMesh Web Playlist"\n';
  channels.forEach((ch) => {
    const isAce = String(ch.sourceType || '').toUpperCase() === 'ACESTREAM';
    const useRouter = isAce || !isPublicHttpUrl(ch.url);
    const playUrl = useRouter
      ? `${safeProto}://${host}/stream/${encodeURIComponent(ch.id)}`
      : ch.url;
    const safeUrl = String(playUrl).replace(/[\r\n]+/g, '').trim();
    m3u += `#EXTINF:-1 tvg-id="${sanitizeAttr(ch.id)}" tvg-name="${sanitizeAttr(ch.name)}" tvg-logo="${sanitizeAttr(ch.logo)}" group-title="${sanitizeAttr(ch.group || ch.category)}",${sanitizeTitle(ch.name)}\n`;
    m3u += `${safeUrl}\n`;
  });
  return m3u;
}
