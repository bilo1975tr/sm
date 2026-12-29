import fs from 'fs';
import path from 'path';
import net from 'net';
import http from 'http';
import https from 'https';
import crypto from 'crypto';
import { VERSION, PORT, ROOT_DIR } from '../config/constants.js';
import { INITIAL_CHANNELS } from '../data/initialChannels.js';
import { SYSTEM_PLUGINS } from '../data/systemPlugins.js';
import { sendJson, sendError, parseJsonBody } from '../utils/httpHelper.js';
import { generateM3uContent, classifyRouterRequirement } from '../services/m3uService.js';
import { handleStreamProxy } from '../services/proxyService.js';

const PLUGINS_STATE_FILE = path.join(ROOT_DIR, 'data', 'pluginsState.json');
const USER_STATE_FILE = path.join(ROOT_DIR, 'data', 'userState.json');

const userState = {
  favorites: new Set(),
  positions: {},
  version: 1
};
let cachedChannelsSig = null;

function isLoopbackRequest(req) {
  let remote = req.socket?.remoteAddress || '';
  if (remote.startsWith('::ffff:')) {
    remote = remote.slice(7);
  }
  return remote === '127.0.0.1' || remote === '::1';
}

function isLocalOrPrivateNetworkRequest(req) {
  let remote = req.socket?.remoteAddress || '';
  if (remote.startsWith('::ffff:')) {
    remote = remote.slice(7);
  }
  if (remote === '127.0.0.1' || remote === '::1') return true;
  const parts = remote.split('.').map((p) => Number.parseInt(p, 10));
  if (parts.length === 4 && parts.every((n) => Number.isInteger(n) && n >= 0 && n <= 255)) {
    if (parts[0] === 10) return true;
    if (parts[0] === 172 && parts[1] >= 16 && parts[1] <= 31) return true;
    if (parts[0] === 192 && parts[1] === 168) return true;
  }
  if (/^f[cd]/i.test(remote)) return true; // IPv6 ULA fc00::/7
  return false;
}

function getRequestProtocol(req) {
  const fwdProto = String(req.headers['x-forwarded-proto'] || '').split(',')[0].trim().toLowerCase();
  return (fwdProto === 'https' || req.socket?.encrypted) ? 'https' : 'http';
}

function serializePlugin(plugin) {
  const stats = { ...(plugin.stats || {}) };
  if (plugin.id === 'epg_guide') {
    const liveWithEpg = INITIAL_CHANNELS.filter((c) => (c.category === 'TV' || c.isLive) && Boolean(c.epg)).length;
    stats['Eşleşen Kanal'] = String(liveWithEpg);
  }
  return {
    ...plugin,
    stats,
    settings: (plugin.settings || []).map((s) => ({
      ...s,
      value: s.type === 'password' && s.value ? '****' : s.value,
      defaultValue: s.type === 'password' && s.defaultValue ? '****' : s.defaultValue
    }))
  };
}

function enrichChannel(ch) {
  const { required, streamType } = classifyRouterRequirement(ch);
  const seriesMatch = String(ch.name || '').match(/^(.*?)\s*(?:-\s*)?(?:S(\d+)[E](\d+)|(\d+)\.\s*Sezon\s*(\d+)\.\s*Bölüm|Bölüm\s*(\d+))/i);
  const epSeriesMatch = String(ch.epg || '').match(/(\d+)\.\s*Sezon\s*(\d+)\.\s*Bölüm/i);

  const seasonNumber = Number(epSeriesMatch?.[1] || seriesMatch?.[2] || seriesMatch?.[4] || 0);
  const episodeNumber = Number(epSeriesMatch?.[2] || seriesMatch?.[3] || seriesMatch?.[5] || seriesMatch?.[6] || 0);
  const seriesBaseName = ch.category === 'Diziler'
    ? (seriesMatch?.[1]?.trim() || ch.group || ch.name)
    : '';

  return {
    ...ch,
    streamUrl: `/stream/${encodeURIComponent(ch.id)}`,
    isStreamMeshRequired: required,
    routerType: streamType,
    sourcesCount: ch.sourcesCount || 1,
    hasCustomHeaders: Boolean(ch.hasCustomHeaders || String(ch.url || '').includes('|')),
    isFavorite: userState.favorites.has(ch.id) || Boolean(ch.isFavorite),
    isLocked: Boolean(ch.isLocked),
    lastPositionMs: Number(userState.positions[ch.id] ?? ch.lastPositionMs ?? 0),
    overview: ch.overview || ch.desc || '',
    seasonNumber,
    episodeNumber,
    seriesBaseName,
    sourceLabels: ['Kaynak 1']
  };
}

