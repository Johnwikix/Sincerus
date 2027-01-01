// Public catalog calls only. Keep metadata independent of the LX playback resolver.
const searchUrl = "https://www.kuwo.cn/search/searchMusicBykeyWord";
const detailsUrl = "https://wapi.kuwo.cn/api/www/";

export async function api(ctx, url, timeoutMs = 7000) {
  const result = await ctx.http.request({
    method: "GET", url, timeoutMs, followRedirects: false,
    headers: { "User-Agent": "Sincerus-LX/2.1 (https://github.com/Johnwikix/Sincerus)", Accept: "application/json" }
  });
  if (!result.ok) ctx.fail("ConnectionFailed");
  let data;
  try { data = JSON.parse(result.text); }
  catch { ctx.fail("InvalidDirectoryResponse"); }
  if (!data || data.success === false) ctx.fail("InvalidDirectoryResponse");
  return data;
}

function numberId(value) {
  if (typeof value === "number" && Number.isSafeInteger(value) && value > 0) return String(value);
  return typeof value === "string" && /^[1-9]\d{0,15}$/.test(value) ? value : "";
}

function count(value) {
  if (typeof value !== "number" && !(typeof value === "string" && /^\d+$/.test(value))) return undefined;
  const n = Number(value);
  return Number.isInteger(n) && n >= 0 && n <= 2147483647 ? n : undefined;
}

function positiveInt(value, max) {
  const n = count(value);
  return n != null && n >= 1 && n <= max ? n : undefined;
}

function yearOf(value) {
  if (typeof value === "number" && Number.isInteger(value) && value >= 1000 && value <= 2999) return value;
  if (typeof value !== "string") return undefined;
  const match = /^\s*(\d{4})(?:[-/.]|$)/.exec(value);
  if (!match) return undefined;
  const n = Number(match[1]);
  return n >= 1000 && n <= 2999 ? n : undefined;
}

