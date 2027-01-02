// Used only in packages explicitly created by Import-LxSource.ps1.
import { register } from "./reviewed.js";
import { tracks } from "./tracks.js";

const supported = ["kw", "kg", "tx", "wy", "mg"];

async function initialize(ctx) {
  let sources;
  let finish;
  const registration = new Promise(resolve => { finish = resolve; });
  let handler;
  let resolving = false;
  const events = Object.freeze({ inited: "inited", request: "request", updateAlert: "updateAlert" });

  function request(url, options, callback) {
    if (typeof options === "function") {
      callback = options;
      options = {};
    }
    if (typeof callback !== "function") throw new Error("Missing LX callback");
    // Never perform network I/O for an initialization or update check.
    if (!resolving) {
      Promise.resolve().then(() => callback(new Error("Initialization is offline")));
      return () => {};
    }
    const opts = options || {};
    const method = String(opts.method || "GET").toUpperCase();
    if (!["GET", "HEAD", "POST"].includes(method)) ctx.fail("InvalidAddress");
    const headers = opts.headers || {};
    const typeKey = Object.keys(headers).find(k => k.toLowerCase() === "content-type");
    const contentType = typeKey ? String(headers[typeKey]).split(";")[0].trim() : "application/json";
    const body = opts.body == null || typeof opts.body === "string" ? opts.body : JSON.stringify(opts.body);
    let aborted = false;
    ctx.http.request({ url, method, headers, contentType, body, timeoutMs: Number(opts.timeout) || 8000 }).then(
      response => {
        if (aborted) return;
        let value = response.text;
        try { value = JSON.parse(value); } catch { /* Plain text response. */ }
        callback(null, { statusCode: response.status, headers: response.headers, raw: response.text, body: value }, value);
      },
      reason => { if (!aborted) callback(reason); }
    );
    return () => { aborted = true; };
  }

  const lx = {
    EVENT_NAMES: events,
    env: "desktop",
    version: "2.0.0",
    currentScriptInfo: { name: "Local LX adapter", version: "1.0.0" },
    utils: { crypto: { md5: ctx.crypto.md5 } },
    on(event, fn) {
      if (event === events.request && typeof fn === "function") handler = fn;
    },
    send(event, info) {
      if (event === events.inited) {
        if (info && (info.status === true || info.status === undefined)) sources = info.sources;
        finish();
      }
      return Promise.resolve();
    },
    request
  };
  function schedule(fn, ms, ...args) {
    const timer = { active: true };
    ctx.delay(Number(ms) || 0).then(() => { if (timer.active) fn(...args); });
    return timer;
  }
  function cancel(timer) { if (timer) timer.active = false; }
  const noop = () => {};
  const console = { log: noop, error: noop, info: noop, warn: noop, debug: noop };
  const scope = { lx, setTimeout: schedule, clearTimeout: cancel, console };
  register(scope, scope, scope, schedule, cancel, console, ctx.crypto.base64Encode, ctx.crypto.base64Decode);

  if (!sources) await Promise.race([registration, ctx.delay(1500)]);

  function canResolve(key) {
    const entry = sources && sources[key];
    return supported.includes(key) && entry && Array.isArray(entry.actions) && entry.actions.includes("musicUrl");
  }
  if (!handler || !supported.some(canResolve)) ctx.fail("PluginInvalid");
  return {
    canResolve,
    async resolve(source, id, track, preferred) {
      if (!canResolve(source) || !/^[A-Za-z0-9_-]{1,128}$/.test(id)) return null;
      const qualities = sources[source].qualitys || [];
      const type = preferred && preferred !== "auto" && qualities.includes(preferred)
        ? preferred : (qualities.includes("128k") ? "128k" : qualities[0] || "128k");
      const musicInfo = {
        source, id, songmid: id, name: track.title, singer: track.artist, albumName: track.album
      };
      if (source === "kg") musicInfo.hash = id;
      if (source === "mg") musicInfo.copyrightId = id;
      if (source === "kw") musicInfo.rid = id;
      resolving = true;
      const result = await handler({ source, action: "musicUrl", info: { type, musicInfo } });
      const url = typeof result === "string" ? result : result?.url;
      return typeof url === "string" && url.trim() ? { url, quality: type } : null;
    }
  };
}

export async function probe(ctx) {
  const api = await initialize(ctx);
  if (tracks.some(t => !api.canResolve(t.source))) ctx.fail("PluginInvalid");
  return { ok: true };
}

export async function resolveByMetadata(ctx, input) {
  const q = input.resolverQuery;
  if (!q?.platformHint || !q.externalIdHint) return null;
  return (await initialize(ctx)).resolve(q.platformHint, q.externalIdHint, q, q.preferredQuality);
}

function toItem(track) {
  return {
    id: track.source + ":" + track.id, kind: "track", title: track.title,
    artist: track.artist, album: track.album, isPlayable: true,
    extraMeta: JSON.stringify({ lx: { source: track.source, id: track.id } })
  };
}

export function search(ctx, input) {
  if (input.kind !== "track") return { items: [] };
  const words = String(input.query || "").trim().toLowerCase().split(/\s+/);
  const matches = tracks.filter(t => {
    const text = [t.title, t.artist, t.album].join(" ").toLowerCase();
    return words.every(word => text.includes(word));
  });
  const start = Number(input.cursor || 0);
  const end = start + input.pageSize;
  return { items: matches.slice(start, end).map(toItem), nextCursor: end < matches.length ? String(end) : null };
}

export function getTrack(ctx, input) {
  const track = tracks.find(t => t.source + ":" + t.id === input.trackId);
  return track ? toItem(track) : null;
}

export async function resolveStream(ctx, input) {
  const track = tracks.find(t => t.source + ":" + t.id === input.trackId);
  if (!track) ctx.fail("ResourceMissing");
  const media = await (await initialize(ctx)).resolve(track.source, track.id, track, input.preferredQuality);
  if (!media) ctx.fail("ResourceMissing");
  return media;
}
