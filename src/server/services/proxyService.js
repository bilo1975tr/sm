import http from 'http';
import https from 'https';
import dns from 'dns/promises';
import net from 'net';
import { DEFAULT_USER_AGENT } from '../config/constants.js';
import { SYSTEM_PLUGINS } from '../data/systemPlugins.js';

function isCorsEnabled() {
  const srvPlugin = SYSTEM_PLUGINS.find((p) => p.id === 'local_network_server');
  const setting = srvPlugin?.settings?.find((s) => s.key === 'EnableCors');
  if (!setting) return true;
  return String(setting.value).toLowerCase() !== 'false';
}

const MAX_REDIRECTS = 5;
const MAX_MANIFEST_BYTES = 5 * 1024 * 1024;
const REQUEST_TIMEOUT_MS = 20000;
const DNS_CACHE_TTL_MS = 60_000;
const MAX_DNS_CACHE_ENTRIES = 500;

const httpAgent = new http.Agent({ keepAlive: true, maxSockets: 64, maxFreeSockets: 16 });
const httpsAgent = new https.Agent({ keepAlive: true, maxSockets: 64, maxFreeSockets: 16 });
const dnsValidationCache = new Map();

function isRestrictedIp(ip) {
  if (!ip) return true;
  if (ip.startsWith('::ffff:')) {
    ip = ip.slice(7);
  }

  const version = net.isIP(ip);
  if (version === 4) {
    const parts = ip.split('.').map(Number);
    if (parts.length !== 4 || parts.some((n) => Number.isNaN(n) || n < 0 || n > 255)) return true;
    const [a, b] = parts;
    if (a === 0) return true; // 0.0.0.0/8
    if (a === 10) return true; // 10.0.0.0/8
    if (a === 100 && b >= 64 && b <= 127) return true; // 100.64.0.0/10
    if (a === 127) return true; // 127.0.0.0/8
    if (a === 169 && b === 254) return true; // 169.254.0.0/16
    if (a === 172 && b >= 16 && b <= 31) return true; // 172.16.0.0/12
    if (a === 192 && b === 168) return true; // 192.168.0.0/16
    if (a >= 224) return true; // multicast/reserved
    return false;
  }

  if (version === 6) {
    const norm = ip.toLowerCase();
    if (norm === '::' || norm === '::1') return true;
    if (norm.startsWith('fe80:') || norm.startsWith('fc') || norm.startsWith('fd') || norm.startsWith('ff')) {
      return true;
    }
    return false;
  }

  return true;
}

function isAllowedAceStreamLoopback(parsed, allowedAcePort) {
  if (parsed.protocol !== 'http:') return false;
  const host = parsed.hostname.toLowerCase();
  const isLoop = host === '127.0.0.1' || host === 'localhost' || host === '::1' || host === '[::1]';
  if (!isLoop) return false;
  const port = Number.parseInt(parsed.port || '80', 10);
  const validPort = port === allowedAcePort || (port >= 6878 && port <= 6898);
  return validPort && parsed.pathname.startsWith('/ace/');
}

async function validateProxyTarget(parsed, options = {}) {
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return { allowed: false, reason: 'Yalnızca HTTP ve HTTPS protokolleri desteklenir' };
  }

  if (isAllowedAceStreamLoopback(parsed, options.allowAcePort || 6878)) {
    return { allowed: true };
  }

  const host = parsed.hostname.replace(/^\[|\]$/g, '');
  if (!host || host.toLowerCase() === 'localhost') {
    return { allowed: false, reason: 'Yerel/özel ağ hedeflerine proxy izni verilmiyor' };
  }

  if (net.isIP(host)) {
    if (isRestrictedIp(host)) {
      return { allowed: false, reason: 'Özel/yerel IP adresine proxy izni verilmiyor' };
    }
    return { allowed: true };
  }

  const cacheKey = host.toLowerCase();
  const cached = dnsValidationCache.get(cacheKey);
  const now = Date.now();
  if (cached && cached.expiresAt > now) {
    return cached.result;
  }

  try {
    const records = await dns.lookup(host, { all: true });
    const safeRecords = Array.isArray(records) ? records.filter((r) => r && r.address) : [];
    const result = (safeRecords.length === 0 || safeRecords.some((r) => isRestrictedIp(r.address)))
      ? { allowed: false, reason: 'Hedef adres yerel veya kısıtlı bir IP\'ye çözümlendi', records: [] }
      : { allowed: true, records: safeRecords };

    if (dnsValidationCache.size >= MAX_DNS_CACHE_ENTRIES) {
      dnsValidationCache.clear();
    }
    dnsValidationCache.set(cacheKey, { result, expiresAt: now + DNS_CACHE_TTL_MS });
    return result;
  } catch {
    return { allowed: false, reason: 'Hedef alan adı çözümlenemedi', records: [] };
  }
}

