using System.Text.Json;
using Microsoft.Web.WebView2.Wpf;
using MundoBrowser.ViewModels;

namespace MundoBrowser;

public partial class MainWindow
{
    internal const string MediaObserverInitScript = """
        (function() {
            if (!window.__mundoMediaObserverInstalled) {
                window.__mundoMediaObserverInstalled = true;
                const isTopFrame = window === window.top;
                const trackedMedia = new Set();
                const seenTrackedMedia = new WeakSet();
                const attachedDetachedMedia = new WeakSet();
                let lastPlayedMedia = null;
                let positionState = null;
                let seekToHandler = null;
                let lastTimeUpdate = 0;
                let lastPostTime = 0;
                let lastHadMedia = false;
                let tickTimer = null;

                const getLivePositionStatePos = (ps, isPaused) => {
                    if (!ps) return 0;
                    let pos = ps.position;
                    if (!isPaused && !ps.paused && ps.playbackRate > 0) {
                        pos += ((performance.now() - ps.updatedAt) / 1000) * ps.playbackRate;
                    }
                    if (Number.isFinite(ps.duration) && ps.duration > 0) {
                        return Math.max(0, Math.min(pos, ps.duration));
                    }
                    return Math.max(0, pos);
                };

                const syncPositionStatePause = (paused) => {
                    if (!positionState) return;
                    const now = performance.now();
                    if (paused && !positionState.paused) {
                        positionState.position = getLivePositionStatePos(positionState, false);
                        positionState.updatedAt = now;
                        positionState.paused = true;
                    } else if (!paused && positionState.paused) {
                        positionState.updatedAt = now;
                        positionState.paused = false;
                    }
                };

                const collectMedia = () => {
                    const list = [];
                    const seen = new Set();
                    const domNodes = document.querySelectorAll('video, audio');
                    for (let i = 0; i < domNodes.length; i++) {
                        seen.add(domNodes[i]);
                        list.push(domNodes[i]);
                    }
                    for (const ref of trackedMedia) {
                        const el = ref.deref();
                        if (!el) {
                            trackedMedia.delete(ref);
                            continue;
                        }
                        if (!seen.has(el)) {
                            seen.add(el);
                            list.push(el);
                        }
                    }
                    return list;
                };

                const scoreMedia = (el, lastEl) => {
                    if (!el) return -1;
                    const playing = !el.paused && !el.ended && el.readyState > 0;
                    const audible = !el.muted && el.volume > 0;
                    const finiteDur = Number.isFinite(el.duration) && el.duration > 0;
                    let score = 0;
                    if (playing) score += 1000;
                    if (playing && audible) score += 500;
                    if (el === lastEl) score += 200;
                    if (finiteDur) score += 100;
                    if (el.currentTime > 0) score += 50;
                    if (el.readyState > 0) score += 10;
                    return score;
                };

                const pickActiveMedia = () => {
                    const list = collectMedia();
                    if (list.length === 0) return null;
                    const lastEl = lastPlayedMedia ? lastPlayedMedia.deref() : null;
                    let best = null;
                    let bestScore = -1;
                    for (let i = 0; i < list.length; i++) {
                        const s = scoreMedia(list[i], lastEl);
                        if (s > bestScore) {
                            bestScore = s;
                            best = list[i];
                        }
                    }
                    return best;
                };

                const getMediaState = () => {
                    const media = pickActiveMedia();
                    const ms = navigator.mediaSession;
                    const hasMetadata = Boolean(ms && ms.metadata && (ms.metadata.title || ms.metadata.artist));
                    const hasValidPosState = Boolean(positionState && Number.isFinite(positionState.duration) && positionState.duration > 0);

                    if (!media && !hasMetadata && !hasValidPosState) {
                        return { type: 'mediaState', hasMedia: false };
                    }

                    let title = document.title || '';
                    let artist = '';
                    if (ms && ms.metadata) {
                        title = ms.metadata.title || title;
                        artist = ms.metadata.artist || '';
                    }

                    const msPlayback = ms ? ms.playbackState : 'none';
                    let isPaused;
                    if (media) {
                        isPaused = Boolean(media.paused || media.ended);
                    } else if (msPlayback === 'paused') {
                        isPaused = true;
                    } else if (msPlayback === 'playing') {
                        isPaused = false;
                    } else {
                        isPaused = positionState ? positionState.paused : false;
                    }

                    const mediaDur = media && Number.isFinite(media.duration) && media.duration > 0 ? media.duration : 0;
                    const mediaPos = media && Number.isFinite(media.currentTime) && media.currentTime >= 0 ? media.currentTime : 0;

                    let duration = 0;
                    let position = 0;
                    if (hasValidPosState) {
                        duration = positionState.duration;
                        if (media && mediaDur > 0 && Math.abs(mediaDur - duration) <= 2) {
                            position = Math.min(mediaPos, duration);
                        } else {
                            position = getLivePositionStatePos(positionState, isPaused);
                        }
                    } else if (media) {
                        duration = mediaDur;
                        position = duration > 0 ? Math.min(mediaPos, duration) : mediaPos;
                    }

                    return {
                        type: 'mediaState',
                        hasMedia: true,
                        title: title,
                        artist: artist,
                        position: Number.isFinite(position) ? position : 0,
                        duration: Number.isFinite(duration) ? duration : 0,
                        paused: isPaused,
                        muted: media ? Boolean(media.muted) : false
                    };
                };

                const updateTickTimer = (state) => {
                    const needsTick = Boolean(state.hasMedia && !state.paused && positionState && Number.isFinite(positionState.duration) && positionState.duration > 0);
                    if (needsTick && !tickTimer) {
                        tickTimer = setInterval(() => {
                            if (performance.now() - lastPostTime >= 900) {
                                sendMediaState(false);
                            }
                        }, 1000);
                    } else if (!needsTick && tickTimer) {
                        clearInterval(tickTimer);
                        tickTimer = null;
                    }
                };

                const sendMediaState = (force) => {
                    try {
                        if (!window.chrome || !window.chrome.webview) return;
                        const state = getMediaState();
                        updateTickTimer(state);
                        if (!state.hasMedia) {
                            if (isTopFrame && (lastHadMedia || force)) {
                                lastHadMedia = false;
                                lastPostTime = performance.now();
                                window.chrome.webview.postMessage(state);
                            }
                            return;
                        }
                        lastHadMedia = true;
                        lastPostTime = performance.now();
                        window.chrome.webview.postMessage(state);
                    } catch (e) {}
                };

                const onMediaEvent = (e) => {
                    const target = e && e.target;
                    if (!(target instanceof HTMLMediaElement)) return;
                    if (e.type === 'play' || e.type === 'playing') {
                        lastPlayedMedia = new WeakRef(target);
                        syncPositionStatePause(false);
                    } else if (e.type === 'pause' || e.type === 'ended' || e.type === 'waiting') {
                        if (target === pickActiveMedia()) {
                            syncPositionStatePause(true);
                        }
                    } else if (e.type === 'emptied') {
                        if (target === pickActiveMedia() && positionState && (performance.now() - positionState.updatedAt > 500)) {
                            positionState = null;
                        }
                    }
                    sendMediaState(false);
                };

                const onTimeUpdate = (e) => {
                    if (!e || !(e.target instanceof HTMLMediaElement)) return;
                    const now = performance.now();
                    if (now - lastTimeUpdate >= 1000) {
                        lastTimeUpdate = now;
                        sendMediaState(false);
                    }
                };

                const mediaEvents = ['play', 'playing', 'pause', 'waiting', 'volumechange', 'loadedmetadata', 'durationchange', 'seeked', 'ended', 'emptied'];

                const registerMediaElement = (el) => {
                    if (!(el instanceof HTMLMediaElement)) return;
                    lastPlayedMedia = new WeakRef(el);
                    if (!seenTrackedMedia.has(el)) {
                        seenTrackedMedia.add(el);
                        trackedMedia.add(new WeakRef(el));
                    }
                    if (!el.isConnected && !attachedDetachedMedia.has(el)) {
                        attachedDetachedMedia.add(el);
                        for (let i = 0; i < mediaEvents.length; i++) {
                            el.addEventListener(mediaEvents[i], onMediaEvent);
                        }
                        el.addEventListener('timeupdate', onTimeUpdate);
                    }
                };

                if (typeof HTMLMediaElement !== 'undefined' && HTMLMediaElement.prototype && typeof HTMLMediaElement.prototype.play === 'function') {
                    const origPlay = HTMLMediaElement.prototype.play;
                    HTMLMediaElement.prototype.play = function() {
                        try { registerMediaElement(this); } catch (e) {}
                        return origPlay.apply(this, arguments);
                    };
                }

                if (typeof MediaSession !== 'undefined' && MediaSession.prototype) {
                    if (typeof MediaSession.prototype.setPositionState === 'function') {
                        const origSetPositionState = MediaSession.prototype.setPositionState;
                        MediaSession.prototype.setPositionState = function(state) {
                            const res = origSetPositionState.apply(this, arguments);
                            try {
                                if (!state || (state.duration === undefined && state.position === undefined)) {
                                    positionState = null;
                                } else if (Number.isFinite(state.duration) && state.duration > 0) {
                                    const rate = Number.isFinite(state.playbackRate) ? state.playbackRate : 1;
                                    const pos = Number.isFinite(state.position) ? state.position : 0;
                                    const activeMedia = pickActiveMedia();
                                    const isCurrentlyPaused = this.playbackState === 'paused'
                                        || (this.playbackState !== 'playing' && activeMedia ? Boolean(activeMedia.paused || activeMedia.ended) : false);
                                    positionState = {
                                        duration: state.duration,
                                        position: Math.max(0, Math.min(pos, state.duration)),
                                        playbackRate: rate,
                                        updatedAt: performance.now(),
                                        paused: isCurrentlyPaused || rate === 0
                                    };
                                } else {
                                    positionState = null;
                                }
                                sendMediaState(false);
                            } catch (e) {}
                            return res;
                        };
                    }

                    if (typeof MediaSession.prototype.setActionHandler === 'function') {
                        const origSetActionHandler = MediaSession.prototype.setActionHandler;
                        MediaSession.prototype.setActionHandler = function(action, handler) {
                            const res = origSetActionHandler.apply(this, arguments);
                            try {
                                if (action === 'seekto') {
                                    seekToHandler = typeof handler === 'function' ? handler : null;
                                }
                            } catch (e) {}
                            return res;
                        };
                    }

                    const pbDesc = Object.getOwnPropertyDescriptor(MediaSession.prototype, 'playbackState');
                    if (pbDesc && pbDesc.configurable && pbDesc.set && pbDesc.get) {
                        Object.defineProperty(MediaSession.prototype, 'playbackState', {
                            configurable: true,
                            enumerable: pbDesc.enumerable,
                            get: pbDesc.get,
                            set: function(val) {
                                pbDesc.set.call(this, val);
                                try {
                                    if (val === 'paused') syncPositionStatePause(true);
                                    else if (val === 'playing') syncPositionStatePause(false);
                                    sendMediaState(false);
                                } catch (e) {}
                            }
                        });
                    }

                    const mdDesc = Object.getOwnPropertyDescriptor(MediaSession.prototype, 'metadata');
                    if (mdDesc && mdDesc.configurable && mdDesc.set && mdDesc.get) {
                        Object.defineProperty(MediaSession.prototype, 'metadata', {
                            configurable: true,
                            enumerable: mdDesc.enumerable,
                            get: mdDesc.get,
                            set: function(val) {
                                mdDesc.set.call(this, val);
                                try { sendMediaState(false); } catch (e) {}
                            }
                        });
                    }
                }

                for (let i = 0; i < mediaEvents.length; i++) {
                    document.addEventListener(mediaEvents[i], onMediaEvent, true);
                }
                document.addEventListener('timeupdate', onTimeUpdate, true);

                window.__mundoGetMediaState = getMediaState;
                window.__mundoSendMediaState = sendMediaState;
                window.__mundoGetActiveMedia = pickActiveMedia;
                window.__mundoSeekMedia = (percent) => {
                    const pct = Math.max(0, Math.min(100, percent)) / 100;
                    if (positionState && Number.isFinite(positionState.duration) && positionState.duration > 0) {
                        const target = positionState.duration * pct;
                        if (typeof seekToHandler === 'function') {
                            try {
                                seekToHandler({ action: 'seekto', seekTime: target, fastSeek: false });
                                positionState.position = target;
                                positionState.updatedAt = performance.now();
                                sendMediaState(true);
                                return;
                            } catch (e) {}
                        }
                    }
                    const media = pickActiveMedia();
                    if (media && Number.isFinite(media.duration) && media.duration > 0) {
                        media.currentTime = media.duration * pct;
                        sendMediaState(true);
                    }
                };
            }
        })();
        """;

