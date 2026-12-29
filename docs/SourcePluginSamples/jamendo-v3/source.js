// Jamendo v3.0 official Creative Commons on-demand music sample plugin for Sincerus.

const API_BASE = "https://api.jamendo.com/v3.0";

async function apiGet(ctx, endpoint, params) {
  const pairs = ["client_id={{secretUri:clientId}}", "format=json"];
  for (const [k, v] of Object.entries(params || {})) {
    if (v !== undefined && v !== null && String(v).length > 0) {
      pairs.push(`${encodeURIComponent(k)}=${encodeURIComponent(String(v))}`);
    }
  }
  const url = `${API_BASE}/${endpoint}/?${pairs.join("&")}`;
  const res = await ctx.http.request({ method: "GET", url, timeoutMs: 10000 });
  if (res.status === 401 || res.status === 403) ctx.fail("AuthenticationFailed");
  if (!res.ok) ctx.fail("RequestFailed", `HTTP ${res.status}`);
  const parsed = JSON.parse(res.text || "{}");
  if (parsed?.headers?.status && parsed.headers.status !== "success") {
    const code = Number(parsed.headers.code);
    if (code === 4 || code === 5) ctx.fail("AuthenticationFailed");
    ctx.fail("RequestFailed", parsed.headers.error_message || "Jamendo API error");
  }
  return parsed;
}

function mapTrack(t) {
  if (!t?.id) return null;
  return {
    id: String(t.id),
    kind: "track",
    title: t.name || String(t.id),
    subtitle: t.artist_name || "",
    artist: t.artist_name || "",
    album: t.album_name || "",
    albumId: t.album_id ? String(t.album_id) : "",
    durationMs: (Number(t.duration) || 0) * 1000,
    coverId: t.album_image || t.image || "",
    isPlayable: true,
    isLiveStream: false,
    qualities: ["128k", "320k", "flac"],
    codec: "mp3",
    extraMeta: JSON.stringify({ audio: t.audio || "", audiodownload: t.audiodownload || "" })
  };
}

function mapAlbum(a) {
  if (!a?.id) return null;
  return {
    id: String(a.id),
    kind: "album",
    title: a.name || String(a.id),
    subtitle: a.artist_name || "",
    artist: a.artist_name || "",
    coverId: a.image || "",
    isPlayable: false,
    isLiveStream: false
  };
}

function mapPlaylist(p) {
  if (!p?.id) return null;
  return {
    id: String(p.id),
    kind: "playlist",
    title: p.name || String(p.id),
    subtitle: p.user_name || "Jamendo Playlist",
    coverId: p.image || "",
    isPlayable: false,
    isLiveStream: false
  };
}

export async function authenticate(ctx) {
  if (!ctx.hasSecret("clientId")) ctx.fail("AuthenticationRequired");
  return { accountId: "jamendo-api", token: "" };
}

export async function probe(ctx) {
  await apiGet(ctx, "tracks", { limit: 1 });
  return { ok: true };
}

export async function browse(ctx, input) {
  const nodeId = (input?.nodeId || "").trim();
  const limit = Math.min(Math.max(Number(input?.pageSize) || 20, 5), 50);
  const offset = Number(input?.cursor) || 0;

  if (!nodeId) {
    const settled = await Promise.allSettled([
      apiGet(ctx, "tracks", { order: "popularity_week", limit: 12, audioformat: "mp32" }),
      apiGet(ctx, "albums", { order: "popularity_week", limit: 10 }),
      apiGet(ctx, "playlists", { order: "creationdate_desc", limit: 10 })
    ]);
    if (settled.every(r => r.status === "rejected")) {
      throw settled[0].reason;
    }

    const sections = [];
    if (settled[0].status === "fulfilled") {
      const popTracks = (settled[0].value.results || []).map(mapTrack).filter(Boolean);
      if (popTracks.length > 0) sections.push({ id: "popular-tracks", title: "Popular This Week", style: "shelf", items: popTracks, moreNodeId: "popular_tracks" });
    }
    if (settled[1].status === "fulfilled") {
      const popAlbums = (settled[1].value.results || []).map(mapAlbum).filter(Boolean);
      if (popAlbums.length > 0) sections.push({ id: "featured-albums", title: "Featured Albums", style: "shelf", items: popAlbums, moreNodeId: "featured_albums" });
    }
    if (settled[2].status === "fulfilled") {
      const popPlaylists = (settled[2].value.results || []).map(mapPlaylist).filter(Boolean);
      if (popPlaylists.length > 0) sections.push({ id: "latest-playlists", title: "Community Playlists", style: "shelf", items: popPlaylists });
    }

    return { title: "Jamendo", sections };
  }

  if (nodeId === "featured_albums") {
    const data = await apiGet(ctx, "albums", { order: "popularity_week", limit, offset });
    const items = (data.results || []).map(mapAlbum).filter(Boolean);
    return { title: "Featured Albums", items, nextCursor: items.length >= limit ? String(offset + items.length) : null };
  }

  const data = await apiGet(ctx, "tracks", { order: "popularity_week", limit, offset, audioformat: "mp32" });
  const items = (data.results || []).map(mapTrack).filter(Boolean);
  return { title: "Popular This Week", items, nextCursor: items.length >= limit ? String(offset + items.length) : null };
}

