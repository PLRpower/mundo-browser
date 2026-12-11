using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using MundoBrowser.Helpers;
using MundoBrowser.Interfaces;
using MundoBrowser.Models;

namespace MundoBrowser.Services;

public class ExtensionService : IExtensionService, IDisposable
{
    private const long MaxJsonFileBytes = 4 * 1024 * 1024;
    public const string BridgeConfigFileName = "mundo-bridge.json";
    public const string WebView2ExtensionShimMarker = "/* MUNDO_WV2_EXTENSION_SHIM_V9 */";
    private const string LegacyShimMarkerV1 = "/* MUNDO_WV2_EXTENSION_SHIM_V1 */";
    private const string WebView2ExtensionShimEndMarker = "/* MUNDO_WV2_EXTENSION_SHIM_END */";

    public const string WebView2ExtensionShimScript = """
        /* MUNDO_WV2_EXTENSION_SHIM_V9 */
        (function() {
          if (typeof chrome === "undefined") return;
          if (typeof location !== "undefined" && location.protocol !== "chrome-extension:" && location.protocol !== "extension:") return;
          if (globalThis.__mundoWv2ShimV9Loaded) return;
          globalThis.__mundoWv2ShimV9Loaded = true;

          const origTabsQuery = chrome.tabs && chrome.tabs.query ? chrome.tabs.query.bind(chrome.tabs) : null;
          const origTabsGet = chrome.tabs && chrome.tabs.get ? chrome.tabs.get.bind(chrome.tabs) : null;
          const origTabsReload = chrome.tabs && chrome.tabs.reload ? chrome.tabs.reload.bind(chrome.tabs) : null;
          const origWindowsGetAll = chrome.windows && chrome.windows.getAll ? chrome.windows.getAll.bind(chrome.windows) : null;
          const origWindowsGetLastFocused = chrome.windows && chrome.windows.getLastFocused ? chrome.windows.getLastFocused.bind(chrome.windows) : null;
          const origWindowsGetCurrent = chrome.windows && chrome.windows.getCurrent ? chrome.windows.getCurrent.bind(chrome.windows) : null;

          let bridgeCfg = (globalThis.__mundoBridge && globalThis.__mundoBridge.port && globalThis.__mundoBridge.token) ? globalThis.__mundoBridge : null;
          let hostState = (bridgeCfg && bridgeCfg.state) ? bridgeCfg.state : null;
          let bridgeCfgPromise = null;
          let sseConnected = false;
          let lastStateFetchAt = 0;
          let lastRealFocusedWindowId = -1;
          let lastDispatchedActiveTabId = -1;

          const tabKeyToId = new Map();
          const tabIdToKey = new Map();
          const activatedListeners = new Set();
          const focusChangedListeners = new Set();
          const actionClickedListeners = new Set();

          const isExtensionUrl = (u) => typeof u === "string" && (u.startsWith("chrome-extension://") || u.startsWith("extension://"));
          const normalizeUrl = (u) => {
            if (!u || typeof u !== "string") return "";
            return u.replace(/\/+$/, "").toLowerCase();
          };
          const urlsRoughlyMatch = (a, b) => {
            if (!a || !b) return false;
            if (a === b) return true;
            return normalizeUrl(a) === normalizeUrl(b);
          };
          const sameOriginPath = (a, b) => {
            try {
              const ua = new URL(a);
              const ub = new URL(b);
              return ua.origin === ub.origin && ua.pathname.replace(/\/+$/, "") === ub.pathname.replace(/\/+$/, "");
            } catch (e) { return false; }
          };

          const getBridgeConfig = () => {
            if (bridgeCfg && bridgeCfg.port && bridgeCfg.token) return Promise.resolve(bridgeCfg);
            if (!bridgeCfgPromise) {
              bridgeCfgPromise = (async () => {
                try {
                  if (chrome.runtime && chrome.runtime.getURL) {
                    const res = await fetch(chrome.runtime.getURL("mundo-bridge.json"));
                    if (res.ok) {
                      const parsed = await res.json();
                      if (parsed && parsed.port && parsed.token) {
                        bridgeCfg = parsed;
                        return bridgeCfg;
                      }
                    }
                  }
                } catch (e) {}
                return null;
              })();
            }
            return bridgeCfgPromise;
          };

          const ensureHostState = async (forceRefresh) => {
            const now = Date.now();
            if (!forceRefresh && hostState && (sseConnected || (now - lastStateFetchAt < 300))) {
              return hostState;
            }
            const cfg = await getBridgeConfig();
            if (!cfg) return hostState;
            try {
              const res = await fetch("http://127.0.0.1:" + cfg.port + "/state", {
                headers: { "X-Mundo-Token": cfg.token }
              });
              if (res.ok) {
                hostState = await res.json();
                lastStateFetchAt = Date.now();
              }
            } catch (e) {}
            return hostState;
          };

          const nativeTabsQuery = (q) => new Promise(resolve => {
            if (!origTabsQuery) { resolve([]); return; }
            try {
              const res = origTabsQuery(q || {}, t => resolve(t || []));
              if (res && typeof res.then === "function") {
                res.then(t => resolve(t || []), () => resolve([]));
              }
            } catch (e) { resolve([]); }
          });

          const nativeTabGet = (id) => new Promise(resolve => {
            if (!origTabsGet || typeof id !== "number") { resolve(null); return; }
            try {
              const res = origTabsGet(id, t => resolve(t || null));
              if (res && typeof res.then === "function") {
                res.then(t => resolve(t || null), () => resolve(null));
              }
            } catch (e) { resolve(null); }
          });

          const syncTabMappings = (allTabs, state) => {
            const liveIds = new Set(allTabs.map(t => t && t.id).filter(id => id != null));
            for (const [tid, key] of tabIdToKey.entries()) {
              if (!liveIds.has(tid)) {
                tabIdToKey.delete(tid);
                if (tabKeyToId.get(key) === tid) tabKeyToId.delete(key);
              }
            }
            if (!state || !Array.isArray(state.tabs)) return;
            const liveKeys = new Set(state.tabs.map(t => t && t.key).filter(k => k != null));
            for (const [key, tid] of tabKeyToId.entries()) {
              if (!liveKeys.has(key)) {
                tabKeyToId.delete(key);
                if (tabIdToKey.get(tid) === key) tabIdToKey.delete(tid);
              }
            }
            const nonExtTabs = allTabs.filter(t => t && !isExtensionUrl(t.url) && !isExtensionUrl(t.pendingUrl));
            if (nonExtTabs.length === 1 && state.tabs.length === 1 && nonExtTabs[0].id != null && state.tabs[0].key != null) {
              tabKeyToId.set(state.tabs[0].key, nonExtTabs[0].id);
              tabIdToKey.set(nonExtTabs[0].id, state.tabs[0].key);
              return;
            }
            for (const ht of state.tabs) {
              if (!ht || ht.key == null || !ht.url || tabKeyToId.has(ht.key)) continue;
              const matches = nonExtTabs.filter(t => urlsRoughlyMatch(t.url, ht.url) || urlsRoughlyMatch(t.pendingUrl, ht.url));
              if (matches.length === 1 && !tabIdToKey.has(matches[0].id)) {
                tabKeyToId.set(ht.key, matches[0].id);
                tabIdToKey.set(matches[0].id, ht.key);
              }
            }
          };

          const filterBrowserTabs = (allTabs, state) => {
            const activeHostUrl = state && state.activeTab ? state.activeTab.url : "";
            if (isExtensionUrl(activeHostUrl)) return allTabs.filter(Boolean);
            const nonExt = allTabs.filter(t => t && !isExtensionUrl(t.url) && !isExtensionUrl(t.pendingUrl));
            return nonExt.length > 0 ? nonExt : allTabs.filter(Boolean);
          };

          const resolveActiveRealTab = (allTabs, state) => {
            if (!Array.isArray(allTabs) || allTabs.length === 0) return null;
            const candidates = filterBrowserTabs(allTabs, state);
            if (candidates.length === 0) return null;

            const activeHost = state && state.activeTab;
            if (activeHost) {
              const ak = activeHost.key;
              const au = activeHost.url || "";
              const at = activeHost.title || "";

              if (ak != null && tabKeyToId.has(ak)) {
                const mappedId = tabKeyToId.get(ak);
                const mapped = candidates.find(t => t.id === mappedId);
                if (mapped && (!au || urlsRoughlyMatch(mapped.url, au) || urlsRoughlyMatch(mapped.pendingUrl, au) || mapped.url === "about:blank" || mapped.status === "loading")) {
                  return mapped;
                }
              }

              if (au) {
                const exact = candidates.filter(t => urlsRoughlyMatch(t.url, au) || urlsRoughlyMatch(t.pendingUrl, au));
                if (exact.length > 0) {
                  let chosen = exact[0];
                  if (exact.length > 1) {
                    chosen = exact.find(t => at && t.title === at)
                      || exact.find(t => ak != null && tabIdToKey.get(t.id) === ak)
                      || exact.find(t => !tabIdToKey.has(t.id))
                      || exact.find(t => t.windowId === lastRealFocusedWindowId)
                      || exact[0];
                  }
                  if (ak != null && chosen && chosen.id != null) {
                    tabKeyToId.set(ak, chosen.id);
                    tabIdToKey.set(chosen.id, ak);
                  }
                  return chosen;
                }

                const byPath = candidates.find(t => sameOriginPath(t.url, au));
                if (byPath) {
                  if (ak != null && byPath.id != null) {
                    tabKeyToId.set(ak, byPath.id);
                    tabIdToKey.set(byPath.id, ak);
                  }
                  return byPath;
                }
              }
            }

            const fallbackTab = candidates.find(t => t.windowId === lastRealFocusedWindowId) || candidates[candidates.length - 1];
            if (activeHost && activeHost.key != null && fallbackTab && fallbackTab.id != null) {
              tabKeyToId.set(activeHost.key, fallbackTab.id);
              tabIdToKey.set(fallbackTab.id, activeHost.key);
            }
            return fallbackTab;
          };

          const dispatchHostActiveTab = async (evt) => {
            if (!evt) return;
            hostState = { rev: evt.rev, activeTab: evt.activeTab, tabs: evt.tabs || (hostState && hostState.tabs) || [] };
            lastStateFetchAt = Date.now();
            const allTabs = await nativeTabsQuery({});
            syncTabMappings(allTabs, hostState);
            const activeTab = resolveActiveRealTab(allTabs, hostState);
            if (!activeTab || activeTab.id == null) return;

            const changed = evt.tabSwitched || activeTab.id !== lastDispatchedActiveTabId;
            lastDispatchedActiveTabId = activeTab.id;
            if (activeTab.windowId != null) lastRealFocusedWindowId = activeTab.windowId;

            if (changed) {
              for (const fn of Array.from(focusChangedListeners)) {
                try { fn(activeTab.windowId); } catch (e) {}
              }
              for (const fn of Array.from(activatedListeners)) {
                try { fn({ tabId: activeTab.id, windowId: activeTab.windowId }); } catch (e) {}
              }
            }
          };

          const dispatchHostActionClicked = async (evt) => {
            if (!evt || !chrome.runtime || evt.extId !== chrome.runtime.id) return;
            const allTabs = await nativeTabsQuery({});
            syncTabMappings(allTabs, hostState);
            const activeTab = resolveActiveRealTab(allTabs, hostState);
            if (!activeTab) return;
            const tabCopy = Object.assign({}, activeTab, { active: true, highlighted: true });
            for (const fn of Array.from(actionClickedListeners)) {
              try { fn(tabCopy); } catch (e) {}
            }
          };

          const startEventStream = async () => {
            if (typeof window !== "undefined") return;
            const cfg = await getBridgeConfig();
            if (!cfg) return;
            let delay = 250;
            while (true) {
              try {
                const extQ = chrome.runtime && chrome.runtime.id ? ("&extId=" + encodeURIComponent(chrome.runtime.id)) : "";
                const res = await fetch("http://127.0.0.1:" + cfg.port + "/events?token=" + encodeURIComponent(cfg.token) + extQ, {
                  headers: { "X-Mundo-Token": cfg.token }
                });
                if (!res.ok || !res.body) throw new Error("SSE status " + res.status);
                sseConnected = true;
                delay = 250;
                const reader = res.body.getReader();
                const dec = new TextDecoder();
                let buf = "";
                while (true) {
                  const chunk = await reader.read();
                  if (chunk.done) break;
                  buf += dec.decode(chunk.value, { stream: true });
                  let idx;
                  while ((idx = buf.indexOf("\n")) >= 0) {
                    const line = buf.slice(0, idx).trim();
                    buf = buf.slice(idx + 1);
                    if (!line.startsWith("data:")) continue;
                    try {
                      const evt = JSON.parse(line.slice(5).trim());
                      if (evt.type === "activeTabChanged" || evt.type === "state") {
                        dispatchHostActiveTab(evt);
                      } else if (evt.type === "actionClicked") {
                        dispatchHostActionClicked(evt);
                      }
                    } catch (e) {}
                  }
                }
              } catch (e) {}
              sseConnected = false;
              await new Promise(r => setTimeout(r, delay));
              delay = Math.min(delay * 2, 3000);
            }
          };
          startEventStream();

          const normalizeBadgeColor = (color) => {
            if (typeof color === "string") return color;
            if (Array.isArray(color) && color.length >= 3) {
              const hex = (n) => Math.max(0, Math.min(255, Number(n) | 0)).toString(16).padStart(2, "0");
              const r = hex(color[0]), g = hex(color[1]), b = hex(color[2]);
              const a = color.length >= 4 ? Number(color[3]) : 255;
              return a < 255 ? ("#" + hex(a) + r + g + b) : ("#" + r + g + b);
            }
            return null;
          };

          const extractIconPath = (path) => {
            if (typeof path === "string") return path;
            if (path && typeof path === "object") {
              for (const k of ["38", "32", "48", "19", "16", "128"]) {
                if (typeof path[k] === "string") return path[k];
              }
              const vals = Object.values(path);
              for (const v of vals) {
                if (typeof v === "string") return v;
              }
            }
            return null;
          };

          const postActionUpdate = (kind, details, extra) => {
            const extId = chrome.runtime && chrome.runtime.id;
            if (!extId) return;
            const tabId = (details && typeof details.tabId === "number") ? details.tabId : null;
            (async () => {
              const cfg = await getBridgeConfig();
              if (!cfg) return;
              let tabKey = tabId != null ? (tabIdToKey.get(tabId) ?? null) : null;
              let tabUrl = null;
              if (tabId != null && tabKey == null) {
                if (tabId === lastDispatchedActiveTabId && hostState && hostState.activeTab && hostState.activeTab.key != null) {
                  tabKey = hostState.activeTab.key;
                  tabIdToKey.set(tabId, tabKey);
                  tabKeyToId.set(tabKey, tabId);
                } else {
                  const [st, all] = await Promise.all([ensureHostState(false), nativeTabsQuery({})]);
                  syncTabMappings(all, st);
                  tabKey = tabIdToKey.get(tabId) ?? null;
                }
                if (tabKey == null) {
                  const t = await nativeTabGet(tabId);
                  if (t && t.url) tabUrl = t.url;
                }
              }
              const payload = Object.assign({ extId, kind, tabId, tabKey, tabUrl }, extra || {});
              await fetch("http://127.0.0.1:" + cfg.port + "/action", {
                method: "POST",
                headers: { "Content-Type": "application/json", "X-Mundo-Token": cfg.token },
                body: JSON.stringify(payload)
              });
            })().catch(() => {});
          };

          const patchActionApi = (api) => {
            if (!api || api.__mundoActionPatched) return;
            api.__mundoActionPatched = true;
            if (typeof api.setBadgeText === "function") {
              const orig = api.setBadgeText.bind(api);
              api.setBadgeText = function(details) {
                postActionUpdate("badgeText", details, { text: details && details.text != null ? String(details.text) : "" });
                return orig.apply(api, arguments);
              };
            }
            if (typeof api.setBadgeBackgroundColor === "function") {
              const orig = api.setBadgeBackgroundColor.bind(api);
              api.setBadgeBackgroundColor = function(details) {
                const color = normalizeBadgeColor(details && details.color);
                if (color) postActionUpdate("badgeBackgroundColor", details, { color });
                return orig.apply(api, arguments);
              };
            }
            if (typeof api.setBadgeTextColor === "function") {
              const orig = api.setBadgeTextColor.bind(api);
              api.setBadgeTextColor = function(details) {
                const color = normalizeBadgeColor(details && details.color);
                if (color) postActionUpdate("badgeTextColor", details, { color });
                return orig.apply(api, arguments);
              };
            }
            if (typeof api.setTitle === "function") {
              const orig = api.setTitle.bind(api);
              api.setTitle = function(details) {
                if (details && details.title != null) postActionUpdate("title", details, { title: String(details.title) });
                return orig.apply(api, arguments);
              };
            }
            if (typeof api.setIcon === "function") {
              const orig = api.setIcon.bind(api);
              api.setIcon = function(details) {
                const iconPath = extractIconPath(details && details.path);
                if (iconPath) postActionUpdate("icon", details, { iconPath });
                return orig.apply(api, arguments);
              };
            }
            if (api.onClicked && typeof api.onClicked.addListener === "function") {
              const origAdd = api.onClicked.addListener.bind(api.onClicked);
              const origRem = api.onClicked.removeListener ? api.onClicked.removeListener.bind(api.onClicked) : null;
              api.onClicked.addListener = function(fn) {
                if (typeof fn === "function") actionClickedListeners.add(fn);
                return origAdd(fn);
              };
              if (origRem) {
                api.onClicked.removeListener = function(fn) {
                  actionClickedListeners.delete(fn);
                  return origRem(fn);
                };
              }
            }
          };
          patchActionApi(chrome.action);
          patchActionApi(chrome.browserAction);

          if (chrome.tabs && origTabsQuery && !chrome.tabs.query.__mundoPatched) {
            const patchedTabsQuery = function(queryInfo, callback) {
              if (typeof queryInfo === "function") {
                callback = queryInfo;
                queryInfo = {};
              }
              const q = Object.assign({}, queryInfo || {});
              const run = async () => {
                const [state, allTabs] = await Promise.all([ensureHostState(false), nativeTabsQuery({})]);
                syncTabMappings(allTabs, state);
                const activeTab = resolveActiveRealTab(allTabs, state);

                const wantsCurrentWin = q.currentWindow === true || q.lastFocusedWindow === true || q.windowId === -2;
                const wantsActive = q.active === true;
                const hasOtherFilters = !!(q.url || q.title || q.status || q.pinned != null || q.audible != null || q.muted != null || q.index != null || q.groupId != null || (typeof q.windowId === "number" && q.windowId >= 0));

                if (wantsActive && !hasOtherFilters) {
                  return activeTab ? [Object.assign({}, activeTab, { active: true, highlighted: true })] : [];
                }

                const nativeQuery = Object.assign({}, q);
                delete nativeQuery.currentWindow;
                delete nativeQuery.lastFocusedWindow;
                delete nativeQuery.active;
                delete nativeQuery.highlighted;
                if (nativeQuery.windowId === -2) delete nativeQuery.windowId;
                if (nativeQuery.windowType === "normal") delete nativeQuery.windowType;

                let matched = Object.keys(nativeQuery).length === 0 ? allTabs : await nativeTabsQuery(nativeQuery);
                if (wantsCurrentWin) {
                  matched = filterBrowserTabs(matched, state);
                }

                matched = matched.map(t => Object.assign({}, t, {
                  active: !!(activeTab && t && t.id === activeTab.id),
                  highlighted: !!(activeTab && t && t.id === activeTab.id)
                }));

                if (q.active === true) matched = matched.filter(t => t.active);
                else if (q.active === false) matched = matched.filter(t => !t.active);
                if (q.highlighted === true) matched = matched.filter(t => t.highlighted);

                return matched;
              };
              const promise = run();
              if (typeof callback === "function") {
                promise.then(res => callback(res));
                return;
              }
              return promise;
            };
            patchedTabsQuery.__mundoPatched = true;
            chrome.tabs.query = patchedTabsQuery;
          }

          if (chrome.tabs && origTabsReload && !chrome.tabs.reload.__mundoPatched) {
            const patchedTabsReload = function(tabId, reloadProperties, callback) {
              if (typeof tabId === "number") return origTabsReload.apply(chrome.tabs, arguments);
              if (typeof tabId === "function") { callback = tabId; reloadProperties = undefined; tabId = undefined; }
              else if (typeof tabId === "object") { callback = reloadProperties; reloadProperties = tabId; tabId = undefined; }
              const run = async () => {
                const [state, allTabs] = await Promise.all([ensureHostState(false), nativeTabsQuery({})]);
                const activeTab = resolveActiveRealTab(allTabs, state);
                if (!activeTab || activeTab.id == null) return;
                return await new Promise(resolve => {
                  try {
                    const p = origTabsReload(activeTab.id, reloadProperties || {}, () => resolve());
                    if (p && typeof p.then === "function") p.then(() => resolve(), () => resolve());
                  } catch (e) { resolve(); }
                });
              };
              const promise = run();
              if (typeof callback === "function") { promise.then(() => callback()); return; }
              return promise;
            };
            patchedTabsReload.__mundoPatched = true;
            chrome.tabs.reload = patchedTabsReload;
          }

          if (chrome.tabs && chrome.tabs.onActivated && chrome.tabs.onActivated.addListener && !chrome.tabs.onActivated.__mundoPatched) {
            chrome.tabs.onActivated.__mundoPatched = true;
            const origAdd = chrome.tabs.onActivated.addListener.bind(chrome.tabs.onActivated);
            const origRem = chrome.tabs.onActivated.removeListener ? chrome.tabs.onActivated.removeListener.bind(chrome.tabs.onActivated) : null;
            const wrappedMap = new WeakMap();
            chrome.tabs.onActivated.addListener = function(fn) {
              if (typeof fn !== "function") return;
              activatedListeners.add(fn);
              const wrapped = async (info) => {
                if (info && typeof info.tabId === "number") {
                  const t = await nativeTabGet(info.tabId);
                  if (!t || isExtensionUrl(t.url) || isExtensionUrl(t.pendingUrl) || (!t.url && !t.pendingUrl)) return;
                }
                fn(info);
              };
              wrappedMap.set(fn, wrapped);
              return origAdd(wrapped);
            };
            if (origRem) {
              chrome.tabs.onActivated.removeListener = function(fn) {
                activatedListeners.delete(fn);
                return origRem(wrappedMap.get(fn) || fn);
              };
            }
          }

          if (chrome.windows && chrome.windows.onFocusChanged && chrome.windows.onFocusChanged.addListener && !chrome.windows.onFocusChanged.__mundoPatched) {
            chrome.windows.onFocusChanged.__mundoPatched = true;
            const origAdd = chrome.windows.onFocusChanged.addListener.bind(chrome.windows.onFocusChanged);
            const origRem = chrome.windows.onFocusChanged.removeListener ? chrome.windows.onFocusChanged.removeListener.bind(chrome.windows.onFocusChanged) : null;
            const wrappedMap = new WeakMap();
            chrome.windows.onFocusChanged.addListener = function(fn) {
              if (typeof fn !== "function") return;
              focusChangedListeners.add(fn);
              const wrapped = async (winId) => {
                if (typeof winId === "number" && winId >= 0) {
                  const tabs = await nativeTabsQuery({ windowId: winId });
                  if (tabs.length > 0 && tabs.every(t => !t || isExtensionUrl(t.url) || isExtensionUrl(t.pendingUrl) || (!t.url && !t.pendingUrl))) return;
                  lastRealFocusedWindowId = winId;
                }
                fn(winId);
              };
              wrappedMap.set(fn, wrapped);
              return origAdd(wrapped);
            };
            if (origRem) {
              chrome.windows.onFocusChanged.removeListener = function(fn) {
                focusChangedListeners.delete(fn);
                return origRem(wrappedMap.get(fn) || fn);
              };
            }
          }

          const buildActiveWindow = async (options) => {
            const [state, allTabs] = await Promise.all([ensureHostState(false), nativeTabsQuery({})]);
            syncTabMappings(allTabs, state);
            const activeTab = resolveActiveRealTab(allTabs, state);
            if (!activeTab) return null;
            const win = {
              id: activeTab.windowId != null ? activeTab.windowId : 1,
              focused: true,
              alwaysOnTop: false,
              incognito: false,
              type: "normal",
              state: "normal"
            };
            if (options && options.populate) {
              win.tabs = filterBrowserTabs(allTabs, state).map(t => Object.assign({}, t, {
                active: t.id === activeTab.id,
                highlighted: t.id === activeTab.id
              }));
            }
            return win;
          };

          if (chrome.windows && origWindowsGetLastFocused && !chrome.windows.getLastFocused.__mundoPatched) {
            const patchedGetLastFocused = function(queryOptions, callback) {
              if (typeof queryOptions === "function") { callback = queryOptions; queryOptions = {}; }
              const run = async () => {
                const win = await buildActiveWindow(queryOptions);
                if (win) return win;
                return await new Promise(r => origWindowsGetLastFocused({}, w => r(w)));
              };
              const p = run();
              if (typeof callback === "function") { p.then(w => callback(w)); return; }
              return p;
            };
            patchedGetLastFocused.__mundoPatched = true;
            chrome.windows.getLastFocused = patchedGetLastFocused;
          }

          if (chrome.windows && origWindowsGetCurrent && !chrome.windows.getCurrent.__mundoPatched) {
            const patchedGetCurrent = function(queryOptions, callback) {
              if (typeof queryOptions === "function") { callback = queryOptions; queryOptions = {}; }
              const run = async () => {
                const win = await buildActiveWindow(queryOptions);
                if (win) return win;
                return await new Promise(r => origWindowsGetCurrent({}, w => r(w)));
              };
              const p = run();
              if (typeof callback === "function") { p.then(w => callback(w)); return; }
              return p;
            };
            patchedGetCurrent.__mundoPatched = true;
            chrome.windows.getCurrent = patchedGetCurrent;
          }

          if (chrome.scripting) {
            if (chrome.scripting.registerContentScripts && chrome.scripting.unregisterContentScripts && !chrome.scripting.registerContentScripts.__mundoPatched) {
              const origRegister = chrome.scripting.registerContentScripts.bind(chrome.scripting);
              const origUnregister = chrome.scripting.unregisterContentScripts.bind(chrome.scripting);
              const patchedRegister = function(scripts, callback) {
                const list = Array.isArray(scripts) ? scripts : [];
                const ids = list.map(s => s && s.id).filter(Boolean);
                const run = async () => {
                  if (ids.length > 0) {
                    try { await origUnregister({ ids }); } catch (e) {}
                  }
                  return await origRegister(scripts);
                };
                const p = run();
                if (typeof callback === "function") {
                  p.then(() => callback(), () => callback());
                  return;
                }
                return p;
              };
              patchedRegister.__mundoPatched = true;
              chrome.scripting.registerContentScripts = patchedRegister;
            }
            if (chrome.scripting.executeScript && !chrome.scripting.executeScript.__mundoPatched) {
              const origExec = chrome.scripting.executeScript.bind(chrome.scripting);
              const recentExecs = new Map();
              const patchedExec = function(injection, callback) {
                const tabId = injection && injection.target && injection.target.tabId;
                const files = injection && Array.isArray(injection.files) ? injection.files.join(",") : "";
                if (tabId != null && files && files.includes("fido2")) {
                  const key = tabId + ":" + files + ":" + ((injection && injection.world) || "");
                  const now = Date.now();
                  const prev = recentExecs.get(key);
                  if (prev && (now - prev < 2000)) {
                    const emptyRes = [];
                    if (typeof callback === "function") {
                      setTimeout(() => callback(emptyRes), 0);
                      return;
                    }
                    return Promise.resolve(emptyRes);
                  }
                  recentExecs.set(key, now);
                }
                return origExec.apply(this, arguments);
              };
              patchedExec.__mundoPatched = true;
              chrome.scripting.executeScript = patchedExec;
            }
          }
          const urlsMatch = (u1, u2) => {
            if (!u1 || !u2) return false;
            if (u1 === u2) return true;
            try {
              const m1 = u1.match(/[?&]singleActionPopout=([^&#]+)/);
              const m2 = u2.match(/[?&]singleActionPopout=([^&#]+)/);
              if (m1 && m2 && m1[1] === m2[1]) return true;
              const s1 = u1.match(/[?&]sessionId=([^&#]+)/);
              const s2 = u2.match(/[?&]sessionId=([^&#]+)/);
              if (s1 && s2 && s1[1] === s2[1]) return true;
              const b1 = u1.split("#")[0];
              const b2 = u2.split("#")[0];
              if (b1 && b2 && b1 === b2 && b1.includes("popup/index.html")) return true;
            } catch (e) {}
            return false;
          };
          if (chrome.windows) {
            if (chrome.windows.create && !chrome.windows.create.__mundoPatched) {
              const origWindowCreate = chrome.windows.create.bind(chrome.windows);
              let createQueue = Promise.resolve();
              const resolveCreatedWindow = async (createData, beforeIds) => {
                const rawUrl = typeof createData?.url === "string"
                  ? createData.url
                  : (Array.isArray(createData?.url) ? createData.url[0] : null);
                const targetUrl = rawUrl && !rawUrl.includes("://") && chrome.runtime && chrome.runtime.getURL
                  ? chrome.runtime.getURL(rawUrl)
                  : rawUrl;
                for (let attempt = 0; attempt < 15; attempt++) {
                  const wins = await new Promise(r => (origWindowsGetAll || chrome.windows.getAll)({ populate: true }, w => r(w || [])));
                  if (targetUrl && origTabsQuery) {
                    const tabs = await nativeTabsQuery({});
                    const matchTab = tabs.find(t => urlsMatch(t.url, targetUrl) || urlsMatch(t.pendingUrl, targetUrl));
                    if (matchTab && matchTab.windowId != null) {
                      const w = wins.find(x => x.id === matchTab.windowId);
                      if (w) return w;
                      return {
                        id: matchTab.windowId,
                        focused: true,
                        alwaysOnTop: false,
                        incognito: false,
                        type: createData?.type || "popup",
                        state: "normal",
                        tabs: [matchTab]
                      };
                    }
                  }
                  const newWin = wins.find(w => !beforeIds.has(w.id));
                  if (newWin) return newWin;
                  await new Promise(r => setTimeout(r, 30));
                }
                return {
                  id: -1,
                  focused: true,
                  alwaysOnTop: false,
                  incognito: false,
                  type: createData?.type || "popup",
                  state: "normal",
                  tabs: []
                };
              };
              const patchedWindowCreate = function(createData, callback) {
                if (typeof createData === "function") {
                  callback = createData;
                  createData = {};
                }
                const run = async () => {
                  const beforeWins = await new Promise(r => (origWindowsGetAll || chrome.windows.getAll)({}, w => r(w || [])));
                  const beforeIds = new Set(beforeWins.map(w => w.id));
                  const safeData = Object.assign({}, createData || {});
                  delete safeData.left;
                  delete safeData.top;
                  delete safeData.width;
                  delete safeData.height;
                  const rawResult = await new Promise(r => {
                    try {
                      origWindowCreate(safeData, w => r(w));
                    } catch (e) {
                      r(undefined);
                    }
                  });
                  if (rawResult && typeof rawResult.id === "number") return rawResult;
                  return await resolveCreatedWindow(createData, beforeIds);
                };
                const promise = createQueue.then(run, run);
                createQueue = promise.catch(() => {});
                if (typeof callback === "function") {
                  promise.then(w => callback(w));
                  return;
                }
                return promise;
              };
              patchedWindowCreate.__mundoPatched = true;
              chrome.windows.create = patchedWindowCreate;
            }
            if (chrome.windows.update && !chrome.windows.update.__mundoPatched) {
              const origWindowUpdate = chrome.windows.update.bind(chrome.windows);
              const patchedWindowUpdate = function(winId, updateInfo, callback) {
                let called = false;
                const safeCb = (w) => {
                  if (!called) {
                    called = true;
                    if (typeof callback === "function") {
                      try { callback(w || { id: winId }); } catch (e) {}
                    }
                  }
                };
                setTimeout(() => safeCb({ id: winId }), 150);
                try {
                  const res = origWindowUpdate(winId, updateInfo, safeCb);
                  if (res && typeof res.then === "function") {
                    return Promise.race([res, new Promise(r => setTimeout(() => r({ id: winId }), 150))]);
                  }
                } catch (e) {
                  safeCb({ id: winId });
                }
              };
              patchedWindowUpdate.__mundoPatched = true;
              chrome.windows.update = patchedWindowUpdate;
            }
            if (chrome.windows.remove && !chrome.windows.remove.__mundoPatched) {
              const origWindowRemove = chrome.windows.remove.bind(chrome.windows);
              const patchedWindowRemove = function(winId, callback) {
                let called = false;
                const safeCb = () => {
                  if (!called) {
                    called = true;
                    if (typeof callback === "function") {
                      try { callback(); } catch (e) {}
                    }
                  }
                };
                setTimeout(safeCb, 150);
                try {
                  const res = origWindowRemove(winId, safeCb);
                  if (res && typeof res.then === "function") {
                    return Promise.race([res, new Promise(r => setTimeout(r, 150))]);
                  }
                } catch (e) {
                  safeCb();
                }
              };
              patchedWindowRemove.__mundoPatched = true;
              chrome.windows.remove = patchedWindowRemove;
            }
          }
          if (chrome.tabs && chrome.tabs.create && !chrome.tabs.create.__mundoPatched) {
            const origTabCreate = chrome.tabs.create.bind(chrome.tabs);
            const resolveCreatedTab = async (createProperties, beforeTabIds) => {
              const rawUrl = createProperties?.url;
              const targetUrl = rawUrl && !rawUrl.includes("://") && chrome.runtime && chrome.runtime.getURL
                ? chrome.runtime.getURL(rawUrl)
                : rawUrl;
              for (let attempt = 0; attempt < 15; attempt++) {
                const tabs = await nativeTabsQuery({});
                if (targetUrl) {
                  const matchTab = tabs.find(t => urlsMatch(t.url, targetUrl) || urlsMatch(t.pendingUrl, targetUrl));
                  if (matchTab) return matchTab;
                }
                const newTab = tabs.find(t => t.id != null && !beforeTabIds.has(t.id));
                if (newTab) return newTab;
                await new Promise(r => setTimeout(r, 30));
              }
              return { id: -1, windowId: -1, index: 0, active: true, highlighted: true, pinned: false, incognito: false, url: targetUrl || "about:blank" };
            };
            const patchedTabCreate = function(createProperties, callback) {
              if (typeof createProperties === "function") {
                callback = createProperties;
                createProperties = {};
              }
              const run = async () => {
                const beforeTabs = await nativeTabsQuery({});
                const beforeIds = new Set(beforeTabs.map(t => t.id).filter(id => id != null));
                const rawResult = await new Promise(r => {
                  try {
                    origTabCreate(createProperties || {}, t => r(t));
                  } catch (e) {
                    r(undefined);
                  }
                });
                if (rawResult && typeof rawResult.id === "number") return rawResult;
                return await resolveCreatedTab(createProperties, beforeIds);
              };
              const promise = run();
              if (typeof callback === "function") {
                promise.then(t => callback(t));
                return;
              }
              return promise;
            };
            patchedTabCreate.__mundoPatched = true;
            chrome.tabs.create = patchedTabCreate;
          }
        })();
        /* MUNDO_WV2_EXTENSION_SHIM_END */
        """;