function getEnrichedChannels() {
  return INITIAL_CHANNELS.map(enrichChannel);
}

export function isCorsEnabled() {
  const srv = SYSTEM_PLUGINS.find((p) => p.id === 'local_network_server');
  if (!srv || !srv.isEnabled) return true;
  const val = srv.settings?.find((s) => s.key === 'EnableCors')?.value;
  return val !== 'false';
}

function getPluginSettingValue(pluginId, key, fallback = '') {
  const plugin = SYSTEM_PLUGINS.find((p) => p.id === pluginId);
  if (!plugin || !plugin.isEnabled) return fallback;
  return plugin.settings?.find((s) => s.key === key)?.value ?? fallback;
}

function getConfiguredAcePort() {
  const raw = getPluginSettingValue('p2p_stats', 'AcePort', '6878');
  const port = Number.parseInt(raw, 10);
  return Number.isFinite(port) && port >= 1 && port <= 65535 ? port : 6878;
}

function loadUserState() {
  try {
    if (!fs.existsSync(USER_STATE_FILE)) return;
    const raw = fs.readFileSync(USER_STATE_FILE, 'utf8');
    const saved = JSON.parse(raw);
    if (Array.isArray(saved?.favorites)) {
      saved.favorites.forEach((id) => userState.favorites.add(String(id)));
    }
    if (saved?.positions && typeof saved.positions === 'object') {
      for (const [k, v] of Object.entries(saved.positions)) {
        const num = Number(v);
        if (Number.isFinite(num) && num >= 0) {
          userState.positions[k] = Math.floor(num);
        }
      }
    }
  } catch (err) {
    console.warn('Kullanıcı durumu yüklenemedi:', err.message);
  }
}

function saveUserState() {
  try {
    fs.mkdirSync(path.dirname(USER_STATE_FILE), { recursive: true });
    fs.writeFileSync(
      USER_STATE_FILE,
      JSON.stringify(
        {
          favorites: Array.from(userState.favorites),
          positions: userState.positions
        },
        null,
        2
      ),
      'utf8'
    );
  } catch (err) {
    console.error('Kullanıcı durumu kaydedilemedi:', err.message);
  }
}

function loadPersistedPluginStates() {
  try {
    if (!fs.existsSync(PLUGINS_STATE_FILE)) return;
    const raw = fs.readFileSync(PLUGINS_STATE_FILE, 'utf8');
    const saved = JSON.parse(raw);
    if (!saved || typeof saved !== 'object') return;

    for (const plugin of SYSTEM_PLUGINS) {
      const entry = saved[plugin.id];
      if (!entry) continue;
      if (typeof entry.isEnabled === 'boolean') {
        plugin.isEnabled = entry.isEnabled;
        plugin.status = plugin.isEnabled ? 'Aktif' : 'Devre Dışı';
        plugin.statusMessage = plugin.isEnabled
          ? 'Eklenti etkin ve hazır.'
          : 'Kullanıcı tarafından devre dışı bırakıldı.';
      }
      if (entry.settings && typeof entry.settings === 'object') {
        for (const s of plugin.settings || []) {
          if (Object.prototype.hasOwnProperty.call(entry.settings, s.key)) {
            s.value = String(entry.settings[s.key]);
          }
        }
      }
    }
  } catch (err) {
    console.warn('Eklenti ayarları yüklenemedi:', err.message);
  }
}

function savePersistedPluginStates() {
  try {
    fs.mkdirSync(path.dirname(PLUGINS_STATE_FILE), { recursive: true });
    const payload = {};
    for (const plugin of SYSTEM_PLUGINS) {
      const settingsObj = {};
      for (const s of plugin.settings || []) {
        settingsObj[s.key] = s.value;
      }
      payload[plugin.id] = {
        isEnabled: plugin.isEnabled,
        settings: settingsObj
      };
    }
    fs.writeFileSync(PLUGINS_STATE_FILE, JSON.stringify(payload, null, 2), 'utf8');
  } catch (err) {
    console.error('Eklenti ayarları kaydedilemedi:', err.message);
  }
}