export async function search(ctx, input) {
  const query = (input?.query || "").trim();
  if (!query) return { items: [] };
  const kind = (input?.kind || "track").toLowerCase();
  const limit = Math.min(Math.max(Number(input?.pageSize) || 25, 5), 50);
  const offset = Number(input?.cursor) || 0;

  if (kind === "album") {
    const data = await apiGet(ctx, "albums", { namesearch: query, limit, offset });
    const items = (data.results || []).map(mapAlbum).filter(Boolean);
    return { items, nextCursor: items.length >= limit ? String(offset + items.length) : null };
  }
  if (kind === "playlist") {
    const data = await apiGet(ctx, "playlists", { namesearch: query, limit, offset });
    const items = (data.results || []).map(mapPlaylist).filter(Boolean);
    return { items, nextCursor: items.length >= limit ? String(offset + items.length) : null };
  }
  if (kind === "artist") {
    const data = await apiGet(ctx, "artists", { namesearch: query, limit, offset });
    const items = (data.results || []).map(a => ({
      id: String(a.id),
      kind: "artist",
      title: a.name || String(a.id),
      subtitle: "Artist",
      coverId: a.image || "",
      isPlayable: false
    }));
    return { items, nextCursor: items.length >= limit ? String(offset + items.length) : null };
  }

  const data = await apiGet(ctx, "tracks", { search: query, limit, offset, audioformat: "mp32" });
  const items = (data.results || []).map(mapTrack).filter(Boolean);
  return { items, nextCursor: items.length >= limit ? String(offset + items.length) : null };
}

export async function getCollection(ctx, input) {
  const kind = (input?.kind || "album").toLowerCase();
  const id = String(input?.collectionId || "");
  if (!id) ctx.fail("ResourceMissing");

  if (kind === "playlist") {
    const data = await apiGet(ctx, "playlists/tracks", { id, audioformat: "mp32", limit: 100 });
    const pl = (data.results || [])[0];
    if (!pl) ctx.fail("ResourceMissing");
    return {
      meta: mapPlaylist(pl),
      tracks: (pl.tracks || []).map(mapTrack).filter(Boolean),
      nextCursor: null
    };
  }
  if (kind === "artist") {
    const data = await apiGet(ctx, "artists/tracks", { id, audioformat: "mp32", limit: 100 });
    const artist = (data.results || [])[0];
    if (!artist) ctx.fail("ResourceMissing");
    return {
      meta: { id: String(artist.id), kind: "artist", title: artist.name || id, subtitle: "Artist", coverId: artist.image || "", isPlayable: false },
      tracks: (artist.tracks || []).map(t => mapTrack({ ...t, artist_name: artist.name })).filter(Boolean),
      nextCursor: null
    };
  }

  const data = await apiGet(ctx, "albums/tracks", { id, audioformat: "mp32", limit: 100 });
  const album = (data.results || [])[0];
  if (!album) ctx.fail("ResourceMissing");
  return {
    meta: mapAlbum(album),
    tracks: (album.tracks || []).map(t => mapTrack({ ...t, album_name: album.name, album_id: album.id, artist_name: album.artist_name, album_image: album.image })).filter(Boolean),
    nextCursor: null
  };
}

export async function getTrack(ctx, input) {
  const data = await apiGet(ctx, "tracks", { id: input.trackId, audioformat: "mp32" });
  const t = (data.results || [])[0];
  return t ? mapTrack(t) : null;
}

export async function resolveStream(ctx, input) {
  const quality = (input?.preferredQuality || "320k").toLowerCase();
  const format = quality === "flac" || quality === "flac24bit" ? "flac" : quality === "128k" ? "mp31" : "mp32";
  const data = await apiGet(ctx, "tracks", { id: input.trackId, audioformat: format });
  const t = (data.results || [])[0];
  if (!t || !t.audio) ctx.fail("ResourceMissing");

  return {
    url: t.audio,
    method: "GET",
    canSeek: true,
    extension: format === "flac" ? "flac" : "mp3",
    quality: format === "flac" ? "flac" : format === "mp31" ? "128k" : "320k",
    expiresInSeconds: 1800,
    followRedirects: true
  };
}
