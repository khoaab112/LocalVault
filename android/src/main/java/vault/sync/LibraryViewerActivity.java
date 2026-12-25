package vault.sync;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.media.MediaDataSource;
import android.media.MediaPlayer;
import android.os.*;
import android.view.*;
import android.widget.*;
import org.json.*;

import java.io.IOException;
import java.text.SimpleDateFormat;
import java.util.*;
import java.util.concurrent.*;

public class LibraryViewerActivity extends Activity {
    static final class Item {
        final long id;
        final String name;
        final String sha256;
        final long size;
        final int mediaType; // 0=Image, 1=Video, 2=LivePhoto
        final int width;
        final int height;
        final long durationMs;
        final long dateTakenMs;
        final boolean isFavorite;
        final boolean linkedOnPhone;

        Item(JSONObject o) {
            id = o.optLong("id");
            name = o.optString("name", "");
            sha256 = o.optString("sha256", "").toLowerCase(Locale.ROOT);
            size = o.optLong("size", 0);
            mediaType = o.optInt("mediaType", 0);
            width = o.optInt("width", 0);
            height = o.optInt("height", 0);
            durationMs = o.optLong("durationMs", 0);
            dateTakenMs = o.optLong("dateTakenMs", 0);
            isFavorite = o.optBoolean("isFavorite", false);
            linkedOnPhone = o.optBoolean("linkedOnPhone", false);
        }
    }

    static volatile List<Item> handoffItems = Collections.emptyList();
    static volatile Set<String> handoffLocalHashes = Collections.emptySet();
    static volatile boolean handoffLocalChecked = false;
    static volatile int handoffPermVersion = -1;

    private List<Item> items = Collections.emptyList();
    private int index = 0;
    private int permVersion = -1;
    private LibraryClient client;
    private SharedPreferences prefs;
    private final ExecutorService io = Executors.newSingleThreadExecutor();
    private final Handler ui = new Handler(Looper.getMainLooper());

    private ZoomImageView photoView;
    private SurfaceView videoSurface;
    private ProgressBar loading;
    private TextView titleView, metaView, statusBadge, videoTimeView;
    private LinearLayout videoControls;
    private Button playPauseBtn, downloadBtn, prevBtn, nextBtn;
    private SeekBar seekBar;
    private MediaPlayer mediaPlayer;
    private SurfaceHolder surfaceHolder;
    private boolean surfaceReady;
    private boolean userSeeking;
    private long activeMediaId = -1;

    private final Runnable videoTick = new Runnable() {
        @Override
        public void run() {
            MediaPlayer mp = mediaPlayer;
            if (mp != null) {
                try {
                    if (mp.isPlaying() && !userSeeking) {
                        int pos = mp.getCurrentPosition();
                        int dur = Math.max(1, mp.getDuration());
                        seekBar.setMax(dur);
                        seekBar.setProgress(pos);
                        videoTimeView.setText(formatMs(pos) + " / " + formatMs(dur));
                    }
                } catch (IllegalStateException ignored) {}
            }
            checkPermissionAlive();
            ui.postDelayed(this, 400);
        }
    };

    private int dp(int n) {
        return Math.round(n * getResources().getDisplayMetrics().density);
    }

    private GradientDrawable pill(int fill, int radiusDp) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(fill);
        d.setCornerRadius(dp(radiusDp));
        return d;
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        prefs = getSharedPreferences("vault", MODE_PRIVATE);
        client = new LibraryClient(this, prefs);

        items = new ArrayList<>(handoffItems);
        index = Math.max(0, Math.min(getIntent().getIntExtra("index", 0), Math.max(0, items.size() - 1)));
        permVersion = handoffPermVersion;

        if (items.isEmpty()) {
            finish();
            return;
        }

