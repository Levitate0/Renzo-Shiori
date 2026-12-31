package xyz.nulldev.androidcompat.webkit

import android.content.Intent
import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Picture
import android.graphics.Rect
import android.graphics.drawable.Drawable
import android.net.Uri
import android.net.http.SslCertificate
import android.os.Bundle
import android.os.Handler
import android.os.Message
import android.print.PrintDocumentAdapter
import android.util.Log
import android.util.SparseArray
import android.view.DragEvent
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.PointerIcon
import android.view.View
import android.view.ViewGroup.LayoutParams
import android.view.ViewStructure
import android.view.WindowInsets
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import android.view.accessibility.AccessibilityNodeProvider
import android.view.autofill.AutofillValue
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.view.textclassifier.TextClassifier
import android.webkit.DownloadListener
import android.webkit.ValueCallback
import android.webkit.WebBackForwardList
import android.webkit.WebChromeClient
import android.webkit.WebMessage
import android.webkit.WebMessagePort
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebView.HitTestResult
import android.webkit.WebView.PictureListener
import android.webkit.WebView.VisualStateCallback
import android.webkit.WebViewClient
import android.webkit.WebViewProvider
import android.webkit.WebViewProvider.ScrollDelegate
import android.webkit.WebViewProvider.ViewDelegate
import android.webkit.WebViewRenderProcess
import android.webkit.WebViewRenderProcessClient
import xyz.nulldev.androidcompat.webkit.JoglNativeLoader
import kotlinx.serialization.Serializable
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import me.friwi.jcefmaven.CefAppBuilder
import me.friwi.jcefmaven.CefInitializationException
import me.friwi.jcefmaven.UnsupportedPlatformException
import org.cef.CefApp
import org.cef.CefClient
import org.cef.CefSettings
import org.cef.browser.CefBrowser
import org.cef.browser.CefFrame
import org.cef.browser.CefMessageRouter
import org.cef.browser.CefPaintEvent
import org.cef.callback.CefCallback
import org.cef.callback.CefQueryCallback
import org.cef.handler.CefDisplayHandlerAdapter
import org.cef.handler.CefFocusHandler
import org.cef.handler.CefLoadHandler
import org.cef.handler.CefLifeSpanHandlerAdapter
import org.cef.handler.CefLoadHandlerAdapter
import org.cef.handler.CefMessageRouterHandlerAdapter
import org.cef.handler.CefRequestHandler
import org.cef.handler.CefRenderHandlerAdapter
import org.cef.handler.CefRequestHandlerAdapter
import org.cef.handler.CefResourceHandler
import org.cef.handler.CefResourceHandlerAdapter
import org.cef.handler.CefResourceRequestHandler
import org.cef.handler.CefResourceRequestHandlerAdapter
import org.cef.misc.BoolRef
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import org.cef.misc.IntRef
import org.cef.misc.StringRef
import org.cef.network.CefPostData
import org.cef.network.CefPostDataElement
import org.cef.network.CefRequest
import org.cef.network.CefResponse
import org.koin.mp.KoinPlatformTools
import extension.bridge.cef.CefAppBridge
import java.awt.Canvas as AwtCanvas
import java.awt.Rectangle
import java.awt.event.InputEvent as AwtInputEvent
import java.awt.event.KeyEvent as AwtKeyEvent
import java.awt.event.MouseEvent as AwtMouseEvent
import java.awt.event.MouseWheelEvent as AwtMouseWheelEvent
import java.awt.image.BufferedImage
import java.awt.image.DataBufferInt
import java.io.BufferedWriter
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.lang.reflect.Method
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.util.Base64
import java.util.Locale
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executor
import java.util.function.Consumer
import kotlin.math.max
import kotlin.math.roundToInt
import kotlin.reflect.KClass
import kotlin.reflect.KFunction
import kotlin.reflect.full.declaredMemberFunctions
import kotlin.reflect.jvm.javaMethod