    private readonly ExtensionDownloader _downloader;
    private readonly string _extensionsPath;
    private readonly ExtensionBridge _bridge = new();

    public event Action<string?>? ActionStateChanged
    {
        add => _bridge.ActionStateChanged += value;
        remove => _bridge.ActionStateChanged -= value;
    }

    public ExtensionService(ExtensionDownloader downloader)
    {
        _downloader = downloader;
        _extensionsPath = Path.Combine(AppRuntime.LocalDataDirectory, "Extensions");
        Directory.CreateDirectory(_extensionsPath);
    }

    public void PrepareInstalledExtensions()
    {
        _bridge.Start();
        EnsureAllInstalledExtensionsPatched(_extensionsPath, _bridge.GetBridgeConfigJson());
    }

    public void UpdateActiveTab(int? activeTabKey, string? activeUrl, string? activeTitle, IReadOnlyList<BridgeTabSnapshot> openTabs)
    {
        _bridge.UpdateActiveTab(activeTabKey, activeUrl, activeTitle, openTabs);
    }

    public void ClearTabBadges(int tabKey)
    {
        _bridge.ClearTabBadges(tabKey);
    }

    public void UpdateTabNavigatingUrl(int tabKey, string navigatingUrl)
    {
        _bridge.UpdateTabNavigatingUrl(tabKey, navigatingUrl);
    }

