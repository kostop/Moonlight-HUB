package com.limelight.ui;

import android.app.Activity;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.PixelFormat;
import android.graphics.PorterDuff;
import android.graphics.drawable.BitmapDrawable;
import android.graphics.drawable.Drawable;
import android.hardware.HardwareBuffer;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Process;
import android.os.SystemClock;
import android.util.Log;
import android.view.Choreographer;
import android.view.Display;
import android.view.Surface;
import android.view.SurfaceControl;
import android.view.SurfaceView;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewParent;
import android.widget.FrameLayout;

import java.io.IOException;
import java.io.InputStream;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketAddress;
import java.nio.ByteBuffer;
import java.nio.channels.DatagramChannel;
import java.nio.channels.SelectionKey;
import java.nio.channels.Selector;
import java.util.Arrays;
import java.util.Locale;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Moonlight Hub dedicated HWC hardware cursor plane for Android secondary-display streaming.
 *
 * Design principles (zero twitching, zero flicker, lowest physically possible latency):
 * - Receives 16-byte "MHCR" UDP packets from Moonlight Hub's 1000Hz RawInput streamer (port 24995).
 * - Renders authentic high-DPI Windows 10 Aero cursors (assets/win_cursors/c0..c9.png) into a
 *   dedicated SurfaceControl ("MHubHwCursorPlane") via lockHardwareCanvas(), so SurfaceFlinger
 *   promotes the cursor to a DEVICE HWC hardware overlay (RGBA_8888_UBWC, Transform 0) with zero
 *   GPU compositing overhead.
 * - Pure 1:1 raw coordinate tracking (NO velocity extrapolation / NO overshoot / NO drift) with
 *   non-blocking packet draining, 0ms first-move flush, 2ms continuous-motion Binder coalescing,
 *   and stationary heartbeat deduplication so cursor motion is rock-solid and 100% locked to Windows.
 * - Sends "MHCA" keepalive ACKs (port 24996) so Moonlight Hub instructs Sunshine (/api/cursor) to
 *   suppress video-stream cursor blending at the GPU shader level (zero double cursor, zero flicker),
 *   and sends 3x "MHCD" on detach so Sunshine restores video cursor immediately when exiting.
 */
public final class HardwareCursorOverlay extends View {
    private static final String TAG = "MHubHwCursor";
    private static final int LISTEN_PORT = 24995;
    private static final int HOST_ACK_PORT = 24996;
    private static final int SHAPE_COUNT = 10;
    private static final int SURFACE_SIZE = 96;
    // Scale exported 48x48 Windows Aero assets (arrow ~24x37px) down to native tablet size (~17x27px).
    private static final float CURSOR_SCALE = 0.72f;
    private static final long ACK_INTERVAL_MS = 350L;
    private static final long STAT_INTERVAL_MS = 5000L;

    // Direct recv-thread apply coalesce interval for pure position updates (shape/visibility apply immediately).
    private static final long APPLY_MIN_INTERVAL_NS = 2_000_000L;
    // Retained constants for reference (vsync commit loop disabled)
    private static final long SF_PHASE_NS = 12_000_000L;
    private static final long COMMIT_MARGIN_NS = 3_000_000L;
    private static final boolean FRAME_TIME_IS_HW_VSYNC = false;

    // Set false to disable short (<= 0.5 frame) velocity extrapolation on missed packets
    public static final boolean ENABLE_EXTRAPOLATION = false;
    private static final float VEL_EMA_ALPHA = 0.5f;
    private static final float MIN_MOVING_SPEED_NORM_PER_NS = 0.0000005f; // ~33 norm units/sec (~1px/s at 2000px)
    private static final float MIN_VEL_COSINE = 0.707f; // <=45 deg between consecutive samples
    private static final int MIN_CONSISTENT_VEL_SAMPLES = 2;
    private static final long MIN_VEL_DT_NS = 200_000L; // 0.2ms
    private static final long MAX_VEL_DT_NS = 100_000_000L; // 100ms
    private static final long MOVING_STALL_TIMEOUT_NS = 50_000_000L; // 50ms
    private static final int TELEMETRY_RING_SIZE = 2048;
    private static final float SNAP_BACK_THRESHOLD_PX = 4.0f;

    public static final String CURSOR_MODE_PROP = "debug.mhub.cursor_mode";
    public static final String CURSOR_MODE_HWC = "hwc";
    public static final String CURSOR_MODE_UINPUT = "uinput";

    private static volatile boolean nativeUinputMode = false;
    private static volatile HardwareCursorOverlay active;

    private final View streamView;
    private final Object scLock = new Object();
    private final Object stateLock = new Object();
    private final AtomicBoolean uiPending = new AtomicBoolean(false);
    private final Runnable uiApply = this::applyOnUi;

    private HandlerThread vsyncThread;
    private Handler vsyncHandler;
    private Choreographer.FrameCallback frameCallback;
    private long vsyncPeriodNs = 16_666_667L;
    private long vsyncAppOffsetNs = 2_000_000L;
    private long vsyncSfPhaseNs = SF_PHASE_NS;
    private long vsyncCommitOffsetNs = SF_PHASE_NS - COMMIT_MARGIN_NS;

    private final Drawable[] drawables = new Drawable[SHAPE_COUNT];
    private final float[] hotX = new float[SHAPE_COUNT];
    private final float[] hotY = new float[SHAPE_COUNT];

    private final Path fallbackPath = new Path();
    private final Paint fillPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint strokePaint = new Paint(Paint.ANTI_ALIAS_FLAG);

    private SurfaceControl cursorSc;
    private Surface cursorSurface;
    private SurfaceControl.Transaction cursorTx;
    private boolean scVisible;
    private int scLastShape = -1;
    private int scLastRot = -1;
    private float scLastPosX = Float.NaN;
    private float scLastPosY = Float.NaN;

    private final AtomicBoolean stopped = new AtomicBoolean(false);
    private volatile boolean running = true;
    private volatile byte detachReason;
    private volatile Thread recvThread;
    private volatile boolean cursorVisible;
    private volatile int normX;
    private volatile int normY;
    private volatile int shape;
    private volatile int dpiPercent = 175;
    private volatile int preRotation;
    private volatile long lastRxMs;
    private volatile InetAddress peerAddr;
    private volatile String initialHost;
    private volatile DatagramSocket socket;
    private volatile Selector selector;
    private volatile boolean peerSwitchRequested;
    private volatile long peerSwitchLockUntilMs;

    // Fallback UI coordinates (chosen by vsync commit)
    private volatile int fallbackNormX;
    private volatile int fallbackNormY;
    private volatile boolean fallbackViewShown;

    // Latest packet + velocity state (protected by stateLock)
    private int stateNormX;
    private int stateNormY;
    private boolean stateVisible;
    private int stateShape;
    private long statePktCounter;
    private long lastCommitPktCounter;
    private boolean lastCommittedVis;
    private int lastCommittedShape = -1;
    private boolean urgentDirty;
    private boolean hasPrevPkt;
    private int prevPktNormX;
    private int prevPktNormY;
    private long prevPktArrivalNs;
    private boolean prevPktHasHostTs;
    private int prevPktHostTsUs;
    private float velNormXPerNs;
    private float velNormYPerNs;
    private float lastRawVelX;
    private float lastRawVelY;
    private int consistentVelSamples;
    private long lastMoveArrivalNs;

    // Extrapolation error tracking (protected by stateLock)
    private boolean lastCommitWasExtrap;
    private int lastExtrapBaseX;
    private int lastExtrapBaseY;
    private int lastExtrapShownX;
    private int lastExtrapShownY;
    private boolean hasLastCommittedPos;
    private int lastCommittedPosX;
    private int lastCommittedPosY;

