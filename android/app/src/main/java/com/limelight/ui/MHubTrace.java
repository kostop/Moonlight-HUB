package com.limelight.ui;

import android.content.Context;
import android.os.Process;
import android.os.SystemClock;
import android.util.Log;

import java.io.BufferedWriter;
import java.io.File;
import java.io.FileWriter;
import java.io.IOException;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Debug-only, zero-GC bounded ring-buffer CSV trace writer for cursor stutter analysis.
 * Flushes to <externalFilesDir>/mhub_trace.csv every ~1s on a background low-priority thread.
 * All timestamps use SystemClock.elapsedRealtimeNanos() for cross-thread alignment; hostTsUs
 * is kept raw unsigned 32-bit microseconds (host Stopwatch clock).
 */
public final class MHubTrace {
    private static final String TAG = "MHubTrace";
    private static final String FILE_NAME = "mhub_trace.csv";
    private static final int RING_CAP = 65536; // power of 2
    private static final int RING_MASK = RING_CAP - 1;
    private static final int VIDEO_MAP_CAP = 512;
    private static final int VIDEO_MAP_MASK = VIDEO_MAP_CAP - 1;
    private static final long MAX_FILE_BYTES = 250L * 1024L * 1024L;

    public static final boolean ENABLED = false;

    private static volatile boolean running;
    private static volatile File traceFile;
    private static Thread writerThread;

    // Single-writer-safe? Multiple producer threads (recv, vsync, input, video), so guard
    // slot reservation with a tiny synchronized write of primitive fields (nanoseconds, no GC).
    private static final Object ringLock = new Object();
    private static final char[] rType = new char[RING_CAP];
    private static final long[] rTsNs = new long[RING_CAP];
    private static final long[] rA = new long[RING_CAP];
    private static final long[] rB = new long[RING_CAP];
    private static final long[] rC = new long[RING_CAP];
    private static final long[] rD = new long[RING_CAP];
    private static final long[] rE = new long[RING_CAP];
    private static final long[] rF = new long[RING_CAP];
    private static int head;
    private static int tail;
    private static final AtomicInteger dropped = new AtomicInteger(0);

    // Small PTS -> video submit metadata lookup table (guarded by ringLock)
    private static final long[] vPts = new long[VIDEO_MAP_CAP];
    private static final int[] vFrameNum = new int[VIDEO_MAP_CAP];
    private static final int[] vBytes = new int[VIDEO_MAP_CAP];
    private static final long[] vSubmitNs = new long[VIDEO_MAP_CAP];
    private static int vHead;

    private MHubTrace() {}

    public static void start(Context ctx) {
        if (!ENABLED || ctx == null) return;
        stop();
        File dir = ctx.getExternalFilesDir(null);
        if (dir == null) {
            dir = ctx.getFilesDir();
        }
        File f = new File(dir, FILE_NAME);
        traceFile = f;
        synchronized (ringLock) {
            head = 0;
            tail = 0;
            dropped.set(0);
            vHead = 0;
            for (int i = 0; i < VIDEO_MAP_CAP; i++) {
                vPts[i] = Long.MIN_VALUE;
            }
        }
        running = true;
        Thread t = new Thread(MHubTrace::writerLoop, "MHubTraceWriter");
        t.setDaemon(true);
        t.setPriority(Thread.MIN_PRIORITY);
        writerThread = t;
        t.start();
        Log.i(TAG, "Trace started: " + f.getAbsolutePath());
    }

    public static void stop() {
        running = false;
        Thread t = writerThread;
        writerThread = null;
        if (t != null) {
            t.interrupt();
            try { t.join(500); } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
        }
    }

    private static void pushLocked(char type, long tsNs, long a, long b, long c, long d, long e, long f) {
        int next = (head + 1) & RING_MASK;
        if (next == tail) {
            dropped.incrementAndGet();
            return;
        }
        rType[head] = type;
        rTsNs[head] = tsNs;
        rA[head] = a;
        rB[head] = b;
        rC[head] = c;
        rD[head] = d;
        rE[head] = e;
        rF[head] = f;
        head = next;
    }

    // Cursor packet: P,arrivalNs,seq,hostTsUsRawU32,normX,normY,vis,shape
    public static void logCursorPacket(long arrivalElapsedNs, int seq, int hostTsUsRaw,
                                       int normX, int normY, boolean vis, int shape) {
        if (!ENABLED || !running) return;
        synchronized (ringLock) {
            pushLocked('P', arrivalElapsedNs, seq & 0xFFFFFFFFL, hostTsUsRaw & 0xFFFFFFFFL,
                    normX, normY, vis ? 1L : 0L, shape);
        }
    }

