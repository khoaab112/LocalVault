package vault.sync;

import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;

/**
 * Persistent local SHA-256 index on Android keyed by (source_id, size, modified).
 * Eliminates redundant full-file hashing across app restarts, transport switches, and multiple vaults.
 */
final class HashIndexStore extends SQLiteOpenHelper {
    private static final String DB_NAME = "localvault_hash_index.db";
    private static final int DB_VERSION = 1;
    private static final int MAX_ROWS = 200_000;

    HashIndexStore(Context context) {
        super(context.getApplicationContext(), DB_NAME, null, DB_VERSION);
    }

    @Override
    public void onCreate(SQLiteDatabase db) {
        db.execSQL("""
            CREATE TABLE IF NOT EXISTS file_hashes(
                source_id TEXT PRIMARY KEY,
                size INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                updated_ms INTEGER NOT NULL
            )
            """);
        db.execSQL("CREATE INDEX IF NOT EXISTS idx_file_hashes_updated ON file_hashes(updated_ms)");
    }

    @Override
    public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) {
        onCreate(db);
    }

    synchronized String get(String sourceId, long size, long modified) {
        if (sourceId == null || sourceId.isEmpty() || size <= 0) return null;
        try {
            SQLiteDatabase db = getReadableDatabase();
            try (Cursor c = db.rawQuery(
                "SELECT sha256 FROM file_hashes WHERE source_id=? AND size=? AND modified=? LIMIT 1",
                new String[]{sourceId, Long.toString(size), Long.toString(modified)})) {
                if (c.moveToFirst()) return c.getString(0);
            }
        } catch (Exception ignored) { }
        return null;
    }

    synchronized void put(String sourceId, long size, long modified, String sha256) {
        if (sourceId == null || sourceId.isEmpty() || sha256 == null || sha256.length() != 64 || size <= 0)
            return;
        try {
            SQLiteDatabase db = getWritableDatabase();
            ContentValues cv = new ContentValues(5);
            cv.put("source_id", sourceId);
            cv.put("size", size);
            cv.put("modified", modified);
            cv.put("sha256", sha256);
            cv.put("updated_ms", System.currentTimeMillis());
            db.insertWithOnConflict("file_hashes", null, cv, SQLiteDatabase.CONFLICT_REPLACE);
        } catch (Exception ignored) { }
    }

    synchronized void trimIfNeeded() {
        try {
            SQLiteDatabase db = getWritableDatabase();
            long count = 0;
            try (Cursor c = db.rawQuery("SELECT COUNT(*) FROM file_hashes", null)) {
                if (c.moveToFirst()) count = c.getLong(0);
            }
            if (count > MAX_ROWS) {
                long excess = count - (MAX_ROWS - 10_000);
                db.execSQL("DELETE FROM file_hashes WHERE source_id IN (SELECT source_id FROM file_hashes ORDER BY updated_ms ASC LIMIT ?)",
                    new Object[]{excess});
            }
        } catch (Exception ignored) { }
    }
}
