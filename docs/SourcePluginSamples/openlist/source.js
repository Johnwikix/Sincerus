// Official Sincerus sample source plugin for OpenList (AList v3 API compatible).
// Runs inside Sincerus's in-process Jint 4 sandbox with zero direct filesystem or CLR access.

function normalizeBaseUri(baseUri) {
  return String(baseUri || "").replace(/\/+$/, "");
}

function joinPath(parent, name) {
  const cleanParent = String(parent || "/").replace(/\/+$/, "");
  const cleanName = String(name || "").replace(/^\/+/, "");
  if (!cleanParent || cleanParent === "/") {
    return "/" + cleanName;
  }
  return cleanParent + "/" + cleanName;
}

function encodeUriPath(path) {
  return String(path || "/")
    .split("/")
    .map(segment => encodeURIComponent(segment))
    .join("/");
}

function buildAuthHeaders(session) {
  const headers = { Accept: "application/json" };
  if (session && session.token) {
    headers.Authorization = session.token;
  }
  return headers;
}

function parseOpenListJson(ctx, response) {
  if (response.status === 401 || response.status === 403) {
    ctx.fail("AuthenticationFailed");
  }
  if (response.status === 404) {
    ctx.fail("ResourceMissing");
  }
  let payload;
  try {
    payload = JSON.parse(response.text);
  } catch {
    ctx.fail("InvalidDirectoryResponse");
  }
  if (!payload || !Number.isInteger(payload.code)) {
    ctx.fail("InvalidDirectoryResponse");
  }
  const code = payload.code;
  if (code === 401 || code === 403) {
    ctx.fail("AuthenticationFailed");
  }
  if (code === 404) {
    ctx.fail("ResourceMissing");
  }
  if (!response.ok || code !== 200) {
    ctx.fail("ConnectionFailed");
  }
  return payload.data;
}

// Preserve an actual strong HTTP validator only. OpenList hashinfo and timestamps
// are not interchangeable with the ETag on the media response.
function strongETag(data) {
  const tag = data.etag ?? data.ETag;
  return typeof tag === "string" && /^"[\x21\x23-\x7e\x80-\xff]*"$/.test(tag) ? tag : "";
}

function folderPasswordPlaceholder(ctx) {
  return ctx.hasSecret("folderPassword") ? "{{secretJson:folderPassword}}" : "";
}

export async function authenticate(ctx, input) {
  const base = normalizeBaseUri(ctx.baseUri);
  const authMode = (ctx.config.authMode || "password").toLowerCase();

  if (authMode === "guest") {
    return { accountId: "guest", token: "" };
  }

  if (authMode === "token") {
    if (!ctx.hasSecret("token")) {
      ctx.fail("AuthenticationRequired");
    }
    return { accountId: "token", token: "{{secret:token}}" };
  }

  const username = String(ctx.config.username || "").trim();
  if (!username || !ctx.hasSecret("password")) {
    ctx.fail("AuthenticationRequired");
  }

  // HostHttpProxy substitutes {{secretJson:password}} with JSON-escaped password only on the authorized server host.
  const body = JSON.stringify({
    username,
    password: "{{secretJson:password}}"
  });

  const res = await ctx.http.request({
    method: "POST",
    url: `${base}/api/auth/login`,
    headers: { Accept: "application/json" },
    contentType: "application/json",
    body
  });

  const data = parseOpenListJson(ctx, res);
  if (!data || !data.token) {
    ctx.fail("AuthenticationFailed");
  }

  return {
    accountId: username,
    token: String(data.token)
  };
}

export async function probe(ctx, input) {
  const base = normalizeBaseUri(ctx.baseUri);
  const res = await ctx.http.request({
    method: "GET",
    url: `${base}/api/me`,
    headers: buildAuthHeaders(input.session)
  });

  const data = parseOpenListJson(ctx, res);
  if (!data) {
    ctx.fail("InvalidDirectoryResponse");
  }
  return { ok: true, user: String(data.username || "guest") };
}