    public void ClearTabState(int tabKey)
    {
        _bridge.ClearTabState(tabKey);
    }

    public void NotifyActionClicked(string extensionId)
    {
        _bridge.NotifyActionClicked(extensionId);
    }

    public ExtensionBadgeSnapshot GetEffectiveBadgeState(string extensionId, int? activeTabKey)
    {
        return _bridge.GetEffectiveBadgeState(extensionId, activeTabKey);
    }

    public string GetPopupBootstrapScript()
    {
        return _bridge.GetPopupBootstrapScript();
    }

    public void Dispose()
    {
        _bridge.Dispose();
    }

    public static void EnsureAllInstalledExtensionsPatched(string extensionsRootPath, string? bridgeConfigJson = null)
    {
        try
        {
            if (!Directory.Exists(extensionsRootPath))
                return;

            foreach (var dir in Directory.GetDirectories(extensionsRootPath))
            {
                if (IsTemporaryOrDeletedDirectory(dir))
                    continue;

                var manifestPath = Path.Combine(dir, "manifest.json");
                if (!IsReadableJsonFile(manifestPath))
                    continue;

                try
                {
                    if (!string.IsNullOrEmpty(bridgeConfigJson))
                        WriteBridgeConfig(dir, bridgeConfigJson);

                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                    EnsureExtensionCompatibilityShim(dir, doc.RootElement);
                }
                catch
                {
                    // Ignore malformed extension manifests
                }
            }
        }
        catch
        {
            // Ignore directory enumeration errors
        }
    }