        buildUi();
        showCurrent();
        ui.postDelayed(videoTick, 400);
    }

    private void buildUi() {
        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);
        root.setOnApplyWindowInsetsListener((v, insets) -> {
            v.setPadding(insets.getSystemWindowInsetLeft(), insets.getSystemWindowInsetTop(),
                insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
            return insets;
        });

        photoView = new ZoomImageView(this, () -> navigate(-1), () -> navigate(1));
        root.addView(photoView, new FrameLayout.LayoutParams(-1, -1));

        videoSurface = new SurfaceView(this);
        videoSurface.setVisibility(View.GONE);
        surfaceHolder = videoSurface.getHolder();
        surfaceHolder.addCallback(new SurfaceHolder.Callback() {
            @Override
            public void surfaceCreated(SurfaceHolder holder) {
                surfaceReady = true;
                if (mediaPlayer != null) {
                    try { mediaPlayer.setDisplay(holder); } catch (Exception ignored) {}
                } else if (!items.isEmpty() && items.get(index).mediaType == 1) {
                    startVideoPlayback(items.get(index));
                }
            }
            @Override public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) {}
            @Override public void surfaceDestroyed(SurfaceHolder holder) {
                surfaceReady = false;
                releasePlayer();
            }
        });
        FrameLayout.LayoutParams vLp = new FrameLayout.LayoutParams(-1, -1, Gravity.CENTER);
        root.addView(videoSurface, vLp);

        loading = new ProgressBar(this);
        loading.setVisibility(View.GONE);
        root.addView(loading, new FrameLayout.LayoutParams(dp(44), dp(44), Gravity.CENTER));

        // Top bar
        LinearLayout topBar = new LinearLayout(this);
        topBar.setOrientation(LinearLayout.HORIZONTAL);
        topBar.setGravity(Gravity.CENTER_VERTICAL);
        topBar.setBackgroundColor(0xB8000000);
        topBar.setPadding(dp(8), dp(10), dp(12), dp(10));

        Button back = new Button(this);
        back.setText("←");
        back.setTextSize(24);
        back.setTypeface(Typeface.DEFAULT_BOLD);
        back.setTextColor(Color.WHITE);
        back.setBackground(pill(0x66334155, 25));
        back.setPadding(0, 0, 0, 0);
        back.setMinWidth(dp(50));
        back.setMinimumWidth(dp(50));
        back.setOnClickListener(v -> finish());
        LinearLayout.LayoutParams backLp = new LinearLayout.LayoutParams(dp(50), dp(50));
        backLp.rightMargin = dp(8);
        topBar.addView(back, backLp);

        LinearLayout titleCol = new LinearLayout(this);
        titleCol.setOrientation(LinearLayout.VERTICAL);
        titleView = new TextView(this);
        titleView.setTextColor(Color.WHITE);
        titleView.setTextSize(15);
        titleView.setTypeface(Typeface.DEFAULT_BOLD);
        titleView.setSingleLine(true);
        titleView.setEllipsize(android.text.TextUtils.TruncateAt.MIDDLE);
        metaView = new TextView(this);
        metaView.setTextColor(0xFFCBD5E1);
        metaView.setTextSize(12);
        titleCol.addView(titleView);
        titleCol.addView(metaView);
        topBar.addView(titleCol, new LinearLayout.LayoutParams(0, -2, 1));

        statusBadge = new TextView(this);
        statusBadge.setTextSize(11);
        statusBadge.setTypeface(Typeface.DEFAULT_BOLD);
        statusBadge.setTextColor(Color.WHITE);
        statusBadge.setPadding(dp(8), dp(4), dp(8), dp(4));
        topBar.addView(statusBadge, new LinearLayout.LayoutParams(-2, -2));

        root.addView(topBar, new FrameLayout.LayoutParams(-1, -2, Gravity.TOP));

        // Bottom container (video controls + action bar)
        LinearLayout bottomWrap = new LinearLayout(this);
        bottomWrap.setOrientation(LinearLayout.VERTICAL);
        bottomWrap.setBackgroundColor(0xC4000000);
        bottomWrap.setPadding(dp(12), dp(8), dp(12), dp(12));

        videoControls = new LinearLayout(this);
        videoControls.setOrientation(LinearLayout.VERTICAL);
        videoControls.setVisibility(View.GONE);

        LinearLayout seekRow = new LinearLayout(this);
        seekRow.setOrientation(LinearLayout.HORIZONTAL);
        seekRow.setGravity(Gravity.CENTER_VERTICAL);

        playPauseBtn = new Button(this);
        playPauseBtn.setText("❚❚");
        playPauseBtn.setTextColor(Color.WHITE);
        playPauseBtn.setTextSize(14);
        playPauseBtn.setAllCaps(false);
        playPauseBtn.setBackground(pill(0xFF1E293B, 18));
        playPauseBtn.setOnClickListener(v -> togglePlayPause());
        seekRow.addView(playPauseBtn, new LinearLayout.LayoutParams(dp(44), dp(36)));

        seekBar = new SeekBar(this);
        seekBar.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override
            public void onProgressChanged(SeekBar sb, int progress, boolean fromUser) {
                if (fromUser && mediaPlayer != null) {
                    videoTimeView.setText(formatMs(progress) + " / " + formatMs(Math.max(1, sb.getMax())));
                }
            }
            @Override public void onStartTrackingTouch(SeekBar sb) { userSeeking = true; }
            @Override
            public void onStopTrackingTouch(SeekBar sb) {
                userSeeking = false;
                if (mediaPlayer != null) {
                    try { mediaPlayer.seekTo(sb.getProgress()); } catch (Exception ignored) {}
                }
            }
        });
        LinearLayout.LayoutParams sbLp = new LinearLayout.LayoutParams(0, -2, 1);
        sbLp.leftMargin = dp(8);
        sbLp.rightMargin = dp(8);
        seekRow.addView(seekBar, sbLp);

        videoTimeView = new TextView(this);
        videoTimeView.setTextColor(Color.WHITE);
        videoTimeView.setTextSize(11);
        videoTimeView.setText("0:00 / 0:00");
        seekRow.addView(videoTimeView, new LinearLayout.LayoutParams(-2, -2));

        videoControls.addView(seekRow);
        bottomWrap.addView(videoControls);

        LinearLayout actionRow = new LinearLayout(this);
        actionRow.setOrientation(LinearLayout.HORIZONTAL);
        actionRow.setGravity(Gravity.CENTER_VERTICAL);
        actionRow.setPadding(0, dp(8), 0, 0);

        prevBtn = new Button(this);
        prevBtn.setText("‹ Trước");
        prevBtn.setAllCaps(false);
        prevBtn.setTextColor(Color.WHITE);
        prevBtn.setBackground(pill(0xFF334155, 10));
        prevBtn.setOnClickListener(v -> navigate(-1));
        actionRow.addView(prevBtn, new LinearLayout.LayoutParams(-2, dp(40)));

        downloadBtn = new Button(this);
        downloadBtn.setText("Tải về điện thoại");
        downloadBtn.setAllCaps(false);
        downloadBtn.setTextSize(14);
        downloadBtn.setTypeface(Typeface.DEFAULT_BOLD);
        downloadBtn.setTextColor(Color.WHITE);
        downloadBtn.setBackground(pill(0xFF16A34A, 12));
        downloadBtn.setOnClickListener(v -> confirmDownloadCurrent());
        LinearLayout.LayoutParams dlLp = new LinearLayout.LayoutParams(0, dp(42), 1);
        dlLp.leftMargin = dp(10);
        dlLp.rightMargin = dp(10);
        actionRow.addView(downloadBtn, dlLp);

        nextBtn = new Button(this);
        nextBtn.setText("Sau ›");
        nextBtn.setAllCaps(false);
        nextBtn.setTextColor(Color.WHITE);
        nextBtn.setBackground(pill(0xFF334155, 10));
        nextBtn.setOnClickListener(v -> navigate(1));
        actionRow.addView(nextBtn, new LinearLayout.LayoutParams(-2, dp(40)));

        bottomWrap.addView(actionRow);
        root.addView(bottomWrap, new FrameLayout.LayoutParams(-1, -2, Gravity.BOTTOM));

        setContentView(root);
    }

    private void navigate(int delta) {
        int next = index + delta;
        if (next < 0 || next >= items.size()) return;
        index = next;
        showCurrent();
    }

    private void checkPermissionAlive() {
        JSONObject bp = SyncService.browsePermission;
        if (bp != null) {
            int curVer = bp.optInt("version", permVersion);
            boolean enabled = bp.optBoolean("enabled", true);
            if (!enabled || (permVersion >= 0 && curVer != permVersion)) {
                handleAccessRevoked();
                return;
            }
        }
        if (!items.isEmpty()) {
            updateStatusUi(items.get(index));
        }
    }

    private void handleAccessRevoked() {
        releasePlayer();
        LibraryCache.clear(this);
        Toast.makeText(this, "Quyền xem thư viện trên PC đã thay đổi hoặc bị tắt.", Toast.LENGTH_LONG).show();
        finish();
    }

    private void showCurrent() {
        releasePlayer();
        Item item = items.get(index);
        activeMediaId = item.id;
        titleView.setText(item.name);
        String dateStr = item.dateTakenMs > 0
            ? new SimpleDateFormat("dd/MM/yyyy HH:mm", Locale.getDefault()).format(new Date(item.dateTakenMs))
            : "";
        String sizeStr = android.text.format.Formatter.formatShortFileSize(this, item.size);
        metaView.setText((index + 1) + "/" + items.size() + " · " + sizeStr + (dateStr.isEmpty() ? "" : " · " + dateStr));
        prevBtn.setEnabled(index > 0);
        prevBtn.setAlpha(index > 0 ? 1f : 0.4f);
        nextBtn.setEnabled(index < items.size() - 1);
        nextBtn.setAlpha(index < items.size() - 1 ? 1f : 0.4f);
        updateStatusUi(item);

        if (item.mediaType == 1) {
            photoView.setVisibility(View.GONE);
            videoSurface.setVisibility(View.VISIBLE);
            videoControls.setVisibility(View.VISIBLE);
            loading.setVisibility(View.VISIBLE);
            if (surfaceReady) {
                startVideoPlayback(item);
            }
        } else {
            videoSurface.setVisibility(View.GONE);
            videoControls.setVisibility(View.GONE);
            photoView.setVisibility(View.VISIBLE);
            photoView.resetZoom();
            Bitmap cached = LibraryCache.get(this, item.id);
            if (cached != null) photoView.setImageBitmap(cached);
            else photoView.setImageDrawable(null);
            loading.setVisibility(View.VISIBLE);
            long reqId = item.id;
            io.execute(() -> {
                try {
                    byte[] bytes = client.fetchPreview(reqId);
                    Bitmap bmp = LibraryCache.decodeBounded(bytes, 2048);
                    ui.post(() -> {
                        if (activeMediaId != reqId || isFinishing()) return;
                        loading.setVisibility(View.GONE);
                        if (bmp != null) photoView.setImageBitmap(bmp);
                    });
                } catch (SecurityException sec) {
                    ui.post(this::handleAccessRevoked);
                } catch (Exception ex) {
                    ui.post(() -> {
                        if (activeMediaId != reqId || isFinishing()) return;
                        loading.setVisibility(View.GONE);
                        Toast.makeText(this, "Không tải được ảnh xem trước", Toast.LENGTH_SHORT).show();
                    });
                }
            });
        }
    }

    private void startVideoPlayback(Item item) {
        releasePlayer();
        long reqId = item.id;
        loading.setVisibility(View.VISIBLE);
        io.execute(() -> {
            try {
                // Probe first chunk to confirm authorization & exact total size
                LibraryClient.ChunkResult probe = client.fetchVideoChunk(reqId, 0, 262144, false);
                if (activeMediaId != reqId || isFinishing()) return;
                long totalSize = probe.totalSize() > 0 ? probe.totalSize() : item.size;
                LanMediaDataSource ds = new LanMediaDataSource(client, reqId, totalSize, probe.data());
                ui.post(() -> {
                    if (activeMediaId != reqId || isFinishing() || !surfaceReady) {
                        ds.close();
                        return;
                    }
                    try {
                        MediaPlayer mp = new MediaPlayer();
                        mediaPlayer = mp;
                        mp.setDataSource(ds);
                        mp.setDisplay(surfaceHolder);
                        mp.setOnPreparedListener(player -> {
                            loading.setVisibility(View.GONE);
                            fitVideoSurface(player.getVideoWidth(), player.getVideoHeight());
                            seekBar.setMax(Math.max(1, player.getDuration()));
                            videoTimeView.setText("0:00 / " + formatMs(player.getDuration()));
                            player.start();
                            playPauseBtn.setText("❚❚");
                        });
                        mp.setOnCompletionListener(player -> playPauseBtn.setText("▶"));
                        mp.setOnErrorListener((player, what, extra) -> {
                            loading.setVisibility(View.GONE);
                            Toast.makeText(this, "Không thể phát video qua LAN", Toast.LENGTH_SHORT).show();
                            return true;
                        });
                        mp.prepareAsync();
                    } catch (Exception e) {
                        loading.setVisibility(View.GONE);
                        Toast.makeText(this, "Lỗi phát video: " + e.getMessage(), Toast.LENGTH_SHORT).show();
                    }
                });
            } catch (SecurityException sec) {
                ui.post(this::handleAccessRevoked);
            } catch (Exception ex) {
                ui.post(() -> {
                    if (activeMediaId != reqId || isFinishing()) return;
                    loading.setVisibility(View.GONE);
                    Toast.makeText(this, "Không phát được video qua LAN", Toast.LENGTH_SHORT).show();
                });
            }
        });
    }

    private void fitVideoSurface(int videoW, int videoH) {
        if (videoW <= 0 || videoH <= 0) return;
        View parent = (View) videoSurface.getParent();
        int pw = parent.getWidth(), ph = parent.getHeight();
        if (pw <= 0 || ph <= 0) return;
        float ratio = (float) videoW / videoH;
        float pRatio = (float) pw / ph;
        int w = pw, h = ph;
        if (ratio > pRatio) h = Math.round(pw / ratio);
        else w = Math.round(ph * ratio);
        FrameLayout.LayoutParams lp = (FrameLayout.LayoutParams) videoSurface.getLayoutParams();
        lp.width = w;
        lp.height = h;
        lp.gravity = Gravity.CENTER;
        videoSurface.setLayoutParams(lp);
    }

    private void togglePlayPause() {
        MediaPlayer mp = mediaPlayer;
        if (mp == null) return;
        try {
            if (mp.isPlaying()) {
                mp.pause();
                playPauseBtn.setText("▶");
            } else {
                mp.start();
                playPauseBtn.setText("❚❚");
            }
        } catch (IllegalStateException ignored) {}
    }

    private void releasePlayer() {
        MediaPlayer mp = mediaPlayer;
        mediaPlayer = null;
        if (mp != null) {
            try { mp.stop(); } catch (Exception ignored) {}
            try { mp.release(); } catch (Exception ignored) {}
        }
    }

    private String statusLabel(Item item) {
        if (DownloadWorker.activeDownloadHashes.contains(item.sha256)) return "Đang tải";
        if (DownloadWorker.failedDownloadHashes.contains(item.sha256)) return "Lỗi";
        if (DownloadWorker.completedDownloadHashes.contains(item.sha256) || handoffLocalHashes.contains(item.sha256))
            return "Đã có trên điện thoại";
        if (!DownloadWorker.hasFullMediaReadPermission(this) || !handoffLocalChecked)
            return "Chưa kiểm tra";
        return "Chỉ có trên PC";
    }

    private void updateStatusUi(Item item) {
        String st = statusLabel(item);
        statusBadge.setText(st);
        int bg = switch (st) {
            case "Đã có trên điện thoại" -> 0xFF15803D;
            case "Đang tải" -> 0xFF2563EB;
            case "Lỗi" -> 0xFFDC2626;
            case "Chưa kiểm tra" -> 0xFF64748B;
            default -> 0xFF0F766E;
        };
        statusBadge.setBackground(pill(bg, 10));
        downloadBtn.setText("Đã có trên điện thoại".equals(st) ? "Đã có trên điện thoại" : "Tải về điện thoại");
        downloadBtn.setEnabled(!"Đang tải".equals(st));
        downloadBtn.setAlpha("Đang tải".equals(st) ? 0.6f : 1f);
    }

    private void confirmDownloadCurrent() {
        Item item = items.get(index);
        boolean already = DownloadWorker.completedDownloadHashes.contains(item.sha256) || handoffLocalHashes.contains(item.sha256);
        String msg = (already
            ? "Mục này đã có trên điện thoại.\n\n"
            : "Tải bản gốc về điện thoại?\n\n")
            + "• Số mục cần tải: " + (already ? "0" : "1") + "\n"
            + "• Đã có trên điện thoại: " + (already ? "1" : "0") + "\n"
            + "• Dung lượng: " + android.text.format.Formatter.formatShortFileSize(this, item.size) + "\n"
            + "• Đích lưu: Album LocalVault (Pictures/LocalVault/)";
        if (already) {
            new AlertDialog.Builder(this)
                .setTitle("Đã có trên điện thoại")
                .setMessage(msg)
                .setPositiveButton("Đóng", null)
                .show();
            return;
        }
        new AlertDialog.Builder(this)
            .setTitle("Tải về điện thoại")
            .setMessage(msg)
            .setNegativeButton("Hủy", null)
            .setPositiveButton("Tải về", (d, w) -> io.execute(() -> {
                try {
                    client.requestDownload(Collections.singletonList(item.id), Collections.emptySet());
                    DownloadWorker.activeDownloadHashes.add(item.sha256);
                    SyncService.dirty = true;
                    ui.post(() -> {
                        startService(new Intent(this, SyncService.class));
                        updateStatusUi(item);
                        Toast.makeText(this, "Đã xếp vào hàng đợi tải về album LocalVault", Toast.LENGTH_SHORT).show();
                    });
                } catch (SecurityException sec) {
                    ui.post(this::handleAccessRevoked);
                } catch (Exception ex) {
                    ui.post(() -> Toast.makeText(this, "Không thể tạo tác vụ tải: " + ex.getMessage(), Toast.LENGTH_LONG).show());
                }
            }))
            .show();
    }

    private static String formatMs(long ms) {
        long sec = Math.max(0, ms / 1000);
        long m = sec / 60;
        long s = sec % 60;
        return String.format(Locale.ROOT, "%d:%02d", m, s);
    }

    @Override
    protected void onDestroy() {
        ui.removeCallbacks(videoTick);
        releasePlayer();
        io.shutdownNow();
        super.onDestroy();
    }

    private static final class LanMediaDataSource extends MediaDataSource {
        private static final int WINDOW_SIZE = 512 * 1024;
        private final LibraryClient client;
        private final long mediaId;
        private final long totalSize;
        private byte[] window;
        private long windowStart;

        LanMediaDataSource(LibraryClient client, long mediaId, long totalSize, byte[] initial) {
            this.client = client;
            this.mediaId = mediaId;
            this.totalSize = totalSize;
            this.window = initial;
            this.windowStart = 0;
        }

        @Override
        public synchronized int readAt(long position, byte[] buffer, int offset, int size) throws IOException {
            if (position >= totalSize) return -1;
            int want = (int) Math.min(size, totalSize - position);
            if (want <= 0) return 0;

            if (window != null && position >= windowStart && position < windowStart + window.length) {
                int rel = (int) (position - windowStart);
                int avail = Math.min(want, window.length - rel);
                System.arraycopy(window, rel, buffer, offset, avail);
                return avail;
            }

            try {
                int fetchLen = Math.max(WINDOW_SIZE, Math.min(want, 1024 * 1024));
                LibraryClient.ChunkResult res = client.fetchVideoChunk(mediaId, position, fetchLen, false);
                if (res.data() == null || res.data().length == 0) return -1;
                window = res.data();
                windowStart = position;
                int copy = Math.min(want, window.length);
                System.arraycopy(window, 0, buffer, offset, copy);
                return copy;
            } catch (Exception e) {
                throw new IOException("Lỗi đọc luồng video LAN", e);
            }
        }

        @Override
        public long getSize() {
            return totalSize;
        }

        @Override
        public void close() {
            window = null;
        }
    }

    private static final class ZoomImageView extends ImageView {
        private final Matrix matrix = new Matrix();
        private final ScaleGestureDetector scaleDetector;
        private final GestureDetector gestureDetector;
        private float scale = 1f;
        private float tx = 0f, ty = 0f;
        private float lastX, lastY;
        private boolean dragging;

        ZoomImageView(Context ctx, Runnable onSwipePrev, Runnable onSwipeNext) {
            super(ctx);
            setScaleType(ScaleType.MATRIX);
            scaleDetector = new ScaleGestureDetector(ctx, new ScaleGestureDetector.SimpleOnScaleGestureListener() {
                @Override
                public boolean onScale(ScaleGestureDetector d) {
                    float next = Math.max(1f, Math.min(4.5f, scale * d.getScaleFactor()));
                    scale = next;
                    if (scale <= 1.02f) { scale = 1f; tx = 0; ty = 0; }
                    applyMatrix();
                    return true;
                }
            });
            gestureDetector = new GestureDetector(ctx, new GestureDetector.SimpleOnGestureListener() {
                @Override
                public boolean onDoubleTap(MotionEvent e) {
                    if (scale > 1.2f) { scale = 1f; tx = 0; ty = 0; }
                    else { scale = 2.5f; }
                    applyMatrix();
                    return true;
                }
                @Override
                public boolean onFling(MotionEvent e1, MotionEvent e2, float vx, float vy) {
                    if (scale <= 1.05f && e1 != null && e2 != null) {
                        float dx = e2.getX() - e1.getX();
                        if (Math.abs(dx) > 120 && Math.abs(vx) > 250) {
                            if (dx > 0) onSwipePrev.run();
                            else onSwipeNext.run();
                            return true;
                        }
                    }
                    return false;
                }
            });
        }

        void resetZoom() {
            scale = 1f; tx = 0f; ty = 0f;
            applyMatrix();
        }

        @Override
        public void setImageBitmap(Bitmap bm) {
            super.setImageBitmap(bm);
            resetZoom();
            post(this::applyMatrix);
        }

        @Override
        protected void onSizeChanged(int w, int h, int oldw, int oldh) {
            super.onSizeChanged(w, h, oldw, oldh);
            applyMatrix();
        }

        private void applyMatrix() {
            if (getDrawable() == null || getWidth() == 0 || getHeight() == 0) return;
            float dw = getDrawable().getIntrinsicWidth();
            float dh = getDrawable().getIntrinsicHeight();
            if (dw <= 0 || dh <= 0) return;
            float vw = getWidth(), vh = getHeight();
            float base = Math.min(vw / dw, vh / dh);
            float s = base * scale;
            float maxDx = Math.max(0f, (dw * s - vw) / 2f);
            float maxDy = Math.max(0f, (dh * s - vh) / 2f);
            tx = Math.max(-maxDx, Math.min(maxDx, tx));
            ty = Math.max(-maxDy, Math.min(maxDy, ty));
            matrix.reset();
            matrix.postScale(s, s);
            matrix.postTranslate((vw - dw * s) / 2f + tx, (vh - dh * s) / 2f + ty);
            setImageMatrix(matrix);
        }

        @Override
        public boolean onTouchEvent(MotionEvent event) {
            scaleDetector.onTouchEvent(event);
            gestureDetector.onTouchEvent(event);
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    lastX = event.getX(); lastY = event.getY(); dragging = true;
                    break;
                case MotionEvent.ACTION_MOVE:
                    if (dragging && scale > 1.05f && !scaleDetector.isInProgress()) {
                        tx += event.getX() - lastX;
                        ty += event.getY() - lastY;
                        lastX = event.getX(); lastY = event.getY();
                        applyMatrix();
                    }
                    break;
                case MotionEvent.ACTION_UP:
                case MotionEvent.ACTION_CANCEL:
                    dragging = false;
                    break;
            }
            return true;
        }
    }
}
