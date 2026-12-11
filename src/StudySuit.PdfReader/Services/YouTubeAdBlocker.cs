using System;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace StudySuit.PdfReader.Services;

/// <summary>
/// Brave-grade multi-layer ad blocker for the embedded YouTube tab:
/// 1. Native network-level blocking (WebResourceRequested) for ad servers, trackers, and YT ad endpoints.
/// 2. Pre-document JS sanitizer pruning adPlacements/playerAds/adSlots from YouTube player JSON & fetch/XHR.
/// 3. Cosmetic CSS element hiding + anti-adblock popup dismissal + instant skip/mute fallback.
/// </summary>
public static class YouTubeAdBlocker
{
    private static readonly string[] BlockedHosts =
    [
        "doubleclick.net",
        "googlesyndication.com",
        "googleadservices.com",
        "adservice.google.",
        "pagead2.googlesyndication.com",
        "tpc.googlesyndication.com",
        "imasdk.googleapis.com",
        "google-analytics.com",
        "googletagmanager.com",
        "googletagservices.com",
        "ads.youtube.com",
        "s0.2mdn.net",
        "static.ads-twitter.com",
        "scorecardresearch.com",
        "moatads.com",
        "quantserve.com",
        "criteo.com",
        "adnxs.com",
        "outbrain.com",
        "taboola.com"
    ];

    private static readonly string[] BlockedYouTubePaths =
    [
        "/pagead/",
        "/ptracking",
        "/api/stats/ads",
        "/api/stats/atr",
        "/get_midroll_info",
        "/youtubei/v1/log_event",
        "/youtubei/v1/player/ad_break",
        "/pcs/activeview",
        "/generate_204"
    ];

