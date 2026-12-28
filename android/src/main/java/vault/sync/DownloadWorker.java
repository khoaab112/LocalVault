package vault.sync;

import android.content.*;
import android.database.Cursor;
import android.net.Uri;
import android.os.*;
import android.provider.MediaStore;
import android.webkit.MimeTypeMap;
import org.json.*;
import javax.net.ssl.HttpsURLConnection;
import java.io.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;
import android.content.pm.PackageManager;
import static android.Manifest.permission.*;

import static android.provider.MediaStore.MediaColumns.*;

final class DownloadWorker {
    static final String ALBUM_RELATIVE_PATH = Environment.DIRECTORY_PICTURES + "/LocalVault/";
    static final long STORAGE_RESERVE_BYTES = 50L * 1024 * 1024;

    record LiveState(
        String jobId,
        String status,
        int done,
        int total,
        int failed,
        long receivedBytes,
        long totalBytes,
        double speed,
        String currentName,
        String lastError
    ) {}

    static volatile LiveState live;
    static volatile JSONObject currentJob;
    static final Set<String> activeDownloadHashes = ConcurrentHashMap.newKeySet();
    static final Set<String> failedDownloadHashes = ConcurrentHashMap.newKeySet();
    static final Set<String> completedDownloadHashes = ConcurrentHashMap.newKeySet();
    static volatile long lastDownloadCompletedAt;
    static volatile int lastDownloadCompletedCount;