    public static void WriteBridgeConfig(string extensionDir, string bridgeConfigJson)
    {
        try
        {
            File.WriteAllText(Path.Combine(extensionDir, BridgeConfigFileName), bridgeConfigJson);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to write bridge config in {extensionDir}: {ex.Message}");
        }
    }

    public static bool IsExtensionPopupUri(string? uri, IEnumerable<ExtensionInfo>? installedExtensions = null)
    {
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            return false;

        if (uri.Contains("uilocation=popout", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("uilocation=popup", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("singleActionPopout=", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("#/fido2", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("/popup/", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("/popup.html", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("/notification/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (installedExtensions != null)
        {
            string baseUri = StripQueryAndHash(uri);
            foreach (var ext in installedExtensions)
            {
                if (string.IsNullOrWhiteSpace(ext.PopupUrl))
                    continue;

                if (baseUri.Equals(StripQueryAndHash(ext.PopupUrl), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static string StripQueryAndHash(string url)
    {
        int qIdx = url.IndexOfAny(['?', '#']);
        return qIdx >= 0 ? url[..qIdx] : url;
    }

    public async Task<List<ExtensionInfo>> LoadExtensionsAsync(CoreWebView2Profile profile)
    {
        var loadedExtensions = new List<ExtensionInfo>();
        if (!Directory.Exists(_extensionsPath)) return loadedExtensions;

        CleanupDeletedDirectories();

        var exts = await profile.GetBrowserExtensionsAsync();
        
        foreach (var ext in exts)
        {
            var extName = ext.Name ?? "Extension";
            if (!ext.IsEnabled || extName.Contains("Microsoft")) continue;

            string? matchedDir = null;
            string? matchedStoreId = null;
            JsonElement? matchedRoot = null;
            JsonDocument? matchedDoc = null;

            if (Directory.Exists(_extensionsPath))
            {
                var directExtensionDirectory = Path.Combine(_extensionsPath, ext.Id);
                IEnumerable<string> candidateDirectories = Directory.Exists(directExtensionDirectory)
                    ? [directExtensionDirectory]
                    : Directory.EnumerateDirectories(_extensionsPath);

                foreach (var dir in candidateDirectories)
                {
                    if (IsTemporaryOrDeletedDirectory(dir))
                        continue;

                    var manifestPath = Path.Combine(dir, "manifest.json");
                    if (!IsReadableJsonFile(manifestPath)) continue;

                    try
                    {
                        var json = await File.ReadAllTextAsync(manifestPath);
                        var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;

                        if (MatchesManifest(dir, root, ext.Id, ext.Name))
                        {
                            matchedDir = dir;
                            matchedStoreId = Path.GetFileName(dir);
                            matchedDoc = doc;
                            matchedRoot = root;
                            break;
                        }

                        doc.Dispose();
                    }
                    catch
                    {
                        // Ignore individual manifest parsing errors
                    }
                }
            }

            // If the folder on disk was deleted or uninstalled, purge orphaned extension from profile
            if (matchedDir == null || !Directory.Exists(matchedDir))
            {
                try
                {
                    System.Diagnostics.Debug.WriteLine($"[ExtensionService] Purging orphaned extension {ext.Id} ({ext.Name}) from profile.");
                    await ext.RemoveAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to purge orphaned extension {ext.Id}: {ex.Message}");
                }
                continue;
            }

            var info = new ExtensionInfo(ext.Id, extName, true, matchedStoreId, matchedDir);

            if (matchedRoot.HasValue)
            {
                bool wasPatched = false;
                try
                {
                    _bridge.Start();
                    WriteBridgeConfig(matchedDir, _bridge.GetBridgeConfigJson());
                    wasPatched = EnsureExtensionCompatibilityShim(matchedDir, matchedRoot.Value);
                    ProcessManifest(matchedRoot.Value, matchedDir, ext.Id, info);
                }
                finally
                {
                    matchedDoc?.Dispose();
                }

                if (wasPatched)
                {
                    try
                    {
                        await profile.AddBrowserExtensionAsync(matchedDir);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to reload patched extension {ext.Id}: {ex.Message}");
                    }
                }
            }

            loadedExtensions.Add(info);
        }
        return loadedExtensions;
    }

    public async Task<ExtensionInfo> InstallExtensionAsync(string extensionId, CoreWebView2Profile profile)
    {
        var path = await _downloader.DownloadAndExtractExtension(extensionId);
        var manifestPath = Path.Combine(path, "manifest.json");
        JsonDocument? manifestDoc = null;

        if (IsReadableJsonFile(manifestPath))
        {
            try
            {
                _bridge.Start();
                WriteBridgeConfig(path, _bridge.GetBridgeConfigJson());
                var json = await File.ReadAllTextAsync(manifestPath);
                manifestDoc = JsonDocument.Parse(json);
                EnsureExtensionCompatibilityShim(path, manifestDoc.RootElement);
            }
            catch { }
        }

        try
        {
            var extension = await profile.AddBrowserExtensionAsync(path);
            if (extension == null) throw new InvalidOperationException("Failed to load extension into profile after download.");

            var info = new ExtensionInfo(extension.Id, extension.Name, true, extensionId, path);
            if (manifestDoc != null)
            {
                try
                {
                    ProcessManifest(manifestDoc.RootElement, path, extension.Id, info);
                }
                catch { }
            }

            return info;
        }
        finally
        {
            manifestDoc?.Dispose();
        }
    }

    public async Task RemoveExtensionAsync(ExtensionInfo info, CoreWebView2Profile profile)
    {
        await RemoveExtensionInternalAsync(info.Id, info.StoreId, info.FolderPath, profile);
    }

    public async Task RemoveExtensionAsync(string extensionId, CoreWebView2Profile profile)
    {
        await RemoveExtensionInternalAsync(extensionId, null, null, profile);
    }

    private async Task RemoveExtensionInternalAsync(string? extensionId, string? storeId, string? folderPath, CoreWebView2Profile profile)
    {
        if (string.IsNullOrWhiteSpace(extensionId) && string.IsNullOrWhiteSpace(storeId) && string.IsNullOrWhiteSpace(folderPath))
            return;

        // 1. Remove from WebView2 profile
        try
        {
            var exts = await profile.GetBrowserExtensionsAsync();
            foreach (var ext in exts)
            {
                bool shouldRemove = false;

                if (!string.IsNullOrEmpty(extensionId) && ext.Id.Equals(extensionId, StringComparison.OrdinalIgnoreCase))
                    shouldRemove = true;
                else if (!string.IsNullOrEmpty(storeId) && ext.Id.Equals(storeId, StringComparison.OrdinalIgnoreCase))
                    shouldRemove = true;
                else if (!string.IsNullOrEmpty(storeId) && Directory.Exists(_extensionsPath))
                {
                    var candidateDir = Path.Combine(_extensionsPath, storeId);
                    if (Directory.Exists(candidateDir) && MatchesExtensionDirectory(candidateDir, ext))
                    {
                        shouldRemove = true;
                    }
                }
                else if (!string.IsNullOrEmpty(extensionId) && Directory.Exists(_extensionsPath))
                {
                    var candidateDir = Path.Combine(_extensionsPath, extensionId);
                    if (Directory.Exists(candidateDir) && MatchesExtensionDirectory(candidateDir, ext))
                    {
                        shouldRemove = true;
                    }
                }

                if (shouldRemove)
                {
                    try
                    {
                        await ext.RemoveAsync();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to remove browser extension from profile: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to get extensions from profile during remove: {ex.Message}");
        }

        // 2. Identify and delete directory from disk
        var directoriesToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(folderPath) && Directory.Exists(folderPath))
        {
            directoriesToDelete.Add(folderPath);
        }

        if (!string.IsNullOrEmpty(storeId))
        {
            var storeDir = Path.Combine(_extensionsPath, storeId);
            if (Directory.Exists(storeDir))
                directoriesToDelete.Add(storeDir);
        }

        if (!string.IsNullOrEmpty(extensionId))
        {
            var idDir = Path.Combine(_extensionsPath, extensionId);
            if (Directory.Exists(idDir))
                directoriesToDelete.Add(idDir);
        }

        if (Directory.Exists(_extensionsPath))
        {
            foreach (var dir in Directory.EnumerateDirectories(_extensionsPath))
            {
                if (IsTemporaryOrDeletedDirectory(dir))
                    continue;

                var dirName = Path.GetFileName(dir);
                if (dirName.Equals(extensionId, StringComparison.OrdinalIgnoreCase) ||
                    dirName.Equals(storeId, StringComparison.OrdinalIgnoreCase))
                {
                    directoriesToDelete.Add(dir);
                }
            }
        }

        foreach (var dir in directoriesToDelete)
        {
            DeleteDirectorySafely(dir);
        }
    }

    private static bool MatchesExtensionDirectory(string dir, CoreWebView2BrowserExtension ext)
    {
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (!IsReadableJsonFile(manifestPath)) return false;

        try
        {
            var json = File.ReadAllText(manifestPath);
            using var doc = JsonDocument.Parse(json);
            return MatchesManifest(dir, doc.RootElement, ext.Id, ext.Name);
        }
        catch { }

        return false;
    }

    private static void DeleteDirectorySafely(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ExtensionService] Direct delete failed for {dir}: {ex.Message}, attempting rename delete.");
            try
            {
                var tempDeleted = dir + ".deleted_" + Guid.NewGuid().ToString("N");
                Directory.Move(dir, tempDeleted);
                try { Directory.Delete(tempDeleted, recursive: true); } catch { }
            }
            catch (Exception moveEx)
            {
                System.Diagnostics.Debug.WriteLine($"[ExtensionService] Rename delete failed for {dir}: {moveEx.Message}");
            }
        }
    }

    private void CleanupDeletedDirectories()
    {
        try
        {
            if (!Directory.Exists(_extensionsPath)) return;
            foreach (var dir in Directory.EnumerateDirectories(_extensionsPath))
            {
                if (IsTemporaryOrDeletedDirectory(dir))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
        }
        catch { }
    }

    private static bool IsTemporaryOrDeletedDirectory(string dir)
    {
        return dir.Contains(".deleted_") || dir.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || dir.EndsWith(".bak", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesManifest(string extensionDir, JsonElement root, string extensionId, string? extensionName)
    {
        if (extensionId.Equals(Path.GetFileName(extensionDir), StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrWhiteSpace(extensionName))
            return false;

        var manifestName = root.TryGetProperty("name", out var n) ? n.GetString() : null;
        foreach (var candidate in ResolveLocalizedNames(manifestName, extensionDir, root))
        {
            if (extensionName.Contains(candidate, StringComparison.OrdinalIgnoreCase)
                || candidate.Contains(extensionName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var shortName = root.TryGetProperty("short_name", out var sn) ? sn.GetString() : null;
        foreach (var candidate in ResolveLocalizedNames(shortName, extensionDir, root))
        {
            if (extensionName.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static IEnumerable<string> ResolveLocalizedNames(string? name, string extensionDir, JsonElement root)
    {
        if (string.IsNullOrWhiteSpace(name))
            yield break;

        if (!name.StartsWith("__MSG_", StringComparison.Ordinal) || !name.EndsWith("__", StringComparison.Ordinal))
        {
            yield return name;
            yield break;
        }

        var key = name[6..^2];
        var localesPath = ResolveExtensionPath(extensionDir, "_locales");
        if (localesPath == null || !Directory.Exists(localesPath))
        {
            yield return name;
            yield break;
        }

        var uiCulture = CultureInfo.CurrentUICulture;
        var defaultLocale = root.TryGetProperty("default_locale", out var locale) ? (locale.GetString() ?? "en") : "en";
        var seenLocales = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var yieldedAny = false;

        string[] searchLocales =
        [
            uiCulture.Name.Replace('-', '_'),
            uiCulture.TwoLetterISOLanguageName,
            defaultLocale,
            "fr",
            "en_US",
            "en"
        ];

        foreach (var loc in searchLocales)
        {
            if (string.IsNullOrWhiteSpace(loc) || !seenLocales.Add(loc))
                continue;

            var msgPath = ResolveExtensionPath(extensionDir, Path.Combine("_locales", loc, "messages.json"));
            if (msgPath == null || !File.Exists(msgPath))
                continue;

            var val = GetMessageValue(msgPath, key);
            if (!string.IsNullOrWhiteSpace(val))
            {
                yieldedAny = true;
                yield return val;
            }
        }

        if (!yieldedAny)
            yield return name;
    }

    private static string? GetMessageValue(string messagesPath, string key)
    {
        try
        {
            if (!IsReadableJsonFile(messagesPath))
                return null;

            var json = File.ReadAllText(messagesPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(key, out var msgObj) && msgObj.TryGetProperty("message", out var msg))
                return msg.GetString();

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.Object
                    && prop.Value.TryGetProperty("message", out var ciMsg))
                {
                    return ciMsg.GetString();
                }
            }
        }
        catch { }
        return null;
    }

    private static bool IsReadableJsonFile(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length <= MaxJsonFileBytes;
        }
        catch
        {
            return false;
        }
    }

    private static void ProcessManifest(JsonElement root, string extensionDir, string extensionId, ExtensionInfo info)
    {
        string? popupPath = null;
        if (root.TryGetProperty("action", out var action) && action.TryGetProperty("default_popup", out var dp1)) popupPath = dp1.GetString();
        else if (root.TryGetProperty("browser_action", out var bAction) && bAction.TryGetProperty("default_popup", out var dp2)) popupPath = dp2.GetString();
        
        if (!string.IsNullOrEmpty(popupPath))
            info.PopupUrl = $"chrome-extension://{extensionId}/{popupPath.TrimStart('/')}";
            
        string? iconPath = null;
        if (root.TryGetProperty("icons", out var icons))
            iconPath = GetBestIconPath(icons);
        else if (root.TryGetProperty("action", out var actionForIcon) && actionForIcon.TryGetProperty("default_icon", out var actionIcons))
            iconPath = GetBestIconPath(actionIcons);
        else if (root.TryGetProperty("browser_action", out var browserActionForIcon) && browserActionForIcon.TryGetProperty("default_icon", out var browserActionIcons))
            iconPath = GetBestIconPath(browserActionIcons);
            
        if (!string.IsNullOrEmpty(iconPath))
        {
            var fullIconPath = ResolveExtensionPath(extensionDir, iconPath);
            if (fullIconPath != null && File.Exists(fullIconPath))
            {
                var bitmap = TryLoadBitmapImage(fullIconPath);
                if (bitmap != null)
                {
                    info.IconPath = fullIconPath;
                    info.DefaultIconSource = bitmap;
                    info.IconSource = bitmap;
                }
            }
        }
    }

    public static System.Windows.Media.ImageSource? TryLoadExtensionIcon(string? extensionDir, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(extensionDir) || string.IsNullOrWhiteSpace(relativePath))
            return null;

        var fullPath = ResolveExtensionPath(extensionDir, relativePath);
        if (fullPath == null || !File.Exists(fullPath))
            return null;

        return TryLoadBitmapImage(fullPath);
    }

    private static System.Windows.Media.Imaging.BitmapImage? TryLoadBitmapImage(string fullPath)
    {
        try
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(fullPath);
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveExtensionPath(string extensionDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        var root = EnsureTrailingDirectorySeparator(Path.GetFullPath(extensionDir));
        var normalizedRelativePath = relativePath
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        var fullPath = Path.GetFullPath(Path.Combine(root, normalizedRelativePath));
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath : null;
    }

    private static string EnsureTrailingDirectorySeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private static string? GetBestIconPath(JsonElement icons)
    {
        if (icons.ValueKind == JsonValueKind.String) return icons.GetString();
        if (icons.ValueKind == JsonValueKind.Object)
        {
            string[] sizes = ["128", "48", "32", "16"];
            foreach (var size in sizes)
            {
                if (icons.TryGetProperty(size, out var path))
                    return path.GetString();
            }
            return icons.EnumerateObject().FirstOrDefault().Value.GetString();
        }
        return null;
    }

    public static bool EnsureExtensionCompatibilityShim(string extensionDir, JsonElement manifestRoot)
    {
        bool patchedAny = false;

        try
        {
            if (!manifestRoot.TryGetProperty("background", out var bg) || bg.ValueKind != JsonValueKind.Object)
                return false;

            if (bg.TryGetProperty("service_worker", out var swProp) && swProp.ValueKind == JsonValueKind.String)
            {
                var swPath = ResolveExtensionPath(extensionDir, swProp.GetString() ?? string.Empty);
                if (EnsureExtensionScriptPatched(swPath))
                    patchedAny = true;
            }

            if (bg.TryGetProperty("scripts", out var scriptsProp) && scriptsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var scriptItem in scriptsProp.EnumerateArray())
                {
                    if (scriptItem.ValueKind != JsonValueKind.String)
                        continue;

                    var scriptPath = ResolveExtensionPath(extensionDir, scriptItem.GetString() ?? string.Empty);
                    if (EnsureExtensionScriptPatched(scriptPath))
                        patchedAny = true;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to apply compatibility shim in {extensionDir}: {ex.Message}");
        }

        return patchedAny;
    }

    private static bool EnsureExtensionScriptPatched(string? scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
            return false;

        try
        {
            var content = File.ReadAllText(scriptPath);
            if (content.Contains(WebView2ExtensionShimMarker, StringComparison.Ordinal))
                return false;

            content = StripLegacyExtensionShim(content);
            File.WriteAllText(scriptPath, WebView2ExtensionShimScript + "\n" + content);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ExtensionService] Failed to patch extension script {scriptPath}: {ex.Message}");
            return false;
        }
    }

    private static string StripLegacyExtensionShim(string content)
    {
        int endMarkerIdx = content.IndexOf(WebView2ExtensionShimEndMarker, StringComparison.Ordinal);
        if (endMarkerIdx >= 0)
        {
            return content[(endMarkerIdx + WebView2ExtensionShimEndMarker.Length)..].TrimStart('\r', '\n');
        }

        int v1Idx = content.IndexOf(LegacyShimMarkerV1, StringComparison.Ordinal);
        if (v1Idx >= 0)
        {
            int patchTabIdx = content.IndexOf("chrome.tabs.create = patchedTabCreate;", v1Idx, StringComparison.Ordinal);
            if (patchTabIdx >= 0)
            {
                int iifeEnd = content.IndexOf("})();", patchTabIdx, StringComparison.Ordinal);
                if (iifeEnd >= 0)
                {
                    return content[(iifeEnd + "})();".Length)..].TrimStart('\r', '\n');
                }
            }
        }

        return content;
    }
}

