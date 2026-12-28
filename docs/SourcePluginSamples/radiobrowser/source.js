// Radio Browser (https://www.radio-browser.info/) official on-demand live radio sample plugin for Sincerus.

const USER_AGENT = "SincerusMusicPlayer/2.0 (RadioBrowserPlugin)";

function getBase(input) {
  const mirror = (input?.config?.mirror || "https://de1.api.radio-browser.info").trim().replace(/\/+$/, "");
  return mirror;
}

async function fetchJson(ctx, url) {
  const res = await ctx.http.request({
    method: "GET",
    url,
    headers: { "User-Agent": USER_AGENT, "Accept": "application/json" },
    timeoutMs: 8000
  });
  if (!res.ok) ctx.fail("RequestFailed", `HTTP ${res.status}`);
  return JSON.parse(res.text || "[]");
}

function isHlsStream(url, hlsFlag) {
  if (Number(hlsFlag) === 1) return true;
  const lower = (url || "").toLowerCase().split("?")[0];
  return lower.endsWith(".m3u8");
}

function mapStation(st) {
  const streamUrl = (st.url_resolved || st.url || "").trim();
  if (!st.stationuuid || !streamUrl || isHlsStream(streamUrl, st.hls)) return null;
  const tags = (st.tags || "")
    .split(",")
    .map(t => t.trim())
    .filter(Boolean)
    .slice(0, 6);
  const subtitleParts = [];
  if (st.country) subtitleParts.push(st.country);
  if (st.codec) subtitleParts.push(st.codec.toUpperCase());
  if (st.bitrate > 0) subtitleParts.push(`${st.bitrate}k`);
  return {
    id: st.stationuuid,
    kind: "radio",
    title: (st.name || st.stationuuid).trim(),
    subtitle: subtitleParts.join(" · "),
    artist: st.country || "Radio",
    coverId: (st.favicon || "").trim(),
    isPlayable: true,
    isLiveStream: true,
    bitRate: Number(st.bitrate) || 0,
    codec: (st.codec || "mp3").trim().toLowerCase(),
    tags,
    badges: ["LIVE"],
    homepageUrl: (st.homepage || "").trim(),
    extraMeta: JSON.stringify({ url: streamUrl, codec: st.codec || "" })
  };
}

export async function authenticate() {
  return { accountId: "anonymous", token: "" };
}

export async function probe(ctx, input) {
  const base = getBase(input);
  await fetchJson(ctx, `${base}/json/stats`);
  return { ok: true };
}

export async function browse(ctx, input) {
  const base = getBase(input);
  const nodeId = (input?.nodeId || "").trim();
  const limit = Math.min(Math.max(Number(input?.pageSize) || 20, 5), 50);
  const offset = Number(input?.cursor) || 0;

  if (!nodeId) {
    const country = (input?.config?.countryCode || "").trim().toUpperCase();
    const specs = [
      { id: "top-popular", title: "Top Live Radio", moreNodeId: "topclick", url: `${base}/json/stations/topclick?limit=12&hidebroken=true` }
    ];
    if (country.length === 2) {
      specs.push({
        id: `country-${country}`,
        title: `Popular in ${country}`,
        moreNodeId: `country:${country}`,
        url: `${base}/json/stations/bycountrycodeexact/${encodeURIComponent(country)}?limit=12&order=clickcount&reverse=true&hidebroken=true`
      });
    }
    specs.push({
      id: "flac-radio",
      title: "FLAC & High-Bitrate Radio",
      moreNodeId: "tag:flac",
      url: `${base}/json/stations/bytagexact/flac?limit=12&order=votes&reverse=true&hidebroken=true`
    });

    const settled = await Promise.allSettled(specs.map(s => fetchJson(ctx, s.url)));
    const sections = [];
    for (let i = 0; i < specs.length; i++) {
      if (settled[i].status !== "fulfilled") continue;
      const items = (settled[i].value || []).map(mapStation).filter(Boolean);
      if (items.length > 0) {
        sections.push({
          id: specs[i].id,
          title: specs[i].title,
          style: "shelf",
          items,
          moreNodeId: specs[i].moreNodeId
        });
      }
    }
    if (sections.length === 0 && settled.every(r => r.status === "rejected")) {
      throw settled[0].reason;
    }

    return { title: "Radio Browser", sections };
  }

  let url;
  if (nodeId === "topclick") {
    url = `${base}/json/stations/topclick?limit=${limit}&offset=${offset}&hidebroken=true`;
  } else if (nodeId.startsWith("country:")) {
    const code = nodeId.slice("country:".length);
    url = `${base}/json/stations/bycountrycodeexact/${encodeURIComponent(code)}?limit=${limit}&offset=${offset}&order=clickcount&reverse=true&hidebroken=true`;
  } else if (nodeId.startsWith("tag:")) {
    const tag = nodeId.slice("tag:".length);
    url = `${base}/json/stations/bytagexact/${encodeURIComponent(tag)}?limit=${limit}&offset=${offset}&order=votes&reverse=true&hidebroken=true`;
  } else {
    url = `${base}/json/stations/topvote?limit=${limit}&offset=${offset}&hidebroken=true`;
  }

  const raw = await fetchJson(ctx, url);
  const items = raw.map(mapStation).filter(Boolean);
  const nextCursor = raw.length >= limit ? String(offset + raw.length) : null;
  return { title: nodeId, items, nextCursor };
}