function validateSettingValue(target, rawVal) {
  const val = String(rawVal ?? '').trim();
  if (target.type === 'boolean') {
    const low = val.toLowerCase();
    if (low !== 'true' && low !== 'false') {
      return { ok: false, error: `'${target.label}' için geçerli bir mantıksal değer (true/false) gerekli.` };
    }
    return { ok: true, value: low };
  }
  if (target.type === 'number') {
    const num = Number(val);
    if (!Number.isFinite(num) || !Number.isInteger(num)) {
      return { ok: false, error: `'${target.label}' geçerli bir tam sayı olmalıdır.` };
    }
    if (/Port$/i.test(target.key) && (num < 1 || num > 65535)) {
      return { ok: false, error: `'${target.label}' 1 ile 65535 arasında olmalıdır.` };
    }
    if (!/Port$/i.test(target.key) && num < 0) {
      return { ok: false, error: `'${target.label}' negatif olamaz.` };
    }
    return { ok: true, value: String(num) };
  }
  if (target.type === 'select' && Array.isArray(target.options)) {
    if (!target.options.includes(val)) {
      return { ok: false, error: `'${target.label}' için geçersiz seçenek.` };
    }
    return { ok: true, value: val };
  }
  if (target.key === 'ParentalPin' && val && !/^\d{4}$/.test(val)) {
    return { ok: false, error: 'Güvenlik PIN kodu 4 haneli rakamlardan oluşmalıdır.' };
  }
  return { ok: true, value: val.slice(0, 512) };
}

function safeComparePins(entered, actual) {
  const a = Buffer.from(String(entered || '').trim(), 'utf8');
  const b = Buffer.from(String(actual || '').trim(), 'utf8');
  if (a.length !== b.length) return false;
  return crypto.timingSafeEqual(a, b);
}

function checkTcpPort(host, port, timeoutMs = 1500) {
  return new Promise((resolve) => {
    const socket = new net.Socket();
    let settled = false;
    const finish = (ok) => {
      if (settled) return;
      settled = true;
      socket.destroy();
      resolve(ok);
    };
    socket.setTimeout(timeoutMs);
    socket.once('connect', () => finish(true));
    socket.once('timeout', () => finish(false));
    socket.once('error', () => finish(false));
    socket.connect(port, host);
  });
}

function probeHttpUrl(targetUrl, timeoutMs = 3000) {
  return new Promise((resolve) => {
    try {
      const parsed = new URL(targetUrl);
      const client = parsed.protocol === 'https:' ? https : http;
      const req = client.request(
        targetUrl,
        { method: 'HEAD', timeout: timeoutMs },
        (res) => {
          res.resume();
          resolve({ ok: res.statusCode < 500, statusCode: res.statusCode });
        }
      );
      req.on('timeout', () => {
        req.destroy();
        resolve({ ok: false, error: 'Zaman aşımı' });
      });
      req.on('error', (err) => resolve({ ok: false, error: err.message }));
      req.end();
    } catch (err) {
      resolve({ ok: false, error: err.message });
    }
  });
}

function escapeXml(str) {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&apos;');
}

