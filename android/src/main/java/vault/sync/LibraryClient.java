package vault.sync;

import android.content.Context;
import android.content.SharedPreferences;
import org.json.*;

import javax.net.ssl.HttpsURLConnection;
import java.io.*;
import java.util.*;

final class LibraryClient {
    record ChunkResult(byte[] data, long totalSize, int permVersion) {}

    private final Context context;
    private final SharedPreferences prefs;

    LibraryClient(Context context, SharedPreferences prefs) {
        this.context = context.getApplicationContext();
        this.prefs = prefs;
    }

    private Lan requireLan() throws Exception {
        Lan active = SyncService.activeLan;
        if (active != null) return active;
        String pin = prefs.getString("pin", "");
        String token = prefs.getString("token", "");
        if (pin.isEmpty() || token.isEmpty()) {
            throw new IllegalStateException("Chưa ghép nối Wi-Fi với PC");
        }
        Lan lan = new Lan(prefs, pin);
        lan.find(null);
        SyncService.activeLan = lan;
        return lan;
    }

    JSONObject fetchAlbums(String search) throws Exception {
        JSONObject req = new JSONObject();
        if (search != null && !search.trim().isEmpty()) req.put("search", search.trim());
        JSONObject res = requireLan().post("browse/albums", req);
        int ver = res.optInt("permissionVersion", -1);
        if (ver >= 0) LibraryCache.ensureVersion(context, ver);
        return res;
    }

    JSONObject fetchExplore() throws Exception {
        JSONObject res = requireLan().post("browse/explore", new JSONObject());
        int ver = res.optInt("permissionVersion", -1);
        if (ver >= 0) LibraryCache.ensureVersion(context, ver);
        return res;
    }

    JSONObject fetchItems(String filter, Long albumId, String search, String cursorDate, Long cursorId, int limit, Long personId, String placeName) throws Exception {
        return fetchItems(filter, albumId, search, cursorDate, cursorId, limit, personId, placeName, null);
    }

    JSONObject fetchItems(String filter, Long albumId, String search, String cursorDate, Long cursorId, int limit, Long personId, String placeName, String direction) throws Exception {
        JSONObject req = new JSONObject();
        req.put("filter", filter == null ? "all" : filter);
        if (albumId != null) req.put("albumId", albumId);
        if (personId != null) req.put("personId", personId);
        if (placeName != null && !placeName.trim().isEmpty()) req.put("placeName", placeName.trim());
        if (search != null && !search.trim().isEmpty()) req.put("search", search.trim());
        if (cursorDate != null && !cursorDate.isEmpty() && cursorId != null) {
            req.put("cursorDate", cursorDate);
            req.put("cursorId", cursorId);
        }
        if (direction != null && !direction.isEmpty()) req.put("direction", direction);
        req.put("limit", limit);
        JSONObject res = requireLan().post("browse/items", req);
        int ver = res.optInt("permissionVersion", -1);
        if (ver >= 0) LibraryCache.ensureVersion(context, ver);
        return res;
    }

    JSONObject fetchTimeline(String filter, Long albumId, String search, Long personId, String placeName) throws Exception {
        JSONObject req = new JSONObject();
        req.put("filter", filter == null ? "all" : filter);
        if (albumId != null) req.put("albumId", albumId);
        if (personId != null) req.put("personId", personId);
        if (placeName != null && !placeName.trim().isEmpty()) req.put("placeName", placeName.trim());
        if (search != null && !search.trim().isEmpty()) req.put("search", search.trim());
        JSONObject res = requireLan().post("browse/timeline", req);
        int ver = res.optInt("permissionVersion", -1);
        if (ver >= 0) LibraryCache.ensureVersion(context, ver);
        return res;
    }

    byte[] fetchThumb(long mediaId) throws Exception {
        return fetchBinary("browse/thumb", new JSONObject().put("mediaId", mediaId));
    }

    byte[] fetchPreview(long mediaId) throws Exception {
        return fetchBinary("browse/preview", new JSONObject().put("mediaId", mediaId));
    }

    ChunkResult fetchVideoChunk(long mediaId, long offset, int length, boolean liveVideo) throws Exception {
        return fetchVideoChunk(mediaId, offset, length, liveVideo, null);
    }

    ChunkResult fetchVideoChunk(long mediaId, long offset, int length, boolean liveVideo, java.util.concurrent.atomic.AtomicReference<HttpsURLConnection> activeConn) throws Exception {
        JSONObject req = new JSONObject()
            .put("mediaId", mediaId)
            .put("offset", offset)
            .put("length", length)
            .put("liveVideo", liveVideo);
        HttpsURLConnection conn = requireLan().openStream("browse/stream", req);
        if (activeConn != null) activeConn.set(conn);
        boolean ok = false;
        try {
            String verHdr = conn.getHeaderField("X-Browse-Version");
            int ver = -1;
            if (verHdr != null) {
                try { ver = Integer.parseInt(verHdr.trim()); } catch (NumberFormatException ignored) {}
            }
            if (ver >= 0) LibraryCache.ensureVersion(context, ver);
            long total = -1;
            String totalHdr = conn.getHeaderField("X-Total-Size");
            if (totalHdr != null) {
                try { total = Long.parseLong(totalHdr.trim()); } catch (NumberFormatException ignored) {}
            }
            byte[] data;
            try (InputStream in = conn.getInputStream()) {
                data = readAll(in);
            }
            ok = true;
            return new ChunkResult(data, total, ver);
        } finally {
            if (activeConn != null) activeConn.compareAndSet(conn, null);
            if (!ok) conn.disconnect();
        }
    }

    JSONObject requestDownload(List<Long> mediaIds, Set<String> existingHashes) throws Exception {
        JSONArray ids = new JSONArray();
        for (Long id : mediaIds) ids.put(id);
        JSONObject req = new JSONObject().put("mediaIds", ids);
        if (existingHashes != null && !existingHashes.isEmpty()) {
            JSONArray ex = new JSONArray();
            for (String h : existingHashes) ex.put(h);
            req.put("existingHashes", ex);
        }
        return requireLan().post("browse/download", req);
    }

    private byte[] fetchBinary(String path, JSONObject payload) throws Exception {
        HttpsURLConnection conn = requireLan().openStream(path, payload);
        boolean ok = false;
        try {
            String verHdr = conn.getHeaderField("X-Browse-Version");
            if (verHdr != null) {
                try {
                    int ver = Integer.parseInt(verHdr.trim());
                    LibraryCache.ensureVersion(context, ver);
                } catch (NumberFormatException ignored) {}
            }
            byte[] data;
            try (InputStream in = conn.getInputStream()) {
                data = readAll(in);
            }
            ok = true;
            return data;
        } finally {
            if (!ok) conn.disconnect();
        }
    }

    private static byte[] readAll(InputStream in) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream(32 * 1024);
        byte[] buf = new byte[16 * 1024];
        int n;
        while ((n = in.read(buf)) > 0) {
            out.write(buf, 0, n);
        }
        return out.toByteArray();
    }
}