    // Cursor commit: C,commitElapsedNs,vsyncElapsedNs,pxX_x100,pxY_x100,extrap,extrapPx_x100,applyUs
    public static void logCursorCommit(long commitElapsedNs, long vsyncElapsedNs,
                                       float pxX, float pxY, boolean extrap, float extrapPx, long applyUs) {
        if (!ENABLED || !running) return;
        synchronized (ringLock) {
            pushLocked('C', commitElapsedNs, vsyncElapsedNs,
                    Math.round(pxX * 100.0f), Math.round(pxY * 100.0f),
                    extrap ? 1L : 0L, Math.round(extrapPx * 100.0f), applyUs);
        }
    }

    // Video submit metadata recorded for later join by presentationTimeUs
    public static void recordVideoSubmit(long ptsUs, int frameNum, int inputBytes, long submitElapsedNs) {
        if (!ENABLED || !running) return;
        synchronized (ringLock) {
            int idx = vHead & VIDEO_MAP_MASK;
            vPts[idx] = ptsUs;
            vFrameNum[idx] = frameNum;
            vBytes[idx] = inputBytes;
            vSubmitNs[idx] = submitElapsedNs;
            vHead = (vHead + 1) & VIDEO_MAP_MASK;
        }
    }

    // Video frame lifecycle: V,releaseOrDropElapsedNs,frameNum,inputBytes,submitElapsedNs,decodeDoneElapsedNs,releaseElapsedNs,droppedStale
    public static void logVideoFrame(long ptsUs, long decodeDoneElapsedNs, long releaseElapsedNs, boolean droppedStale) {
        if (!ENABLED || !running) return;
        synchronized (ringLock) {
            int frameNum = -1;
            int bytes = -1;
            long submitNs = 0L;
            // Scan backwards from most recent submit (typically matches in <8 iterations)
            for (int i = 1; i <= VIDEO_MAP_CAP; i++) {
                int idx = (vHead - i) & VIDEO_MAP_MASK;
                if (vPts[idx] == ptsUs) {
                    frameNum = vFrameNum[idx];
                    bytes = vBytes[idx];
                    submitNs = vSubmitNs[idx];
                    break;
                }
            }
            pushLocked('V', releaseElapsedNs, frameNum, bytes, submitNs,
                    decodeDoneElapsedNs, releaseElapsedNs, droppedStale ? 1L : 0L);
        }
    }

    // Main-thread motion/touch/click event: M,tsNs,actionMasked,source,buttonState,changedButtons,toolType,isStylus
    public static void logMotionEvent(long elapsedNs, int actionMasked, int source,
                                      int buttonState, int changedButtons, int toolType, boolean isStylus) {
        if (!ENABLED || !running) return;
        synchronized (ringLock) {
            pushLocked('M', elapsedNs, actionMasked, source, buttonState, changedButtons, toolType, isStylus ? 1L : 0L);
        }
    }

    private static void writerLoop() {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND);
        } catch (Throwable ignored) {}

        File f = traceFile;
        if (f == null) return;
        BufferedWriter bw = null;
        long bytesWritten = 0L;
        StringBuilder sb = new StringBuilder(16384);

        try {
            File parent = f.getParentFile();
            if (parent != null && !parent.exists()) {
                parent.mkdirs();
            }
            bw = new BufferedWriter(new FileWriter(f, false), 65536);
            bw.write("type,tsNs,a,b,c,d,e,f\n");
            bw.flush();
            bytesWritten = 24L;

            while (running || hasPending()) {
                int n = 0;
                sb.setLength(0);
                synchronized (ringLock) {
                    while (tail != head && n < 1024) {
                        sb.append(rType[tail]).append(',')
                                .append(rTsNs[tail]).append(',')
                                .append(rA[tail]).append(',')
                                .append(rB[tail]).append(',')
                                .append(rC[tail]).append(',')
                                .append(rD[tail]).append(',')
                                .append(rE[tail]).append(',')
                                .append(rF[tail]).append('\n');
                        tail = (tail + 1) & RING_MASK;
                        n++;
                    }
                }
                if (n > 0 && bytesWritten < MAX_FILE_BYTES) {
                    String chunk = sb.toString();
                    bw.write(chunk);
                    bw.flush();
                    bytesWritten += chunk.length();
                } else {
                    try { Thread.sleep(running ? 1000L : 50L); } catch (InterruptedException ignored) {
                        if (!running) continue;
                    }
                }
            }
            int d = dropped.get();
            if (d > 0) {
                Log.w(TAG, "Trace finished with dropped rows=" + d + " bytes=" + bytesWritten);
            } else {
                Log.i(TAG, "Trace finished cleanly bytes=" + bytesWritten);
            }
        } catch (IOException e) {
            Log.w(TAG, "Trace writer error: " + e.getMessage());
        } finally {
            if (bw != null) {
                try { bw.close(); } catch (IOException ignored) {}
            }
        }
    }

    private static boolean hasPending() {
        synchronized (ringLock) {
            return tail != head;
        }
    }
}
