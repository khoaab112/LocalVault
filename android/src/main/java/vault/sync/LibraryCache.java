package vault.sync;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.util.LruCache;

import java.io.*;
import java.util.*;

final class LibraryCache {
    // LV-025: 32 MB RAM LRU cache + RGB_565 thumbnails (~4x effective capacity) and batched disk trim.
    private static final int MAX_MEM_BYTES = 32 * 1024 * 1024;
    private static final long MAX_DISK_BYTES = 40L * 1024 * 1024;
    private static final int DISK_TRIM_INTERVAL = 50;
    private static final Object DISK_LOCK = new Object();
    private static int diskWriteCounter = 0;

    private static volatile int cachedPermissionVersion = -1;

    private static final LruCache<Long, Bitmap> memCache = new LruCache<Long, Bitmap>(MAX_MEM_BYTES) {
        @Override
        protected int sizeOf(Long key, Bitmap value) {
            return value == null ? 0 : value.getByteCount();
        }
    };

    private static File cacheDir(Context ctx) {
        File dir = new File(ctx.getCacheDir(), "browse_thumbs");
        if (!dir.exists()) dir.mkdirs();
        return dir;
    }

    static void ensureVersion(Context ctx, int permVersion) {
        if (cachedPermissionVersion != -1 && cachedPermissionVersion != permVersion) {
            clear(ctx);
        }
        cachedPermissionVersion = permVersion;
    }

    static int currentVersion() {
        return cachedPermissionVersion;
    }

    static void clear(Context ctx) {
        memCache.evictAll();
        if (ctx == null) return;
        synchronized (DISK_LOCK) {
            File dir = new File(ctx.getCacheDir(), "browse_thumbs");
            if (dir.exists()) {
                File[] files = dir.listFiles();
                if (files != null) {
                    for (File f : files) {
                        //noinspection ResultOfMethodCallIgnored
                        f.delete();
                    }
                }
            }
        }
    }

    static Bitmap getMem(long mediaId) {
        return memCache.get(mediaId);
    }

    static Bitmap get(Context ctx, long mediaId) {
        Bitmap b = memCache.get(mediaId);
        if (b != null && !b.isRecycled()) return b;
        synchronized (DISK_LOCK) {
            File f = new File(cacheDir(ctx), mediaId + ".img");
            if (!f.exists() || f.length() <= 0) return null;
            //noinspection ResultOfMethodCallIgnored
            f.setLastModified(System.currentTimeMillis());
            Bitmap decoded = decodeBounded(f, 360);
            if (decoded != null) {
                memCache.put(mediaId, decoded);
            }
            return decoded;
        }
    }

    static Bitmap put(Context ctx, long mediaId, byte[] bytes) {
        if (bytes == null || bytes.length == 0) return null;
        Bitmap decoded = decodeBounded(bytes, 360);
        if (decoded == null) return null;
        memCache.put(mediaId, decoded);
        synchronized (DISK_LOCK) {
            try {
                File dir = cacheDir(ctx);
                File f = new File(dir, mediaId + ".img");
                try (FileOutputStream fos = new FileOutputStream(f)) {
                    fos.write(bytes);
                }
                if (++diskWriteCounter >= DISK_TRIM_INTERVAL) {
                    diskWriteCounter = 0;
                    trimDiskLocked(dir);
                }
            } catch (IOException ignored) {}
        }
        return decoded;
    }

    private static void trimDiskLocked(File dir) {
        File[] files = dir.listFiles();
        if (files == null || files.length == 0) return;
        long total = 0;
        for (File f : files) total += f.length();
        if (total <= MAX_DISK_BYTES) return;
        Arrays.sort(files, Comparator.comparingLong(File::lastModified));
        long target = (long) (MAX_DISK_BYTES * 0.75);
        for (File f : files) {
            if (total <= target) break;
            long len = f.length();
            if (f.delete()) total -= len;
        }
    }

    static Bitmap decodeBounded(File file, int maxEdge) {
        try {
            android.graphics.ImageDecoder.Source src = android.graphics.ImageDecoder.createSource(file);
            return decodeWithImageDecoder(src, maxEdge);
        } catch (Throwable ignored) {}
        try {
            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inJustDecodeBounds = true;
            BitmapFactory.decodeFile(file.getAbsolutePath(), opts);
            opts.inSampleSize = computeSampleSize(opts.outWidth, opts.outHeight, maxEdge);
            if (maxEdge <= 480) opts.inPreferredConfig = Bitmap.Config.RGB_565;
            opts.inJustDecodeBounds = false;
            return BitmapFactory.decodeFile(file.getAbsolutePath(), opts);
        } catch (Throwable t) {
            return null;
        }
    }

    static Bitmap decodeBounded(byte[] data, int maxEdge) {
        try {
            android.graphics.ImageDecoder.Source src = android.graphics.ImageDecoder.createSource(java.nio.ByteBuffer.wrap(data));
            return decodeWithImageDecoder(src, maxEdge);
        } catch (Throwable ignored) {}
        try {
            BitmapFactory.Options opts = new BitmapFactory.Options();
            opts.inJustDecodeBounds = true;
            BitmapFactory.decodeByteArray(data, 0, data.length, opts);
            opts.inSampleSize = computeSampleSize(opts.outWidth, opts.outHeight, maxEdge);
            if (maxEdge <= 480) opts.inPreferredConfig = Bitmap.Config.RGB_565;
            opts.inJustDecodeBounds = false;
            return BitmapFactory.decodeByteArray(data, 0, data.length, opts);
        } catch (Throwable t) {
            return null;
        }
    }

    private static Bitmap decodeWithImageDecoder(android.graphics.ImageDecoder.Source src, int maxEdge) throws IOException {
        return android.graphics.ImageDecoder.decodeBitmap(src, (decoder, info, source) -> {
            decoder.setAllocator(android.graphics.ImageDecoder.ALLOCATOR_SOFTWARE);
            if (maxEdge <= 480) {
                decoder.setMemorySizePolicy(android.graphics.ImageDecoder.MEMORY_POLICY_LOW_RAM);
            }
            android.util.Size sz = info.getSize();
            int w = sz.getWidth(), h = sz.getHeight();
            int edge = Math.max(w, h);
            if (edge > maxEdge && w > 0 && h > 0) {
                float scale = (float) maxEdge / edge;
                int tw = Math.max(1, Math.round(w * scale));
                int th = Math.max(1, Math.round(h * scale));
                decoder.setTargetSize(tw, th);
            }
        });
    }

    private static int computeSampleSize(int w, int h, int maxEdge) {
        int sample = 1;
        int edge = Math.max(w, h);
        while (edge / sample > maxEdge) sample *= 2;
        return sample;
    }
}