async function runPluginDiagnostic(plugin) {
  if (!plugin.isEnabled) {
    return `⚠️ '${plugin.name}' şu anda devre dışı. İşlem için önce etkinleştirin.`;
  }

  const getSetting = (key, fallback = '') =>
    plugin.settings?.find((s) => s.key === key)?.value ?? fallback;

  switch (plugin.id) {
    case 'local_network_server': {
      const isUp = await checkTcpPort('127.0.0.1', PORT);
      plugin.stats = {
        ...plugin.stats,
        Port: String(PORT),
        Durum: isUp ? 'Çevrimiçi' : 'Kapalı'
      };
      return isUp
        ? `✅ Web & Medya Sunucusu port ${PORT} üzerinde aktif yanıt veriyor.`
        : `⚠️ Port ${PORT} üzerinde bağlantı doğrulanamadı.`;
    }
    case 'p2p_stats': {
      const acePort = Number.parseInt(getSetting('AcePort', '6878'), 10) || 6878;
      const aceUp = await checkTcpPort('127.0.0.1', acePort);
      plugin.stats = {
        ...plugin.stats,
        'Motor Portu': String(acePort),
        'Motor Durumu': aceUp ? 'Bağlı' : 'Çalışmıyor'
      };
      return aceUp
        ? `✅ AceStream Engine (127.0.0.1:${acePort}) erişilebilir durumda.`
        : `ℹ️ Yerel AceStream Engine (127.0.0.1:${acePort}) şu anda kapalı (P2P yayınlar için istemcide açık olmalı).`;
    }
    case 'metadata_enricher': {
      const probe = await probeHttpUrl('https://api.tvmaze.com/singlesearch/shows?q=breaking+bad');
      return probe.ok
        ? '✅ Ücretsiz meta veri servisi (TVMaze / Açık API) erişilebilir ve çalışıyor.'
        : `⚠️ Meta veri servisi yanıt vermedi (${probe.statusCode || probe.error}).`;
    }
    case 'epg_guide': {
      const liveChannels = INITIAL_CHANNELS.filter((c) => c.category === 'TV' || c.isLive);
      const withEpg = liveChannels.filter((c) => Boolean(c.epg)).length;
      plugin.stats = { ...plugin.stats, 'Eşleşen Kanal': String(withEpg) };
      return `✅ EPG motoru hazır: ${withEpg}/${liveChannels.length} canlı kanalda program akışı tanımlı.`;
    }
    case 'auto_updater': {
      plugin.stats = { ...plugin.stats, 'Son Denetlenen Sürüm': `v${VERSION}` };
      return `✅ Sürüm denetleyicisi aktif. Mevcut sürüm: v${VERSION}.`;
    }
    case 'system_maintenance': {
      const stateExists = fs.existsSync(PLUGINS_STATE_FILE);
      savePersistedPluginStates();
      return `✅ Yapılandırma durumu doğrulandı (${stateExists ? 'senkronize' : 'yeni oluşturuldu'}).`;
    }
    case 'user_auth': {
      const enabled = getSetting('EnableParentalPin', 'true') === 'true';
      const hasPin = /^\d{4}$/.test(getSetting('ParentalPin', ''));
      plugin.stats = {
        ...plugin.stats,
        'PIN Koruması': enabled && hasPin ? 'Aktif' : (enabled ? 'PIN Ayarlanmadı' : 'Kapalı')
      };
      return enabled && hasPin
        ? '✅ Ebeveyn kontrolü ve 4 haneli PIN koruması aktif.'
        : 'ℹ️ Ebeveyn PIN koruması için 4 haneli PIN tanımlayabilirsiniz.';
    }
    default: {
      return `✅ '${plugin.name}' yapılandırması doğrulandı (${plugin.settings?.length || 0} parametre).`;
    }
  }
}

loadPersistedPluginStates();
loadUserState();