export async function listDirectory(ctx, input) {
  const base = normalizeBaseUri(ctx.baseUri);
  const path = input.path || "/";
  const cursor = input.cursor ? JSON.parse(input.cursor) : null;
  const page = cursor ? cursor.page : 1;
  const perPage = Math.min(200, Math.max(1, Number(input.pageSize || 200)));
  const refresh = String(ctx.config.forceRefresh || "false").toLowerCase() === "true";

  const body = JSON.stringify({
    path,
    password: folderPasswordPlaceholder(ctx),
    page,
    per_page: perPage,
    refresh
  });

  const res = await ctx.http.request({
    method: "POST",
    url: `${base}/api/fs/list`,
    headers: buildAuthHeaders(input.session),
    contentType: "application/json",
    body
  });

  const data = parseOpenListJson(ctx, res);
  // A short or shifting page is not EOF. Completing a partial scan would mark
  // the remaining files missing. Some empty mounts serialize a nil slice as null.
  const total = data?.total;
  const content = total === 0 && data.content === null ? [] : data?.content;
  const offset = (page - 1) * perPage;
  if (!Number.isSafeInteger(total) || total < 0 || (cursor && total !== cursor.total) ||
      !Array.isArray(content) || content.length !== Math.min(perPage, total - offset)) {
    ctx.fail("InvalidDirectoryResponse");
  }
  const entries = [];

  for (const item of content) {
    if (typeof item?.name !== "string" || !item.name.trim() || typeof item.is_dir !== "boolean") {
      ctx.fail("InvalidDirectoryResponse");
    }
    const isDir = item.is_dir;
    const fullPath = joinPath(path, item.name);
    entries.push({
      id: fullPath,
      path: isDir ? fullPath + "/" : fullPath,
      name: String(item.name),
      isDirectory: isDir,
      length: isDir ? 0 : Number(item.size || 0),
      etag: strongETag(item),
      modified: item.modified ? String(item.modified) : "",
      coverHint: item.thumb ? String(item.thumb) : ""
    });
  }

  return {
    entries,
    nextCursor: offset + content.length < total ? JSON.stringify({ page: page + 1, total }) : null
  };
}

function mediaHeaders(data) {
  const headers = {};
  if (!data.header || typeof data.header !== "object") return headers;
  for (const [key, value] of Object.entries(data.header)) {
    if (!/^(referer|user-agent|origin)$/i.test(key)) continue;
    if (typeof value === "string" && value.length && !/[\r\n]/.test(value)) headers[key] = value;
  }
  return headers;
}

// FsGet validates the user's path and directory password. Ask again at resolution
// time so a revoked grant or a missing download URL cannot fall back to playback.
async function downloadFile(ctx, input) {
  const path = input.trackId;
  if (!path || !/\.(mp3|flac|m4a|aac|wav|aiff?|ogg|oga|opus|ape|wv|dsf|dff|wma)$/i.test(path)) {
    return null;
  }
  const res = await ctx.http.request({
    method: "POST",
    url: normalizeBaseUri(ctx.baseUri) + "/api/fs/get",
    headers: buildAuthHeaders(input.session),
    contentType: "application/json",
    body: JSON.stringify({ path, password: folderPasswordPlaceholder(ctx) })
  });
  const data = parseOpenListJson(ctx, res);
  if (data?.is_dir !== false || data.name !== path.slice(path.lastIndexOf("/") + 1) ||
      !Number.isSafeInteger(data.size) || data.size <= 0 ||
      typeof data.raw_url !== "string" || !data.raw_url.trim()) {
    return null;
  }
  return data;
}

export async function getDownloadOptions(ctx, input) {
  return await downloadFile(ctx, input) ? ["original"] : [];
}

export async function resolveDownload(ctx, input) {
  if (input.preferredQuality !== "original") ctx.fail("TrackUnavailable");
  const data = await downloadFile(ctx, input);
  if (!data) ctx.fail("TrackUnavailable");
  return {
    id: input.trackId,
    quality: "original",
    extension: data.name.slice(data.name.lastIndexOf(".") + 1),
    url: data.raw_url,
    headers: mediaHeaders(data),
    length: data.size,
    etag: strongETag(data),
    modified: data.modified,
    followRedirects: true
  };
}

export async function resolveStream(ctx, input) {
  const base = normalizeBaseUri(ctx.baseUri);
  const path = input.trackId || input.path || "";
  if (!path) {
    ctx.fail("ResourceMissing");
  }

  const body = JSON.stringify({
    path,
    password: folderPasswordPlaceholder(ctx)
  });

  const res = await ctx.http.request({
    method: "POST",
    url: `${base}/api/fs/get`,
    headers: buildAuthHeaders(input.session),
    contentType: "application/json",
    body
  });

  const data = parseOpenListJson(ctx, res);
  if (!data || data.is_dir) {
    ctx.fail("ResourceMissing");
  }

  let url = data.raw_url ? String(data.raw_url) : "";
  if (!url) {
    const sign = data.sign ? `?sign=${encodeURIComponent(String(data.sign))}` : "";
    url = `${base}/d${encodeUriPath(path)}${sign}`;
  }

  return {
    url,
    method: "GET",
    headers: mediaHeaders(data),
    canSeek: true,
    length: Number(data.size || -1),
    etag: strongETag(data),
    modified: data.modified ? String(data.modified) : "",
    followRedirects: true,
    expiresInSeconds: 300
  };
}

export async function resolveCover(ctx, input) {
  const base = normalizeBaseUri(ctx.baseUri);
  const path = input.trackId || "";
  if (!path) {
    return null;
  }

  const body = JSON.stringify({
    path,
    password: folderPasswordPlaceholder(ctx)
  });

  const res = await ctx.http.request({
    method: "POST",
    url: `${base}/api/fs/get`,
    headers: buildAuthHeaders(input.session),
    contentType: "application/json",
    body
  });

  const data = parseOpenListJson(ctx, res);
  if (!data || !data.thumb) {
    return null;
  }

  return {
    url: String(data.thumb),
    method: "GET",
    followRedirects: true
  };
}
