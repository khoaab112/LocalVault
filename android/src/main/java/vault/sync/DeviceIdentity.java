package vault.sync;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;
import android.provider.Settings;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Locale;
import java.util.UUID;
import org.json.JSONException;
import org.json.JSONObject;

final class DeviceIdentity {
    private final Context context;
    private final SharedPreferences prefs;
    private final String key;

    DeviceIdentity(Context context) {
        this.context = context;
        prefs = context.getSharedPreferences("vault", Context.MODE_PRIVATE);
        key = deviceKey(context, prefs);
    }

    private static synchronized String deviceKey(Context context, SharedPreferences prefs) {
        String saved = prefs.getString("deviceKey", null);
        if (saved != null) return saved;
        String id = null;
        try {
            id = Settings.Secure.getString(context.getContentResolver(), Settings.Secure.ANDROID_ID);
        } catch (SecurityException ignored) {}
        if (id == null || id.isEmpty() || "9774d56d682e549c".equals(id)) id = UUID.randomUUID().toString();
        try {
            byte[] input = ("LocalVault Sync/device/v1/" + id).getBytes(StandardCharsets.UTF_8);
            String hash = Lan.hex(MessageDigest.getInstance("SHA-256").digest(input));
            prefs.edit().putString("deviceKey", hash).apply();
            return hash;
        } catch (NoSuchAlgorithmException e) {
            throw new IllegalStateException(e);
        }
    }

    String code() {
        return (key.substring(0,4) + "-" + key.substring(4,8)).toUpperCase(Locale.ROOT);
    }

    private static String clean(String value) {
        if (value == null) return "";
        String text = value.replaceAll("[\\p{Cntrl}\\u202a-\\u202e\\u2066-\\u2069]", "").trim();
        return text.substring(0, text.offsetByCodePoints(0, Math.min(48, text.codePointCount(0, text.length()))));
    }

    String model() {
        String model = clean(Build.MODEL);
        if (model.equalsIgnoreCase("23116PN5BC") && Build.MANUFACTURER.equalsIgnoreCase("Xiaomi"))
            return "Xiaomi 14 Pro";
        if (model.startsWith("sdk_gphone")) return "Máy ảo Android";
        String brand = clean(Build.MANUFACTURER);
        return model.regionMatches(true, 0, brand, 0, brand.length()) ? model : clean(brand + " " + model);
    }

    String systemName() {
        String name = "";
        try {
            name = clean(Settings.Global.getString(context.getContentResolver(), Settings.Global.DEVICE_NAME));
        } catch (SecurityException ignored) {}
        return name.isEmpty() || name.equalsIgnoreCase(Build.MODEL) || name.equalsIgnoreCase("Android")
            ? model() : name;
    }

    String name() {
        String custom = clean(prefs.getString("deviceAlias", ""));
        return custom.isEmpty() ? systemName() : custom;
    }

    String installation() {
        String value = prefs.getString("usbInstallation", null);
        if (value != null && value.matches("[0-9a-f]{32}")) return value;
        value = UUID.randomUUID().toString().replace("-", "");
        prefs.edit().putString("usbInstallation", value).apply();
        return value;
    }

    JSONObject json() throws JSONException {
        return new JSONObject().put("deviceKey", key).put("name", name()).put("model", model()).put("installation", installation());
    }
}
