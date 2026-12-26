package vault.sync;

import android.content.*;
import android.database.Cursor;
import android.net.Uri;
import android.os.SystemClock;
import android.provider.DocumentsContract;
import android.provider.DocumentsContract.Document;
import android.provider.MediaStore;
import org.json.*;
import java.io.*;
import java.nio.charset.StandardCharsets;
import java.security.*;
import java.security.spec.X509EncodedKeySpec;
import java.util.*;

import static android.provider.MediaStore.MediaColumns.*;

/** Receives PC -> Phone download payloads pushed via USB into Download/LocalVault/ and publishes them to Pictures/LocalVault/. */
final class UsbDownloadReceiver {
    private final SyncService service;
    private final SharedPreferences prefs;
    private final DownloadWorker helper;
    private final byte[] ioBuffer = new byte[128 * 1024];
    private final Map<String, Long> ackCreatedAt = new HashMap<>();

    UsbDownloadReceiver(SyncService service, SharedPreferences prefs, DownloadWorker helper) {
        this.service = service;
        this.prefs = prefs;
        this.helper = helper;
    }

    void tick() {
        String treeRaw = prefs.getString("usbTree", "");
        String trusted = prefs.getString("usbTrusted", "");
        if (treeRaw.isEmpty() || trusted.isEmpty() || UsbChannel.session.isEmpty()) return;

        Uri tree = Uri.parse(treeRaw);
        ContentResolver resolver = service.getContentResolver();
        Uri childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(tree, UsbProgress.TREE);

        Map<String, Uri> files = new LinkedHashMap<>();
        try (Cursor c = resolver.query(childrenUri, new String[]{Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME}, null, null, null)) {
            if (c == null) return;
            while (c.moveToNext()) {
                String docId = c.getString(0);
                String name = c.getString(1);
                if (name == null || !(UsbProgress.TREE + "/" + name).equals(docId)) continue;
                if (name.startsWith("lv-dl-")) {
                    files.put(name, DocumentsContract.buildDocumentUriUsingTree(tree, docId));
                }
            }
        } catch (Exception ignored) {
            return;
        }

        // Prune old USB ACK files after 25s so Download/LocalVault stays spotless
        long now = SystemClock.elapsedRealtime();
        for (Map.Entry<String, Uri> entry : files.entrySet()) {
            String name = entry.getKey();
            if (name.startsWith("lv-dl-ack-") && name.endsWith(".json")) {
                long born = ackCreatedAt.computeIfAbsent(name, k -> now);
                if (now - born >= 25_000L) {
                    try { DocumentsContract.deleteDocument(resolver, entry.getValue()); } catch (Exception ignored) {}
                    ackCreatedAt.remove(name);
                }
            }
        }

        // Process manifests lv-dl-{jobId}-{seq}.json
        for (Map.Entry<String, Uri> entry : files.entrySet()) {
            String manifestName = entry.getKey();
            if (!manifestName.matches("lv-dl-[0-9a-f]{32}-[0-9]+\\.json")) continue;
            Uri manifestUri = entry.getValue();
            try {
                JSONObject data = verifyManifest(resolver, manifestUri, manifestName, trusted);
                if (data == null) continue;

                String jobId = data.getString("jobId");
                int seq = data.getInt("seq");
                String sha256 = data.getString("sha256").toLowerCase(Locale.ROOT);
                String name = data.getString("name");
                long size = data.getLong("size");
                int mediaType = data.getInt("mediaType");
                long dateTakenMs = data.optLong("dateTakenMs", 0);
                boolean forceRedownload = data.optBoolean("forceRedownload", false);
                int totalItems = Math.max(1, data.optInt("totalItems", 1));
                long totalBytes = Math.max(size, data.optLong("totalBytes", size));
                int completedItems = data.optInt("completedItems", 0);
                long completedBytes = data.optLong("completedBytes", 0);
                String binName = data.getString("binName");

                if (!DownloadWorker.isReceiveAllowed(prefs)) {
                    DownloadWorker.live = new DownloadWorker.LiveState(
                        jobId, "awaiting_permission", completedItems, totalItems, 0,
                        completedBytes, totalBytes, 0, "USB · " + name, "Chưa bật quyền nhận tệp từ PC này");
                    return;
                }

                Uri binUri = files.get(binName);
                if (binUri == null) continue; // Wait until MTP finishes flushing .bin

                // Duplicate check unless user explicitly checked "Vẫn tải các tệp đã có"
                if (!forceRedownload && helper.existsOnDevice(size, sha256)) {
                    safeDelete(resolver, binUri);
                    safeDelete(resolver, manifestUri);
                    JSONObject ack = new JSONObject()
                        .put("jobId", jobId).put("seq", seq).put("state", "skipped_existing");
                    publishAck(tree, resolver, jobId, seq, ack);
                    continue;
                }

                long free = DownloadWorker.freeStorageBytes();
                if (free >= 0 && size + DownloadWorker.STORAGE_RESERVE_BYTES > free) {
                    safeDelete(resolver, binUri);
                    safeDelete(resolver, manifestUri);
                    JSONObject ack = new JSONObject()
                        .put("jobId", jobId).put("seq", seq).put("state", "failed")
                        .put("error", "Không đủ dung lượng trống trên điện thoại");
                    publishAck(tree, resolver, jobId, seq, ack);
                    continue;
                }

                DownloadWorker.live = new DownloadWorker.LiveState(
                    jobId, "running", completedItems, totalItems, 0,
                    completedBytes, totalBytes, 0, "USB · " + name, "");

                long started = SystemClock.elapsedRealtime();
                Set<String> existingNames = helper.existingAlbumDisplayNames();
                String uniqueName = helper.uniqueDisplayName(name, existingNames);
                String mime = DownloadWorker.inferMimeType(uniqueName, mediaType);
                boolean isVideo = mediaType == 1;
                Uri collection = isVideo
                    ? MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
                    : MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY);

                ContentValues values = new ContentValues();
                values.put(DISPLAY_NAME, uniqueName);
                values.put(MIME_TYPE, mime);
                values.put(RELATIVE_PATH, DownloadWorker.ALBUM_RELATIVE_PATH);
                values.put(IS_PENDING, 1);
                if (dateTakenMs > 0) values.put(DATE_TAKEN, dateTakenMs);

                Uri pendingUri = null;
                boolean published = false;
                try {
                    pendingUri = resolver.insert(collection, values);
                    if (pendingUri == null) throw new IOException("Không tạo được mục MediaStore");

                    MessageDigest md = MessageDigest.getInstance("SHA-256");
                    long written = 0;
                    try (InputStream in = resolver.openInputStream(binUri);
                         OutputStream out = resolver.openOutputStream(pendingUri, "w")) {
                        if (in == null || out == null) throw new IOException("Không mở được luồng USB");
                        int n;
                        while ((n = in.read(ioBuffer)) > 0) {
                            out.write(ioBuffer, 0, n);
                            md.update(ioBuffer, 0, n);
                            written += n;
                        }
                        out.flush();
                    }

                    if (written != size) throw new IOException("Thiếu dữ liệu USB (" + written + "/" + size + ")");
                    String actualHash = Lan.hex(md.digest());
                    if (!actualHash.equalsIgnoreCase(sha256)) throw new IOException("SHA-256 không khớp qua USB");

                    ContentValues pub = new ContentValues();
                    pub.put(IS_PENDING, 0);
                    if (dateTakenMs > 0) pub.put(DATE_TAKEN, dateTakenMs);
                    resolver.update(pendingUri, pub, null, null);
                    published = true;

                    long mediaId = ContentUris.parseId(pendingUri);
                    long modifiedSec = System.currentTimeMillis() / 1000L;
                    try (Cursor qc = resolver.query(pendingUri, new String[]{DATE_MODIFIED}, null, null, null)) {
                        if (qc != null && qc.moveToFirst()) modifiedSec = qc.getLong(0);
                    } catch (Exception ignored) {}

                    String androidMediaId = MediaStore.VOLUME_EXTERNAL_PRIMARY + "/" + mediaId;
                    double speed = size * 1000d / Math.max(1, SystemClock.elapsedRealtime() - started);

                    JSONObject ack = new JSONObject()
                        .put("jobId", jobId)
                        .put("seq", seq)
                        .put("state", "completed")
                        .put("androidUri", pendingUri.toString())
                        .put("androidMediaId", androidMediaId)
                        .put("relativePath", DownloadWorker.ALBUM_RELATIVE_PATH)
                        .put("fileName", uniqueName)
                        .put("size", size)
                        .put("modified", modifiedSec);
                    publishAck(tree, resolver, jobId, seq, ack);

                    int nextDone = Math.min(totalItems, completedItems + 1);
                    long nextBytes = Math.min(totalBytes, completedBytes + size);
                    DownloadWorker.cacheHash(androidMediaId + ":" + size + ":" + modifiedSec, sha256);
                    DownloadWorker.completedDownloadHashes.add(sha256);
                    if (nextDone >= totalItems) {
                        DownloadWorker.live = null;
                        DownloadWorker.lastDownloadCompletedAt = SystemClock.elapsedRealtime();
                        DownloadWorker.lastDownloadCompletedCount = totalItems;
                        service.event("Tải về điện thoại qua USB (Album LocalVault)", "done", totalItems, totalBytes, 0);
                    } else {
                        DownloadWorker.live = new DownloadWorker.LiveState(
                            jobId, "running", nextDone, totalItems, 0,
                            nextBytes, totalBytes, speed, "USB · " + name, "");
                    }
                } catch (Exception ex) {
                    if (pendingUri != null && !published) {
                        try { resolver.delete(pendingUri, null, null); } catch (Exception ignored) {}
                    }
                    JSONObject ack = new JSONObject()
                        .put("jobId", jobId).put("seq", seq).put("state", "failed")
                        .put("error", ex.getMessage() != null ? ex.getMessage() : "Lỗi lưu tệp USB");
                    publishAck(tree, resolver, jobId, seq, ack);
                } finally {
                    safeDelete(resolver, binUri);
                    safeDelete(resolver, manifestUri);
                }
            } catch (Exception ignored) {}
        }
    }

    private JSONObject verifyManifest(ContentResolver resolver, Uri uri, String manifestName, String trustedDigest) {
        try (InputStream in = resolver.openInputStream(uri)) {
            if (in == null) return null;
            byte[] buf = new byte[16385];
            int len = 0, n;
            while (len < buf.length && (n = in.read(buf, len, buf.length - len)) > 0) len += n;
            if (len <= 0 || len == buf.length) return null;
            JSONObject envelope = new JSONObject(new String(buf, 0, len, StandardCharsets.UTF_8));
            byte[] key = Base64.getDecoder().decode(envelope.getString("publicKey"));
            String digest = Lan.hex(MessageDigest.getInstance("SHA-256").digest(key));
            if (!trustedDigest.equalsIgnoreCase(digest)) return null;
            byte[] payload = Base64.getDecoder().decode(envelope.getString("payload"));
            Signature verifier = Signature.getInstance("SHA256withECDSA");
            verifier.initVerify(KeyFactory.getInstance("EC").generatePublic(new X509EncodedKeySpec(key)));
            verifier.update(payload);
            if (!verifier.verify(Base64.getDecoder().decode(envelope.getString("signature")))) return null;
            JSONObject data = new JSONObject(new String(payload, StandardCharsets.UTF_8));
            if (!manifestName.equals(data.optString("manifestName"))) return null;
            return data;
        } catch (Exception e) {
            return null;
        }
    }

    private void publishAck(Uri tree, ContentResolver resolver, String jobId, int seq, JSONObject ack) {
        // 1. Enqueue for Wi-Fi fast ACK if Wi-Fi is also connected
        helper.enqueueAck(ack);
        SyncService.dirty = true;
        // 2. Write USB ACK file into Download/LocalVault/ for pure-USB PC reader
        String ackName = "lv-dl-ack-" + jobId + "-" + seq + ".json";
        try {
            Uri parent = DocumentsContract.buildDocumentUriUsingTree(tree, UsbProgress.TREE);
            Uri created = DocumentsContract.createDocument(resolver, parent, "application/json", ackName);
            if (created != null) {
                try (OutputStream out = resolver.openOutputStream(created, "w")) {
                    if (out != null) out.write(ack.toString().getBytes(StandardCharsets.UTF_8));
                }
                ackCreatedAt.put(ackName, SystemClock.elapsedRealtime());
            }
        } catch (Exception ignored) {}
    }

    private static void safeDelete(ContentResolver resolver, Uri uri) {
        if (uri == null) return;
        try { DocumentsContract.deleteDocument(resolver, uri); } catch (Exception ignored) {}
    }
}
