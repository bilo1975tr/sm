// StreamMesh Channel Normalizer (Aligned with C# MediaServer & Node.js API)

function normalizeCategory(rawCat, group, sourceType) {
    const cat = String(rawCat || '').trim();
    const low = cat.toLowerCase();
    const gLow = String(group || '').toLowerCase();

    if (low === 'tv' || low === 'canlı tv' || low === 'canli tv' || low === 'live') return 'TV';
    if (low === 'film' || low === 'filmler' || low === 'movie' || low === 'movies') return 'Filmler';
    if (low === 'dizi' || low === 'diziler' || low === 'series') return 'Diziler';
    if (low === 'radyo' || low === 'radio' || gLow.includes('radyo')) return 'Radyo';
    if (low === 'kamera' || low === 'webcam' || low === 'camera' || gLow.includes('kamera')) return 'Kamera';

    if (String(sourceType || '').toUpperCase() === 'RADIO') return 'Radyo';
    if (gLow.includes('film') || gLow.includes('sinema')) return 'Filmler';
    if (gLow.includes('dizi') || gLow.includes('series')) return 'Diziler';
    return 'TV';
}

function stripPipeHeaders(rawUrl) {
    const str = String(rawUrl || '').trim();
    const idx = str.indexOf('|');
    return idx === -1 ? str : str.slice(0, idx).trim();
}

function parseSeriesFallback(name, epg, group, category) {
    if (category !== 'Diziler') return { seasonNumber: 0, episodeNumber: 0, seriesBaseName: '' };
    const epgMatch = String(epg || '').match(/(\d+)\.\s*Sezon\s*(\d+)\.\s*Bölüm/i);
    const nameMatch = String(name || '').match(/^(.*?)\s*(?:-\s*)?(?:S(\d+)E(\d+)|(\d+)\.\s*Sezon\s*(\d+)\.\s*Bölüm|\(.*?(\d+)\.\s*Bölüm\)|Bölüm\s*(\d+))/i);
    const seasonNumber = Number(epgMatch?.[1] || nameMatch?.[2] || nameMatch?.[4] || 0);
    const episodeNumber = Number(epgMatch?.[2] || nameMatch?.[3] || nameMatch?.[5] || nameMatch?.[6] || nameMatch?.[7] || 0);
    const base = String(nameMatch?.[1] || group || name || '').trim().replace(/\s*[-–|]+$/, '');
    return { seasonNumber, episodeNumber, seriesBaseName: base || name };
}

export function normalizeChannel(raw) {
    const id = String(raw.id ?? raw.Id ?? '').trim();
    const name = String(raw.name ?? raw.Name ?? 'İsimsiz Yayın').trim();
    const group = String(raw.group ?? raw.groupTitle ?? raw.GroupTitle ?? 'Genel').trim();
    const sourceType = String(raw.sourceType ?? raw.SourceType ?? 'DIRECT').toUpperCase();
    const category = normalizeCategory(raw.category ?? raw.Category, group, sourceType);
    const rawUrl = String(raw.url ?? raw.Url ?? '');
    const cleanUrl = stripPipeHeaders(rawUrl);
    const epg = String(raw.epg ?? raw.currentEpgTitle ?? raw.CurrentEpgTitle ?? '').trim();
    const epgTime = String(raw.epgTime ?? raw.currentEpgTime ?? raw.CurrentEpgTime ?? '').trim();
    const nextEpg = String(raw.nextEpg ?? raw.NextEpg ?? '').trim();

    const parsedSeries = parseSeriesFallback(name, epg, group, category);
    const seasonNumber = Number(raw.seasonNumber ?? raw.SeasonNumber ?? parsedSeries.seasonNumber) || 0;
    const episodeNumber = Number(raw.episodeNumber ?? raw.EpisodeNumber ?? parsedSeries.episodeNumber) || 0;
    const seriesBaseName = String(raw.seriesBaseName ?? raw.SeriesBaseName ?? parsedSeries.seriesBaseName ?? '').trim();

    const sourcesCount = Math.max(1, Number(raw.sourcesCount ?? raw.SourcesCount ?? 1) || 1);
    const sourceLabels = Array.isArray(raw.sourceLabels ?? raw.SourceLabels)
        ? (raw.sourceLabels ?? raw.SourceLabels)
        : Array.from({ length: sourcesCount }, (_, i) => `Kaynak ${i + 1}`);

    const isLive = typeof raw.isLive === 'boolean'
        ? raw.isLive
        : (category === 'TV' || category === 'Radyo' || category === 'Kamera');

    return {
        id,
        name,
        group,
        category,
        language: String(raw.language ?? raw.Language ?? '').trim(),
        sourceType,
        routerType: String(raw.routerType ?? raw.RouterType ?? sourceType).toUpperCase(),
        isStreamMeshRequired: Boolean(raw.isStreamMeshRequired ?? raw.IsStreamMeshRequired ?? false),
        hasCustomHeaders: Boolean(raw.hasCustomHeaders ?? raw.HasCustomHeaders ?? rawUrl.includes('|')),
        quality: String(raw.quality ?? raw.Quality ?? '').trim(),
        logo: String(raw.logo ?? raw.logoUrl ?? raw.LogoUrl ?? '').trim(),
        backdropUrl: String(raw.backdropUrl ?? raw.BackdropUrl ?? '').trim(),
        url: cleanUrl,
        streamUrl: String(raw.streamUrl ?? raw.StreamUrl ?? `/stream/${encodeURIComponent(id)}`),
        epg,
        epgTime,
        nextEpg,
        overview: String(raw.overview ?? raw.Overview ?? raw.desc ?? raw.Desc ?? '').trim(),
        imdbRating: String(raw.imdbRating ?? raw.ImdbRating ?? '').trim(),
        releaseYear: String(raw.releaseYear ?? raw.ReleaseYear ?? '').trim(),
        cast: String(raw.cast ?? raw.Cast ?? '').trim(),
        isFavorite: Boolean(raw.isFavorite ?? raw.IsFavorite ?? false),
        isLocked: Boolean(raw.isLocked ?? raw.IsLocked ?? false),
        isVerified: Boolean(raw.isVerified ?? raw.IsVerified ?? false),
        lastPositionMs: Math.max(0, Number(raw.lastPositionMs ?? raw.LastPositionMs ?? 0) || 0),
        personalWatchCount: Math.max(0, Number(raw.personalWatchCount ?? raw.PersonalWatchCount ?? 0) || 0),
        sourcesCount,
        sourceLabels,
        seasonNumber,
        episodeNumber,
        seriesBaseName,
        isLive
    };
}
