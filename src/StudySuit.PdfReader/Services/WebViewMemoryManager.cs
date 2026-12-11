using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Web.WebView2.Core;

namespace StudySuit.PdfReader.Services;

/// <summary>
/// Centralized manager for WebView2 lifetime, environment options, and aggressive memory recycling.
/// Prevents Chromium process bloat and memory accumulation across AI Chat, News, and 3D viewers.
/// </summary>
public static class WebViewMemoryManager
{
    private static CoreWebView2Environment? _aiWebEnvironment;
    private static readonly SemaphoreSlim _aiWebEnvLock = new(1, 1);

    private static readonly Timer _trimmerTimer;

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    static WebViewMemoryManager()
    {
        // Periodic background trim every 45s: forces Windows to purge idle and garbage-collected pages
        // across all msedgewebview2.exe renderer processes and the main application.
        _trimmerTimer = new Timer(_ => TrimWorkingSet(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(45));
    }

    /// <summary>
    /// Returns the application-wide shared CoreWebView2Environment used for AI Web Providers,
    /// News article readers, and 3D viewers.
    /// Using a single unified profile and environment ensures all components share the same
    /// single browser, GPU, and network service process, eliminating process stacking.
    /// </summary>
    public static async Task<CoreWebView2Environment> GetAiWebEnvironmentAsync()
    {
        if (_aiWebEnvironment != null)
        {
            return _aiWebEnvironment;
        }

        await _aiWebEnvLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_aiWebEnvironment != null)
            {
                return _aiWebEnvironment;
            }

            string userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StudySuit",
                "AiWebBrowserProfile");

            Directory.CreateDirectory(userDataFolder);

            // ULTRA-LEAN Chromium Flags for AI Web Providers & Embedded Views:
            // 1. --renderer-process-limit=1: Restricts Chromium to a SINGLE shared renderer process, stopping
            //    separate msedgewebview2.exe processes from multiplying when switching between ChatGPT, Gemini, Claude, etc.
            // 2. --disable-features=BackForwardCache: Stops caching heavy SPA DOM trees in RAM on navigation.
            // 3. --disable-background-networking: Terminates background sync & prefetch when hidden.
            // 4. --disable-gpu-shader-disk-cache: Eliminates heavy shader caching in memory.
            // 5. --disable-component-update: Stops background updater allocations.
            // 6. --disable-dev-shm-usage: Prevents excess shared memory allocation.
            // 7. --js-flags=--max-old-space-size=192 --optimize_for_size --gc_interval=100: Strict 192MB V8 heap cap
            //    with aggressive garbage collection so long chats never exceed working set.
            string browserArgs =
                "--renderer-process-limit=1 " +
                "--disable-features=BackForwardCache,MediaEngagementBypassAutoplayPolicies,PreloadMediaEngagementData,CalculateNativeWinOcclusion " +
                "--disable-background-networking " +
                "--disable-gpu-shader-disk-cache " +
                "--disable-component-update " +
                "--disable-dev-shm-usage " +
                "--js-flags=--max-old-space-size=192 --optimize_for_size --gc_interval=100";