function createPinnedLookup(records) {
  return (hostname, options, callback) => {
    if (typeof options === 'function') {
      callback = options;
      options = {};
    }
    if (!records || records.length === 0) {
      return callback(new Error('Çözümlenmiş adres bulunamadı'));
    }
    if (options && options.all) {
      return callback(null, records);
    }
    const familyWanted = options && (options.family === 4 || options.family === 6) ? options.family : 0;
    const match = familyWanted
      ? (records.find((r) => r.family === familyWanted) || records[0])
      : records[0];
    return callback(null, match.address, match.family);
  };
}

function resolveFastUrl(ref, baseUrl, baseOrigin, baseDir) {
  if (ref.startsWith('http://') || ref.startsWith('https://')) {
    return ref;
  }
  if (!ref.includes('?') && !ref.includes('#') && !ref.startsWith('..') && !ref.startsWith('./')) {
    if (ref.startsWith('/')) {
      return baseOrigin + ref;
    }
    return baseDir + ref;
  }
  return new URL(ref, baseUrl).toString();
}

function rewriteHlsManifest(manifestText, baseUrl) {
  const parsedBase = new URL(baseUrl);
  const baseOrigin = parsedBase.origin;
  const pathStr = parsedBase.pathname;
  const slashIdx = pathStr.lastIndexOf('/');
  const baseDir = baseOrigin + (slashIdx >= 0 ? pathStr.slice(0, slashIdx + 1) : '/');

  const lines = manifestText.split(/\r?\n/);
  const rewritten = new Array(lines.length);

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const trimmed = line.trim();
    if (!trimmed) {
      rewritten[i] = line;
      continue;
    }

    if (trimmed.charCodeAt(0) === 35 /* '#' */) {
      if (
        trimmed.startsWith('#EXT-X-KEY') ||
        trimmed.startsWith('#EXT-X-SESSION-KEY') ||
        trimmed.startsWith('#EXT-X-MAP') ||
        trimmed.startsWith('#EXT-X-MEDIA') ||
        trimmed.startsWith('#EXT-X-I-FRAME-STREAM-INF') ||
        trimmed.startsWith('#EXT-X-PART:') ||
        trimmed.startsWith('#EXT-X-PRELOAD-HINT') ||
        trimmed.startsWith('#EXT-X-RENDITION-REPORT')
      ) {
        rewritten[i] = line.replace(/URI="([^"]+)"/g, (match, uri) => {
          try {
            const abs = resolveFastUrl(uri, baseUrl, baseOrigin, baseDir);
            return `URI="/api/proxy?url=${encodeURIComponent(abs)}"`;
          } catch {
            return match;
          }
        });
      } else {
        rewritten[i] = line;
      }
      continue;
    }

    try {
      const absUrl = resolveFastUrl(trimmed, baseUrl, baseOrigin, baseDir);
      rewritten[i] = `/api/proxy?url=${encodeURIComponent(absUrl)}`;
    } catch {
      rewritten[i] = line;
    }
  }

  return rewritten.join('\n');
}

