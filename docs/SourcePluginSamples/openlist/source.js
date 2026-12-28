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
    payload = JSON.parse(response.text || "{}");
  } catch {
    ctx.fail("InvalidDirectoryResponse");
  }
  const code = Number(payload.code ?? response.status);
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
  const page = input.cursor ? Math.max(1, Number(input.cursor) || 1) : 1;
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
  const content = Array.isArray(data?.content) ? data.content : [];
  const entries = [];

  for (const item of content) {
    if (!item || !item.name) continue;
    const isDir = Boolean(item.is_dir);
    const fullPath = joinPath(path, item.name);
    entries.push({
      id: fullPath,
      path: isDir ? fullPath + "/" : fullPath,
      name: String(item.name),
      isDirectory: isDir,
      length: isDir ? 0 : Number(item.size || 0),
      etag: "",
      modified: item.modified ? String(item.modified) : "",
      coverHint: item.thumb ? String(item.thumb) : ""
    });
  }

  const total = Number(data?.total || 0);
  const hasMore = content.length > 0 && page * perPage < total;

  return {
    entries,
    nextCursor: hasMore ? String(page + 1) : null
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

  const headers = {};
  if (data.header && typeof data.header === "object") {
    for (const key of Object.keys(data.header)) {
      const value = data.header[key];
      if (typeof value === "string" && value.length > 0) {
        headers[key] = value;
      }
    }
  }

  return {
    url,
    method: "GET",
    headers,
    canSeek: true,
    length: Number(data.size || -1),
    etag: "",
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
