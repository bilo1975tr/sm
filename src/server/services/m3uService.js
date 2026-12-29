import { INITIAL_CHANNELS } from '../data/initialChannels.js';

function sanitizeAttr(val) {
  return String(val ?? '').replace(/"/g, "'").replace(/[\r\n]+/g, ' ').trim();
}

function sanitizeTitle(val) {
  return String(val ?? '').replace(/[\r\n]+/g, ' ').trim();
}

export function extractPipeHeaders(rawUrl) {
  const str = String(rawUrl ?? '').trim();
  const pipeIdx = str.indexOf('|');
  if (pipeIdx === -1) return { cleanUrl: str, headers: {} };
  const cleanUrl = str.slice(0, pipeIdx).trim();
  const headerPart = str.slice(pipeIdx + 1);
  const headers = {};
  for (const pair of headerPart.split('&')) {
    const eq = pair.indexOf('=');
    if (eq === -1) continue;
    const key = decodeURIComponent(pair.slice(0, eq).trim());
    const val = decodeURIComponent(pair.slice(eq + 1).trim());
    if (key) headers[key] = val;
  }
  return { cleanUrl, headers };
}

function isHttpUrl(rawUrl) {
  if (!rawUrl || typeof rawUrl !== 'string') return false;
  try {
    const parsed = new URL(rawUrl.trim());
    return parsed.protocol === 'http:' || parsed.protocol === 'https:';
  } catch {
    return false;
  }
}

export function classifyRouterRequirement(ch) {
  const src = String(ch.sourceType || '').toUpperCase();
  const rawUrl = String(ch.url || '');
  const lowUrl = rawUrl.toLowerCase();

  if (src === 'YOUTUBE' || lowUrl.includes('youtube.com') || lowUrl.includes('youtu.be')) {
    return { required: true, streamType: 'YOUTUBE' };
  }
  if (src === 'ACESTREAM' || lowUrl.startsWith('acestream://')) {
    return { required: true, streamType: 'ACESTREAM' };
  }
  if (src === 'STALKER' || lowUrl.startsWith('stalker://')) {
    return { required: true, streamType: 'STALKER' };
  }
  if (src === 'GEILTO' || lowUrl.startsWith('geil://')) {
    return { required: true, streamType: 'GEILTO' };
  }
  if (src === 'WEBSTREAM' || lowUrl.startsWith('webstream://')) {
    return { required: true, streamType: 'WEBSTREAM' };
  }
  if (ch.hasCustomHeaders || rawUrl.includes('|')) {
    return { required: true, streamType: 'PROTECTED_HEADERS' };
  }
  if ((ch.sourcesCount || 1) > 1) {
    return { required: true, streamType: 'MULTI_SOURCE' };
  }
  return { required: false, streamType: 'DIRECT' };
}

function sanitizeHttpLogo(logo) {
  const trimmed = String(logo || '').trim();
  if (
    trimmed.startsWith('http://') ||
    trimmed.startsWith('https://') ||
    trimmed.startsWith('/logos/') ||
    trimmed.startsWith('/Web/')
  ) {
    return trimmed;
  }
  return '';
}

function getGroupSuffix(streamType) {
  switch (streamType) {
    case 'YOUTUBE': return ' [StreamMesh YouTube]';
    case 'ACESTREAM': return ' [StreamMesh P2P]';
    case 'STALKER': return ' [StreamMesh Stalker]';
    case 'GEILTO': return ' [StreamMesh GeilTo]';
    case 'WEBSTREAM': return ' [StreamMesh Web]';
    case 'PROTECTED_HEADERS': return ' [StreamMesh Proxy]';
    case 'MULTI_SOURCE': return ' [StreamMesh Smart Router]';
    default: return '';
  }
}

/**
 * Generates an M3U playlist string aligned with C# MediaServer.ServeM3u.
 */
export function generateM3uContent(host, channels = INITIAL_CHANNELS, protocol = 'http', options = {}) {
  const safeProto = protocol === 'https' ? 'https' : 'http';
  const isDirect = Boolean(options.isDirect);
  const categoryFilter = String(options.category || '').trim().toLowerCase();
  const excludeLocked = Boolean(options.excludeLocked);

  let filtered = channels;
  if (excludeLocked) {
    filtered = filtered.filter((ch) => !ch.isLocked);
  }
  if (categoryFilter && categoryFilter !== 'all') {
    filtered = filtered.filter((ch) => String(ch.category || '').toLowerCase() === categoryFilter);
  }

  const playlistName = isDirect ? 'StreamMesh Direct Playlist' : 'StreamMesh Smart Router Playlist';
  let m3u = `#EXTM3U name="${playlistName}"\n`;

  for (const ch of filtered) {
    const { required, streamType } = classifyRouterRequirement(ch);
    const routerUrl = `${safeProto}://${host}/stream/${encodeURIComponent(ch.id)}`;
    let playUrl = routerUrl;
    const vlcOpts = [];

    let groupTitle = ch.group || ch.category || 'Genel';
    if (!isDirect) {
      groupTitle = `${groupTitle}${getGroupSuffix(streamType)}`;
    }

    if (isDirect) {
      const { cleanUrl, headers } = extractPipeHeaders(ch.url);
      const headerKeys = Object.keys(headers).map((k) => k.toLowerCase());
      const hasUnsupportedDirectHeaders = headerKeys.some(
        (k) => k !== 'user-agent' && k !== 'http-user-agent' && k !== 'referer' && k !== 'http-referer' && k !== 'http-referrer' && k !== 'referrer'
      );
      if (isHttpUrl(cleanUrl) && !hasUnsupportedDirectHeaders && (!required || streamType === 'PROTECTED_HEADERS' || streamType === 'MULTI_SOURCE')) {
        playUrl = cleanUrl;
        const ua = headers['User-Agent'] || headers['user-agent'] || headers['http-user-agent'];
        const ref = headers['Referer'] || headers['referer'] || headers['http-referer'] || headers['http-referrer'] || headers['referrer'];
        if (ua) vlcOpts.push(`#EXTVLCOPT:http-user-agent=${sanitizeTitle(ua)}`);
        if (ref) vlcOpts.push(`#EXTVLCOPT:http-referrer=${sanitizeTitle(ref)}`);
      }
    }

    const safeUrl = String(playUrl).replace(/[\r\n]+/g, '').trim();
    const safeLogo = sanitizeHttpLogo(ch.logo);
    const tvgId = ch.epgId || ch.id;
    m3u += `#EXTINF:-1 tvg-id="${sanitizeAttr(tvgId)}" tvg-name="${sanitizeAttr(ch.name)}" tvg-logo="${sanitizeAttr(safeLogo)}" group-title="${sanitizeAttr(groupTitle)}" streammesh-required="${required ? 'true' : 'false'}" streammesh-type="${sanitizeAttr(streamType)}",${sanitizeTitle(ch.name)}\n`;
    for (const opt of vlcOpts) {
      m3u += `${opt}\n`;
    }
    m3u += `${safeUrl}\n`;
  }
  return m3u;
}