    private int lastDrawnShape = -1;

    // Pre-allocated telemetry buffers (protected by stateLock)
    private long statPkts;
    private long statCommits;
    private long statStallFrames;
    private long statCommitStallFrames;
    private long statExtrapFrames;
    private long statSnapBack4px;
    private long statExtrapOvershoot;
    private long statSeqGaps;
    private long statSeqOooDup;
    private long statApplySumNs;
    private long statApplyMaxNs;
    private long statCommitPhaseSumNs;
    private long statAnchorDeltaSumNs;
    private long statVsyncs;
    private int anchorDebugLogsLeft = 3;
    private long statLastLogMs;
    private long statHostTsPkts;
    private final float[] iatMsBuf = new float[TELEMETRY_RING_SIZE];
    private int iatCount;
    private final float[] hostDtUsBuf = new float[TELEMETRY_RING_SIZE];
    private int hostDtUsCount;
    private final float[] hostJitterMsBuf = new float[TELEMETRY_RING_SIZE];
    private int hostJitterCount;
    private final float[] extrapErrPxBuf = new float[TELEMETRY_RING_SIZE];
    private int extrapErrPxCount;
    private final float[] commitStepPxBuf = new float[TELEMETRY_RING_SIZE];
    private int commitStepPxCount;
    private final float[] iatScratch = new float[TELEMETRY_RING_SIZE];
    private final float[] hostDtScratch = new float[TELEMETRY_RING_SIZE];
    private final float[] jitterScratch = new float[TELEMETRY_RING_SIZE];
    private final float[] extrapErrScratch = new float[TELEMETRY_RING_SIZE];
    private final float[] commitStepScratch = new float[TELEMETRY_RING_SIZE];

    // Exact hotspots for exported 48x48 Windows 10 Aero cursors (assets/win_cursors/c0..c9.png)
    private static final float[][] WIN_HOTSPOTS = {
            {0f, 0f},     // 0: Arrow
            {23.5f, 23.5f}, // 1: IBeam (exact center of symmetric high-contrast stem)
            {11f, 0f},    // 2: Hand
            {23f, 23f},   // 3: Cross
            {0f, 12f},    // 4: Wait / AppStarting
            {17f, 7f},    // 5: SizeWE
            {6f, 16f},    // 6: SizeNS
            {13f, 13f},   // 7: SizeNWSE
            {13f, 13f},   // 8: SizeNESW
            {17f, 18f},   // 9: SizeAll
    };

    private HardwareCursorOverlay(Context ctx, View streamView) {
        super(ctx);
        this.streamView = streamView;

        int loaded = 0;
        for (int i = 0; i < SHAPE_COUNT; i++) {
            if (loadWinAssetCursor(ctx, i, WIN_HOTSPOTS[i][0], WIN_HOTSPOTS[i][1])) {
                loaded++;
            }
        }

        // Vector fallback arrow in case an asset is ever missing
        fallbackPath.moveTo(0f, 0f);
        fallbackPath.lineTo(0f, 24f);
        fallbackPath.lineTo(5.8f, 18.6f);
        fallbackPath.lineTo(10.2f, 27.2f);
        fallbackPath.lineTo(13.4f, 25.6f);
        fallbackPath.lineTo(9.0f, 17.0f);
        fallbackPath.lineTo(16.8f, 17.0f);
        fallbackPath.close();

        fillPaint.setStyle(Paint.Style.FILL);
        fillPaint.setColor(Color.WHITE);
        strokePaint.setStyle(Paint.Style.STROKE);
        strokePaint.setColor(Color.BLACK);
        strokePaint.setStrokeWidth(2.2f);
        strokePaint.setStrokeJoin(Paint.Join.ROUND);

        setClickable(false);
        setFocusable(false);
        setFocusableInTouchMode(false);
        setWillNotDraw(false);
        setVisibility(GONE);

        Drawable d0 = drawables[0];
        String arrowInfo = (d0 != null)
                ? (d0.getBounds().width() + "x" + d0.getBounds().height())
                : "fallback";
        Log.i(TAG, "Windows 10 Aero cursors loaded: " + loaded + "/" + SHAPE_COUNT
                + " scale=" + CURSOR_SCALE + " arrow=" + arrowInfo
                + " hot0=(" + hotX[0] + "," + hotY[0] + ") hot1=(" + hotX[1] + "," + hotY[1] + ")");
    }

    private boolean loadWinAssetCursor(Context ctx, int idx, float hx, float hy) {
        try (InputStream is = ctx.getAssets().open("win_cursors/c" + idx + ".png")) {
            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inScaled = false;
            Bitmap bmp = BitmapFactory.decodeStream(is, null, opts);
            if (bmp != null) {
                int scaledW = Math.max(1, Math.round(bmp.getWidth() * CURSOR_SCALE));
                int scaledH = Math.max(1, Math.round(bmp.getHeight() * CURSOR_SCALE));
                Bitmap scaled = (CURSOR_SCALE == 1.0f)
                        ? bmp
                        : Bitmap.createScaledBitmap(bmp, scaledW, scaledH, true);
                if (scaled != bmp) {
                    bmp.recycle();
                }
                scaled.setDensity(Bitmap.DENSITY_NONE);
                BitmapDrawable bd = new BitmapDrawable(ctx.getResources(), scaled);
                bd.setFilterBitmap(true);
                bd.setBounds(0, 0, scaledW, scaledH);
                drawables[idx] = bd;
                hotX[idx] = hx * CURSOR_SCALE;
                hotY[idx] = hy * CURSOR_SCALE;
                return true;
            }
        } catch (Throwable t) {
            Log.w(TAG, "Failed to load win_cursors/c" + idx + ".png: " + t.getMessage());
        }
        return false;
    }

    public static void attach(Activity activity, View streamView) {
        attach(activity, streamView, null);
    }

    /** Reads debug.mhub.cursor_mode via SystemProperties reflection (default "hwc"). */
    public static String getCursorModeProp() {
        try {
            Class<?> sp = Class.forName("android.os.SystemProperties");
            java.lang.reflect.Method get = sp.getMethod("get", String.class, String.class);
            String v = (String) get.invoke(null, CURSOR_MODE_PROP, CURSOR_MODE_HWC);
            return v != null ? v.trim().toLowerCase(Locale.US) : CURSOR_MODE_HWC;
        } catch (Throwable ignored) {
            return CURSOR_MODE_HWC;
        }
    }

    /** Refreshes the cached cursor mode flag (called once on Game startup and attach). */
    public static boolean refreshCursorMode() {
        boolean uinput = CURSOR_MODE_UINPUT.equals(getCursorModeProp());
        nativeUinputMode = uinput;
        return uinput;
    }

    /** True when debug.mhub.cursor_mode=uinput is active (native /dev/uinput daemon handles cursor). */
    public static boolean isNativeUinputMode() {
        return nativeUinputMode;
    }

    /** True when either the HWC overlay or native /dev/uinput daemon owns the PC cursor. */
    public static boolean isExternalCursorActive() {
        return isAttached() || nativeUinputMode;
    }

    public static void attach(Activity activity, View streamView, String hostAddress) {
        if (activity == null || streamView == null) return;
        detach(activity);

        if (refreshCursorMode()) {
            Log.i(TAG, "cursor_mode=uinput -> skipping HWC overlay and UDP " + LISTEN_PORT + " bind");
            return;
        }

        View content = activity.findViewById(android.R.id.content);
        if (!(content instanceof ViewGroup)) return;

        HardwareCursorOverlay overlay = new HardwareCursorOverlay(activity, streamView);
        overlay.initialHost = hostAddress;
        ((ViewGroup) content).addView(overlay, new FrameLayout.LayoutParams(160, 160));
        overlay.bringToFront();
        active = overlay;
        MHubTrace.start(activity);

        synchronized (overlay.stateLock) {
            overlay.statLastLogMs = SystemClock.elapsedRealtime();
        }
        Log.i(TAG, "direct recv-thread mode active (minIntervalMs=" + (APPLY_MIN_INTERVAL_NS / 1e6)
                + " extrap=" + ENABLE_EXTRAPOLATION + ")");

        Thread t = new Thread(new RecvLoop(overlay), TAG);
        t.setDaemon(true);
        t.setPriority(Thread.MAX_PRIORITY);
        overlay.recvThread = t;
        t.start();
    }

