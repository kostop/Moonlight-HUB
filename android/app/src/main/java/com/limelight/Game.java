package com.limelight;


import com.limelight.binding.PlatformBinding;
import com.limelight.binding.audio.AndroidAudioRenderer;
import com.limelight.binding.input.ControllerHandler;
import com.limelight.binding.input.KeyboardTranslator;
import com.limelight.binding.input.capture.InputCaptureManager;
import com.limelight.binding.input.capture.InputCaptureProvider;
import com.limelight.binding.input.touch.AbsoluteTouchContext;
import com.limelight.binding.input.touch.RelativeTouchContext;
import com.limelight.binding.input.driver.UsbDriverService;
import com.limelight.binding.input.evdev.EvdevListener;
import com.limelight.binding.input.touch.TouchContext;
import com.limelight.binding.input.virtual_controller.VirtualController;
import com.limelight.binding.video.CrashListener;
import com.limelight.binding.video.MediaCodecDecoderRenderer;
import com.limelight.binding.video.MediaCodecHelper;
import com.limelight.binding.video.PerfOverlayListener;
import com.limelight.nvstream.NvConnection;
import com.limelight.nvstream.NvConnectionListener;
import com.limelight.nvstream.StreamConfiguration;
import com.limelight.nvstream.http.ComputerDetails;
import com.limelight.nvstream.http.NvApp;
import com.limelight.nvstream.http.NvHTTP;
import com.limelight.nvstream.input.ControllerPacket;
import com.limelight.nvstream.input.KeyboardPacket;
import com.limelight.nvstream.input.MouseButtonPacket;
import com.limelight.nvstream.jni.MoonBridge;
import com.limelight.preferences.GlPreferences;
import com.limelight.preferences.PreferenceConfiguration;
import com.limelight.ui.GameGestures;
import com.limelight.ui.HardwareCursorOverlay;
import com.limelight.ui.MHubTrace;
import com.limelight.ui.StreamView;
import com.limelight.utils.Dialog;
import com.limelight.utils.ServerHelper;
import com.limelight.utils.ShortcutHelper;
import com.limelight.utils.SpinnerDialog;
import com.limelight.utils.UiHelper;
import com.limelight.utils.UsbFailoverHelper;

import android.annotation.SuppressLint;
import android.annotation.TargetApi;
import android.app.Activity;
import android.app.PictureInPictureParams;
import android.app.Service;
import android.content.BroadcastReceiver;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.ServiceConnection;
import android.content.SharedPreferences;
import android.content.pm.ActivityInfo;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.Point;
import android.graphics.Rect;
import android.graphics.drawable.GradientDrawable;
import android.hardware.input.InputManager;
import android.media.AudioManager;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.SystemClock;
import android.util.Log;
import android.util.Rational;
import android.view.Display;
import android.view.InputDevice;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.PointerIcon;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.View;
import android.view.View.OnGenericMotionListener;
import android.view.View.OnSystemUiVisibilityChangeListener;
import android.view.View.OnTouchListener;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.widget.FrameLayout;
import android.view.inputmethod.InputMethodManager;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import java.io.ByteArrayInputStream;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.security.cert.CertificateException;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Iterator;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;