            var options = new CoreWebView2EnvironmentOptions(browserArgs);
            _aiWebEnvironment = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options).ConfigureAwait(false);
            return _aiWebEnvironment;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[WebViewMemoryManager] AiWebEnvironment init failed, falling back: {ex.Message}");
            _aiWebEnvironment = await CoreWebView2Environment.CreateAsync().ConfigureAwait(false);
            return _aiWebEnvironment;
        }
        finally
        {
            _aiWebEnvLock.Release();
        }
    }

    /// <summary>
    /// Returns the application-wide shared CoreWebView2Environment (aliases GetAiWebEnvironmentAsync
    /// so 3D, News, and AI all share a single browser instance).
    /// </summary>
    public static Task<CoreWebView2Environment> GetSharedEnvironmentAsync() => GetAiWebEnvironmentAsync();

    /// <summary>
    /// Configures CoreWebView2 instance with aggressive memory reclamation target.
    /// </summary>
    public static void ApplyLowMemoryTarget(CoreWebView2? core)
    {
        if (core == null) return;
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch { }
    }

    /// <summary>
    /// Suspends a hidden WebView2 control, freezing script execution, stopping timers,
    /// and freeing physical RAM without losing user sessions or logins.
    /// </summary>
    public static async Task<bool> TrySuspendWebViewAsync(Microsoft.Web.WebView2.Wpf.WebView2? webView)
    {
        if (webView?.CoreWebView2 == null) return false;
        try
        {
            if (!webView.CoreWebView2.IsSuspended)
            {
                bool suspended = await webView.CoreWebView2.TrySuspendAsync();
                ApplyLowMemoryTarget(webView.CoreWebView2);
                TrimWorkingSet();
                return suspended;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Resumes a previously suspended WebView2 control instantly when it becomes visible again.
    /// </summary>
    public static void ResumeWebView(Microsoft.Web.WebView2.Wpf.WebView2? webView)
    {
        if (webView?.CoreWebView2 == null) return;
        try
        {
            if (webView.CoreWebView2.IsSuspended)
            {
                webView.CoreWebView2.Resume();
            }
            ApplyLowMemoryTarget(webView.CoreWebView2);
        }
        catch { }
    }

    /// <summary>
    /// Purges JavaScript memory and runtime caches when switching between providers (e.g. from ChatGPT to Claude)
    /// while strictly PRESERVING user cookies, localStorage, and IndexedDB logins.
    /// </summary>
    public static async Task PurgeMemoryAndCachesKeepLoginsAsync(Microsoft.Web.WebView2.Wpf.WebView2? webView)
    {
        if (webView?.CoreWebView2 == null) return;
        try
        {
            var core = webView.CoreWebView2;
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;

            // 1. Clear runtime transient cache (disk cache, cache storage) - KEEP cookies/localStorage/indexedDB so user logins & subscriptions stay active
            await core.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.DiskCache |
                CoreWebView2BrowsingDataKinds.CacheStorage).ConfigureAwait(false);

            // 2. CDP instructions to collect JS garbage and purge JS memory
            await PurgeMemoryViaCdpAsync(core).ConfigureAwait(false);

            // 3. Trim working set
            TrimWorkingSet();
        }
        catch { }
    }

    /// <summary>
    /// Calls Chromium DevTools Protocol (CDP) methods to forcibly garbage-collect V8 and purge heap memory.
    /// </summary>
    public static async Task PurgeMemoryViaCdpAsync(CoreWebView2? core)
    {
        if (core == null) return;
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await core.CallDevToolsProtocolMethodAsync("Memory.forciblyPurgeJavaScriptMemory", "{}").ConfigureAwait(false);
            await core.CallDevToolsProtocolMethodAsync("HeapProfiler.collectGarbage", "{}").ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>
    /// Trims the OS working set of the current process and all child msedgewebview2.exe processes,
    /// immediately releasing unreferenced and cached memory pages back to Windows.
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            using var currentProc = Process.GetCurrentProcess();
            EmptyWorkingSet(currentProc.Handle);

            var webViewProcs = Process.GetProcessesByName("msedgewebview2");
            foreach (var proc in webViewProcs)
            {
                try
                {
                    EmptyWorkingSet(proc.Handle);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Immediately releases memory of a webview by navigating to about:blank, purging cache, and suspending.
    /// </summary>
    public static async Task ClearPageMemoryAsync(Microsoft.Web.WebView2.Wpf.WebView2? webView)
    {
        if (webView == null) return;
        try
        {
            if (webView.CoreWebView2 != null)
            {
                webView.CoreWebView2.Navigate("about:blank");
                webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;

                await webView.CoreWebView2.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache |
                    CoreWebView2BrowsingDataKinds.CacheStorage |
                    CoreWebView2BrowsingDataKinds.ServiceWorkers).ConfigureAwait(false);

                await PurgeMemoryViaCdpAsync(webView.CoreWebView2).ConfigureAwait(false);
                await TrySuspendWebViewAsync(webView).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            TrimWorkingSet();
        }
    }

    /// <summary>
    /// Explicitly terminates all renderer processes associated with the CoreWebView2Environment.
    /// This immediately releases the 300MB-450MB of committed V8 heap and DOM allocations
    /// when the user closes AI chat or switches away.
    /// The browser, network, and GPU processes remain intact for subsequent instant reload.
    /// </summary>
    public static void TerminateAllRenderers()
    {
        try
        {
            if (_aiWebEnvironment != null)
            {
                var procInfos = _aiWebEnvironment.GetProcessInfos();
                foreach (var info in procInfos)
                {
                    if (info.Kind == CoreWebView2ProcessKind.Renderer)
                    {
                        try
                        {
                            using var proc = Process.GetProcessById(info.ProcessId);
                            proc.Kill();
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }
        finally
        {
            TrimWorkingSet();
        }
    }
}

/// <summary>
/// Active 3D model pool that caches and re-parents initialized 3D WebView blocks during response streaming.
/// Prevents creating a new WebView2 on every token generated by the AI assistant.
/// </summary>
public static class Active3DViewPool
{
    private sealed record Pooled3DView(
        string EmbedUrl,
        Border OuterBorder,
        Border WebViewBorder,
        Microsoft.Web.WebView2.Wpf.WebView2 WebView,
        DateTime LastAccessedUtc);

    private static readonly Dictionary<string, Pooled3DView> _pool = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxActive3DViews = 2; // Strict limit: at most 2 active 3D models in memory across app

    public static bool TryGetExistingBlock(
        string embedUrl,
        out Border? outerBlock,
        out Border? webViewBorder,
        out Microsoft.Web.WebView2.Wpf.WebView2? webView)
    {
        lock (_pool)
        {
            if (_pool.TryGetValue(embedUrl, out var entry))
            {
                _pool[embedUrl] = entry with { LastAccessedUtc = DateTime.UtcNow };

                // Detach from previous parent container so it can be re-parented cleanly in new FlowDocument
                if (entry.OuterBorder.Parent is BlockUIContainer oldBlockContainer)
                {
                    oldBlockContainer.Child = null;
                }
                else if (entry.OuterBorder.Parent is Panel oldPanel)
                {
                    oldPanel.Children.Remove(entry.OuterBorder);
                }

                outerBlock = entry.OuterBorder;
                webViewBorder = entry.WebViewBorder;
                webView = entry.WebView;
                return true;
            }

            outerBlock = null;
            webViewBorder = null;
            webView = null;
            return false;
        }
    }

    public static void Register(
        string embedUrl,
        Border outerBlock,
        Border webViewBorder,
        Microsoft.Web.WebView2.Wpf.WebView2 webView)
    {
        lock (_pool)
        {
            // Evict and dispose the oldest view if exceeding max limit
            while (_pool.Count >= MaxActive3DViews)
            {
                var oldest = _pool.OrderBy(kv => kv.Value.LastAccessedUtc).First();
                _pool.Remove(oldest.Key);
                DisposePooledView(oldest.Value);
            }

            _pool[embedUrl] = new Pooled3DView(embedUrl, outerBlock, webViewBorder, webView, DateTime.UtcNow);
        }
    }

    private static void DisposePooledView(Pooled3DView item)
    {
        try
        {
            item.WebView.Dispatcher.Invoke(() =>
            {
                try
                {
                    if (item.WebViewBorder.Child == item.WebView)
                    {
                        item.WebViewBorder.Child = null;
                    }

                    // Explicitly calling Dispose terminates all underlying Chromium processes
                    item.WebView.Dispose();
                }
                catch { }
            });
        }
        catch { }
    }

    public static void ClearAndDisposeAll()
    {
        lock (_pool)
        {
            foreach (var item in _pool.Values)
            {
                DisposePooledView(item);
            }
            _pool.Clear();
        }
    }
}
