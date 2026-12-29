export const userAgent = "Sincerus-LX-Commons/1.0 (https://github.com/Johnwikix/Sincerus)";

export function register(globalThis, window, global, setTimeout, clearTimeout, console, btoa, atob) {
  /**
   * @name Sincerus Commons
   * @description Resolve namespaced Wikimedia Commons file page IDs from the bundled catalog.
   * @version 1.0.0
   */
  const { EVENT_NAMES, on, send, request } = globalThis.lx;

  // kw is an LX event slot only. Never treat a platform song ID as a Commons page ID.
  on(EVENT_NAMES.request, ({ source, action, info }) => {
    const match = /^commons_([1-9][0-9]{0,11})$/.exec(info?.musicInfo?.songmid);
    if (source !== "kw" || action !== "musicUrl" || !match) return null;

    const pageId = match[1];
    const api = "https://commons.wikimedia.org/w/api.php?action=query&format=json&formatversion=2" +
      "&prop=imageinfo&iiprop=url%7Cmime%7Cextmetadata&iiextmetadatafilter=LicenseShortName" +
      "&uselang=en&pageids=" + pageId;
    return new Promise((resolve, reject) => {
      request(api, { method: "GET", headers: { "User-Agent": userAgent } }, (error, response) => {
        if (error || response.statusCode !== 200 || response.body?.error) {
          reject(error || new Error("Commons API unavailable"));
          return;
        }
        const page = response.body?.query?.pages?.[0];
        const file = page?.imageinfo?.[0];
        const license = file?.extmetadata?.LicenseShortName?.value;
        if (page?.ns !== 6 || String(page.pageid) !== pageId ||
            !["Public domain", "CC0"].includes(license) ||
            !["application/ogg", "audio/ogg"].includes(file.mime) ||
            typeof file.url !== "string" || !file.url.startsWith("https://upload.wikimedia.org/wikipedia/commons/")) {
          resolve(null);
          return;
        }
        resolve(file.url);
      });
    });
  });

  send(EVENT_NAMES.inited, {
    status: true,
    sources: {
      kw: { name: "Wikimedia Commons", type: "music", actions: ["musicUrl"], qualitys: ["128k"] }
    }
  });
}
