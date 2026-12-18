import fsp from 'fs/promises';
import path from 'path';
import zlib from 'zlib';
import { promisify } from 'util';
import { ROOT_DIR, MIME_TYPES } from '../config/constants.js';

const gzipAsync = promisify(zlib.gzip);

const WEB_DIR = path.resolve(ROOT_DIR, 'Web');
const LOGOS_DIR = path.resolve(ROOT_DIR, 'logos');
const ALLOWED_DIRS = [WEB_DIR, LOGOS_DIR];
const COMPRESSIBLE_EXTS = new Set(['.html', '.js', '.css', '.json', '.svg', '.m3u', '.m3u8']);
const MAX_CACHED_FILE_BYTES = 2 * 1024 * 1024;
const staticCache = new Map();

function isPathWithin(baseDir, targetPath) {
  const resolvedBase = path.resolve(baseDir);
  const resolvedTarget = path.resolve(targetPath);
  return resolvedTarget === resolvedBase || resolvedTarget.startsWith(resolvedBase + path.sep);
}

async function getCachedAsset(filePath) {
  let stat;
  try {
    stat = await fsp.stat(filePath);
    if (!stat.isFile()) return null;
  } catch {
    staticCache.delete(filePath);
    return null;
  }

  const cached = staticCache.get(filePath);
  if (cached && cached.mtimeMs === stat.mtimeMs && cached.size === stat.size) {
    return cached;
  }

  const buffer = await fsp.readFile(filePath);
  const ext = path.extname(filePath).toLowerCase();
  const contentType = MIME_TYPES[ext] || 'application/octet-stream';
  const etag = `"${stat.size.toString(16)}-${Math.floor(stat.mtimeMs).toString(16)}"`;
  const gzipBuffer = (COMPRESSIBLE_EXTS.has(ext) && buffer.length > 256)
    ? await gzipAsync(buffer, { level: 6 })
    : null;

  const entry = {
    buffer,
    gzipBuffer,
    mtimeMs: stat.mtimeMs,
    size: stat.size,
    etag,
    contentType,
    isHtmlOrCode: ext === '.html' || ext === '.js' || ext === '.css'
  };

  if (buffer.length <= MAX_CACHED_FILE_BYTES) {
    if (staticCache.size > 200) staticCache.clear();
    staticCache.set(filePath, entry);
  }
  return entry;
}

function sendAssetResponse(req, res, asset) {
  const headers = {
    'Content-Type': asset.contentType,
    'ETag': asset.etag,
    'Cache-Control': asset.isHtmlOrCode ? 'no-cache' : 'public, max-age=3600',
    'Vary': 'Accept-Encoding'
  };

  const ifNoneMatch = req.headers['if-none-match'];
  if (ifNoneMatch && ifNoneMatch === asset.etag) {
    res.writeHead(304, headers);
    res.end();
    return;
  }

  const acceptEncoding = String(req.headers['accept-encoding'] || '');
  const useGzip = Boolean(asset.gzipBuffer) && /\bgzip\b/i.test(acceptEncoding);
  const payload = useGzip ? asset.gzipBuffer : asset.buffer;

  if (useGzip) {
    headers['Content-Encoding'] = 'gzip';
  }
  headers['Content-Length'] = payload.length;

  res.writeHead(200, headers);
  res.end(req.method === 'HEAD' ? undefined : payload);
}

/**
 * Handles static file delivery strictly for whitelisted public Web and logo assets.
 */
export async function handleStaticRoute(req, res, pathname) {
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    return false;
  }

  // 1. Serve Main Web Application UI
  if (pathname === '/' || pathname === '/index.html' || pathname === '/web' || pathname === '/web/') {
    const indexPath = path.join(WEB_DIR, 'index.html');
    const asset = await getCachedAsset(indexPath);
    if (asset) {
      sendAssetResponse(req, res, asset);
      return true;
    }
  }

  // 2. Favicon shortcut
  if (pathname === '/favicon.ico') {
    const iconPath = path.join(LOGOS_DIR, 'StreamMesh_Icon.ico');
    const asset = await getCachedAsset(iconPath);
    if (asset) {
      sendAssetResponse(req, res, asset);
      return true;
    }
  }

  // 3. Whitelisted static files only under /Web/ or /logos/
  let cleanRelPath;
  try {
    cleanRelPath = decodeURIComponent(pathname).replace(/^\/+/, '');
  } catch {
    return false;
  }

  const candidatePath = path.resolve(ROOT_DIR, cleanRelPath);
  const isAllowed = ALLOWED_DIRS.some((dir) => isPathWithin(dir, candidatePath));
  if (!isAllowed) {
    return false;
  }

  const asset = await getCachedAsset(candidatePath);
  if (asset) {
    sendAssetResponse(req, res, asset);
    return true;
  }

  return false;
}
