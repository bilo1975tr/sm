import { INITIAL_CHANNELS } from '../data/initialChannels.js';
import { SYSTEM_PLUGINS } from '../data/systemPlugins.js';
import { sendError } from '../utils/httpHelper.js';
import { handleStreamProxy } from '../services/proxyService.js';
import { extractPipeHeaders } from '../services/m3uService.js';

function getAcePort() {
  const p2pPlugin = SYSTEM_PLUGINS.find((p) => p.id === 'p2p_stats');
  const setting = p2pPlugin?.settings?.find((s) => s.key === 'AcePort');
  const port = Number.parseInt(setting?.value || '6878', 10);
  return Number.isFinite(port) && port > 0 && port <= 65535 ? port : 6878;
}

/**
 * Handles /stream/:id and /stream/ace?infohash=... routes.
 */
export function handleStreamRoute(req, res, pathname, parsedUrl) {
  if (!pathname.startsWith('/stream/')) {
    return false;
  }

  let channelId = pathname.substring(8).trim().replace(/\/$/, '');
  try {
    channelId = decodeURIComponent(channelId);
  } catch {
    sendError(res, 400, 'Geçersiz kanal kimliği');
    return true;
  }
  const acePort = getAcePort();

  // Direct manual AceStream hash resolution: /stream/ace?infohash=...
  if (channelId.toLowerCase() === 'ace') {
    const rawHash = (parsedUrl?.searchParams?.get('infohash') || '').replace(/^acestream:\/\//i, '').trim();
    if (!/^[a-fA-F0-9]{40}$/.test(rawHash)) {
      sendError(res, 400, 'Geçersiz AceStream infohash parametresi (40 karakterlik hex bekleniyor)');
      return true;
    }
    const aceProxyUrl = `http://127.0.0.1:${acePort}/ace/getstream?infohash=${rawHash.toLowerCase()}`;
    handleStreamProxy(req, res, aceProxyUrl, { allowAcePort: acePort });
    return true;
  }

  const found = INITIAL_CHANNELS.find(
    (c) => c.id === channelId || c.id.toLowerCase() === channelId.toLowerCase()
  );

  if (!found) {
    sendError(res, 404, `Kanal bulunamadı: ${channelId}`);
    return true;
  }

  // AceStream stream relay (never redirect remote clients to 127.0.0.1)
  if (found.sourceType === 'ACESTREAM' || String(found.url || '').startsWith('acestream://')) {
    let hash = String(found.url || '').replace(/^acestream:\/\//i, '').trim();
    if (hash.includes('infohash=')) {
      hash = hash.split('infohash=')[1].split('&')[0];
    }
    if (!/^[a-fA-F0-9]{40}$/.test(hash)) {
      sendError(res, 400, 'Kanal için geçersiz AceStream infohash');
      return true;
    }
    const aceProxyUrl = `http://127.0.0.1:${acePort}/ace/getstream?infohash=${encodeURIComponent(hash.toLowerCase())}`;
    handleStreamProxy(req, res, aceProxyUrl, { allowAcePort: acePort });
    return true;
  }

  // Relay stream via proxy with extracted pipe headers and manifest rewriting
  const { cleanUrl, headers } = extractPipeHeaders(found.url);
  handleStreamProxy(req, res, cleanUrl, {
    allowAcePort: acePort,
    userAgent: headers['User-Agent'] || headers['user-agent'] || undefined,
    referer: headers['Referer'] || headers['referer'] || undefined,
    origin: headers['Origin'] || headers['origin'] || undefined,
    cookie: headers['Cookie'] || headers['cookie'] || undefined
  });
  return true;
}
