import { register } from "./jiexiang.js";
import { api, lookup, pageOf, searchPage, collection, browsePage } from "./kuwo.js";

function initialize(ctx) {
  let handler;
  let source;
  register({
    EVENT_NAMES: { inited: "inited", request: "request" },
    on(event, callback) {
      if (event === "request") handler = callback;
    },
    send(event, info) {
      if (event === "inited" && info.status) source = info.sources.kw;
    },
    request(url, options, callback) {
      if (!url.startsWith("https://nmobi.kuwo.cn/mobi.s?")) ctx.fail("InvalidAddress");
      api(ctx, url, options.timeout).then(body => callback(null, { body }), error => callback(error));
    }
  });
  if (!source?.actions.includes("musicUrl") || !handler) ctx.fail("PluginInvalid");
  return handler;
}

export async function probe(ctx) {
  initialize(ctx);
  // Check live catalog reachability without resolving any audio.
  await searchPage(ctx, "track", "音乐", 0, 1);
  return { ok: true };
}

export async function browse(ctx, input) {
  return browsePage(ctx, input);
}

export async function search(ctx, input) {
  const q = input.query.trim();
  if (!q || !["track", "album", "artist", "playlist"].includes(input.kind)) return { items: [] };
  const { page, size } = pageOf(ctx, input);
  return searchPage(ctx, input.kind, q, page, size);
}

export async function suggest(ctx, input) {
  const q = input.query.trim();
  if (!q) return { items: [] };
  const kind = ["artist", "album", "playlist"].includes(input.kind) ? input.kind : "track";
  const result = await searchPage(ctx, kind, q, 0, Math.min(30, input.limit * 2));
  const words = new Set();
  for (const item of result.items) {
    // Kuwo's "all" query matches artist and album names as well as song titles.
    const terms = kind === "track" ? [item.title, item.artist, item.album] : [item.title];
    for (const text of terms) {
      if (text && text.toLowerCase().includes(q.toLowerCase())) words.add(text);
    }
  }
  return { items: [...words].slice(0, input.limit) };
}

export async function getCollection(ctx, input) {
  return collection(ctx, input);
}

export async function getTrack(ctx, input) {
  return lookup(ctx, input.trackId);
}

export async function resolveStream(ctx, input) {
  const match = /^kw:([1-9]\d{0,15})$/.exec(input.trackId);
  if (!match) ctx.fail("InvalidAddress");
  const type = input.preferredQuality === "320k" ? "320k" : "128k";
  const musicInfo = { source: "kw", songmid: match[1], id: match[1], rid: match[1] };
  const handler = initialize(ctx);
  let offer;
  try {
    offer = await handler({ action: "musicUrl", source: "kw", info: { musicInfo, type } });
  } catch (error) {
    if (error?.code === "Cancelled") throw error;
    ctx.log.warn("playback.request_failed transport");
    ctx.fail("PlaybackRequestFailed");
  }
  const data = offer?.data;
  if (offer?.code !== 200 || !data || typeof data !== "object" ||
      (data.rid != null && String(data.rid) !== match[1])) {
    ctx.log.warn("playback.request_failed response");
    ctx.fail("PlaybackRequestFailed");
  }
  const raw = data.url || data.surl;
  const trial = [true, 1, "1"].includes(data.isTrial);
  const missing = ("url" in data || "surl" in data) &&
    [data.url, data.surl].every(value => value == null || value === "");
  if (trial || missing) {
    ctx.log.info(trial ? "playback.track_unavailable trial" : "playback.track_unavailable unavailable");
    ctx.fail("TrackUnavailable");
  }
  if (typeof raw !== "string") {
    ctx.log.warn("playback.request_failed malformed");
    ctx.fail("PlaybackRequestFailed");
  }
  if (!/^https?:\/\/[a-z0-9-]+\.(?:kwcdn\.)?kuwo\.cn\/[^\s\\]+$/i.test(raw)) {
    ctx.log.warn("playback.rejected_address");
    ctx.fail("PluginHostBlocked");
  }
  ctx.log.debug("playback.ready " + type);
  // JieXiang normalizes Kuwo media links to HTTPS. The host also checks every redirect.
  return {
    url: raw.replace(/^http:/i, "https:"), quality: type, extension: "mp3",
    canSeek: true, followRedirects: true, expiresInSeconds: 60
  };
}
