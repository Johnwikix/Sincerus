// Kuwo public catalog calls only. Keep these independent of the LX playback resolver.
const searchUrl = "https://www.kuwo.cn/search/searchMusicBykeyWord";
const detailsUrl = "https://wapi.kuwo.cn/api/www/";

export async function api(ctx, url, timeoutMs = 7000) {
  const result = await ctx.http.request({
    method: "GET", url, timeoutMs, followRedirects: false,
    headers: { "User-Agent": "Sincerus-LX/1.0 (https://github.com/Johnwikix/Sincerus)", Accept: "application/json" }
  });
  if (!result.ok) ctx.fail("RequestFailed", "Kuwo HTTP " + result.status);
  let data;
  try { data = JSON.parse(result.text); }
  catch { ctx.fail("RequestFailed", "Invalid Kuwo JSON"); }
  if (!data || data.success === false) ctx.fail("RequestFailed");
  return data;
}

function numberId(value) {
  const id = String(value || "").replace(/^MUSIC_/, "");
  return /^[1-9]\d{0,15}$/.test(id) ? id : "";
}

function text(value) {
  return String(value || "").replace(/<[^>]*>/g, "").replace(/&quot;/g, '"')
    .replace(/&#39;|&apos;/g, "'").replace(/&amp;/g, "&").replace(/&nbsp;/g, " ").trim();
}

function cover(path, artist = false) {
  if (typeof path !== "string") return "";
  if (/^https?:\/\/[a-z0-9-]+\.kuwo\.cn\//i.test(path)) return path.replace(/^http:/i, "https:");
  if (!/^\d+\/[a-zA-Z0-9_./-]+$/.test(path) || path.includes("..")) return "";
  return "https://img1.kuwo.cn/star/" + (artist ? "starheads/" : "albumcover/") + path;
}

function track(t) {
  const id = numberId(t.musicrid || t.MUSICRID || t.rid || t.id);
  const title = text(t.name || t.SONGNAME || t.songname || t.NAME);
  if (!id || !title || String(t.ONLINE ?? t.online) === "0") return null;
  const artist = text(t.artist || t.ARTIST);
  return {
    id: "kw:" + id, kind: "track", title, artist, subtitle: artist,
    album: text(t.album || t.ALBUM || t.falbum || t.FALBUM),
    albumId: numberId(t.albumid || t.ALBUMID || t.albumId),
    durationMs: Math.round((Number(t.duration || t.DURATION) || 0) * 1000),
    coverId: cover(t.pic || t.pic120 || t.web_albumpic_short || t.albumpic),
    isPlayable: true, qualities: ["128k", "320k"], codec: "mp3",
    extraMeta: JSON.stringify({ lx: { source: "kw", id } })
  };
}

function album(a) {
  const id = numberId(a.albumid || a.id || a.albumId);
  const title = text(a.album || a.name || a.title);
  if (!id || !title) return null;
  const artist = text(a.artist);
  return { id, kind: "album", title, artist, subtitle: artist, isPlayable: false,
    coverId: cover(a.pic || a.img || a.hts_img || a.artistpic) };
}

function artist(a) {
  const id = numberId(a.id || a.ARTISTID || a.artistid);
  const title = text(a.name || a.ARTIST || a.artist);
  return id && title ? { id, kind: "artist", title, isPlayable: false, coverId: cover(a.pic || a.PICPATH, true) } : null;
}

// Pin the upstream page size across "more" requests even when the host changes its limit.
export function pageOf(ctx, input) {
  if (!input.cursor) return { page: 0, size: Math.min(input.pageSize, 30) };
  const match = /^([1-9]\d{0,5}):([1-9]|[12]\d|30)$/.exec(input.cursor);
  if (!match) ctx.fail("InvalidAddress");
  return { page: Number(match[1]), size: Number(match[2]) };
}

function next(page, size, count, total) {
  return count && (Number.isFinite(total) ? page * size + count < total : count === size)
    ? (page + 1) + ":" + size : null;
}

export async function searchPage(ctx, kind, query, page, size) {
  const ft = kind === "track" ? "music" : kind;
  const data = await api(ctx, searchUrl + "?client=kt&ft=" + ft +
    "&cluster=0&strategy=2012&encoding=utf8&rformat=json&mobi=1&issubtitle=1" +
    "&pn=" + page + "&rn=" + size + "&all=" + encodeURIComponent(query));
  const rows = kind === "album" ? data.albumlist || data.abslist : data.abslist;
  const total = Number(data.TOTAL ?? data.total);
  if (!Array.isArray(rows)) {
    if (total === 0) return { items: [] };
    ctx.fail("RequestFailed", "Unknown Kuwo search response");
  }
  const convert = kind === "track" ? track : kind === "album" ? album : artist;
  return { items: rows.map(convert).filter(Boolean), nextCursor: next(page, size, rows.length, total) };
}

async function details(ctx, path) {
  // Public web endpoint uses a per-request correlation ID.
  const reqId = "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, c => {
    const n = Math.floor(Math.random() * 16);
    return (c === "x" ? n : (n & 3) | 8).toString(16);
  });
  const result = await api(ctx, detailsUrl + path + "&reqId=" + reqId + "&httpsStatus=1&plat=web_www&from=");
  if (!result.data) ctx.fail("ResourceMissing");
  return result.data;
}

export async function collection(ctx, input) {
  const id = numberId(input.collectionId);
  if (!id || !["artist", "album"].includes(input.kind)) ctx.fail("ResourceMissing");
  const { page, size } = pageOf(ctx, input);
  const paging = "&pn=" + (page + 1) + "&rn=" + size;
  let meta, rows, total;
  if (input.kind === "artist") {
    const info = await details(ctx, "artist/artistInfo?artistId=" + id);
    meta = artist(info.artistList?.[0] || {});
    if (meta?.id !== id) ctx.fail("ResourceMissing");
    const data = await details(ctx, "artist/artistMusic?artistid=" + id + paging);
    rows = data.list;
    total = Number(data.total);
  } else {
    const data = await details(ctx, "album/albumInfo?albumId=" + id + paging);
    meta = album({ ...data, albumid: data.albumid || data.albumId || data.id || id });
    if (meta?.id !== id) ctx.fail("ResourceMissing");
    rows = data.musicList;
    total = Number(data.total);
  }
  if (!Array.isArray(rows)) ctx.fail("RequestFailed", "Unknown Kuwo collection response");
  return { meta, tracks: rows.map(track).filter(Boolean), nextCursor: next(page, size, rows.length, total) };
}

export async function lookup(ctx, trackId) {
  const match = /^kw:([1-9]\d{0,15})$/.exec(trackId);
  if (!match) return null;
  const item = track(await details(ctx, "music/musicInfo?mid=" + match[1]));
  return item?.id === trackId ? item : null;
}