async function fetchAndProxy(req, res, targetUrl, redirectsLeft, options = {}, tracker = null) {
  let parsed;
  try {
    parsed = new URL(targetUrl);
  } catch (e) {
    if (!res.headersSent) {
      res.writeHead(400, { 'Content-Type': 'text/plain; charset=utf-8' });
      res.end('Geçersiz URL: ' + e.message);
    }
    return;
  }

  const check = await validateProxyTarget(parsed, options);
  if (!check.allowed) {
    if (!res.headersSent) {
      res.writeHead(403, { 'Content-Type': 'text/plain; charset=utf-8' });
      res.end(check.reason || 'Engellenen hedef URL');
    }
    return;
  }

  if (req.destroyed || res.writableEnded || tracker?.closed) return;

  const isHttps = parsed.protocol === 'https:';
  const client = isHttps ? https : http;
  const isLikelyManifest = parsed.pathname.toLowerCase().endsWith('.m3u8');
  const proxyHeaders = {
    'User-Agent': options.userAgent || DEFAULT_USER_AGENT
  };
  if (options.referer) proxyHeaders.Referer = options.referer;
  if (options.origin) proxyHeaders.Origin = options.origin;
  if (options.cookie) proxyHeaders.Cookie = options.cookie;
  if (req.headers.range && !isLikelyManifest && !options.noRange) {
    proxyHeaders.range = req.headers.range;
  }

  const requestOpts = {
    headers: proxyHeaders,
    timeout: REQUEST_TIMEOUT_MS,
    agent: isHttps ? httpsAgent : httpAgent
  };
  if (check.records && check.records.length > 0) {
    requestOpts.lookup = createPinnedLookup(check.records);
  }

  const upstreamReq = client.get(targetUrl, requestOpts, (proxyRes) => {
    if (tracker) {
      tracker.activeProxyRes = proxyRes;
    }
    const status = proxyRes.statusCode || 200;

    // Follow redirects safely with re-validation
    if (status >= 300 && status < 400 && proxyRes.headers.location && redirectsLeft > 0) {
      proxyRes.resume();
      try {
        const nextUrl = new URL(proxyRes.headers.location, targetUrl).toString();
        fetchAndProxy(req, res, nextUrl, redirectsLeft - 1, options, tracker).catch((err) => {
          if (!res.headersSent) {
            res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
            res.end('Yönlendirme proxy hatası: ' + (err?.message || 'Bilinmeyen hata'));
          }
        });
      } catch (err) {
        if (!res.headersSent) {
          res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
          res.end('Yönlendirme URL hatası: ' + err.message);
        }
      }
      return;
    }

    const contentType = String(proxyRes.headers['content-type'] || '');
    const isM3u8 =
      contentType.toLowerCase().includes('mpegurl') ||
      parsed.pathname.toLowerCase().endsWith('.m3u8');

    if (isM3u8 && status === 206 && !options.noRange) {
      proxyRes.resume();
      fetchAndProxy(req, res, targetUrl, redirectsLeft, { ...options, noRange: true }, tracker).catch((err) => {
        if (!res.headersSent) {
          res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
          res.end('HLS proxy hatası: ' + (err?.message || 'Bilinmeyen hata'));
        }
      });
      return;
    }

    if (isM3u8 && status === 200) {
      const chunks = [];
      let totalSize = 0;
      let aborted = false;

      proxyRes.on('data', (chunk) => {
        totalSize += chunk.length;
        if (totalSize > MAX_MANIFEST_BYTES) {
          aborted = true;
          proxyRes.destroy();
          if (!res.headersSent) {
            res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
            res.end('HLS manifest boyutu çok büyük');
          }
          return;
        }
        chunks.push(chunk);
      });

      proxyRes.on('end', () => {
        if (aborted || res.headersSent) return;
        const rawManifest = Buffer.concat(chunks).toString('utf8');
        const rewritten = rewriteHlsManifest(rawManifest, targetUrl);
        const bodyBuf = Buffer.from(rewritten, 'utf8');
        const corsEnabled = isCorsEnabled();
        const manifestHeaders = {
          'Content-Type': 'application/vnd.apple.mpegurl; charset=utf-8',
          'Cache-Control': 'no-store, no-cache, must-revalidate',
          'Content-Length': bodyBuf.length
        };
        if (corsEnabled) {
          manifestHeaders['Access-Control-Allow-Origin'] = '*';
        }
        res.writeHead(200, manifestHeaders);
        res.end(req.method === 'HEAD' ? undefined : bodyBuf);
      });

      proxyRes.on('error', (err) => {
        if (!res.headersSent) {
          res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
          res.end('Manifest okuma hatası: ' + err.message);
        } else {
          try { res.destroy(); } catch {}
        }
      });
      return;
    }

    const responseHeaders = {
      'Content-Type': contentType || 'application/octet-stream'
    };
    if (isCorsEnabled()) {
      responseHeaders['Access-Control-Allow-Origin'] = '*';
    }
    if (proxyRes.headers['content-range']) {
      responseHeaders['Content-Range'] = proxyRes.headers['content-range'];
    }
    if (proxyRes.headers['content-length']) {
      responseHeaders['Accept-Ranges'] = 'bytes';
      responseHeaders['Content-Length'] = proxyRes.headers['content-length'];
    }
    res.writeHead(status, responseHeaders);
    if (req.method === 'HEAD') {
      proxyRes.resume();
      res.end();
      return;
    }
    proxyRes.on('error', () => {
      try { res.destroy(); } catch {}
    });
    res.on('error', () => {
      try { proxyRes.destroy(); } catch {}
    });
    proxyRes.pipe(res);
  });

  if (tracker) {
    tracker.activeUpstreamReq = upstreamReq;
  }

  upstreamReq.on('timeout', () => {
    upstreamReq.destroy(new Error('Zaman aşımı'));
  });

  upstreamReq.on('error', (e) => {
    if (!res.headersSent) {
      res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
      res.end('Proxy bağlantı hatası: ' + e.message);
    }
  });
}

/**
 * Proxies external video/HLS stream requests with redirect following and HLS manifest rewriting.
 */
export function handleStreamProxy(req, res, targetUrl, options = {}) {
  if (!targetUrl) {
    res.writeHead(400, { 'Content-Type': 'text/plain; charset=utf-8' });
    res.end('URL parametresi eksik');
    return;
  }

  const tracker = {
    closed: false,
    activeUpstreamReq: null,
    activeProxyRes: null
  };

  const onClientClose = () => {
    if (!res.writableEnded) {
      tracker.closed = true;
      try { tracker.activeUpstreamReq?.destroy(); } catch {}
      try { tracker.activeProxyRes?.destroy(); } catch {}
    }
  };

  req.once('close', onClientClose);
  res.once('finish', () => {
    req.removeListener('close', onClientClose);
  });

  fetchAndProxy(req, res, targetUrl, MAX_REDIRECTS, options, tracker).catch((err) => {
    if (!res.headersSent) {
      res.writeHead(502, { 'Content-Type': 'text/plain; charset=utf-8' });
      res.end('Proxy hatası: ' + (err?.message || 'Bilinmeyen hata'));
    }
  });
}
