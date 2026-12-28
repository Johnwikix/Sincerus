// Starter template for a metadata-based stream URL resolver (catalogMode: "resolver").
// Receives { title, artist, album?, durationMs?, preferredQuality?, platformHint?, externalIdHint? }
// and returns a resolved media stream descriptor or null when unmatched.

function getBase(input) {
  return (input?.baseUri || "").trim().replace(/\/+$/, "");
}

function buildAuthHeaders(ctx) {
  const headers = { "Accept": "application/json" };
  if (ctx.hasSecret("apiKey")) {
    headers["Authorization"] = "Bearer {{secret:apiKey}}";
  }
  return headers;
}

export async function authenticate() {
  return { accountId: "resolver", token: "" };
}

export async function probe(ctx, input) {
  const base = getBase(input);
  const res = await ctx.http.request({
    method: "GET",
    url: `${base}/health`,
    headers: buildAuthHeaders(ctx),
    timeoutMs: 8000
  });
  if (res.status === 401 || res.status === 403) ctx.fail("AuthenticationFailed");
  if (!res.ok) ctx.fail("ConnectionFailed", `HTTP ${res.status}`);
  return { ok: true };
}

export async function resolveByMetadata(ctx, input) {
  const base = getBase(input);
  const q = input?.resolverQuery;
  if (!q || !q.title) return null;

  const quality = q.preferredQuality || "320k";
  const res = await ctx.http.request({
    method: "POST",
    url: `${base}/api/resolve`,
    headers: buildAuthHeaders(ctx),
    contentType: "application/json",
    body: JSON.stringify({
      title: q.title,
      artist: q.artist || "",
      album: q.album || "",
      durationMs: q.durationMs || 0,
      quality
    }),
    timeoutMs: 8000
  });

  if (res.status === 404) return null;
  if (res.status === 401 || res.status === 403) ctx.fail("AuthenticationFailed");
  if (!res.ok) ctx.fail("RequestFailed", `HTTP ${res.status}`);

  const data = JSON.parse(res.text || "{}");
  if (!data?.url) return null;

  return {
    url: data.url,
    method: "GET",
    headers: data.headers || {},
    canSeek: data.canSeek ?? true,
    length: data.length ?? -1,
    extension: data.extension || "mp3",
    quality: data.quality || quality,
    expiresInSeconds: data.expiresInSeconds || 600,
    followRedirects: true
  };
}