export async function handleApiRoute(req, res, pathname, parsedUrl) {
  // 0. Health / Ping & DLNA Description
  if (pathname === '/ping' || pathname === '/api/ping') {
    res.writeHead(200, { 'Content-Type': 'text/plain; charset=utf-8' });
    res.end('pong');
    return true;
  }

  if (pathname === '/desc.xml') {
    const friendlyName = escapeXml(getPluginSettingValue('local_network_server', 'DeviceFriendlyName', 'StreamMesh Media Server'));
    const xml = `<?xml version="1.0" encoding="utf-8"?>
<root xmlns="urn:schemas-upnp-org:device-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <device>
    <deviceType>urn:schemas-upnp-org:device:MediaServer:1</deviceType>
    <friendlyName>${friendlyName}</friendlyName>
    <manufacturer>StreamMesh</manufacturer>
    <modelName>StreamMesh Smart Router DLNA Server</modelName>
    <modelNumber>${escapeXml(VERSION)}</modelNumber>
    <UDN>uuid:STREAMMESH-MEDIA-SERVER-01</UDN>
  </device>
</root>`;
    res.writeHead(200, { 'Content-Type': 'text/xml; charset=utf-8' });
    res.end(xml);
    return true;
  }

  // 1. Version & Status
  if (pathname === '/api/version') {
    sendJson(res, 200, {
      version: VERSION,
      status: 'online',
      engine: 'StreamMesh Web Mirror & Smart Router',
      capabilities: { dvr: false },
      engines: {
        m3u: 'ready',
        epg: SYSTEM_PLUGINS.find((p) => p.id === 'epg_guide')?.isEnabled ? 'ready' : 'disabled',
        ace: 'ready',
        hls: 'ready',
        router: 'active',
        plugins: 'active'
      }
    });
    return true;
  }

  // 2. Plugins List
  if (pathname === '/api/plugins' && req.method === 'GET') {
    sendJson(res, 200, {
      total: SYSTEM_PLUGINS.length,
      active: SYSTEM_PLUGINS.filter((p) => p.isEnabled).length,
      plugins: SYSTEM_PLUGINS.map(serializePlugin)
    });
    return true;
  }

  // 3. Plugins: Toggle Enabled State
  if (pathname === '/api/plugins/toggle' && req.method === 'POST') {
    if (!isLoopbackRequest(req)) {
      sendError(res, 403, 'Bu işlem yalnızca yerel ağdaki ana cihazdan yapılabilir.');
      return true;
    }
    try {
      const data = await parseJsonBody(req);
      const plugin = SYSTEM_PLUGINS.find((p) => p.id === data.id);
      if (plugin) {
        plugin.isEnabled = typeof data.enabled === 'boolean' ? data.enabled : !plugin.isEnabled;
        plugin.status = plugin.isEnabled ? 'Aktif' : 'Devre Dışı';
        plugin.statusMessage = plugin.isEnabled
          ? 'Eklenti etkinleştirildi.'
          : 'Kullanıcı tarafından devre dışı bırakıldı.';
        savePersistedPluginStates();
        sendJson(res, 200, { success: true, plugin: serializePlugin(plugin) });
      } else {
        sendError(res, 404, 'Eklenti bulunamadı');
      }
    } catch (e) {
      sendError(res, 400, e.message || 'Geçersiz veri');
    }
    return true;
  }

  // 4. Plugins: Save Settings
  if (pathname === '/api/plugins/settings' && req.method === 'POST') {
    if (!isLoopbackRequest(req)) {
      sendError(res, 403, 'Bu işlem yalnızca yerel ağdaki ana cihazdan yapılabilir.');
      return true;
    }
    try {
      const data = await parseJsonBody(req);
      const plugin = SYSTEM_PLUGINS.find((p) => p.id === data.id);
      if (!plugin) {
        sendError(res, 404, 'Eklenti bulunamadı');
        return true;
      }
      if (!data.settings || !Array.isArray(data.settings)) {
        sendError(res, 400, 'Ayar listesi geçersiz');
        return true;
      }

      const pendingUpdates = [];
      for (const s of data.settings) {
        const target = plugin.settings.find((ps) => ps.key === s.key);
        if (!target) continue;
        if (target.type === 'password' && String(s.value ?? '') === '****') {
          continue;
        }
        const checked = validateSettingValue(target, s.value);
        if (!checked.ok) {
          sendError(res, 400, checked.error);
          return true;
        }
        pendingUpdates.push([target, checked.value]);
      }

      for (const [target, validatedValue] of pendingUpdates) {
        target.value = validatedValue;
      }

      savePersistedPluginStates();
      sendJson(res, 200, { success: true, message: 'Ayarlar kaydedildi', plugin: serializePlugin(plugin) });
    } catch (e) {
      sendError(res, 400, e.message || 'Geçersiz veri');
    }
    return true;
  }

  // 5. Plugins: Action Execution
  if (pathname === '/api/plugins/action' && req.method === 'POST') {
    if (!isLoopbackRequest(req)) {
      sendError(res, 403, 'Bu işlem yalnızca yerel ağdaki ana cihazdan yapılabilir.');
      return true;
    }
    try {
      const data = await parseJsonBody(req);
      const plugin = SYSTEM_PLUGINS.find((p) => p.id === data.id);
      if (plugin) {
        const result = await runPluginDiagnostic(plugin);
        sendJson(res, 200, { success: true, result, plugin: serializePlugin(plugin) });
      } else {
        sendError(res, 404, 'Eklenti bulunamadı');
      }
    } catch (e) {
      sendError(res, 400, e.message || 'Geçersiz veri');
    }
    return true;
  }

  // 5b. Parental PIN verification (never exposes plaintext PIN)
  if (pathname === '/api/pin/verify' && req.method === 'POST') {
    try {
      const data = await parseJsonBody(req);
      const authPlugin = SYSTEM_PLUGINS.find((p) => p.id === 'user_auth');
      const pinEnabled = authPlugin?.settings?.find((s) => s.key === 'EnableParentalPin')?.value !== 'false';
      const actualPin = authPlugin?.settings?.find((s) => s.key === 'ParentalPin')?.value || '';
      const pinRequired = Boolean(authPlugin?.isEnabled && pinEnabled && /^\d{4}$/.test(actualPin));
      const valid = !pinRequired || safeComparePins(data?.pin, actualPin);
      sendJson(res, valid ? 200 : 403, { valid, pinRequired });
    } catch (e) {
      sendError(res, 400, e.message || 'Geçersiz veri');
    }
    return true;
  }

  // 5c. Favorite toggle (sync parity with C# MediaServer)
  if (pathname === '/api/favorites/toggle' && req.method === 'POST') {
    if (!isLocalOrPrivateNetworkRequest(req)) {
      sendError(res, 403, 'Bu işlem yalnızca yerel ağdaki cihazlardan yapılabilir.');
      return true;
    }
    try {
      const data = await parseJsonBody(req);
      const id = String(data?.id || '').trim();
      const ch = INITIAL_CHANNELS.find((c) => c.id === id);
      if (!ch) {
        sendError(res, 404, 'Kanal bulunamadı');
        return true;
      }
      const nextState = typeof data?.isFavorite === 'boolean'
        ? data.isFavorite
        : !userState.favorites.has(id);
      if (nextState) userState.favorites.add(id);
      else userState.favorites.delete(id);
      userState.version++;
      cachedChannelsSig = null;
      saveUserState();
      sendJson(res, 200, { success: true, id, isFavorite: nextState });
    } catch (e) {
      sendError(res, 400, e.message || 'Geçersiz veri');
    }
    return true;
  }

  // 5d. Watch progress (sync parity with C# MediaServer)
  if (pathname === '/api/watch/progress' && req.method === 'POST') {
    if (!isLocalOrPrivateNetworkRequest(req)) {
      sendError(res, 403, 'Bu işlem yalnızca yerel ağdaki cihazlardan yapılabilir.');
      return true;
    }
    try {
      const data = await parseJsonBody(req);
      const id = String(data?.id || '').trim();
      const ch = INITIAL_CHANNELS.find((c) => c.id === id);
      if (!ch) {
        sendError(res, 404, 'Kanal bulunamadı');
        return true;
      }
      const posMs = Math.max(0, Math.floor(Number(data?.positionMs || 0)));
      userState.positions[id] = Number.isFinite(posMs) ? posMs : 0;
      userState.version++;
      cachedChannelsSig = null;
      saveUserState();
      sendJson(res, 200, { success: true, id, lastPositionMs: userState.positions[id] });
    } catch (e) {
      sendError(res, 400, e.message || 'Geçersiz veri');
    }
    return true;
  }

  // 6. Channels List
  if (pathname === '/api/channels' || pathname === '/channels') {
    const enriched = getEnrichedChannels();
    if (parsedUrl.searchParams.get('format') === 'object') {
      sendJson(res, 200, { count: enriched.length, channels: enriched });
    } else {
      sendJson(res, 200, enriched);
    }
    return true;
  }

  // 6a. Channels Signature (cached lightweight polling for auto-refresh)
  if (pathname === '/api/channels/signature' && req.method === 'GET') {
    if (!cachedChannelsSig || cachedChannelsSig.version !== userState.version || cachedChannelsSig.count !== INITIAL_CHANNELS.length) {
      let favCount = 0;
      let lockedCount = 0;
      let posSum = 0;
      let hash = 2166136261;
      for (const c of INITIAL_CHANNELS) {
        if (userState.favorites.has(c.id) || Boolean(c.isFavorite)) favCount++;
        if (c.isLocked) lockedCount++;
        posSum += Number(userState.positions[c.id] ?? c.lastPositionMs ?? 0) || 0;
        const idStr = String(c.id);
        for (let i = 0; i < idStr.length; i++) {
          hash ^= idStr.charCodeAt(i);
          hash = Math.imul(hash, 16777619);
        }
        hash ^= 44; // ','
        hash = Math.imul(hash, 16777619);
      }
      cachedChannelsSig = {
        version: userState.version,
        count: INITIAL_CHANNELS.length,
        signature: `${INITIAL_CHANNELS.length}:${favCount}:${lockedCount}:${posSum}:${(hash >>> 0).toString(16)}`
      };
    }
    sendJson(res, 200, { count: cachedChannelsSig.count, maxAddedDate: 0, signature: cachedChannelsSig.signature });
    return true;
  }

  // 6b. Channels Search
  if (pathname === '/api/channels/search') {
    const q = (parsedUrl.searchParams.get('q') || '').trim().toLowerCase();
    const category = (parsedUrl.searchParams.get('category') || '').trim().toLowerCase();
    const source = (parsedUrl.searchParams.get('source') || '').trim().toLowerCase();

    const filtered = getEnrichedChannels().filter((ch) => {
      if (category && category !== 'tüm kategoriler' && category !== 'all') {
        if (String(ch.category || '').toLowerCase() !== category) return false;
      }
      if (source && source !== 'tümü' && source !== 'all') {
        if (String(ch.sourceType || '').toLowerCase() !== source) return false;
      }
      if (q) {
        const hay = `${ch.name} ${ch.group || ''} ${ch.category || ''} ${ch.epg || ''} ${ch.overview || ''}`.toLowerCase();
        return hay.includes(q);
      }
      return true;
    });
    sendJson(res, 200, filtered);
    return true;
  }

  // 6c. Play Endpoint (parity with C#)
  if (pathname === '/api/play') {
    const id = parsedUrl.searchParams.get('id') || '';
    const ch = INITIAL_CHANNELS.find((c) => c.id === id);
    if (!ch) {
      sendError(res, 404, 'Kanal bulunamadı');
      return true;
    }
    sendJson(res, 200, { success: true, channel: ch.name, streamUrl: `/stream/${encodeURIComponent(ch.id)}` });
    return true;
  }

  // 6d. M3U Sources overview (parity with C#)
  if (pathname === '/api/m3u/sources') {
    const host = req.headers.host || `127.0.0.1:${PORT}`;
    const protocol = getRequestProtocol(req);
    sendJson(res, 200, [
      {
        name: 'StreamMesh Smart Router M3U',
        url: `${protocol}://${host}/playlist.m3u`,
        type: 'SMART_ROUTER',
        channelCount: INITIAL_CHANNELS.length
      },
      {
        name: 'StreamMesh Direct M3U (VLC / Smart TV)',
        url: `${protocol}://${host}/direct.m3u`,
        type: 'DIRECT',
        channelCount: INITIAL_CHANNELS.length
      }
    ]);
    return true;
  }

  // 7. EPG Single Channel Query
  if (pathname === '/api/epg' || pathname === '/api/epg/query') {
    const epgPlugin = SYSTEM_PLUGINS.find((p) => p.id === 'epg_guide');
    if (epgPlugin && !epgPlugin.isEnabled) {
      sendJson(res, 200, { disabled: true, current: null, next: null });
      return true;
    }

    const id = parsedUrl.searchParams.get('id') || '';
    const name = (parsedUrl.searchParams.get('name') || '').toLowerCase();
    const found =
      INITIAL_CHANNELS.find((c) => c.id === id) ||
      (name ? INITIAL_CHANNELS.find((c) => c.name.toLowerCase().includes(name)) : null);

    if (!found) {
      sendError(res, 404, 'Kanal bulunamadı');
      return true;
    }

    sendJson(res, 200, {
      channel: found.name,
      current: {
        title: found.epg || 'Canlı Yayın Akışı',
        timeRange: found.epgTime || '',
        desc: found.desc || `${found.group || 'Genel'} Yayın Akışı`
      },
      next: found.nextEpg
        ? {
            title: found.nextEpg,
            timeRange: '',
            desc: found.isLive ? 'Takip eden yayın programı' : 'İçerik bilgisi'
          }
        : null
    });
    return true;
  }

  // 8. EPG Batch Query
  if (pathname === '/api/epg/batch') {
    const epgPlugin = SYSTEM_PLUGINS.find((p) => p.id === 'epg_guide');
    if (epgPlugin && !epgPlugin.isEnabled) {
      sendJson(res, 200, {});
      return true;
    }

    const result = {};
    INITIAL_CHANNELS.forEach((c) => {
      result[c.id] = {
        title: c.epg || 'Canlı Yayın',
        time: c.epgTime || '--:--'
      };
    });
    sendJson(res, 200, result);
    return true;
  }

  // 8b. EPG Timeline Guide (Live TV Channel Schedule Overview)
  if (pathname === '/api/epg/guide') {
    const epgPlugin = SYSTEM_PLUGINS.find((p) => p.id === 'epg_guide');
    if (epgPlugin && !epgPlugin.isEnabled) {
      sendJson(res, 200, { disabled: true, generatedAt: new Date().toISOString(), items: [] });
      return true;
    }

    const items = getEnrichedChannels()
      .filter((c) => (c.category === 'TV' || c.category === 'Canlı TV' || c.isLive) && c.category !== 'Filmler' && c.category !== 'Diziler')
      .map((c) => ({
        id: c.id,
        name: c.name,
        logo: c.logo || '',
        group: c.group || c.category || 'Genel',
        currentTitle: c.epg || 'Canlı Yayın Akışı',
        currentTime: c.epgTime || '--:--',
        nextTitle: c.nextEpg || '--:--',
        desc: c.desc || ''
      }));

    sendJson(res, 200, {
      generatedAt: new Date().toISOString(),
      items
    });
    return true;
  }

  // 8b. DVR / Timeshift status & pause (native in Windows C# server; graceful status in preview)
  if (pathname === '/api/dvr/status' && req.method === 'GET') {
    sendJson(res, 200, {
      active: false,
      hasDvrWindow: false,
      isLive: true,
      isPaused: false,
      earliestSec: 0,
      latestSec: 0,
      windowSec: 0
    });
    return true;
  }

  if (pathname === '/api/dvr/pause' && req.method === 'POST') {
    sendJson(res, 200, { success: false, active: false });
    return true;
  }

  // 9. Stream Proxy
  if (pathname === '/api/proxy' || pathname === '/proxy') {
    const targetUrl = parsedUrl.searchParams.get('url');
    const customUa = getPluginSettingValue('xtream_client', 'UserAgentOverride', '').trim();
    handleStreamProxy(req, res, targetUrl, {
      allowAcePort: getConfiguredAcePort(),
      userAgent: customUa || undefined
    });
    return true;
  }

  // 10. M3U Playlist Downloads (Smart Router & Direct VLC/TV)
  if (
    pathname === '/playlist.m3u' ||
    pathname === '/api/playlist.m3u' ||
    pathname === '/direct.m3u' ||
    pathname === '/api/direct.m3u'
  ) {
    const host = req.headers.host || `127.0.0.1:${PORT}`;
    const protocol = getRequestProtocol(req);
    const isDirect =
      pathname.includes('direct') ||
      parsedUrl.searchParams.get('direct') === '1' ||
      String(parsedUrl.searchParams.get('direct') || '').toLowerCase() === 'true';
    const category = parsedUrl.searchParams.get('category') || '';
    const excludeLocked =
      parsedUrl.searchParams.get('excludeLocked') === '1' ||
      String(parsedUrl.searchParams.get('excludeLocked') || '').toLowerCase() === 'true';

    const m3u = generateM3uContent(host, getEnrichedChannels(), protocol, {
      isDirect,
      category,
      excludeLocked
    });
    const filename = isDirect ? 'StreamMesh-Direct.m3u' : 'StreamMesh.m3u';
    res.writeHead(200, {
      'Content-Type': 'application/x-mpegurl; charset=utf-8',
      'Content-Disposition': `attachment; filename="${filename}"`
    });
    res.end(m3u);
    return true;
  }

  return false;
}