    public static void detach(Activity activity) {
        detach(activity, false);
    }

    public static void detach(Activity activity, boolean screenOff) {
        HardwareCursorOverlay cur = active;
        if (cur != null) {
            active = null;
            cur.stopAndRemove(screenOff);
        }
    }

    /** True while the hardware cursor overlay is attached to the active streaming Game activity. */
    public static boolean isAttached() {
        HardwareCursorOverlay cur = active;
        return cur != null && cur.running;
    }

    public static void onSurfaceReady() {
        HardwareCursorOverlay cur = active;
        if (cur != null) cur.initSurfaceControl();
    }

    public static void onSurfaceGone() {
        HardwareCursorOverlay cur = active;
        if (cur != null) cur.releaseSurfaceControl();
    }

    public static void switchActivePeerHost(String newHostIp) {
        HardwareCursorOverlay cur = active;
        if (cur != null) cur.switchPeerHost(newHostIp);
    }

    /**
     * Seamlessly switches the cursor control/ACK peer to newHostIp without hiding or recreating
     * MHubHwCursorPlane. Thread-safe; wakes RecvLoop immediately to send MHCA and reset seq tracking.
     */
    public void switchPeerHost(final String newHostIp) {
        if (newHostIp == null || newHostIp.trim().isEmpty()) return;
        final String target = newHostIp.trim();
        initialHost = target;
        // Resolve off the caller/UI thread if needed to avoid NetworkOnMainThreadException.
        Runnable applySwitch = () -> {
            try {
                InetAddress addr = InetAddress.getByName(target);
                peerAddr = addr;
                peerSwitchLockUntilMs = SystemClock.elapsedRealtime() + 1000L;
                peerSwitchRequested = true;
                Selector sel = selector;
                if (sel != null) {
                    try { sel.wakeup(); } catch (Throwable ignored) {}
                }
                Log.i(TAG, "Peer switch requested -> " + addr.getHostAddress() + ":" + HOST_ACK_PORT);
            } catch (Throwable t) {
                Log.w(TAG, "switchPeerHost failed for " + target + ": " + t.getMessage());
            }
        };
        if (android.os.Looper.myLooper() == android.os.Looper.getMainLooper()) {
            Thread t = new Thread(applySwitch, "MHubHwCursor-Switch");
            t.setDaemon(true);
            t.start();
        } else {
            applySwitch.run();
        }
    }

    private void initVsyncTiming() {
        long periodNs = 16_666_667L;
        long appOffsetNs = 2_000_000L;
        long presDeadlineNs = 5_666_666L;
        try {
            Display display = (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR1)
                    ? streamView.getDisplay() : null;
            if (display == null && getContext() instanceof Activity) {
                display = ((Activity) getContext()).getWindowManager().getDefaultDisplay();
            }
            if (display != null) {
                float hz = display.getRefreshRate();
                if (hz > 1.0f) {
                    periodNs = Math.round(1_000_000_000.0 / hz);
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP) {
                    appOffsetNs = Math.max(0L, display.getAppVsyncOffsetNanos());
                    presDeadlineNs = Math.max(0L, display.getPresentationDeadlineNanos());
                }
            }
        } catch (Throwable t) {
            Log.w(TAG, "Failed to query Display timing: " + t.getMessage());
        }

        long sfPhaseNs = (periodNs >= 14_000_000L)
                ? SF_PHASE_NS
                : Math.max(appOffsetNs, periodNs - presDeadlineNs);
        sfPhaseNs = Math.min(sfPhaseNs, periodNs - 1_000_000L);
        long commitOffsetNs = Math.max(appOffsetNs,
                Math.min(sfPhaseNs - 250_000L, sfPhaseNs - COMMIT_MARGIN_NS));

        vsyncPeriodNs = periodNs;
        vsyncAppOffsetNs = appOffsetNs;
        vsyncSfPhaseNs = sfPhaseNs;
        vsyncCommitOffsetNs = commitOffsetNs;
        synchronized (stateLock) {
            statLastLogMs = SystemClock.elapsedRealtime();
        }
        Log.i(TAG, String.format(Locale.US,
                "vsync commit init periodMs=%.3f appOffMs=%.2f sfPhaseMs=%.2f commitOffMs=%.2f extrap=%s",
                periodNs / 1e6, appOffsetNs / 1e6, sfPhaseNs / 1e6, commitOffsetNs / 1e6,
                ENABLE_EXTRAPOLATION));
    }

    private void startVsyncCommitLoop() {
        initVsyncTiming();
        HandlerThread ht = new HandlerThread("MHubHwCursor-Vsync", Process.THREAD_PRIORITY_URGENT_DISPLAY);
        ht.start();
        Handler h = new Handler(ht.getLooper());
        Choreographer.FrameCallback cb = new Choreographer.FrameCallback() {
            @Override
            public void doFrame(long frameTimeNanos) {
                if (!running) return;
                // Schedule next callback immediately before sleeping to commit deadline
                Choreographer.getInstance().postFrameCallback(this);
                onVsyncFrame(frameTimeNanos);
            }
        };
        vsyncThread = ht;
        vsyncHandler = h;
        frameCallback = cb;
        h.post(() -> Choreographer.getInstance().postFrameCallback(cb));
    }

    private void stopAndRemove(boolean screenOff) {
        if (!stopped.compareAndSet(false, true)) {
            return;
        }
        detachReason = screenOff ? (byte) 1 : (byte) 0;
        running = false;
        MHubTrace.stop();
        synchronized (stateLock) {
            stateLock.notifyAll();
        }

        Handler h = vsyncHandler;
        HandlerThread ht = vsyncThread;
        Choreographer.FrameCallback cb = frameCallback;
        vsyncHandler = null;
        vsyncThread = null;
        frameCallback = null;
        if (h != null && ht != null) {
            h.post(() -> {
                if (cb != null) {
                    try { Choreographer.getInstance().removeFrameCallback(cb); } catch (Throwable ignored) {}
                }
                ht.quit();
            });
            if (Thread.currentThread() != ht) {
                try { ht.join(200); } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                }
            }
        }

        releaseSurfaceControl();

        // Wake RecvLoop so its finally block sends 3x MHCD<reason> BEFORE closing the channel.
        // Do NOT synchronously close socket on the UI thread (that dropped MHCD previously).
        final Selector sel = selector;
        if (sel != null) {
            try { sel.wakeup(); } catch (Throwable ignored) {}
        }
        final Thread rt = recvThread;
        final DatagramSocket sockToClose = socket;
        if (rt != null && rt.isAlive() && Thread.currentThread() != rt) {
            Thread watchdog = new Thread(() -> {
                try {
                    rt.join(150);
                } catch (InterruptedException ignored) {
                    Thread.currentThread().interrupt();
                }
                if (rt.isAlive()) {
                    Log.w(TAG, "RecvLoop still alive after 150ms detach wait; closing socket/selector fallback");
                    DatagramSocket s = (sockToClose != null) ? sockToClose : socket;
                    Selector sl = (sel != null) ? sel : selector;
                    if (s != null) {
                        try { s.close(); } catch (Throwable ignored) {}
                    }
                    if (sl != null) {
                        try { sl.close(); } catch (Throwable ignored) {}
                    }
                }
            }, "MHubHwCursor-CloseWatchdog");
            watchdog.setDaemon(true);
            watchdog.start();
        } else {
            if (sockToClose != null) {
                try { sockToClose.close(); } catch (Throwable ignored) {}
            }
            if (sel != null) {
                try { sel.close(); } catch (Throwable ignored) {}
            }
        }

