// Internet Archive's index describes items. Individual files are listed by the Metadata API.
const root = "https://archive.org";
const allowedLicense = /^https?:\/\/creativecommons\.org\/publicdomain\/(?:mark|zero)\/1\.0\/?$/i;
const identifier = /^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,99}$/;
const filter = 'mediatype:audio AND licenseurl:*publicdomain* AND format:("VBR MP3" OR "MP3" OR "128Kbps MP3")';
const batch = 4; // Bound metadata fan-out per page even for very large result sets.

async function get(ctx, path) {
  const res = await ctx.http.request({
    method: "GET", url: root + path, timeoutMs: 8000,
    headers: { "User-Agent": "Sincerus-ArchiveAudio/1.0 (https://github.com/Johnwikix/Sincerus)" }
  });
  if (!res.ok) ctx.fail("RequestFailed", "Archive HTTP " + res.status);
  let value;
  try { value = JSON.parse(res.text); }
  catch { ctx.fail("RequestFailed", "Invalid Archive JSON"); }
  if (!value || value.error) ctx.fail("RequestFailed");
  return value;
}

function first(value) {
  return String((Array.isArray(value) ? value[0] : value) || "").trim();
}

function eligible(doc) {
  return doc && typeof doc.identifier === "string" && identifier.test(doc.identifier) &&
    typeof doc.licenseurl === "string" && allowedLicense.test(doc.licenseurl) &&
    first(doc.title) && !doc["access-restricted-item"] && !doc.is_dark;
}