    static boolean hasFullMediaReadPermission(Context c) {
        if (Build.VERSION.SDK_INT >= 33) {
            return c.checkSelfPermission(READ_MEDIA_IMAGES) == PackageManager.PERMISSION_GRANTED
                && c.checkSelfPermission(READ_MEDIA_VIDEO) == PackageManager.PERMISSION_GRANTED;
        }
        return c.checkSelfPermission(READ_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED;
    }

    // Shared bounded MediaStore SHA-256 cache used by DownloadWorker, UsbDownloadReceiver, and LibraryTabView.
    static final ConcurrentHashMap<String, String> HASH_CACHE = new ConcurrentHashMap<>();

    static void cacheHash(String cacheKey, String sha256) {
        if (cacheKey == null || sha256 == null) return;
        if (HASH_CACHE.size() > 8000) HASH_CACHE.clear();
        HASH_CACHE.put(cacheKey, sha256.toLowerCase(Locale.ROOT));
    }

    static Set<String> findExistingHashesOnDevice(Context ctx, Map<String, Long> shaToSize) {
        Set<String> matched = new HashSet<>();
        if (shaToSize == null || shaToSize.isEmpty() || !hasFullMediaReadPermission(ctx)) return matched;
        Set<Long> wantedSizes = new HashSet<>(shaToSize.values());
        Set<String> wantedHashes = new HashSet<>();
        for (String h : shaToSize.keySet()) wantedHashes.add(h.toLowerCase(Locale.ROOT));
        ContentResolver resolver = ctx.getContentResolver();
        byte[] buf = new byte[128 * 1024];
        String[] cols = {_ID, SIZE, DATE_MODIFIED, VOLUME_NAME, MediaStore.Files.FileColumns.MEDIA_TYPE};
        boolean canRequireOriginal = ctx.checkSelfPermission(ACCESS_MEDIA_LOCATION) == PackageManager.PERMISSION_GRANTED;
        try (Cursor c = resolver.query(
                MediaStore.Files.getContentUri("external"),
                cols,
                "media_type IN (1,3) AND is_pending=0 AND _size>0",
                null,
                null)) {
            if (c == null) return matched;
            while (c.moveToNext()) {
                long sz = c.getLong(1);
                if (!wantedSizes.contains(sz)) continue;
                long id = c.getLong(0);
                long mod = c.getLong(2);
                String vol = c.getString(3);
                int mt = c.getInt(4);
                String cacheKey = vol + "/" + id + ":" + sz + ":" + mod;
                String hash = HASH_CACHE.get(cacheKey);
                if (hash == null) {
                    Uri base = mt == 1
                        ? MediaStore.Images.Media.getContentUri(vol)
                        : MediaStore.Video.Media.getContentUri(vol);
                    Uri uri = ContentUris.withAppendedId(base, id);
                    if (canRequireOriginal) {
                        uri = MediaStore.setRequireOriginal(uri);
                    }
                    try (InputStream in = resolver.openInputStream(uri)) {
                        if (in == null) continue;
                        MessageDigest md = MessageDigest.getInstance("SHA-256");
                        long total = 0;
                        int n;
                        while ((n = in.read(buf)) > 0) {
                            md.update(buf, 0, n);
                            total += n;
                            if (total > sz) break;
                        }
                        if (total == sz) {
                            hash = Lan.hex(md.digest());
                            cacheHash(cacheKey, hash);
                        }
                    } catch (Exception ignored) {}
                }
                if (hash != null && wantedHashes.contains(hash)) {
                    matched.add(hash);
                    if (matched.size() == wantedHashes.size()) break;
                }
            }
        } catch (Exception ignored) {}
        return matched;
    }

    private final SyncService service;
    private final SharedPreferences prefs;
    private final Object ackLock = new Object();

    DownloadWorker(SyncService service, SharedPreferences prefs) {
        this.service = service;
        this.prefs = prefs;
    }

    private static String receiveAllowedKey(SharedPreferences prefs) {
        String pin = prefs.getString("pin", "");
        if (!pin.isEmpty()) return "receiveAllowed:" + pin;
        String usbTrusted = prefs.getString("usbTrusted", "");
        if (!usbTrusted.isEmpty()) return "receiveAllowed:usb:" + usbTrusted;
        return null;
    }

    static boolean isReceiveAllowed(SharedPreferences prefs) {
        String key = receiveAllowedKey(prefs);
        if (key == null) return false;
        if (prefs.contains(key)) return prefs.getBoolean(key, false);
        String usbTrusted = prefs.getString("usbTrusted", "");
        if (!usbTrusted.isEmpty()) {
            return prefs.getBoolean("receiveAllowed:usb:" + usbTrusted, false);
        }
        return false;
    }

    static void setReceiveAllowed(SharedPreferences prefs, boolean allowed) {
        String pin = prefs.getString("pin", "");
        String usbTrusted = prefs.getString("usbTrusted", "");
        if (pin.isEmpty() && usbTrusted.isEmpty()) return;
        SharedPreferences.Editor ed = prefs.edit();
        if (!pin.isEmpty()) ed.putBoolean("receiveAllowed:" + pin, allowed);
        if (!usbTrusted.isEmpty()) ed.putBoolean("receiveAllowed:usb:" + usbTrusted, allowed);
        ed.apply();
    }

    static long freeStorageBytes() {
        try {
            StatFs stat = new StatFs(Environment.getExternalStorageDirectory().getPath());
            return stat.getAvailableBytes();
        } catch (Exception e) {
            return -1L;
        }
    }

    static void requestControl(SharedPreferences prefs, String jobId, String action) {
        try {
            prefs.edit().putString("dlControl", new JSONObject()
                .put("jobId", jobId)
                .put("action", action)
                .toString()).apply();
        } catch (JSONException ignored) {}
    }

    private boolean hasPendingControl() {
        return prefs.contains("dlControl");
    }

    void processPendingControl(Lan lan) throws Exception {
        String raw = prefs.getString("dlControl", null);
        if (raw == null) return;
        JSONObject cmd = new JSONObject(raw);
        String jobId = cmd.getString("jobId");
        String action = cmd.getString("action");
        lan.post("download/control", new JSONObject().put("jobId", jobId).put("action", action));
        if (raw.equals(prefs.getString("dlControl", null))) {
            prefs.edit().remove("dlControl").apply();
        }
        if ("pause".equals(action)) {
            service.event("Tạm dừng tải về điện thoại", "pause", 0, 0, 0);
            service.notifyDownload("LocalVault Sync · Đã tạm dừng tải về", "Nhấn để tiếp tục tải tệp vào Album LocalVault", 0, 0, false, false, false);
        } else if ("cancel".equals(action)) {
            service.event("Đã hủy tải về điện thoại", "info", 0, 0, 0);
            prefs.edit().remove("hasPendingDownload").apply();
            service.cancelDownloadNotification();
            live = null;
        }
        SyncService.dirty = true;
    }

    void flushPendingAcks(Lan lan) throws Exception {
        List<JSONObject> snapshot = new ArrayList<>();
        synchronized (ackLock) {
            JSONArray arr = new JSONArray(prefs.getString("dlPendingAcks", "[]"));
            if (arr.length() == 0) return;
            for (int i = 0; i < arr.length(); i++) {
                snapshot.add(arr.getJSONObject(i));
            }
        }
        int sentCount = 0;
        try {
            for (JSONObject ack : snapshot) {
                lan.post("download/ack", ack);
                sentCount++;
            }
        } finally {
            if (sentCount > 0) {
                synchronized (ackLock) {
                    try {
                        JSONArray current = new JSONArray(prefs.getString("dlPendingAcks", "[]"));
                        JSONArray remaining = new JSONArray();
                        for (int j = sentCount; j < current.length(); j++) {
                            remaining.put(current.getJSONObject(j));
                        }
                        prefs.edit().putString("dlPendingAcks", remaining.toString()).apply();
                    } catch (JSONException ignored) {}
                }
            }
        }
    }

    void enqueueAck(JSONObject ack) {
        synchronized (ackLock) {
            try {
                JSONArray arr = new JSONArray(prefs.getString("dlPendingAcks", "[]"));
                arr.put(ack);
                prefs.edit().putString("dlPendingAcks", arr.toString()).apply();
            } catch (JSONException ignored) {}
        }
    }

    void handlePreflight(Lan lan, String preflightId) throws Exception {
        JSONObject poll = lan.post("download/preflight/poll", new JSONObject().put("preflightId", preflightId));
        if (!poll.optBoolean("active")) return;
        JSONArray items = poll.optJSONArray("items");
        Set<Long> wantedSizes = new HashSet<>();
        Set<String> wantedHashes = new HashSet<>();
        if (items != null) {
            for (int i = 0; i < items.length(); i++) {
                JSONObject it = items.getJSONObject(i);
                wantedSizes.add(it.getLong("size"));
                wantedHashes.add(it.getString("sha256").toLowerCase(Locale.ROOT));
            }
        }
        Set<String> existing = findExistingHashes(wantedSizes, wantedHashes);
        JSONArray matched = new JSONArray();
        for (String h : existing) matched.put(h);
        lan.post("download/preflight/result", new JSONObject()
            .put("preflightId", preflightId)
            .put("existingHashes", matched)
            .put("freeBytes", freeStorageBytes())
            .put("receiveAllowed", isReceiveAllowed(prefs)));
    }

    private Set<String> findExistingHashes(Set<Long> wantedSizes, Set<String> wantedHashes) {
        Set<String> matched = new HashSet<>();
        if (wantedSizes.isEmpty() || !SyncService.allowed(service)) return matched;
        ContentResolver resolver = service.getContentResolver();
        String[] cols = {_ID, SIZE, DATE_MODIFIED, VOLUME_NAME, MediaStore.Files.FileColumns.MEDIA_TYPE};
        try (Cursor c = resolver.query(
                MediaStore.Files.getContentUri("external"),
                cols,
                "media_type IN (1,3) AND is_pending=0 AND _size>0",
                null,
                null)) {
            if (c == null) return matched;
            while (c.moveToNext()) {
                long sz = c.getLong(1);
                if (!wantedSizes.contains(sz)) continue;
                long id = c.getLong(0);
                long mod = c.getLong(2);
                String vol = c.getString(3);
                int mt = c.getInt(4);
                String cacheKey = vol + "/" + id + ":" + sz + ":" + mod;
                String hash = HASH_CACHE.get(cacheKey);
                if (hash == null) {
                    Uri base = mt == 1
                        ? MediaStore.Images.Media.getContentUri(vol)
                        : MediaStore.Video.Media.getContentUri(vol);
                    Uri uri = MediaStore.setRequireOriginal(ContentUris.withAppendedId(base, id));
                    hash = computeUriSha256(resolver, uri, sz);
                    if (hash != null) {
                        cacheHash(cacheKey, hash);
                    }
                }
                if (hash != null && wantedHashes.contains(hash)) {
                    matched.add(hash);
                    if (matched.size() == wantedHashes.size()) break;
                }
            }
        } catch (Exception ignored) {}
        return matched;
    }

    record LocalMediaMatch(Uri uri, String displayName, String relativePath, String mimeType) {
        String folderLabel() {
            String p = relativePath == null ? "" : relativePath.trim();
            while (p.endsWith("/")) p = p.substring(0, p.length() - 1);
            int slash = p.lastIndexOf('/');
            return slash >= 0 ? p.substring(slash + 1) : (p.isEmpty() ? "Bộ nhớ máy" : p);
        }
    }

    static LocalMediaMatch findLocalMediaOnDevice(Context ctx, long expectedSize, String expectedSha256) {
        if (ctx == null || expectedSize <= 0 || expectedSha256 == null || expectedSha256.isEmpty()) return null;
        if (!SyncService.allowed(ctx)) return null;
        String wanted = expectedSha256.toLowerCase(Locale.ROOT);
        ContentResolver resolver = ctx.getContentResolver();
        String[] cols = {
            _ID, DISPLAY_NAME, RELATIVE_PATH, MIME_TYPE, DATE_MODIFIED, VOLUME_NAME,
            MediaStore.Files.FileColumns.MEDIA_TYPE
        };
        HashIndexStore idxStore = null;
        try (Cursor c = resolver.query(
                MediaStore.Files.getContentUri("external"),
                cols,
                "media_type IN (1,3) AND is_pending=0 AND _size=?",
                new String[]{Long.toString(expectedSize)},
                DATE_MODIFIED + " DESC")) {
            if (c == null) return null;
            while (c.moveToNext()) {
                long id = c.getLong(0);
                String name = c.getString(1);
                String relPath = c.getString(2);
                String mime = c.getString(3);
                long mod = c.getLong(4);
                String vol = c.getString(5);
                int mt = c.getInt(6);
                String sourceId = vol + "/" + id;
                String cacheKey = sourceId + ":" + expectedSize + ":" + mod;
                String hash = HASH_CACHE.get(cacheKey);
                if (hash == null) {
                    if (idxStore == null) idxStore = new HashIndexStore(ctx);
                    hash = idxStore.get(sourceId, expectedSize, mod);
                }
                Uri base = mt == 1
                    ? MediaStore.Images.Media.getContentUri(vol)
                    : MediaStore.Video.Media.getContentUri(vol);
                Uri contentUri = ContentUris.withAppendedId(base, id);
                if (hash == null) {
                    Uri origUri = MediaStore.setRequireOriginal(contentUri);
                    hash = computeUriSha256Static(resolver, origUri, expectedSize);
                    if (hash != null) {
                        cacheHash(cacheKey, hash);
                        if (idxStore != null) idxStore.put(sourceId, expectedSize, mod, hash);
                    }
                }
                if (wanted.equals(hash)) {
                    String safeMime = (mime != null && !mime.isEmpty()) ? mime : (mt == 3 ? "video/*" : "image/*");
                    // Dùng URI chuẩn content://media/external/... cho external_primary để Thư viện Xiaomi & mọi trình phát video đều nhận
                    Uri viewUri = "external_primary".equals(vol)
                        ? ContentUris.withAppendedId(mt == 1 ? MediaStore.Images.Media.EXTERNAL_CONTENT_URI : MediaStore.Video.Media.EXTERNAL_CONTENT_URI, id)
                        : contentUri;
                    return new LocalMediaMatch(viewUri, name == null ? "" : name, relPath == null ? "" : relPath, safeMime);
                }
            }
        } catch (Exception ignored) {
        } finally {
            if (idxStore != null) try { idxStore.close(); } catch (Exception ignored) {}
        }
        return null;
    }

    private static String computeUriSha256Static(ContentResolver resolver, Uri uri, long expectedSize) {
        try (InputStream in = resolver.openInputStream(uri)) {
            if (in == null) return null;
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            byte[] buf = new byte[128 * 1024];
            long total = 0;
            int n;
            while ((n = in.read(buf)) > 0) {
                md.update(buf, 0, n);
                total += n;
            }
            if (expectedSize > 0 && total != expectedSize) return null;
            return Lan.hex(md.digest());
        } catch (Exception e) {
            return null;
        }
    }

    boolean existsOnDevice(long expectedSize, String expectedSha256) {
        Set<Long> sizes = Collections.singleton(expectedSize);
        Set<String> hashes = Collections.singleton(expectedSha256.toLowerCase(Locale.ROOT));
        return !findExistingHashes(sizes, hashes).isEmpty();
    }

    private String computeUriSha256(ContentResolver resolver, Uri uri, long expectedSize) {
        try (InputStream in = resolver.openInputStream(uri)) {
            if (in == null) return null;
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            byte[] buf = new byte[128 * 1024];
            long total = 0;
            int n;
            while ((n = in.read(buf)) > 0) {
                md.update(buf, 0, n);
                total += n;
                if (total > expectedSize) return null;
            }
            if (total != expectedSize) return null;
            return Lan.hex(md.digest());
        } catch (Exception e) {
            return null;
        }
    }

    Set<String> existingAlbumDisplayNames() {
        Set<String> names = new HashSet<>();
        ContentResolver resolver = service.getContentResolver();
        String[] cols = {DISPLAY_NAME};
        try (Cursor c = resolver.query(
                MediaStore.Files.getContentUri("external"),
                cols,
                RELATIVE_PATH + " IN (?, ?) AND is_pending=0",
                new String[]{ALBUM_RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/LocalVault"},
                null)) {
            if (c != null) {
                while (c.moveToNext()) {
                    String n = c.getString(0);
                    if (n != null) names.add(n.toLowerCase(Locale.ROOT));
                }
            }
        } catch (Exception ignored) {}
        return names;
    }

    String uniqueDisplayName(String originalName, Set<String> existingLower) {
        String clean = originalName.replace('/', '_').replace('\\', '_').trim();
        if (clean.isEmpty()) clean = "localvault_media";
        if (!existingLower.contains(clean.toLowerCase(Locale.ROOT))) {
            existingLower.add(clean.toLowerCase(Locale.ROOT));
            return clean;
        }
        int dot = clean.lastIndexOf('.');
        String base = dot > 0 ? clean.substring(0, dot) : clean;
        String ext = dot > 0 ? clean.substring(dot) : "";
        for (int i = 2; i < 10000; i++) {
            String candidate = base + " (" + i + ")" + ext;
            if (!existingLower.contains(candidate.toLowerCase(Locale.ROOT))) {
                existingLower.add(candidate.toLowerCase(Locale.ROOT));
                return candidate;
            }
        }
        String fallback = base + "_" + System.currentTimeMillis() + ext;
        existingLower.add(fallback.toLowerCase(Locale.ROOT));
        return fallback;
    }

    static String inferMimeType(String fileName, int mediaType) {
        int dot = fileName.lastIndexOf('.');
        if (dot >= 0 && dot < fileName.length() - 1) {
            String ext = fileName.substring(dot + 1).toLowerCase(Locale.ROOT);
            String mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext);
            if (mime != null && !mime.isEmpty()) return mime;
            if ("heic".equals(ext) || "heif".equals(ext)) return "image/heic";
            if ("webp".equals(ext)) return "image/webp";
            if ("dng".equals(ext)) return "image/x-adobe-dng";
            if ("mov".equals(ext)) return "video/quicktime";
            if ("mkv".equals(ext)) return "video/x-matroska";
        }
        return mediaType == 1 ? "video/mp4" : "image/jpeg";
    }

    void runDownloads(Lan lan) throws Exception {
        processPendingControl(lan);
        flushPendingAcks(lan);

        JSONObject resp = lan.post("download/job", new JSONObject());
        if (!resp.optBoolean("hasJob")) {
            currentJob = null;
            live = null;
            activeDownloadHashes.clear();
            prefs.edit().remove("hasPendingDownload").apply();
            return;
        }
        JSONObject job = resp.getJSONObject("job");
        currentJob = job;
        String jobId = job.getString("id");
        String status = job.getString("status");
        String source = job.optString("source", "pc");
        boolean phoneInitiated = "browse".equals(source) || "shared".equals(source);
        int totalItems = job.getInt("totalItems");
        long totalBytes = job.getLong("totalBytes");
        int completedItems = job.getInt("completedItems");
        int skippedItems = job.getInt("skippedItems");
        int failedItems = job.getInt("failedItems");
        long completedBytes = job.getLong("completedBytes");
        boolean forceRedownload = job.optBoolean("forceRedownload", false);

        if (!"queued".equals(status) && !"running".equals(status)) {
            live = new LiveState(jobId, status, completedItems + skippedItems, totalItems, failedItems,
                completedBytes, totalBytes, 0, "", job.optString("lastError", ""));
            activeDownloadHashes.clear();
            if (!"paused".equals(status)) prefs.edit().remove("hasPendingDownload").apply();
            return;
        }

        prefs.edit().putBoolean("hasPendingDownload", true).apply();

        if (!phoneInitiated && !isReceiveAllowed(prefs)) {
            live = new LiveState(jobId, "awaiting_permission", completedItems + skippedItems, totalItems, failedItems,
                completedBytes, totalBytes, 0, "", "Chưa bật quyền nhận tệp từ PC này");
            return;
        }

        JSONArray items = resp.optJSONArray("items");
        if (items == null || items.length() == 0) {
            live = new LiveState(jobId, status, completedItems + skippedItems, totalItems, failedItems,
                completedBytes, totalBytes, 0, "", job.optString("lastError", ""));
            activeDownloadHashes.clear();
            return;
        }

        activeDownloadHashes.clear();
        for (int k = 0; k < items.length(); k++) {
            String h = items.getJSONObject(k).optString("sha256", "").toLowerCase(Locale.ROOT);
            if (!h.isEmpty()) {
                activeDownloadHashes.add(h);
                failedDownloadHashes.remove(h);
            }
        }

        service.promote("Đang tải về điện thoại");
        long startedAt = SystemClock.elapsedRealtime();
        long sessionBytes = 0;
        long lastHeartbeat = 0;
        int sessionDownloaded = 0;
        int sessionErrors = 0;
        Set<String> albumNames = existingAlbumDisplayNames();
        byte[] streamBuf = new byte[256 * 1024];

        for (int i = 0; i < items.length(); i++) {
            if (hasPendingControl()) {
                processPendingControl(lan);
                return;
            }
            if ((!phoneInitiated && !isReceiveAllowed(prefs)) || Thread.currentThread().isInterrupted()) {
                return;
            }

            JSONObject item = items.getJSONObject(i);
            int seq = item.getInt("seq");
            String sha256 = item.getString("sha256").toLowerCase(Locale.ROOT);
            String name = item.getString("name");
            long size = item.getLong("size");
            int mediaType = item.getInt("mediaType");
            long dateTakenMs = item.optLong("dateTakenMs", 0);

            int doneNow = completedItems + skippedItems;
            double speedNow = sessionBytes * 1000d / Math.max(1, SystemClock.elapsedRealtime() - startedAt);
            live = new LiveState(jobId, "running", doneNow, totalItems, failedItems,
                completedBytes, totalBytes, speedNow, name, "");
            updateNotification(doneNow, totalItems, completedBytes, totalBytes, speedNow, name);

            // 1. Check if identical copy already exists anywhere readable on device (unless user chose to redownload)
            if (!forceRedownload && existsOnDevice(size, sha256)) {
                JSONObject ack = new JSONObject()
                    .put("jobId", jobId).put("seq", seq).put("state", "skipped_existing");
                enqueueAck(ack);
                flushPendingAcks(lan);
                activeDownloadHashes.remove(sha256);
                completedDownloadHashes.add(sha256);
                skippedItems++;
                completedBytes += size;
                continue;
            }

            // 2. Check free storage before streaming
            long free = freeStorageBytes();
            if (free >= 0 && size + STORAGE_RESERVE_BYTES > free) {
                String err = "Không đủ dung lượng trống trên điện thoại";
                JSONObject ack = new JSONObject()
                    .put("jobId", jobId).put("seq", seq).put("state", "failed").put("error", err);
                enqueueAck(ack);
                flushPendingAcks(lan);
                failedItems++;
                sessionErrors++;
                live = new LiveState(jobId, "running", completedItems + skippedItems, totalItems, failedItems,
                    completedBytes, totalBytes, 0, name, err);
                service.event("Tải về điện thoại: " + err, "error", sessionDownloaded, sessionBytes, 1);
                return;
            }

            // 3. Stream to MediaStore with IS_PENDING=1 and verify bytes + SHA-256
            String uniqueName = uniqueDisplayName(name, albumNames);
            String mime = inferMimeType(uniqueName, mediaType);
            boolean isVideo = mediaType == 1;
            Uri collection = isVideo
                ? MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
                : MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY);

            ContentValues values = new ContentValues();
            values.put(DISPLAY_NAME, uniqueName);
            values.put(MIME_TYPE, mime);
            values.put(RELATIVE_PATH, ALBUM_RELATIVE_PATH);
            values.put(IS_PENDING, 1);
            if (dateTakenMs > 0) {
                values.put(DATE_TAKEN, dateTakenMs);
            }

            ContentResolver resolver = service.getContentResolver();
            Uri pendingUri = null;
            HttpsURLConnection conn = null;
            boolean published = false;
            boolean keepAliveOk = false;
            try {
                pendingUri = resolver.insert(collection, values);
                if (pendingUri == null) throw new IOException("Không tạo được mục MediaStore trong Pictures/LocalVault/");

                conn = lan.openStream("download/file", new JSONObject().put("jobId", jobId).put("seq", seq));
                MessageDigest md = MessageDigest.getInstance("SHA-256");
                long written = 0;

                try (InputStream in = conn.getInputStream();
                     OutputStream out = resolver.openOutputStream(pendingUri, "w")) {
                    if (out == null) throw new IOException("Không mở được luồng ghi MediaStore");
                    int n;
                    while ((n = in.read(streamBuf)) > 0) {
                        if (hasPendingControl() || (!phoneInitiated && !isReceiveAllowed(prefs)) || Thread.currentThread().isInterrupted()) {
                            throw new InterruptedIOException("Đã dừng tải xuống");
                        }
                        out.write(streamBuf, 0, n);
                        md.update(streamBuf, 0, n);
                        written += n;
                        sessionBytes += n;
                        long now = SystemClock.elapsedRealtime();
                        if (now - lastHeartbeat >= 900) {
                            lastHeartbeat = now;
                            double spd = sessionBytes * 1000d / Math.max(1, now - startedAt);
                            long curBytes = completedBytes + written;
                            live = new LiveState(jobId, "running", completedItems + skippedItems, totalItems, failedItems,
                                curBytes, totalBytes, spd, name, "");
                            updateNotification(completedItems + skippedItems, totalItems, curBytes, totalBytes, spd, name);
                            try {
                                service.configure(new JSONObject().put("downloadProgress", new JSONObject()
                                    .put("jobId", jobId)
                                    .put("done", completedItems + skippedItems)
                                    .put("count", totalItems)
                                    .put("received", curBytes)
                                    .put("total", totalBytes)
                                    .put("speed", spd)
                                    .put("currentName", name)));
                            } catch (Exception ignored) {}
                        }
                    }
                    out.flush();
                }
                keepAliveOk = true;

                if (written != size) {
                    // Truncated stream (e.g., Wi-Fi drop mid-video) -> EOFException so SyncService auto-resumes on reconnect
                    throw new EOFException("Thiếu dữ liệu (" + written + "/" + size + " byte)");
                }
                String actualHash = Lan.hex(md.digest());
                if (!actualHash.equalsIgnoreCase(sha256)) {
                    throw new IOException("SHA-256 không khớp sau khi tải");
                }

                ContentValues publishValues = new ContentValues();
                publishValues.put(IS_PENDING, 0);
                if (dateTakenMs > 0) {
                    publishValues.put(DATE_TAKEN, dateTakenMs);
                }
                resolver.update(pendingUri, publishValues, null, null);
                published = true;

                long mediaId = ContentUris.parseId(pendingUri);
                long modifiedSec = System.currentTimeMillis() / 1000L;
                try (Cursor qc = resolver.query(pendingUri, new String[]{DATE_MODIFIED}, null, null, null)) {
                    if (qc != null && qc.moveToFirst()) modifiedSec = qc.getLong(0);
                } catch (Exception ignored) {}

                String androidMediaId = MediaStore.VOLUME_EXTERNAL_PRIMARY + "/" + mediaId;
                cacheHash(androidMediaId + ":" + size + ":" + modifiedSec, sha256);

                JSONObject ack = new JSONObject()
                    .put("jobId", jobId)
                    .put("seq", seq)
                    .put("state", "completed")
                    .put("androidUri", pendingUri.toString())
                    .put("androidMediaId", androidMediaId)
                    .put("relativePath", ALBUM_RELATIVE_PATH)
                    .put("fileName", uniqueName)
                    .put("size", size)
                    .put("modified", modifiedSec);
                enqueueAck(ack);
                flushPendingAcks(lan);

                completedItems++;
                completedBytes += size;
                sessionDownloaded++;
                activeDownloadHashes.remove(sha256);
                completedDownloadHashes.add(sha256);
            } catch (InterruptedIOException | IllegalStateException stopped) {
                cleanupPending(resolver, pendingUri, published);
                if (hasPendingControl()) processPendingControl(lan);
                return;
            } catch (SecurityException revoked) {
                cleanupPending(resolver, pendingUri, published);
                activeDownloadHashes.clear();
                live = null;
                currentJob = null;
                throw revoked;
            } catch (FileNotFoundException missing) {
                cleanupPending(resolver, pendingUri, published);
                activeDownloadHashes.remove(sha256);
                failedDownloadHashes.add(sha256);
                failedItems++;
                sessionErrors++;
                // PC already marked or will mark failed; send ack just in case
                try {
                    enqueueAck(new JSONObject().put("jobId", jobId).put("seq", seq).put("state", "failed").put("error", missing.getMessage()));
                    flushPendingAcks(lan);
                } catch (Exception ignored) {}
            } catch (IOException ioEx) {
                cleanupPending(resolver, pendingUri, published);
                // If network error (including TLS drop on Wi-Fi disconnect), do not mark item permanently failed — rethrow so SyncService reconnects & resumes!
                if (ioEx instanceof java.net.SocketException
                    || ioEx instanceof java.net.SocketTimeoutException
                    || ioEx instanceof javax.net.ssl.SSLException
                    || ioEx instanceof java.net.UnknownHostException
                    || ioEx instanceof java.net.ProtocolException
                    || ioEx instanceof EOFException) {
                    int remainingFiles = Math.max(1, totalItems - (completedItems + skippedItems));
                    service.notifyDownload(
                        "LocalVault Sync · Chờ kết nối lại để tải tiếp",
                        String.format(Locale.forLanguageTag("vi-VN"), "Còn %,d/%,d tệp đang chờ · Tự tiếp tục khi có Wi-Fi/USB", remainingFiles, totalItems),
                        1000,
                        totalBytes > 0 ? (int) Math.min(1000L, (completedBytes * 1000L) / totalBytes) : 0,
                        true,
                        false,
                        true);
                    throw ioEx;
                }
                activeDownloadHashes.remove(sha256);
                failedDownloadHashes.add(sha256);
                failedItems++;
                sessionErrors++;
                String errMsg = ioEx.getMessage() != null ? ioEx.getMessage() : "Lỗi lưu tệp";
                try {
                    enqueueAck(new JSONObject().put("jobId", jobId).put("seq", seq).put("state", "failed").put("error", errMsg));
                    flushPendingAcks(lan);
                } catch (Exception ignored) {}
            } finally {
                if (conn != null && !keepAliveOk) conn.disconnect();
            }
        }

        // Refresh final job state from PC
        JSONObject finalResp = lan.post("download/job", new JSONObject());
        if (!finalResp.optBoolean("hasJob")) {
            currentJob = null;
            live = null;
            activeDownloadHashes.clear();
            prefs.edit().remove("hasPendingDownload").apply();
            if (sessionDownloaded > 0) {
                lastDownloadCompletedAt = SystemClock.elapsedRealtime();
                lastDownloadCompletedCount = sessionDownloaded;
                service.notifyDownload(
                    "LocalVault Sync · Tải về hoàn tất",
                    String.format(Locale.forLanguageTag("vi-VN"), "Đã tải xong %,d tệp vào Album LocalVault", sessionDownloaded),
                    0, 0, false, false, false);
            } else {
                service.cancelDownloadNotification();
            }
            if (sessionDownloaded > 0 || sessionErrors > 0) {
                service.event(
                    "Tải về điện thoại (Album LocalVault)",
                    sessionErrors > 0 ? "error" : "done",
                    sessionDownloaded,
                    sessionBytes,
                    sessionErrors);
            }
        } else {
            JSONObject fj = finalResp.getJSONObject("job");
            currentJob = fj;
            live = new LiveState(
                fj.getString("id"),
                fj.getString("status"),
                fj.getInt("completedItems") + fj.getInt("skippedItems"),
                fj.getInt("totalItems"),
                fj.getInt("failedItems"),
                fj.getLong("completedBytes"),
                fj.getLong("totalBytes"),
                0,
                "",
                fj.optString("lastError", ""));
            if ("queued".equals(fj.getString("status")) || "running".equals(fj.getString("status"))) {
                SyncService.dirty = true;
            }
        }
    }