    private static void EnsureMediaObserverInstalled(WebView2 webView)
    {
        try
        {
            if (webView.CoreWebView2 != null)
            {
                _ = webView.CoreWebView2.ExecuteScriptAsync(MediaObserverInitScript + "\nif (window.__mundoSendMediaState) window.__mundoSendMediaState(true);");
            }
        }
        catch { }
    }

    private static void ApplyMediaData(TabViewModel tab, MediaData data)
    {
        double duration = double.IsFinite(data.duration) && data.duration > 0 ? data.duration : 0;
        double position = double.IsFinite(data.position) && data.position > 0 ? data.position : 0;
        if (duration > 0 && position > duration)
            position = duration;

        if (!tab.IsSeeking) tab.MediaPosition = position;
        tab.MediaDuration = duration;
        tab.MediaTitle = data.title;
        tab.MediaArtist = data.artist;
        tab.IsMediaPaused = data.paused || !tab.IsPlayingAudio;
        tab.IsMediaMuted = data.muted;
    }

    private bool TryHandleMediaWebMessage(TabViewModel tab, string json)
    {
        if (string.IsNullOrEmpty(json) || !json.Contains("\"mediaState\"", StringComparison.Ordinal))
            return false;

        try
        {
            var data = JsonSerializer.Deserialize(json, Helpers.AppJsonContext.Default.MediaData);
            if (data == null || data.type != "mediaState")
                return false;

            if (data.hasMedia)
            {
                ApplyMediaData(tab, data);
                _globalMediaTimer.Stop();
            }
            else if (DataContext is MainViewModel vm && vm.ActiveMediaTab == tab && !tab.IsPlayingAudio)
            {
                _globalMediaTimer.Stop();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private async void UpdateActiveMediaInfo(object? sender, EventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.ActiveMediaTab == null || !vm.IsMediaBarVisible)
        {
            _globalMediaTimer.Stop();
            return;
        }

        if (vm.SelectedTab != vm.ActiveMediaTab)
        {
            var now = DateTime.UtcNow;
            if (now - _lastBackgroundMediaUpdate < TimeSpan.FromSeconds(6)) return;
            _lastBackgroundMediaUpdate = now;
        }

        if (Interlocked.Exchange(ref _mediaUpdateRunning, 1) == 1) return;

        try
        {
            var webView = _webViewService.GetWebViewForTab(vm.ActiveMediaTab);
            if (webView?.CoreWebView2 == null) return;

            const string script = "window.__mundoGetMediaState ? window.__mundoGetMediaState() : null";

            string json = await webView.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrEmpty(json) || json == "null")
            {
                EnsureMediaObserverInstalled(webView);
                if (vm.ActiveMediaTab != null && !vm.ActiveMediaTab.IsPlayingAudio)
                    _globalMediaTimer.Stop();
                return;
            }

            var data = JsonSerializer.Deserialize(json, Helpers.AppJsonContext.Default.MediaData);
            if (data != null && data.hasMedia)
            {
                var tab = vm.ActiveMediaTab;
                ApplyMediaData(tab, data);

                _globalMediaTimer.Interval = data.paused && !tab.IsPlayingAudio
                    ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromSeconds(2);
            }
            else
            {
                if (vm.ActiveMediaTab != null && !vm.ActiveMediaTab.IsPlayingAudio)
                    _globalMediaTimer.Stop();
            }
        }
        catch { }
        finally
        {
            Volatile.Write(ref _mediaUpdateRunning, 0);
        }
    }

    private async void OnMediaActionRequested(object? sender, string action)
    {
        if (DataContext is not MainViewModel vm || vm.ActiveMediaTab == null) return;

        if (!_globalMediaTimer.IsEnabled)
        {
            _globalMediaTimer.Interval = TimeSpan.FromSeconds(2);
            _globalMediaTimer.Start();
        }
        
        var webView = _webViewService.GetWebViewForTab(vm.ActiveMediaTab);
        if (webView?.CoreWebView2 == null) return;

        string script = "";
        if (action.StartsWith("seek:", StringComparison.Ordinal))
        {
            var parts = action.Split(':');
            if (parts.Length == 2 && double.TryParse(parts[1], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double percent))
            {
                string pctStr = percent.ToString(System.Globalization.CultureInfo.InvariantCulture);
                script = $@"
                    (function() {{
                        if (window.__mundoSeekMedia) {{
                            window.__mundoSeekMedia({pctStr});
                            return;
                        }}
                        const media = document.querySelector('video, audio');
                        if (media && Number.isFinite(media.duration) && media.duration > 0) {{
                            media.currentTime = media.duration * ({pctStr} / 100);
                        }}
                    }})()";
            }
        }
        else
        {
            script = action switch
            {
                "playPause" => @"
                    (function() {
                        const video = window.__mundoGetActiveMedia ? window.__mundoGetActiveMedia() : document.querySelector('video, audio');
                        if (video) {
                            if (video.paused) video.play();
                            else video.pause();
                        } else {
                            const btn = document.querySelector('[data-testid=""control-button-playpause""]') || document.querySelector('#play-pause-button') || document.querySelector('.play-pause-button') || document.querySelector('.ytp-play-button');
                            if (btn) btn.click();
                        }
                    })()",
                "next" => @"
                    (function() {
                        const btn = document.querySelector('[data-testid=""control-button-skip-forward""]') || document.querySelector('.next-button') || document.querySelector('[aria-label=""Suivant""]') || document.querySelector('[aria-label=""Next""]') || document.querySelector('.ytp-next-button');
                        if (btn) btn.click();
                    })()",
                "previous" => @"
                    (function() {
                        const btn = document.querySelector('[data-testid=""control-button-skip-back""]') || document.querySelector('.previous-button') || document.querySelector('[aria-label=""Précédent""]') || document.querySelector('[aria-label=""Previous""]') || document.querySelector('.ytp-prev-button');
                        if (btn) btn.click();
                    })()",
                "volume" => @"
                    (function() {
                        const video = window.__mundoGetActiveMedia ? window.__mundoGetActiveMedia() : document.querySelector('video, audio');
                        if (video) video.muted = !video.muted;
                        else {
                            const btn = document.querySelector('[data-testid=""volume-bar-toggle-mute-button""]') || document.querySelector('.volume-button') || document.querySelector('.ytp-mute-button') || document.querySelector('[aria-label=""Mute""]') || document.querySelector('[aria-label=""Désactiver le son""]');
                            if (btn) btn.click();
                        }
                    })()",
                _ => ""
            };
        }

        if (!string.IsNullOrEmpty(script))
        {
            try
            {
                await webView.CoreWebView2.ExecuteScriptAsync(script);
                EnsureMediaObserverInstalled(webView);
            }
            catch { }
        }
    }

    public class MediaData
    {
        public string? type { get; set; }
        public string title { get; set; } = "";
        public string artist { get; set; } = "";
        public double position { get; set; }
        public double duration { get; set; }
        public bool muted { get; set; }
        public bool paused { get; set; }
        public bool hasMedia { get; set; }
    }
}
