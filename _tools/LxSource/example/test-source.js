// Local-only demonstration. This fixture has no external platform dependencies.
const { EVENT_NAMES, on, send, request } = globalThis.lx;
on(EVENT_NAMES.request, ({ action, source, info }) => new Promise((resolve, reject) => {
  if (action !== "musicUrl" || source !== "kw" || info.musicInfo.songmid !== "test001") {
    resolve(null);
    return;
  }
  request("route.json", { method: "GET" }, (error, response) => {
    if (error || response.statusCode !== 200) reject(error || new Error("Unavailable"));
    else resolve(response.body.url);
  });
}));
send(EVENT_NAMES.inited, { status: true, sources: {
  kw: { name: "Local test", type: "music", actions: ["musicUrl"], qualitys: ["128k"] }
} });