        post(() -> {
            ViewParent p = getParent();
            if (p instanceof ViewGroup) {
                ((ViewGroup) p).removeView(this);
            }
        });
    }

    private int effectiveRotation(int viewW, int viewH) {
        // In True Landscape (2000x1200) with MediaFormat KEY_ROTATION=270, streamView is upright landscape
        // (viewW >= viewH), so cursor coordinates map 1:1 with zero rotation!
        if (viewW >= viewH) return 0;
        return preRotation == 2 ? 2 : 1;
    }

    private void initSurfaceControl() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return;
        synchronized (scLock) {
            if (cursorSc != null && cursorSc.isValid()) return;
            if (!(streamView instanceof SurfaceView)) return;

            SurfaceControl parentSc = ((SurfaceView) streamView).getSurfaceControl();
            if (parentSc == null || !parentSc.isValid()) return;

            try {
                boolean frontBufSupported = false;
                if (Build.VERSION.SDK_INT >= 33) {
                    try {
                        frontBufSupported = HardwareBuffer.isSupported(
                                SURFACE_SIZE, SURFACE_SIZE,
                                HardwareBuffer.RGBA_8888, 1,
                                HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE
                                        | HardwareBuffer.USAGE_COMPOSER_OVERLAY
                                        | (1L << 32));
                    } catch (Throwable ignored) {
                        frontBufSupported = false;
                    }
                }
                Log.i(TAG, "FrontBuffer HWC supported=" + frontBufSupported + " (sdk=" + Build.VERSION.SDK_INT + ")");

                SurfaceControl sc = new SurfaceControl.Builder()
                        .setName("MHubHwCursorPlane")
                        .setParent(parentSc)
                        .setBufferSize(SURFACE_SIZE, SURFACE_SIZE)
                        .setFormat(PixelFormat.RGBA_8888)
                        .build();
                SurfaceControl.Transaction tx = new SurfaceControl.Transaction();
                tx.setLayer(sc, Integer.MAX_VALUE);
                tx.setVisibility(sc, false);
                tx.apply();

                cursorSurface = new Surface(sc);
                cursorSc = sc;
                cursorTx = tx;
                scVisible = false;
                scLastShape = -1;
                scLastRot = -1;
                scLastPosX = Float.NaN;
                scLastPosY = Float.NaN;
                fallbackViewShown = false;
                post(() -> {
                    if (getVisibility() != GONE) setVisibility(GONE);
                });
                Log.i(TAG, "Direct SurfaceControl HWC hardware cursor plane active (strict 1:1 DEVICE plane)");
            } catch (Throwable t) {
                Log.w(TAG, "SurfaceControl init fallback to View: " + t.getMessage());
            }
        }
    }

    private void releaseSurfaceControl() {
        synchronized (scLock) {
            Surface surf = cursorSurface;
            cursorSurface = null;
            if (surf != null) {
                try { surf.release(); } catch (Throwable ignored) {}
            }

            SurfaceControl sc = cursorSc;
            cursorSc = null;
            SurfaceControl.Transaction tx = cursorTx;
            cursorTx = null;
            scVisible = false;
            scLastShape = -1;
            scLastRot = -1;
            scLastPosX = Float.NaN;
            scLastPosY = Float.NaN;

            if (sc != null) {
                if (tx != null) {
                    try {
                        tx.reparent(sc, null);
                        tx.apply();
                    } catch (Throwable ignored) {}
                }
                try { sc.release(); } catch (Throwable ignored) {}
            }
            if (tx != null) {
                try { tx.close(); } catch (Throwable ignored) {}
            }
        }
    }

    private void renderShapeToSurfaceLocked(int shapeIdx, int rotMode) {
        Surface surf = cursorSurface;
        if (surf == null) return;

        Canvas canvas = null;
        try {
            // lockHardwareCanvas() allocates GPU/UBWC gralloc buffer so SurfaceFlinger promotes
            // the cursor layer to a DEVICE hardware overlay instead of CLIENT GPU compositing!
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                try {
                    canvas = surf.lockHardwareCanvas();
                } catch (Throwable ignored) {
                    canvas = null;
                }
            }
            if (canvas == null) {
                canvas = surf.lockCanvas(null);
            }
            if (canvas == null) return;

            canvas.drawColor(Color.TRANSPARENT, PorterDuff.Mode.CLEAR);
            canvas.save();
            if (rotMode == 1) {
                canvas.translate(SURFACE_SIZE, 0f);
                canvas.rotate(90f);
            } else if (rotMode == 2) {
                canvas.translate(0f, SURFACE_SIZE);
                canvas.rotate(-90f);
            }

            Drawable d = drawables[shapeIdx];
            if (d == null) d = drawables[0];
            if (d != null) {
                d.draw(canvas);
            } else {
                canvas.scale(1.5f, 1.5f);
                canvas.drawPath(fallbackPath, strokePaint);
                canvas.drawPath(fallbackPath, fillPaint);
            }
            canvas.restore();
            surf.unlockCanvasAndPost(canvas);
        } catch (Throwable t) {
            if (canvas != null) {
                try { surf.unlockCanvasAndPost(canvas); } catch (Throwable ignored) {}
            }
        }
    }


    private void recordApplyTiming(long dtNs) {
        synchronized (stateLock) {
            statCommits++;
            statApplySumNs += dtNs;
            if (dtNs > statApplyMaxNs) statApplyMaxNs = dtNs;
        }
    }

    private static String fmtTriplet(float[] scratch, int n, String fmt) {
        if (n <= 0) return "na";
        Arrays.sort(scratch, 0, n);
        float p50 = scratch[Math.min(n - 1, (int) (n * 0.50f))];
        float p95 = scratch[Math.min(n - 1, (int) (n * 0.95f))];
        float pMax = scratch[n - 1];
        return String.format(Locale.US, fmt, p50, p95, pMax);
    }

    private float normDistPx(int ax, int ay, int bx, int by) {
        int vw = streamView.getWidth();
        int vh = streamView.getHeight();
        if (vw <= 0 || vh <= 0) {
            vw = 2000;
            vh = 1200;
        }
        float dxPx = ((ax - bx) / 65535.0f) * vw;
        float dyPx = ((ay - by) / 65535.0f) * vh;
        return (float) Math.hypot(dxPx, dyPx);
    }

    private void maybeLogStats() {
        long pkts;
        long commits;
        long stalls;
        long commitStalls;
        long extraps;
        long snapBack4px;
        long overshoots;
        long seqGaps;
        long seqOooDup;
        long applySumNs;
        long applyMaxNs;
        long commitPhaseSumNs;
        long anchorDeltaSumNs;
        long vsyncs;
        int iatN;
        int hostDtN;
        int jitN;
        int errN;
        int stepN;
        long hostTsPkts;
        long nowMs = SystemClock.elapsedRealtime();

        synchronized (stateLock) {
            if (statLastLogMs == 0L) {
                statLastLogMs = nowMs;
                return;
            }
            if ((nowMs - statLastLogMs) < STAT_INTERVAL_MS) {
                return;
            }
            if (statPkts == 0L && statCommits == 0L) {
                statLastLogMs = nowMs;
                return;
            }
            pkts = statPkts;
            commits = statCommits;
            stalls = statStallFrames;
            commitStalls = statCommitStallFrames;
            extraps = statExtrapFrames;
            snapBack4px = statSnapBack4px;
            overshoots = statExtrapOvershoot;
            seqGaps = statSeqGaps;
            seqOooDup = statSeqOooDup;
            applySumNs = statApplySumNs;
            applyMaxNs = statApplyMaxNs;
            commitPhaseSumNs = statCommitPhaseSumNs;
            anchorDeltaSumNs = statAnchorDeltaSumNs;
            vsyncs = statVsyncs;
            iatN = iatCount;
            if (iatN > 0) System.arraycopy(iatMsBuf, 0, iatScratch, 0, iatN);
            hostDtN = hostDtUsCount;
            if (hostDtN > 0) System.arraycopy(hostDtUsBuf, 0, hostDtScratch, 0, hostDtN);
            jitN = hostJitterCount;
            if (jitN > 0) System.arraycopy(hostJitterMsBuf, 0, jitterScratch, 0, jitN);
            errN = extrapErrPxCount;
            if (errN > 0) System.arraycopy(extrapErrPxBuf, 0, extrapErrScratch, 0, errN);
            stepN = commitStepPxCount;
            if (stepN > 0) System.arraycopy(commitStepPxBuf, 0, commitStepScratch, 0, stepN);
            hostTsPkts = statHostTsPkts;
            statPkts = 0L;
            statCommits = 0L;
            statStallFrames = 0L;
            statCommitStallFrames = 0L;
            statExtrapFrames = 0L;
            statSnapBack4px = 0L;
            statExtrapOvershoot = 0L;
            statSeqGaps = 0L;
            statSeqOooDup = 0L;
            statApplySumNs = 0L;
            statApplyMaxNs = 0L;
            statCommitPhaseSumNs = 0L;
            statAnchorDeltaSumNs = 0L;
            statVsyncs = 0L;
            iatCount = 0;
            hostDtUsCount = 0;
            hostJitterCount = 0;
            extrapErrPxCount = 0;
            commitStepPxCount = 0;
            statHostTsPkts = 0L;
            statLastLogMs = nowMs;
        }

        long avgUs = (commits > 0L) ? (applySumNs / commits) / 1000L : 0L;
        long maxUs = applyMaxNs / 1000L;
        double phaseMs = (commits > 0L) ? (commitPhaseSumNs / (double) commits) / 1e6 : 0.0;
        double anchorMs = (vsyncs > 0L) ? (anchorDeltaSumNs / (double) vsyncs) / 1e6 : 0.0;

        String iatStr = fmtTriplet(iatScratch, iatN, "%.2f/%.2f/%.2f");
        String hostDtStr = fmtTriplet(hostDtScratch, hostDtN, "%.0f/%.0f/%.0f");
        String jitStr = fmtTriplet(jitterScratch, jitN, "%.2f/%.2f/%.2f");
        String errStr = fmtTriplet(extrapErrScratch, errN, "%.2f/%.2f/%.2f");

        float stepMedPx = 0f;
        int jump2x = 0;
        if (stepN > 0) {
            Arrays.sort(commitStepScratch, 0, stepN);
            stepMedPx = commitStepScratch[Math.min(stepN - 1, (int) (stepN * 0.50f))];
            float thresh = stepMedPx * 2.0f;
            if (thresh > 0.5f) {
                for (int i = 0; i < stepN; i++) {
                    if (commitStepScratch[i] > thresh) jump2x++;
                }
            }
        }

        Log.i(TAG, "stats extrap=" + ENABLE_EXTRAPOLATION
                + " pkts=" + pkts
                + " commits=" + commits
                + " applyAvgUs=" + avgUs
                + " applyMaxUs=" + maxUs
                + " vsyncs=" + vsyncs
                + " anchorDeltaMs=" + String.format(Locale.US, "%.2f", anchorMs)
                + " commitPhaseMs=" + String.format(Locale.US, "%.2f", phaseMs)
                + " stallFrames=" + stalls
                + " commitStall=" + commitStalls
                + " stepMedPx=" + String.format(Locale.US, "%.2f", stepMedPx)
                + " commitJump2x=" + jump2x
                + " extrapFrames=" + extraps
                + " extrapErrPx(p50/p95/max)=" + errStr
                + " snapBack4px=" + snapBack4px
                + " overshoot=" + overshoots
                + " seqGaps=" + seqGaps
                + " seqOooDup=" + seqOooDup
                + " iatMs(p50/p95/max)=" + iatStr
                + " hostTsPkts=" + hostTsPkts
                + " hostDtUs(p50/p95/max)=" + hostDtStr
                + " hostJitterMs(p50/p95/max)=" + jitStr);
    }

    private void onVsyncFrame(long frameTimeNanos) {
        long entryNowNs = System.nanoTime();
        long entryDeltaNs = entryNowNs - frameTimeNanos;
        long hwVsyncNs = FRAME_TIME_IS_HW_VSYNC ? frameTimeNanos : (frameTimeNanos - vsyncAppOffsetNs);
        long deadlineNs = hwVsyncNs + vsyncCommitOffsetNs;
        long latchNs = hwVsyncNs + vsyncSfPhaseNs;

        synchronized (stateLock) {
            statVsyncs++;
            statAnchorDeltaSumNs += entryDeltaNs;
            if (anchorDebugLogsLeft > 0) {
                anchorDebugLogsLeft--;
                Log.i(TAG, String.format(Locale.US,
                        "anchor entryMinusFrameTimeMs=%.3f entryMinusHwMs=%.3f appOffMs=%.2f",
                        entryDeltaNs / 1e6, (entryNowNs - hwVsyncNs) / 1e6, vsyncAppOffsetNs / 1e6));
            }
        }

        // Wait until just before SF latch, waking immediately if stopping or if an urgent
        // shape/visibility change arrives.
        while (running) {
            boolean urgent;
            long remainNs;
            synchronized (stateLock) {
                urgent = urgentDirty;
                if (urgent) {
                    urgentDirty = false;
                } else {
                    remainNs = deadlineNs - System.nanoTime();
                    if (remainNs <= 0L) {
                        break;
                    }
                    try {
                        stateLock.wait(remainNs / 1_000_000L, (int) (remainNs % 1_000_000L));
                    } catch (InterruptedException e) {
                        Thread.currentThread().interrupt();
                        break;
                    }
                    continue;
                }
            }
            if (urgent) {
                commitLatestState(System.nanoTime(), true, hwVsyncNs);
            }
        }

        if (running && System.nanoTime() < latchNs + 500_000L) {
            commitLatestState(System.nanoTime(), false, hwVsyncNs);
        }
        maybeLogStats();
    }

    private static int clampNorm(int v) {
        return v < 0 ? 0 : (v > 65535 ? 65535 : v);
    }

    private void commitLatestState(long nowNs, boolean isUrgent, long hwVsyncNs) {
        int commitX;
        int commitY;
        boolean vis;
        int shp;
        boolean dirty;
        boolean didExtrap = false;
        float extrapPx = 0f;

        synchronized (stateLock) {
            vis = stateVisible;
            shp = stateShape;
            commitX = stateNormX;
            commitY = stateNormY;

            boolean newPkt = (statePktCounter != lastCommitPktCounter);
            boolean visOrShapeChanged = (vis != lastCommittedVis || shp != lastCommittedShape);
            dirty = newPkt || visOrShapeChanged;

            if (!isUrgent && vis) {
                long sincePktNs = hasPrevPkt ? (nowNs - prevPktArrivalNs) : Long.MAX_VALUE;
                long sinceMoveNs = (lastMoveArrivalNs > 0L) ? (nowNs - lastMoveArrivalNs) : Long.MAX_VALUE;
                float speed = (float) Math.hypot(velNormXPerNs, velNormYPerNs);
                boolean moving = speed >= MIN_MOVING_SPEED_NORM_PER_NS && sinceMoveNs < MOVING_STALL_TIMEOUT_NS;

                if (!newPkt && moving) {
                    statStallFrames++;
                    // Safe extrapolation: require fresh sample (< 1 frame), >= 2 consistent velocity
                    // samples (no stop/reversal), and cap extrapolation horizon at 0.5 frame period.
                    long maxExtrapDtNs = vsyncPeriodNs / 2L;
                    if (ENABLE_EXTRAPOLATION
                            && consistentVelSamples >= MIN_CONSISTENT_VEL_SAMPLES
                            && sincePktNs > 0L
                            && sincePktNs <= vsyncPeriodNs) {
                        long dtExtrapNs = Math.min(sincePktNs, maxExtrapDtNs);
                        int ex = clampNorm(Math.round(stateNormX + velNormXPerNs * dtExtrapNs));
                        int ey = clampNorm(Math.round(stateNormY + velNormYPerNs * dtExtrapNs));
                        if (ex != commitX || ey != commitY) {
                            extrapPx = normDistPx(ex, ey, commitX, commitY);
                            commitX = ex;
                            commitY = ey;
                            didExtrap = true;
                            statExtrapFrames++;
                            dirty = true;
                        }
                    } else if (lastCommitWasExtrap && sincePktNs > vsyncPeriodNs) {
                        // Snap back cleanly to last real position once stale.
                        velNormXPerNs = 0f;
                        velNormYPerNs = 0f;
                        consistentVelSamples = 0;
                        dirty = true;
                    }
                }

                // Track per-frame committed stalls and step sizes while actively moving
                if (moving && hasLastCommittedPos) {
                    float stepPx = normDistPx(commitX, commitY, lastCommittedPosX, lastCommittedPosY);
                    if (stepPx < 0.01f) {
                        statCommitStallFrames++;
                    } else if (commitStepPxCount < TELEMETRY_RING_SIZE) {
                        commitStepPxBuf[commitStepPxCount++] = stepPx;
                    }
                }
            }

            if (!dirty) {
                return;
            }
            if (didExtrap) {
                lastCommitWasExtrap = true;
                lastExtrapBaseX = stateNormX;
                lastExtrapBaseY = stateNormY;
                lastExtrapShownX = commitX;
                lastExtrapShownY = commitY;
            } else {
                lastCommitWasExtrap = false;
            }
            lastCommittedPosX = commitX;
            lastCommittedPosY = commitY;
            hasLastCommittedPos = vis;
            lastCommitPktCounter = statePktCounter;
            lastCommittedVis = vis;
            lastCommittedShape = shp;
        }

        long applyT0 = System.nanoTime();
        int applyRes = applySurfaceControl(commitX, commitY, vis, shp);
        long applyUs = (System.nanoTime() - applyT0) / 1000L;
        if (applyRes < 0) {
            fallbackNormX = commitX;
            fallbackNormY = commitY;
            if (uiPending.compareAndSet(false, true)) {
                post(uiApply);
            }
        } else if (applyRes > 0) {
            long monoToBoot = SystemClock.elapsedRealtimeNanos() - System.nanoTime();
            int vw = streamView.getWidth();
            int vh = streamView.getHeight();
            if (vw <= 0 || vh <= 0) { vw = 2000; vh = 1200; }
            MHubTrace.logCursorCommit(
                    SystemClock.elapsedRealtimeNanos(),
                    hwVsyncNs + monoToBoot,
                    (commitX / 65535.0f) * vw,
                    (commitY / 65535.0f) * vh,
                    didExtrap,
                    extrapPx,
                    applyUs);
            synchronized (stateLock) {
                statCommitPhaseSumNs += (nowNs - hwVsyncNs);
            }
        }
    }

    // Returns -1 on fallback, 0 if no transaction applied, 1 if tx.apply() executed.
    private int applySurfaceControl(int nx, int ny, boolean visible, int shp) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return -1;
        long applyDtNs = -1L;
        synchronized (scLock) {
            SurfaceControl sc = cursorSc;
            if (sc == null) {
                initSurfaceControl();
                sc = cursorSc;
            }
            if (sc == null || !sc.isValid()) return -1;
            SurfaceControl.Transaction tx = cursorTx;
            if (tx == null) return -1;

            if (!visible) {
                if (scVisible) {
                    tx.setVisibility(sc, false);
                    long t0 = System.nanoTime();
                    tx.apply();
                    applyDtNs = System.nanoTime() - t0;
                    scVisible = false;
                    scLastPosX = Float.NaN;
                    scLastPosY = Float.NaN;
                }
            } else {
                int viewW = streamView.getWidth();
                int viewH = streamView.getHeight();
                if (viewW <= 0 || viewH <= 0) return -1;

                if (shp < 0 || shp >= SHAPE_COUNT) shp = 0;
                int rot = effectiveRotation(viewW, viewH);

                boolean shapeChanged = (scLastShape != shp || scLastRot != rot);
                if (shapeChanged) {
                    renderShapeToSurfaceLocked(shp, rot);
                    scLastShape = shp;
                    scLastRot = rot;
                }

                int hotIdx = (drawables[shp] != null) ? shp : 0;
                float hx = hotX[hotIdx];
                float hy = hotY[hotIdx];
                float u = nx / 65535.0f;
                float v = ny / 65535.0f;

                float posX;
                float posY;
                if (rot == 1) {
                    posX = (1.0f - v) * viewW - (SURFACE_SIZE - hy);
                    posY = u * viewH - hx;
                } else if (rot == 2) {
                    posX = v * viewW - hy;
                    posY = (1.0f - u) * viewH - (SURFACE_SIZE - hx);
                } else {
                    posX = u * viewW - hx;
                    posY = v * viewH - hy;
                }

                if (!scVisible || shapeChanged || posX != scLastPosX || posY != scLastPosY) {
                    tx.setPosition(sc, posX, posY);
                    if (!scVisible) {
                        tx.setVisibility(sc, true);
                        scVisible = true;
                    }
                    scLastPosX = posX;
                    scLastPosY = posY;
                    long t0 = System.nanoTime();
                    tx.apply();
                    applyDtNs = System.nanoTime() - t0;
                }
            }
        }
        if (fallbackViewShown) {
            fallbackViewShown = false;
            post(() -> {
                if (getVisibility() != GONE) setVisibility(GONE);
            });
        }
        if (applyDtNs >= 0L) {
            recordApplyTiming(applyDtNs);
            return 1;
        }
        return 0;
    }

    private void onPacketReceived(int nx, int ny, boolean vis, int shp,
                                  long arrivalNs, boolean hasHostTs, int hostTsUs) {
        boolean wakeUrgent = false;
        synchronized (stateLock) {
            statPkts++;
            if (hasHostTs) {
                statHostTsPkts++;
            }

            if (hasPrevPkt) {
                long dArrNs = arrivalNs - prevPktArrivalNs;
                if (dArrNs >= 0L && dArrNs < 2_000_000_000L && iatCount < TELEMETRY_RING_SIZE) {
                    iatMsBuf[iatCount++] = dArrNs / 1_000_000f;
                }

                int dx = nx - prevPktNormX;
                int dy = ny - prevPktNormY;
                boolean moved = (dx != 0 || dy != 0);

                // Measure extrapolation error when a real packet arrives after extrapolated frame(s)
                if (lastCommitWasExtrap) {
                    float errPx = normDistPx(lastExtrapShownX, lastExtrapShownY, nx, ny);
                    if (extrapErrPxCount < TELEMETRY_RING_SIZE) {
                        extrapErrPxBuf[extrapErrPxCount++] = errPx;
                    }
                    if (errPx > SNAP_BACK_THRESHOLD_PX) {
                        statSnapBack4px++;
                    }
                    int exOffX = lastExtrapShownX - lastExtrapBaseX;
                    int exOffY = lastExtrapShownY - lastExtrapBaseY;
                    int realOffX = nx - lastExtrapBaseX;
                    int realOffY = ny - lastExtrapBaseY;
                    long dot = (long) exOffX * realOffX + (long) exOffY * realOffY;
                    long exLen2 = (long) exOffX * exOffX + (long) exOffY * exOffY;
                    if (!moved || dot <= 0L || (exLen2 > 0L && dot < exLen2)) {
                        statExtrapOvershoot++;
                    }
                    lastCommitWasExtrap = false;
                }

                long dtNs = -1L;
                if (hasHostTs && prevPktHasHostTs) {
                    int dHostUs = hostTsUs - prevPktHostTsUs; // wrapping uint32 delta
                    if (dHostUs > 0 && dHostUs < 100_000) {
                        dtNs = dHostUs * 1000L;
                        if (moved && hostDtUsCount < TELEMETRY_RING_SIZE) {
                            hostDtUsBuf[hostDtUsCount++] = dHostUs;
                        }
                        if (moved && dArrNs >= 0L && dArrNs < 100_000_000L && hostJitterCount < TELEMETRY_RING_SIZE) {
                            hostJitterMsBuf[hostJitterCount++] = Math.abs(dArrNs - dtNs) / 1_000_000f;
                        }
                    }
                }
                if (dtNs <= 0L && dArrNs > 0L && dArrNs <= MAX_VEL_DT_NS) {
                    dtNs = dArrNs;
                }

                if (dArrNs > MAX_VEL_DT_NS || !moved) {
                    // Explicit stop or idle gap: zero velocity immediately, never extrapolate across stop
                    velNormXPerNs = 0f;
                    velNormYPerNs = 0f;
                    lastRawVelX = 0f;
                    lastRawVelY = 0f;
                    consistentVelSamples = 0;
                } else if (dtNs >= MIN_VEL_DT_NS && dtNs <= MAX_VEL_DT_NS) {
                    float rvx = dx / (float) dtNs;
                    float rvy = dy / (float) dtNs;
                    float rMag = (float) Math.hypot(rvx, rvy);
                    float pMag = (float) Math.hypot(lastRawVelX, lastRawVelY);
                    if (rMag < MIN_MOVING_SPEED_NORM_PER_NS) {
                        velNormXPerNs = 0f;
                        velNormYPerNs = 0f;
                        lastRawVelX = 0f;
                        lastRawVelY = 0f;
                        consistentVelSamples = 0;
                    } else if (pMag >= MIN_MOVING_SPEED_NORM_PER_NS) {
                        float cos = (rvx * lastRawVelX + rvy * lastRawVelY) / (rMag * pMag);
                        float ratio = rMag / pMag;
                        if (cos >= MIN_VEL_COSINE && ratio >= 0.35f && ratio <= 3.0f) {
                            consistentVelSamples++;
                            velNormXPerNs += (rvx - velNormXPerNs) * VEL_EMA_ALPHA;
                            velNormYPerNs += (rvy - velNormYPerNs) * VEL_EMA_ALPHA;
                        } else {
                            // Direction reversal or abrupt speed change: reset consistency & snap velocity
                            consistentVelSamples = 1;
                            velNormXPerNs = rvx;
                            velNormYPerNs = rvy;
                        }
                        lastRawVelX = rvx;
                        lastRawVelY = rvy;
                    } else {
                        consistentVelSamples = 1;
                        velNormXPerNs = rvx;
                        velNormYPerNs = rvy;
                        lastRawVelX = rvx;
                        lastRawVelY = rvy;
                    }
                    lastMoveArrivalNs = arrivalNs;
                }
            }

            if (vis != stateVisible || shp != stateShape) {
                urgentDirty = true;
                wakeUrgent = true;
            }
            stateNormX = nx;
            stateNormY = ny;
            stateVisible = vis;
            stateShape = shp;
            statePktCounter++;
            hasPrevPkt = true;
            prevPktNormX = nx;
            prevPktNormY = ny;
            prevPktArrivalNs = arrivalNs;
            prevPktHasHostTs = hasHostTs;
            prevPktHostTsUs = hostTsUs;

            if (wakeUrgent) {
                stateLock.notifyAll();
            }
        }
    }

    private void applyOnUi() {
        uiPending.set(false);
        // Never display the fallback View once the SurfaceControl HWC cursor plane is active.
        if (cursorSc != null && cursorSc.isValid()) {
            fallbackViewShown = false;
            if (getVisibility() != GONE) setVisibility(GONE);
            return;
        }
        if (!cursorVisible) {
            fallbackViewShown = false;
            if (getVisibility() != GONE) setVisibility(GONE);
            return;
        }
        int viewW = streamView.getWidth();
        int viewH = streamView.getHeight();
        if (viewW <= 0 || viewH <= 0) return;

        int shp = (shape >= 0 && shape < SHAPE_COUNT) ? shape : 0;
        int hotIdx = (drawables[shp] != null) ? shp : 0;
        float posX = streamView.getLeft() + (fallbackNormX / 65535.0f) * viewW - hotX[hotIdx];
        float posY = streamView.getTop() + (fallbackNormY / 65535.0f) * viewH - hotY[hotIdx];
        setTranslationX(posX);
        setTranslationY(posY);
        if (lastDrawnShape != shp) {
            lastDrawnShape = shp;
            invalidate();
        }
        if (getVisibility() != VISIBLE) setVisibility(VISIBLE);
        fallbackViewShown = true;
    }

    @Override
    protected void onDraw(Canvas canvas) {
        int shp = (shape >= 0 && shape < SHAPE_COUNT) ? shape : 0;
        Drawable d = drawables[shp];
        if (d == null) d = drawables[0];
        if (d != null) {
            d.draw(canvas);
        } else {
            canvas.save();
            canvas.scale(1.5f, 1.5f);
            canvas.drawPath(fallbackPath, strokePaint);
            canvas.drawPath(fallbackPath, fillPaint);
            canvas.restore();
        }
    }

    private static final class RecvLoop implements Runnable {
        private final HardwareCursorOverlay owner;
        private boolean drainedAny;

        RecvLoop(HardwareCursorOverlay owner) {
            this.owner = owner;
        }

        private static void sendControl(DatagramChannel ch, InetAddress addr, byte lastChar) {
            if (ch == null || addr == null) return;
            byte[] pkt = new byte[] {'M', 'H', 'C', lastChar};
            try {
                ch.send(ByteBuffer.wrap(pkt), new InetSocketAddress(addr, HOST_ACK_PORT));
            } catch (Throwable ignored) {}
        }

        private static void sendDetach(DatagramChannel ch, InetAddress addr, byte reason) {
            if (ch == null || addr == null) return;
            byte[] pkt = new byte[] {'M', 'H', 'C', 'D', reason};
            try {
                ch.send(ByteBuffer.wrap(pkt), new InetSocketAddress(addr, HOST_ACK_PORT));
            } catch (Throwable ignored) {}
        }

        private int drainLatest(DatagramChannel ch, ByteBuffer buf, byte[] arr, int lastSeq) throws IOException {
            drainedAny = false;
            while (true) {
                buf.clear();
                SocketAddress from = ch.receive(buf);
                if (from == null) return lastSeq;
                int len = buf.position();
                if (len < 16) continue;
                if (arr[0] != 'M' || arr[1] != 'H' || arr[2] != 'C' || arr[3] != 'R') continue;

                int seq = ((arr[4] & 0xFF) << 24)
                        | ((arr[5] & 0xFF) << 16)
                        | ((arr[6] & 0xFF) << 8)
                        | (arr[7] & 0xFF);
                long nowMs = SystemClock.elapsedRealtime();

                if (lastSeq != 0) {
                    int diff = seq - lastSeq;
                    if (diff <= 0 && diff >= -256 && (nowMs - owner.lastRxMs) <= 400L) {
                        synchronized (owner.stateLock) {
                            owner.statSeqOooDup++;
                        }
                        continue;
                    }
                    if (diff > 1 && diff < 10000) {
                        synchronized (owner.stateLock) {
                            owner.statSeqGaps += (diff - 1);
                        }
                    }
                }
                lastSeq = seq;
                owner.lastRxMs = nowMs;

                int nx = ((arr[8] & 0xFF) << 8) | (arr[9] & 0xFF);
                int ny = ((arr[10] & 0xFF) << 8) | (arr[11] & 0xFF);
                boolean vis = (arr[12] != 0);
                int shp = arr[13] & 0xFF;
                int dpi = arr[14] & 0xFF;
                if (dpi >= 75) owner.dpiPercent = dpi;
                owner.preRotation = arr[15] & 0xFF;

                boolean hasHostTs = (len >= 20);
                int hostTsUs = 0;
                if (hasHostTs) {
                    hostTsUs = ((arr[16] & 0xFF) << 24)
                            | ((arr[17] & 0xFF) << 16)
                            | ((arr[18] & 0xFF) << 8)
                            | (arr[19] & 0xFF);
                }

                if (from instanceof InetSocketAddress
                        && SystemClock.elapsedRealtime() >= owner.peerSwitchLockUntilMs) {
                    owner.peerAddr = ((InetSocketAddress) from).getAddress();
                }

                owner.normX = nx;
                owner.normY = ny;
                owner.cursorVisible = vis;
                owner.shape = shp;
                long monoNow = System.nanoTime();
                long bootNow = SystemClock.elapsedRealtimeNanos();
                MHubTrace.logCursorPacket(bootNow, seq, hostTsUs, nx, ny, vis, shp);
                owner.onPacketReceived(nx, ny, vis, shp, monoNow, hasHostTs, hostTsUs);
                drainedAny = true;
            }
        }

        @Override
        public void run() {
            try {
                Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_DISPLAY);
            } catch (Throwable ignored) {}

            DatagramChannel ch = null;
            Selector sel = null;
            int lastSeq = 0;
            long lastAckMs = 0;

            try {
                // Proactively resolve the streaming host IP so we immediately initiate "MHCA" handshake
                // without waiting for host TCP-table probing (eliminates chicken-and-egg after Hub restart!).
                String hostStr = owner.initialHost;
                if (hostStr != null && !hostStr.isEmpty()) {
                    try {
                        owner.peerAddr = InetAddress.getByName(hostStr);
                        Log.i(TAG, "Proactive MHCA handshake target: " + owner.peerAddr.getHostAddress() + ":" + HOST_ACK_PORT);
                    } catch (Throwable t) {
                        Log.w(TAG, "Failed to resolve initial host " + hostStr + ": " + t.getMessage());
                    }
                }

                ch = DatagramChannel.open();
                DatagramSocket sock = ch.socket();
                sock.setReuseAddress(true);
                sock.setReceiveBufferSize(65536);
                sock.bind(new InetSocketAddress(LISTEN_PORT));
                ch.configureBlocking(false);

                sel = Selector.open();
                ch.register(sel, SelectionKey.OP_READ);
                owner.socket = sock;
                owner.selector = sel;

                // Send initial MHCA immediately so Moonlight Hub activates HWC cursor & hides Sunshine cursor in <10ms
                if (owner.peerAddr != null) {
                    sendControl(ch, owner.peerAddr, (byte) 'A');
                    lastAckMs = SystemClock.elapsedRealtime();
                }

                ByteBuffer buf = ByteBuffer.allocate(32);
                byte[] arr = buf.array();
                boolean pendingApply = false;
                long lastApplyNs = 0L;
                boolean lastAppliedVis = false;
                int lastAppliedShape = -1;

                while (owner.running) {
                    try {
                        long waitMs = ACK_INTERVAL_MS;
                        if (pendingApply) {
                            long remainNs = APPLY_MIN_INTERVAL_NS - (System.nanoTime() - lastApplyNs);
                            waitMs = (remainNs <= 0L) ? 1L : Math.max(1L, Math.min(2L, (remainNs + 999_999L) / 1_000_000L));
                        }
                        sel.select(waitMs);
                        sel.selectedKeys().clear();
                        if (!owner.running) break;

                        if (owner.peerSwitchRequested) {
                            owner.peerSwitchRequested = false;
                            lastSeq = 0;
                            owner.lastRxMs = 0L;
                            InetAddress switchedPeer = owner.peerAddr;
                            if (switchedPeer != null) {
                                sendControl(ch, switchedPeer, (byte) 'A');
                                lastAckMs = SystemClock.elapsedRealtime();
                                Log.i(TAG, "Sent immediate MHCA to switched peer " + switchedPeer.getHostAddress() + ":" + HOST_ACK_PORT);
                            }
                        }

                        lastSeq = drainLatest(ch, buf, arr, lastSeq);
                        if (drainedAny) {
                            pendingApply = true;
                        }
                        if (pendingApply) {
                            long nowNs = System.nanoTime();
                            boolean urgent = !owner.cursorVisible
                                    || owner.cursorVisible != lastAppliedVis
                                    || owner.shape != lastAppliedShape
                                    || !drainedAny;
                            if (urgent || (nowNs - lastApplyNs) >= APPLY_MIN_INTERVAL_NS) {
                                int nx = owner.normX;
                                int ny = owner.normY;
                                boolean vis = owner.cursorVisible;
                                int shp = owner.shape;
                                int applyRes = owner.applySurfaceControl(nx, ny, vis, shp);
                                if (applyRes < 0) {
                                    owner.fallbackNormX = nx;
                                    owner.fallbackNormY = ny;
                                    if (owner.uiPending.compareAndSet(false, true)) {
                                        owner.post(owner.uiApply);
                                    }
                                }
                                lastApplyNs = System.nanoTime();
                                lastAppliedVis = vis;
                                lastAppliedShape = shp;
                                pendingApply = false;
                            }
                        }
                        owner.maybeLogStats();

                        // Keepalive MHCA every 350ms while streaming Game activity is alive
                        long nowMs = SystemClock.elapsedRealtime();
                        InetAddress peer = owner.peerAddr;
                        if (peer != null && (lastAckMs == 0 || (nowMs - lastAckMs) >= ACK_INTERVAL_MS)) {
                            lastAckMs = nowMs;
                            sendControl(ch, peer, (byte) 'A');
                        }
                    } catch (Exception e) {
                        if (!owner.running) break;
                    }
                }
            } catch (Throwable t) {
                Log.w(TAG, "RecvLoop error: " + t.getMessage());
            } finally {
                if (ch != null) {
                    InetAddress peer = owner.peerAddr;
                    byte reason = owner.detachReason;
                    for (int i = 0; i < 3; i++) {
                        sendDetach(ch, peer, reason);
                    }
                    if (peer != null) {
                        Log.i(TAG, "Sent 3x MHCD reason=" + reason + " to " + peer.getHostAddress() + ":" + HOST_ACK_PORT);
                    }
                    try { ch.close(); } catch (Throwable ignored) {}
                }
                if (sel != null) {
                    try { sel.close(); } catch (Throwable ignored) {}
                }
                owner.socket = null;
                owner.selector = null;
                owner.recvThread = null;
            }
        }
    }
}
