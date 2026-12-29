/*!
 * JieXiang 2.4.8 · Kuwo mobile backend, adapted for Sincerus.
 * Copyright (c) 2026 baiji6, MIT. See LICENSE-JieXiang.txt and README.md.
 * pdone/lx-music-source@d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js
 * Only the anonymous kw branch is retained. Use the host transport and fail closed.
 */
export function register(lx) {
  const { EVENT_NAMES, request, on, send } = lx;

  // Adapted from httpFetch and KW_BACKENDS[0].fetch. No script initialization I/O.
  const httpFetch = (url, options) => new Promise((resolve, reject) => {
    request(url, options, (err, resp) => {
      if (err) return reject(err);
      resolve(resp);
    });
  });

  const brMap = { "128k": "128kmp3", "320k": "320kmp3" };
  const fetch = async (songmid, quality) => {
    const br = brMap[quality];
    if (!Object.hasOwn(brMap, quality) || !/^[1-9]\d{0,15}$/.test(songmid)) return null;
    const res = await httpFetch("https://nmobi.kuwo.cn/mobi.s?f=web&user=0&source=kwplayerhd_ar_4.3.0.8_tianbao_T1A_qirui.apk&type=convert_url_with_sign&rid=" + songmid + "&br=" + br, {
      method: "GET", timeout: 6000
    });
    const d = res.body;
    if (d && d.code === 200 && d.data && d.data.url) return d.data.url;
    if (d && d.code === 200 && d.data && d.data.surl) return d.data.surl;
    return null;
  };

  on(EVENT_NAMES.request, ({ action, source, info }) => {
    if (action !== "musicUrl" || source !== "kw") return Promise.reject(new Error("Unsupported action"));
    return fetch(info.musicInfo.songmid, info.type);
  });
  send(EVENT_NAMES.inited, {
    status: true,
    sources: { kw: { name: "酷我音乐", type: "music", actions: ["musicUrl"], qualitys: Object.keys(brMap) } }
  });
}