    void cleanupStalePendingMedia() {
        if (live != null && ("running".equals(live.status()) || "queued".equals(live.status()))) return;
        try {
            ContentResolver resolver = service.getContentResolver();
            long cutoffSec = (System.currentTimeMillis() - 10 * 60_000L) / 1000L;
            Uri[] collections = {
                MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY),
                MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
            };
            String sel = IS_PENDING + "=1 AND " + RELATIVE_PATH + " IN (?, ?) AND " + DATE_MODIFIED + "<?";
            String[] args = {ALBUM_RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/LocalVault", Long.toString(cutoffSec)};
            for (Uri col : collections) {
                try { resolver.delete(col, sel, args); } catch (Exception ignored) {}
            }
        } catch (Exception ignored) {}
    }

    private void cleanupPending(ContentResolver resolver, Uri uri, boolean published) {
        if (uri != null && !published) {
            try { resolver.delete(uri, null, null); } catch (Exception ignored) {}
        }
    }

    private void updateNotification(int done, int total, long receivedBytes, long totalBytes, double speed, String currentName) {
        int permille = totalBytes > 0
            ? (int) Math.min(1000L, Math.max(0L, (receivedBytes * 1000L) / totalBytes))
            : (total > 0 ? (int) Math.min(1000L, (done * 1000L) / total) : 0);
        int pct = permille / 10;
        int waiting = Math.max(0, total - done - 1);
        String title = totalBytes > 0
            ? String.format(Locale.forLanguageTag("vi-VN"), "LocalVault Sync · Đang tải về (%d%%)", pct)
            : "LocalVault Sync · Đang tải về điện thoại";

        StringBuilder sb = new StringBuilder();
        if (totalBytes > 0) {
            sb.append(String.format(Locale.getDefault(), "%.1f / %.1f MB",
                receivedBytes / 1048576d, totalBytes / 1048576d));
        } else {
            sb.append(String.format(Locale.forLanguageTag("vi-VN"), "%,d/%,d tệp", done, total));
        }
        if (speed > 1024) {
            sb.append(String.format(Locale.getDefault(), " · %.1f MB/s", speed / 1048576d));
        }
        if (waiting > 0) {
            sb.append(String.format(Locale.forLanguageTag("vi-VN"), " · Còn %,d tệp chờ", waiting));
        } else if (total > 1) {
            sb.append(String.format(Locale.forLanguageTag("vi-VN"), " (%,d/%,d)", done + 1, total));
        }
        if (currentName != null && !currentName.isEmpty()) {
            sb.append(" · ").append(currentName);
        }
        service.notifyDownload(title, sb.toString(), 1000, permille, true, totalBytes <= 0 && total <= 0, true);
    }
}
