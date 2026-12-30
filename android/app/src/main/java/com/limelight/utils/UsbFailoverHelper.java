package com.limelight.utils;

import android.content.Context;
import android.content.SharedPreferences;
import android.util.Log;

import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.util.Enumeration;
import java.util.Locale;

/**
 * Helper for silent USB <-> Wi-Fi transport failover inside Game activity.
 * Persists fallback Wi-Fi host and last USB host in SharedPreferences ("mhub_transport").
 */
public final class UsbFailoverHelper {
    private static final String TAG = "MHubTransport";
    private static final String PREFS_NAME = "mhub_transport";
    private static final String KEY_FALLBACK_WIFI_HOST = "fallback_wifi_host";
    private static final String KEY_LAST_USB_HOST = "last_usb_host";

    private UsbFailoverHelper() {}

    public static boolean isPrivateIpv4(String ip) {
        if (ip == null) return false;
        String s = ip.trim();
        String[] parts = s.split("\\.");
        if (parts.length != 4) return false;
        int[] oct = new int[4];
        try {
            for (int i = 0; i < 4; i++) {
                if (parts[i].isEmpty() || parts[i].length() > 3) return false;
                oct[i] = Integer.parseInt(parts[i]);
                if (oct[i] < 0 || oct[i] > 255) return false;
            }
        } catch (NumberFormatException e) {
            return false;
        }
        if (oct[0] == 10) return true;
        if (oct[0] == 192 && oct[1] == 168) return true;
        if (oct[0] == 172 && oct[1] >= 16 && oct[1] <= 31) return true;
        return false;
    }

    private static boolean isExcludedName(String lowerName) {
        return lowerName.startsWith("wlan")
                || lowerName.startsWith("rmnet")
                || lowerName.equals("lo")
                || lowerName.startsWith("dummy");
    }

    private static boolean isUsbLikeName(String lowerName) {
        return lowerName.startsWith("rndis")
                || lowerName.startsWith("ncm")
                || lowerName.startsWith("usb")
                || lowerName.startsWith("eth");
    }

    private static boolean isStrictUsbName(String lowerName) {
        return lowerName.startsWith("rndis")
                || lowerName.startsWith("ncm")
                || lowerName.startsWith("usb");
    }

    private static boolean sameSlash24(byte[] a, byte[] b) {
        if (a == null || b == null || a.length != 4 || b.length != 4) return false;
        return a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
    }

    private static byte[] parseIpv4Bytes(String ip) {
        if (!isPrivateIpv4(ip)) return null;
        String[] parts = ip.trim().split("\\.");
        byte[] out = new byte[4];
        for (int i = 0; i < 4; i++) {
            out[i] = (byte) Integer.parseInt(parts[i]);
        }
        return out;
    }

    /**
     * Returns true if hostIp shares a /24 subnet with an UP USB/Ethernet interface
     * (rndis*, ncm*, usb*, eth*; excludes wlan*, rmnet*, lo, dummy*).
     */
    public static boolean isActiveUsbInterfaceAddress(String hostIp) {
        byte[] target = parseIpv4Bytes(hostIp);
        if (target == null) return false;
        try {
            Enumeration<NetworkInterface> ifaces = NetworkInterface.getNetworkInterfaces();
            if (ifaces == null) return false;
            while (ifaces.hasMoreElements()) {
                NetworkInterface nif = ifaces.nextElement();
                String name = nif.getName();
                if (name == null) continue;
                String lower = name.toLowerCase(Locale.US);
                if (isExcludedName(lower) || !isUsbLikeName(lower)) continue;
                if (!nif.isUp()) continue;
                Enumeration<InetAddress> addrs = nif.getInetAddresses();
                while (addrs.hasMoreElements()) {
                    InetAddress addr = addrs.nextElement();
                    if (addr instanceof Inet4Address && !addr.isLoopbackAddress()) {
                        if (sameSlash24(addr.getAddress(), target)) {
                            return true;
                        }
                    }
                }
            }
        } catch (Throwable t) {
            Log.w(TAG, "isActiveUsbInterfaceAddress error: " + t.getMessage());
        }
        return false;
    }

    /**
     * Returns true if any rndis*, ncm*, or usb* interface is UP with a non-loopback IPv4.
     */
    public static boolean hasActiveUsbNetwork() {
        try {
            Enumeration<NetworkInterface> ifaces = NetworkInterface.getNetworkInterfaces();
            if (ifaces == null) return false;
            while (ifaces.hasMoreElements()) {
                NetworkInterface nif = ifaces.nextElement();
                String name = nif.getName();
                if (name == null) continue;
                String lower = name.toLowerCase(Locale.US);
                if (isExcludedName(lower) || !isStrictUsbName(lower)) continue;
                if (!nif.isUp()) continue;
                Enumeration<InetAddress> addrs = nif.getInetAddresses();
                while (addrs.hasMoreElements()) {
                    InetAddress addr = addrs.nextElement();
                    if (addr instanceof Inet4Address && !addr.isLoopbackAddress()) {
                        return true;
                    }
                }
            }
        } catch (Throwable t) {
            Log.w(TAG, "hasActiveUsbNetwork error: " + t.getMessage());
        }
        return false;
    }

    public static String getFallbackWifiHost(Context ctx) {
        if (ctx == null) return null;
        SharedPreferences sp = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        String val = sp.getString(KEY_FALLBACK_WIFI_HOST, null);
        return isPrivateIpv4(val) ? val.trim() : null;
    }

    public static void saveFallbackWifiHost(Context ctx, String hostIp) {
        if (ctx == null || !isPrivateIpv4(hostIp)) return;
        String clean = hostIp.trim();
        SharedPreferences sp = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        String prev = sp.getString(KEY_FALLBACK_WIFI_HOST, null);
        if (!clean.equals(prev)) {
            sp.edit().putString(KEY_FALLBACK_WIFI_HOST, clean).apply();
            Log.i(TAG, "Saved fallback_wifi_host=" + clean);
        }
    }

    public static String getLastUsbHost(Context ctx) {
        if (ctx == null) return null;
        SharedPreferences sp = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        String val = sp.getString(KEY_LAST_USB_HOST, null);
        return isPrivateIpv4(val) ? val.trim() : null;
    }

    public static void saveLastUsbHost(Context ctx, String hostIp) {
        if (ctx == null || !isPrivateIpv4(hostIp)) return;
        String clean = hostIp.trim();
        SharedPreferences sp = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        String prev = sp.getString(KEY_LAST_USB_HOST, null);
        if (!clean.equals(prev)) {
            sp.edit().putString(KEY_LAST_USB_HOST, clean).apply();
            Log.i(TAG, "Saved last_usb_host=" + clean);
        }
    }
}