    public static bool ShouldBlockRequest(Uri uri)
    {
        if (uri is null) return false;

        string host = uri.Host;
        foreach (string blockedHost in BlockedHosts)
        {
            if (host.Contains(blockedHost, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string path = uri.AbsolutePath;
        if (host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string blockedPath in BlockedYouTubePaths)
            {
                if (path.Contains(blockedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string query = uri.Query;
            if (!string.IsNullOrEmpty(query) &&
                (query.Contains("adformat=", StringComparison.OrdinalIgnoreCase) ||
                 query.Contains("ad_type=", StringComparison.OrdinalIgnoreCase) ||
                 query.Contains("&oad=", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        if (host.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
        {
            string query = uri.Query;
            if (!string.IsNullOrEmpty(query) &&
                (query.Contains("&oad=", StringComparison.OrdinalIgnoreCase) ||
                 query.Contains("?oad=", StringComparison.OrdinalIgnoreCase) ||
                 query.Contains("&ctier=L", StringComparison.OrdinalIgnoreCase) ||
                 query.Contains("ad_type=", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static void Attach(CoreWebView2 core, Func<bool> isShieldEnabled, Action<int> onBlockedIncrement, Action<string, string>? onNavigationUpdated = null)
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            try
            {
                if (!isShieldEnabled()) return;
                if (Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) && ShouldBlockRequest(uri))
                {
                    args.Response = core.Environment.CreateWebResourceResponse(
                        Stream.Null,
                        204,
                        "Blocked by InkWeaver Shield",
                        "Content-Type: text/plain");
                    onBlockedIncrement(1);
                }
            }
            catch { }
        };

        core.WebMessageReceived += (_, args) =>
        {
            try
            {
                string raw = args.TryGetWebMessageAsString();
                if (string.IsNullOrWhiteSpace(raw) || raw[0] != '{') return;

                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("type", out var tp)) return;

                string msgType = tp.GetString() ?? "";
                if (msgType == "yt_ad_blocked")
                {
                    int count = doc.RootElement.TryGetProperty("count", out var cp) && cp.TryGetInt32(out int c) ? c : 1;
                    onBlockedIncrement(Math.Max(1, count));
                }
                else if (msgType == "yt_nav_state")
                {
                    string url = doc.RootElement.TryGetProperty("url", out var up) ? up.GetString() ?? "" : "";
                    string title = doc.RootElement.TryGetProperty("title", out var ttp) ? ttp.GetString() ?? "" : "";
                    onNavigationUpdated?.Invoke(url, title);
                }
            }
            catch { }
        };

        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(BuildShieldInjectionScript(isShieldEnabled));
    }

    private static string BuildShieldInjectionScript(Func<bool> isShieldEnabled)
    {
        return @"
(function() {
    if (window.__inkWeaverYtShieldActive) return;
    window.__inkWeaverYtShieldActive = true;

    const SHIELD_FLAG_KEY = '__inkWeaverYtShieldEnabled';
    if (typeof window[SHIELD_FLAG_KEY] === 'undefined') {
        window[SHIELD_FLAG_KEY] = " + (isShieldEnabled() ? "true" : "false") + @";
    }

    function reportBlocked(count) {
        try {
            if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage(JSON.stringify({ type: 'yt_ad_blocked', count: count || 1 }));
            }
        } catch (e) {}
    }

    function reportNavState() {
        try {
            if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage(JSON.stringify({
                    type: 'yt_nav_state',
                    url: window.location.href || '',
                    title: document.title || ''
                }));
            }
        } catch (e) {}
    }

    const AD_RENDERER_KEYS = new Set([
        'adSlotRenderer',
        'promotedSparklesWebRenderer',
        'promotedSparklesTextSearchRenderer',
        'promotedVideoRenderer',
        'inFeedAdLayoutRenderer',
        'bannerPromoRenderer',
        'statementBannerRenderer',
        'actionCompanionAdRenderer',
        'companionAdRenderer',
        'displayAdRenderer',
        'searchPyvRenderer',
        'mealbarPromoRenderer',
        'brandVideoSingletonRenderer'
    ]);

    function pruneAdsDeep(node, depth) {
        if (!window[SHIELD_FLAG_KEY] || !node || typeof node !== 'object' || depth > 14) return 0;
        let pruned = 0;

        if (Array.isArray(node)) {
            for (let i = node.length - 1; i >= 0; i--) {
                const item = node[i];
                if (item && typeof item === 'object') {
                    let removeItem = false;
                    for (const k of AD_RENDERER_KEYS) {
                        if (k in item) { removeItem = true; break; }
                    }
                    if (!removeItem && item.richItemRenderer && item.richItemRenderer.content) {
                        const c = item.richItemRenderer.content;
                        for (const k of AD_RENDERER_KEYS) {
                            if (k in c) { removeItem = true; break; }
                        }
                    }
                    if (removeItem) {
                        node.splice(i, 1);
                        pruned++;
                        continue;
                    }
                    pruned += pruneAdsDeep(item, depth + 1);
                }
            }
            return pruned;
        }

        if ('adPlacements' in node) {
            if (Array.isArray(node.adPlacements) && node.adPlacements.length > 0) pruned += node.adPlacements.length;
            delete node.adPlacements;
        }
        if ('playerAds' in node) {
            if (Array.isArray(node.playerAds) && node.playerAds.length > 0) pruned += node.playerAds.length;
            delete node.playerAds;
        }
        if ('adSlots' in node) {
            if (Array.isArray(node.adSlots) && node.adSlots.length > 0) pruned += node.adSlots.length;
            delete node.adSlots;
        }
        if ('adBreakHeartbeatParams' in node) {
            delete node.adBreakHeartbeatParams;
        }
        if (node.auxiliaryUi && node.auxiliaryUi.messageRenderers && node.auxiliaryUi.messageRenderers.bkaEnforcementMessageViewModel) {
            delete node.auxiliaryUi.messageRenderers.bkaEnforcementMessageViewModel;
            pruned++;
        }

        for (const key in node) {
            if (!Object.prototype.hasOwnProperty.call(node, key)) continue;
            if (AD_RENDERER_KEYS.has(key)) {
                delete node[key];
                pruned++;
                continue;
            }
            const val = node[key];
            if (val && typeof val === 'object') {
                pruned += pruneAdsDeep(val, depth + 1);
            }
        }
        return pruned;
    }

    // 1. Intercept JSON.parse to sanitize YouTube player/browse payloads before consumption
    const origJsonParse = JSON.parse;
    JSON.parse = function(text, reviver) {
        const res = origJsonParse.apply(this, arguments);
        if (window[SHIELD_FLAG_KEY] && res && typeof res === 'object') {
            if ('adPlacements' in res || 'playerAds' in res || 'adSlots' in res ||
                'responseContext' in res || 'contents' in res || 'onResponseReceivedActions' in res) {
                const count = pruneAdsDeep(res, 0);
                if (count > 0) reportBlocked(count);
            }
        }
        return res;
    };

    // 2. Intercept Response.prototype.json for modern fetch calls
    const origRespJson = Response.prototype.json;
    Response.prototype.json = async function() {
        const data = await origRespJson.apply(this, arguments);
        if (window[SHIELD_FLAG_KEY] && data && typeof data === 'object') {
            const count = pruneAdsDeep(data, 0);
            if (count > 0) reportBlocked(count);
        }
        return data;
    };

    // 3. Intercept global ytInitialPlayerResponse / ytInitialData assignments
    let _playerResp;
    try {
        Object.defineProperty(window, 'ytInitialPlayerResponse', {
            configurable: true,
            get: function() { return _playerResp; },
            set: function(v) {
                if (window[SHIELD_FLAG_KEY] && v && typeof v === 'object') {
                    const count = pruneAdsDeep(v, 0);
                    if (count > 0) reportBlocked(count);
                }
                _playerResp = v;
            }
        });
    } catch (e) {}

    let _initData;
    try {
        Object.defineProperty(window, 'ytInitialData', {
            configurable: true,
            get: function() { return _initData; },
            set: function(v) {
                if (window[SHIELD_FLAG_KEY] && v && typeof v === 'object') {
                    const count = pruneAdsDeep(v, 0);
                    if (count > 0) reportBlocked(count);
                }
                _initData = v;
            }
        });
    } catch (e) {}

    // 4. Cosmetic CSS hiding & layout cleanup
    const AD_CSS = `
        #masthead-ad,
        ytd-ad-slot-renderer,
        ytd-in-feed-ad-layout-renderer,
        ytd-banner-promo-renderer,
        ytd-banner-promo-renderer-background,
        ytd-statement-banner-renderer,
        ytd-promoted-sparkles-web-renderer,
        ytd-promoted-sparkles-text-search-renderer,
        ytd-promoted-video-renderer,
        ytd-display-ad-renderer,
        ytd-companion-slot-renderer,
        ytd-action-companion-ad-renderer,
        ytd-player-legacy-desktop-watch-ads-renderer,
        ytd-rich-item-renderer:has(ytd-ad-slot-renderer),
        ytd-rich-section-renderer:has(ytd-statement-banner-renderer),
        #player-ads,
        .ytp-ad-module,
        .ytp-ad-overlay-container,
        .ytp-ad-player-overlay,
        .ytp-ad-text-overlay,
        .ytp-ad-image-overlay,
        ytm-promoted-sparkles-web-renderer,
        ytd-enforcement-message-view-model,
        tp-yt-paper-dialog:has(ytd-enforcement-message-view-model) {
            display: none !important;
            visibility: hidden !important;
            height: 0 !important;
            max-height: 0 !important;
            opacity: 0 !important;
            pointer-events: none !important;
        }
    `;

    function injectCss() {
        if (!window[SHIELD_FLAG_KEY]) return;
        if (document.getElementById('inkweaver-yt-shield-css')) return;
        const style = document.createElement('style');
        style.id = 'inkweaver-yt-shield-css';
        style.textContent = AD_CSS;
        (document.head || document.documentElement).appendChild(style);
    }

    // 5. Fallback player ad skipper, muter, and anti-adblock popup dismisser
    let wasMutedBeforeAd = null;
    function scrubPlayerAds() {
        if (!window[SHIELD_FLAG_KEY]) return;

        // Dismiss anti-adblock enforcement popup if triggered
        const enforcement = document.querySelector('ytd-enforcement-message-view-model');
        if (enforcement) {
            const dialog = enforcement.closest('tp-yt-paper-dialog');
            if (dialog) dialog.remove();
            const backdrop = document.querySelector('tp-yt-iron-overlay-backdrop');
            if (backdrop) backdrop.remove();
            const v = document.querySelector('video.html5-main-video');
            if (v && v.paused) { try { v.play(); } catch (e) {} }
            reportBlocked(1);
        }

        const player = document.getElementById('movie_player');
        const video = document.querySelector('video.html5-main-video');
        if (!player || !video) return;

        const isAdPlaying = player.classList.contains('ad-showing') || player.classList.contains('ad-interrupting');
        if (isAdPlaying) {
            if (wasMutedBeforeAd === null) {
                wasMutedBeforeAd = video.muted;
            }
            video.muted = true;
            if (Number.isFinite(video.duration) && video.duration > 0 && video.currentTime < video.duration - 0.15) {
                video.currentTime = video.duration;
            }
            const skipBtn = document.querySelector('.ytp-ad-skip-button, .ytp-ad-skip-button-modern, .ytp-skip-ad-button, button[id^=""skip-button""]');
            if (skipBtn) {
                skipBtn.click();
            }
            reportBlocked(1);
        } else if (wasMutedBeforeAd !== null) {
            video.muted = wasMutedBeforeAd;
            wasMutedBeforeAd = null;
        }
    }

    function initObservers() {
        injectCss();
        scrubPlayerAds();

        const obs = new MutationObserver(() => {
            injectCss();
            scrubPlayerAds();
        });
        obs.observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });

        window.addEventListener('yt-navigate-finish', () => {
            setTimeout(reportNavState, 150);
            scrubPlayerAds();
        });
        document.addEventListener('DOMContentLoaded', () => {
            injectCss();
            reportNavState();
        });
    }

    if (document.documentElement) {
        initObservers();
    } else {
        document.addEventListener('DOMContentLoaded', initObservers);
    }

    window.__setInkWeaverYtShield = function(enabled) {
        window[SHIELD_FLAG_KEY] = !!enabled;
        const styleEl = document.getElementById('inkweaver-yt-shield-css');
        if (!enabled && styleEl) styleEl.remove();
        if (enabled) injectCss();
    };
})();
";
    }
}