public class Game extends Activity implements SurfaceHolder.Callback,
        OnGenericMotionListener, OnTouchListener, NvConnectionListener, EvdevListener,
        OnSystemUiVisibilityChangeListener, GameGestures, StreamView.InputCallbacks,
        PerfOverlayListener, UsbDriverService.UsbDriverStateListener, View.OnKeyListener {
    private int lastButtonState = 0;

    // Only 2 touches are supported
    private final TouchContext[] touchContextMap = new TouchContext[2];
    private long threeFingerDownTime = 0;

    private static final int REFERENCE_HORIZ_RES = 1280;
    private static final int REFERENCE_VERT_RES = 720;

    private static final int STYLUS_DOWN_DEAD_ZONE_DELAY = 100;
    private static final int STYLUS_DOWN_DEAD_ZONE_RADIUS = 20;

    private static final int STYLUS_UP_DEAD_ZONE_DELAY = 150;
    private static final int STYLUS_UP_DEAD_ZONE_RADIUS = 50;

    private static final int THREE_FINGER_TAP_THRESHOLD = 300;

    private ControllerHandler controllerHandler;
    private KeyboardTranslator keyboardTranslator;
    private VirtualController virtualController;

    private PreferenceConfiguration prefConfig;
    private SharedPreferences tombstonePrefs;

    private NvConnection conn;
    private SpinnerDialog spinner;
    private boolean displayedFailureDialog = false;
    private boolean connecting = false;
    private boolean connected = false;
    private boolean autoEnterPip = false;
    private boolean surfaceCreated = false;
    private boolean attemptedConnection = false;
    private int suppressPipRefCount = 0;
    private String pcName;
    private String appName;
    private NvApp app;
    private float desiredRefreshRate;

    private static final int SEM_KEYCODE_APP_SWITCH_BT = 1001;
    private static final int SEM_KEYCODE_SFINDER = 1064;
    private static final int SEM_KEYCODE_WINK = 1082;
    private static final int[] SAMSUNG_CAPTURED_SYSTEM_KEYS = new int[] {
            KeyEvent.KEYCODE_HOME,
            KeyEvent.KEYCODE_SYSRQ,
            KeyEvent.KEYCODE_APP_SWITCH,
            SEM_KEYCODE_APP_SWITCH_BT,
            SEM_KEYCODE_SFINDER,
            SEM_KEYCODE_WINK
    };

    private static final long STUCK_KEY_WATCHDOG_INTERVAL_MS = 200;
    private static final long STUCK_KEY_MIN_HOLD_MS = 1100;
    private static final long STUCK_KEY_REPEAT_SILENCE_MS = 900;
    // Android InputDispatcher itself synthesizes repeatCount > 0 events every ~50ms forever
    // when a BLE HOGP keyboard drops its KEY_UP report while staying connected.
    // Enforce hard per-category hold ceilings using firstDownUptimeMs (never reset by repeats).
    private static final long STUCK_PRINTABLE_MAX_HOLD_MS = 1200;
    private static final long STUCK_NAV_MAX_HOLD_MS = 5000;
    private static final long STUCK_OTHER_MAX_HOLD_MS = 3000;
    private static final long STUCK_MODIFIER_MAX_HOLD_MS = 15000;
    private static final long STUCK_TOUCH_RELEASE_MIN_HOLD_MS = 450;
    private static final long STUCK_KEY_TOAST_COOLDOWN_MS = 3000;

    private static final class PressedHostKey {
        final long mapId;
        final int deviceId;
        final int androidKeyCode;
        final short translatedKeyCode;
        final byte keyFlags;
        final boolean isModifier;
        final long firstDownUptimeMs;
        final long maxHoldMs;
        long lastEventUptimeMs;
        int repeatCount;

        PressedHostKey(long mapId, int deviceId, int androidKeyCode, short translatedKeyCode,
                       byte keyFlags, boolean isModifier, long nowMs, long maxHoldMs) {
            this.mapId = mapId;
            this.deviceId = deviceId;
            this.androidKeyCode = androidKeyCode;
            this.translatedKeyCode = translatedKeyCode;
            this.keyFlags = keyFlags;
            this.isModifier = isModifier;
            this.firstDownUptimeMs = nowMs;
            this.maxHoldMs = maxHoldMs;
            this.lastEventUptimeMs = nowMs;
            this.repeatCount = 0;
        }
    }

    private final Map<Long, PressedHostKey> pressedHostKeys = new HashMap<>();
    private final Set<Long> suppressedStuckKeys = new HashSet<>();
    private long lastStuckKeyToastUptimeMs = 0;
    private final Handler stuckKeyHandler = new Handler();
    private boolean stuckKeyWatchdogRunning = false;
    private final Runnable stuckKeyWatchdog = new Runnable() {
        @Override
        public void run() {
            if (pressedHostKeys.isEmpty() || conn == null) {
                stuckKeyWatchdogRunning = false;
                return;
            }
            long now = SystemClock.uptimeMillis();
            List<PressedHostKey> toRelease = null;
            List<String> reasons = null;
            Iterator<Map.Entry<Long, PressedHostKey>> it = pressedHostKeys.entrySet().iterator();
            while (it.hasNext()) {
                PressedHostKey k = it.next().getValue();
                long heldMs = now - k.firstDownUptimeMs;
                boolean deviceGone = k.deviceId >= 0 && InputDevice.getDevice(k.deviceId) == null;
                boolean repeatStalled = !k.isModifier &&
                        heldMs >= STUCK_KEY_MIN_HOLD_MS &&
                        (now - k.lastEventUptimeMs) >= STUCK_KEY_REPEAT_SILENCE_MS;
                boolean maxHoldExceeded = heldMs >= k.maxHoldMs;
                if (deviceGone || repeatStalled || maxHoldExceeded) {
                    if (toRelease == null) {
                        toRelease = new ArrayList<>();
                        reasons = new ArrayList<>();
                    }
                    toRelease.add(k);
                    reasons.add(deviceGone ? "device-gone"
                            : (maxHoldExceeded ? "max-hold-" + k.maxHoldMs + "ms" : "repeat-stalled"));
                    it.remove();
                }
            }
            if (toRelease != null) {
                for (int i = 0; i < toRelease.size(); i++) {
                    forceReleaseStuckHostKey(toRelease.get(i), reasons.get(i), now, true);
                }
            }
            if (!pressedHostKeys.isEmpty()) {
                stuckKeyHandler.postDelayed(this, STUCK_KEY_WATCHDOG_INTERVAL_MS);
            } else {
                stuckKeyWatchdogRunning = false;
            }
        }
    };

    private final InputManager.InputDeviceListener keyboardDisconnectGuard = new InputManager.InputDeviceListener() {
        @Override
        public void onInputDeviceAdded(int deviceId) {
        }

        @Override
        public void onInputDeviceRemoved(int deviceId) {
            releasePressedHostKeysForDevice(deviceId, "device-removed");
        }

        @Override
        public void onInputDeviceChanged(int deviceId) {
            if (InputDevice.getDevice(deviceId) == null) {
                releasePressedHostKeysForDevice(deviceId, "device-changed-null");
            }
        }
    };

    private InputCaptureProvider inputCaptureProvider;
    private int modifierFlags = 0;
    private boolean grabbedInput = true;
    private boolean cursorVisible = false;
    private boolean waitingForAllModifiersUp = false;
    private int specialKeyCode = KeyEvent.KEYCODE_UNKNOWN;
    private StreamView streamView;
    private long lastAbsTouchUpTime = 0;
    private long lastAbsTouchDownTime = 0;
    private float lastAbsTouchUpX, lastAbsTouchUpY;
    private float lastAbsTouchDownX, lastAbsTouchDownY;

    private boolean isHidingOverlays;
    private TextView notificationOverlayView;
    private int requestedNotificationOverlayVisibility = View.GONE;
    private TextView performanceOverlayView;

    private LinearLayout transportModeOverlay;
    private View transportModeDot;
    private TextView transportModeText;
    private GradientDrawable transportModeBgDrawable;
    private GradientDrawable transportModeDotDrawable;
    private int transportModeStrokePx = 2;
    private static final long TRANSPORT_HUD_HOLD_MS = 2000L;
    private static final long TRANSPORT_HUD_SWITCH_TIMEOUT_MS = 6000L;
    private static final long TRANSPORT_HUD_FADE_IN_MS = 150L;
    private static final long TRANSPORT_HUD_FADE_OUT_MS = 320L;
    private final Runnable transportModeHideRunnable = new Runnable() {
        @Override
        public void run() {
            if (transportModeOverlay == null || transportModeOverlay.getVisibility() != View.VISIBLE) {
                return;
            }
            transportModeOverlay.animate().cancel();
            transportModeOverlay.animate()
                    .alpha(0f)
                    .setDuration(TRANSPORT_HUD_FADE_OUT_MS)
                    .withEndAction(() -> {
                        if (transportModeOverlay != null) {
                            transportModeOverlay.setVisibility(View.GONE);
                        }
                    })
                    .start();
        }
    };

    private MediaCodecDecoderRenderer decoderRenderer;
    private boolean reportedCrash;

    private WifiManager.WifiLock highPerfWifiLock;
    private WifiManager.WifiLock lowLatencyWifiLock;

    private boolean connectedToUsbDriverService = false;

    // Silent USB <-> Wi-Fi in-place hot-swap state
    private static final String TRANSPORT_TAG = "MHubTransport";
    private static final String ACTION_SWITCH_HOST = "com.limelight.ACTION_SWITCH_HOST";
    private static final String ACTION_USB_STATE = "android.hardware.usb.action.USB_STATE";
    private volatile String currentHostIp;
    private int currentPort;
    private int currentHttpsPort;
    private String currentUniqueId;
    private StreamConfiguration currentStreamConfig;
    private X509Certificate currentServerCert;
    private boolean currentWillStreamHdr;
    private String currentGlRenderer;
    private ConnectivityManager currentConnMgr;
    private SharedPreferences currentTombstonePrefs;
    private volatile boolean isUsingUsbTransport;
    private volatile boolean failoverAttempted;
    private volatile boolean silentHotSwapping;
    private volatile boolean hotSwapInProgress;
    private volatile long activeConnGeneration = 1L;
    private boolean transportReceiversRegistered;
    private volatile boolean screenOffHandled;
    private ConnectivityManager.NetworkCallback usbNetworkCallback;
    private final Handler transportHandler = new Handler();
    private final Runnable usbUnplugConfirmRunnable = new Runnable() {
        @Override
        public void run() {
            if (!isUsingUsbTransport || hotSwapInProgress || isFinishing()) {
                return;
            }
            if (!UsbFailoverHelper.hasActiveUsbNetwork()) {
                String fb = UsbFailoverHelper.getFallbackWifiHost(Game.this);
                if (fb != null && !fb.equals(currentHostIp)) {
                    Log.i(TRANSPORT_TAG, "USB unplug confirmed -> silent failover to Wi-Fi " + fb);
                    hotSwapTransport(fb, false, true);
                }
            }
        }
    };
    private final BroadcastReceiver switchHostReceiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            if (intent == null || !ACTION_SWITCH_HOST.equals(intent.getAction())) return;
            String host = intent.getStringExtra("host");
            String fb = intent.getStringExtra("fallback_wifi");
            String mode = intent.getStringExtra("mode");
            if (UsbFailoverHelper.isPrivateIpv4(fb)) {
                UsbFailoverHelper.saveFallbackWifiHost(Game.this, fb);
            }
            if (!UsbFailoverHelper.isPrivateIpv4(host)) {
                Log.w(TRANSPORT_TAG, "Ignoring ACTION_SWITCH_HOST with invalid host=" + host);
                return;
            }
            String cleanHost = host.trim();
            boolean targetIsUsb = "usb".equalsIgnoreCase(mode);
            Log.i(TRANSPORT_TAG, "ACTION_SWITCH_HOST host=" + cleanHost + " mode=" + mode
                    + " current=" + currentHostIp + " fb=" + fb);
            if (!cleanHost.equals(currentHostIp)) {
                hotSwapTransport(cleanHost, targetIsUsb, false);
            } else if (connected) {
                showTransportModeHud(targetIsUsb, false, false);
            }
        }
    };
    private final BroadcastReceiver usbStateReceiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            if (intent == null || !ACTION_USB_STATE.equals(intent.getAction())) return;
            if (!isUsingUsbTransport || hotSwapInProgress) return;
            boolean usbConnected = intent.getBooleanExtra("connected", true);
            boolean rndisActive = intent.getBooleanExtra("rndis", true);
            if (!usbConnected || !rndisActive) {
                Log.i(TRANSPORT_TAG, "USB_STATE disconnect connected=" + usbConnected + " rndis=" + rndisActive);
                transportHandler.removeCallbacks(usbUnplugConfirmRunnable);
                if (!UsbFailoverHelper.hasActiveUsbNetwork()) {
                    String fb = UsbFailoverHelper.getFallbackWifiHost(Game.this);
                    if (fb != null && !fb.equals(currentHostIp)) {
                        Log.i(TRANSPORT_TAG, "Immediate USB-unplug silent failover -> " + fb);
                        hotSwapTransport(fb, false, true);
                        return;
                    }
                }
                transportHandler.postDelayed(usbUnplugConfirmRunnable, 250);
            }
        }
    };
    private final BroadcastReceiver screenOffReceiver = new BroadcastReceiver() {
        @Override
        public void onReceive(Context context, Intent intent) {
            if (intent == null || !Intent.ACTION_SCREEN_OFF.equals(intent.getAction())) return;
            handleScreenOffDisconnect("ACTION_SCREEN_OFF");
        }
    };
    private ServiceConnection usbDriverServiceConnection = new ServiceConnection() {
        @Override
        public void onServiceConnected(ComponentName componentName, IBinder iBinder) {
            UsbDriverService.UsbDriverBinder binder = (UsbDriverService.UsbDriverBinder) iBinder;
            binder.setListener(controllerHandler);
            binder.setStateListener(Game.this);
            binder.start();
            connectedToUsbDriverService = true;
        }

        @Override
        public void onServiceDisconnected(ComponentName componentName) {
            connectedToUsbDriverService = false;
        }
    };

    public static final String EXTRA_HOST = "Host";
    public static final String EXTRA_PORT = "Port";
    public static final String EXTRA_HTTPS_PORT = "HttpsPort";
    public static final String EXTRA_APP_NAME = "AppName";
    public static final String EXTRA_APP_ID = "AppId";
    public static final String EXTRA_UNIQUEID = "UniqueId";
    public static final String EXTRA_PC_UUID = "UUID";
    public static final String EXTRA_PC_NAME = "PcName";
    public static final String EXTRA_APP_HDR = "HDR";
    public static final String EXTRA_SERVER_CERT = "ServerCert";

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        UiHelper.setLocale(this);

        // We don't want a title bar
        requestWindowFeature(Window.FEATURE_NO_TITLE);

        // Full-screen
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_FULLSCREEN);

        // If we're going to use immersive mode, we want to have
        // the entire screen
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.KITKAT) {
            getWindow().getDecorView().setSystemUiVisibility(
                    View.SYSTEM_UI_FLAG_LAYOUT_STABLE |
                    View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION |
                    View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN);

            getWindow().addFlags(WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN);
        }

        // Listen for UI visibility events
        getWindow().getDecorView().setOnSystemUiVisibilityChangeListener(this);

        // Change volume button behavior
        setVolumeControlStream(AudioManager.STREAM_MUSIC);

        // Inflate the content
        setContentView(R.layout.activity_game);

        // Start the spinner
        spinner = SpinnerDialog.displayDialog(this, getResources().getString(R.string.conn_establishing_title),
                getResources().getString(R.string.conn_establishing_msg), true);

        // Read the stream preferences
        prefConfig = PreferenceConfiguration.readPreferences(this);
        tombstonePrefs = Game.this.getSharedPreferences("DecoderTombstone", 0);

        // Enter landscape unless we're on a square screen
        setPreferredOrientationForCurrentDisplay();

        if (prefConfig.stretchVideo || shouldIgnoreInsetsForResolution(prefConfig.width, prefConfig.height)) {
            // Allow the activity to layout under notches if the fill-screen option
            // was turned on by the user or it's a full-screen native resolution
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                getWindow().getAttributes().layoutInDisplayCutoutMode =
                        WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS;
            }
            else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                getWindow().getAttributes().layoutInDisplayCutoutMode =
                        WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            }
        }

        // Listen for non-touch events on the game surface
        streamView = findViewById(R.id.surfaceView);
        streamView.setOnGenericMotionListener(this);
        streamView.setOnKeyListener(this);
        streamView.setInputCallbacks(this);

        // Listen for touch events on the background touch view to enable trackpad mode
        // to work on areas outside of the StreamView itself. We use a separate View
        // for this rather than just handling it at the Activity level, because that
        // allows proper touch splitting, which the OSC relies upon.
        View backgroundTouchView = findViewById(R.id.backgroundTouchView);
        backgroundTouchView.setOnTouchListener(this);

        HardwareCursorOverlay.refreshCursorMode();

        // Permanently suppress Android's chunky system pointer icon on the streaming surface
        // unless debug.mhub.cursor_mode=uinput (native Android system cursor mode).
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N && !HardwareCursorOverlay.isNativeUinputMode()) {
            PointerIcon blankIcon = PointerIcon.getSystemIcon(this, PointerIcon.TYPE_NULL);
            streamView.setPointerIcon(blankIcon);
            backgroundTouchView.setPointerIcon(blankIcon);
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            // Request unbuffered input event dispatching for all input classes we handle here.
            // Without this, input events are buffered to be delivered in lock-step with VBlank,
            // artificially increasing input latency while streaming.
            streamView.requestUnbufferedDispatch(
                    InputDevice.SOURCE_CLASS_BUTTON | // Keyboards
                    InputDevice.SOURCE_CLASS_JOYSTICK | // Gamepads
                    InputDevice.SOURCE_CLASS_POINTER | // Touchscreens and mice (w/o pointer capture)
                    InputDevice.SOURCE_CLASS_POSITION | // Touchpads
                    InputDevice.SOURCE_CLASS_TRACKBALL // Mice (pointer capture)
            );
            backgroundTouchView.requestUnbufferedDispatch(
                    InputDevice.SOURCE_CLASS_BUTTON | // Keyboards
                    InputDevice.SOURCE_CLASS_JOYSTICK | // Gamepads
                    InputDevice.SOURCE_CLASS_POINTER | // Touchscreens and mice (w/o pointer capture)
                    InputDevice.SOURCE_CLASS_POSITION | // Touchpads
                    InputDevice.SOURCE_CLASS_TRACKBALL // Mice (pointer capture)
            );
        }

        notificationOverlayView = findViewById(R.id.notificationOverlay);

        performanceOverlayView = findViewById(R.id.performanceOverlay);

        transportModeOverlay = findViewById(R.id.transportModeOverlay);
        transportModeDot = findViewById(R.id.transportModeDot);
        transportModeText = findViewById(R.id.transportModeText);
        if (transportModeOverlay != null && transportModeDot != null && transportModeText != null) {
            float density = getResources().getDisplayMetrics().density;
            int padH = Math.round(24f * density);
            int padV = Math.round(12f * density);
            transportModeStrokePx = Math.max(1, Math.round(1.25f * density));
            transportModeOverlay.setPadding(padH, padV, padH, padV);
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP) {
                transportModeOverlay.setElevation(12f * density);
            }
            transportModeBgDrawable = new GradientDrawable();
            transportModeBgDrawable.setShape(GradientDrawable.RECTANGLE);
            transportModeBgDrawable.setCornerRadius(28f * density);
            transportModeBgDrawable.setColor(0xD9141923);
            transportModeBgDrawable.setStroke(transportModeStrokePx, 0x9938BDF8);
            transportModeOverlay.setBackground(transportModeBgDrawable);

            transportModeDotDrawable = new GradientDrawable();
            transportModeDotDrawable.setShape(GradientDrawable.OVAL);
            transportModeDotDrawable.setColor(0xFF38BDF8);
            transportModeDot.setBackground(transportModeDotDrawable);
        }

        inputCaptureProvider = InputCaptureManager.getInputCaptureProvider(this, this);

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            streamView.setOnCapturedPointerListener(new View.OnCapturedPointerListener() {
                @Override
                public boolean onCapturedPointer(View view, MotionEvent motionEvent) {
                    return handleMotionEvent(view, motionEvent);
                }
            });
        }

        // Warn the user if they're on a metered connection
        ConnectivityManager connMgr = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
        if (connMgr.isActiveNetworkMetered()) {
            displayTransientMessage(getResources().getString(R.string.conn_metered));
        }

        // Make sure Wi-Fi is fully powered up
        WifiManager wifiMgr = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
        try {
            highPerfWifiLock = wifiMgr.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "Moonlight High Perf Lock");
            highPerfWifiLock.setReferenceCounted(false);
            highPerfWifiLock.acquire();

            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                lowLatencyWifiLock = wifiMgr.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "Moonlight Low Latency Lock");
                lowLatencyWifiLock.setReferenceCounted(false);
                lowLatencyWifiLock.acquire();
            }
        } catch (SecurityException e) {
            // Some Samsung Galaxy S10+/S10e devices throw a SecurityException from
            // WifiLock.acquire() even though we have android.permission.WAKE_LOCK in our manifest.
            e.printStackTrace();
        }

        appName = Game.this.getIntent().getStringExtra(EXTRA_APP_NAME);
        pcName = Game.this.getIntent().getStringExtra(EXTRA_PC_NAME);

        String host = Game.this.getIntent().getStringExtra(EXTRA_HOST);
        int port = Game.this.getIntent().getIntExtra(EXTRA_PORT, NvHTTP.DEFAULT_HTTP_PORT);
        int httpsPort = Game.this.getIntent().getIntExtra(EXTRA_HTTPS_PORT, 0); // 0 is treated as unknown
        int appId = Game.this.getIntent().getIntExtra(EXTRA_APP_ID, StreamConfiguration.INVALID_APP_ID);
        String uniqueId = Game.this.getIntent().getStringExtra(EXTRA_UNIQUEID);
        boolean appSupportsHdr = Game.this.getIntent().getBooleanExtra(EXTRA_APP_HDR, false);
        byte[] derCertData = Game.this.getIntent().getByteArrayExtra(EXTRA_SERVER_CERT);

        // Startup guard: if launched with a dead USB IP while Wi-Fi fallback is known, switch immediately
        if (UsbFailoverHelper.isPrivateIpv4(host) && !UsbFailoverHelper.hasActiveUsbNetwork()) {
            String savedUsb = UsbFailoverHelper.getLastUsbHost(this);
            String fb = UsbFailoverHelper.getFallbackWifiHost(this);
            boolean looksLikeUsbIp = (savedUsb != null && savedUsb.equals(host.trim()))
                    || host.trim().startsWith("192.168.137.")
                    || host.trim().startsWith("192.168.42.");
            if (looksLikeUsbIp && fb != null && !fb.equals(host.trim())) {
                Log.i(TRANSPORT_TAG, "Startup guard: dead USB host " + host + " -> fallback Wi-Fi " + fb);
                host = fb;
            }
        }
        currentHostIp = host != null ? host.trim() : null;
        currentPort = port;
        currentHttpsPort = httpsPort;
        currentUniqueId = uniqueId;
        isUsingUsbTransport = UsbFailoverHelper.isActiveUsbInterfaceAddress(currentHostIp);
        if (isUsingUsbTransport) {
            UsbFailoverHelper.saveLastUsbHost(this, currentHostIp);
        } else if (UsbFailoverHelper.isPrivateIpv4(currentHostIp)) {
            UsbFailoverHelper.saveFallbackWifiHost(this, currentHostIp);
        }

        app = new NvApp(appName != null ? appName : "app", appId, appSupportsHdr);

        X509Certificate serverCert = null;
        try {
            if (derCertData != null) {
                serverCert = (X509Certificate) CertificateFactory.getInstance("X.509")
                        .generateCertificate(new ByteArrayInputStream(derCertData));
            }
        } catch (CertificateException e) {
            e.printStackTrace();
        }

        if (appId == StreamConfiguration.INVALID_APP_ID) {
            finish();
            return;
        }

        // Initialize the MediaCodec helper before creating the decoder
        GlPreferences glPrefs = GlPreferences.readPreferences(this);
        MediaCodecHelper.initialize(this, glPrefs.glRenderer);

        // Check if the user has enabled HDR
        boolean willStreamHdr = false;
        if (prefConfig.enableHdr) {
            // Start our HDR checklist
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                Display display = getWindowManager().getDefaultDisplay();
                Display.HdrCapabilities hdrCaps = display.getHdrCapabilities();

                // We must now ensure our display is compatible with HDR10
                if (hdrCaps != null) {
                    // getHdrCapabilities() returns null on Lenovo Lenovo Mirage Solo (vega), Android 8.0
                    for (int hdrType : hdrCaps.getSupportedHdrTypes()) {
                        if (hdrType == Display.HdrCapabilities.HDR_TYPE_HDR10) {
                            willStreamHdr = true;
                            break;
                        }
                    }
                }

                if (!willStreamHdr) {
                    // Nope, no HDR for us :(
                    Toast.makeText(this, "Display does not support HDR10", Toast.LENGTH_LONG).show();
                }
            }
            else {
                Toast.makeText(this, "HDR requires Android 7.0 or later", Toast.LENGTH_LONG).show();
            }
        }

        // Check if the user has enabled performance stats overlay
        if (prefConfig.enablePerfOverlay) {
            performanceOverlayView.setVisibility(View.VISIBLE);
        }

        decoderRenderer = new MediaCodecDecoderRenderer(
                this,
                prefConfig,
                new CrashListener() {
                    @Override
                    public void notifyCrash(Exception e) {
                        // The MediaCodec instance is going down due to a crash
                        // let's tell the user something when they open the app again

                        // We must use commit because the app will crash when we return from this function
                        tombstonePrefs.edit().putInt("CrashCount", tombstonePrefs.getInt("CrashCount", 0) + 1).commit();
                        reportedCrash = true;
                    }
                },
                tombstonePrefs.getInt("CrashCount", 0),
                connMgr.isActiveNetworkMetered(),
                willStreamHdr,
                glPrefs.glRenderer,
                this);
        decoderRenderer.setUseVsyncLock(isUsingUsbTransport);

        // Don't stream HDR if the decoder can't support it
        if (willStreamHdr && !decoderRenderer.isHevcMain10Hdr10Supported() && !decoderRenderer.isAv1Main10Supported()) {
            willStreamHdr = false;
            Toast.makeText(this, "Decoder does not support HDR10 profile", Toast.LENGTH_LONG).show();
        }

        // Display a message to the user if HEVC was forced on but we still didn't find a decoder
        if (prefConfig.videoFormat == PreferenceConfiguration.FormatOption.FORCE_HEVC && !decoderRenderer.isHevcSupported()) {
            Toast.makeText(this, "No HEVC decoder found", Toast.LENGTH_LONG).show();
        }

        // Display a message to the user if AV1 was forced on but we still didn't find a decoder
        if (prefConfig.videoFormat == PreferenceConfiguration.FormatOption.FORCE_AV1 && !decoderRenderer.isAv1Supported()) {
            Toast.makeText(this, "No AV1 decoder found", Toast.LENGTH_LONG).show();
        }

        // H.264 is always supported
        int supportedVideoFormats = MoonBridge.VIDEO_FORMAT_H264;
        if (decoderRenderer.isHevcSupported()) {
            supportedVideoFormats |= MoonBridge.VIDEO_FORMAT_H265;
            if (willStreamHdr && decoderRenderer.isHevcMain10Hdr10Supported()) {
                supportedVideoFormats |= MoonBridge.VIDEO_FORMAT_H265_MAIN10;
            }
        }
        if (decoderRenderer.isAv1Supported()) {
            supportedVideoFormats |= MoonBridge.VIDEO_FORMAT_AV1_MAIN8;
            if (willStreamHdr && decoderRenderer.isAv1Main10Supported()) {
                supportedVideoFormats |= MoonBridge.VIDEO_FORMAT_AV1_MAIN10;
            }
        }

        int gamepadMask = ControllerHandler.getAttachedControllerMask(this);
        if (!prefConfig.multiController) {
            // Always set gamepad 1 present for when multi-controller is
            // disabled for games that don't properly support detection
            // of gamepads removed and replugged at runtime.
            gamepadMask = 1;
        }
        if (prefConfig.onscreenController) {
            // If we're using OSC, always set at least gamepad 1.
            gamepadMask |= 1;
        }

        // Set to the optimal mode for streaming
        float displayRefreshRate = prepareDisplayForRendering();
        LimeLog.info("Display refresh rate: "+displayRefreshRate);

        // If the user requested frame pacing using a capped FPS, we will need to change our
        // desired FPS setting here in accordance with the active display refresh rate.
        int roundedRefreshRate = Math.round(displayRefreshRate);
        int chosenFrameRate = prefConfig.fps;
        if (prefConfig.framePacing == PreferenceConfiguration.FRAME_PACING_CAP_FPS) {
            if (prefConfig.fps >= roundedRefreshRate) {
                if (prefConfig.fps > roundedRefreshRate + 3) {
                    // Use frame drops when rendering above the screen frame rate
                    prefConfig.framePacing = PreferenceConfiguration.FRAME_PACING_BALANCED;
                    LimeLog.info("Using drop mode for FPS > Hz");
                } else if (roundedRefreshRate <= 49) {
                    // Let's avoid clearly bogus refresh rates and fall back to legacy rendering
                    prefConfig.framePacing = PreferenceConfiguration.FRAME_PACING_BALANCED;
                    LimeLog.info("Bogus refresh rate: " + roundedRefreshRate);
                }
                else {
                    chosenFrameRate = roundedRefreshRate - 1;
                    LimeLog.info("Adjusting FPS target for screen to " + chosenFrameRate);
                }
            }
        }

        StreamConfiguration config = new StreamConfiguration.Builder()
                .setResolution(prefConfig.width, prefConfig.height)
                .setLaunchRefreshRate(prefConfig.fps)
                .setRefreshRate(chosenFrameRate)
                .setApp(app)
                .setBitrate(prefConfig.bitrate)
                .setEnableSops(prefConfig.enableSops)
                .enableLocalAudioPlayback(prefConfig.playHostAudio)
                .setMaxPacketSize(1392)
                .setRemoteConfiguration(StreamConfiguration.STREAM_CFG_AUTO) // NvConnection will perform LAN and VPN detection
                .setHevcBitratePercentageMultiplier(75)
                .setAv1BitratePercentageMultiplier(75)
                .setSupportedVideoFormats(supportedVideoFormats)
                .setAttachedGamepadMask(gamepadMask)
                .setClientRefreshRateX100((int)(displayRefreshRate * 100))
                .setAudioConfiguration(prefConfig.audioConfiguration)
                .setAudioEncryption(true)
                .setColorSpace(decoderRenderer.getPreferredColorSpace())
                .setColorRange(decoderRenderer.getPreferredColorRange())
                .setPersistGamepadsAfterDisconnect(!prefConfig.multiController)
                .build();

        // Save immutable connection config for silent in-place USB <-> Wi-Fi hot-swaps
        currentStreamConfig = config;
        currentServerCert = serverCert;
        currentWillStreamHdr = willStreamHdr;
        currentGlRenderer = glPrefs.glRenderer;
        currentConnMgr = connMgr;
        currentTombstonePrefs = tombstonePrefs;

        // Initialize the connection
        conn = new NvConnection(getApplicationContext(),
                new ComputerDetails.AddressTuple(host, port),
                httpsPort, uniqueId, config,
                PlatformBinding.getCryptoProvider(this), serverCert);
        controllerHandler = new ControllerHandler(this, conn, this, prefConfig);
        keyboardTranslator = new KeyboardTranslator();

        InputManager inputManager = (InputManager) getSystemService(Context.INPUT_SERVICE);
        inputManager.registerInputDeviceListener(keyboardTranslator, null);
        inputManager.registerInputDeviceListener(keyboardDisconnectGuard, stuckKeyHandler);

        // Initialize touch contexts
        for (int i = 0; i < touchContextMap.length; i++) {
            if (!prefConfig.touchscreenTrackpad) {
                touchContextMap[i] = new AbsoluteTouchContext(conn, i, streamView);
            }
            else {
                touchContextMap[i] = new RelativeTouchContext(conn, i,
                        REFERENCE_HORIZ_RES, REFERENCE_VERT_RES,
                        streamView, prefConfig);
            }
        }

        // Use sustained performance mode on N+ to ensure consistent
        // CPU availability
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            getWindow().setSustainedPerformanceMode(true);
        }

        if (prefConfig.onscreenController) {
            // create virtual onscreen controller
            virtualController = new VirtualController(controllerHandler,
                    (FrameLayout)streamView.getParent(),
                    this);
            virtualController.refreshLayout();
            virtualController.show();
        }

        if (prefConfig.usbDriver) {
            // Start the USB driver
            bindService(new Intent(this, UsbDriverService.class),
                    usbDriverServiceConnection, Service.BIND_AUTO_CREATE);
        }

        if (!decoderRenderer.isAvcSupported()) {
            if (spinner != null) {
                spinner.dismiss();
                spinner = null;
            }

            // If we can't find an AVC decoder, we can't proceed
            Dialog.displayDialog(this, getResources().getString(R.string.conn_error_title),
                    "This device or ROM doesn't support hardware accelerated H.264 playback.", true);
            return;
        }

        // The connection will be started when the surface gets created
        streamView.getHolder().addCallback(this);

        // Attach Moonlight Hub's dedicated DEVICE HWC hardware cursor plane (authentic Win10 Aero cursors)
        HardwareCursorOverlay.attach(this, streamView, host);

        // Register silent transport switch & fast USB-unplug failover listeners
        registerTransportMonitors();
    }

    private void registerTransportMonitors() {
        if (transportReceiversRegistered) return;
        IntentFilter switchFilter = new IntentFilter(ACTION_SWITCH_HOST);
        IntentFilter usbFilter = new IntentFilter(ACTION_USB_STATE);
        IntentFilter screenOffFilter = new IntentFilter(Intent.ACTION_SCREEN_OFF);
        if (Build.VERSION.SDK_INT >= 33) {
            registerReceiver(switchHostReceiver, switchFilter, Context.RECEIVER_EXPORTED);
            registerReceiver(usbStateReceiver, usbFilter, Context.RECEIVER_EXPORTED);
            registerReceiver(screenOffReceiver, screenOffFilter, Context.RECEIVER_EXPORTED);
        } else {
            registerReceiver(switchHostReceiver, switchFilter);
            registerReceiver(usbStateReceiver, usbFilter);
            registerReceiver(screenOffReceiver, screenOffFilter);
        }
        transportReceiversRegistered = true;

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP && currentConnMgr != null) {
            try {
                usbNetworkCallback = new ConnectivityManager.NetworkCallback() {
                    @Override
                    public void onLost(Network network) {
                        if (!isUsingUsbTransport || hotSwapInProgress) return;
                        transportHandler.removeCallbacks(usbUnplugConfirmRunnable);
                        transportHandler.post(usbUnplugConfirmRunnable);
                    }
                };
                NetworkRequest req = new NetworkRequest.Builder()
                        .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
                        .build();
                currentConnMgr.registerNetworkCallback(req, usbNetworkCallback);
            } catch (Throwable t) {
                Log.w(TRANSPORT_TAG, "USB NetworkCallback registration skipped: " + t.getMessage());
            }
        }
    }

    private void unregisterTransportMonitors() {
        transportHandler.removeCallbacks(usbUnplugConfirmRunnable);
        if (transportReceiversRegistered) {
            transportReceiversRegistered = false;
            try { unregisterReceiver(switchHostReceiver); } catch (Throwable ignored) {}
            try { unregisterReceiver(usbStateReceiver); } catch (Throwable ignored) {}
            try { unregisterReceiver(screenOffReceiver); } catch (Throwable ignored) {}
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP && currentConnMgr != null && usbNetworkCallback != null) {
            try { currentConnMgr.unregisterNetworkCallback(usbNetworkCallback); } catch (Throwable ignored) {}
            usbNetworkCallback = null;
        }
    }

    private NvConnectionListener createGenListener(final long gen, final String attemptHost,
                                                   final boolean attemptIsUsb, final boolean isFailover) {
        return new NvConnectionListener() {
            private boolean isStale() {
                return gen != activeConnGeneration;
            }

            @Override
            public void stageStarting(String stage) {
                if (isStale() || silentHotSwapping) return;
                Game.this.stageStarting(stage);
            }

            @Override
            public void stageComplete(String stage) {
                if (isStale() || silentHotSwapping) return;
                Game.this.stageComplete(stage);
            }

            @Override
            public void stageFailed(String stage, int portFlags, int errorCode) {
                if (isStale()) return;
                if (silentHotSwapping) {
                    handleHotSwapFailure(gen, attemptHost, attemptIsUsb, isFailover, stage, portFlags, errorCode, false);
                    return;
                }
                if (isUsingUsbTransport && !failoverAttempted) {
                    String fb = UsbFailoverHelper.getFallbackWifiHost(Game.this);
                    if (fb != null && !fb.equals(currentHostIp)) {
                        Log.i(TRANSPORT_TAG, "USB stageFailed(" + stage + "," + errorCode + ") -> silent failover to " + fb);
                        hotSwapTransport(fb, false, true);
                        return;
                    }
                }
                Game.this.stageFailed(stage, portFlags, errorCode);
            }

            @Override
            public void connectionStarted() {
                if (isStale()) return;
                final boolean wasHotSwap;
                synchronized (Game.this) {
                    if (gen != activeConnGeneration) return;
                    wasHotSwap = silentHotSwapping;
                    silentHotSwapping = false;
                    hotSwapInProgress = false;
                    currentHostIp = attemptHost;
                    isUsingUsbTransport = attemptIsUsb;
                    failoverAttempted = isFailover;
                }
                if (attemptIsUsb) {
                    UsbFailoverHelper.saveLastUsbHost(Game.this, attemptHost);
                } else if (UsbFailoverHelper.isPrivateIpv4(attemptHost)) {
                    UsbFailoverHelper.saveFallbackWifiHost(Game.this, attemptHost);
                }
                Log.i(TRANSPORT_TAG, "Connection active host=" + attemptHost + " usb=" + attemptIsUsb + " failover=" + isFailover);
                showTransportModeHud(attemptIsUsb, false, wasHotSwap);
                Game.this.connectionStarted();
            }

            @Override
            public void connectionTerminated(int errorCode) {
                if (isStale()) return;
                if (silentHotSwapping) {
                    handleHotSwapFailure(gen, attemptHost, attemptIsUsb, isFailover, "connection", 0, errorCode, true);
                    return;
                }
                if (isUsingUsbTransport && !failoverAttempted) {
                    String fb = UsbFailoverHelper.getFallbackWifiHost(Game.this);
                    if (fb != null && !fb.equals(currentHostIp)) {
                        Log.i(TRANSPORT_TAG, "USB connectionTerminated(" + errorCode + ") -> silent failover to " + fb);
                        hotSwapTransport(fb, false, true);
                        return;
                    }
                }
                Game.this.connectionTerminated(errorCode);
            }

            @Override
            public void connectionStatusUpdate(int connectionStatus) {
                if (isStale() || silentHotSwapping) return;
                Game.this.connectionStatusUpdate(connectionStatus);
            }

            @Override
            public void displayMessage(String message) {
                if (isStale() || silentHotSwapping) return;
                Game.this.displayMessage(message);
            }

            @Override
            public void displayTransientMessage(String message) {
                if (isStale() || silentHotSwapping) return;
                Game.this.displayTransientMessage(message);
            }

            @Override
            public void rumble(short controllerNumber, short lowFreqMotor, short highFreqMotor) {
                if (isStale()) return;
                Game.this.rumble(controllerNumber, lowFreqMotor, highFreqMotor);
            }

            @Override
            public void rumbleTriggers(short controllerNumber, short leftTrigger, short rightTrigger) {
                if (isStale()) return;
                Game.this.rumbleTriggers(controllerNumber, leftTrigger, rightTrigger);
            }

            @Override
            public void setHdrMode(boolean enabled, byte[] hdrMetadata) {
                if (isStale()) return;
                Game.this.setHdrMode(enabled, hdrMetadata);
            }

            @Override
            public void setMotionEventState(short controllerNumber, byte motionType, short reportRateHz) {
                if (isStale()) return;
                Game.this.setMotionEventState(controllerNumber, motionType, reportRateHz);
            }

            @Override
            public void setControllerLED(short controllerNumber, byte r, byte g, byte b) {
                if (isStale()) return;
                Game.this.setControllerLED(controllerNumber, r, g, b);
            }
        };
    }

    private void handleHotSwapFailure(long gen, String failedHost, boolean failedIsUsb,
                                      boolean wasFailover, String stage, int portFlags, int errorCode,
                                      boolean isTerminated) {
        synchronized (this) {
            if (gen != activeConnGeneration) return;
            hotSwapInProgress = false;
        }
        Log.w(TRANSPORT_TAG, "Silent hot-swap failed host=" + failedHost + " usb=" + failedIsUsb
                + " stage=" + stage + " err=" + errorCode);
        if (failedIsUsb && !wasFailover) {
            String fb = UsbFailoverHelper.getFallbackWifiHost(this);
            if (fb != null && !fb.equals(failedHost)) {
                Log.i(TRANSPORT_TAG, "USB hot-swap failed -> silently falling back to Wi-Fi " + fb);
                hotSwapTransport(fb, false, true);
                return;
            }
        }
        silentHotSwapping = false;
        hideTransportModeHudImmediate();
        if (isTerminated) {
            Game.this.connectionTerminated(errorCode);
        } else {
            Game.this.stageFailed(stage, portFlags, errorCode);
        }
    }

    private void showTransportModeHud(final boolean isUsb, final boolean switching, final boolean isSwitchResult) {
        Runnable r = () -> {
            if (transportModeOverlay == null || transportModeText == null) return;
            if (isFinishing() || (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR1 && isDestroyed())) return;
            if (isHidingOverlays) return;

            transportHandler.removeCallbacks(transportModeHideRunnable);
            transportModeOverlay.animate().cancel();

            final int dotColor;
            final int strokeColor;
            final String label;
            final long autoHideMs;
            if (switching) {
                dotColor = Color.parseColor("#F59E0B");
                strokeColor = Color.parseColor("#99F59E0B");
                label = isUsb ? "正在切换至 USB 模式…" : "正在切换至 Wi-Fi 模式…";
                autoHideMs = TRANSPORT_HUD_SWITCH_TIMEOUT_MS;
            } else if (isUsb) {
                dotColor = Color.parseColor("#22C55E");
                strokeColor = Color.parseColor("#9922C55E");
                label = isSwitchResult ? "已切换至 USB 模式" : "USB 模式";
                autoHideMs = TRANSPORT_HUD_HOLD_MS;
            } else {
                dotColor = Color.parseColor("#38BDF8");
                strokeColor = Color.parseColor("#9938BDF8");
                label = isSwitchResult ? "已切换至 Wi-Fi 模式" : "Wi-Fi 模式";
                autoHideMs = TRANSPORT_HUD_HOLD_MS;
            }

            if (transportModeDotDrawable != null) {
                transportModeDotDrawable.setColor(dotColor);
            }
            if (transportModeBgDrawable != null) {
                transportModeBgDrawable.setStroke(transportModeStrokePx, strokeColor);
            }
            transportModeText.setText(label);
            transportModeOverlay.bringToFront();

            if (transportModeOverlay.getVisibility() != View.VISIBLE) {
                transportModeOverlay.setAlpha(0f);
                transportModeOverlay.setVisibility(View.VISIBLE);
                transportModeOverlay.animate()
                        .alpha(1f)
                        .setDuration(TRANSPORT_HUD_FADE_IN_MS)
                        .start();
            } else {
                transportModeOverlay.setAlpha(1f);
            }

            Log.i(TRANSPORT_TAG, "Mode HUD: " + label);
            transportHandler.postDelayed(transportModeHideRunnable, autoHideMs);
        };
        if (Looper.myLooper() == Looper.getMainLooper()) {
            r.run();
        } else {
            runOnUiThread(r);
        }
    }

    private void hideTransportModeHudImmediate() {
        Runnable r = () -> {
            transportHandler.removeCallbacks(transportModeHideRunnable);
            if (transportModeOverlay != null) {
                transportModeOverlay.animate().cancel();
                transportModeOverlay.setAlpha(0f);
                transportModeOverlay.setVisibility(View.GONE);
            }
        };
        if (Looper.myLooper() == Looper.getMainLooper()) {
            r.run();
        } else {
            runOnUiThread(r);
        }
    }

    /**
     * Silently hot-swaps NvConnection + MediaCodecDecoderRenderer in-place on the existing
     * SurfaceView without finishing Game, showing SpinnerDialog, popping Toasts, or hiding
     * the hardware cursor plane.
     */
    private synchronized void hotSwapTransport(final String newHostIp, final boolean targetIsUsb, final boolean isFailover) {
        if (newHostIp == null || !UsbFailoverHelper.isPrivateIpv4(newHostIp)) return;
        if (isFinishing() || (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR1 && isDestroyed())) return;
        if (!surfaceCreated || currentStreamConfig == null) return;
        final String targetHost = newHostIp.trim();
        if (hotSwapInProgress) {
            Log.i(TRANSPORT_TAG, "Ignoring hot-swap while another swap is in progress -> " + targetHost);
            return;
        }
        if (targetHost.equals(currentHostIp) && !isFailover && connected) {
            return;
        }

        transportHandler.removeCallbacks(usbUnplugConfirmRunnable);
        hotSwapInProgress = true;
        silentHotSwapping = true;
        final long gen = ++activeConnGeneration;
        final String prevHost = currentHostIp;
        final NvConnection oldConn = conn;
        final long tStartMs = SystemClock.elapsedRealtime();

        Log.i(TRANSPORT_TAG, "hotSwapTransport start gen=" + gen + " " + prevHost + " -> " + targetHost
                + " targetUsb=" + targetIsUsb + " failover=" + isFailover);
        showTransportModeHud(targetIsUsb, true, false);

        // Switch hardware cursor immediately so cursor glides with zero disappearance
        HardwareCursorOverlay.switchActivePeerHost(targetHost);

        Thread swapThread = new Thread(() -> {
            try {
                // MoonBridge is a C singleton: old stopConnection must complete before startConnection.
                // Generation token ensures any callback from oldConn is silently ignored.
                if (oldConn != null) {
                    long tStop0 = SystemClock.elapsedRealtime();
                    oldConn.stop();
                    Log.i(TRANSPORT_TAG, "oldConn.stop() finished in " + (SystemClock.elapsedRealtime() - tStop0) + "ms");
                }
            } catch (Throwable t) {
                Log.w(TRANSPORT_TAG, "oldConn.stop() error: " + t.getMessage());
            }

            if (gen != activeConnGeneration || isFinishing()
                    || (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR1 && isDestroyed())) {
                synchronized (Game.this) {
                    if (gen == activeConnGeneration) {
                        hotSwapInProgress = false;
                        silentHotSwapping = false;
                    }
                }
                return;
            }

            final MediaCodecDecoderRenderer newDecoder = new MediaCodecDecoderRenderer(
                    Game.this,
                    prefConfig,
                    new CrashListener() {
                        @Override
                        public void notifyCrash(Exception e) {
                            if (currentTombstonePrefs != null) {
                                currentTombstonePrefs.edit().putInt("CrashCount",
                                        currentTombstonePrefs.getInt("CrashCount", 0) + 1).commit();
                            }
                            reportedCrash = true;
                        }
                    },
                    currentTombstonePrefs != null ? currentTombstonePrefs.getInt("CrashCount", 0) : 0,
                    currentConnMgr != null && currentConnMgr.isActiveNetworkMetered(),
                    currentWillStreamHdr,
                    currentGlRenderer,
                    Game.this);
            newDecoder.setUseVsyncLock(targetIsUsb);
            newDecoder.setRenderTarget(streamView.getHolder());

            final NvConnection newConn = new NvConnection(
                    getApplicationContext(),
                    new ComputerDetails.AddressTuple(targetHost, currentPort),
                    currentHttpsPort,
                    currentUniqueId,
                    currentStreamConfig,
                    PlatformBinding.getCryptoProvider(Game.this),
                    currentServerCert);

            runOnUiThread(() -> {
                if (gen != activeConnGeneration || isFinishing()
                        || (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR1 && isDestroyed())) {
                    return;
                }
                conn = newConn;
                decoderRenderer = newDecoder;
                currentHostIp = targetHost;
                isUsingUsbTransport = targetIsUsb;
                failoverAttempted = isFailover;
                displayedFailureDialog = false;
                connecting = true;
                connected = false;
                if (controllerHandler != null) {
                    controllerHandler.destroy();
                }
                controllerHandler = new ControllerHandler(Game.this, newConn, Game.this, prefConfig);
                for (int i = 0; i < touchContextMap.length; i++) {
                    if (!prefConfig.touchscreenTrackpad) {
                        touchContextMap[i] = new AbsoluteTouchContext(newConn, i, streamView);
                    } else {
                        touchContextMap[i] = new RelativeTouchContext(newConn, i,
                                REFERENCE_HORIZ_RES, REFERENCE_VERT_RES,
                                streamView, prefConfig);
                    }
                }
            });

            Log.i(TRANSPORT_TAG, "Starting newConn -> " + targetHost + " (elapsed="
                    + (SystemClock.elapsedRealtime() - tStartMs) + "ms)");
            newConn.start(
                    new AndroidAudioRenderer(Game.this, prefConfig.enableAudioFx),
                    newDecoder,
                    createGenListener(gen, targetHost, targetIsUsb, isFailover));
        }, "MHubTransport-Swap");
        swapThread.setDaemon(true);
        swapThread.start();
    }

    private void setPreferredOrientationForCurrentDisplay() {
        // Moonlight Hub True Landscape mode: keep Android in landscape even for 1200x2000 pre-rotated stream
        // (MediaFormat KEY_ROTATION=270 cancels Display ROT_90 so HWC still runs at Transform=0 with zero rotator!)
        if (prefConfig.width == 1200 && prefConfig.height == 2000) {
            setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE);
            return;
        }

        Display display = getWindowManager().getDefaultDisplay();

        // For semi-square displays, we use more complex logic to determine which orientation to use (if any)
        if (PreferenceConfiguration.isSquarishScreen(display)) {
            int desiredOrientation = Configuration.ORIENTATION_UNDEFINED;

            // OSC doesn't properly support portrait displays, so don't use it in portrait mode by default
            if (prefConfig.onscreenController) {
                desiredOrientation = Configuration.ORIENTATION_LANDSCAPE;
            }

            // For native resolution, we will lock the orientation to the one that matches the specified resolution
            if (PreferenceConfiguration.isNativeResolution(prefConfig.width, prefConfig.height)) {
                if (prefConfig.width > prefConfig.height) {
                    desiredOrientation = Configuration.ORIENTATION_LANDSCAPE;
                }
                else {
                    desiredOrientation = Configuration.ORIENTATION_PORTRAIT;
                }
            }

            if (desiredOrientation == Configuration.ORIENTATION_LANDSCAPE) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR2) {
                    setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_USER_LANDSCAPE);
                }
                else {
                    setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE);
                }
            }
            else if (desiredOrientation == Configuration.ORIENTATION_PORTRAIT) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR2) {
                    setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_USER_PORTRAIT);
                }
                else {
                    setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT);
                }
            }
            else {
                // If we don't have a reason to lock to portrait or landscape, allow any orientation
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR2) {
                    setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_FULL_USER);
                }
                else {
                    setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_FULL_SENSOR);
                }
            }
        }
        else {
            // For regular displays, we always request landscape
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR2) {
                setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_USER_LANDSCAPE);
            }
            else {
                setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE);
            }
        }
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);

        // Set requested orientation for possible new screen size
        setPreferredOrientationForCurrentDisplay();

        if (virtualController != null) {
            // Refresh layout of OSC for possible new screen size
            virtualController.refreshLayout();
        }

        // Hide on-screen overlays in PiP mode
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            if (isInPictureInPictureMode()) {
                isHidingOverlays = true;

                if (virtualController != null) {
                    virtualController.hide();
                }

                performanceOverlayView.setVisibility(View.GONE);
                notificationOverlayView.setVisibility(View.GONE);
                hideTransportModeHudImmediate();

                // Disable sensors while in PiP mode
                controllerHandler.disableSensors();

                // Update GameManager state to indicate we're in PiP (still gaming, but interruptible)
                UiHelper.notifyStreamEnteringPiP(this);
            }
            else {
                isHidingOverlays = false;

                // Restore overlays to previous state when leaving PiP

                if (virtualController != null) {
                    virtualController.show();
                }

                if (prefConfig.enablePerfOverlay) {
                    performanceOverlayView.setVisibility(View.VISIBLE);
                }

                notificationOverlayView.setVisibility(requestedNotificationOverlayVisibility);

                // Enable sensors again after exiting PiP
                controllerHandler.enableSensors();

                // Update GameManager state to indicate we're out of PiP (gaming, non-interruptible)
                UiHelper.notifyStreamExitingPiP(this);
            }
        }
    }

    @TargetApi(Build.VERSION_CODES.O)
    private PictureInPictureParams getPictureInPictureParams(boolean autoEnter) {
        PictureInPictureParams.Builder builder =
                new PictureInPictureParams.Builder()
                        .setAspectRatio(new Rational(prefConfig.width, prefConfig.height))
                        .setSourceRectHint(new Rect(
                                streamView.getLeft(), streamView.getTop(),
                                streamView.getRight(), streamView.getBottom()));

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            builder.setAutoEnterEnabled(autoEnter);
            builder.setSeamlessResizeEnabled(true);
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (appName != null) {
                builder.setTitle(appName);
                if (pcName != null) {
                    builder.setSubtitle(pcName);
                }
            }
            else if (pcName != null) {
                builder.setTitle(pcName);
            }
        }

        return builder.build();
    }

    private void updatePipAutoEnter() {
        if (!prefConfig.enablePip) {
            return;
        }

        boolean autoEnter = connected && suppressPipRefCount == 0;

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            setPictureInPictureParams(getPictureInPictureParams(autoEnter));
        }
        else {
            autoEnterPip = autoEnter;
        }
    }

    public void setMetaKeyCaptureState(boolean enabled) {
        // Capture both Samsung Meta/Alt-Tab shortcuts AND system keys (Home, Recents, BT Recents,
        // PrintScreen, S-Finder, Bixby) so tablet shortcuts never steal focus from Moonlight.
        try {
            Class<?> semWindowManager = Class.forName("com.samsung.android.view.SemWindowManager");
            Method getInstanceMethod = semWindowManager.getMethod("getInstance");
            Object manager = getInstanceMethod.invoke(null);

            if (manager != null) {
                ComponentName component = this.getComponentName();
                Method requestMetaKeyEventMethod = semWindowManager.getDeclaredMethod(
                        "requestMetaKeyEvent", ComponentName.class, boolean.class);
                requestMetaKeyEventMethod.invoke(manager, component, enabled);

                try {
                    Method requestSystemKeyEventMethod = semWindowManager.getDeclaredMethod(
                            "requestSystemKeyEvent", int.class, ComponentName.class, boolean.class);
                    for (int sysKey : SAMSUNG_CAPTURED_SYSTEM_KEYS) {
                        try {
                            requestSystemKeyEventMethod.invoke(manager, sysKey, component, enabled);
                        } catch (Exception inner) {
                            LimeLog.warning("requestSystemKeyEvent(" + sysKey + ", " + enabled + ") failed: " + inner);
                        }
                    }
                } catch (NoSuchMethodException ignored) {
                }
            }
            else {
                LimeLog.warning("SemWindowManager.getInstance() returned null");
            }
        } catch (ClassNotFoundException e) {
            e.printStackTrace();
        } catch (NoSuchMethodException e) {
            e.printStackTrace();
        } catch (InvocationTargetException e) {
            e.printStackTrace();
        } catch (IllegalAccessException e) {
            e.printStackTrace();
        }
    }

    @Override
    public void onUserLeaveHint() {
        super.onUserLeaveHint();

        // PiP is only supported on Oreo and later, and we don't need to manually enter PiP on
        // Android S and later. On Android R, we will use onPictureInPictureRequested() instead.
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
            if (autoEnterPip) {
                try {
                    // This has thrown all sorts of weird exceptions on Samsung devices
                    // running Oreo. Just eat them and close gracefully on leave, rather
                    // than crashing.
                    enterPictureInPictureMode(getPictureInPictureParams(false));
                } catch (Exception e) {
                    e.printStackTrace();
                }
            }
        }
    }

    @Override
    @TargetApi(Build.VERSION_CODES.R)
    public boolean onPictureInPictureRequested() {
        // Enter PiP when requested unless we're on Android 12 which supports auto-enter.
        if (autoEnterPip && Build.VERSION.SDK_INT < Build.VERSION_CODES.S) {
            enterPictureInPictureMode(getPictureInPictureParams(false));
        }
        return true;
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);

        if (!hasFocus) {
            // Release any held keys on the host immediately when focus is lost so
            // Bluetooth disconnects or system overlays can never leave keys stuck.
            releaseAllPressedHostKeys("focus-lost");
        } else if (grabbedInput) {
            // Re-assert Samsung shortcut/meta capture whenever Game regains window focus.
            setMetaKeyCaptureState(true);
        }

        // We can't guarantee the state of modifiers keys which may have
        // lifted while focus was not on us. Clear the modifier state.
        this.modifierFlags = 0;

        // With Android native pointer capture, capture is lost when focus is lost,
        // so it must be requested again when focus is regained.
        inputCaptureProvider.onWindowFocusChanged(hasFocus);
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (grabbedInput) {
            setMetaKeyCaptureState(true);
        }
    }

    private boolean isRefreshRateEqualMatch(float refreshRate) {
        return refreshRate >= prefConfig.fps &&
                refreshRate <= prefConfig.fps + 3;
    }

    private boolean isRefreshRateGoodMatch(float refreshRate) {
        return refreshRate >= prefConfig.fps &&
                Math.round(refreshRate) % prefConfig.fps <= 3;
    }

    private boolean shouldIgnoreInsetsForResolution(int width, int height) {
        // Never ignore insets for non-native resolutions
        if (!PreferenceConfiguration.isNativeResolution(width, height)) {
            return false;
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            Display display = getWindowManager().getDefaultDisplay();
            for (Display.Mode candidate : display.getSupportedModes()) {
                // Ignore insets if this is an exact match for the display resolution
                if ((width == candidate.getPhysicalWidth() && height == candidate.getPhysicalHeight()) ||
                        (height == candidate.getPhysicalWidth() && width == candidate.getPhysicalHeight())) {
                    return true;
                }
            }
        }

        return false;
    }

    private boolean mayReduceRefreshRate() {
        return prefConfig.framePacing == PreferenceConfiguration.FRAME_PACING_CAP_FPS ||
                prefConfig.framePacing == PreferenceConfiguration.FRAME_PACING_MAX_SMOOTHNESS ||
                (prefConfig.framePacing == PreferenceConfiguration.FRAME_PACING_BALANCED && prefConfig.reduceRefreshRate);
    }

    private float prepareDisplayForRendering() {
        Display display = getWindowManager().getDefaultDisplay();
        WindowManager.LayoutParams windowLayoutParams = getWindow().getAttributes();
        float displayRefreshRate;

        // On M, we can explicitly set the optimal display mode
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            Display.Mode bestMode = display.getMode();
            boolean isNativeResolutionStream = PreferenceConfiguration.isNativeResolution(prefConfig.width, prefConfig.height);
            boolean refreshRateIsGood = isRefreshRateGoodMatch(bestMode.getRefreshRate());
            boolean refreshRateIsEqual = isRefreshRateEqualMatch(bestMode.getRefreshRate());

            LimeLog.info("Current display mode: "+bestMode.getPhysicalWidth()+"x"+
                    bestMode.getPhysicalHeight()+"x"+bestMode.getRefreshRate());

            for (Display.Mode candidate : display.getSupportedModes()) {
                boolean refreshRateReduced = candidate.getRefreshRate() < bestMode.getRefreshRate();
                boolean resolutionReduced = candidate.getPhysicalWidth() < bestMode.getPhysicalWidth() ||
                        candidate.getPhysicalHeight() < bestMode.getPhysicalHeight();
                boolean resolutionFitsStream = candidate.getPhysicalWidth() >= prefConfig.width &&
                        candidate.getPhysicalHeight() >= prefConfig.height;

                LimeLog.info("Examining display mode: "+candidate.getPhysicalWidth()+"x"+
                        candidate.getPhysicalHeight()+"x"+candidate.getRefreshRate());

                if (candidate.getPhysicalWidth() > 4096 && prefConfig.width <= 4096) {
                    // Avoid resolutions options above 4K to be safe
                    continue;
                }

                // On non-4K streams, we force the resolution to never change unless it's above
                // 60 FPS, which may require a resolution reduction due to HDMI bandwidth limitations,
                // or it's a native resolution stream.
                if (prefConfig.width < 3840 && prefConfig.fps <= 60 && !isNativeResolutionStream) {
                    if (display.getMode().getPhysicalWidth() != candidate.getPhysicalWidth() ||
                            display.getMode().getPhysicalHeight() != candidate.getPhysicalHeight()) {
                        continue;
                    }
                }

                // Make sure the resolution doesn't regress unless if it's over 60 FPS
                // where we may need to reduce resolution to achieve the desired refresh rate.
                if (resolutionReduced && !(prefConfig.fps > 60 && resolutionFitsStream)) {
                    continue;
                }

                if (mayReduceRefreshRate() && refreshRateIsEqual && !isRefreshRateEqualMatch(candidate.getRefreshRate())) {
                    // If we had an equal refresh rate and this one is not, skip it. In min latency
                    // mode, we want to always prefer the highest frame rate even though it may cause
                    // microstuttering.
                    continue;
                }
                else if (refreshRateIsGood) {
                    // We've already got a good match, so if this one isn't also good, it's not
                    // worth considering at all.
                    if (!isRefreshRateGoodMatch(candidate.getRefreshRate())) {
                        continue;
                    }

                    if (mayReduceRefreshRate()) {
                        // User asked for the lowest possible refresh rate, so don't raise it if we
                        // have a good match already
                        if (candidate.getRefreshRate() > bestMode.getRefreshRate()) {
                            continue;
                        }
                    }
                    else {
                        // User asked for the highest possible refresh rate, so don't reduce it if we
                        // have a good match already
                        if (refreshRateReduced) {
                            continue;
                        }
                    }
                }
                else if (!isRefreshRateGoodMatch(candidate.getRefreshRate())) {
                    // We didn't have a good match and this match isn't good either, so just don't
                    // reduce the refresh rate.
                    if (refreshRateReduced) {
                        continue;
                    }
                } else {
                    // We didn't have a good match and this match is good. Prefer this refresh rate
                    // even if it reduces the refresh rate. Lowering the refresh rate can be beneficial
                    // when streaming a 60 FPS stream on a 90 Hz device. We want to select 60 Hz to
                    // match the frame rate even if the active display mode is 90 Hz.
                }

                bestMode = candidate;
                refreshRateIsGood = isRefreshRateGoodMatch(candidate.getRefreshRate());
                refreshRateIsEqual = isRefreshRateEqualMatch(candidate.getRefreshRate());
            }

            LimeLog.info("Best display mode: "+bestMode.getPhysicalWidth()+"x"+
                    bestMode.getPhysicalHeight()+"x"+bestMode.getRefreshRate());

            // Only apply new window layout parameters if we've actually changed the display mode
            if (display.getMode().getModeId() != bestMode.getModeId()) {
                // If we only changed refresh rate and we're on an OS that supports Surface.setFrameRate()
                // use that instead of using preferredDisplayModeId to avoid the possibility of triggering
                // bugs that can cause the system to switch from 4K60 to 4K24 on Chromecast 4K.
                if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S ||
                        display.getMode().getPhysicalWidth() != bestMode.getPhysicalWidth() ||
                        display.getMode().getPhysicalHeight() != bestMode.getPhysicalHeight()) {
                    // Apply the display mode change
                    windowLayoutParams.preferredDisplayModeId = bestMode.getModeId();
                    getWindow().setAttributes(windowLayoutParams);
                }
                else {
                    LimeLog.info("Using setFrameRate() instead of preferredDisplayModeId due to matching resolution");
                }
            }
            else {
                LimeLog.info("Current display mode is already the best display mode");
            }

            displayRefreshRate = bestMode.getRefreshRate();
        }
        // On L, we can at least tell the OS that we want a refresh rate
        else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP) {
            float bestRefreshRate = display.getRefreshRate();
            for (float candidate : display.getSupportedRefreshRates()) {
                LimeLog.info("Examining refresh rate: "+candidate);

                if (candidate > bestRefreshRate) {
                    // Ensure the frame rate stays around 60 Hz for <= 60 FPS streams
                    if (prefConfig.fps <= 60) {
                        if (candidate >= 63) {
                            continue;
                        }
                    }

                    bestRefreshRate = candidate;
                }
            }

            LimeLog.info("Selected refresh rate: "+bestRefreshRate);
            windowLayoutParams.preferredRefreshRate = bestRefreshRate;
            displayRefreshRate = bestRefreshRate;

            // Apply the refresh rate change
            getWindow().setAttributes(windowLayoutParams);
        }
        else {
            // Otherwise, the active display refresh rate is just
            // whatever is currently in use.
            displayRefreshRate = display.getRefreshRate();
        }

        // From 4.4 to 5.1 we can't ask for a 4K display mode, so we'll
        // need to hint the OS to provide one.
        boolean aspectRatioMatch = false;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.KITKAT &&
                Build.VERSION.SDK_INT <= Build.VERSION_CODES.LOLLIPOP_MR1) {
            // On KitKat and later (where we can use the whole screen via immersive mode), we'll
            // calculate whether we need to scale by aspect ratio or not. If not, we'll use
            // setFixedSize so we can handle 4K properly. The only known devices that have
            // >= 4K screens have exactly 4K screens, so we'll be able to hit this good path
            // on these devices. On Marshmallow, we can start changing to 4K manually but no
            // 4K devices run 6.0 at the moment.
            Point screenSize = new Point(0, 0);
            display.getSize(screenSize);

            double screenAspectRatio = ((double)screenSize.y) / screenSize.x;
            double streamAspectRatio = ((double)prefConfig.height) / prefConfig.width;
            if (Math.abs(screenAspectRatio - streamAspectRatio) < 0.001) {
                LimeLog.info("Stream has compatible aspect ratio with output display");
                aspectRatioMatch = true;
            }
        }

        if (prefConfig.stretchVideo || aspectRatioMatch) {
            // Set the surface to the size of the video
            streamView.getHolder().setFixedSize(prefConfig.width, prefConfig.height);
        }
        else if (prefConfig.width == 1200 && prefConfig.height == 2000) {
            // Pre-rotated stream rendered upright in True Landscape (2000x1200)
            streamView.setDesiredAspectRatio((double)prefConfig.height / (double)prefConfig.width);
        }
        else {
            // Set the surface to scale based on the aspect ratio of the stream
            streamView.setDesiredAspectRatio((double)prefConfig.width / (double)prefConfig.height);
        }

        // Set the desired refresh rate that will get passed into setFrameRate() later
        desiredRefreshRate = displayRefreshRate;

        if (getPackageManager().hasSystemFeature(PackageManager.FEATURE_TELEVISION) ||
                getPackageManager().hasSystemFeature(PackageManager.FEATURE_LEANBACK)) {
            // TVs may take a few moments to switch refresh rates, and we can probably assume
            // it will be eventually activated.
            // TODO: Improve this
            return displayRefreshRate;
        }
        else {
            // Use the lower of the current refresh rate and the selected refresh rate.
            // The preferred refresh rate may not actually be applied (ex: Battery Saver mode).
            return Math.min(getWindowManager().getDefaultDisplay().getRefreshRate(), displayRefreshRate);
        }
    }

    @SuppressLint("InlinedApi")
    private final Runnable hideSystemUi = new Runnable() {
            @Override
            public void run() {
                // TODO: Do we want to use WindowInsetsController here on R+ instead of
                // SYSTEM_UI_FLAG_IMMERSIVE_STICKY? They seem to do the same thing as of S...

                // In multi-window mode on N+, we need to drop our layout flags or we'll
                // be drawing underneath the system UI.
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N && isInMultiWindowMode()) {
                    Game.this.getWindow().getDecorView().setSystemUiVisibility(
                            View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
                }
                // Use immersive mode on 4.4+ and WindowInsetsController on Android 11+
                else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.KITKAT) {
                    Game.this.getWindow().getDecorView().setSystemUiVisibility(
                            View.SYSTEM_UI_FLAG_LAYOUT_STABLE |
                            View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION |
                            View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN |
                            View.SYSTEM_UI_FLAG_HIDE_NAVIGATION |
                            View.SYSTEM_UI_FLAG_FULLSCREEN |
                            View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY);
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        WindowInsetsController controller = Game.this.getWindow().getInsetsController();
                        if (controller != null) {
                            controller.hide(WindowInsets.Type.statusBars() | WindowInsets.Type.navigationBars());
                            controller.setSystemBarsBehavior(
                                    WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                        }
                    }
                }
                else {
                    Game.this.getWindow().getDecorView().setSystemUiVisibility(
                            View.SYSTEM_UI_FLAG_FULLSCREEN |
                            View.SYSTEM_UI_FLAG_LOW_PROFILE);
                }
            }
    };

    private void hideSystemUi(int delay) {
        Handler h = getWindow().getDecorView().getHandler();
        if (h != null) {
            h.removeCallbacks(hideSystemUi);
            h.postDelayed(hideSystemUi, delay);
        }
    }

    @Override
    @TargetApi(Build.VERSION_CODES.N)
    public void onMultiWindowModeChanged(boolean isInMultiWindowMode) {
        super.onMultiWindowModeChanged(isInMultiWindowMode);

        // In multi-window, we don't want to use the full-screen layout
        // flag. It will cause us to collide with the system UI.
        // This function will also be called for PiP so we can cover
        // that case here too.
        if (isInMultiWindowMode) {
            getWindow().clearFlags(WindowManager.LayoutParams.FLAG_FULLSCREEN);

            // Disable performance optimizations for foreground
            getWindow().setSustainedPerformanceMode(false);
            decoderRenderer.notifyVideoBackground();
        }
        else {
            getWindow().addFlags(WindowManager.LayoutParams.FLAG_FULLSCREEN);

            // Enable performance optimizations for foreground
            getWindow().setSustainedPerformanceMode(true);
            decoderRenderer.notifyVideoForeground();
        }

        // Correct the system UI visibility flags
        hideSystemUi(50);
    }

    @Override
    protected void onDestroy() {
        hideTransportModeHudImmediate();
        unregisterTransportMonitors();
        HardwareCursorOverlay.detach(this);
        super.onDestroy();

        if (controllerHandler != null) {
            controllerHandler.destroy();
        }
        releaseAllPressedHostKeys("destroy");
        setMetaKeyCaptureState(false);
        if (keyboardTranslator != null) {
            InputManager inputManager = (InputManager) getSystemService(Context.INPUT_SERVICE);
            inputManager.unregisterInputDeviceListener(keyboardTranslator);
            inputManager.unregisterInputDeviceListener(keyboardDisconnectGuard);
        }

        if (lowLatencyWifiLock != null) {
            lowLatencyWifiLock.release();
        }
        if (highPerfWifiLock != null) {
            highPerfWifiLock.release();
        }

        if (connectedToUsbDriverService) {
            // Unbind from the discovery service
            unbindService(usbDriverServiceConnection);
        }

        // Destroy the capture provider
        inputCaptureProvider.destroy();
    }

    private boolean isScreenInteractiveCompat() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.KITKAT_WATCH) {
            return true;
        }
        PowerManager pm = (PowerManager) getSystemService(Context.POWER_SERVICE);
        return pm == null || pm.isInteractive();
    }

    private boolean isInPipCompat() {
        return Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && isInPictureInPictureMode();
    }

    private void handleScreenOffDisconnect(String source) {
        if (screenOffHandled) return;
        screenOffHandled = true;
        Log.i(TRANSPORT_TAG, "Screen off (" + source + ") -> immediate MHCD(screenOff=1) + stopConnection");
        HardwareCursorOverlay.detach(Game.this, true);
        releaseAllPressedHostKeys("screen-off");
        setMetaKeyCaptureState(false);
        stopConnection();
        if (!isFinishing()) {
            finish();
        }
    }

    @Override
    protected void onPause() {
        releaseAllPressedHostKeys("pause");
        if (isFinishing()) {
            HardwareCursorOverlay.detach(this, !isScreenInteractiveCompat());

            // Stop any further input device notifications before we lose focus (and pointer capture)
            if (controllerHandler != null) {
                controllerHandler.stop();
            }

            // Ungrab input to prevent further input device notifications
            setInputGrabState(false);
        } else if (!isInPipCompat() && !isScreenInteractiveCompat()) {
            handleScreenOffDisconnect("onPause-noninteractive");
        }

        super.onPause();
    }

    @Override
    protected void onStop() {
        hideTransportModeHudImmediate();
        releaseAllPressedHostKeys("stop");
        setMetaKeyCaptureState(false);
        HardwareCursorOverlay.detach(this, !isScreenInteractiveCompat());
        super.onStop();

        SpinnerDialog.closeDialogs(this);
        Dialog.closeDialogs();

        if (virtualController != null) {
            virtualController.hide();
        }

        if (conn != null) {
            int videoFormat = decoderRenderer.getActiveVideoFormat();

            displayedFailureDialog = true;
            stopConnection();

            if (prefConfig.enableLatencyToast) {
                int averageEndToEndLat = decoderRenderer.getAverageEndToEndLatency();
                int averageDecoderLat = decoderRenderer.getAverageDecoderLatency();
                String message = null;
                if (averageEndToEndLat > 0) {
                    message = getResources().getString(R.string.conn_client_latency)+" "+averageEndToEndLat+" ms";
                    if (averageDecoderLat > 0) {
                        message += " ("+getResources().getString(R.string.conn_client_latency_hw)+" "+averageDecoderLat+" ms)";
                    }
                }
                else if (averageDecoderLat > 0) {
                    message = getResources().getString(R.string.conn_hardware_latency)+" "+averageDecoderLat+" ms";
                }

                // Add the video codec to the post-stream toast
                if (message != null) {
                    message += " [";

                    if ((videoFormat & MoonBridge.VIDEO_FORMAT_MASK_H264) != 0) {
                        message += "H.264";
                    }
                    else if ((videoFormat & MoonBridge.VIDEO_FORMAT_MASK_H265) != 0) {
                        message += "HEVC";
                    }
                    else if ((videoFormat & MoonBridge.VIDEO_FORMAT_MASK_AV1) != 0) {
                        message += "AV1";
                    }
                    else {
                        message += "UNKNOWN";
                    }

                    if ((videoFormat & MoonBridge.VIDEO_FORMAT_MASK_10BIT) != 0) {
                        message += " HDR";
                    }

                    message += "]";
                }

                if (message != null) {
                    Toast.makeText(this, message, Toast.LENGTH_LONG).show();
                }
            }

            // Clear the tombstone count if we terminated normally
            if (!reportedCrash && tombstonePrefs.getInt("CrashCount", 0) != 0) {
                tombstonePrefs.edit()
                        .putInt("CrashCount", 0)
                        .putInt("LastNotifiedCrashCount", 0)
                        .apply();
            }
        }

        finish();
    }

    private void setInputGrabState(boolean grab) {
        // Grab/ungrab the mouse cursor
        if (grab) {
            if (HardwareCursorOverlay.isNativeUinputMode()) {
                // Keep Android's native system cursor visible (no TYPE_NULL, no pointer capture)
                // so the /dev/uinput MHubNativeCursor daemon drives the real system pointer.
                inputCaptureProvider.enableCaptureWithoutHide();
            }
            else {
                inputCaptureProvider.enableCapture();

                // Keep Android's system pointer permanently hidden when Moonlight Hub's hardware cursor plane is active
                if (HardwareCursorOverlay.isAttached()) {
                    inputCaptureProvider.hideCursor();
                }
                else if (cursorVisible) {
                    inputCaptureProvider.showCursor();
                }
            }
        }
        else {
            inputCaptureProvider.disableCapture();
        }

        if (!grab) {
            releaseAllPressedHostKeys("ungrab");
        }

        // Grab/ungrab system keyboard shortcuts
        setMetaKeyCaptureState(grab);

        grabbedInput = grab;
    }

    private static long pressedKeyMapId(int deviceId, int androidKeyCode) {
        return (((long) deviceId) << 32) | (androidKeyCode & 0xFFFFFFFFL);
    }

    private static boolean isModifierKeyCode(int keyCode) {
        return keyCode == KeyEvent.KEYCODE_CTRL_LEFT ||
               keyCode == KeyEvent.KEYCODE_CTRL_RIGHT ||
               keyCode == KeyEvent.KEYCODE_SHIFT_LEFT ||
               keyCode == KeyEvent.KEYCODE_SHIFT_RIGHT ||
               keyCode == KeyEvent.KEYCODE_ALT_LEFT ||
               keyCode == KeyEvent.KEYCODE_ALT_RIGHT ||
               keyCode == KeyEvent.KEYCODE_META_LEFT ||
               keyCode == KeyEvent.KEYCODE_META_RIGHT;
    }

    private static long maxHoldMsForKeyCode(int keyCode) {
        if (isModifierKeyCode(keyCode)) {
            return STUCK_MODIFIER_MAX_HOLD_MS;
        }
        switch (keyCode) {
            case KeyEvent.KEYCODE_DEL:
            case KeyEvent.KEYCODE_FORWARD_DEL:
            case KeyEvent.KEYCODE_SPACE:
            case KeyEvent.KEYCODE_DPAD_UP:
            case KeyEvent.KEYCODE_DPAD_DOWN:
            case KeyEvent.KEYCODE_DPAD_LEFT:
            case KeyEvent.KEYCODE_DPAD_RIGHT:
            case KeyEvent.KEYCODE_PAGE_UP:
            case KeyEvent.KEYCODE_PAGE_DOWN:
            case KeyEvent.KEYCODE_MOVE_HOME:
            case KeyEvent.KEYCODE_MOVE_END:
                return STUCK_NAV_MAX_HOLD_MS;
            default:
                break;
        }
        if ((keyCode >= KeyEvent.KEYCODE_A && keyCode <= KeyEvent.KEYCODE_Z) ||
                (keyCode >= KeyEvent.KEYCODE_0 && keyCode <= KeyEvent.KEYCODE_9) ||
                (keyCode >= KeyEvent.KEYCODE_NUMPAD_0 && keyCode <= KeyEvent.KEYCODE_NUMPAD_9) ||
                (keyCode >= KeyEvent.KEYCODE_NUMPAD_DIVIDE && keyCode <= KeyEvent.KEYCODE_NUMPAD_RIGHT_PAREN) ||
                keyCode == KeyEvent.KEYCODE_GRAVE ||
                keyCode == KeyEvent.KEYCODE_MINUS ||
                keyCode == KeyEvent.KEYCODE_EQUALS ||
                keyCode == KeyEvent.KEYCODE_LEFT_BRACKET ||
                keyCode == KeyEvent.KEYCODE_RIGHT_BRACKET ||
                keyCode == KeyEvent.KEYCODE_BACKSLASH ||
                keyCode == KeyEvent.KEYCODE_SEMICOLON ||
                keyCode == KeyEvent.KEYCODE_APOSTROPHE ||
                keyCode == KeyEvent.KEYCODE_COMMA ||
                keyCode == KeyEvent.KEYCODE_PERIOD ||
                keyCode == KeyEvent.KEYCODE_SLASH ||
                keyCode == KeyEvent.KEYCODE_PLUS ||
                keyCode == KeyEvent.KEYCODE_STAR ||
                keyCode == KeyEvent.KEYCODE_POUND ||
                keyCode == KeyEvent.KEYCODE_AT ||
                keyCode == KeyEvent.KEYCODE_ENTER ||
                keyCode == KeyEvent.KEYCODE_NUMPAD_ENTER ||
                keyCode == KeyEvent.KEYCODE_TAB) {
            return STUCK_PRINTABLE_MAX_HOLD_MS;
        }
        return STUCK_OTHER_MAX_HOLD_MS;
    }

    private void forceReleaseStuckHostKey(PressedHostKey k, String reason, long nowMs, boolean showToast) {
        clearModifierFlagForKeyCode(k.androidKeyCode);
        suppressedStuckKeys.add(k.mapId);
        String keyLabel = KeyEvent.keyCodeToString(k.androidKeyCode).replace("KEYCODE_", "");
        LimeLog.warning("Releasing stuck host key keyCode=" + k.androidKeyCode +
                " (" + keyLabel + ") dev=" + k.deviceId +
                " reason=" + reason +
                " heldMs=" + (nowMs - k.firstDownUptimeMs) +
                " repeats=" + k.repeatCount +
                " translated=0x" + Integer.toHexString(k.translatedKeyCode & 0xFFFF));
        if (conn != null) {
            conn.sendKeyboardInput(k.translatedKeyCode, KeyboardPacket.KEY_UP, getModifierState(), k.keyFlags);
        }
        if (showToast && !prefConfig.disableWarnings &&
                (nowMs - lastStuckKeyToastUptimeMs) >= STUCK_KEY_TOAST_COOLDOWN_MS) {
            lastStuckKeyToastUptimeMs = nowMs;
            final String toastMsg = "已自动释放疑似卡住的按键 (" + keyLabel + ")";
            runOnUiThread(() -> Toast.makeText(Game.this, toastMsg, Toast.LENGTH_SHORT).show());
        }
    }

    private void releaseStaleNonModifierHostKeys(long nowMs, long minHoldMs, int skipDeviceId, String reason) {
        if (pressedHostKeys.isEmpty()) {
            return;
        }
        List<PressedHostKey> toRelease = null;
        Iterator<Map.Entry<Long, PressedHostKey>> it = pressedHostKeys.entrySet().iterator();
        while (it.hasNext()) {
            PressedHostKey k = it.next().getValue();
            if (k.isModifier) {
                continue;
            }
            if (skipDeviceId >= 0 && k.deviceId == skipDeviceId) {
                continue;
            }
            if ((nowMs - k.firstDownUptimeMs) >= minHoldMs) {
                if (toRelease == null) {
                    toRelease = new ArrayList<>();
                }
                toRelease.add(k);
                it.remove();
            }
        }
        if (toRelease != null) {
            for (PressedHostKey k : toRelease) {
                forceReleaseStuckHostKey(k, reason, nowMs, true);
            }
        }
        if (pressedHostKeys.isEmpty() && stuckKeyWatchdogRunning) {
            stuckKeyHandler.removeCallbacks(stuckKeyWatchdog);
            stuckKeyWatchdogRunning = false;
        }
    }

    private void clearModifierFlagForKeyCode(int androidKeyCode) {
        if (androidKeyCode == KeyEvent.KEYCODE_CTRL_LEFT || androidKeyCode == KeyEvent.KEYCODE_CTRL_RIGHT) {
            modifierFlags &= ~KeyboardPacket.MODIFIER_CTRL;
        } else if (androidKeyCode == KeyEvent.KEYCODE_SHIFT_LEFT || androidKeyCode == KeyEvent.KEYCODE_SHIFT_RIGHT) {
            modifierFlags &= ~KeyboardPacket.MODIFIER_SHIFT;
        } else if (androidKeyCode == KeyEvent.KEYCODE_ALT_LEFT || androidKeyCode == KeyEvent.KEYCODE_ALT_RIGHT) {
            modifierFlags &= ~KeyboardPacket.MODIFIER_ALT;
        } else if (androidKeyCode == KeyEvent.KEYCODE_META_LEFT || androidKeyCode == KeyEvent.KEYCODE_META_RIGHT) {
            modifierFlags &= ~KeyboardPacket.MODIFIER_META;
        }
    }

    private void ensureStuckKeyWatchdogRunning() {
        if (!stuckKeyWatchdogRunning && !pressedHostKeys.isEmpty()) {
            stuckKeyWatchdogRunning = true;
            stuckKeyHandler.postDelayed(stuckKeyWatchdog, STUCK_KEY_WATCHDOG_INTERVAL_MS);
        }
    }

    private void releasePressedHostKeysForDevice(int deviceId, String reason) {
        if (pressedHostKeys.isEmpty()) {
            return;
        }
        List<PressedHostKey> toRelease = null;
        Iterator<Map.Entry<Long, PressedHostKey>> it = pressedHostKeys.entrySet().iterator();
        while (it.hasNext()) {
            PressedHostKey k = it.next().getValue();
            if (k.deviceId == deviceId) {
                if (toRelease == null) {
                    toRelease = new ArrayList<>();
                }
                toRelease.add(k);
                it.remove();
            }
        }
        if (toRelease != null && conn != null) {
            LimeLog.warning("Releasing " + toRelease.size() + " pressed key(s) for device " + deviceId + " (" + reason + ")");
            for (PressedHostKey k : toRelease) {
                clearModifierFlagForKeyCode(k.androidKeyCode);
                conn.sendKeyboardInput(k.translatedKeyCode, KeyboardPacket.KEY_UP, getModifierState(), k.keyFlags);
            }
        }
        Iterator<Long> supIt = suppressedStuckKeys.iterator();
        while (supIt.hasNext()) {
            if ((int) (supIt.next() >>> 32) == deviceId) {
                supIt.remove();
            }
        }
        if (pressedHostKeys.isEmpty() && stuckKeyWatchdogRunning) {
            stuckKeyHandler.removeCallbacks(stuckKeyWatchdog);
            stuckKeyWatchdogRunning = false;
        }
    }

    private void releaseAllPressedHostKeys(String reason) {
        if (stuckKeyWatchdogRunning) {
            stuckKeyHandler.removeCallbacks(stuckKeyWatchdog);
            stuckKeyWatchdogRunning = false;
        }
        suppressedStuckKeys.clear();
        if (pressedHostKeys.isEmpty()) {
            modifierFlags = 0;
            return;
        }
        List<PressedHostKey> toRelease = new ArrayList<>(pressedHostKeys.values());
        pressedHostKeys.clear();
        modifierFlags = 0;
        if (conn != null) {
            LimeLog.warning("Releasing all " + toRelease.size() + " pressed key(s) (" + reason + ")");
            for (PressedHostKey k : toRelease) {
                conn.sendKeyboardInput(k.translatedKeyCode, KeyboardPacket.KEY_UP, (byte) 0, k.keyFlags);
            }
        }
    }

    private final Runnable toggleGrab = new Runnable() {
        @Override
        public void run() {
            setInputGrabState(!grabbedInput);
        }
    };

    // Returns true if the key stroke was consumed
    private boolean handleSpecialKeys(int androidKeyCode, boolean down) {
        int modifierMask = 0;
        int nonModifierKeyCode = KeyEvent.KEYCODE_UNKNOWN;

        if (androidKeyCode == KeyEvent.KEYCODE_CTRL_LEFT ||
            androidKeyCode == KeyEvent.KEYCODE_CTRL_RIGHT) {
            modifierMask = KeyboardPacket.MODIFIER_CTRL;
        }
        else if (androidKeyCode == KeyEvent.KEYCODE_SHIFT_LEFT ||
                 androidKeyCode == KeyEvent.KEYCODE_SHIFT_RIGHT) {
            modifierMask = KeyboardPacket.MODIFIER_SHIFT;
        }
        else if (androidKeyCode == KeyEvent.KEYCODE_ALT_LEFT ||
                 androidKeyCode == KeyEvent.KEYCODE_ALT_RIGHT) {
            modifierMask = KeyboardPacket.MODIFIER_ALT;
        }
        else if (androidKeyCode == KeyEvent.KEYCODE_META_LEFT ||
                androidKeyCode == KeyEvent.KEYCODE_META_RIGHT) {
            modifierMask = KeyboardPacket.MODIFIER_META;
        }
        else {
            nonModifierKeyCode = androidKeyCode;
        }

        if (down) {
            this.modifierFlags |= modifierMask;
        }
        else {
            this.modifierFlags &= ~modifierMask;
        }

        // Handle the special combos on the key up
        if (waitingForAllModifiersUp || specialKeyCode != KeyEvent.KEYCODE_UNKNOWN) {
            if (specialKeyCode == androidKeyCode) {
                // If this is a key up for the special key itself, eat that because the host never saw the original key down
                return true;
            }
            else if (modifierFlags != 0) {
                // While we're waiting for modifiers to come up, eat all key downs and allow all key ups to pass
                return down;
            }
            else {
                // When all modifiers are up, perform the special action
                switch (specialKeyCode) {
                    // Toggle input grab
                    case KeyEvent.KEYCODE_Z:
                        Handler h = getWindow().getDecorView().getHandler();
                        if (h != null) {
                            h.postDelayed(toggleGrab, 250);
                        }
                        break;

                    // Quit
                    case KeyEvent.KEYCODE_Q:
                        finish();
                        break;

                    // Toggle cursor visibility
                    case KeyEvent.KEYCODE_C:
                        if (HardwareCursorOverlay.isNativeUinputMode()) {
                            if (!grabbedInput) {
                                inputCaptureProvider.enableCaptureWithoutHide();
                                grabbedInput = true;
                            }
                            cursorVisible = true;
                            inputCaptureProvider.showCursor();
                            break;
                        }
                        if (!grabbedInput) {
                            inputCaptureProvider.enableCapture();
                            grabbedInput = true;
                        }
                        cursorVisible = !cursorVisible;
                        if (cursorVisible) {
                            inputCaptureProvider.showCursor();
                        } else {
                            inputCaptureProvider.hideCursor();
                        }
                        break;

                    default:
                        break;
                }

                // Reset special key state
                specialKeyCode = KeyEvent.KEYCODE_UNKNOWN;
                waitingForAllModifiersUp = false;
            }
        }
        // Check if Ctrl+Alt+Shift is down when a non-modifier key is pressed
        else if ((modifierFlags & (KeyboardPacket.MODIFIER_CTRL | KeyboardPacket.MODIFIER_ALT | KeyboardPacket.MODIFIER_SHIFT)) ==
                (KeyboardPacket.MODIFIER_CTRL | KeyboardPacket.MODIFIER_ALT | KeyboardPacket.MODIFIER_SHIFT) &&
                (down && nonModifierKeyCode != KeyEvent.KEYCODE_UNKNOWN)) {
            // Remember that a special key combo was activated, so we can consume all key events until the modifiers come up
            specialKeyCode = androidKeyCode;
            waitingForAllModifiersUp = true;
            return true;
        }

        // Not a special combo
        return false;
    }

    // We cannot simply use modifierFlags for all key event processing, because
    // some IMEs will not generate real key events for pressing Shift. Instead
    // they will simply send key events with isShiftPressed() returning true,
    // and we will need to send the modifier flag ourselves.
    private byte getModifierState(KeyEvent event) {
        // Start with the global modifier state to ensure we cover the case
        // detailed in https://github.com/moonlight-stream/moonlight-android/issues/840
        byte modifier = getModifierState();
        if (event.isShiftPressed()) {
            modifier |= KeyboardPacket.MODIFIER_SHIFT;
        }
        if (event.isCtrlPressed()) {
            modifier |= KeyboardPacket.MODIFIER_CTRL;
        }
        if (event.isAltPressed()) {
            modifier |= KeyboardPacket.MODIFIER_ALT;
        }
        if (event.isMetaPressed()) {
            modifier |= KeyboardPacket.MODIFIER_META;
        }
        return modifier;
    }

    private byte getModifierState() {
        return (byte) modifierFlags;
    }

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        // Intercept physical keyboard events BEFORE Android Activity/IME shortcut dispatch
        // (Alt+Tab, Meta+*, Ctrl+Space, Shift+Space, PrintScreen, Recents, etc.) while streaming.
        if (grabbedInput && (event.getFlags() & KeyEvent.FLAG_VIRTUAL_HARD_KEY) == 0) {
            int code = event.getKeyCode();
            if (code == KeyEvent.KEYCODE_HOME ||
                    code == KeyEvent.KEYCODE_APP_SWITCH ||
                    code == SEM_KEYCODE_APP_SWITCH_BT ||
                    code == SEM_KEYCODE_SFINDER ||
                    code == SEM_KEYCODE_WINK) {
                // Swallow tablet-only system keys completely so they never leave Moonlight.
                return true;
            }
            if (event.getAction() == KeyEvent.ACTION_DOWN) {
                if (handleKeyDown(event)) {
                    return true;
                }
            } else if (event.getAction() == KeyEvent.ACTION_UP) {
                if (handleKeyUp(event)) {
                    return true;
                }
            } else if (event.getAction() == KeyEvent.ACTION_MULTIPLE) {
                if (handleKeyMultiple(event)) {
                    return true;
                }
            }
        }
        return super.dispatchKeyEvent(event);
    }

    @Override
    public boolean dispatchKeyShortcutEvent(KeyEvent event) {
        if (grabbedInput && (event.getFlags() & KeyEvent.FLAG_VIRTUAL_HARD_KEY) == 0) {
            if (event.getAction() == KeyEvent.ACTION_DOWN && handleKeyDown(event)) {
                return true;
            }
            if (event.getAction() == KeyEvent.ACTION_UP && handleKeyUp(event)) {
                return true;
            }
            return true;
        }
        return super.dispatchKeyShortcutEvent(event);
    }

    @Override
    public boolean onKeyDown(int keyCode, KeyEvent event) {
        return handleKeyDown(event) || super.onKeyDown(keyCode, event);
    }

    @Override
    public boolean handleKeyDown(KeyEvent event) {
        // Pass-through virtual navigation keys
        if ((event.getFlags() & KeyEvent.FLAG_VIRTUAL_HARD_KEY) != 0) {
            return false;
        }

        // Handle a synthetic back button event that some Android OS versions
        // create as a result of a right-click. This event WILL repeat if
        // the right mouse button is held down, so we ignore those.
        int eventSource = event.getSource();
        if ((eventSource == InputDevice.SOURCE_MOUSE ||
                eventSource == InputDevice.SOURCE_MOUSE_RELATIVE) &&
                event.getKeyCode() == KeyEvent.KEYCODE_BACK) {

            // Send the right mouse button event if mouse back and forward
            // are disabled. If they are enabled, handleMotionEvent() will take
            // care of this.
            if (!prefConfig.mouseNavButtons && !HardwareCursorOverlay.isExternalCursorActive()) {
                conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_RIGHT);
            }

            // Always return true, otherwise the back press will be propagated
            // up to the parent and finish the activity.
            return true;
        }

        boolean handled = false;

        if (ControllerHandler.isGameControllerDevice(event.getDevice())) {
            // Always try the controller handler first, unless it's an alphanumeric keyboard device.
            // Otherwise, controller handler will eat keyboard d-pad events.
            handled = controllerHandler.handleButtonDown(event);
        }

        // Try the keyboard handler if it wasn't handled as a game controller
        if (!handled) {
            // Let this method take duplicate key down events
            if (handleSpecialKeys(event.getKeyCode(), true)) {
                return true;
            }

            // Pass through keyboard input if we're not grabbing
            if (!grabbedInput) {
                return false;
            }

            // We'll send it as a raw key event if we have a key mapping, otherwise we'll send it
            // as UTF-8 text (if it's a printable character).
            short translated = keyboardTranslator.translate(event.getKeyCode(), event.getDeviceId());
            if (translated == 0) {
                // Make sure it has a valid Unicode representation and it's not a dead character
                // (which we don't support). If those are true, we can send it as UTF-8 text.
                //
                // NB: We need to be sure this happens before the getRepeatCount() check because
                // UTF-8 events don't auto-repeat on the host side.
                int unicodeChar = event.getUnicodeChar();
                if ((unicodeChar & KeyCharacterMap.COMBINING_ACCENT) == 0 && (unicodeChar & KeyCharacterMap.COMBINING_ACCENT_MASK) != 0) {
                    conn.sendUtf8Text(""+(char)unicodeChar);
                    return true;
                }

                return false;
            }

            long mapId = pressedKeyMapId(event.getDeviceId(), event.getKeyCode());
            long nowMs = SystemClock.uptimeMillis();

            // Eat repeat down events (Sunshine generates repeats on the host), track repeatCount,
            // and enforce the hard max-hold ceiling immediately so synthetic InputDispatcher repeats
            // after a dropped BLE KEY_UP cannot keep a key stuck indefinitely.
            if (event.getRepeatCount() > 0) {
                PressedHostKey existing = pressedHostKeys.get(mapId);
                if (existing != null) {
                    existing.lastEventUptimeMs = nowMs;
                    existing.repeatCount = event.getRepeatCount();
                    if ((nowMs - existing.firstDownUptimeMs) >= existing.maxHoldMs) {
                        pressedHostKeys.remove(mapId);
                        forceReleaseStuckHostKey(existing, "max-hold-" + existing.maxHoldMs + "ms", nowMs, true);
                        if (pressedHostKeys.isEmpty() && stuckKeyWatchdogRunning) {
                            stuckKeyHandler.removeCallbacks(stuckKeyWatchdog);
                            stuckKeyWatchdogRunning = false;
                        }
                    }
                }
                return true;
            }

            suppressedStuckKeys.remove(mapId);
            if (event.getKeyCode() == KeyEvent.KEYCODE_ESCAPE) {
                releaseStaleNonModifierHostKeys(nowMs, STUCK_TOUCH_RELEASE_MIN_HOLD_MS, -1, "escape-key");
            } else if (!isModifierKeyCode(event.getKeyCode())) {
                releaseStaleNonModifierHostKeys(nowMs, STUCK_TOUCH_RELEASE_MIN_HOLD_MS, event.getDeviceId(), "other-device-key");
            }

            byte keyFlags = (byte) (keyboardTranslator.hasNormalizedMapping(event.getKeyCode(), event.getDeviceId())
                    ? 0 : MoonBridge.SS_KBE_FLAG_NON_NORMALIZED);
            pressedHostKeys.put(mapId, new PressedHostKey(
                    mapId,
                    event.getDeviceId(),
                    event.getKeyCode(),
                    translated,
                    keyFlags,
                    isModifierKeyCode(event.getKeyCode()),
                    nowMs,
                    maxHoldMsForKeyCode(event.getKeyCode())));
            ensureStuckKeyWatchdogRunning();

            conn.sendKeyboardInput(translated, KeyboardPacket.KEY_DOWN, getModifierState(event), keyFlags);
        }

        return true;
    }

    @Override
    public boolean onKeyUp(int keyCode, KeyEvent event) {
        return handleKeyUp(event) || super.onKeyUp(keyCode, event);
    }

    @Override
    public boolean handleKeyUp(KeyEvent event) {
        // Pass-through virtual navigation keys
        if ((event.getFlags() & KeyEvent.FLAG_VIRTUAL_HARD_KEY) != 0) {
            return false;
        }

        // Handle a synthetic back button event that some Android OS versions
        // create as a result of a right-click.
        int eventSource = event.getSource();
        if ((eventSource == InputDevice.SOURCE_MOUSE ||
                eventSource == InputDevice.SOURCE_MOUSE_RELATIVE) &&
                event.getKeyCode() == KeyEvent.KEYCODE_BACK) {

            // Send the right mouse button event if mouse back and forward
            // are disabled. If they are enabled, handleMotionEvent() will take
            // care of this.
            if (!prefConfig.mouseNavButtons && !HardwareCursorOverlay.isExternalCursorActive()) {
                conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_RIGHT);
            }

            // Always return true, otherwise the back press will be propagated
            // up to the parent and finish the activity.
            return true;
        }

        boolean handled = false;
        if (ControllerHandler.isGameControllerDevice(event.getDevice())) {
            // Always try the controller handler first, unless it's an alphanumeric keyboard device.
            // Otherwise, controller handler will eat keyboard d-pad events.
            handled = controllerHandler.handleButtonUp(event);
        }

        // Try the keyboard handler if it wasn't handled as a game controller
        if (!handled) {
            if (handleSpecialKeys(event.getKeyCode(), false)) {
                return true;
            }

            // Pass through keyboard input if we're not grabbing
            if (!grabbedInput) {
                return false;
            }

            short translated = keyboardTranslator.translate(event.getKeyCode(), event.getDeviceId());
            if (translated == 0) {
                // If we sent this event as UTF-8 on key down, also report that it was handled
                // when we get the key up event for it.
                int unicodeChar = event.getUnicodeChar();
                return (unicodeChar & KeyCharacterMap.COMBINING_ACCENT) == 0 && (unicodeChar & KeyCharacterMap.COMBINING_ACCENT_MASK) != 0;
            }

            long mapId = pressedKeyMapId(event.getDeviceId(), event.getKeyCode());
            PressedHostKey removed = pressedHostKeys.remove(mapId);
            boolean wasAutoReleased = suppressedStuckKeys.remove(mapId);
            if (removed == null) {
                // If Bluetooth reconnected with a new deviceId while a key was held, clear by translated keycode too.
                Iterator<Map.Entry<Long, PressedHostKey>> it = pressedHostKeys.entrySet().iterator();
                while (it.hasNext()) {
                    if (it.next().getValue().translatedKeyCode == translated) {
                        it.remove();
                        break;
                    }
                }
            }
            if (pressedHostKeys.isEmpty() && stuckKeyWatchdogRunning) {
                stuckKeyHandler.removeCallbacks(stuckKeyWatchdog);
                stuckKeyWatchdogRunning = false;
            }
            if (removed == null && wasAutoReleased) {
                return true;
            }

            byte keyFlags = removed != null ? removed.keyFlags :
                    (byte) (keyboardTranslator.hasNormalizedMapping(event.getKeyCode(), event.getDeviceId())
                            ? 0 : MoonBridge.SS_KBE_FLAG_NON_NORMALIZED);
            conn.sendKeyboardInput(translated, KeyboardPacket.KEY_UP, getModifierState(event), keyFlags);
        }

        return true;
    }

    @Override
    public boolean onKeyMultiple(int keyCode, int repeatCount, KeyEvent event) {
        return handleKeyMultiple(event) || super.onKeyMultiple(keyCode, repeatCount, event);
    }

    private boolean handleKeyMultiple(KeyEvent event) {
        // We can receive keys from a software keyboard that don't correspond to any existing
        // KEYCODE value. Android will give those to us as an ACTION_MULTIPLE KeyEvent.
        //
        // Despite the fact that the Android docs say this is unused since API level 29, these
        // events are still sent as of Android 13 for the above case.
        //
        // For other cases of ACTION_MULTIPLE, we will not report those as handled so hopefully
        // they will be passed to us again as regular singular key events.
        if (event.getKeyCode() != KeyEvent.KEYCODE_UNKNOWN || event.getCharacters() == null) {
            return false;
        }

        conn.sendUtf8Text(event.getCharacters());
        return true;
    }

    private TouchContext getTouchContext(int actionIndex)
    {
        if (actionIndex < touchContextMap.length) {
            return touchContextMap[actionIndex];
        }
        else {
            return null;
        }
    }

    @Override
    public void toggleKeyboard() {
        LimeLog.info("Toggling keyboard overlay");
        InputMethodManager inputManager = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
        inputManager.toggleSoftInput(0, 0);
    }

    private byte getLiTouchTypeFromEvent(MotionEvent event) {
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_DOWN:
            case MotionEvent.ACTION_POINTER_DOWN:
                return MoonBridge.LI_TOUCH_EVENT_DOWN;

            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_POINTER_UP:
                if ((event.getFlags() & MotionEvent.FLAG_CANCELED) != 0) {
                    return MoonBridge.LI_TOUCH_EVENT_CANCEL;
                }
                else {
                    return MoonBridge.LI_TOUCH_EVENT_UP;
                }

            case MotionEvent.ACTION_MOVE:
                return MoonBridge.LI_TOUCH_EVENT_MOVE;

            case MotionEvent.ACTION_CANCEL:
                // ACTION_CANCEL applies to *all* pointers in the gesture, so it maps to CANCEL_ALL
                // rather than CANCEL. For a single pointer cancellation, that's indicated via
                // FLAG_CANCELED on a ACTION_POINTER_UP.
                // https://developer.android.com/develop/ui/views/touch-and-input/gestures/multi
                return MoonBridge.LI_TOUCH_EVENT_CANCEL_ALL;

            case MotionEvent.ACTION_HOVER_ENTER:
            case MotionEvent.ACTION_HOVER_MOVE:
                return MoonBridge.LI_TOUCH_EVENT_HOVER;

            case MotionEvent.ACTION_HOVER_EXIT:
                return MoonBridge.LI_TOUCH_EVENT_HOVER_LEAVE;

            case MotionEvent.ACTION_BUTTON_PRESS:
            case MotionEvent.ACTION_BUTTON_RELEASE:
                return MoonBridge.LI_TOUCH_EVENT_BUTTON_ONLY;

            default:
               return -1;
        }
    }

    private float[] getStreamViewRelativeNormalizedXY(View view, MotionEvent event, int pointerIndex) {
        float normalizedX = event.getX(pointerIndex);
        float normalizedY = event.getY(pointerIndex);

        // For the containing background view, we must subtract the origin
        // of the StreamView to get video-relative coordinates.
        if (view != streamView) {
            normalizedX -= streamView.getX();
            normalizedY -= streamView.getY();
        }

        normalizedX = Math.max(normalizedX, 0.0f);
        normalizedY = Math.max(normalizedY, 0.0f);

        normalizedX = Math.min(normalizedX, streamView.getWidth());
        normalizedY = Math.min(normalizedY, streamView.getHeight());

        normalizedX /= streamView.getWidth();
        normalizedY /= streamView.getHeight();

        // When displaying a 1200x2000 (+90 CW) pre-rotated stream upright in True Landscape,
        // map landscape (lx, ly) into Sunshine's pre-rotated portrait touch_port (1 - ly, lx).
        if (prefConfig.width == 1200 && prefConfig.height == 2000 && streamView.getWidth() > streamView.getHeight()) {
            return new float[] { 1.0f - normalizedY, normalizedX };
        }

        return new float[] { normalizedX, normalizedY };
    }

    private static float normalizeValueInRange(float value, InputDevice.MotionRange range) {
        return (value - range.getMin()) / range.getRange();
    }

    private static float getPressureOrDistance(MotionEvent event, int pointerIndex) {
        InputDevice dev = event.getDevice();
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_HOVER_ENTER:
            case MotionEvent.ACTION_HOVER_MOVE:
            case MotionEvent.ACTION_HOVER_EXIT:
                // Hover events report distance
                if (dev != null) {
                    InputDevice.MotionRange distanceRange = dev.getMotionRange(MotionEvent.AXIS_DISTANCE, event.getSource());
                    if (distanceRange != null) {
                        return normalizeValueInRange(event.getAxisValue(MotionEvent.AXIS_DISTANCE, pointerIndex), distanceRange);
                    }
                }
                return 0.0f;

            default:
                // Other events report pressure
                return event.getPressure(pointerIndex);
        }
    }

    private static short getRotationDegrees(MotionEvent event, int pointerIndex) {
        InputDevice dev = event.getDevice();
        if (dev != null) {
            if (dev.getMotionRange(MotionEvent.AXIS_ORIENTATION, event.getSource()) != null) {
                short rotationDegrees = (short) Math.toDegrees(event.getOrientation(pointerIndex));
                if (rotationDegrees < 0) {
                    rotationDegrees += 360;
                }
                return rotationDegrees;
            }
        }
        return MoonBridge.LI_ROT_UNKNOWN;
    }

    private static float[] polarToCartesian(float r, float theta) {
        return new float[] { (float)(r * Math.cos(theta)), (float)(r * Math.sin(theta)) };
    }

    private static float cartesianToR(float[] point) {
        return (float)Math.sqrt(Math.pow(point[0], 2) + Math.pow(point[1], 2));
    }

    private float[] getStreamViewNormalizedContactArea(MotionEvent event, int pointerIndex) {
        float orientation;

        // If the orientation is unknown, we'll just assume it's at a 45 degree angle and scale it by
        // X and Y scaling factors evenly.
        if (event.getDevice() == null || event.getDevice().getMotionRange(MotionEvent.AXIS_ORIENTATION, event.getSource()) == null) {
            orientation = (float)(Math.PI / 4);
        }
        else {
            orientation = event.getOrientation(pointerIndex);
        }

        float contactAreaMajor, contactAreaMinor;
        switch (event.getActionMasked()) {
            // Hover events report the tool size
            case MotionEvent.ACTION_HOVER_ENTER:
            case MotionEvent.ACTION_HOVER_MOVE:
            case MotionEvent.ACTION_HOVER_EXIT:
                contactAreaMajor = event.getToolMajor(pointerIndex);
                contactAreaMinor = event.getToolMinor(pointerIndex);
                break;

            // Other events report contact area
            default:
                contactAreaMajor = event.getTouchMajor(pointerIndex);
                contactAreaMinor = event.getTouchMinor(pointerIndex);
                break;
        }

        // The contact area major axis is parallel to the orientation, so we simply convert
        // polar to cartesian coordinates using the orientation as theta.
        float[] contactAreaMajorCartesian = polarToCartesian(contactAreaMajor, orientation);

        // The contact area minor axis is perpendicular to the contact area major axis (and thus
        // the orientation), so rotate the orientation angle by 90 degrees.
        float[] contactAreaMinorCartesian = polarToCartesian(contactAreaMinor, (float)(orientation + (Math.PI / 2)));

        // Normalize the contact area to the stream view size
        contactAreaMajorCartesian[0] = Math.min(Math.abs(contactAreaMajorCartesian[0]), streamView.getWidth()) / streamView.getWidth();
        contactAreaMinorCartesian[0] = Math.min(Math.abs(contactAreaMinorCartesian[0]), streamView.getWidth()) / streamView.getWidth();
        contactAreaMajorCartesian[1] = Math.min(Math.abs(contactAreaMajorCartesian[1]), streamView.getHeight()) / streamView.getHeight();
        contactAreaMinorCartesian[1] = Math.min(Math.abs(contactAreaMinorCartesian[1]), streamView.getHeight()) / streamView.getHeight();

        // Convert the normalized values back into polar coordinates
        return new float[] { cartesianToR(contactAreaMajorCartesian), cartesianToR(contactAreaMinorCartesian) };
    }

    private boolean sendPenEventForPointer(View view, MotionEvent event, byte eventType, byte toolType, int pointerIndex) {
        byte penButtons = 0;
        if ((event.getButtonState() & MotionEvent.BUTTON_STYLUS_PRIMARY) != 0) {
            penButtons |= MoonBridge.LI_PEN_BUTTON_PRIMARY;
        }
        if ((event.getButtonState() & MotionEvent.BUTTON_STYLUS_SECONDARY) != 0) {
            penButtons |= MoonBridge.LI_PEN_BUTTON_SECONDARY;
        }

        byte tiltDegrees = MoonBridge.LI_TILT_UNKNOWN;
        InputDevice dev = event.getDevice();
        if (dev != null) {
            if (dev.getMotionRange(MotionEvent.AXIS_TILT, event.getSource()) != null) {
                tiltDegrees = (byte)Math.toDegrees(event.getAxisValue(MotionEvent.AXIS_TILT, pointerIndex));
            }
        }

        float[] normalizedCoords = getStreamViewRelativeNormalizedXY(view, event, pointerIndex);
        float[] normalizedContactArea = getStreamViewNormalizedContactArea(event, pointerIndex);
        return conn.sendPenEvent(eventType, toolType, penButtons,
                normalizedCoords[0], normalizedCoords[1],
                getPressureOrDistance(event, pointerIndex),
                normalizedContactArea[0], normalizedContactArea[1],
                getRotationDegrees(event, pointerIndex), tiltDegrees) != MoonBridge.LI_ERR_UNSUPPORTED;
    }

    private static byte convertToolTypeToStylusToolType(MotionEvent event, int pointerIndex) {
        switch (event.getToolType(pointerIndex)) {
            case MotionEvent.TOOL_TYPE_ERASER:
                return MoonBridge.LI_TOOL_TYPE_ERASER;
            case MotionEvent.TOOL_TYPE_STYLUS:
                return MoonBridge.LI_TOOL_TYPE_PEN;
            default:
                return MoonBridge.LI_TOOL_TYPE_UNKNOWN;
        }
    }

    private boolean trySendPenEvent(View view, MotionEvent event) {
        byte eventType = getLiTouchTypeFromEvent(event);
        if (eventType < 0) {
            return false;
        }

        if (event.getActionMasked() == MotionEvent.ACTION_MOVE) {
            // Move events may impact all active pointers
            boolean handledStylusEvent = false;
            for (int i = 0; i < event.getPointerCount(); i++) {
                byte toolType = convertToolTypeToStylusToolType(event, i);
                if (toolType == MoonBridge.LI_TOOL_TYPE_UNKNOWN) {
                    // Not a stylus pointer, so skip it
                    continue;
                }
                else {
                    // This pointer is a stylus, so we'll report that we handled this event
                    handledStylusEvent = true;
                }

                if (!sendPenEventForPointer(view, event, eventType, toolType, i)) {
                    // Pen events aren't supported by the host
                    return false;
                }
            }
            return handledStylusEvent;
        }
        else if (event.getActionMasked() == MotionEvent.ACTION_CANCEL) {
            // Cancel impacts all active pointers
            return conn.sendPenEvent(MoonBridge.LI_TOUCH_EVENT_CANCEL_ALL, MoonBridge.LI_TOOL_TYPE_UNKNOWN, (byte)0,
                    0, 0, 0, 0, 0,
                    MoonBridge.LI_ROT_UNKNOWN, MoonBridge.LI_TILT_UNKNOWN) != MoonBridge.LI_ERR_UNSUPPORTED;
        }
        else {
            // Up, Down, and Hover events are specific to the action index
            byte toolType = convertToolTypeToStylusToolType(event, event.getActionIndex());
            if (toolType == MoonBridge.LI_TOOL_TYPE_UNKNOWN) {
                // Not a stylus event
                return false;
            }
            return sendPenEventForPointer(view, event, eventType, toolType, event.getActionIndex());
        }
    }

    private boolean sendTouchEventForPointer(View view, MotionEvent event, byte eventType, int pointerIndex) {
        float[] normalizedCoords = getStreamViewRelativeNormalizedXY(view, event, pointerIndex);
        float[] normalizedContactArea = getStreamViewNormalizedContactArea(event, pointerIndex);
        return conn.sendTouchEvent(eventType, event.getPointerId(pointerIndex),
                normalizedCoords[0], normalizedCoords[1],
                getPressureOrDistance(event, pointerIndex),
                normalizedContactArea[0], normalizedContactArea[1],
                getRotationDegrees(event, pointerIndex)) != MoonBridge.LI_ERR_UNSUPPORTED;
    }

    private boolean trySendTouchEvent(View view, MotionEvent event) {
        byte eventType = getLiTouchTypeFromEvent(event);
        if (eventType < 0) {
            return false;
        }

        if (event.getActionMasked() == MotionEvent.ACTION_MOVE) {
            // Move events may impact all active pointers
            for (int i = 0; i < event.getPointerCount(); i++) {
                if (!sendTouchEventForPointer(view, event, eventType, i)) {
                    return false;
                }
            }
            return true;
        }
        else if (event.getActionMasked() == MotionEvent.ACTION_CANCEL) {
            // Cancel impacts all active pointers
            return conn.sendTouchEvent(MoonBridge.LI_TOUCH_EVENT_CANCEL_ALL, 0,
                    0, 0, 0, 0, 0,
                    MoonBridge.LI_ROT_UNKNOWN) != MoonBridge.LI_ERR_UNSUPPORTED;
        }
        else {
            // Up, Down, and Hover events are specific to the action index
            return sendTouchEventForPointer(view, event, eventType, event.getActionIndex());
        }
    }

    // Returns true if the event was consumed
    // NB: View is only present if called from a view callback
    private boolean handleMotionEvent(View view, MotionEvent event) {
        if (MHubTrace.ENABLED) {
            int tool = event.getPointerCount() >= 1 ? event.getToolType(0) : -1;
            boolean stylus = tool == MotionEvent.TOOL_TYPE_STYLUS || tool == MotionEvent.TOOL_TYPE_ERASER;
            int btn = event.getButtonState();
            MHubTrace.logMotionEvent(android.os.SystemClock.elapsedRealtimeNanos(),
                    event.getActionMasked(), event.getSource(), btn, btn ^ lastButtonState, tool, stylus);
        }
        // Pass through mouse/touch/joystick input if we're not grabbing
        if (!grabbedInput) {
            return false;
        }

        // Instant stuck-key recovery: tapping the tablet screen or stylus while a non-modifier
        // key is already stuck/repeating immediately releases it (modifiers stay intact for Shift/Ctrl+click).
        if (event.getActionMasked() == MotionEvent.ACTION_DOWN && !pressedHostKeys.isEmpty()) {
            boolean isVirtualCursor = event.getDevice() != null &&
                    "MHubNativeCursor".equals(event.getDevice().getName());
            if (!isVirtualCursor) {
                releaseStaleNonModifierHostKeys(SystemClock.uptimeMillis(),
                        STUCK_TOUCH_RELEASE_MIN_HOLD_MS, -1, "touch-down");
            }
        }

        int eventSource = event.getSource();
        int deviceSources = event.getDevice() != null ? event.getDevice().getSources() : 0;
        if ((eventSource & InputDevice.SOURCE_CLASS_JOYSTICK) != 0) {
            if (controllerHandler.handleMotionEvent(event)) {
                return true;
            }
        }
        else if ((deviceSources & InputDevice.SOURCE_CLASS_JOYSTICK) != 0 && controllerHandler.tryHandleTouchpadEvent(event)) {
            return true;
        }
        else if ((eventSource & InputDevice.SOURCE_CLASS_POINTER) != 0 ||
                 (eventSource & InputDevice.SOURCE_CLASS_POSITION) != 0 ||
                 eventSource == InputDevice.SOURCE_MOUSE_RELATIVE)
        {
            // This case is for mice and non-finger touch devices
            if (eventSource == InputDevice.SOURCE_MOUSE ||
                    (eventSource & InputDevice.SOURCE_CLASS_POSITION) != 0 || // SOURCE_TOUCHPAD
                    eventSource == InputDevice.SOURCE_MOUSE_RELATIVE ||
                    (event.getPointerCount() >= 1 &&
                            (event.getToolType(0) == MotionEvent.TOOL_TYPE_MOUSE ||
                                    event.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS ||
                                    event.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER)) ||
                    eventSource == 12290) // 12290 = Samsung DeX mode desktop mouse
            {
                int buttonState = event.getButtonState();
                int changedButtons = buttonState ^ lastButtonState;

                // The DeX touchpad on the Fold 4 sends proper right click events using BUTTON_SECONDARY,
                // but doesn't send BUTTON_PRIMARY for a regular click. Instead it sends ACTION_DOWN/UP,
                // so we need to fix that up to look like a sane input event to process it correctly.
                if (eventSource == 12290) {
                    if (event.getActionMasked() == MotionEvent.ACTION_DOWN) {
                        buttonState |= MotionEvent.BUTTON_PRIMARY;
                    }
                    else if (event.getAction() == MotionEvent.ACTION_UP) {
                        buttonState &= ~MotionEvent.BUTTON_PRIMARY;
                    }
                    else {
                        // We may be faking the primary button down from a previous event,
                        // so be sure to add that bit back into the button state.
                        buttonState |= (lastButtonState & MotionEvent.BUTTON_PRIMARY);
                    }

                    changedButtons = buttonState ^ lastButtonState;
                }

                // Secondary-display mode: suppress original Moonlight mouse/trackpad input so Android
                // never fights the host PC mouse or triggers host Windows cursor updates.
                // Stylus / S-Pen events still flow directly through trySendPenEvent() below.
                boolean isStylusEvent = event.getPointerCount() >= 1 &&
                        (event.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS ||
                         event.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER);
                boolean isVirtualUinputCursor = event.getDevice() != null &&
                        "MHubNativeCursor".equals(event.getDevice().getName());
                if (isVirtualUinputCursor || (HardwareCursorOverlay.isExternalCursorActive() && !isStylusEvent)) {
                    return true;
                }

                // Ignore mouse input if we're not capturing from our input source
                if (!inputCaptureProvider.isCapturingActive()) {
                    // We return true here because otherwise the events may end up causing
                    // Android to synthesize d-pad events.
                    return true;
                }

                // Always update the position before sending any button events. If we're
                // dealing with a stylus without hover support, our position might be
                // significantly different than before.
                if (inputCaptureProvider.eventHasRelativeMouseAxes(event)) {
                    // Send the deltas straight from the motion event
                    short deltaX = (short)inputCaptureProvider.getRelativeAxisX(event);
                    short deltaY = (short)inputCaptureProvider.getRelativeAxisY(event);

                    if (deltaX != 0 || deltaY != 0) {
                        if (prefConfig.absoluteMouseMode) {
                            // NB: view may be null, but we can unconditionally use streamView because we don't need to adjust
                            // relative axis deltas for the position of the streamView within the parent's coordinate system.
                            conn.sendMouseMoveAsMousePosition(deltaX, deltaY, (short)streamView.getWidth(), (short)streamView.getHeight());
                        }
                        else {
                            conn.sendMouseMove(deltaX, deltaY);
                        }
                    }
                }
                else if ((eventSource & InputDevice.SOURCE_CLASS_POSITION) != 0) {
                    // If this input device is not associated with the view itself (like a trackpad),
                    // we'll convert the device-specific coordinates to use to send the cursor position.
                    // This really isn't ideal but it's probably better than nothing.
                    //
                    // Trackpad on newer versions of Android (Oreo and later) should be caught by the
                    // relative axes case above. If we get here, we're on an older version that doesn't
                    // support pointer capture.
                    InputDevice device = event.getDevice();
                    if (device != null) {
                        InputDevice.MotionRange xRange = device.getMotionRange(MotionEvent.AXIS_X, eventSource);
                        InputDevice.MotionRange yRange = device.getMotionRange(MotionEvent.AXIS_Y, eventSource);

                        // All touchpads coordinate planes should start at (0, 0)
                        if (xRange != null && yRange != null && xRange.getMin() == 0 && yRange.getMin() == 0) {
                            int xMax = (int)xRange.getMax();
                            int yMax = (int)yRange.getMax();

                            // Touchpads must be smaller than (65535, 65535)
                            if (xMax <= Short.MAX_VALUE && yMax <= Short.MAX_VALUE) {
                                conn.sendMousePosition((short)event.getX(), (short)event.getY(),
                                                       (short)xMax, (short)yMax);
                            }
                        }
                    }
                }
                else if (view != null && trySendPenEvent(view, event)) {
                    // If our host supports pen events, send it directly
                    return true;
                }
                else if (view != null) {
                    // Otherwise send absolute position based on the view for SOURCE_CLASS_POINTER
                    updateMousePosition(view, event);
                }

                if (event.getActionMasked() == MotionEvent.ACTION_SCROLL) {
                    // Send the vertical scroll packet
                    conn.sendMouseHighResScroll((short)(event.getAxisValue(MotionEvent.AXIS_VSCROLL) * 120));
                    conn.sendMouseHighResHScroll((short)(event.getAxisValue(MotionEvent.AXIS_HSCROLL) * 120));
                }

                if ((changedButtons & MotionEvent.BUTTON_PRIMARY) != 0) {
                    if ((buttonState & MotionEvent.BUTTON_PRIMARY) != 0) {
                        conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_LEFT);
                    }
                    else {
                        conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_LEFT);
                    }
                }

                // Mouse secondary or stylus primary is right click (stylus down is left click)
                if ((changedButtons & (MotionEvent.BUTTON_SECONDARY | MotionEvent.BUTTON_STYLUS_PRIMARY)) != 0) {
                    if ((buttonState & (MotionEvent.BUTTON_SECONDARY | MotionEvent.BUTTON_STYLUS_PRIMARY)) != 0) {
                        conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_RIGHT);
                    }
                    else {
                        conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_RIGHT);
                    }
                }

                // Mouse tertiary or stylus secondary is middle click
                if ((changedButtons & (MotionEvent.BUTTON_TERTIARY | MotionEvent.BUTTON_STYLUS_SECONDARY)) != 0) {
                    if ((buttonState & (MotionEvent.BUTTON_TERTIARY | MotionEvent.BUTTON_STYLUS_SECONDARY)) != 0) {
                        conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_MIDDLE);
                    }
                    else {
                        conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_MIDDLE);
                    }
                }

                if (prefConfig.mouseNavButtons) {
                    if ((changedButtons & MotionEvent.BUTTON_BACK) != 0) {
                        if ((buttonState & MotionEvent.BUTTON_BACK) != 0) {
                            conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_X1);
                        }
                        else {
                            conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_X1);
                        }
                    }

                    if ((changedButtons & MotionEvent.BUTTON_FORWARD) != 0) {
                        if ((buttonState & MotionEvent.BUTTON_FORWARD) != 0) {
                            conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_X2);
                        }
                        else {
                            conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_X2);
                        }
                    }
                }

                // Handle stylus presses
                if (event.getPointerCount() == 1 && event.getActionIndex() == 0) {
                    if (event.getActionMasked() == MotionEvent.ACTION_DOWN) {
                        if (event.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS) {
                            lastAbsTouchDownTime = event.getEventTime();
                            lastAbsTouchDownX = event.getX(0);
                            lastAbsTouchDownY = event.getY(0);

                            // Stylus is left click
                            conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_LEFT);
                        } else if (event.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER) {
                            lastAbsTouchDownTime = event.getEventTime();
                            lastAbsTouchDownX = event.getX(0);
                            lastAbsTouchDownY = event.getY(0);

                            // Eraser is right click
                            conn.sendMouseButtonDown(MouseButtonPacket.BUTTON_RIGHT);
                        }
                    }
                    else if (event.getActionMasked() == MotionEvent.ACTION_UP || event.getActionMasked() == MotionEvent.ACTION_CANCEL) {
                        if (event.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS) {
                            lastAbsTouchUpTime = event.getEventTime();
                            lastAbsTouchUpX = event.getX(0);
                            lastAbsTouchUpY = event.getY(0);

                            // Stylus is left click
                            conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_LEFT);
                        } else if (event.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER) {
                            lastAbsTouchUpTime = event.getEventTime();
                            lastAbsTouchUpX = event.getX(0);
                            lastAbsTouchUpY = event.getY(0);

                            // Eraser is right click
                            conn.sendMouseButtonUp(MouseButtonPacket.BUTTON_RIGHT);
                        }
                    }
                }

                lastButtonState = buttonState;
            }
            // This case is for fingers
            else
            {
                if (virtualController != null &&
                        (virtualController.getControllerMode() == VirtualController.ControllerMode.MoveButtons ||
                         virtualController.getControllerMode() == VirtualController.ControllerMode.ResizeButtons)) {
                    // Ignore presses when the virtual controller is being configured
                    return true;
                }

                // If this is the parent view, we'll offset our coordinates to appear as if they
                // are relative to the StreamView like our StreamView touch events are.
                float xOffset, yOffset;
                if (view != streamView && !prefConfig.touchscreenTrackpad) {
                    xOffset = -streamView.getX();
                    yOffset = -streamView.getY();
                }
                else {
                    xOffset = 0.f;
                    yOffset = 0.f;
                }

                int actionIndex = event.getActionIndex();

                int eventX = (int)(event.getX(actionIndex) + xOffset);
                int eventY = (int)(event.getY(actionIndex) + yOffset);

                // Special handling for 3 finger gesture
                if (event.getActionMasked() == MotionEvent.ACTION_POINTER_DOWN &&
                        event.getPointerCount() == 3) {
                    // Three fingers down
                    threeFingerDownTime = event.getEventTime();

                    // Cancel the first and second touches to avoid
                    // erroneous events
                    for (TouchContext aTouchContext : touchContextMap) {
                        aTouchContext.cancelTouch();
                    }

                    return true;
                }

                // Route finger touch through native multi-touch (independent from the PC mouse cursor
                // on Moonlight Hub's Sunshine), and block legacy mouse-emulation fallback when HWC cursor is active.
                if (!prefConfig.touchscreenTrackpad && trySendTouchEvent(view, event)) {
                    return true;
                }
                if (HardwareCursorOverlay.isExternalCursorActive()) {
                    if ((event.getActionMasked() == MotionEvent.ACTION_UP ||
                         event.getActionMasked() == MotionEvent.ACTION_POINTER_UP) &&
                            event.getPointerCount() == 1 &&
                            (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU || (event.getFlags() & MotionEvent.FLAG_CANCELED) == 0) &&
                            event.getEventTime() - threeFingerDownTime < THREE_FINGER_TAP_THRESHOLD) {
                        toggleKeyboard();
                    }
                    return true;
                }

                TouchContext context = getTouchContext(actionIndex);
                if (context == null) {
                    return false;
                }

                switch (event.getActionMasked())
                {
                case MotionEvent.ACTION_POINTER_DOWN:
                case MotionEvent.ACTION_DOWN:
                    for (TouchContext touchContext : touchContextMap) {
                        touchContext.setPointerCount(event.getPointerCount());
                    }
                    context.touchDownEvent(eventX, eventY, event.getEventTime(), true);
                    break;
                case MotionEvent.ACTION_POINTER_UP:
                case MotionEvent.ACTION_UP:
                    if (event.getPointerCount() == 1 &&
                            (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU || (event.getFlags() & MotionEvent.FLAG_CANCELED) == 0)) {
                        // All fingers up
                        if (event.getEventTime() - threeFingerDownTime < THREE_FINGER_TAP_THRESHOLD) {
                            // This is a 3 finger tap to bring up the keyboard
                            toggleKeyboard();
                            return true;
                        }
                    }

                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && (event.getFlags() & MotionEvent.FLAG_CANCELED) != 0) {
                        context.cancelTouch();
                    }
                    else {
                        context.touchUpEvent(eventX, eventY, event.getEventTime());
                    }

                    for (TouchContext touchContext : touchContextMap) {
                        touchContext.setPointerCount(event.getPointerCount() - 1);
                    }
                    if (actionIndex == 0 && event.getPointerCount() > 1 && !context.isCancelled()) {
                        // The original secondary touch now becomes primary
                        context.touchDownEvent(
                                (int)(event.getX(1) + xOffset),
                                (int)(event.getY(1) + yOffset),
                                event.getEventTime(), false);
                    }
                    break;
                case MotionEvent.ACTION_MOVE:
                    // ACTION_MOVE is special because it always has actionIndex == 0
                    // We'll call the move handlers for all indexes manually

                    // First process the historical events
                    for (int i = 0; i < event.getHistorySize(); i++) {
                        for (TouchContext aTouchContextMap : touchContextMap) {
                            if (aTouchContextMap.getActionIndex() < event.getPointerCount())
                            {
                                aTouchContextMap.touchMoveEvent(
                                        (int)(event.getHistoricalX(aTouchContextMap.getActionIndex(), i) + xOffset),
                                        (int)(event.getHistoricalY(aTouchContextMap.getActionIndex(), i) + yOffset),
                                        event.getHistoricalEventTime(i));
                            }
                        }
                    }

                    // Now process the current values
                    for (TouchContext aTouchContextMap : touchContextMap) {
                        if (aTouchContextMap.getActionIndex() < event.getPointerCount())
                        {
                            aTouchContextMap.touchMoveEvent(
                                    (int)(event.getX(aTouchContextMap.getActionIndex()) + xOffset),
                                    (int)(event.getY(aTouchContextMap.getActionIndex()) + yOffset),
                                    event.getEventTime());
                        }
                    }
                    break;
                case MotionEvent.ACTION_CANCEL:
                    for (TouchContext aTouchContext : touchContextMap) {
                        aTouchContext.cancelTouch();
                        aTouchContext.setPointerCount(0);
                    }
                    break;
                default:
                    return false;
                }
            }

            // Handled a known source
            return true;
        }

        // Unknown class
        return false;
    }

    @Override
    public boolean onGenericMotionEvent(MotionEvent event) {
        return handleMotionEvent(null, event) || super.onGenericMotionEvent(event);

    }

    private void updateMousePosition(View touchedView, MotionEvent event) {
        // X and Y are already relative to the provided view object
        float eventX, eventY;

        // For our StreamView itself, we can use the coordinates unmodified.
        if (touchedView == streamView) {
            eventX = event.getX(0);
            eventY = event.getY(0);
        }
        else {
            // For the containing background view, we must subtract the origin
            // of the StreamView to get video-relative coordinates.
            eventX = event.getX(0) - streamView.getX();
            eventY = event.getY(0) - streamView.getY();
        }

        if (event.getPointerCount() == 1 && event.getActionIndex() == 0 &&
                (event.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER ||
                event.getToolType(0) == MotionEvent.TOOL_TYPE_STYLUS))
        {
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                case MotionEvent.ACTION_HOVER_ENTER:
                case MotionEvent.ACTION_HOVER_EXIT:
                case MotionEvent.ACTION_HOVER_MOVE:
                    if (event.getEventTime() - lastAbsTouchUpTime <= STYLUS_UP_DEAD_ZONE_DELAY &&
                            Math.sqrt(Math.pow(eventX - lastAbsTouchUpX, 2) + Math.pow(eventY - lastAbsTouchUpY, 2)) <= STYLUS_UP_DEAD_ZONE_RADIUS) {
                        // Enforce a small deadzone between touch up and hover or touch down to allow more precise double-clicking
                        return;
                    }
                    break;

                case MotionEvent.ACTION_MOVE:
                case MotionEvent.ACTION_UP:
                    if (event.getEventTime() - lastAbsTouchDownTime <= STYLUS_DOWN_DEAD_ZONE_DELAY &&
                            Math.sqrt(Math.pow(eventX - lastAbsTouchDownX, 2) + Math.pow(eventY - lastAbsTouchDownY, 2)) <= STYLUS_DOWN_DEAD_ZONE_RADIUS) {
                        // Enforce a small deadzone between touch down and move or touch up to allow more precise double-clicking
                        return;
                    }
                    break;
            }
        }

        // We may get values slightly outside our view region on ACTION_HOVER_ENTER and ACTION_HOVER_EXIT.
        // Normalize these to the view size. We can't just drop them because we won't always get an event
        // right at the boundary of the view, so dropping them would result in our cursor never really
        // reaching the sides of the screen.
        eventX = Math.min(Math.max(eventX, 0), streamView.getWidth());
        eventY = Math.min(Math.max(eventY, 0), streamView.getHeight());

        conn.sendMousePosition((short)eventX, (short)eventY, (short)streamView.getWidth(), (short)streamView.getHeight());
    }

    @Override
    public boolean onGenericMotion(View view, MotionEvent event) {
        return handleMotionEvent(view, event);
    }

    @SuppressLint("ClickableViewAccessibility")
    @Override
    public boolean onTouch(View view, MotionEvent event) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP) {
            if (event.getAction() == MotionEvent.ACTION_DOWN) {
                // Tell the OS not to buffer input events for us
                //
                // NB: This is still needed even when we call the newer requestUnbufferedDispatch()!
                view.requestUnbufferedDispatch(event);
            }
        }

        return handleMotionEvent(view, event);
    }

    @Override
    public void stageStarting(final String stage) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (spinner != null) {
                    spinner.setMessage(getResources().getString(R.string.conn_starting) + " " + stage);
                }
            }
        });
    }

    @Override
    public void stageComplete(String stage) {
    }

    private void stopConnection() {
        if (connecting || connected) {
            connecting = connected = false;
            updatePipAutoEnter();

            controllerHandler.stop();

            // Update GameManager state to indicate we're no longer in game
            UiHelper.notifyStreamEnded(this);

            // Stop may take a few hundred ms to do some network I/O to tell
            // the server we're going away and clean up. Let it run in a separate
            // thread to keep things smooth for the UI. Inside moonlight-common,
            // we prevent another thread from starting a connection before and
            // during the process of stopping this one.
            new Thread() {
                public void run() {
                    conn.stop();
                }
            }.start();
        }
    }

    @Override
    public void stageFailed(final String stage, final int portFlags, final int errorCode) {
        // Perform a connection test if the failure could be due to a blocked port
        // This does network I/O, so don't do it on the main thread.
        final int portTestResult = MoonBridge.testClientConnectivity(ServerHelper.CONNECTION_TEST_SERVER, 443, portFlags);

        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (spinner != null) {
                    spinner.dismiss();
                    spinner = null;
                }

                if (!displayedFailureDialog) {
                    displayedFailureDialog = true;
                    LimeLog.severe(stage + " failed: " + errorCode);

                    // If video initialization failed and the surface is still valid, display extra information for the user
                    if (stage.contains("video") && streamView.getHolder().getSurface().isValid()) {
                        Toast.makeText(Game.this, getResources().getText(R.string.video_decoder_init_failed), Toast.LENGTH_LONG).show();
                    }

                    String dialogText = getResources().getString(R.string.conn_error_msg) + " " + stage +" (error "+errorCode+")";

                    if (portFlags != 0) {
                        dialogText += "\n\n" + getResources().getString(R.string.check_ports_msg) + "\n" +
                                MoonBridge.stringifyPortFlags(portFlags, "\n");
                    }

                    if (portTestResult != MoonBridge.ML_TEST_RESULT_INCONCLUSIVE && portTestResult != 0)  {
                        dialogText += "\n\n" + getResources().getString(R.string.nettest_text_blocked);
                    }

                    Dialog.displayDialog(Game.this, getResources().getString(R.string.conn_error_title), dialogText, true);
                }
            }
        });
    }

    @Override
    public void connectionTerminated(final int errorCode) {
        // Perform a connection test if the failure could be due to a blocked port
        // This does network I/O, so don't do it on the main thread.
        final int portFlags = MoonBridge.getPortFlagsFromTerminationErrorCode(errorCode);
        final int portTestResult = MoonBridge.testClientConnectivity(ServerHelper.CONNECTION_TEST_SERVER,443, portFlags);

        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                // Let the display go to sleep now
                getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);

                // Stop processing controller input
                controllerHandler.stop();

                // Ungrab input
                setInputGrabState(false);

                if (!displayedFailureDialog) {
                    displayedFailureDialog = true;
                    LimeLog.severe("Connection terminated: " + errorCode);
                    stopConnection();

                    // Display the error dialog if it was an unexpected termination.
                    // Otherwise, just finish the activity immediately.
                    if (errorCode != MoonBridge.ML_ERROR_GRACEFUL_TERMINATION) {
                        String message;

                        if (portTestResult != MoonBridge.ML_TEST_RESULT_INCONCLUSIVE && portTestResult != 0) {
                            // If we got a blocked result, that supersedes any other error message
                            message = getResources().getString(R.string.nettest_text_blocked);
                        }
                        else {
                            switch (errorCode) {
                                case MoonBridge.ML_ERROR_NO_VIDEO_TRAFFIC:
                                    message = getResources().getString(R.string.no_video_received_error);
                                    break;

                                case MoonBridge.ML_ERROR_NO_VIDEO_FRAME:
                                    message = getResources().getString(R.string.no_frame_received_error);
                                    break;

                                case MoonBridge.ML_ERROR_UNEXPECTED_EARLY_TERMINATION:
                                case MoonBridge.ML_ERROR_PROTECTED_CONTENT:
                                    message = getResources().getString(R.string.early_termination_error);
                                    break;

                                case MoonBridge.ML_ERROR_FRAME_CONVERSION:
                                    message = getResources().getString(R.string.frame_conversion_error);
                                    break;

                                default:
                                    message = getResources().getString(R.string.conn_terminated_msg);
                                    break;
                            }
                        }

                        if (portFlags != 0) {
                            message += "\n\n" + getResources().getString(R.string.check_ports_msg) + "\n" +
                                    MoonBridge.stringifyPortFlags(portFlags, "\n");
                        }

                        Dialog.displayDialog(Game.this, getResources().getString(R.string.conn_terminated_title),
                                message, true);
                    }
                    else {
                        finish();
                    }
                }
            }
        });
    }

    @Override
    public void connectionStatusUpdate(final int connectionStatus) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (prefConfig.disableWarnings) {
                    return;
                }

                if (connectionStatus == MoonBridge.CONN_STATUS_POOR) {
                    if (prefConfig.bitrate > 5000) {
                        notificationOverlayView.setText(getResources().getString(R.string.slow_connection_msg));
                    }
                    else {
                        notificationOverlayView.setText(getResources().getString(R.string.poor_connection_msg));
                    }

                    requestedNotificationOverlayVisibility = View.VISIBLE;
                }
                else if (connectionStatus == MoonBridge.CONN_STATUS_OKAY) {
                    requestedNotificationOverlayVisibility = View.GONE;
                }

                if (!isHidingOverlays) {
                    notificationOverlayView.setVisibility(requestedNotificationOverlayVisibility);
                }
            }
        });
    }

    @Override
    public void connectionStarted() {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (spinner != null) {
                    spinner.dismiss();
                    spinner = null;
                }

                connected = true;
                connecting = false;
                updatePipAutoEnter();

                // Hide the mouse cursor now after a short delay.
                // Doing it before dismissing the spinner seems to be undone
                // when the spinner gets displayed. On Android Q, even now
                // is too early to capture. We will delay a second to allow
                // the spinner to dismiss before capturing.
                Handler h = new Handler();
                h.postDelayed(new Runnable() {
                    @Override
                    public void run() {
                        setInputGrabState(true);
                    }
                }, 500);

                // Keep the display on
                getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);

                // Update GameManager state to indicate we're in game
                UiHelper.notifyStreamConnected(Game.this);

                hideSystemUi(1000);
            }
        });

        // Report this shortcut being used (off the main thread to prevent ANRs)
        ComputerDetails computer = new ComputerDetails();
        computer.name = pcName;
        computer.uuid = Game.this.getIntent().getStringExtra(EXTRA_PC_UUID);
        ShortcutHelper shortcutHelper = new ShortcutHelper(this);
        shortcutHelper.reportComputerShortcutUsed(computer);
        if (appName != null) {
            // This may be null if launched from the "Resume Session" PC context menu item
            shortcutHelper.reportGameLaunched(computer, app);
        }
    }

    @Override
    public void displayMessage(final String message) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                Toast.makeText(Game.this, message, Toast.LENGTH_LONG).show();
            }
        });
    }

    @Override
    public void displayTransientMessage(final String message) {
        if (!prefConfig.disableWarnings) {
            runOnUiThread(new Runnable() {
                @Override
                public void run() {
                    Toast.makeText(Game.this, message, Toast.LENGTH_LONG).show();
                }
            });
        }
    }

    @Override
    public void rumble(short controllerNumber, short lowFreqMotor, short highFreqMotor) {
        LimeLog.info(String.format((Locale)null, "Rumble on gamepad %d: %04x %04x", controllerNumber, lowFreqMotor, highFreqMotor));

        controllerHandler.handleRumble(controllerNumber, lowFreqMotor, highFreqMotor);
    }

    @Override
    public void rumbleTriggers(short controllerNumber, short leftTrigger, short rightTrigger) {
        LimeLog.info(String.format((Locale)null, "Rumble on gamepad triggers %d: %04x %04x", controllerNumber, leftTrigger, rightTrigger));

        controllerHandler.handleRumbleTriggers(controllerNumber, leftTrigger, rightTrigger);
    }

    @Override
    public void setHdrMode(boolean enabled, byte[] hdrMetadata) {
        LimeLog.info("Display HDR mode: " + (enabled ? "enabled" : "disabled"));
        decoderRenderer.setHdrMode(enabled, hdrMetadata);
    }

    @Override
    public void setMotionEventState(short controllerNumber, byte motionType, short reportRateHz) {
        controllerHandler.handleSetMotionEventState(controllerNumber, motionType, reportRateHz);
    }

    @Override
    public void setControllerLED(short controllerNumber, byte r, byte g, byte b) {
        controllerHandler.handleSetControllerLED(controllerNumber, r, g, b);
    }

    @Override
    public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) {
        if (!surfaceCreated) {
            throw new IllegalStateException("Surface changed before creation!");
        }

        HardwareCursorOverlay.onSurfaceReady();

        if (!attemptedConnection) {
            attemptedConnection = true;

            // Update GameManager state to indicate we're "loading" while connecting
            UiHelper.notifyStreamConnecting(Game.this);

            decoderRenderer.setRenderTarget(holder);
            conn.start(new AndroidAudioRenderer(Game.this, prefConfig.enableAudioFx),
                    decoderRenderer,
                    createGenListener(activeConnGeneration, currentHostIp, isUsingUsbTransport, false));
        }
    }

    @Override
    public void surfaceCreated(SurfaceHolder holder) {
        float desiredFrameRate;

        surfaceCreated = true;

        // Android will pick the lowest matching refresh rate for a given frame rate value, so we want
        // to report the true FPS value if refresh rate reduction is enabled. We also report the true
        // FPS value if there's no suitable matching refresh rate. In that case, Android could try to
        // select a lower refresh rate that avoids uneven pull-down (ex: 30 Hz for a 60 FPS stream on
        // a display that maxes out at 50 Hz).
        if (mayReduceRefreshRate() || desiredRefreshRate < prefConfig.fps) {
            desiredFrameRate = prefConfig.fps;
        }
        else {
            // Otherwise, we will pretend that our frame rate matches the refresh rate we picked in
            // prepareDisplayForRendering(). This will usually be the highest refresh rate that our
            // frame rate evenly divides into, which ensures the lowest possible display latency.
            desiredFrameRate = desiredRefreshRate;
        }

        // Tell the OS about our frame rate to allow it to adapt the display refresh rate appropriately
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            // We want to change frame rate even if it's not seamless, since prepareDisplayForRendering()
            // will not set the display mode on S+ if it only differs by the refresh rate. It depends
            // on us to trigger the frame rate switch here.
            holder.getSurface().setFrameRate(desiredFrameRate,
                    Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE,
                    Surface.CHANGE_FRAME_RATE_ALWAYS);
        }
        else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            holder.getSurface().setFrameRate(desiredFrameRate,
                    Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE);
        }
    }

    @Override
    public void surfaceDestroyed(SurfaceHolder holder) {
        HardwareCursorOverlay.onSurfaceGone();

        if (!surfaceCreated) {
            throw new IllegalStateException("Surface destroyed before creation!");
        }

        if (attemptedConnection) {
            // Let the decoder know immediately that the surface is gone
            decoderRenderer.prepareForStop();

            if (connected) {
                stopConnection();
            }
        }
    }

    @Override
    public void mouseMove(int deltaX, int deltaY) {
        if (HardwareCursorOverlay.isExternalCursorActive()) return;
        conn.sendMouseMove((short) deltaX, (short) deltaY);
    }

    @Override
    public void mouseButtonEvent(int buttonId, boolean down) {
        if (HardwareCursorOverlay.isExternalCursorActive()) return;
        byte buttonIndex;

        switch (buttonId)
        {
        case EvdevListener.BUTTON_LEFT:
            buttonIndex = MouseButtonPacket.BUTTON_LEFT;
            break;
        case EvdevListener.BUTTON_MIDDLE:
            buttonIndex = MouseButtonPacket.BUTTON_MIDDLE;
            break;
        case EvdevListener.BUTTON_RIGHT:
            buttonIndex = MouseButtonPacket.BUTTON_RIGHT;
            break;
        case EvdevListener.BUTTON_X1:
            buttonIndex = MouseButtonPacket.BUTTON_X1;
            break;
        case EvdevListener.BUTTON_X2:
            buttonIndex = MouseButtonPacket.BUTTON_X2;
            break;
        default:
            LimeLog.warning("Unhandled button: "+buttonId);
            return;
        }

        if (down) {
            conn.sendMouseButtonDown(buttonIndex);
        }
        else {
            conn.sendMouseButtonUp(buttonIndex);
        }
    }

    @Override
    public void mouseVScroll(byte amount) {
        if (HardwareCursorOverlay.isExternalCursorActive()) return;
        conn.sendMouseScroll(amount);
    }

    @Override
    public void mouseHScroll(byte amount) {
        if (HardwareCursorOverlay.isExternalCursorActive()) return;
        conn.sendMouseHScroll(amount);
    }

    @Override
    public void keyboardEvent(boolean buttonDown, short keyCode) {
        short keyMap = keyboardTranslator.translate(keyCode, -1);
        if (keyMap != 0) {
            // handleSpecialKeys() takes the Android keycode
            if (handleSpecialKeys(keyCode, buttonDown)) {
                return;
            }

            if (buttonDown) {
                conn.sendKeyboardInput(keyMap, KeyboardPacket.KEY_DOWN, getModifierState(), (byte)0);
            }
            else {
                conn.sendKeyboardInput(keyMap, KeyboardPacket.KEY_UP, getModifierState(), (byte)0);
            }
        }
    }

    @Override
    public void onSystemUiVisibilityChange(int visibility) {
        // Don't do anything if we're not connected
        if (!connected) {
            return;
        }

        // This flag is set for all devices
        if ((visibility & View.SYSTEM_UI_FLAG_FULLSCREEN) == 0) {
            hideSystemUi(2000);
        }
        // This flag is only set on 4.4+
        else if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.KITKAT &&
                 (visibility & View.SYSTEM_UI_FLAG_HIDE_NAVIGATION) == 0) {
            hideSystemUi(2000);
        }
        // This flag is only set before 4.4+
        else if (android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.KITKAT &&
                 (visibility & View.SYSTEM_UI_FLAG_LOW_PROFILE) == 0) {
            hideSystemUi(2000);
        }
    }

    @Override
    public void onPerfUpdate(final String text) {
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                performanceOverlayView.setText(text);
            }
        });
    }

    @Override
    public void onUsbPermissionPromptStarting() {
        // Disable PiP auto-enter while the USB permission prompt is on-screen. This prevents
        // us from entering PiP while the user is interacting with the OS permission dialog.
        suppressPipRefCount++;
        updatePipAutoEnter();
    }

    @Override
    public void onUsbPermissionPromptCompleted() {
        suppressPipRefCount--;
        updatePipAutoEnter();
    }

    @Override
    public boolean onKey(View view, int keyCode, KeyEvent keyEvent) {
        switch (keyEvent.getAction()) {
            case KeyEvent.ACTION_DOWN:
                return handleKeyDown(keyEvent);
            case KeyEvent.ACTION_UP:
                return handleKeyUp(keyEvent);
            case KeyEvent.ACTION_MULTIPLE:
                return handleKeyMultiple(keyEvent);
            default:
                return false;
        }
    }
}