class KcefWebViewProvider(
    private val view: WebView,
) : WebViewProvider {
    private val settings = KcefWebSettings()
    private var viewClient = WebViewClient()
    private var chromeClient = WebChromeClient()
    private val mappings: MutableList<FunctionMapping> = mutableListOf()
    private val mappingIndex = ConcurrentHashMap<String, FunctionMapping>()
    private val urlHttpMapping: MutableMap<String, String> = java.util.concurrent.ConcurrentHashMap()

    /** Set by our own loadUrl/loadData, so its navigation is not offered to shouldOverrideUrlLoading. */
    private val selfNavigation = java.util.concurrent.atomic.AtomicBoolean(false)

    /** Cloudflare auto-solves per host for this WebView, so a site that stays blocked can't loop. */
    private val autoSolves = java.util.concurrent.ConcurrentHashMap<String, Int>()

    /**
     * After a main-frame load and BEFORE the extension hears onPageFinished:
     * copy Chromium's cookies into the HTTP jar (one store, as on Android),
     * and if the page is a Cloudflare challenge, solve it and reload — what a
     * person would do with the WebView on a phone. The extension then only
     * ever sees the real page; if solving fails it sees the challenge, as
     * before.
     */
    private fun afterMainFrameLoad(cefBrowser: CefBrowser, url: String, report: () -> Unit) {
        val httpUrl = url.toHttpUrlOrNull()
        if (httpUrl == null || isolated) {
            report()
            return
        }
        KcefFidelity.syncChromiumCookiesToJar(httpUrl) {
            KcefFidelity.isChallengePage(cefBrowser).whenComplete { challenged, _ ->
                val attempts = if (challenged == true) autoSolves.merge(httpUrl.host, 1, Int::plus) ?: 1 else 0
                if (challenged != true || attempts > MAX_AUTO_SOLVES) {
                    report()
                    return@whenComplete
                }
                KcefFidelity.log("Cloudflare challenge on ${httpUrl.host}; solving and reloading (attempt $attempts)")
                challengeExecutor.execute {
                    val solved = runCatching {
                        kotlinx.coroutines.runBlocking { eu.kanade.tachiyomi.network.interceptor.ChallengeSolver.solve(httpUrl) }
                    }.getOrDefault(false)
                    if (solved) cefBrowser.reloadIgnoreCache() else report()
                }
            }
        }
    }
    private var initialRequestData: InitialRequestData? = null

    /**
     * A browser that stands on its own: no per-site user agent from a stored
     * clearance, no external solver when it meets a challenge, and nothing it
     * earns copied into the HTTP jar. For measuring what this Chromium passes
     * by itself, and for the built-in solver, which harvests explicitly.
     */
    @Volatile
    var isolated: Boolean = false

    /**
     * Shiori's own Cloudflare browsers (one solve at a time, at most two
     * transport pages): neither counted toward MAX_LIVE nor reaped by its
     * overflow. The idle sweep still applies.
     */
    @Volatile
    var exemptFromOverflow: Boolean = false

    private var cefClient: CefClient? = null
    private var browser: CefBrowser? = null

    /** Closes this WebView's browser for real (see [BrowserCloser]); null until init(). */
    private var browserCloser: BrowserCloser? = null

    /** Guards the swap of the native handles in [destroy]. */
    private val lifecycleLock = Any()

    /** When this WebView was created, for the live renderer sweep. */
    internal val createdAt: Long = System.currentTimeMillis()
    private var messageRouter: CefMessageRouter? = null
    private val renderHandler = HeadlessRenderHandler()
    private val viewDelegate = KcefViewDelegate()
    private val scrollDelegate = KcefScrollDelegate()
    private val awtEventComponent = object : AwtCanvas() {}
    @Volatile
    private var backgroundColor: Int = 0xFFFFFFFF.toInt()

    private val evalCallbacks = ConcurrentHashMap<String, ValueCallback<String>>()

    private val handler = Handler(view.webViewLooper)

    private object BrowserInterop {
        private val implClass = runCatching { Class.forName("org.cef.browser.CefBrowser_N") }.getOrNull()
        private val primitiveInt = Int::class.javaPrimitiveType ?: Integer.TYPE
        private val wasResizedMethod = fetch("wasResized", primitiveInt, primitiveInt)
        private val sendMouseEventMethod = fetch("sendMouseEvent", AwtMouseEvent::class.java)
        private val sendMouseWheelEventMethod = fetch("sendMouseWheelEvent", AwtMouseWheelEvent::class.java)
        private val sendKeyEventMethod = fetch("sendKeyEvent", AwtKeyEvent::class.java)

        private fun fetch(name: String, vararg params: Class<*>): Method? =
            implClass?.runCatching {
                getDeclaredMethod(name, *params).apply { isAccessible = true }
            }?.getOrNull()

        private fun invoke(method: Method?, browser: CefBrowser, vararg args: Any?) {
            val targetClass = implClass ?: return
            if (method == null || !targetClass.isInstance(browser)) {
                Log.w(TAG, "CefBrowser implementation ${browser.javaClass.name} does not expose ${method?.name ?: "unknown"}")
                return
            }
            try {
                method.invoke(browser, *args)
            } catch (t: Throwable) {
                Log.w(TAG, "Failed to invoke ${method.name}", t)
            }
        }

        /**
         * JCEF's off-screen browser answers getViewRect with `browser_rect_`,
         * which only its GL canvas's reshape ever changes. That canvas is never
         * shown here, so the rect stays at its initial 1×1 whatever size is
         * asked for. Set it first, as reshape does. Views that never get a size
         * still ask for 1×1, as before.
         */
        private val viewRectField = runCatching {
            Class.forName("org.cef.browser.CefBrowserOsr").getDeclaredField("browser_rect_").apply { isAccessible = true }
        }.getOrNull()

        fun wasResized(browser: CefBrowser, width: Int, height: Int) {
            val rect = viewRectField?.takeIf { it.declaringClass.isInstance(browser) }?.get(browser) as? Rectangle
            rect?.setBounds(0, 0, width, height)
            invoke(wasResizedMethod, browser, width, height)
        }

        fun sendMouseEvent(browser: CefBrowser, event: AwtMouseEvent) =
            invoke(sendMouseEventMethod, browser, event)

        fun sendMouseWheelEvent(browser: CefBrowser, event: AwtMouseWheelEvent) =
            invoke(sendMouseWheelEventMethod, browser, event)

        fun sendKeyEvent(browser: CefBrowser, event: AwtKeyEvent) =
            invoke(sendKeyEventMethod, browser, event)
    }

    companion object {
        const val TAG = "KcefWebViewProvider"
        const val QUERY_FN = "cefQuery"
        const val QUERY_CANCEL_FN = "cefQueryCancel"
        private const val EVAL_INTERFACE = "__suwayomiEval"
        private const val BLANK_URI = "about:blank"
        private const val WHEEL_TICKS_PER_SCROLL = 3f
        private val NULL_DEVICE_PATH =
            if (System.getProperty("os.name")?.lowercase(Locale.US)?.contains("win") == true) {
                "NUL"
            } else {
                "/dev/null"
            }
        private val HOVER_ACTIONS = setOf(
            MotionEvent.ACTION_HOVER_ENTER,
            MotionEvent.ACTION_HOVER_EXIT,
            MotionEvent.ACTION_HOVER_MOVE,
        )
        private val missingSettingsFields = ConcurrentHashMap.newKeySet<String>()

        // ── live-WebView registry + reaper ──────────────────────────────
        //
        // Every WebView gets its OWN provider (AndroidCompatInitializer registers
        // `{ view -> KcefWebViewProvider(view) }`), and init() below gives each one
        // its own CefClient + CefMessageRouter; each page load then adds a
        // CefBrowser, which is what actually forks a jcef_helper renderer. So one
        // un-destroyed WebView pins a helper process forever.
        //
        // We cannot fix the callers: WebViewFetchInterceptor has no call sites in
        // this repo — it is API surface for the extension JARs, and the WebViews
        // come from inside precompiled extensions (Comix, AllAnime, Lunar) whose
        // code we don't control and which do not reliably call destroy(). In
        // production that leaked ~40 helpers/hour (479 in 12h, 48 of them zombies)
        // until the container hit its memory cap and took the host's swap with it.
        //
        // So the backstop lives here, at the one chokepoint every WebView passes
        // through: track each live provider, and force-destroy any that has gone
        // untouched for IDLE_TTL_MS. A real fetch finishes in seconds — the
        // interceptor's own wait is bounded well under a minute — so a provider
        // idle for five minutes is abandoned by definition. MAX_LIVE is the second
        // bound: past it, reap the least-recently-used regardless of age.
        private const val IDLE_TTL_MS = 5 * 60 * 1000L
        private const val MAX_AUTO_SOLVES = 2
        private val challengeExecutor = java.util.concurrent.Executors.newCachedThreadPool { r ->
            Thread(r, "kcef-challenge").apply { isDaemon = true }
        }
        private const val REAP_INTERVAL_MS = 30_000L

        /**
         * Live browsers allowed at once.
         *
         * Each one costs roughly a quarter of a gigabyte: measured on the live
         * container, 33 jcef_helper processes held 8.3 GB — more than the .NET
         * app (4.5 GB) and this JVM (1.4 GB) put together, and 14.2 GB of a
         * 16 GB cap between them. The backend then grew into the remainder and
         * the runtime aborted with "Out of memory", which Docker turned into a
         * restart loop.
         *
         * 16 was never demand-driven: the catalogue sweep that opens most of
         * these runs FOUR sources concurrently (SeriesQueryService's fan-out
         * gate), so a ceiling of 16 simply let abandoned browsers accumulate to
         * four times the working set before anything reclaimed them. 8 still
         * leaves headroom over that gate while halving the footprint.
         *
         * Override with RENZO_KCEF_MAX_LIVE to tune without a rebuild.
         *
         * 4, not 8: each live browser turns out to cost ~12 PROCESSES, not the
         * 2 originally assumed — there is no zygote to fork from, so every
         * Chromium child is standalone. Measured on the live container, 8
         * browsers reached 99 jcef_helper processes carrying ~3,100 threads,
         * and the container hit its 4,000-pid ceiling (3,977) with memory still
         * at only 10.5G of 16G. Thread creation then failed, the runtime threw
         * OutOfMemoryException and aborted printing "Out of memory." — which
         * reads as a heap problem and is not one.
         *
         * 4 matches the catalogue sweep's own concurrency gate, so it is the
         * real working set rather than a guess.
         */
        private val MAX_LIVE: Int =
            System.getenv("RENZO_KCEF_MAX_LIVE")?.toIntOrNull()?.coerceIn(2, 64) ?: 4

        /** provider -> last time it was created or used. */
        private val liveProviders = ConcurrentHashMap<KcefWebViewProvider, Long>()

        private val reaper: Thread by lazy {
            Thread({
                while (true) {
                    try {
                        Thread.sleep(REAP_INTERVAL_MS)
                        reapStale()
                        sweepLeftoverHelpers()
                    } catch (interrupted: InterruptedException) {
                        Thread.currentThread().interrupt()
                        return@Thread
                    } catch (t: Throwable) {
                        Log.w(TAG, "WebView reaper iteration failed", t)
                    }
                }
            }).apply {
                isDaemon = true
                name = "kcef-webview-reaper"
                start()
            }
        }

        /**
         * Browser creation is serialised, as it has been since October.
         * Creation is milliseconds; page loads (the slow part) stay fully
         * concurrent.
         */
        private val browserCreationLock = Any()

        /**
         * Where browser closes are issued: never inline on whatever thread
         * destroy() runs on, which can be a CEF callback, where destroying the
         * WebContents during observer dispatch trips a Chromium CHECK.
         */
        private val kcefCloser: java.util.concurrent.ScheduledExecutorService =
            java.util.concurrent.Executors.newSingleThreadScheduledExecutor { r ->
                Thread(r, "kcef-closer").apply { isDaemon = true }
            }

        /**
         * Renderers allowed before the valve force-exits the oldest idle ones
         * (RENZO_KCEF_RENDERER_CEILING, 0 = off). A backstop only: browsers now
         * close properly. 40 keeps the helper total under the .NET watchdog's 60.
         */
        private val RENDERER_CEILING: Int =
            System.getenv("RENZO_KCEF_RENDERER_CEILING")?.toIntOrNull()?.coerceAtLeast(0) ?: 40
        private var sweepTicks = 0

        /**
         * PIDs of the live Chromium child processes, read straight from /proc.
         *
         * @param renderersOnly restrict to `--type=renderer`. Anything that KILLS
         *   helpers must pass true. The GPU process and the utility processes
         *   (network service, storage) are app-wide: they serve the CefApp itself
         *   and exist with zero browsers open. Chromium treats their death as a
         *   crash and, after a few, deliberately aborts the browser process —
         *   `trap int3` in libcef.so on CrBrowserMain — which here IS the JVM.
         *   That is exactly what the first version of the leftover sweep did:
         *   nine sidecar crashes in a day, the first 20 minutes after it shipped,
         *   none in the 25 days of kernel log before. Renderers are per page,
         *   their loss is handled, and they are what actually outlive a browser.
         */
        private fun helperPids(renderersOnly: Boolean = false): MutableSet<Long> {
            val pids = HashSet<Long>()
            try {
                val procDirs = java.io.File("/proc").listFiles() ?: return pids
                for (dir in procDirs) {
                    if (!dir.isDirectory) continue
                    val pid = dir.name.toLongOrNull() ?: continue
                    val comm = try {
                        java.io.File(dir, "comm").readText().trim()
                    } catch (t: Throwable) {
                        continue // process exited between listing and reading
                    }
                    if (comm != "jcef_helper") continue
                    // Skip zombies. A helper that has exited but was never reaped
                    // stays in /proc as state Z until its parent waits on it, and
                    // the parent is this JVM, which never does — CEF forked it,
                    // not a java.lang.Process. Counting corpses made the leftover
                    // sweep "force-exit" the same dead PIDs every 30s forever
                    // (~79k kill forks over one day) and kept the number climbing
                    // toward the watchdog's limit for processes that hold no
                    // memory at all.
                    if (isZombie(dir)) continue
                    if (renderersOnly && !isRenderer(dir)) continue
                    pids.add(pid)
                }
            } catch (t: Throwable) {
                Log.w(TAG, "Could not enumerate browser helper processes", t)
            }
            return pids
        }

        /**
         * True when the process was launched with `--type=renderer`. Chromium
         * rewrites a child's argv into ONE space-joined string (setproctitle),
         * so /proc/PID/cmdline holds a single NUL: splitting on NUL alone never
         * found the flag, and every renderer sweep was a no-op from 2026-10-08
         * to 2026-11-05. The exact token keeps the GPU and utility processes,
         * whose death aborts the JVM, out of reach.
         */
        private fun isRenderer(procDir: java.io.File): Boolean = try {
            java.io.File(procDir, "cmdline").readBytes()
                .toString(Charsets.UTF_8)
                .split('\u0000', ' ')
                .any { it == "--type=renderer" }
        } catch (t: Throwable) {
            false // unreadable or gone: never a kill candidate
        }

        /**
         * True for an exited-but-unreaped process. The state is the field after
         * the parenthesised command in /proc/PID/stat; the command may itself
         * contain spaces or parens, hence the LAST ')'.
         */
        private fun isZombie(procDir: java.io.File): Boolean = try {
            val stat = java.io.File(procDir, "stat").readText()
            val close = stat.lastIndexOf(')')
            close >= 0 && close + 2 < stat.length && stat[close + 2] == 'Z'
        } catch (t: Throwable) {
            false
        }

        /**
         * Force-exits helper processes CEF left behind.
         *
         * Shells out to kill(1) rather than using ProcessHandle: this module
         * compiles against the Android API surface, where java.lang.ProcessHandle
         * does not exist.
         */
        private fun killHelpers(pids: Collection<Long>) {
            if (pids.isEmpty()) return
            var killed = 0
            for (pid in pids) {
                try {
                    if (!java.io.File("/proc/$pid").exists()) continue // already gone
                    val proc = Runtime.getRuntime().exec(arrayOf("kill", "-9", pid.toString()))
                    proc.waitFor()
                    killed++
                } catch (t: Throwable) {
                    Log.w(TAG, "Could not force-exit browser helper $pid", t)
                }
            }
            if (killed > 0) {
                Log.w(TAG, "Force-exited $killed browser helper process(es) CEF did not reap")
            }
        }

        /**
         * Backstop sweeps, now that browsers really close (see [BrowserCloser]).
         *
         * With no WebView live, any renderer older than 30 s is left over
         * (Chromium may keep one spare). With WebViews live, attribution is
         * impossible (every renderer is a child of this JVM, forked
         * asynchronously), so the valve goes by count: past [RENDERER_CEILING],
         * the oldest renderers idle longer than the TTL are force-exited down to
         * ten under it. Renderers only: see [helperPids].
         */
        private fun sweepLeftoverHelpers() {
            val renderers = helperPids(renderersOnly = true)
            val now = System.currentTimeMillis()
            KcefStats.renderers.set(renderers.size.toLong())
            KcefStats.helpers.set(helperPids().size.toLong())
            KcefStats.lastScanAt.set(now)
            if (++sweepTicks % 10 == 0) {
                Log.i(TAG, "Browsers: ${liveProviders.size} live WebView(s), ${renderers.size} renderer(s); ${KcefStats.snapshot()}")
            }
            trackCpu(renderers, now)
            if (liveProviders.isEmpty()) {
                // Closes asked for in the last 30 s may still be finishing.
                if (now - lastCloseRequestedAt < 30_000) return
                val leftover = renderers.filter { pid -> processStartMillis(pid)?.let { now - it > 30_000 } == true }
                if (leftover.isEmpty() || liveProviders.isNotEmpty()) return
                Log.w(TAG, "No live WebViews; force-exiting ${leftover.size} leftover renderer process(es)")
                killHelpers(leftover)
                KcefStats.leftoverKills.addAndGet(leftover.size.toLong())
                return
            }
            if (RENDERER_CEILING <= 0 || renderers.size <= RENDERER_CEILING) return
            val floor = (RENDERER_CEILING - 10).coerceIn(0, RENDERER_CEILING)
            // Idle by CPU, not by age: a long-lived page in steady use (a
            // transport page, an extension's reader) is the oldest renderer and
            // must not be the first one killed.
            val victims = renderers
                .mapNotNull { pid -> cpuIdleSince[pid]?.let { pid to it.second } }
                .filter { (_, idleSince) -> now - idleSince > IDLE_TTL_MS }
                .sortedBy { it.second } // idle longest first
                .take((renderers.size - floor).coerceAtLeast(0))
                .map { it.first }
            if (victims.isEmpty()) return
            val msg = "${renderers.size} renderers with ${liveProviders.size} live WebView(s), over the ceiling of $RENDERER_CEILING; force-exiting the ${victims.size} oldest"
            Log.w(TAG, msg)
            System.err.println("[kcef] $msg")
            killHelpers(victims)
            KcefStats.valveKills.addAndGet(victims.size.toLong())
        }

        /** Renderer pid -> (CPU ticks at the last change, when they last changed). */
        private val cpuIdleSince = ConcurrentHashMap<Long, Pair<Long, Long>>()

        @Volatile
        private var lastCloseRequestedAt = 0L

        private fun trackCpu(renderers: Set<Long>, now: Long) {
            cpuIdleSince.keys.retainAll(renderers)
            for (pid in renderers) {
                val ticks = cpuTicks(pid) ?: continue
                val prev = cpuIdleSince[pid]
                if (prev == null || prev.first != ticks) cpuIdleSince[pid] = ticks to now
            }
        }

        /** utime + stime of a process, from /proc/PID/stat fields 14 and 15. */
        private fun cpuTicks(pid: Long): Long? = runCatching {
            val stat = java.io.File("/proc/$pid/stat").readText()
            val fields = stat.substring(stat.lastIndexOf(')') + 2).split(' ')
            fields[11].toLong() + fields[12].toLong()
        }.getOrNull()

        private val bootMillis: Long? by lazy {
            runCatching {
                java.io.File("/proc/stat").readLines()
                    .first { it.startsWith("btime ") }
                    .substringAfter(' ').trim().toLong() * 1000
            }.getOrNull()
        }

        /** Wall-clock start of a process, from /proc/PID/stat field 22 (clock ticks since boot, USER_HZ=100). */
        private fun processStartMillis(pid: Long): Long? = runCatching {
            val boot = bootMillis ?: return null
            val stat = java.io.File("/proc/$pid/stat").readText()
            val fields = stat.substring(stat.lastIndexOf(')') + 2).split(' ')
            boot + fields[19].toLong() * 10
        }.getOrNull()

        private fun reapStale() {
            val now = System.currentTimeMillis()
            val stale = liveProviders.entries
                .filter { now - it.value > IDLE_TTL_MS }
                .map { it.key }
            // Shiori's own Cloudflare browsers bound themselves (one solve, two
            // transport pages) and are neither counted nor reaped here: a reap
            // now really closes a page, so counting them would push extensions'
            // in-use WebViews out.
            val counted = liveProviders.entries.filterNot { stale.contains(it.key) || it.key.exemptFromOverflow }
            val overflow = if (counted.size > MAX_LIVE) {
                counted
                    .sortedBy { it.value }
                    .take(counted.size - MAX_LIVE)
                    .map { it.key }
            } else {
                emptyList()
            }
            val doomed = stale + overflow
            if (doomed.isEmpty()) return
            Log.w(TAG, "Reaping ${doomed.size} abandoned WebView(s) (live=${liveProviders.size})")
            doomed.forEach { provider ->
                // destroy() unregisters; runCatching so one bad browser can't stop
                // the sweep or kill the daemon thread.
                runCatching { provider.destroy() }
                    .onFailure { Log.w(TAG, "Failed to reap a WebView", it) }
                liveProviders.remove(provider)
            }
        }

        private val initHandler: InitBrowserHandler by KoinPlatformTools.defaultContext().get().inject()

        private fun ensureCefApp(): CefApp =
            CefAppBridge.getOrCreate {
                val builder = CefAppBuilder()
                builder.setInstallDir(resolveInstallDir())
                builder.getCefSettings().apply {
                    windowless_rendering_enabled = true
                    persist_session_cookies = true
                    log_severity = CefSettings.LogSeverity.LOGSEVERITY_DISABLE
                    log_file = NULL_DEVICE_PATH
                    trySetBooleanOption("external_message_pump", true)
                    trySetBooleanOption("multi_threaded_message_loop", false)
                    // One profile per sidecar instance (each account's sign-ins are
                    // its own). Unset, CEF picks a default under the home folder,
                    // which every instance would share.
                    System.getenv("RENZO_SIDECAR_CEF_PROFILE")?.takeIf { it.isNotBlank() }?.let {
                        File(it).mkdirs()
                        root_cache_path = it
                        cache_path = it
                    }
                }
                builder.addJcefArgs(
                   "--no-sandbox",
                    "--disable-logging",
                    "--log-file=$NULL_DEVICE_PATH",
                    "--disable-gpu",
                    "--disable-gpu-compositing",
                    "--use-gl=swiftshader",
                    "--off-screen-rendering-enabled",
                    "--disable-dev-shm-usage",
                    "--change-stack-guard-on-fork=disable",
                    // Without this the renderers are forked by a zygote helper,
                    // and that zygote never wait()s them — so an exited renderer
                    // stays a ZOMBIE that even tini (correctly PID 1 here) cannot
                    // reap, because its parent is alive. 48 of the 479 leaked
                    // helpers were in exactly that state. --no-zygote makes the
                    // browser process fork renderers directly, and it does reap
                    // them. Safe here because --no-sandbox is already set (the
                    // zygote exists to serve the sandbox, which we don't use).
                    "--no-zygote",
                    // Cap concurrent renderers. CEF spawns one per site-instance,
                    // so a burst of scheduled jobs against WebView-using sources
                    // would otherwise fan out unbounded; past the cap Chromium
                    // reuses existing renderers instead of forking new ones.
                    "--renderer-process-limit=8",
                )

                try {
                    builder.build()
                } catch (e: UnsupportedPlatformException) {
                    throw IllegalStateException("Unsupported platform for JCEF", e)
                } catch (e: CefInitializationException) {
                    throw IllegalStateException("Failed to initialize JCEF", e)
                } catch (e: InterruptedException) {
                    Thread.currentThread().interrupt()
                    throw IllegalStateException("Interrupted while initializing JCEF", e)
                } catch (e: IOException) {
                    throw IllegalStateException("Unable to install JCEF binaries", e)
                }
            }

        private fun resolveInstallDir(): File {
            val configured = System.getProperty("jcef.dir")
            Log.d(TAG, "JCEF Directory $configured")
            val base = configured?.let(::File) ?: File(System.getProperty("user.home"), ".suwayomi/jcef")
            if (!base.exists() && !base.mkdirs()) {
                throw IllegalStateException("Unable to create JCEF install directory at ${base.absolutePath}")
            }
            return base
        }

        fun ensureRuntimeReady() {
            val installDir = resolveInstallDir()
            ensureCefApp()
            JoglNativeLoader.ensureLoaded(installDir)
        }

        private fun CefSettings.trySetBooleanOption(fieldName: String, value: Boolean) {
            val field = runCatching { javaClass.getDeclaredField(fieldName) }.getOrNull()
            if (field == null) {
                if (missingSettingsFields.add(fieldName)) {
                    Log.i(TAG, "CefSettings does not expose '$fieldName'; skipping toggle")
                }
                return
            }
            runCatching {
                field.isAccessible = true
                field.setBoolean(this, value)
            }.onFailure {
                Log.w(TAG, "Unable to set CefSettings.$fieldName", it)
            }
        }
    }

    public interface InitBrowserHandler {
        public fun init(provider: KcefWebViewProvider)
    }

    private data class InitialRequestData(
        private val additionalHttpHeaders: Map<String, String>? = null,
        private val myPostData: ByteArray? = null,
    ) {
        fun apply(request: CefRequest?) {
            request?.apply {
                Log.v(TAG, "Initial request: applying headers and post data")
                if (!additionalHttpHeaders.isNullOrEmpty()) {
                    additionalHttpHeaders.forEach {
                        setHeaderByName(it.key, it.value, true)
                    }
                }

                if (myPostData != null) {
                    postData =
                        CefPostData.create().apply {
                            addElement(
                                CefPostDataElement.create().apply {
                                    setToBytes(myPostData.size, myPostData)
                                },
                            )
                        }
                }
            }
        }
    }

    private fun requireClient(): CefClient {
        // Any browser creation counts as activity — keeps an in-use WebView out of
        // the reaper's sights (a request is bounded at 60s; the TTL is 5 minutes).
        touch()
        return cefClient ?: throw IllegalStateException("JCEF client is not initialized")
    }

    /** Creates this WebView's browser, registered with its [BrowserCloser]. */
    private fun newBrowser(url: String): CefBrowser {
        val client = requireClient()
        val closer = browserCloser ?: throw IllegalStateException("JCEF client is not initialized")
        val created = synchronized(browserCreationLock) {
            closer.create { client.createBrowser(url, true, false).apply { createImmediately() } }
        }
        created.ensureInitialSize()
        return created
    }

    private fun createBrowserForUrl(url: String): CefBrowser = newBrowser(url)

    private fun createBrowserWithHtml(html: String): CefBrowser =
        newBrowser(BLANK_URI).apply {
            val encoded = Base64.getEncoder().encodeToString(html.toByteArray(StandardCharsets.UTF_8))
            loadURL("data:text/html;base64,$encoded")
        }

    /**
     * Point the EXISTING browser at [url], creating one only on first use.
     *
     * Every navigation used to close the browser and build a new one, and each
     * CefBrowser forks its own jcef_helper renderer. CEF's close is
     * asynchronous and the renderer routinely outlived it, so a single
     * long-lived WebView leaked one helper process PER PAGE LOAD.
     *
     * That leak was invisible to the live-provider reaper below, which only
     * ever saw one provider no matter how many pages it had loaded — which is
     * why raising or lowering MAX_LIVE never moved the helper count, and why
     * the container kept reaching its pid ceiling with memory half free.
     *
     * Navigating in place forks nothing: the renderer is reused for the life of
     * the WebView and dies with it. Request headers and POST bodies still
     * apply, because [initialRequestData] is consumed by the request handler on
     * the next request rather than baked into browser construction.
     */
    private fun navigateTo(url: String) {
        selfNavigation.set(true)
        val existing = browser
        if (existing != null) {
            touch()
            existing.loadURL(url)
        } else {
            browser = createBrowserForUrl(url)
        }
    }

    /** As [navigateTo], for inline HTML. */
    private fun navigateToHtml(html: String) {
        selfNavigation.set(true)
        val existing = browser
        if (existing != null) {
            touch()
            val encoded = Base64.getEncoder().encodeToString(html.toByteArray(StandardCharsets.UTF_8))
            existing.loadURL("data:text/html;base64,$encoded")
        } else {
            browser = createBrowserWithHtml(html)
        }
    }

    private fun CefBrowser.ensureInitialSize() {
        val width = currentViewWidth()
        val height = currentViewHeight()
        BrowserInterop.wasResized(this, width, height)
    }

    private fun currentViewWidth(): Int =
        max(
            view.width.takeIf { it > 0 }
                ?: view.measuredWidth.takeIf { it > 0 }
                ?: view.minimumWidth.takeIf { it > 0 }
                ?: 1,
            1,
        )

    private fun currentViewHeight(): Int =
        max(
            view.height.takeIf { it > 0 }
                ?: view.measuredHeight.takeIf { it > 0 }
                ?: view.minimumHeight.takeIf { it > 0 }
                ?: 1,
            1,
        )

    private class CefWebResourceRequest(
        val request: CefRequest?,
        val frame: CefFrame?,
        val redirect: Boolean,
    ) : WebResourceRequest {
        override fun getUrl(): Uri = Uri.parse(request?.url)

        override fun isForMainFrame(): Boolean = frame?.isMain ?: false

        override fun isRedirect(): Boolean = redirect

        override fun hasGesture(): Boolean = false

        override fun getMethod(): String = request?.method ?: "GET"

        override fun getRequestHeaders(): Map<String, String> {
            val headers = mutableMapOf<String, String>()
            request?.getHeaderMap(headers)
            return headers
        }
    }

    private fun httpStatusText(code: Int): String =
        when (code) {
            400 -> "Bad Request"
            401 -> "Unauthorized"
            403 -> "Forbidden"
            404 -> "Not Found"
            408 -> "Request Timeout"
            409 -> "Conflict"
            410 -> "Gone"
            412 -> "Precondition Failed"
            413 -> "Payload Too Large"
            415 -> "Unsupported Media Type"
            418 -> "I'm a teapot"
            429 -> "Too Many Requests"
            in 400..499 -> "Client Error"
            500 -> "Internal Server Error"
            502 -> "Bad Gateway"
            503 -> "Service Unavailable"
            504 -> "Gateway Timeout"
            in 500..599 -> "Server Error"
            else -> "HTTP Error"
        }

    @Suppress("DEPRECATION")
    private fun notifyLegacyError(errorCode: Int, description: String, failingUrl: String) {
        viewClient.onReceivedError(view, errorCode, description, failingUrl)
    }

    private inner class DisplayHandler : CefDisplayHandlerAdapter() {
        override fun onConsoleMessage(
            browser: CefBrowser,
            level: CefSettings.LogSeverity,
            message: String,
            source: String,
            line: Int,
        ): Boolean {
            // Page errors are how a WebView-driven extension fails silently
            // (a hook that threw, a blocked script); keep them visible.
            if (level == CefSettings.LogSeverity.LOGSEVERITY_ERROR || level == CefSettings.LogSeverity.LOGSEVERITY_WARNING) {
                Log.i(TAG, "console[$level] ${source.take(120)}:$line ${message.take(300)}")
            } else {
                Log.v(TAG, "$source:$line[$level]: $message")
            }
            return true
        }

        override fun onAddressChange(
            browser: CefBrowser,
            frame: CefFrame,
            url: String,
        ) {
            Log.d(TAG, "Navigate to $url")
        }

        override fun onStatusMessage(
            browser: CefBrowser,
            value: String,
        ) {
            Log.v(TAG, "Status update: $value")
        }
    }

    private inner class LoadHandler : CefLoadHandlerAdapter() {
        override fun onLoadEnd(
            browser: CefBrowser,
            frame: CefFrame,
            httpStatusCode: Int,
        ) {
            val url = frame.url ?: ""
            val syntheticRequest = buildSyntheticRequest(frame)
            Log.v(TAG, "Load end $url")
            if (frame.isMain) Log.i(TAG, "Main frame loaded ($httpStatusCode) ${url.take(160)}")
            if (!frame.isMain) {
                // Android reports the page lifecycle for the MAIN frame only.
                // Every iframe used to fire onPageFinished too (and, below,
                // onReceivedError) — "about:srcdoc ERR_ABORTED" from an embed
                // reached extensions as a failed page.
                if (httpStatusCode >= 400) {
                    handler.post { viewClient.onReceivedHttpError(view, syntheticRequest, buildSyntheticResponse(httpStatusCode)) }
                }
                return
            }
            afterMainFrameLoad(browser, url) { reportPageFinished(url, httpStatusCode, syntheticRequest) }
        }

        private fun reportPageFinished(url: String, httpStatusCode: Int, syntheticRequest: WebResourceRequest) {
            handler.post {
                if (httpStatusCode == 404) {
                    notifyLegacyError(WebViewClient.ERROR_FILE_NOT_FOUND, "Not Found", url)
                }
                if (httpStatusCode == 429) {
                    notifyLegacyError(WebViewClient.ERROR_TOO_MANY_REQUESTS, "Too Many Requests", url)
                }
                if (httpStatusCode >= 400) {
                    val syntheticResponse = buildSyntheticResponse(httpStatusCode)
                    viewClient.onReceivedHttpError(view, syntheticRequest, syntheticResponse)
                }
                viewClient.onPageFinished(view, url)
                chromeClient.onProgressChanged(view, 100)
            }
        }

        override fun onLoadError(
            browser: CefBrowser,
            frame: CefFrame,
            errorCode: CefLoadHandler.ErrorCode,
            errorText: String,
            failedUrl: String,
        ) {
            Log.w(TAG, "Load error ($failedUrl) [$errorCode]: $errorText")
            // The legacy onReceivedError is for the main resource only.
            if (!frame.isMain) return
            handler.post {
                notifyLegacyError(
                    WebViewClient.ERROR_UNKNOWN,
                    errorText,
                    frame.url ?: failedUrl,
                )
            }
        }

        override fun onLoadStart(
            browser: CefBrowser,
            frame: CefFrame,
            transitionType: CefRequest.TransitionType,
        ) {
            Log.v(TAG, "Load start, pushing mappings")
            mappings.forEach {
                val js =
                    """
                        window.${it.interfaceName} = window.${it.interfaceName} || {}
                        window.${it.interfaceName}.${it.functionName} = async function() {
                            const args = await Promise.all(Array.from(arguments));
                            return new Promise((resolve, reject) => {
                                window.$QUERY_FN({
                                    request: JSON.stringify({
                                        functionName: ${Json.encodeToString(it.functionName)},
                                        interfaceName: ${Json.encodeToString(it.interfaceName)},
                                        args,
                                    }),
                                    persistent: false,
                                    onSuccess: resolve,
                                    onFailure: (_, err) => reject(err),
                                })
                            });
                        }
                    """
                browser.executeJavaScript(js, "SUWAYOMI ${it.toNice()}", 0)
            }

            if (frame.isMain) handler.post { viewClient.onPageStarted(view, frame.url, null) }
        }

        private fun buildSyntheticRequest(frame: CefFrame): WebResourceRequest {
            val uri = Uri.parse(frame.url ?: BLANK_URI)
            val isMain = frame.isMain
            return object : WebResourceRequest {
                override fun getUrl(): Uri = uri
                override fun isForMainFrame(): Boolean = isMain
                override fun isRedirect(): Boolean = false
                override fun hasGesture(): Boolean = false
                override fun getMethod(): String = "GET"
                override fun getRequestHeaders(): Map<String, String> = emptyMap()
            }
        }

        private fun buildSyntheticResponse(httpStatusCode: Int): WebResourceResponse =
            WebResourceResponse(
                null,
                StandardCharsets.UTF_8.name(),
                httpStatusCode,
                httpStatusText(httpStatusCode),
                emptyMap(),
                null,
            )
    }

    private inner class MessageRouterHandler : CefMessageRouterHandlerAdapter() {
        override fun onQuery(
            browser: CefBrowser,
            frame: CefFrame,
            queryId: Long,
            request: String,
            persistent: Boolean,
            callback: CefQueryCallback,
        ): Boolean {
            val invoke =
                try {
                    Json.decodeFromString<FunctionCall>(request)
                } catch (e: Exception) {
                    Log.w(TAG, "Invalid request received $e")
                    return false
                }

            if (invoke.interfaceName == EVAL_INTERFACE) {
                handleEvalResult(
                    invoke.functionName,
                    invoke.args.getOrNull(0),
                    invoke.args.getOrNull(1),
                )
                callback.success("")
                return true
            }

            mappingIndex[mappingKey(invoke.interfaceName, invoke.functionName)]?.let {
                    handler.post {
                        try {
                            Log.v(
                                TAG,
                                "Received request to invoke ${it.toNice()} with ${invoke.args.size} args",
                            )
                            val retval = it.fn.call(it.obj, *invoke.args)
                            callback.success(retval.toString())
                        } catch (e: Exception) {
                            Log.w(TAG, "JS-invoke on ${it.toNice()} failed:", e)
                            callback.failure(0, e.message)
                        }
                    }
                    return true
                }
            return false
        }
    }

    private abstract class ArrayResponseResourceHandler : CefResourceHandlerAdapter() {
        protected var resolvedData: ByteArray? = null
        protected var readOffset = 0

        override fun getResponseHeaders(
            response: CefResponse,
            responseLength: IntRef,
            redirectUrl: StringRef,
        ) {
            responseLength.set(resolvedData?.size ?: 0)
            response.status = 200
            response.statusText = "OK"
            response.mimeType = "text/html"
        }

        override fun readResponse(
            dataOut: ByteArray,
            bytesToRead: Int,
            bytesRead: IntRef,
            callback: CefCallback,
        ): Boolean {
            val data = resolvedData ?: return false
            val bytesToTransfer = minOf(bytesToRead, data.size - readOffset)
            Log.v(
                TAG,
                "readResponse: $readOffset/${data.size}, reading $bytesToRead->$bytesToTransfer",
            )
            data.copyInto(dataOut, startIndex = readOffset, endIndex = readOffset + bytesToTransfer)
            bytesRead.set(bytesToTransfer)
            readOffset += bytesToTransfer
            return bytesToTransfer != 0
        }
    }

    private inner class WebResponseResourceHandler(
        val webResponse: WebResourceResponse,
    ) : ArrayResponseResourceHandler() {
        override fun processRequest(
            request: CefRequest,
            callback: CefCallback,
        ): Boolean {
            Log.v(TAG, "Handling request from client's response for ${request.url}")
            try {
                val dataStream = webResponse.data
                if (dataStream == null) {
                    Log.w(TAG, "Client response stream missing for ${request.url}")
                    resolvedData = ByteArray(0)
                } else {
                    dataStream.use { stream ->
                        resolvedData = stream.readAllBytesCompat()
                    }
                    Log.v(TAG, "Resolved client response for ${resolvedData?.size ?: 0} bytes")
                }
            } catch (e: IOException) {
                Log.w(TAG, "Failed to read client data", e)
            }
            callback.Continue()
            return true
        }

        override fun getResponseHeaders(
            response: CefResponse,
            responseLength: IntRef,
            redirectUrl: StringRef,
        ) {
            super.getResponseHeaders(response, responseLength, redirectUrl)
            webResponse.responseHeaders?.forEach { response.setHeaderByName(it.key, it.value, true) }
            response.status = webResponse.statusCode
            response.mimeType = webResponse.mimeType
        }
    }

    private inner class HtmlResponseResourceHandler(
        val html: String,
    ) : ArrayResponseResourceHandler() {
        override fun processRequest(
            request: CefRequest,
            callback: CefCallback,
        ): Boolean {
            Log.v(TAG, "Handling request from HTML cache for ${request.url}")
            resolvedData = html.toByteArray()
            callback.Continue()
            return true
        }
    }

    private inner class ResourceRequestHandler : CefResourceRequestHandlerAdapter() {
        override fun onBeforeResourceLoad(
            browser: CefBrowser?,
            frame: CefFrame?,
            request: CefRequest,
        ): Boolean {
            initialRequestData?.apply(request)
            initialRequestData = null
            // A site we hold a Cloudflare clearance for gets the user agent the
            // clearance was issued to (the external solver's); under any other
            // one Cloudflare refuses it and serves the challenge again.
            // Measured: the same clearance, Chrome UA -> "Just a moment..." for
            // 50 s; solver UA -> the page in 1 s. Same rule as the HTTP side
            // (UserAgentInterceptor).
            val clearanceUa = if (isolated) null else runCatching { java.net.URI(request.url).host }.getOrNull()
                ?.let { eu.kanade.tachiyomi.network.interceptor.ChallengeSolver.userAgentFor(it) }
            request.setHeaderByName("user-agent", clearanceUa ?: settings.userAgentString, true)

            // Android asks shouldOverrideUrlLoading about NAVIGATIONS the page
            // starts — not about every image, script and XHR, and not about the
            // app's own loadUrl. Asking for everything let an extension that
            // guards its page against navigation cancel its own resources.
            val type = request.resourceType
            val isDocument = type == CefRequest.ResourceType.RT_MAIN_FRAME || type == CefRequest.ResourceType.RT_SUB_FRAME
            val ownNavigation = type == CefRequest.ResourceType.RT_MAIN_FRAME && selfNavigation.getAndSet(false)
            val cancel =
                isDocument && !ownNavigation &&
                    viewClient.shouldOverrideUrlLoading(
                        view,
                        CefWebResourceRequest(request, frame, false),
                    )
            Log.v(TAG, "Resource ${request.url}, result is cancel? $cancel")

            handler.post { viewClient.onLoadResource(view, frame?.url) }

            return cancel || settings.blockNetworkLoads
        }

        override fun getResourceHandler(
            browser: CefBrowser,
            frame: CefFrame,
            request: CefRequest,
        ): CefResourceHandler? {
            val isInitialLoad = frame.url.isEmpty() && request.method == "GET"
            Log.v(TAG, "Request ${request.method} ${request.url} is initial? $isInitialLoad")
            val response =
                if (isInitialLoad) {
                    null
                } else {
                    viewClient.shouldInterceptRequest(
                        view,
                        CefWebResourceRequest(request, frame, false),
                    )
                }
            if (response == null) {
                val key = request.url.trimEnd('/')
                urlHttpMapping[key]?.let {
                    // Served ONCE, as the document loadDataWithBaseURL asked for.
                    // Kept forever, a later load of the same URL — the page's
                    // own reload, a Cloudflare challenge reloading itself after
                    // it passes, our reload after solving — got the stale HTML
                    // again instead of the network, which can loop forever.
                    if (request.resourceType == CefRequest.ResourceType.RT_MAIN_FRAME) urlHttpMapping.remove(key)
                    return HtmlResponseResourceHandler(it)
                }
            }
            response ?: return null
            return WebResponseResourceHandler(response)
        }
    }

    private inner class RequestHandler : CefRequestHandlerAdapter() {
        override fun getResourceRequestHandler(
            browser: CefBrowser,
            frame: CefFrame,
            request: CefRequest,
            isNavigation: Boolean,
            isDownload: Boolean,
            requestInitiator: String,
            disableDefaultHandling: BoolRef,
        ): CefResourceRequestHandler? = ResourceRequestHandler()

    }

    private inner class FocusHandler : CefFocusHandler {
        override fun onTakeFocus(browser: CefBrowser?, next: Boolean) {
            // No-op; we never hand focus back to the host view when running headless.
        }

        override fun onGotFocus(browser: CefBrowser?) {
            // Headless/off-screen context: acknowledge focus but never forward to the stub WebView.
        }

        override fun onSetFocus(browser: CefBrowser?, source: CefFocusHandler.FocusSource?): Boolean {
            browser?.setFocus(true)
            return true
        }
    }

    private inner class HeadlessRenderHandler : CefRenderHandlerAdapter() {
        private val frameLock = Any()
        private var frame: RenderFrame? = null

        override fun getViewRect(browser: CefBrowser): Rectangle = viewBounds()

        override fun addOnPaintListener(listener: Consumer<CefPaintEvent>) {
            // Rendering is handled via onPaint; listeners are not used in headless mode.
        }

        override fun setOnPaintListener(listener: Consumer<CefPaintEvent>) {
            // No-op. Consumers should rely on onPaint callbacks instead.
        }

        override fun removeOnPaintListener(listener: Consumer<CefPaintEvent>) {
            // No-op. Nothing to clean up.
        }

        override fun onPaint(
            browser: CefBrowser,
            popup: Boolean,
            dirtyRects: Array<Rectangle>,
            buffer: ByteBuffer,
            width: Int,
            height: Int,
        ) {
            if (width <= 0 || height <= 0) {
                return
            }
            val renderFrame = ensureFrame(width, height)
            buffer.order(ByteOrder.LITTLE_ENDIAN)
            buffer.position(0)
            val dst = (renderFrame.image.raster.dataBuffer as DataBufferInt).data
            buffer.asIntBuffer().get(dst, 0, width * height)
            synchronized(frameLock) {
                frame = renderFrame
            }
            view.postInvalidate()
        }

        fun drawInto(canvas: Canvas) {
            val snapshot = synchronized(frameLock) { frame } ?: return
            if ((backgroundColor ushr 24) != 0) {
                canvas.drawColor(backgroundColor)
            }
            canvas.drawBitmap(snapshot.bitmap, 0f, 0f, null)
        }

        fun contentWidth(): Int = synchronized(frameLock) { frame?.width ?: currentViewWidth() }

        fun contentHeight(): Int = synchronized(frameLock) { frame?.height ?: currentViewHeight() }

        fun clear() {
            synchronized(frameLock) {
                frame = null
            }
        }

        private fun ensureFrame(width: Int, height: Int): RenderFrame {
            val existing = synchronized(frameLock) { frame }
            if (existing != null && existing.width == width && existing.height == height) {
                return existing
            }
            Log.v(TAG, "Headless render surface resized to $width x $height")
            val image = BufferedImage(width, height, BufferedImage.TYPE_INT_ARGB_PRE)
            val bitmap = Bitmap(image)
            val created = RenderFrame(width, height, image, bitmap)
            synchronized(frameLock) {
                frame = created
            }
            return created
        }

        private fun viewBounds(): Rectangle =
            Rectangle(0, 0, currentViewWidth(), currentViewHeight())
    }

    /**
     * Closes this WebView's browser for real.
     *
     * A windowless JCEF browser asks its client's doClose whether it may close.
     * With no life-span handler that falls to CefBrowser_N.doClose(), which
     * vetoes the close unless setCloseAllowed() was called (it posts a
     * WINDOW_CLOSING to a window an off-screen browser does not have). Nothing
     * here ever allowed it, so NO browser ever closed: every "destroyed"
     * WebView kept its page and renderer running for the life of the JVM, about
     * one leftover renderer per WebView created, until the .NET watchdog
     * recycled the whole sidecar at 60 helpers (14-90 times a day, Nov 2026).
     *
     * The close is allowed only when Shiori asked for it, so a page's own
     * window.close() is still refused as before. It is issued from
     * [kcefCloser], and waits for onAfterCreated when destroy() comes first.
     */
    private class BrowserCloser(private val client: CefClient) : CefLifeSpanHandlerAdapter() {
        private var browser: CefBrowser? = null
        private var created = false
        private var closing = false
        private val issued = java.util.concurrent.atomic.AtomicBoolean(false)

        fun create(make: () -> CefBrowser): CefBrowser = synchronized(this) {
            // destroy() got here first: never make a browser nothing will close.
            check(!closing) { "WebView destroyed" }
            make().also { browser = it }
        }

        override fun onAfterCreated(b: CefBrowser) {
            val closeNow = synchronized(this) {
                created = true
                closing
            }
            if (closeNow) kcefCloser.execute { closeNow(b) }
        }

        override fun doClose(b: CefBrowser): Boolean = synchronized(this) { !closing }

        override fun onBeforeClose(b: CefBrowser) {
            val (asked, main) = synchronized(this) { closing to (b === browser) }
            if (!main) return // a popup the page opened: not ours to count
            KcefStats.closed.incrementAndGet()
            if (asked) {
                KcefStats.pendingCloses.decrementAndGet()
            } else {
                Log.w(TAG, "A browser closed without destroy() (the page closed itself)")
            }
        }

        /** Asks CEF to close the browser and then disposes the client. Idempotent. */
        fun close() {
            val (b, ready) = synchronized(this) {
                if (closing) return
                closing = true
                browser to created
            }
            if (b == null) {
                kcefCloser.execute { runCatching { client.dispose() } }
                return
            }
            KcefStats.pendingCloses.incrementAndGet()
            lastCloseRequestedAt = System.currentTimeMillis()
            if (ready) {
                kcefCloser.execute { closeNow(b) }
            } else {
                // onAfterCreated normally gets there first; this only covers a
                // creation that never completes (a wedged UI thread).
                kcefCloser.schedule({ closeNow(b) }, 5, java.util.concurrent.TimeUnit.MINUTES)
            }
        }

        private fun closeNow(b: CefBrowser) {
            // Never closed before onAfterCreated: close(true) would only set
            // isClosing_ on a browser with no native side yet, and then no later
            // close could work. The fallback just waits for onAfterCreated.
            if (!synchronized(this) { created }) {
                Log.w(TAG, "A destroyed WebView's browser still hasn't finished creating after 5 min")
                return
            }
            if (!issued.compareAndSet(false, true)) return
            KcefStats.closesRequested.incrementAndGet()
            runCatching { b.setCloseAllowed() }
            runCatching { b.close(true) }.onFailure { Log.w(TAG, "Browser close failed", it) }
            // Completes once onBeforeClose has removed the browser from the client.
            runCatching { client.dispose() }
        }
    }

    private data class RenderFrame(
        val width: Int,
        val height: Int,
        val image: BufferedImage,
        val bitmap: Bitmap,
    )

    private fun handleTouchEvent(event: MotionEvent): Boolean {
        val cefBrowser = browser ?: return false
        if (event.actionMasked == MotionEvent.ACTION_SCROLL) {
            return handleScrollEvent(event)
        }
        if (event.pointerCount == 0) {
            return false
        }
        sendMouseEvent(cefBrowser, event, treatAsHover = false)
        return true
    }

    private fun handleHoverEvent(event: MotionEvent): Boolean {
        val cefBrowser = browser ?: return false
        sendMouseEvent(cefBrowser, event, treatAsHover = true)
        return true
    }

    private fun handleScrollEvent(event: MotionEvent): Boolean {
        val cefBrowser = browser ?: return false
        val verticalDelta = -event.getAxisValue(MotionEvent.AXIS_VSCROLL)
        val horizontalDelta = event.getAxisValue(MotionEvent.AXIS_HSCROLL)
        if (verticalDelta == 0f && horizontalDelta == 0f) {
            return false
        }
        val modifiers = translateMetaState(event.metaState)
        if (verticalDelta != 0f) {
            val wheelEvent =
                AwtMouseWheelEvent(
                    awtEventComponent,
                    AwtMouseEvent.MOUSE_WHEEL,
                    System.currentTimeMillis(),
                    modifiers,
                    event.x.roundToInt(),
                    event.y.roundToInt(),
                    0,
                    false,
                    AwtMouseWheelEvent.WHEEL_UNIT_SCROLL,
                    1,
                    (verticalDelta * WHEEL_TICKS_PER_SCROLL).roundToInt(),
                )
            BrowserInterop.sendMouseWheelEvent(cefBrowser, wheelEvent)
        }
        if (horizontalDelta != 0f) {
            val wheelEvent =
                AwtMouseWheelEvent(
                    awtEventComponent,
                    AwtMouseEvent.MOUSE_WHEEL,
                    System.currentTimeMillis(),
                    modifiers or AwtInputEvent.SHIFT_DOWN_MASK,
                    event.x.roundToInt(),
                    event.y.roundToInt(),
                    0,
                    false,
                    AwtMouseWheelEvent.WHEEL_UNIT_SCROLL,
                    1,
                    (-horizontalDelta * WHEEL_TICKS_PER_SCROLL).roundToInt(),
                )
            BrowserInterop.sendMouseWheelEvent(cefBrowser, wheelEvent)
        }
        return true
    }

    private fun sendMouseEvent(browser: CefBrowser, event: MotionEvent, treatAsHover: Boolean) {
        val action = event.actionMasked
        val id =
            when (action) {
                MotionEvent.ACTION_DOWN, MotionEvent.ACTION_POINTER_DOWN -> AwtMouseEvent.MOUSE_PRESSED
                MotionEvent.ACTION_UP, MotionEvent.ACTION_POINTER_UP -> AwtMouseEvent.MOUSE_RELEASED
                MotionEvent.ACTION_HOVER_MOVE -> AwtMouseEvent.MOUSE_MOVED
                MotionEvent.ACTION_HOVER_ENTER -> AwtMouseEvent.MOUSE_ENTERED
                MotionEvent.ACTION_HOVER_EXIT -> AwtMouseEvent.MOUSE_EXITED
                MotionEvent.ACTION_MOVE -> if (event.buttonState != 0) AwtMouseEvent.MOUSE_DRAGGED else AwtMouseEvent.MOUSE_MOVED
                MotionEvent.ACTION_CANCEL -> AwtMouseEvent.MOUSE_RELEASED
                else -> return
            }
        if (treatAsHover && action !in HOVER_ACTIONS) {
            return
        }
        val pointerIndex = event.actionIndex.coerceAtLeast(0).coerceAtMost(event.pointerCount - 1)
        val buttonInfo = resolveButtonInfo(event.buttonState, action == MotionEvent.ACTION_DOWN || action == MotionEvent.ACTION_UP)
        val modifiers = translateMetaState(event.metaState) or buttonInfo.mask
        val awtEvent =
            AwtMouseEvent(
                awtEventComponent,
                id,
                System.currentTimeMillis(),
                modifiers,
                event.getX(pointerIndex).roundToInt(),
                event.getY(pointerIndex).roundToInt(),
                1,
                false,
                buttonInfo.button,
            )
        BrowserInterop.sendMouseEvent(browser, awtEvent)
    }

    private data class ButtonInfo(val button: Int, val mask: Int)

    private fun resolveButtonInfo(buttonState: Int, defaultPrimary: Boolean): ButtonInfo {
        var resolvedState = buttonState
        if (resolvedState == 0 && defaultPrimary) {
            resolvedState = MotionEvent.BUTTON_PRIMARY
        }
        return when {
            resolvedState and MotionEvent.BUTTON_PRIMARY != 0 -> ButtonInfo(AwtMouseEvent.BUTTON1, AwtInputEvent.BUTTON1_DOWN_MASK)
            resolvedState and MotionEvent.BUTTON_SECONDARY != 0 -> ButtonInfo(AwtMouseEvent.BUTTON3, AwtInputEvent.BUTTON3_DOWN_MASK)
            resolvedState and MotionEvent.BUTTON_TERTIARY != 0 -> ButtonInfo(AwtMouseEvent.BUTTON2, AwtInputEvent.BUTTON2_DOWN_MASK)
            else -> ButtonInfo(AwtMouseEvent.NOBUTTON, 0)
        }
    }

    private fun translateMetaState(metaState: Int): Int {
        var modifiers = 0
        if ((metaState and KeyEvent.META_SHIFT_ON) != 0) {
            modifiers = modifiers or AwtInputEvent.SHIFT_DOWN_MASK
        }
        if ((metaState and KeyEvent.META_CTRL_ON) != 0) {
            modifiers = modifiers or AwtInputEvent.CTRL_DOWN_MASK
        }
        if ((metaState and KeyEvent.META_ALT_ON) != 0) {
            modifiers = modifiers or AwtInputEvent.ALT_DOWN_MASK
        }
        if ((metaState and KeyEvent.META_META_ON) != 0) {
            modifiers = modifiers or AwtInputEvent.META_DOWN_MASK
        }
        return modifiers
    }

    private fun handleKeyDown(event: KeyEvent): Boolean {
        val cefBrowser = browser ?: return false
        val keyDown = buildAwtKeyEvent(event, AwtKeyEvent.KEY_PRESSED) ?: return false
        BrowserInterop.sendKeyEvent(cefBrowser, keyDown)
        buildAwtKeyEvent(event, AwtKeyEvent.KEY_TYPED)?.let { BrowserInterop.sendKeyEvent(cefBrowser, it) }
        return true
    }

    private fun handleKeyUp(event: KeyEvent): Boolean {
        val cefBrowser = browser ?: return false
        val keyUp = buildAwtKeyEvent(event, AwtKeyEvent.KEY_RELEASED) ?: return false
        BrowserInterop.sendKeyEvent(cefBrowser, keyUp)
        return true
    }

    private fun buildAwtKeyEvent(event: KeyEvent, id: Int): AwtKeyEvent? {
        val keyCode = translateKeyCode(event.keyCode)
        val keyChar =
            when (id) {
                AwtKeyEvent.KEY_TYPED -> {
                    val unicode = event.unicodeChar
                    if (unicode == 0) {
                        AwtKeyEvent.CHAR_UNDEFINED
                    } else {
                        unicode.toChar()
                    }
                }
                else -> AwtKeyEvent.CHAR_UNDEFINED
            }
        if (keyCode == AwtKeyEvent.VK_UNDEFINED && keyChar == AwtKeyEvent.CHAR_UNDEFINED) {
            return null
        }
        val location = keyLocationFor(event.keyCode)
        return AwtKeyEvent(
            awtEventComponent,
            id,
            System.currentTimeMillis(),
            translateMetaState(event.metaState),
            keyCode,
            keyChar,
            location,
        )
    }

    private fun translateKeyCode(androidCode: Int): Int =
        when {
            androidCode in KeyEvent.KEYCODE_A..KeyEvent.KEYCODE_Z -> AwtKeyEvent.VK_A + (androidCode - KeyEvent.KEYCODE_A)
            androidCode in KeyEvent.KEYCODE_0..KeyEvent.KEYCODE_9 -> AwtKeyEvent.VK_0 + (androidCode - KeyEvent.KEYCODE_0)
            androidCode in KeyEvent.KEYCODE_NUMPAD_0..KeyEvent.KEYCODE_NUMPAD_9 -> AwtKeyEvent.VK_NUMPAD0 + (androidCode - KeyEvent.KEYCODE_NUMPAD_0)
            androidCode == KeyEvent.KEYCODE_ENTER -> AwtKeyEvent.VK_ENTER
            androidCode == KeyEvent.KEYCODE_DPAD_LEFT -> AwtKeyEvent.VK_LEFT
            androidCode == KeyEvent.KEYCODE_DPAD_RIGHT -> AwtKeyEvent.VK_RIGHT
            androidCode == KeyEvent.KEYCODE_DPAD_UP -> AwtKeyEvent.VK_UP
            androidCode == KeyEvent.KEYCODE_DPAD_DOWN -> AwtKeyEvent.VK_DOWN
            androidCode == KeyEvent.KEYCODE_DPAD_CENTER -> AwtKeyEvent.VK_SPACE
            androidCode == KeyEvent.KEYCODE_DEL -> AwtKeyEvent.VK_BACK_SPACE
            androidCode == KeyEvent.KEYCODE_FORWARD_DEL -> AwtKeyEvent.VK_DELETE
            androidCode == KeyEvent.KEYCODE_TAB -> AwtKeyEvent.VK_TAB
            androidCode == KeyEvent.KEYCODE_SPACE -> AwtKeyEvent.VK_SPACE
            androidCode == KeyEvent.KEYCODE_ESCAPE -> AwtKeyEvent.VK_ESCAPE
            androidCode == KeyEvent.KEYCODE_MOVE_HOME -> AwtKeyEvent.VK_HOME
            androidCode == KeyEvent.KEYCODE_MOVE_END -> AwtKeyEvent.VK_END
            androidCode == KeyEvent.KEYCODE_PAGE_UP -> AwtKeyEvent.VK_PAGE_UP
            androidCode == KeyEvent.KEYCODE_PAGE_DOWN -> AwtKeyEvent.VK_PAGE_DOWN
            androidCode == KeyEvent.KEYCODE_F1 -> AwtKeyEvent.VK_F1
            androidCode == KeyEvent.KEYCODE_F2 -> AwtKeyEvent.VK_F2
            androidCode == KeyEvent.KEYCODE_F3 -> AwtKeyEvent.VK_F3
            androidCode == KeyEvent.KEYCODE_F4 -> AwtKeyEvent.VK_F4
            androidCode == KeyEvent.KEYCODE_F5 -> AwtKeyEvent.VK_F5
            androidCode == KeyEvent.KEYCODE_F6 -> AwtKeyEvent.VK_F6
            androidCode == KeyEvent.KEYCODE_F7 -> AwtKeyEvent.VK_F7
            androidCode == KeyEvent.KEYCODE_F8 -> AwtKeyEvent.VK_F8
            androidCode == KeyEvent.KEYCODE_F9 -> AwtKeyEvent.VK_F9
            androidCode == KeyEvent.KEYCODE_F10 -> AwtKeyEvent.VK_F10
            androidCode == KeyEvent.KEYCODE_F11 -> AwtKeyEvent.VK_F11
            androidCode == KeyEvent.KEYCODE_F12 -> AwtKeyEvent.VK_F12
            androidCode == KeyEvent.KEYCODE_SHIFT_LEFT || androidCode == KeyEvent.KEYCODE_SHIFT_RIGHT -> AwtKeyEvent.VK_SHIFT
            androidCode == KeyEvent.KEYCODE_CTRL_LEFT || androidCode == KeyEvent.KEYCODE_CTRL_RIGHT -> AwtKeyEvent.VK_CONTROL
            androidCode == KeyEvent.KEYCODE_ALT_LEFT || androidCode == KeyEvent.KEYCODE_ALT_RIGHT -> AwtKeyEvent.VK_ALT
            else -> AwtKeyEvent.VK_UNDEFINED
        }

    private fun keyLocationFor(androidCode: Int): Int =
        when (androidCode) {
            KeyEvent.KEYCODE_SHIFT_LEFT,
            KeyEvent.KEYCODE_CTRL_LEFT,
            KeyEvent.KEYCODE_ALT_LEFT -> AwtKeyEvent.KEY_LOCATION_LEFT
            KeyEvent.KEYCODE_SHIFT_RIGHT,
            KeyEvent.KEYCODE_CTRL_RIGHT,
            KeyEvent.KEYCODE_ALT_RIGHT -> AwtKeyEvent.KEY_LOCATION_RIGHT
            in KeyEvent.KEYCODE_NUMPAD_0..KeyEvent.KEYCODE_NUMPAD_EQUALS -> AwtKeyEvent.KEY_LOCATION_NUMPAD
            else -> AwtKeyEvent.KEY_LOCATION_STANDARD
        }

    private inner class KcefViewDelegate : ViewDelegate {

        override fun shouldDelayChildPressedState(): Boolean = false

        override fun onProvideVirtualStructure(structure: ViewStructure) {}

        override fun onProvideAutofillVirtualStructure(
            structure: ViewStructure,
            flags: Int,
        ) {
        }

        override fun autofill(values: SparseArray<AutofillValue>) {}

        override fun isVisibleToUserForAutofill(virtualId: Int): Boolean = true

        override fun onProvideContentCaptureStructure(
            structure: ViewStructure,
            flags: Int,
        ) {}

        override fun getAccessibilityNodeProvider(): AccessibilityNodeProvider? = null

        override fun onInitializeAccessibilityNodeInfo(info: AccessibilityNodeInfo) {}

        override fun onInitializeAccessibilityEvent(event: AccessibilityEvent) {}

        override fun performAccessibilityAction(action: Int, arguments: Bundle): Boolean = false

        override fun setOverScrollMode(mode: Int) {}

        override fun setScrollBarStyle(style: Int) {}

        override fun onDrawVerticalScrollBar(
            canvas: Canvas,
            scrollBar: Drawable,
            l: Int,
            t: Int,
            r: Int,
            b: Int,
        ) {}

        override fun onOverScrolled(
            scrollX: Int,
            scrollY: Int,
            clampedX: Boolean,
            clampedY: Boolean,
        ) {}

        override fun onWindowVisibilityChanged(visibility: Int) {}

        override fun onDraw(canvas: Canvas) {
            renderHandler.drawInto(canvas)
        }

        override fun setLayoutParams(layoutParams: LayoutParams) {}

        override fun performLongClick(): Boolean = false

        override fun onConfigurationChanged(newConfig: Configuration) {}

        override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection? = null

        override fun onDragEvent(event: DragEvent): Boolean = false

        override fun onKeyMultiple(
            keyCode: Int,
            repeatCount: Int,
            event: KeyEvent,
        ): Boolean = false

        override fun onKeyDown(
            keyCode: Int,
            event: KeyEvent,
        ): Boolean = handleKeyDown(event)

        override fun onKeyUp(
            keyCode: Int,
            event: KeyEvent,
        ): Boolean = handleKeyUp(event)

        override fun onAttachedToWindow() {}

        override fun onDetachedFromWindow() {}

        override fun onMovedToDisplay(displayId: Int, config: Configuration) {}

        override fun onVisibilityChanged(changedView: View, visibility: Int) {}

        override fun onWindowFocusChanged(hasWindowFocus: Boolean) {}

        override fun onFocusChanged(
            focused: Boolean,
            direction: Int,
            previouslyFocusedRect: Rect?,
        ) {}

        override fun setFrame(left: Int, top: Int, right: Int, bottom: Int): Boolean = true

        override fun onSizeChanged(w: Int, h: Int, ow: Int, oh: Int) {
            browser?.let { BrowserInterop.wasResized(it, max(w, 1), max(h, 1)) }
        }

        override fun onScrollChanged(l: Int, t: Int, oldl: Int, oldt: Int) {}

        override fun dispatchKeyEvent(event: KeyEvent): Boolean =
            when (event.action) {
                KeyEvent.ACTION_DOWN -> handleKeyDown(event)
                KeyEvent.ACTION_UP -> handleKeyUp(event)
                else -> false
            }

        override fun onTouchEvent(ev: MotionEvent): Boolean = handleTouchEvent(ev)

        override fun onHoverEvent(event: MotionEvent): Boolean = handleHoverEvent(event)

        override fun onGenericMotionEvent(event: MotionEvent): Boolean =
            if (event.action == MotionEvent.ACTION_SCROLL) handleScrollEvent(event) else false

        override fun onTrackballEvent(ev: MotionEvent): Boolean = handleTouchEvent(ev)

        override fun requestFocus(direction: Int, previouslyFocusedRect: Rect?): Boolean = true

        override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {}

        override fun requestChildRectangleOnScreen(
            child: View,
            rect: Rect,
            immediate: Boolean,
        ): Boolean = false

        override fun setBackgroundColor(color: Int) {
            backgroundColor = color
            view.postInvalidate()
        }

        override fun setLayerType(layerType: Int, paint: Paint?) {}

        override fun preDispatchDraw(canvas: Canvas) {}

        override fun onStartTemporaryDetach() {}

        override fun onFinishTemporaryDetach() {}

        override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {}

        override fun getHandler(originalHandler: Handler): Handler = originalHandler

        override fun findFocus(originalFocusedView: View): View = view

        override fun onApplyWindowInsets(insets: WindowInsets?): WindowInsets? = insets

        override fun onResolvePointerIcon(event: MotionEvent, pointerIndex: Int): PointerIcon? = null
    }

    private inner class KcefScrollDelegate : ScrollDelegate {
        override fun computeHorizontalScrollRange(): Int = renderHandler.contentWidth()

        override fun computeHorizontalScrollOffset(): Int = 0

        override fun computeVerticalScrollRange(): Int = renderHandler.contentHeight()

        override fun computeVerticalScrollOffset(): Int = 0

        override fun computeVerticalScrollExtent(): Int = currentViewHeight()

        override fun computeScroll() {}
    }

    override fun init(
        javaScriptInterfaces: Map<String, Any>?,
        privateBrowsing: Boolean,
    ) {
        Log.v(TAG, "KcefWebViewProvider: initialize")
        destroy()
        val cefApp = ensureCefApp()

        // From createClient() until the field assignment below, the client is live
        // but unreachable — destroy() only ever touches the `cefClient` field, so
        // anything thrown in between (an Error from the native layer, an OOM under
        // memory pressure) would strand a CefClient that NOTHING can dispose, for
        // the life of the JVM. Publish-or-dispose, so that window is closed.
        val client = cefApp.createClient()
        val router: CefMessageRouter
        val closer: BrowserCloser
        try {
            client.addDisplayHandler(DisplayHandler())
            client.addLoadHandler(LoadHandler())
            client.addRequestHandler(RequestHandler())
            client.addFocusHandler(FocusHandler())

            val routerConfig = CefMessageRouter.CefMessageRouterConfig().apply {
                jsQueryFunction = QUERY_FN
                jsCancelFunction = QUERY_CANCEL_FN
            }
            router = CefMessageRouter.create(routerConfig, MessageRouterHandler())
            client.addMessageRouter(router)
            closer = BrowserCloser(client)
            client.addLifeSpanHandler(closer)
        } catch (t: Throwable) {
            runCatching { client.dispose() }
            throw t
        }

        cefClient = client
        messageRouter = router
        browserCloser = closer
        KcefStats.created.incrementAndGet()
        // Register AFTER the native resources exist, so the reaper only ever sees
        // providers that actually own something worth releasing. Touching the
        // reaper lazy-starts the single daemon sweep thread on first WebView.
        liveProviders[this] = System.currentTimeMillis()
        reaper
        initHandler.init(this)
    }

    /** Mark this provider as still in use, so the reaper leaves it alone. */
    private fun touch() {
        if (liveProviders.containsKey(this)) liveProviders[this] = System.currentTimeMillis()
    }

    override fun setHorizontalScrollbarOverlay(overlay: Boolean): Unit = throw RuntimeException("Stub!")

    override fun setVerticalScrollbarOverlay(overlay: Boolean): Unit = throw RuntimeException("Stub!")

    override fun overlayHorizontalScrollbar(): Boolean = throw RuntimeException("Stub!")

    override fun overlayVerticalScrollbar(): Boolean = throw RuntimeException("Stub!")

    override fun getVisibleTitleHeight(): Int = throw RuntimeException("Stub!")

    override fun getCertificate(): SslCertificate = throw RuntimeException("Stub!")

    override fun setCertificate(certificate: SslCertificate): Unit = throw RuntimeException("Stub!")

    override fun savePassword(
        host: String,
        username: String,
        password: String,
    ): Unit = throw RuntimeException("Stub!")

    override fun setHttpAuthUsernamePassword(
        host: String,
        realm: String,
        username: String,
        password: String,
    ): Unit = throw RuntimeException("Stub!")

    override fun getHttpAuthUsernamePassword(
        host: String,
        realm: String,
    ): Array<String> = throw RuntimeException("Stub!")

    override fun destroy() {
        liveProviders.remove(this)
        // Take the native handles under the lock, and make the native calls
        // outside it, so a callback re-entering this provider can't deadlock.
        val (router, client, closer) = synchronized(lifecycleLock) {
            val handles = Triple(messageRouter, cefClient, browserCloser)
            messageRouter = null
            cefClient = null
            browserCloser = null
            browser = null
            handles
        }
        router?.let { r ->
            runCatching { client?.removeMessageRouter(r) }
            runCatching { r.dispose() }
        }
        // Closes the browser for real and then disposes the client; without
        // a closer (init failed half-way) the client is disposed directly.
        if (closer != null) closer.close() else client?.let { c -> runCatching { c.dispose() } }
        evalCallbacks.clear()
        renderHandler.clear()
    }

    override fun setNetworkAvailable(networkUp: Boolean): Unit = throw RuntimeException("Stub!")

    override fun saveState(outState: Bundle): WebBackForwardList = throw RuntimeException("Stub!")

    override fun savePicture(
        b: Bundle,
        dest: File,
    ): Boolean = throw RuntimeException("Stub!")

    override fun restorePicture(
        b: Bundle,
        src: File,
    ): Boolean = throw RuntimeException("Stub!")

    override fun restoreState(inState: Bundle): WebBackForwardList = throw RuntimeException("Stub!")

    override fun loadUrl(
        loadUrl: String,
        additionalHttpHeaders: Map<String, String>,
    ) {
        chromeClient.onProgressChanged(view, 0)
        initialRequestData = InitialRequestData(additionalHttpHeaders = additionalHttpHeaders)
        navigateTo(loadUrl)
        Log.d(TAG, "Page loaded at URL $loadUrl")
    }

    override fun loadUrl(url: String) {
        loadUrl(url, emptyMap())
    }

    override fun postUrl(
        url: String,
        postData: ByteArray,
    ) {
        chromeClient.onProgressChanged(view, 0)
        initialRequestData = InitialRequestData(myPostData = postData)
        navigateTo(url)
        Log.d(TAG, "Page posted at URL $url")
    }

    override fun loadData(
        data: String,
        mimeType: String,
        encoding: String,
    ) {
        loadDataWithBaseURL(null, data, mimeType, encoding, null)
    }

    override fun loadDataWithBaseURL(
        baseUrl: String?,
        data: String,
        mimeType: String,
        encoding: String,
        historyUrl: String?,
    ) {
        chromeClient.onProgressChanged(view, 0)

        if (baseUrl != null) {
            urlHttpMapping[baseUrl.trimEnd('/')] = data
            navigateTo(baseUrl)
        } else {
            navigateToHtml(data)
        }
        Log.d(TAG, "Page loaded from data at base URL $baseUrl")
    }

    override fun evaluateJavaScript(
        script: String,
        resultCallback: ValueCallback<String>?,
    ) {
        // Extensions may call evaluateJavascript(script, null) — legal on Android, and AllManga and
        // Comix both do it. The parameter MUST be declared nullable: with a non-null type Kotlin
        // emits Intrinsics.checkNotNullParameter at the top of the method, which throws
        // "Parameter specified as non-null is null" BEFORE the body runs — so the elvis below never
        // got the chance to substitute anything, and the previous non-null signature left the crash
        // exactly as it was (surfacing as a 502 from /source/pages). Nullable here removes the
        // intrinsic; the elvis then does the real work.
        touch()
        val cb: ValueCallback<String> = resultCallback ?: ValueCallback<String> { }

        val activeBrowser = browser
        if (activeBrowser == null) {
            handler.post { cb.onReceiveValue("null") }
            return
        }

        val source = script.removePrefix("javascript:")
        KcefFidelity.evaluate(activeBrowser, source, userGesture = !isolated).whenComplete { result, _ ->
            if (result != null) {
                handler.post { cb.onReceiveValue(result) }
            } else {
                // No DevTools: the in-page bridge (subject to the page's CSP).
                evaluateViaQuery(activeBrowser, source, cb)
            }
        }
    }

    private fun evaluateViaQuery(activeBrowser: CefBrowser, source: String, cb: ValueCallback<String>) {
        val token = UUID.randomUUID().toString()
        evalCallbacks[token] = cb

        val js = buildEvalScript(token, source)
        activeBrowser.mainFrame?.executeJavaScript(js, "suwayomi://eval", 0)
    }

    private fun buildEvalScript(token: String, body: String): String {
        val tokenLiteral = Json.encodeToString(token)
        val interfaceLiteral = Json.encodeToString(EVAL_INTERFACE)
        val bodyLiteral = Json.encodeToString(body)

        return """
            (function() {
                const token = $tokenLiteral;
                const source = $bodyLiteral;
                const notify = (payload, error) => window.$QUERY_FN({
                    request: JSON.stringify({
                        interfaceName: $interfaceLiteral,
                        functionName: token,
                        args: [payload, error ?? ""]
                    }),
                    persistent: false,
                    onSuccess: () => {},
                    onFailure: () => {}
                });

                // Android semantics: the result is the COMPLETION VALUE of the
                // script run as a global program — what eval() returns — so
                // `document.title` or an IIFE `(function(){ ... })()` yields
                // its value. This used to run `new Function(source)`, where
                // only an explicit top-level `return` produced anything: every
                // script written for Android came back "null", and extensions
                // that poll for a value (AllManga's chapter navigation) waited
                // until they timed out on every chapter. A script written the
                // old way (top-level `return`) is a SyntaxError for eval, so it
                // still gets the function form. Promises are not awaited, as
                // on Android (a Promise serializes to "{}").
                let result;
                try {
                    result = (0, eval)(source);
                } catch (err) {
                    if (!(err instanceof SyntaxError)) {
                        notify("null", err && err.toString ? err.toString() : String(err));
                        return;
                    }
                    try {
                        result = new Function(source).call(window);
                    } catch (err2) {
                        notify("null", err2 && err2.toString ? err2.toString() : String(err2));
                        return;
                    }
                }

                let serialized;
                try {
                    serialized = JSON.stringify(result === undefined ? null : result);
                } catch (err) {
                    notify("null", err && err.toString ? err.toString() : String(err));
                    return;
                }
                notify(serialized === undefined ? "null" : serialized, "");
            })();
        """.trimIndent()
    }

    private fun handleEvalResult(token: String, resultJson: String?, error: String?) {
        val callback = evalCallbacks.remove(token) ?: return
        // Android's contract: the callback receives the result as a JSON
        // string, and a null/undefined result or a script error arrives as
        // the string "null" — never as a Java null. Extensions rely on it:
        // AllManga polls `evaluateJavascript` until the value stops being
        // "null", and handed a real null its callback dereferenced it and
        // threw ("Cannot invoke Object.getClass() because <local1> is null"),
        // failing every chapter of the source.
        handler.post {
            if (!error.isNullOrEmpty()) {
                callback.onReceiveValue("null")
                return@post
            }
            callback.onReceiveValue(resultJson ?: "null")
        }
    }

    override fun saveWebArchive(filename: String): Unit = throw RuntimeException("Stub!")

    override fun saveWebArchive(
        basename: String,
        autoname: Boolean,
        callback: ValueCallback<String>,
    ): Unit = throw RuntimeException("Stub!")

    override fun stopLoading() {
        browser?.stopLoad()
    }

    override fun reload() {
        browser!!.reload()
    }

    override fun canGoBack(): Boolean = browser!!.canGoBack()

    override fun goBack() {
        browser!!.goBack()
    }

    override fun canGoForward(): Boolean = browser!!.canGoForward()

    override fun goForward() {
        browser!!.goForward()
    }

    override fun canGoBackOrForward(steps: Int): Boolean = throw RuntimeException("Stub!")

    override fun goBackOrForward(steps: Int): Unit = throw RuntimeException("Stub!")

    override fun isPrivateBrowsingEnabled(): Boolean = throw RuntimeException("Stub!")

    override fun pageUp(top: Boolean): Boolean = throw RuntimeException("Stub!")

    override fun pageDown(bottom: Boolean): Boolean = throw RuntimeException("Stub!")

    override fun insertVisualStateCallback(
        requestId: Long,
        callback: VisualStateCallback,
    ): Unit = throw RuntimeException("Stub!")

    override fun clearView(): Unit = throw RuntimeException("Stub!")

    override fun capturePicture(): Picture = throw RuntimeException("Stub!")

    override fun createPrintDocumentAdapter(documentName: String): PrintDocumentAdapter = throw RuntimeException("Stub!")

    override fun getScale(): Float = throw RuntimeException("Stub!")

    override fun setInitialScale(scaleInPercent: Int): Unit = throw RuntimeException("Stub!")

    override fun invokeZoomPicker(): Unit = throw RuntimeException("Stub!")

    override fun getHitTestResult(): HitTestResult = throw RuntimeException("Stub!")

    override fun requestFocusNodeHref(hrefMsg: Message): Unit = throw RuntimeException("Stub!")

    override fun requestImageRef(msg: Message): Unit = throw RuntimeException("Stub!")

    override fun getUrl(): String = browser!!.url

    override fun getOriginalUrl(): String = browser!!.url

    override fun getTitle(): String = throw RuntimeException("Stub!")

    override fun getFavicon(): Bitmap = throw RuntimeException("Stub!")

    override fun getTouchIconUrl(): String = throw RuntimeException("Stub!")

    override fun getProgress(): Int = throw RuntimeException("Stub!")

    override fun getContentHeight(): Int = renderHandler.contentHeight()

    override fun getContentWidth(): Int = renderHandler.contentWidth()

    override fun pauseTimers(): Unit = throw RuntimeException("Stub!")

    override fun resumeTimers(): Unit = throw RuntimeException("Stub!")

    override fun onPause(): Unit = throw RuntimeException("Stub!")

    override fun onResume(): Unit = throw RuntimeException("Stub!")

    override fun isPaused(): Boolean = throw RuntimeException("Stub!")

    override fun freeMemory(): Unit = throw RuntimeException("Stub!")

    override fun clearCache(includeDiskFiles: Boolean): Unit = throw RuntimeException("Stub!")

    override fun clearFormData(): Unit = throw RuntimeException("Stub!")

    override fun clearHistory(): Unit = throw RuntimeException("Stub!")

    override fun clearSslPreferences(): Unit = throw RuntimeException("Stub!")

    override fun copyBackForwardList(): WebBackForwardList = throw RuntimeException("Stub!")

    override fun setFindListener(listener: WebView.FindListener): Unit = throw RuntimeException("Stub!")

    override fun findNext(forward: Boolean): Unit = throw RuntimeException("Stub!")

    override fun findAll(find: String): Int = throw RuntimeException("Stub!")

    override fun findAllAsync(find: String): Unit = throw RuntimeException("Stub!")

    override fun showFindDialog(
        text: String,
        showIme: Boolean,
    ): Boolean = throw RuntimeException("Stub!")

    override fun clearMatches(): Unit = throw RuntimeException("Stub!")

    override fun documentHasImages(response: Message): Unit = throw RuntimeException("Stub!")

    override fun setWebViewClient(client: WebViewClient) {
        viewClient = client
    }

    override fun getWebViewClient(): WebViewClient = viewClient

    override fun getWebViewRenderProcess(): WebViewRenderProcess? = throw RuntimeException("Stub!")

    override fun setWebViewRenderProcessClient(
        executor: Executor?,
        client: WebViewRenderProcessClient?,
    ): Unit = throw RuntimeException("Stub!")

    override fun getWebViewRenderProcessClient(): WebViewRenderProcessClient? = throw RuntimeException("Stub!")

    override fun setDownloadListener(listener: DownloadListener): Unit = throw RuntimeException("Stub!")

    override fun setWebChromeClient(client: WebChromeClient) {
        chromeClient = client
    }

    override fun getWebChromeClient(): WebChromeClient = chromeClient

    @Suppress("DEPRECATION")
    override fun setPictureListener(listener: PictureListener): Unit = throw RuntimeException("Stub!")

    @Serializable
    private data class FunctionCall(
        val interfaceName: String,
        val functionName: String,
        val args: Array<String>,
    )

    private data class FunctionMapping(
        val interfaceName: String,
        val functionName: String,
        val obj: Any,
        val fn: KFunction<*>,
    ) {
        fun toNice(): String = "$interfaceName.$functionName"
    }

    private fun mappingKey(interfaceName: String, functionName: String): String = "$interfaceName#$functionName"

    override fun addJavascriptInterface(
        obj: Any,
        interfaceName: String,
    ) {
        val cls = obj::class
        mappings.addAll(
            cls.declaredMemberFunctions.map {
                it.javaMethod?.isAccessible = true
                val map = FunctionMapping(interfaceName, it.name, obj, it)
                Log.v(TAG, "Exposing: ${map.toNice()}")
                mappingIndex[mappingKey(interfaceName, it.name)] = map
                map
            },
        )
    }

    override fun removeJavascriptInterface(interfaceName: String) {
        val iterator = mappings.iterator()
        while (iterator.hasNext()) {
            val mapping = iterator.next()
            if (mapping.interfaceName == interfaceName) {
                iterator.remove()
                mappingIndex.remove(mappingKey(mapping.interfaceName, mapping.functionName))
            }
        }
    }

    override fun createWebMessageChannel(): Array<WebMessagePort> = throw RuntimeException("Stub!")

    override fun postMessageToMainFrame(
        message: WebMessage,
        targetOrigin: Uri,
    ): Unit = throw RuntimeException("Stub!")

    override fun getSettings(): WebSettings = settings

    override fun setMapTrackballToArrowKeys(setMap: Boolean): Unit = throw RuntimeException("Stub!")

    override fun flingScroll(
        vx: Int,
        vy: Int,
    ): Unit = throw RuntimeException("Stub!")

    override fun getZoomControls(): View = throw RuntimeException("Stub!")

    override fun canZoomIn(): Boolean = throw RuntimeException("Stub!")

    override fun canZoomOut(): Boolean = throw RuntimeException("Stub!")

    override fun zoomBy(zoomFactor: Float): Boolean = throw RuntimeException("Stub!")

    override fun zoomIn(): Boolean = throw RuntimeException("Stub!")

    override fun zoomOut(): Boolean = throw RuntimeException("Stub!")

    override fun dumpViewHierarchyWithProperties(
        out: BufferedWriter,
        level: Int,
    ): Unit = throw RuntimeException("Stub!")

    override fun findHierarchyView(
        className: String,
        hashCode: Int,
    ): View = throw RuntimeException("Stub!")

    override fun setRendererPriorityPolicy(
        rendererRequestedPriority: Int,
        waivedWhenNotVisible: Boolean,
    ): Unit = throw RuntimeException("Stub!")

    override fun getRendererRequestedPriority(): Int = throw RuntimeException("Stub!")

    override fun getRendererPriorityWaivedWhenNotVisible(): Boolean = throw RuntimeException("Stub!")

    @Suppress("unused")
    override fun setTextClassifier(textClassifier: TextClassifier?) {}

    override fun getTextClassifier(): TextClassifier = TextClassifier.NO_OP

    override fun getViewDelegate(): ViewDelegate = viewDelegate

    override fun getScrollDelegate(): ScrollDelegate = scrollDelegate

    override fun notifyFindDialogDismissed(): Unit = throw RuntimeException("Stub!")
}

private fun InputStream.readAllBytesCompat(): ByteArray {
    val buffer = ByteArrayOutputStream()
    val chunk = ByteArray(DEFAULT_BUFFER_SIZE)
    while (true) {
        val read = this.read(chunk)
        if (read == -1) {
            break
        }
        buffer.write(chunk, 0, read)
    }
    return buffer.toByteArray()
}