function term(value) {
  return '"' + value.replace(/(["\\])/g, "\\$1") + '"';
}

async function find(ctx, condition, page, size, byCreator = false) {
  const path = "/advancedsearch.php?q=" + encodeURIComponent(filter + " AND (" + condition + ")") +
    "&fl[]=identifier&fl[]=title&fl[]=creator&fl[]=licenseurl&fl[]=access-restricted-item" +
    (byCreator ? "&sort[]=creatorsorter+asc" : "") +
    "&sort[]=identifier+asc&rows=" + size + "&page=" + page + "&output=json";
  const { response } = await get(ctx, path);
  if (!Array.isArray(response?.docs)) ctx.fail("RequestFailed");
  return {
    docs: response.docs.filter(eligible),
    next: response.docs.length && page * size < response.numFound ? String(page + 1) : null
  };
}

function album(doc) {
  const artist = first(doc.creator);
  return { kind: "album", id: doc.identifier, title: first(doc.title), subtitle: artist, artist, isPlayable: false };
}

function creator(name) {
  return { kind: "artist", id: name, title: name, isPlayable: false };
}

function files(data) {
  const result = [];
  const seen = new Set();
  for (const f of data.files) {
    if (f.private || !/^[a-f0-9]{40}$/i.test(f.sha1) || seen.has(f.sha1) ||
        !/\.mp3$/i.test(f.name) || /[\\/\u0000-\u001f]/.test(f.name)) continue;
    seen.add(f.sha1);
    result.push(f);
  }
  return result;
}

async function details(ctx, id) {
  if (!identifier.test(id)) ctx.fail("ResourceMissing");
  const data = await get(ctx, "/metadata/" + id);
  if (!eligible(data.metadata) || data.metadata.identifier !== id ||
      data.metadata.mediatype !== "audio" || data.is_dark || !Array.isArray(data.files)) return null;
  return { doc: data.metadata, audio: files(data) };
}

function track(doc, f) {
  const artist = first(f.artist) || first(doc.creator);
  const title = first(f.title) || first(doc.title);
  return {
    id: doc.identifier + ":" + f.sha1, kind: "track", title, artist, subtitle: artist,
    album: first(doc.title), albumId: doc.identifier, codec: "mp3",
    durationMs: Math.round((Number(f.length) || 0) * 1000), isPlayable: true,
    homepageUrl: root + "/details/" + doc.identifier
  };
}

function cursor(ctx, value) {
  if (!value) return [1, 0];
  if (!/^[1-9]\d{0,5}(:\d{1,6})?$/.test(value)) ctx.fail("InvalidAddress");
  const [page, offset = 0] = value.split(":").map(Number);
  return [page, offset];
}

function slice(items, page, offset, limit, next) {
  const end = offset + limit;
  return { items: items.slice(offset, end), nextCursor: end < items.length ? page + ":" + end : next };
}

async function recordings(ctx, condition, input) {
  const [page, offset] = cursor(ctx, input.cursor);
  const { docs, next } = await find(ctx, condition, page, batch);
  const exactCreator = input.kind === "artist" ? input.collectionId : null;
  const groups = await Promise.all(docs.filter(doc => !exactCreator ||
    [].concat(doc.creator).includes(exactCreator)).map(doc => details(ctx, doc.identifier)));
  const items = [];
  let skip = offset;
  for (const group of groups) {
    if (!group) continue;
    for (const f of group.audio) {
      if (skip > 0) {
        skip--;
        continue;
      }
      if (items.length === input.pageSize) return { items, nextCursor: page + ":" + (offset + items.length) };
      items.push(track(group.doc, f));
    }
  }
  return { items, nextCursor: next };
}

export async function probe(ctx) {
  await find(ctx, "creator:*", 1, 1);
  return { ok: true };
}

export async function suggest(ctx, input) {
  const q = input.query.trim();
  if (!q) return { items: [] };
  const words = q.match(/[\p{L}\p{N}]+/gu);
  if (!words) return { items: [] };
  const fields = input.kind === "artist" ? ["creator"] : input.kind === "album" ? ["title"] : ["title", "creator"];
  const condition = fields.map(field =>
    "(" + words.slice(0, 8).map(word => field + ":" + word + "*").join(" AND ") + ")"
  ).join(" OR ");
  const { docs } = await find(ctx, condition, 1, 24);
  const terms = new Set();
  for (const doc of docs) {
    for (const field of fields) {
      const s = first(doc[field]);
      if (s.toLowerCase().includes(q.toLowerCase())) terms.add(s);
    }
  }
  return { items: [...terms].slice(0, input.limit) };
}

export async function search(ctx, input) {
  const q = input.query.trim();
  if (!q) return { items: [] };
  const text = term(q);
  if (input.kind === "track") return recordings(ctx, "title:" + text + " OR creator:" + text, input);
  if (!["artist", "album"].includes(input.kind)) return { items: [] };
  const [page, offset] = cursor(ctx, input.cursor);
  const byArtist = input.kind === "artist";
  // Many items share a creator. Group a stable block of records before slicing the UI page.
  const { docs, next } = await find(ctx, (byArtist ? "creator:" : "title:") + text,
    page, byArtist ? 150 : input.pageSize, byArtist);
  if (!byArtist) return { items: docs.map(album), nextCursor: next };
  const names = new Set();
  for (const doc of docs) {
    for (const name of [].concat(doc.creator || [])) {
      if (typeof name === "string" && name.length <= 512 && name.toLowerCase().includes(q.toLowerCase())) names.add(name);
    }
  }
  const result = slice([...names], page, offset, input.pageSize, next);
  return { items: result.items.map(creator), nextCursor: result.nextCursor };
}

export async function getCollection(ctx, input) {
  const id = input.collectionId;
  if (input.kind === "artist") {
    const result = await recordings(ctx, "creator:" + term(id), input);
    return { meta: creator(id), tracks: result.items, nextCursor: result.nextCursor };
  }
  if (input.kind !== "album") ctx.fail("ResourceMissing");
  const group = await details(ctx, id);
  if (!group) ctx.fail("ResourceMissing");
  const [page, offset] = cursor(ctx, input.cursor);
  const result = slice(group.audio, page, offset, input.pageSize, null);
  return { meta: album(group.doc), tracks: result.items.map(f => track(group.doc, f)), nextCursor: result.nextCursor };
}

async function lookup(ctx, trackId) {
  const [id, hash, extra] = trackId.split(":");
  if (extra !== undefined || !/^[a-f0-9]{40}$/i.test(hash)) return null;
  const group = await details(ctx, id);
  const file = group?.audio.find(f => f.sha1 === hash);
  return file ? { doc: group.doc, file } : null;
}

export async function getTrack(ctx, input) {
  const item = await lookup(ctx, input.trackId);
  return item ? track(item.doc, item.file) : null;
}

export async function resolveStream(ctx, input) {
  const item = await lookup(ctx, input.trackId);
  if (!item) ctx.fail("ResourceMissing");
  return {
    url: root + "/download/" + item.doc.identifier + "/" + encodeURIComponent(item.file.name),
    extension: "mp3", followRedirects: true, canSeek: true, expiresInSeconds: 120
  };
}
