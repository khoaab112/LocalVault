package vault.sync;

import android.app.*;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.media.AudioAttributes;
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
    private final ExecutorService io = Executors.newFixedThreadPool(2);
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final android.util.LruCache<Long, Bitmap> previewCache = new android.util.LruCache<Long, Bitmap>(24 * 1024 * 1024) {
        @Override
        protected int sizeOf(Long key, Bitmap value) {
            return value == null ? 0 : value.getByteCount();
        }
    };
    private final Set<Long> prefetchInFlight = ConcurrentHashMap.newKeySet();

    private ZoomImageView photoView;
    private SurfaceView videoSurface;
    private LinearLayout loadingBox, topBar, bottomWrap;
    private TextView loadingText, titleView, metaView, statusBadge, videoCurTimeView, videoDurTimeView;
    private LinearLayout videoControls;
    private Button livePlayBtn, playPauseBtn, fullscreenBtn, downloadBtn;
    private boolean chromeHidden;
    private SeekBar seekBar;
    private MediaPlayer mediaPlayer;
    private LanMediaDataSource activeDataSource;
    private SurfaceHolder surfaceHolder;
    private boolean surfaceReady;
    private boolean userSeeking;
    private boolean videoCompleted;
    private boolean livePlaying;
    private boolean pendingLivePlay;
    private int savedVideoPositionMs = 0;
    private boolean resumeVideoAfterPause = false;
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
                        videoCurTimeView.setText(formatMs(pos));
                        videoDurTimeView.setText(formatMs(dur));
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
            if (Build.VERSION.SDK_INT >= 30) {
                Insets bars = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout());
                v.setPadding(bars.left, bars.top, bars.right, bars.bottom);
            } else {
                v.setPadding(insets.getSystemWindowInsetLeft(), insets.getSystemWindowInsetTop(),
                    insets.getSystemWindowInsetRight(), insets.getSystemWindowInsetBottom());
            }
            return insets;
        });

        photoView = new ZoomImageView(this, () -> navigate(-1), () -> navigate(1), () -> {
            if (chromeHidden) {
                setChromeHidden(false);
                return;
            }
            if (!items.isEmpty()) {
                Item cur = items.get(index);
                if (cur.mediaType == 2) toggleLivePhotoPlayback();
                else if (cur.mediaType == 1) togglePlayPause();
            }
        });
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
                } else if (!items.isEmpty()) {
                    Item cur = items.get(index);
                    if (cur.mediaType == 1) {
                        startVideoPlayback(cur, false);
                    } else if (cur.mediaType == 2 && pendingLivePlay) {
                        pendingLivePlay = false;
                        startVideoPlayback(cur, true);
                    }
                }
            }
            @Override public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) {}
            @Override public void surfaceDestroyed(SurfaceHolder holder) {
                surfaceReady = false;
                releasePlayer();
            }
        });
        FrameLayout.LayoutParams vLp = new FrameLayout.LayoutParams(-1, -1, Gravity.CENTER);
        GestureDetector videoSwipe = new GestureDetector(this, new GestureDetector.SimpleOnGestureListener() {
            @Override
            public boolean onFling(MotionEvent e1, MotionEvent e2, float vx, float vy) {
                if (e1 != null && e2 != null) {
                    float dx = e2.getX() - e1.getX();
                    if (Math.abs(dx) > 120 && Math.abs(vx) > 250) {
                        if (dx > 0) navigate(-1);
                        else navigate(1);
                        return true;
                    }
                }
                return false;
            }
            @Override
            public boolean onSingleTapConfirmed(MotionEvent e) {
                if (chromeHidden) {
                    setChromeHidden(false);
                    return true;
                }
                if (!items.isEmpty()) {
                    Item cur = items.get(index);
                    if (cur.mediaType == 1) togglePlayPause();
                    else if (cur.mediaType == 2) toggleLivePhotoPlayback();
                }
                return true;
            }
        });
        videoSurface.setOnTouchListener((v, ev) -> {
            videoSwipe.onTouchEvent(ev);
            return true;
        });
        root.addView(videoSurface, vLp);

        loadingBox = new LinearLayout(this);
        loadingBox.setOrientation(LinearLayout.HORIZONTAL);
        loadingBox.setGravity(Gravity.CENTER_VERTICAL);
        loadingBox.setBackground(pill(0xDD0F172A, 18));
        loadingBox.setPadding(dp(18), dp(12), dp(20), dp(12));
        loadingBox.setVisibility(View.GONE);
        ProgressBar spinner = new ProgressBar(this);
        spinner.setIndeterminateTintList(android.content.res.ColorStateList.valueOf(0xFF14B8A6));
        loadingBox.addView(spinner, new LinearLayout.LayoutParams(dp(24), dp(24)));
        loadingText = new TextView(this);
        loadingText.setText("Đang tải…");
        loadingText.setTextColor(Color.WHITE);
        loadingText.setTextSize(13.5f);
        loadingText.setTypeface(Typeface.DEFAULT_BOLD);
        loadingText.setPadding(dp(10), 0, 0, 0);
        loadingBox.addView(loadingText);
        root.addView(loadingBox, new FrameLayout.LayoutParams(-2, -2, Gravity.CENTER));

        // Top bar (clean & spacious: only back button + full-width filename/metadata)
        topBar = new LinearLayout(this);
        topBar.setOrientation(LinearLayout.HORIZONTAL);
        topBar.setGravity(Gravity.CENTER_VERTICAL);
        topBar.setBackgroundColor(0xCC111827);
        topBar.setPadding(dp(12), dp(12), dp(16), dp(12));

        Button back = new Button(this);
        back.setText("←");
        back.setTextSize(20);
        back.setTypeface(Typeface.DEFAULT_BOLD);
        back.setTextColor(Color.WHITE);
        back.setBackground(pill(0x55334155, 22));
        back.setElevation(0);
        back.setStateListAnimator(null);
        back.setPadding(0, 0, 0, 0);
        back.setMinWidth(dp(44));
        back.setMinimumWidth(dp(44));
        back.setOnClickListener(v -> finish());
        LinearLayout.LayoutParams backLp = new LinearLayout.LayoutParams(dp(44), dp(44));
        backLp.rightMargin = dp(12);
        topBar.addView(back, backLp);

        LinearLayout titleCol = new LinearLayout(this);
        titleCol.setOrientation(LinearLayout.VERTICAL);
        titleView = new TextView(this);
        titleView.setTextColor(Color.WHITE);
        titleView.setTextSize(15.5f);
        titleView.setTypeface(Typeface.DEFAULT_BOLD);
        titleView.setSingleLine(true);
        titleView.setEllipsize(android.text.TextUtils.TruncateAt.MIDDLE);
        metaView = new TextView(this);
        metaView.setTextColor(0xFFCBD5E1);
        metaView.setTextSize(12.5f);
        metaView.setPadding(0, dp(2), 0, 0);
        titleCol.addView(titleView);
        titleCol.addView(metaView);
        topBar.addView(titleCol, new LinearLayout.LayoutParams(0, -2, 1));

        root.addView(topBar, new FrameLayout.LayoutParams(-1, -2, Gravity.TOP));

        // Bottom container (floating frosted-glass rounded dock)
        bottomWrap = new LinearLayout(this);
        bottomWrap.setOrientation(LinearLayout.VERTICAL);
        GradientDrawable dockBg = new GradientDrawable();
        dockBg.setColor(0xBF111827);
        dockBg.setCornerRadius(dp(20));
        dockBg.setStroke(dp(1), 0x33FFFFFF);
        bottomWrap.setBackground(dockBg);
        bottomWrap.setPadding(dp(12), dp(8), dp(12), dp(8));
        bottomWrap.setClickable(true);
        bottomWrap.setFocusable(true);

        videoControls = new LinearLayout(this);
        videoControls.setOrientation(LinearLayout.VERTICAL);
        videoControls.setVisibility(View.GONE);

        LinearLayout seekRow = new LinearLayout(this);
        seekRow.setOrientation(LinearLayout.HORIZONTAL);
        seekRow.setGravity(Gravity.CENTER_VERTICAL);
        seekRow.setPadding(0, 0, 0, dp(6));

        playPauseBtn = new Button(this);
        playPauseBtn.setText("❚❚");
        playPauseBtn.setTextColor(Color.WHITE);
        playPauseBtn.setTextSize(13);
        playPauseBtn.setAllCaps(false);
        playPauseBtn.setBackground(pill(0xFF283345, 20));
        playPauseBtn.setElevation(0);
        playPauseBtn.setStateListAnimator(null);
        playPauseBtn.setPadding(0, 0, 0, 0);
        playPauseBtn.setOnClickListener(v -> togglePlayPause());
        LinearLayout.LayoutParams ppLp = new LinearLayout.LayoutParams(dp(40), dp(40));
        ppLp.rightMargin = dp(10);
        seekRow.addView(playPauseBtn, ppLp);

        videoCurTimeView = new TextView(this);
        videoCurTimeView.setTextColor(0xFFCBD5E1);
        videoCurTimeView.setTextSize(12);
        videoCurTimeView.setText("0:00");
        seekRow.addView(videoCurTimeView, new LinearLayout.LayoutParams(-2, -2));

        seekBar = new SeekBar(this);
        seekBar.setProgressTintList(android.content.res.ColorStateList.valueOf(0xFF14B8A6));
        seekBar.setProgressBackgroundTintList(android.content.res.ColorStateList.valueOf(0xFF334155));
        seekBar.setSplitTrack(false);
        seekBar.setPadding(dp(12), dp(8), dp(12), dp(8));
        GradientDrawable thumb = new GradientDrawable();
        thumb.setShape(GradientDrawable.OVAL);
        thumb.setColor(0xFF14B8A6);
        thumb.setStroke(dp(3), Color.WHITE);
        thumb.setSize(dp(18), dp(18));
        seekBar.setThumb(thumb);
        seekBar.setOnTouchListener((v, ev) -> {
            if (v.getParent() != null) v.getParent().requestDisallowInterceptTouchEvent(true);
            return false;
        });
        seekBar.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override
            public void onProgressChanged(SeekBar sb, int progress, boolean fromUser) {
                if (fromUser) {
                    videoCurTimeView.setText(formatMs(progress));
                    if (sb.getMax() > 0) videoDurTimeView.setText(formatMs(sb.getMax()));
                }
            }
            @Override public void onStartTrackingTouch(SeekBar sb) { userSeeking = true; }
            @Override
            public void onStopTrackingTouch(SeekBar sb) {
                userSeeking = false;
                int target = sb.getProgress();
                videoCurTimeView.setText(formatMs(target));
                MediaPlayer mp = mediaPlayer;
                if (mp != null) {
                    try {
                        if (Build.VERSION.SDK_INT >= 26) {
                            mp.seekTo(target, MediaPlayer.SEEK_CLOSEST);
                        } else {
                            mp.seekTo(target);
                        }
                        if (videoCompleted) {
                            videoCompleted = false;
                            mp.start();
                            playPauseBtn.setText("❚❚");
                        }
                    } catch (Exception ignored) {}
                }
            }
        });
        LinearLayout.LayoutParams sbLp = new LinearLayout.LayoutParams(0, dp(36), 1);
        sbLp.leftMargin = dp(4);
        sbLp.rightMargin = dp(4);
        seekRow.addView(seekBar, sbLp);

        videoDurTimeView = new TextView(this);
        videoDurTimeView.setTextColor(0xFFCBD5E1);
        videoDurTimeView.setTextSize(12);
        videoDurTimeView.setText("0:00");
        seekRow.addView(videoDurTimeView, new LinearLayout.LayoutParams(-2, -2));

        videoControls.addView(seekRow);
        bottomWrap.addView(videoControls);

        LinearLayout actionRow = new LinearLayout(this);
        actionRow.setOrientation(LinearLayout.HORIZONTAL);
        actionRow.setGravity(Gravity.CENTER);
        actionRow.setPadding(0, 0, 0, 0);

        livePlayBtn = new Button(this);
        livePlayBtn.setText("▶");
        livePlayBtn.setTextSize(15);
        livePlayBtn.setTextColor(Color.WHITE);
        livePlayBtn.setBackground(pill(0xFF283345, 20));
        livePlayBtn.setElevation(0);
        livePlayBtn.setStateListAnimator(null);
        livePlayBtn.setPadding(0, 0, 0, 0);
        livePlayBtn.setContentDescription("Phát ảnh động Live Photo");
        livePlayBtn.setVisibility(View.GONE);
        livePlayBtn.setOnClickListener(v -> toggleLivePhotoPlayback());
        LinearLayout.LayoutParams lpLp = new LinearLayout.LayoutParams(dp(40), dp(40));
        lpLp.rightMargin = dp(8);
        actionRow.addView(livePlayBtn, lpLp);

        fullscreenBtn = new Button(this);
        fullscreenBtn.setText("⛶");
        fullscreenBtn.setTextSize(17);
        fullscreenBtn.setTextColor(Color.WHITE);
        fullscreenBtn.setBackground(pill(0xFF283345, 20));
        fullscreenBtn.setElevation(0);
        fullscreenBtn.setStateListAnimator(null);
        fullscreenBtn.setPadding(0, 0, 0, 0);
        fullscreenBtn.setContentDescription("Ẩn thanh trên và dưới để xem toàn màn hình");
        fullscreenBtn.setOnClickListener(v -> setChromeHidden(true));
        LinearLayout.LayoutParams fsLp = new LinearLayout.LayoutParams(dp(40), dp(40));
        fsLp.rightMargin = dp(8);
        actionRow.addView(fullscreenBtn, fsLp);

        statusBadge = new TextView(this);
        statusBadge.setTextSize(13);
        statusBadge.setTypeface(Typeface.DEFAULT_BOLD);
        statusBadge.setTextColor(Color.WHITE);
        statusBadge.setGravity(Gravity.CENTER);
        statusBadge.setPadding(dp(12), 0, dp(12), 0);
        statusBadge.setVisibility(View.GONE);
        LinearLayout.LayoutParams sbBadgeLp = new LinearLayout.LayoutParams(-2, dp(40));
        sbBadgeLp.rightMargin = dp(8);
        actionRow.addView(statusBadge, sbBadgeLp);

        downloadBtn = new Button(this);
        downloadBtn.setText("↓  Tải");
        downloadBtn.setAllCaps(false);
        downloadBtn.setTextSize(14);
        downloadBtn.setTypeface(Typeface.DEFAULT_BOLD);
        downloadBtn.setTextColor(0xFF0F172A);
        downloadBtn.setBackground(pill(0xFFF1F5F9, 13));
        downloadBtn.setElevation(0);
        downloadBtn.setStateListAnimator(null);
        downloadBtn.setMinWidth(dp(150));
        downloadBtn.setPadding(dp(24), 0, dp(24), 0);
        downloadBtn.setOnClickListener(v -> confirmDownloadCurrent());
        actionRow.addView(downloadBtn, new LinearLayout.LayoutParams(-2, dp(40)));

        bottomWrap.addView(actionRow);
        FrameLayout.LayoutParams bwLp = new FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        bwLp.setMargins(dp(12), 0, dp(12), dp(12));
        root.addView(bottomWrap, bwLp);

        setContentView(root);
    }

    private void setChromeHidden(boolean hidden) {
        chromeHidden = hidden;
        int vis = hidden ? View.GONE : View.VISIBLE;
        if (topBar != null) topBar.setVisibility(vis);
        if (bottomWrap != null) bottomWrap.setVisibility(vis);
        if (Build.VERSION.SDK_INT >= 30) {
            var ctrl = getWindow().getInsetsController();
            if (ctrl != null) {
                if (hidden) {
                    ctrl.hide(android.view.WindowInsets.Type.statusBars() | android.view.WindowInsets.Type.navigationBars());
                    ctrl.setSystemBarsBehavior(android.view.WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                } else {
                    ctrl.show(android.view.WindowInsets.Type.statusBars() | android.view.WindowInsets.Type.navigationBars());
                }
            }
        } else {
            int flags = hidden
                ? (View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY)
                : View.SYSTEM_UI_FLAG_VISIBLE;
            getWindow().getDecorView().setSystemUiVisibility(flags);
        }
    }

    private void navigate(int delta) {
        int next = index + delta;
        if (next < 0 || next >= items.size()) return;
        index = next;
        savedVideoPositionMs = 0;
        resumeVideoAfterPause = false;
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
        stopLivePhotoUi();
        releasePlayer();
        Item item = items.get(index);
        activeMediaId = item.id;
        titleView.setText(item.name);
        String dateStr = item.dateTakenMs > 0
            ? new SimpleDateFormat("dd/MM/yyyy HH:mm", Locale.getDefault()).format(new Date(item.dateTakenMs))
            : "";
        String sizeStr = android.text.format.Formatter.formatShortFileSize(this, item.size);
        metaView.setText((index + 1) + "/" + items.size() + " · " + sizeStr + (dateStr.isEmpty() ? "" : " · " + dateStr));
        videoCompleted = false;
        livePlayBtn.setVisibility(item.mediaType == 2 ? View.VISIBLE : View.GONE);
        livePlayBtn.setText("▶");
        updateStatusUi(item);

        FrameLayout.LayoutParams bwLp = (FrameLayout.LayoutParams) bottomWrap.getLayoutParams();
        bwLp.width = item.mediaType == 1 ? -1 : -2;
        bottomWrap.setLayoutParams(bwLp);

        if (item.mediaType == 1) {
            photoView.setVisibility(View.GONE);
            videoSurface.setVisibility(View.VISIBLE);
            videoControls.setVisibility(View.VISIBLE);
            videoCurTimeView.setText("0:00");
            videoDurTimeView.setText(item.durationMs > 0 ? formatMs(item.durationMs) : "0:00");
            seekBar.setProgress(0);
            showLoading("Đang tải video…");
            if (surfaceReady) {
                startVideoPlayback(item, false);
            }
        } else {
            videoSurface.setVisibility(View.GONE);
            videoControls.setVisibility(View.GONE);
            photoView.setVisibility(View.VISIBLE);
            photoView.resetZoom();
            Bitmap fullCached = previewCache.get(item.id);
            if (fullCached != null && !fullCached.isRecycled()) {
                photoView.setImageBitmap(fullCached);
                hideLoading();
                prefetchAdjacent(index);
                return;
            }
            Bitmap cached = LibraryCache.get(this, item.id);
            if (cached != null) photoView.setImageBitmap(cached);
            else photoView.setImageDrawable(null);
            showLoading("Đang tải ảnh…");
            long reqId = item.id;
            int reqIndex = index;
            io.execute(() -> {
                try {
                    if (activeMediaId != reqId || isFinishing()) return;
                    byte[] bytes = client.fetchPreview(reqId);
                    if (activeMediaId != reqId || isFinishing()) return;
                    Bitmap bmp = LibraryCache.decodeBounded(bytes, 2048);
                    if (bmp != null) previewCache.put(reqId, bmp);
                    ui.post(() -> {
                        if (activeMediaId != reqId || isFinishing()) return;
                        hideLoading();
                        if (bmp != null) photoView.setImageBitmap(bmp);
                        prefetchAdjacent(reqIndex);
                    });
                } catch (SecurityException sec) {
                    ui.post(this::handleAccessRevoked);
                } catch (Exception ex) {
                    ui.post(() -> {
                        if (activeMediaId != reqId || isFinishing()) return;
                        hideLoading();
                        Toast.makeText(this, "Không tải được ảnh xem trước", Toast.LENGTH_SHORT).show();
                    });
                }
            });
        }
    }

    private void prefetchAdjacent(int centerIdx) {
        int[] neighbors = {centerIdx + 1, centerIdx - 1};
        for (int ni : neighbors) {
            if (ni < 0 || ni >= items.size()) continue;
            Item neighbor = items.get(ni);
            if (neighbor.mediaType == 1) continue;
            long nid = neighbor.id;
            if (previewCache.get(nid) != null || !prefetchInFlight.add(nid)) continue;
            io.execute(() -> {
                try {
                    if (isFinishing() || Math.abs(index - ni) > 2) return;
                    byte[] bytes = client.fetchPreview(nid);
                    Bitmap bmp = LibraryCache.decodeBounded(bytes, 2048);
                    if (bmp != null) previewCache.put(nid, bmp);
                } catch (Exception ignored) {
                } finally {
                    prefetchInFlight.remove(nid);
                }
            });
        }
    }

    private void showLoading(String msg) {
        loadingText.setText(msg);
        loadingBox.setVisibility(View.VISIBLE);
    }

    private void hideLoading() {
        loadingBox.setVisibility(View.GONE);
    }

    private void toggleLivePhotoPlayback() {
        if (items.isEmpty()) return;
        Item cur = items.get(index);
        if (cur.mediaType != 2) return;
        if (livePlaying) {
            releasePlayer();
            stopLivePhotoUi();
            return;
        }
        livePlaying = true;
        livePlayBtn.setText("❚❚");
        photoView.setVisibility(View.GONE);
        videoSurface.setVisibility(View.VISIBLE);
        showLoading("Đang tải ảnh động…");
        if (surfaceReady) {
            startVideoPlayback(cur, true);
        } else {
            pendingLivePlay = true;
        }
    }

    private void stopLivePhotoUi() {
        livePlaying = false;
        pendingLivePlay = false;
        if (livePlayBtn != null) livePlayBtn.setText("▶");
        if (!items.isEmpty() && items.get(index).mediaType == 2) {
            videoSurface.setVisibility(View.GONE);
            photoView.setVisibility(View.VISIBLE);
        }
    }

    private void startVideoPlayback(Item item, boolean isLiveVideo) {
        releasePlayer();
        long reqId = item.id;
        showLoading(isLiveVideo ? "Đang tải ảnh động…" : "Đang tải video…");
        io.execute(() -> {
            try {
                // Fast-path: nếu video gốc đã có sẵn trên điện thoại -> phát trực tiếp từ bộ nhớ máy (0 lag, không tốn Wi-Fi!)
                DownloadWorker.LocalMediaMatch localMatch = (!isLiveVideo && item.size > 0 && item.sha256 != null && !item.sha256.isEmpty())
                    ? DownloadWorker.findLocalMediaOnDevice(this, item.size, item.sha256)
                    : null;
                if (activeMediaId != reqId || isFinishing()) return;

                if (localMatch != null && localMatch.uri() != null) {
                    ui.post(() -> {
                        if (activeMediaId != reqId || isFinishing() || !surfaceReady) return;
                        try {
                            MediaPlayer mp = new MediaPlayer();
                            mediaPlayer = mp;
                            mp.setAudioAttributes(new AudioAttributes.Builder()
                                .setUsage(AudioAttributes.USAGE_MEDIA)
                                .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                                .build());
                            mp.setDataSource(this, localMatch.uri());
                            configureAndPrepareVideoPlayer(mp, isLiveVideo, false);
                        } catch (Exception e) {
                            // Nếu không mở được URI cục bộ -> fallback phát qua LAN
                            startLanVideoPlayback(item, reqId, isLiveVideo);
                        }
                    });
                    return;
                }

                startLanVideoPlayback(item, reqId, isLiveVideo);
            } catch (SecurityException sec) {
                ui.post(this::handleAccessRevoked);
            } catch (Exception ex) {
                ui.post(() -> {
                    if (activeMediaId != reqId || isFinishing()) return;
                    hideLoading();
                    if (isLiveVideo) stopLivePhotoUi();
                    Toast.makeText(this, isLiveVideo ? "Ảnh động này không có luồng video" : "Không phát được video qua LAN: " + ex.getMessage(), Toast.LENGTH_SHORT).show();
                });
            }
        });
    }

    private void startLanVideoPlayback(Item item, long reqId, boolean isLiveVideo) {
        io.execute(() -> {
            try {
                SyncService.viewerStreamingActive = true;
                // Probe first 2MB block to confirm authorization, exact size, and warm block 0 + prefetch block 1
                LibraryClient.ChunkResult probe = client.fetchVideoChunk(reqId, 0, LanMediaDataSource.BLOCK_SIZE, isLiveVideo);
                if (activeMediaId != reqId || isFinishing()) return;
                long totalSize = probe.totalSize() > 0 ? probe.totalSize() : item.size;
                LanMediaDataSource ds = new LanMediaDataSource(client, reqId, totalSize, probe.data(), isLiveVideo);
                ui.post(() -> {
                    if (activeMediaId != reqId || isFinishing() || !surfaceReady) {
                        ds.close();
                        return;
                    }
                    try {
                        activeDataSource = ds;
                        MediaPlayer mp = new MediaPlayer();
                        mediaPlayer = mp;
                        mp.setAudioAttributes(new AudioAttributes.Builder()
                            .setUsage(AudioAttributes.USAGE_MEDIA)
                            .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                            .build());
                        mp.setDataSource(ds);
                        configureAndPrepareVideoPlayer(mp, isLiveVideo, true);
                    } catch (Exception e) {
                        hideLoading();
                        if (isLiveVideo) stopLivePhotoUi();
                        Toast.makeText(this, "Lỗi phát video: " + e.getMessage(), Toast.LENGTH_SHORT).show();
                    }
                });
            } catch (SecurityException sec) {
                ui.post(this::handleAccessRevoked);
            } catch (Exception ex) {
                ui.post(() -> {
                    if (activeMediaId != reqId || isFinishing()) return;
                    hideLoading();
                    if (isLiveVideo) stopLivePhotoUi();
                    Toast.makeText(this, isLiveVideo ? "Ảnh động này không có luồng video" : "Không phát được video qua LAN: " + ex.getMessage(), Toast.LENGTH_SHORT).show();
                });
            }
        });
    }

    private void configureAndPrepareVideoPlayer(MediaPlayer mp, boolean isLiveVideo, boolean isLanStream) {
        mp.setDisplay(surfaceHolder);
        mp.setOnVideoSizeChangedListener((player, w, h) -> fitVideoSurface(w, h));
        mp.setOnInfoListener((player, what, extra) -> {
            if (what == MediaPlayer.MEDIA_INFO_BUFFERING_START) {
                showLoading(isLiveVideo ? "Đang đệm ảnh động…" : "Đang đệm video…");
            } else if (what == MediaPlayer.MEDIA_INFO_BUFFERING_END
                    || what == MediaPlayer.MEDIA_INFO_VIDEO_RENDERING_START) {
                hideLoading();
            }
            return false;
        });
        mp.setOnSeekCompleteListener(player -> {
            hideLoading();
            try {
                int pos = player.getCurrentPosition();
                if (!userSeeking) {
                    seekBar.setProgress(pos);
                    videoCurTimeView.setText(formatMs(pos));
                }
            } catch (IllegalStateException ignored) {}
        });
        mp.setOnPreparedListener(player -> {
            hideLoading();
            fitVideoSurface(player.getVideoWidth(), player.getVideoHeight());
            if (!isLiveVideo) {
                int dur = Math.max(1, player.getDuration());
                seekBar.setMax(dur);
                int resumePos = Math.min(savedVideoPositionMs, Math.max(0, dur - 500));
                savedVideoPositionMs = 0;
                if (resumePos > 0) {
                    if (Build.VERSION.SDK_INT >= 26) player.seekTo(resumePos, MediaPlayer.SEEK_CLOSEST);
                    else player.seekTo(resumePos);
                    seekBar.setProgress(resumePos);
                    videoCurTimeView.setText(formatMs(resumePos));
                } else {
                    videoCurTimeView.setText("0:00");
                }
                videoDurTimeView.setText(formatMs(dur));
                playPauseBtn.setText("❚❚");
            }
            player.start();
        });
        mp.setOnCompletionListener(player -> {
            if (isLanStream) SyncService.viewerStreamingActive = false;
            if (isLiveVideo) {
                releasePlayer();
                stopLivePhotoUi();
            } else {
                videoCompleted = true;
                playPauseBtn.setText("▶");
            }
        });
        mp.setOnErrorListener((player, what, extra) -> {
            if (isLanStream) SyncService.viewerStreamingActive = false;
            hideLoading();
            if (isLiveVideo) stopLivePhotoUi();
            Toast.makeText(this, isLiveVideo ? "Không thể phát ảnh động" : "Không thể phát video qua LAN (" + what + "/" + extra + ")", Toast.LENGTH_SHORT).show();
            return true;
        });
        mp.prepareAsync();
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
                videoCompleted = false;
                mp.start();
                playPauseBtn.setText("❚❚");
            }
        } catch (IllegalStateException ignored) {}
    }

    private void releasePlayer() {
        LanMediaDataSource ds = activeDataSource;
        activeDataSource = null;
        if (ds != null) {
            try { ds.close(); } catch (Exception ignored) {}
        }
        MediaPlayer mp = mediaPlayer;
        mediaPlayer = null;
        if (mp != null) {
            try { mp.stop(); } catch (Exception ignored) {}
            try { mp.release(); } catch (Exception ignored) {}
        }
    }

    @Override
    protected void onPause() {
        super.onPause();
        MediaPlayer mp = mediaPlayer;
        if (mp != null) {
            try {
                savedVideoPositionMs = mp.getCurrentPosition();
                resumeVideoAfterPause = mp.isPlaying();
                if (resumeVideoAfterPause) {
                    mp.pause();
                    if (playPauseBtn != null) playPauseBtn.setText("▶");
                }
            } catch (IllegalStateException ignored) {}
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        MediaPlayer mp = mediaPlayer;
        if (mp != null && resumeVideoAfterPause) {
            resumeVideoAfterPause = false;
            try {
                mp.start();
                if (playPauseBtn != null) playPauseBtn.setText("❚❚");
            } catch (IllegalStateException ignored) {}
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

    private void setStatusBadgeIcon(int drawableRes, String text, int bgColor) {
        statusBadge.setText(text);
        statusBadge.setTextColor(Color.WHITE);
        statusBadge.setGravity(Gravity.CENTER_VERTICAL);
        statusBadge.setBackground(pill(bgColor, 16));
        if (drawableRes != 0) {
            android.graphics.drawable.Drawable d = getDrawable(drawableRes);
            if (d != null) {
                d = d.mutate();
                d.setTint(Color.WHITE);
                int sz = dp(14);
                d.setBounds(0, 0, sz, sz);
                statusBadge.setCompoundDrawables(d, null, null, null);
                statusBadge.setCompoundDrawablePadding(dp(5));
                return;
            }
        }
        statusBadge.setCompoundDrawables(null, null, null, null);
    }

    private void updateStatusUi(Item item) {
        String st = statusLabel(item);
        if ("Đã có trên điện thoại".equals(st)) {
            statusBadge.setVisibility(View.GONE);
            downloadBtn.setText("Đã có");
            downloadBtn.setTextColor(Color.WHITE);
            downloadBtn.setBackground(pill(0xFF2563EB, 14));
        } else if ("Đang tải".equals(st)) {
            statusBadge.setVisibility(View.GONE);
            downloadBtn.setText("Đang tải…");
            downloadBtn.setTextColor(Color.WHITE);
            downloadBtn.setBackground(pill(0xFF1E40AF, 14));
        } else {
            statusBadge.setVisibility(View.VISIBLE);
            switch (st) {
                case "Lỗi" -> setStatusBadgeIcon(0, "Lỗi", 0xFFDC2626);
                case "Chưa kiểm tra" -> setStatusBadgeIcon(0, "Chưa KT", 0xFF64748B);
                default -> setStatusBadgeIcon(R.drawable.lv_pc, "PC", 0xFF0D9488);
            }
            downloadBtn.setText("↓  Tải");
            downloadBtn.setTextColor(0xFF0F172A);
            downloadBtn.setBackground(pill(0xFFF1F5F9, 14));
        }
        downloadBtn.setEnabled(!"Đang tải".equals(st));
        downloadBtn.setAlpha("Đang tải".equals(st) ? 0.7f : 1f);
    }

    static void showDownloadSummaryDialog(Activity act, boolean alreadyOnly, int toDownloadCount, int alreadyCount, long totalBytes, Runnable onConfirm) {
        showDownloadSummaryDialog(act, alreadyOnly, toDownloadCount, alreadyCount, totalBytes, null, onConfirm);
    }

    static void showDownloadSummaryDialog(
            Activity act,
            boolean alreadyOnly,
            int toDownloadCount,
            int alreadyCount,
            long totalBytes,
            DownloadWorker.LocalMediaMatch localMatch,
            Runnable onConfirm) {
        Dialog dlg = new Dialog(act);
        dlg.requestWindowFeature(Window.FEATURE_NO_TITLE);
        float d = act.getResources().getDisplayMetrics().density;
        java.util.function.IntUnaryOperator px = n -> Math.round(n * d);
        java.util.function.BiFunction<Integer, Integer, GradientDrawable> box = (fill, r) -> {
            GradientDrawable g = new GradientDrawable();
            g.setColor(fill);
            g.setCornerRadius(px.applyAsInt(r));
            return g;
        };

        LinearLayout card = new LinearLayout(act);
        card.setOrientation(LinearLayout.VERTICAL);
        GradientDrawable cardBg = new GradientDrawable();
        cardBg.setColor(Color.WHITE);
        cardBg.setCornerRadius(px.applyAsInt(22));
        card.setBackground(cardBg);
        card.setPadding(px.applyAsInt(20), px.applyAsInt(20), px.applyAsInt(20), px.applyAsInt(18));

        // Compact single-row header: icon + bold title · muted subtitle (Images 2 & 3)
        LinearLayout headerRow = new LinearLayout(act);
        headerRow.setOrientation(LinearLayout.HORIZONTAL);
        headerRow.setGravity(Gravity.CENTER_VERTICAL);
        LinearLayout.LayoutParams hrLp = new LinearLayout.LayoutParams(-1, -2);
        hrLp.bottomMargin = px.applyAsInt(14);

        TextView topIcon = new TextView(act);
        topIcon.setText(alreadyOnly ? "✓" : "↓");
        topIcon.setTextSize(17);
        topIcon.setTypeface(Typeface.DEFAULT_BOLD);
        topIcon.setGravity(Gravity.CENTER);
        topIcon.setTextColor(alreadyOnly ? 0xFF16A34A : 0xFF2563EB);
        topIcon.setBackground(box.apply(alreadyOnly ? 0xFFDCFCE7 : 0xFFEFF6FF, 10));
        LinearLayout.LayoutParams icLp = new LinearLayout.LayoutParams(px.applyAsInt(34), px.applyAsInt(34));
        icLp.rightMargin = px.applyAsInt(10);
        headerRow.addView(topIcon, icLp);

        String titleStr = alreadyOnly ? "Đã có trên điện thoại" : "Tải về điện thoại";
        String subStr = alreadyOnly ? "Mục này đã có trên điện thoại." : "Tải bản gốc về điện thoại?";
        android.text.SpannableStringBuilder headerText = new android.text.SpannableStringBuilder();
        headerText.append(titleStr);
        headerText.setSpan(new android.text.style.StyleSpan(Typeface.BOLD), 0, titleStr.length(), 0);
        headerText.setSpan(new android.text.style.ForegroundColorSpan(0xFF0F172A), 0, titleStr.length(), 0);
        int subStart = headerText.length();
        headerText.append(" · ").append(subStr);
        headerText.setSpan(new android.text.style.ForegroundColorSpan(0xFF64748B), subStart, headerText.length(), 0);
        headerText.setSpan(new android.text.style.RelativeSizeSpan(0.88f), subStart, headerText.length(), 0);

        TextView headerTitle = new TextView(act);
        headerTitle.setText(headerText);
        headerTitle.setTextSize(16);
        headerRow.addView(headerTitle, new LinearLayout.LayoutParams(0, -2, 1));
        card.addView(headerRow, hrLp);

        // Info summary card
        LinearLayout infoCard = new LinearLayout(act);
        infoCard.setOrientation(LinearLayout.VERTICAL);
        GradientDrawable infoBg = new GradientDrawable();
        infoBg.setColor(Color.WHITE);
        infoBg.setStroke(px.applyAsInt(1), 0xFFE2E8F0);
        infoBg.setCornerRadius(px.applyAsInt(14));
        infoCard.setBackground(infoBg);
        infoCard.setPadding(px.applyAsInt(14), px.applyAsInt(4), px.applyAsInt(14), px.applyAsInt(4));

        String sizeStr = android.text.format.Formatter.formatShortFileSize(act, Math.max(0, totalBytes));
        String locLabel = alreadyOnly && localMatch != null ? "Vị trí trên máy" : "Đích lưu";
        String locVal = alreadyOnly && localMatch != null ? localMatch.folderLabel() : "Album LocalVault";
        String locSub = alreadyOnly && localMatch != null
            ? (localMatch.relativePath() + (localMatch.displayName().isEmpty() ? "" : localMatch.displayName()))
            : "Pictures/LocalVault/";
        String[][] rows = {
            {"📥", "Số mục cần tải", toDownloadCount + " mục", null},
            {"📱", "Đã có trên điện thoại", alreadyCount + " mục", null},
            {"💾", "Dung lượng", sizeStr, null},
            {"📁", locLabel, locVal, locSub}
        };
        for (int i = 0; i < rows.length; i++) {
            if (i > 0) {
                View div = new View(act);
                div.setBackgroundColor(0xFFF1F5F9);
                infoCard.addView(div, new LinearLayout.LayoutParams(-1, px.applyAsInt(1)));
            }
            if (rows[i][3] != null) {
                LinearLayout block = new LinearLayout(act);
                block.setOrientation(LinearLayout.VERTICAL);
                block.setPadding(0, px.applyAsInt(10), 0, px.applyAsInt(10));

                LinearLayout topRow = new LinearLayout(act);
                topRow.setOrientation(LinearLayout.HORIZONTAL);
                topRow.setGravity(Gravity.CENTER_VERTICAL);

                TextView ric = new TextView(act);
                ric.setText(rows[i][0]);
                ric.setTextSize(14);
                ric.setPadding(0, 0, px.applyAsInt(8), 0);
                topRow.addView(ric);

                TextView rlbl = new TextView(act);
                rlbl.setText(rows[i][1]);
                rlbl.setTextSize(13.5f);
                rlbl.setTextColor(0xFF64748B);
                rlbl.setSingleLine(true);
                topRow.addView(rlbl, new LinearLayout.LayoutParams(0, -2, 1));

                TextView rval = new TextView(act);
                rval.setText(rows[i][2]);
                rval.setTextSize(14);
                rval.setTypeface(Typeface.DEFAULT_BOLD);
                rval.setTextColor(0xFF0F172A);
                rval.setSingleLine(true);
                rval.setEllipsize(android.text.TextUtils.TruncateAt.END);
                rval.setPadding(px.applyAsInt(8), 0, 0, 0);
                topRow.addView(rval);
                block.addView(topRow, new LinearLayout.LayoutParams(-1, -2));

                TextView rsub = new TextView(act);
                rsub.setText(rows[i][3]);
                rsub.setTextSize(11.5f);
                rsub.setTextColor(0xFF475569);
                rsub.setBackground(box.apply(0xFFF8FAFC, 8));
                rsub.setPadding(px.applyAsInt(10), px.applyAsInt(6), px.applyAsInt(10), px.applyAsInt(6));
                rsub.setMaxLines(2);
                rsub.setEllipsize(android.text.TextUtils.TruncateAt.MIDDLE);
                LinearLayout.LayoutParams subLp = new LinearLayout.LayoutParams(-1, -2);
                subLp.topMargin = px.applyAsInt(6);
                block.addView(rsub, subLp);

                infoCard.addView(block, new LinearLayout.LayoutParams(-1, -2));
                continue;
            }

            LinearLayout r = new LinearLayout(act);
            r.setOrientation(LinearLayout.HORIZONTAL);
            r.setGravity(Gravity.CENTER_VERTICAL);
            r.setPadding(0, px.applyAsInt(10), 0, px.applyAsInt(10));

            TextView ric = new TextView(act);
            ric.setText(rows[i][0]);
            ric.setTextSize(14);
            ric.setPadding(0, 0, px.applyAsInt(8), 0);
            r.addView(ric);

            TextView rlbl = new TextView(act);
            rlbl.setText(rows[i][1]);
            rlbl.setTextSize(13.5f);
            rlbl.setTextColor(0xFF64748B);
            r.addView(rlbl, new LinearLayout.LayoutParams(0, -2, 1));

            TextView rval = new TextView(act);
            rval.setText(rows[i][2]);
            rval.setTextSize(14);
            rval.setTypeface(Typeface.DEFAULT_BOLD);
            rval.setTextColor(0xFF0F172A);
            rval.setGravity(Gravity.END);
            r.addView(rval);
            infoCard.addView(r, new LinearLayout.LayoutParams(-1, -2));
        }
        LinearLayout.LayoutParams icardLp = new LinearLayout.LayoutParams(-1, -2);
        icardLp.bottomMargin = px.applyAsInt(18);
        card.addView(infoCard, icardLp);

        LinearLayout btnRow = new LinearLayout(act);
        btnRow.setOrientation(LinearLayout.HORIZONTAL);
        btnRow.setGravity(alreadyOnly ? Gravity.END : Gravity.CENTER_VERTICAL);
        if (alreadyOnly) {
            Button closeBtn = new Button(act);
            closeBtn.setText("Đóng");
            closeBtn.setAllCaps(false);
            closeBtn.setTextSize(14.5f);
            closeBtn.setTypeface(Typeface.DEFAULT_BOLD);
            closeBtn.setTextColor(0xFF1E293B);
            closeBtn.setBackground(box.apply(0xFFF1F5F9, 12));
            closeBtn.setElevation(0);
            closeBtn.setStateListAnimator(null);
            closeBtn.setPadding(px.applyAsInt(20), 0, px.applyAsInt(20), 0);
            closeBtn.setOnClickListener(v -> dlg.dismiss());
            if (localMatch != null) {
                LinearLayout.LayoutParams cLp = new LinearLayout.LayoutParams(0, px.applyAsInt(46), 1);
                cLp.rightMargin = px.applyAsInt(10);
                btnRow.addView(closeBtn, cLp);

                Button openBtn = new Button(act);
                openBtn.setText(localMatch.mimeType().startsWith("video/") ? "Mở video trên máy" : "Mở ảnh trên máy");
                openBtn.setAllCaps(false);
                openBtn.setTextSize(14.5f);
                openBtn.setTypeface(Typeface.DEFAULT_BOLD);
                openBtn.setTextColor(Color.WHITE);
                openBtn.setBackground(box.apply(0xFF1D6FE2, 12));
                openBtn.setElevation(0);
                openBtn.setStateListAnimator(null);
                openBtn.setOnClickListener(v -> {
                    dlg.dismiss();
                    try {
                        Intent viewIntent = new Intent(Intent.ACTION_VIEW);
                        viewIntent.setDataAndType(localMatch.uri(), localMatch.mimeType());
                        viewIntent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                        Intent chooser = Intent.createChooser(viewIntent, "Mở bằng ứng dụng");
                        if (localMatch.mimeType().startsWith("video/")) {
                            Intent miGallery = new Intent("com.android.camera.action.REVIEW");
                            miGallery.setDataAndType(localMatch.uri(), localMatch.mimeType());
                            miGallery.setPackage("com.miui.gallery");
                            miGallery.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                            if (miGallery.resolveActivity(act.getPackageManager()) != null) {
                                chooser.putExtra(Intent.EXTRA_INITIAL_INTENTS, new Intent[]{miGallery});
                            }
                        }
                        act.startActivity(chooser);
                    } catch (Exception ex) {
                        Toast.makeText(act, "Không tìm thấy ứng dụng phù hợp để mở tệp này", Toast.LENGTH_SHORT).show();
                    }
                });
                btnRow.addView(openBtn, new LinearLayout.LayoutParams(0, px.applyAsInt(46), 1.4f));
            } else {
                btnRow.addView(closeBtn, new LinearLayout.LayoutParams(-2, px.applyAsInt(44)));
            }
        } else {
            Button cancelBtn = new Button(act);
            cancelBtn.setText("Hủy");
            cancelBtn.setAllCaps(false);
            cancelBtn.setTextSize(14.5f);
            cancelBtn.setTypeface(Typeface.DEFAULT_BOLD);
            cancelBtn.setTextColor(0xFF334155);
            cancelBtn.setBackground(box.apply(0xFFF1F5F9, 12));
            cancelBtn.setElevation(0);
            cancelBtn.setStateListAnimator(null);
            cancelBtn.setOnClickListener(v -> dlg.dismiss());
            LinearLayout.LayoutParams cLp = new LinearLayout.LayoutParams(0, px.applyAsInt(46), 1);
            cLp.rightMargin = px.applyAsInt(10);
            btnRow.addView(cancelBtn, cLp);

            Button okBtn = new Button(act);
            okBtn.setText("↓  Tải về");
            okBtn.setAllCaps(false);
            okBtn.setTextSize(14.5f);
            okBtn.setTypeface(Typeface.DEFAULT_BOLD);
            okBtn.setTextColor(Color.WHITE);
            okBtn.setBackground(box.apply(0xFF1D6FE2, 12));
            okBtn.setElevation(0);
            okBtn.setStateListAnimator(null);
            okBtn.setOnClickListener(v -> {
                dlg.dismiss();
                if (onConfirm != null) onConfirm.run();
            });
            btnRow.addView(okBtn, new LinearLayout.LayoutParams(0, px.applyAsInt(46), 1));
        }
        card.addView(btnRow, new LinearLayout.LayoutParams(-1, -2));

        FrameLayout wrap = new FrameLayout(act);
        wrap.setPadding(px.applyAsInt(18), 0, px.applyAsInt(18), 0);
        wrap.addView(card, new FrameLayout.LayoutParams(-1, -2));
        dlg.setContentView(wrap);
        if (dlg.getWindow() != null) {
            dlg.getWindow().setBackgroundDrawable(new android.graphics.drawable.ColorDrawable(Color.TRANSPARENT));
            dlg.getWindow().setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        }
        dlg.show();
    }

    private void confirmDownloadCurrent() {
        Item item = items.get(index);
        boolean already = DownloadWorker.completedDownloadHashes.contains(item.sha256) || handoffLocalHashes.contains(item.sha256);
        if (already) {
            io.execute(() -> {
                DownloadWorker.LocalMediaMatch match = DownloadWorker.findLocalMediaOnDevice(this, item.size, item.sha256);
                ui.post(() -> {
                    if (isFinishing() || isDestroyed()) return;
                    showDownloadSummaryDialog(this, true, 0, 1, item.size, match, null);
                });
            });
            return;
        }
        showDownloadSummaryDialog(
            this,
            false,
            1,
            0,
            item.size,
            null,
            () -> io.execute(() -> {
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
            }));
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
        previewCache.evictAll();
        io.shutdownNow();
        if (isFinishing()) {
            handoffItems = Collections.emptyList();
            handoffLocalHashes = Collections.emptySet();
        }
        super.onDestroy();
    }

    private static final class LanMediaDataSource extends MediaDataSource {
        static final int BLOCK_SIZE = 512 * 1024; // 512 KB blocks -> ~35ms fetch, fast seek & zero stutter
        private static final int MAX_BLOCKS = 32; // 16 MB LRU ring buffer
        private final LibraryClient client;
        private final long mediaId;
        private final long totalSize;
        private final boolean liveVideo;
        private final ExecutorService prefetchExec = Executors.newFixedThreadPool(2);
        private final Set<javax.net.ssl.HttpsURLConnection> activeConns = java.util.concurrent.ConcurrentHashMap.newKeySet();
        private final Map<Long, java.util.concurrent.Future<byte[]>> inFlight = new HashMap<>();
        private final LinkedHashMap<Long, byte[]> blocks = new LinkedHashMap<>(48, 0.75f, true) {
            @Override
            protected boolean removeEldestEntry(Map.Entry<Long, byte[]> eldest) {
                return size() > MAX_BLOCKS;
            }
        };
        private volatile boolean closed;

        LanMediaDataSource(LibraryClient client, long mediaId, long totalSize, byte[] initial, boolean liveVideo) {
            this.client = client;
            this.mediaId = mediaId;
            this.totalSize = totalSize;
            this.liveVideo = liveVideo;
            if (initial != null && initial.length > 0) {
                blocks.put(0L, initial);
                schedulePrefetchLocked(1L);
                schedulePrefetchLocked(2L);
            }
        }

        private byte[] fetchBlockDirect(long blockStart, int fetchLen) throws Exception {
            java.util.concurrent.atomic.AtomicReference<javax.net.ssl.HttpsURLConnection> ref = new java.util.concurrent.atomic.AtomicReference<>();
            try {
                LibraryClient.ChunkResult res = client.fetchVideoChunk(mediaId, blockStart, fetchLen, liveVideo, ref);
                javax.net.ssl.HttpsURLConnection c = ref.get();
                if (c != null) activeConns.remove(c);
                return (closed || res == null) ? null : res.data();
            } catch (Exception e) {
                javax.net.ssl.HttpsURLConnection c = ref.get();
                if (c != null) activeConns.remove(c);
                throw e;
            }
        }

        private void schedulePrefetchLocked(long blockIdx) {
            if (closed || blockIdx < 0) return;
            long blockStart = blockIdx * (long) BLOCK_SIZE;
            if (blockStart >= totalSize) return;
            if (blocks.containsKey(blockIdx) || inFlight.containsKey(blockIdx)) return;
            int fetchLen = (int) Math.min(BLOCK_SIZE, totalSize - blockStart);
            if (fetchLen <= 0) return;
            java.util.concurrent.Future<byte[]> fut = prefetchExec.submit(() -> {
                if (closed) return null;
                byte[] data = fetchBlockDirect(blockStart, fetchLen);
                synchronized (LanMediaDataSource.this) {
                    inFlight.remove(blockIdx);
                    if (!closed && data != null && data.length > 0) {
                        blocks.put(blockIdx, data);
                    }
                }
                return data;
            });
            inFlight.put(blockIdx, fut);
        }

        @Override
        public int readAt(long position, byte[] buffer, int offset, int size) throws IOException {
            if (closed || position < 0 || position >= totalSize) return -1;
            int want = (int) Math.min(size, totalSize - position);
            if (want <= 0) return 0;

            long blockIdx = position / BLOCK_SIZE;
            long blockStart = blockIdx * (long) BLOCK_SIZE;
            byte[] block;
            java.util.concurrent.Future<byte[]> pendingFuture = null;

            synchronized (this) {
                if (closed) return -1;
                block = blocks.get(blockIdx);
                if (block == null) {
                    pendingFuture = inFlight.get(blockIdx);
                }
                // Keep 4 blocks (2 MB) warming ahead across 2 parallel prefetch threads
                schedulePrefetchLocked(blockIdx + 1);
                schedulePrefetchLocked(blockIdx + 2);
                schedulePrefetchLocked(blockIdx + 3);
                schedulePrefetchLocked(blockIdx + 4);
            }

            if (block == null && pendingFuture != null) {
                try {
                    block = pendingFuture.get();
                } catch (Exception ignored) {
                    if (closed) return -1;
                }
            }

            if (block == null) {
                try {
                    int fetchLen = (int) Math.min(BLOCK_SIZE, totalSize - blockStart);
                    block = fetchBlockDirect(blockStart, fetchLen);
                    if (closed || block == null || block.length == 0) return -1;
                    synchronized (this) {
                        if (!closed) blocks.put(blockIdx, block);
                    }
                } catch (Exception e) {
                    if (closed) return -1;
                    throw new IOException("Lỗi đọc luồng video LAN", e);
                }
            }

            int rel = (int) (position - blockStart);
            if (rel >= block.length) return -1;
            int copy = Math.min(want, block.length - rel);
            System.arraycopy(block, rel, buffer, offset, copy);
            return copy;
        }

        @Override
        public long getSize() {
            return totalSize;
        }

        @Override
        public void close() {
            closed = true;
            SyncService.viewerStreamingActive = false;
            for (javax.net.ssl.HttpsURLConnection conn : activeConns) {
                try { conn.disconnect(); } catch (Exception ignored) {}
            }
            activeConns.clear();
            prefetchExec.shutdownNow();
            synchronized (this) {
                inFlight.clear();
                blocks.clear();
            }
        }
    }

    private static final class ZoomImageView extends ImageView {
        private final Matrix matrix = new Matrix();
        private final ScaleGestureDetector scaleDetector;
        private final GestureDetector gestureDetector;
        private float scale = 1f;
        private float tx = 0f, ty = 0f;
        private float lastX, lastY;
        private int activePointerId = MotionEvent.INVALID_POINTER_ID;
        private boolean dragging;

        ZoomImageView(Context ctx, Runnable onSwipePrev, Runnable onSwipeNext, Runnable onSingleTap) {
            super(ctx);
            setScaleType(ScaleType.MATRIX);
            scaleDetector = new ScaleGestureDetector(ctx, new ScaleGestureDetector.SimpleOnScaleGestureListener() {
                @Override
                public boolean onScale(ScaleGestureDetector d) {
                    float prevScale = scale;
                    float next = Math.max(1f, Math.min(4.5f, scale * d.getScaleFactor()));
                    if (next <= 1.02f) {
                        scale = 1f; tx = 0; ty = 0;
                    } else {
                        float ratio = next / prevScale;
                        float fx = d.getFocusX() - getWidth() / 2f;
                        float fy = d.getFocusY() - getHeight() / 2f;
                        tx = fx - (fx - tx) * ratio;
                        ty = fy - (fy - ty) * ratio;
                        scale = next;
                    }
                    applyMatrix();
                    return true;
                }
            });
            gestureDetector = new GestureDetector(ctx, new GestureDetector.SimpleOnGestureListener() {
                @Override
                public boolean onSingleTapConfirmed(MotionEvent e) {
                    if (onSingleTap != null) onSingleTap.run();
                    return true;
                }
                @Override
                public boolean onDoubleTap(MotionEvent e) {
                    if (scale > 1.2f) {
                        scale = 1f; tx = 0; ty = 0;
                    } else {
                        float prevScale = scale;
                        scale = 2.5f;
                        float ratio = scale / prevScale;
                        float fx = e.getX() - getWidth() / 2f;
                        float fy = e.getY() - getHeight() / 2f;
                        tx = fx - (fx - tx) * ratio;
                        ty = fy - (fy - ty) * ratio;
                    }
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
            activePointerId = MotionEvent.INVALID_POINTER_ID;
            dragging = false;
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
                    activePointerId = event.getPointerId(0);
                    lastX = event.getX(0);
                    lastY = event.getY(0);
                    dragging = true;
                    break;
                case MotionEvent.ACTION_POINTER_DOWN:
                    dragging = false;
                    break;
                case MotionEvent.ACTION_MOVE: {
                    int idx = event.findPointerIndex(activePointerId);
                    if (idx >= 0 && dragging && scale > 1.05f && !scaleDetector.isInProgress()) {
                        float x = event.getX(idx);
                        float y = event.getY(idx);
                        tx += x - lastX;
                        ty += y - lastY;
                        lastX = x;
                        lastY = y;
                        applyMatrix();
                    }
                    break;
                }
                case MotionEvent.ACTION_POINTER_UP: {
                    int upIdx = event.getActionIndex();
                    int upId = event.getPointerId(upIdx);
                    if (upId == activePointerId) {
                        int nextIdx = upIdx == 0 ? 1 : 0;
                        if (nextIdx < event.getPointerCount()) {
                            activePointerId = event.getPointerId(nextIdx);
                            lastX = event.getX(nextIdx);
                            lastY = event.getY(nextIdx);
                            dragging = true;
                        }
                    }
                    break;
                }
                case MotionEvent.ACTION_UP:
                case MotionEvent.ACTION_CANCEL:
                    activePointerId = MotionEvent.INVALID_POINTER_ID;
                    dragging = false;
                    break;
            }
            return true;
        }
    }
}