export async function search(ctx, input) {
  const base = getBase(input);
  const query = (input?.query || "").trim();
  if (!query) return { items: [] };
  const limit = Math.min(Math.max(Number(input?.pageSize) || 25, 5), 50);
  const offset = Number(input?.cursor) || 0;
  const url = `${base}/json/stations/search?name=${encodeURIComponent(query)}&limit=${limit}&offset=${offset}&order=clickcount&reverse=true&hidebroken=true`;
  const raw = await fetchJson(ctx, url);
  const items = raw.map(mapStation).filter(Boolean);
  const nextCursor = raw.length >= limit ? String(offset + raw.length) : null;
  return { items, nextCursor };
}

export async function getTrack(ctx, input) {
  const base = getBase(input);
  const raw = await fetchJson(ctx, `${base}/json/stations/byuuid/${encodeURIComponent(input.trackId)}`);
  return Array.isArray(raw) && raw.length > 0 ? mapStation(raw[0]) : null;
}

export async function resolveStream(ctx, input) {
  const reason = (input?.reason || "play").toLowerCase();
  const forceRefresh = reason === "expired" || reason === "retry" || reason === "refresh";
  let streamUrl = "";
  let codec = "";
  let hls = 0;
  if (!forceRefresh && input?.extraMeta) {
    try {
      const meta = JSON.parse(input.extraMeta);
      streamUrl = (meta.url || "").trim();
      codec = (meta.codec || "").trim();
    } catch { }
  }
  if (!streamUrl) {
    const base = getBase(input);
    const raw = await fetchJson(ctx, `${base}/json/stations/byuuid/${encodeURIComponent(input.trackId)}`);
    if (!Array.isArray(raw) || raw.length === 0) ctx.fail("ResourceMissing");
    streamUrl = (raw[0].url_resolved || raw[0].url || "").trim();
    codec = (raw[0].codec || "").trim();
    hls = Number(raw[0].hls) || 0;
  }
  if (!streamUrl) ctx.fail("ResourceMissing");

  const lowerCodec = codec.toLowerCase();
  const extension = lowerCodec.includes("aac")
    ? "aac"
    : lowerCodec.includes("flac")
      ? "flac"
      : lowerCodec.includes("opus")
        ? "opus"
        : lowerCodec.includes("ogg")
          ? "ogg"
          : "mp3";

  return {
    url: streamUrl,
    method: "GET",
    headers: { "User-Agent": USER_AGENT },
    canSeek: false,
    length: -1,
    isLiveStream: true,
    isHls: isHlsStream(streamUrl, hls),
    extension,
    followRedirects: true
  };
}