function text(value, limit = 512) {
  if (typeof value !== "string") return "";
  return value.replace(/<br\s*\/?>/gi, " ").replace(/<[^<>]*>/g, "").replace(/&quot;/g, '"')
    .replace(/&#39;|&apos;/g, "'").replace(/&amp;/g, "&").replace(/&nbsp;/g, " ")
    .replace(/[\x00-\x20\x7f-\x9f]+/g, " ").trim().slice(0, limit);
}

function label(ctx, zh, traditional, en) {
  if (!/^zh(?:[-_]|$)/i.test(ctx.locale)) return en;
  return /^zh[-_](?:TW|HK|MO|Hant)(?:[-_]|$)/i.test(ctx.locale) ? traditional : zh;
}

function trackCount(ctx, n) {
  return n ? label(ctx, n + " 首作品", n + " 首作品", n === 1 ? "1 track" : n + " tracks") : "";
}

function cover(path, artist = false) {
  if (typeof path !== "string" || path.length > 2048 || path.includes("..")) return "";
  if (/^https?:\/\/[a-z0-9-]+\.(?:kwcdn\.)?kuwo\.cn\/[a-z0-9_.%/+=~-]+$/i.test(path))
    return path.replace(/^http:/i, "https:");
  if (!/^\d+\/[a-zA-Z0-9_./-]+$/.test(path)) return "";
  const folder = artist ? "starheads/" : "albumcover/";
  return "https://img1.kuwo.cn/star/" + folder + (artist ? path : path.replace(/^120\//, "500/"));
}

function enabled(value) {
  return value === true || value === 1 || value === "1";
}

function hasVip(t) {
  const pay = t.payInfo;
  // Some free-to-listen tracks also list VIP as a fee type. Search omits
  // isListenFee, but explicitly marks songs restricted to a preview.
  return enabled(pay?.feeType?.vip) && !enabled(pay.limitfree) &&
    enabled(t.isListenFee ?? pay.listen_fragment);
}

function track(t, defaults) {
  const raw = t?.musicrid || t?.MUSICRID || t?.rid || t?.id;
  const id = numberId(typeof raw === "string" ? raw.replace(/^MUSIC_/, "") : raw);
  const title = text(t?.name || t?.SONGNAME || t?.songname || t?.NAME);
  const online = t?.ONLINE ?? t?.online;
  if (!id || !title || online === false || online === 0 || online === "0") return null;
  const artist = text(t.artist || t.ARTIST);
  const seconds = count(t.duration ?? t.DURATION) || 0;
  const albumArtist = text(t.albumArtist || defaults?.albumArtist);
  const trackNumber = positiveInt(t.track ?? t.TRACK, 9999);
  const year = yearOf(t.releaseDate || t.releasedate || t.DATE) ?? defaults?.year;
  const item = {
    id: "kw:" + id, kind: "track", title, artist, subtitle: artist,
    album: text(t.album || t.ALBUM || t.falbum || t.FALBUM),
    albumId: numberId(t.albumid || t.ALBUMID || t.albumId),
    durationMs: seconds * 1000,
    coverId: cover(t.pic) || cover(t.albumpic) || cover(t.web_albumpic_short) || cover(t.pic120),
    badges: hasVip(t) ? ["VIP"] : undefined,
    isPlayable: true, qualities: ["128k", "320k"], codec: "mp3",
    extraMeta: JSON.stringify({ lx: { source: "kw", id } })
  };
  if (albumArtist) item.albumArtist = albumArtist;
  if (trackNumber) item.trackNumber = trackNumber;
  if (year) item.year = year;
  return item;
}

function album(a) {
  const id = numberId(a?.albumid || a?.id || a?.albumId);
  const title = text(a?.album || a?.name || a?.title);
  if (!id || !title) return null;
  const artist = text(a.artist);
  const year = yearOf(a.releaseDate);
  const item = {
    id, kind: "album", title, artist, subtitle: artist, isPlayable: false,
    trackCount: count(a.total ?? a.musiccnt) || 0,
    coverId: cover(a.hts_img) || cover(a.pic) || cover(a.img)
  };
  if (year) item.year = year;
  return item;
}

function release(a) {
  const item = album(a);
  if (item) item.subtitle = [text(a.releaseDate), text(a.lang)].filter(Boolean).join(" · ") || item.artist;
  return item;
}

function artist(ctx, a) {
  const id = numberId(a?.id || a?.ARTISTID || a?.artistid);
  const title = text(a?.name || a?.ARTIST || a?.artist);
  if (!id || !title) return null;
  const n = count(a.musicNum ?? a.SONGNUM) || 0;
  return {
    id, kind: "artist", title, subtitle: trackCount(ctx, n), trackCount: n, isPlayable: false,
    coverId: cover(a.pic300, true) || cover(a.hts_PICPATH, true) || cover(a.pic, true) || cover(a.PICPATH, true)
  };
}

function playlist(p) {
  const id = numberId(p?.playlistid || p?.id);
  const title = text(p?.name);
  if (!id || !title) return null;
  return {
    id, kind: "playlist", title, isPlayable: false,
    subtitle: text(p.userName || p.uname || p.nickname),
    coverId: cover(p.img500) || cover(p.img300) || cover(p.hts_pic) || cover(p.img) || cover(p.pic),
    trackCount: count(p.total ?? p.songnum) || 0
  };
}

// Pin the upstream page size across "more" requests even when the host changes its limit.
export function pageOf(ctx, input) {
  if (input.cursor == null) return { page: 0, size: Math.min(count(input.pageSize) || 30, 30) };
  const match = typeof input.cursor === "string" && /^([1-9]\d{0,5}):([1-9]|[12]\d|30)$/.exec(input.cursor);
  if (!match) ctx.fail("InvalidAddress");
  return { page: Number(match[1]), size: Number(match[2]) };
}

function result(ctx, rows, convert, page, size, rawTotal) {
  const totalHint = count(rawTotal);
  if (!Array.isArray(rows)) {
    if (rows == null && totalHint === 0) return { items: [], totalHint };
    ctx.fail("InvalidDirectoryResponse");
  }
  // A malformed or offline row still occupies its position in the upstream page.
  const batch = rows.slice(0, size);
  const more = totalHint == null ? batch.length === size : page * size + batch.length < totalHint;
  return {
    items: batch.map(convert).filter(Boolean), totalHint,
    nextCursor: batch.length && more && page < 999999 ? (page + 1) + ":" + size : undefined
  };
}

export async function searchPage(ctx, kind, query, page, size) {
  const ft = kind === "track" ? "music" : kind;
  const data = await api(ctx, searchUrl + "?client=kt&ft=" + ft +
    "&cluster=0&strategy=2012&encoding=utf8&rformat=json&mobi=1&issubtitle=1" +
    "&pn=" + page + "&rn=" + size + "&all=" + encodeURIComponent(query));
  const rows = kind === "album" ? data.albumlist || data.abslist : data.abslist;
  const convert = kind === "artist" ? row => artist(ctx, row) : { track: row => track(row), album, playlist }[kind];
  return result(ctx, rows, convert, page, size, data.TOTAL ?? data.total);
}

async function details(ctx, path) {
  // Public web endpoint uses a per-request correlation ID.
  const reqId = "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, c => {
    const n = Math.floor(Math.random() * 16);
    return (c === "x" ? n : (n & 3) | 8).toString(16);
  });
  const response = await api(ctx, detailsUrl + path + "&reqId=" + reqId + "&httpsStatus=1&plat=web_www&from=");
  if (!response.data) ctx.fail("ResourceMissing");
  return response.data;
}

// Stable IDs keep the layout, navigation and paging independent of the displayed titles.
const shelves = [
  { id: "mixes", node: "hot-playlists", title: ["热门歌单", "熱門歌單", "Popular playlists"], size: 8 },
  { id: "fresh", node: "new-songs", title: ["酷我新歌榜", "酷我新歌榜", "Kuwo new songs"], size: 6, kind: "track" },
  { id: "voices", node: "top-artists", title: ["人气歌手", "人氣歌手", "Popular artists"], size: 10 },
  { id: "charts", node: "charts", title: ["排行榜", "排行榜", "Charts"], size: 8 },
  { id: "cinema", node: "soundtracks", title: ["银幕原声", "銀幕原聲", "Movie soundtracks"], size: 8, kind: "album", query: "电影原声" },
  { id: "quiet", node: "nature-sounds", title: ["听见自然", "聽見自然", "Nature sounds"], size: 4, kind: "track", query: "白噪音" }
];

function paging(page, size) {
  return "&pn=" + (page + 1) + "&rn=" + size;
}

async function chartPage(ctx, id, page, size) {
  const data = await details(ctx, "bang/bang/musicList?bangId=" + id + paging(page, size));
  return result(ctx, data.musicList, row => track(row), page, size, data.num);
}

async function charts(ctx, page, size) {
  // The menu is a grouped snapshot. The music list needs sourceid, not the menu row id.
  const groups = await details(ctx, "bang/bang/bangMenu?bangId=0");
  if (!Array.isArray(groups)) ctx.fail("InvalidDirectoryResponse");
  const seen = new Set();
  const rows = [];
  for (const group of groups) {
    if (!Array.isArray(group?.list)) continue;
    for (const row of group.list) {
      const id = numberId(row?.sourceid);
      const title = text(row?.name);
      if (!id || !title || seen.has(id)) continue;
      seen.add(id);
      rows.push({ id: "chart:" + id, kind: "node", title, subtitle: text(group.name),
        coverId: cover(row.pic), isPlayable: false });
    }
  }
  return result(ctx, rows.slice(page * size, (page + 1) * size), item => item, page, size, rows.length);
}

async function shelfPage(ctx, shelf, page, size) {
  if (shelf.query) return searchPage(ctx, shelf.kind, shelf.query, page, size);
  if (shelf.id === "fresh") return chartPage(ctx, "17", page, size);
  if (shelf.id === "charts") return charts(ctx, page, size);
  const isArtist = shelf.id === "voices";
  const path = isArtist ? "artist/artistInfo?category=0&prefix=" : "classify/playlist/getRcmPlayList?order=hot";
  const data = await details(ctx, path + paging(page, size));
  return isArtist ? result(ctx, data.artistList, row => artist(ctx, row), page, size, data.total)
    : result(ctx, data.data, playlist, page, size, data.total);
}

export async function browsePage(ctx, input) {
  if (input.nodeId != null) {
    const { page, size } = pageOf(ctx, input);
    const route = /^(chart|releases):([1-9]\d{0,15})$/.exec(input.nodeId);
    if (route) {
      if (route[1] === "chart") return chartPage(ctx, route[2], page, size);
      const data = await details(ctx, "artist/artistAlbum?artistid=" + route[2] + paging(page, size));
      return { title: label(ctx, "专辑", "專輯", "Albums"), ...result(ctx, data.albumList, release, page, size, data.total) };
    }
    const shelf = shelves.find(s => s.node === input.nodeId);
    if (!shelf) ctx.fail("ResourceMissing");
    return { title: label(ctx, ...shelf.title), ...await shelfPage(ctx, shelf, page, size) };
  }

  // One concurrent request per section. Keep healthy sections when one endpoint fails.
  const results = await Promise.allSettled(shelves.map(s => shelfPage(ctx, s, 0, s.size)));
  const sections = [];
  for (const [i, result] of results.entries()) {
    const shelf = shelves[i];
    if (result.status === "rejected") {
      ctx.log?.warn?.("kuwo.shelf." + shelf.id + ".failed");
      continue;
    }
    if (!result.value.items.length) continue;
    sections.push({
      id: shelf.id, title: label(ctx, ...shelf.title), style: shelf.kind === "track" ? "list" : "shelf",
      items: result.value.items, moreNodeId: result.value.nextCursor ? shelf.node : undefined
    });
  }
  const failure = results.find(r => r.status === "rejected");
  if (!sections.length && failure) throw failure.reason;
  return { title: label(ctx, "酷我音乐", "酷我音樂", "Kuwo Music"), sections };
}

function artistDetails(ctx, raw, id) {
  const albums = count(raw.albumNum);
  const albumCount = albums == null ? "" : label(ctx, albums + " 张专辑", albums + " 張專輯",
    albums === 1 ? "1 album" : albums + " albums");
  return {
    description: text(raw.info, 4096),
    facts: [text(raw.country), albumCount].filter(Boolean).join(" · "),
    albumsNode: albums === 0 ? "" : "releases:" + id
  };
}

function albumDetails(ctx, raw, meta) {
  // Kuwo gives one artist ID even when several names are joined with '&'.
  const artistId = numberId(raw.artistid || raw.artistId);
  const artistName = artistId ? meta.artist.split("&")[0].trim() : "";
  if (artistName) meta.subtitle = meta.artist.split("&").map(name => name.trim()).join(" / ");
  const n = meta.trackCount;
  const tracks = n ? label(ctx, n + " 首", n + " 首", n === 1 ? "1 track" : n + " tracks") : "";
  return {
    description: text(raw.albuminfo, 4096), artistId, artistName,
    facts: [text(raw.releaseDate), text(raw.lang), text(raw.company), tracks].filter(Boolean).join(" · ")
  };
}

export async function collection(ctx, input) {
  const id = numberId(input.collectionId);
  if (!id || !["artist", "album", "playlist"].includes(input.kind)) ctx.fail("ResourceMissing");
  const { page, size } = pageOf(ctx, input);
  const params = paging(page, size);
  let meta, data, rows;
  if (input.kind === "artist") {
    // artistInfo is the whole directory. Only artist returns a single profile by ID.
    const [raw, songs] = await Promise.all([
      details(ctx, "artist/artist?artistid=" + id),
      details(ctx, "artist/artistMusic?artistid=" + id + params)
    ]);
    meta = artist(ctx, raw);
    if (meta?.id !== id) ctx.fail("ResourceMissing");
    meta.details = artistDetails(ctx, raw, id);
    data = songs;
    rows = data.list;
  } else if (input.kind === "playlist") {
    data = await details(ctx, "playlist/playListInfo?pid=" + id + params);
    meta = playlist(data);
    if (meta?.id !== id) ctx.fail("ResourceMissing");
    rows = data.musicList;
  } else {
    data = await details(ctx, "album/albumInfo?albumId=" + id + params);
    meta = album(data);
    if (meta?.id !== id) ctx.fail("ResourceMissing");
    meta.details = albumDetails(ctx, data, meta);
    rows = data.musicList;
  }
  const convert = input.kind === "album"
    ? row => track(row, { albumArtist: meta.artist, year: meta.year })
    : row => track(row);
  const { items, nextCursor } = result(ctx, rows, convert, page, size, data.total);
  return { meta, tracks: items, nextCursor };
}

export async function lookup(ctx, trackId) {
  const match = /^kw:([1-9]\d{0,15})$/.exec(trackId);
  if (!match) return null;
  const raw = await details(ctx, "music/musicInfo?mid=" + match[1]);
  const item = track(raw);
  if (item?.id !== trackId) return null;
  const id = numberId(raw.artistid || raw.artistId || raw.ARTISTID);
  const name = item.artist.split("&")[0].trim();
  if (id && name) item.artistLinks = [{ id, name }];
  return item;
}
