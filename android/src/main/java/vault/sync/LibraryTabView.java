package vault.sync;

import android.app.AlertDialog;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.os.*;
import android.provider.MediaStore;
import android.text.TextUtils;
import android.view.*;
import android.widget.*;
import androidx.recyclerview.widget.GridLayoutManager;
import androidx.recyclerview.widget.RecyclerView;
import org.json.*;

import java.text.SimpleDateFormat;
import java.util.*;
import java.util.concurrent.*;

final class LibraryTabView {
    private static final class LifoBlockingDeque<E> extends LinkedBlockingDeque<E> {
        @Override
        public boolean offer(E e) {
            return super.offerFirst(e);
        }
        @Override
        public boolean offer(E e, long timeout, TimeUnit unit) throws InterruptedException {
            return super.offerFirst(e, timeout, unit);
        }
    }

    private static final int TYPE_DAY_HEADER = 0;
    private static final int TYPE_MEDIA_TILE = 1;
    private static final int TYPE_LOAD_MORE = 2;
    private static final String PAYLOAD_SELECTION = "sel";
    private static final String PAYLOAD_STATUS = "st";

    private static final class GridEntry {
        final int type;
        final String dayKey;
        final LibraryViewerActivity.Item item;
        final int itemIndex;

        GridEntry(int type, String dayKey, LibraryViewerActivity.Item item, int itemIndex) {
            this.type = type;
            this.dayKey = dayKey;
            this.item = item;
            this.itemIndex = itemIndex;
        }
    }

    private final MainActivity activity;
    private final SharedPreferences prefs;
    private final LibraryClient client;
    private final FrameLayout overlayHost;
    private final ScrollView scrollView;
    private final LinearLayout root;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService apiExec = Executors.newSingleThreadExecutor();
    private final ThreadPoolExecutor thumbExec = new ThreadPoolExecutor(
        4, 4, 30L, TimeUnit.SECONDS, new LifoBlockingDeque<>());
    private final ExecutorService localCheckExec = Executors.newSingleThreadExecutor();

    private TextView pcNameView, mainCountPill, connBadge, infoCountView, selectCountView, doneBannerText;
    private LinearLayout titleCol, infoRow, guidanceCard, contentContainer, drillHeaderRow, selectionBar, doneBanner, gridHost, offlineJobCard;
    private TextView guidanceTitle, guidanceBody, drillHeaderTitle, drillCountPill, offlineJobText;
    private Button topBackBtn, guidanceAction, loadMoreBtn;
    private View topHeaderSpacer;
    private ProgressBar busyBar;
    private RecyclerView mediaRecycler;
    private GridLayoutManager gridLayoutManager;
    private MediaGridAdapter mediaAdapter;
    private TimelineScrubberView timelineScrubber;
    private LinearLayout densityBar;
    private View btnDensityLarge, btnDensityMedium, btnDensityCompact;
    private DensityIconView iconDensityLarge, iconDensityMedium, iconDensityCompact;
    private String gridDensityMode = "medium";
    private int gridSpanCount = 3;
    private int mediaTileHeight;

    // Floating Google Photos-style bottom pill menu: (←) [ Thư viện | Khám phá ] (🔍)
    private LinearLayout floatingBar;
    private Button floatingBackBtn, pillLibraryBtn, pillExploreBtn, floatingSearchBtn;

    private final List<LibraryViewerActivity.Item> items = new ArrayList<>();
    private final List<GridEntry> gridEntries = new ArrayList<>();
    private final Map<Long, List<ImageView>> thumbViews = new LinkedHashMap<>();
    private final Map<Long, TileViewHolder> activeTileHolders = new HashMap<>();
    private final Map<String, List<Long>> dayItemIds = new LinkedHashMap<>();
    private final Set<Long> thumbRequested = ConcurrentHashMap.newKeySet();
    private final Set<Long> selectedIds = new LinkedHashSet<>();
    private final Set<Long> dragToggledIds = new HashSet<>();
    private boolean dragSelectActive = false;
    private float dragStartX, dragStartY;
    private final Set<String> localExistingHashes = ConcurrentHashMap.newKeySet();
    private final Set<String> localCheckedHashes = ConcurrentHashMap.newKeySet();
    private volatile boolean localCheckCompleted = false;

    // Sub-tab state: 0 = Thư viện, 1 = Khám phá
    private int subTab = 0;
    // Drill-down state (inside Khám phá or Search)
    private String drillTitle = null;
    private String drillFilter = "all"; // all, album, videos, favorites, screenshots, documents, recent, live, person, place
    private Long drillAlbumId = null;
    private Long drillPersonId = null;
    private String drillPlaceName = null;
    private String drillSearch = null;
    private boolean showingAllAlbums = false;
    private boolean drillFromAllAlbums = false;

    private String nextCursorDate = null;
    private Long nextCursorId = null;
    private String firstCursorDate = null;
    private Long firstCursorId = null;
    private boolean hasMore = false;
    private boolean hasMorePrev = false;
    private int totalCount = 0;
    private int windowStartOffset = 0;
    private int timelineSeq = 0;
    private int thumbGen = 0;
    private boolean loadingPage = false;
    private boolean loadingPrevPage = false;
    private int lastPermVersion = -1;
    private boolean lastBrowseEnabled = false;
    private boolean lastOnline = false;
    private String lastBadgeKey = "";
    private long seenCompletedAt = 0;
    private int savedLibraryPos = 0;
    private int savedLibraryOffset = 0;
    private int savedExploreScrollY = 0;
    private int savedAllAlbumsScrollY = 0;
    private int pendingRestoreScrollY = -1;
    private int pendingRestoreRecyclerPos = -1;
    private int pendingRestoreRecyclerOffset = 0;
    private int requestSeq = 0;
    private boolean thumbLoadScheduled = false;
    private final Runnable thumbLoadRunnable = () -> {
        thumbLoadScheduled = false;
        loadVisibleThumbnails();
    };

    private final int blue = 0xff106ec8, ink = 0xff172535, muted = 0xff637389;

    LibraryTabView(MainActivity activity, SharedPreferences prefs, FrameLayout overlayHost, ScrollView scrollView, LinearLayout container) {
        this.activity = activity;
        this.prefs = prefs;
        this.overlayHost = overlayHost;
        this.scrollView = scrollView;
        this.root = container;
        this.client = new LibraryClient(activity, prefs);
        build();
    }

    private int dp(int n) { return Math.round(n * activity.getResources().getDisplayMetrics().density); }

    private GradientDrawable round(int fill, int edge, int stroke, int radius) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(fill);
        d.setCornerRadius(dp(radius));
        if (stroke > 0) d.setStroke(dp(stroke), edge);
        return d;
    }

    private void build() {
        // Re-parent scrollView inside a vertical shell so RecyclerView gets full native viewport recycling for Media Grids
        // while ScrollView continues hosting Explore / All Albums smoothly.
        overlayHost.removeView(scrollView);
        LinearLayout tabShell = new LinearLayout(activity);
        tabShell.setOrientation(LinearLayout.VERTICAL);
        overlayHost.addView(tabShell, new FrameLayout.LayoutParams(-1, -1));

        LinearLayout topArea = new LinearLayout(activity);
        topArea.setOrientation(LinearLayout.VERTICAL);
        topArea.setPadding(dp(12), dp(9), dp(12), 0);
        tabShell.addView(topArea, new LinearLayout.LayoutParams(-1, -2));

        // Compact header: Lưu trữ · PC name (or ← Quay lại pill when drilled down) + status pill + refresh
        LinearLayout header = new LinearLayout(activity);
        header.setOrientation(LinearLayout.HORIZONTAL);
        header.setGravity(Gravity.CENTER_VERTICAL);
        header.setPadding(0, dp(2), 0, dp(8));

        topBackBtn = new Button(activity);
        topBackBtn.setText("←  Quay lại");
        topBackBtn.setAllCaps(false);
        topBackBtn.setTextSize(14);
        topBackBtn.setTypeface(Typeface.DEFAULT_BOLD);
        topBackBtn.setTextColor(ink);
        topBackBtn.setBackground(round(Color.WHITE, 0xffe2e8f0, 1, 20));
        topBackBtn.setElevation(0);
        topBackBtn.setStateListAnimator(null);
        topBackBtn.setPadding(dp(14), 0, dp(16), 0);
        topBackBtn.setVisibility(View.GONE);
        topBackBtn.setOnClickListener(v -> navigateBackFromDrillDown());
        header.addView(topBackBtn, new LinearLayout.LayoutParams(-2, dp(38)));

        topHeaderSpacer = new View(activity);
        topHeaderSpacer.setVisibility(View.GONE);
        header.addView(topHeaderSpacer, new LinearLayout.LayoutParams(0, 1, 1));

        titleCol = new LinearLayout(activity);
        titleCol.setOrientation(LinearLayout.VERTICAL);
        LinearLayout headingRow = new LinearLayout(activity);
        headingRow.setOrientation(LinearLayout.HORIZONTAL);
        headingRow.setGravity(Gravity.CENTER_VERTICAL);
        TextView heading = new TextView(activity);
        heading.setText("Lưu trữ");
        heading.setTextSize(22);
        heading.setTypeface(Typeface.DEFAULT_BOLD);
        heading.setTextColor(ink);
        heading.setIncludeFontPadding(false);
        headingRow.addView(heading);
        mainCountPill = new TextView(activity);
        mainCountPill.setTextSize(12);
        mainCountPill.setTypeface(Typeface.DEFAULT_BOLD);
        mainCountPill.setTextColor(muted);
        mainCountPill.setIncludeFontPadding(false);
        mainCountPill.setBackground(round(0xffeef2f6, 0, 0, 12));
        mainCountPill.setPadding(dp(9), dp(4), dp(9), dp(4));
        mainCountPill.setVisibility(View.GONE);
        LinearLayout.LayoutParams mcpLp = new LinearLayout.LayoutParams(-2, -2);
        mcpLp.leftMargin = dp(8);
        mcpLp.topMargin = dp(2);
        headingRow.addView(mainCountPill, mcpLp);
        pcNameView = new TextView(activity);
        pcNameView.setTextSize(13);
        pcNameView.setTextColor(muted);
        titleCol.addView(headingRow);
        titleCol.addView(pcNameView);
        header.addView(titleCol, new LinearLayout.LayoutParams(0, -2, 1));

        connBadge = new TextView(activity);
        connBadge.setTextSize(12);
        connBadge.setTypeface(Typeface.DEFAULT_BOLD);
        connBadge.setPadding(dp(12), dp(5), dp(12), dp(5));
        header.addView(connBadge, new LinearLayout.LayoutParams(-2, -2));

        FrameLayout refresh = new FrameLayout(activity);
        refresh.setBackground(round(Color.WHITE, 0xffdfe5ec, 1, 12));
        refresh.setClickable(true);
        refresh.setFocusable(true);
        refresh.setContentDescription("Làm mới");
        ImageView rfIcon = new ImageView(activity);
        rfIcon.setImageResource(R.drawable.ic_refresh);
        rfIcon.setScaleType(ImageView.ScaleType.FIT_CENTER);
        refresh.addView(rfIcon, new FrameLayout.LayoutParams(dp(19), dp(19), Gravity.CENTER));
        refresh.setOnClickListener(v -> reload(true));
        LinearLayout.LayoutParams rfLp = new LinearLayout.LayoutParams(dp(38), dp(38));
        rfLp.leftMargin = dp(8);
        header.addView(refresh, rfLp);
        topArea.addView(header);

        // Post-download completion banner (Mở album LocalVault)
        doneBanner = new LinearLayout(activity);
        doneBanner.setOrientation(LinearLayout.HORIZONTAL);
        doneBanner.setGravity(Gravity.CENTER_VERTICAL);
        doneBanner.setBackground(round(0xffdcfce7, 0xff86efac, 1, 12));
        doneBanner.setPadding(dp(12), dp(10), dp(10), dp(10));
        doneBanner.setVisibility(View.GONE);
        LinearLayout.LayoutParams dbLp = new LinearLayout.LayoutParams(-1, -2);
        dbLp.bottomMargin = dp(8);
        doneBannerText = new TextView(activity);
        doneBannerText.setTextColor(0xff166534);
        doneBannerText.setTextSize(13);
        doneBannerText.setTypeface(Typeface.DEFAULT_BOLD);
        doneBanner.addView(doneBannerText, new LinearLayout.LayoutParams(0, -2, 1));
        Button openAlbumBtn = new Button(activity);
        openAlbumBtn.setText("Mở album LocalVault");
        openAlbumBtn.setAllCaps(false);
        openAlbumBtn.setTextSize(12);
        openAlbumBtn.setTextColor(Color.WHITE);
        openAlbumBtn.setBackground(round(0xff16a34a, 0, 0, 10));
        openAlbumBtn.setElevation(0);
        openAlbumBtn.setStateListAnimator(null);
        openAlbumBtn.setPadding(dp(10), 0, dp(10), 0);
        openAlbumBtn.setOnClickListener(v -> openLocalVaultAlbum());
        doneBanner.addView(openAlbumBtn, new LinearLayout.LayoutParams(-2, dp(34)));
        topArea.addView(doneBanner, dbLp);

        // Offline waiting download job card
        offlineJobCard = new LinearLayout(activity);
        offlineJobCard.setOrientation(LinearLayout.VERTICAL);
        offlineJobCard.setBackground(round(0xfffff7ed, 0xfffed7aa, 1, 12));
        offlineJobCard.setPadding(dp(12), dp(10), dp(12), dp(10));
        offlineJobCard.setVisibility(View.GONE);
        offlineJobText = new TextView(activity);
        offlineJobText.setTextColor(0xff9a3412);
        offlineJobText.setTextSize(13);
        offlineJobCard.addView(offlineJobText);
        LinearLayout.LayoutParams ojLp = new LinearLayout.LayoutParams(-1, -2);
        ojLp.bottomMargin = dp(8);
        topArea.addView(offlineJobCard, ojLp);

        // Guidance card (unpaired / offline / no permission)
        guidanceCard = new LinearLayout(activity);
        guidanceCard.setOrientation(LinearLayout.VERTICAL);
        guidanceCard.setBackground(round(Color.WHITE, 0xffdfe5ec, 1, 14));
        guidanceCard.setPadding(dp(16), dp(16), dp(16), dp(16));
        guidanceTitle = new TextView(activity);
        guidanceTitle.setTextSize(16);
        guidanceTitle.setTypeface(Typeface.DEFAULT_BOLD);
        guidanceTitle.setTextColor(ink);
        guidanceBody = new TextView(activity);
        guidanceBody.setTextSize(13);
        guidanceBody.setTextColor(muted);
        guidanceBody.setPadding(0, dp(6), 0, dp(10));
        guidanceAction = new Button(activity);
        guidanceAction.setAllCaps(false);
        guidanceAction.setTextColor(Color.WHITE);
        guidanceAction.setBackground(round(blue, 0, 0, 10));
        guidanceAction.setElevation(0);
        guidanceAction.setStateListAnimator(null);
        guidanceCard.addView(guidanceTitle);
        guidanceCard.addView(guidanceBody);
        guidanceCard.addView(guidanceAction, new LinearLayout.LayoutParams(-2, dp(40)));
        topArea.addView(guidanceCard, new LinearLayout.LayoutParams(-1, -2));

        // Main browse content container (holds drill header + info row + bodyHost)
        contentContainer = new LinearLayout(activity);
        contentContainer.setOrientation(LinearLayout.VERTICAL);
        contentContainer.setVisibility(View.GONE);
        tabShell.addView(contentContainer, new LinearLayout.LayoutParams(-1, 0, 1));

        // Drill-down page title (Image 5 style: Video  [26 mục])
        drillHeaderRow = new LinearLayout(activity);
        drillHeaderRow.setOrientation(LinearLayout.HORIZONTAL);
        drillHeaderRow.setGravity(Gravity.CENTER_VERTICAL);
        drillHeaderRow.setPadding(dp(14), dp(2), dp(14), dp(4));
        drillHeaderRow.setVisibility(View.GONE);
        drillHeaderTitle = new TextView(activity);
        drillHeaderTitle.setTextSize(25);
        drillHeaderTitle.setTypeface(Typeface.DEFAULT_BOLD);
        drillHeaderTitle.setTextColor(ink);
        drillHeaderTitle.setIncludeFontPadding(false);
        drillHeaderTitle.setSingleLine(true);
        drillHeaderTitle.setEllipsize(TextUtils.TruncateAt.END);
        drillHeaderRow.addView(drillHeaderTitle, new LinearLayout.LayoutParams(-2, -2));

        drillCountPill = new TextView(activity);
        drillCountPill.setTextSize(13);
        drillCountPill.setTypeface(Typeface.DEFAULT_BOLD);
        drillCountPill.setTextColor(muted);
        drillCountPill.setIncludeFontPadding(false);
        drillCountPill.setBackground(round(0xffeef2f6, 0, 0, 14));
        drillCountPill.setPadding(dp(11), dp(5), dp(11), dp(5));
        drillCountPill.setVisibility(View.GONE);
        LinearLayout.LayoutParams dcpLp = new LinearLayout.LayoutParams(-2, -2);
        dcpLp.leftMargin = dp(10);
        dcpLp.topMargin = dp(3);
        drillHeaderRow.addView(drillCountPill, dcpLp);
        contentContainer.addView(drillHeaderRow);

        // 3-mode Grid Density Switcher (matches PC: Large 2-col | Medium 3-col | Compact 4-col, persisted in prefs)
        gridDensityMode = normalizeDensityMode(prefs.getString("lib_grid_density", "medium"));
        gridSpanCount = spanCountForDensity(gridDensityMode);
        densityBar = new LinearLayout(activity);
        densityBar.setOrientation(LinearLayout.HORIZONTAL);
        densityBar.setGravity(Gravity.END | Gravity.CENTER_VERTICAL);
        densityBar.setPadding(dp(12), dp(0), dp(12), dp(6));

        LinearLayout densityPill = new LinearLayout(activity);
        densityPill.setOrientation(LinearLayout.HORIZONTAL);
        densityPill.setGravity(Gravity.CENTER_VERTICAL);
        densityPill.setBackground(round(Color.WHITE, 0xffdfe5ec, 1, 14));
        densityPill.setPadding(dp(3), dp(3), dp(3), dp(3));

        iconDensityLarge = new DensityIconView(activity, 0);
        btnDensityLarge = wrapDensityBtn(iconDensityLarge, "Hiển thị lớn", "large");
        iconDensityMedium = new DensityIconView(activity, 1);
        btnDensityMedium = wrapDensityBtn(iconDensityMedium, "Hiển thị vừa", "medium");
        iconDensityCompact = new DensityIconView(activity, 2);
        btnDensityCompact = wrapDensityBtn(iconDensityCompact, "Hiển thị gọn", "compact");

        densityPill.addView(btnDensityLarge, new LinearLayout.LayoutParams(dp(34), dp(28)));
        densityPill.addView(btnDensityMedium, new LinearLayout.LayoutParams(dp(34), dp(28)));
        densityPill.addView(btnDensityCompact, new LinearLayout.LayoutParams(dp(34), dp(28)));
        densityBar.addView(densityPill, new LinearLayout.LayoutParams(-2, -2));
        contentContainer.addView(densityBar, new LinearLayout.LayoutParams(-1, -2));
        updateDensityButtonsUi();

        // Info count & busy bar (hidden when empty to avoid blank gaps)
        infoRow = new LinearLayout(activity);
        infoRow.setOrientation(LinearLayout.HORIZONTAL);
        infoRow.setGravity(Gravity.CENTER_VERTICAL);
        infoRow.setPadding(dp(12), 0, dp(12), 0);
        infoRow.setVisibility(View.GONE);
        infoCountView = new TextView(activity);
        infoCountView.setTextSize(13.5f);
        infoCountView.setTextColor(muted);
        infoCountView.setPadding(dp(2), 0, 0, dp(6));
        infoRow.addView(infoCountView, new LinearLayout.LayoutParams(0, -2, 1));
        busyBar = new ProgressBar(activity);
        busyBar.setVisibility(View.GONE);
        infoRow.addView(busyBar, new LinearLayout.LayoutParams(dp(20), dp(20)));
        contentContainer.addView(infoRow);

        // Multi-select action bar (Image 10 style: clean white rounded card)
        selectionBar = new LinearLayout(activity);
        selectionBar.setOrientation(LinearLayout.HORIZONTAL);
        selectionBar.setGravity(Gravity.CENTER_VERTICAL);
        selectionBar.setBackground(round(Color.WHITE, 0xffe2e8f0, 1, 16));
        selectionBar.setPadding(dp(14), dp(10), dp(10), dp(10));
        selectionBar.setVisibility(View.GONE);

        TextView selIcon = new TextView(activity);
        selIcon.setText("✓");
        selIcon.setTextSize(12);
        selIcon.setTypeface(Typeface.DEFAULT_BOLD);
        selIcon.setTextColor(Color.WHITE);
        selIcon.setGravity(Gravity.CENTER);
        selIcon.setBackground(round(0xff2563eb, 0, 0, 11));
        LinearLayout.LayoutParams siLp = new LinearLayout.LayoutParams(dp(22), dp(22));
        siLp.rightMargin = dp(9);
        selectionBar.addView(selIcon, siLp);

        selectCountView = new TextView(activity);
        selectCountView.setTextSize(14);
        selectCountView.setTypeface(Typeface.DEFAULT_BOLD);
        selectCountView.setTextColor(0xff1e293b);
        selectionBar.addView(selectCountView, new LinearLayout.LayoutParams(0, -2, 1));

        Button clearSel = new Button(activity);
        clearSel.setText("Bỏ chọn");
        clearSel.setAllCaps(false);
        clearSel.setTextSize(13);
        clearSel.setTypeface(Typeface.DEFAULT_BOLD);
        clearSel.setTextColor(0xff334155);
        clearSel.setBackground(round(0xfff1f5f9, 0, 0, 10));
        clearSel.setElevation(0);
        clearSel.setStateListAnimator(null);
        clearSel.setPadding(dp(12), 0, dp(12), 0);
        clearSel.setOnClickListener(v -> clearSelection());
        selectionBar.addView(clearSel, new LinearLayout.LayoutParams(-2, dp(36)));

        Button dlSel = new Button(activity);
        dlSel.setText("↓  Tải về");
        dlSel.setAllCaps(false);
        dlSel.setTextSize(13);
        dlSel.setTypeface(Typeface.DEFAULT_BOLD);
        dlSel.setTextColor(Color.WHITE);
        dlSel.setBackground(round(0xff10b981, 0, 0, 10));
        dlSel.setElevation(0);
        dlSel.setStateListAnimator(null);
        dlSel.setPadding(dp(14), 0, dp(14), 0);
        dlSel.setOnClickListener(v -> confirmBatchDownload());
        LinearLayout.LayoutParams dlLp = new LinearLayout.LayoutParams(-2, dp(36));
        dlLp.leftMargin = dp(8);
        selectionBar.addView(dlSel, dlLp);
        selectionBar.setElevation(dp(4));
        if (Build.VERSION.SDK_INT >= 28) {
            selectionBar.setOutlineAmbientShadowColor(0x1A0F172A);
            selectionBar.setOutlineSpotShadowColor(0x280F172A);
        }
        FrameLayout.LayoutParams sbLp = new FrameLayout.LayoutParams(-1, -2, Gravity.TOP);
        sbLp.setMargins(dp(12), dp(8), dp(12), 0);
        overlayHost.addView(selectionBar, sbLp);

        // Body host switches cleanly between RecyclerView (media grids) and ScrollView (Explore / All Albums)
        FrameLayout bodyHost = new FrameLayout(activity);
        contentContainer.addView(bodyHost, new LinearLayout.LayoutParams(-1, 0, 1));

        // Explore / All Albums scroll container
        root.setPadding(dp(12), dp(2), dp(12), dp(84));
        gridHost = new LinearLayout(activity);
        gridHost.setOrientation(LinearLayout.VERTICAL);
        gridHost.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> {
            if (!thumbViews.isEmpty()) scheduleThumbLoad();
        });
        root.addView(gridHost, new LinearLayout.LayoutParams(-1, -2));
        bodyHost.addView(scrollView, new FrameLayout.LayoutParams(-1, -1));

        // High-performance RecyclerView for Media Grids (supports 10,000+ photos at 60-120fps without OOM)
        mediaTileHeight = computeTileHeightForSpan(gridSpanCount);
        mediaRecycler = new RecyclerView(activity);
        applyRecyclerGridPadding();
        mediaRecycler.setClipToPadding(false);
        mediaRecycler.setHasFixedSize(false);
        mediaRecycler.setItemAnimator(null);
        gridLayoutManager = new GridLayoutManager(activity, gridSpanCount);
        gridLayoutManager.setSpanSizeLookup(new GridLayoutManager.SpanSizeLookup() {
            @Override
            public int getSpanSize(int position) {
                if (position < 0 || position >= gridEntries.size()) return gridSpanCount;
                return gridEntries.get(position).type == TYPE_MEDIA_TILE ? 1 : gridSpanCount;
            }
        });
        mediaRecycler.setLayoutManager(gridLayoutManager);
        mediaAdapter = new MediaGridAdapter();
        mediaAdapter.setHasStableIds(true);
        mediaRecycler.setAdapter(mediaAdapter);
        mediaRecycler.addOnScrollListener(new RecyclerView.OnScrollListener() {
            @Override
            public void onScrolled(RecyclerView rv, int dx, int dy) {
                if (pendingRestoreRecyclerPos < 0 && subTab == 0 && drillTitle == null && !showingAllAlbums) {
                    int first = gridLayoutManager.findFirstVisibleItemPosition();
                    View topView = gridLayoutManager.findViewByPosition(first);
                    if (first >= 0) {
                        savedLibraryPos = first;
                        savedLibraryOffset = topView == null ? 0 : topView.getTop();
                    }
                }
                if (hasMore && !loadingPage && isShowingMediaGrid()) {
                    int lastVis = gridLayoutManager.findLastVisibleItemPosition();
                    if (lastVis >= gridEntries.size() - 18) {
                        loadNextPage();
                    }
                }
                if (hasMorePrev && !loadingPrevPage && !loadingPage && isShowingMediaGrid()) {
                    int firstVis = gridLayoutManager.findFirstVisibleItemPosition();
                    if (firstVis >= 0 && firstVis <= 10) {
                        loadPreviousPage();
                    }
                }
                if (timelineScrubber != null && isShowingMediaGrid() && totalCount > 0) {
                    int firstVis = gridLayoutManager.findFirstVisibleItemPosition();
                    int mediaIdx = 0;
                    if (firstVis >= 0 && firstVis < gridEntries.size()) {
                        for (int k = firstVis; k < Math.min(gridEntries.size(), firstVis + 6); k++) {
                            GridEntry ge = gridEntries.get(k);
                            if (ge.type == TYPE_MEDIA_TILE) {
                                mediaIdx = Math.max(0, ge.itemIndex);
                                break;
                            }
                        }
                    }
                    timelineScrubber.onGridScrolled(windowStartOffset + mediaIdx, totalCount);
                }
            }
        });
        mediaRecycler.addOnItemTouchListener(new RecyclerView.SimpleOnItemTouchListener() {
            @Override
            public boolean onInterceptTouchEvent(RecyclerView rv, MotionEvent ev) {
                if (selectedIds.isEmpty()) return false;
                int action = ev.getActionMasked();
                if (action == MotionEvent.ACTION_DOWN) {
                    dragStartX = ev.getX();
                    dragStartY = ev.getY();
                    dragSelectActive = false;
                    dragToggledIds.clear();
                    return false;
                }
                if (action == MotionEvent.ACTION_MOVE) {
                    float dx = ev.getX() - dragStartX;
                    float dy = ev.getY() - dragStartY;
                    if (!dragSelectActive && Math.hypot(dx, dy) > dp(12) && Math.abs(dx) >= Math.abs(dy) * 0.55f) {
                        dragSelectActive = true;
                        toggleTileAtRecyclerPos(rv, dragStartX, dragStartY);
                        toggleTileAtRecyclerPos(rv, ev.getX(), ev.getY());
                        return true;
                    }
                }
                if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) {
                    dragSelectActive = false;
                    dragToggledIds.clear();
                }
                return dragSelectActive;
            }
            @Override
            public void onTouchEvent(RecyclerView rv, MotionEvent ev) {
                int action = ev.getActionMasked();
                if (action == MotionEvent.ACTION_MOVE && dragSelectActive) {
                    toggleTileAtRecyclerPos(rv, ev.getX(), ev.getY());
                } else if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) {
                    dragSelectActive = false;
                    dragToggledIds.clear();
                }
            }
        });
        bodyHost.addView(mediaRecycler, new FrameLayout.LayoutParams(-1, -1));

        // Google Photos-style right-edge timeline scrubber overlay (only visible on Media Grids)
        timelineScrubber = new TimelineScrubberView(activity, this::jumpToTimelineBucket);
        timelineScrubber.setVisibility(View.GONE);
        bodyHost.addView(timelineScrubber, new FrameLayout.LayoutParams(-1, -1));

        // Legacy loadMoreBtn kept as hidden placeholder (RecyclerView renders footer natively)
        loadMoreBtn = new Button(activity);
        loadMoreBtn.setVisibility(View.GONE);

        // Viewport-aware thumbnail loading for Explore / All Albums ScrollView (throttled)
        scrollView.setOnScrollChangeListener((v, sx, sy, osx, osy) -> {
            if (pendingRestoreScrollY < 0) {
                if (subTab == 1 && drillTitle == null && !showingAllAlbums) savedExploreScrollY = sy;
                else if (showingAllAlbums) savedAllAlbumsScrollY = sy;
            }
            scheduleThumbLoad();
        });

        // Build Google Photos-style floating pill menu: [ Thư viện | Khám phá ]  (🔍)
        buildFloatingPillMenu();
    }

    private void toggleTileAtRecyclerPos(RecyclerView rv, float x, float y) {
        View child = rv.findChildViewUnder(x, y);
        if (child == null) return;
        RecyclerView.ViewHolder vh = rv.getChildViewHolder(child);
        if (vh instanceof TileViewHolder tvh && tvh.boundMediaId > 0) {
            if (dragToggledIds.add(tvh.boundMediaId)) {
                toggleSelect(tvh.boundMediaId);
            }
        }
    }

    private void scheduleThumbLoad() {
        if (thumbLoadScheduled) return;
        thumbLoadScheduled = true;
        ui.postDelayed(thumbLoadRunnable, 48);
    }

    private void buildFloatingPillMenu() {
        overlayHost.setClipChildren(false);
        overlayHost.setClipToPadding(false);

        floatingBar = new LinearLayout(activity);
        floatingBar.setOrientation(LinearLayout.HORIZONTAL);
        floatingBar.setGravity(Gravity.CENTER_VERTICAL);
        floatingBar.setClipChildren(false);
        floatingBar.setClipToPadding(false);
        floatingBar.setPadding(dp(12), dp(8), dp(12), dp(12));
        floatingBar.setVisibility(View.GONE);

        floatingBackBtn = new Button(activity);
        floatingBackBtn.setText("←");
        floatingBackBtn.setTextSize(19);
        floatingBackBtn.setTypeface(Typeface.DEFAULT_BOLD);
        floatingBackBtn.setTextColor(blue);
        floatingBackBtn.setBackground(round(0xccffffff, 0x80cbd5e1, 1, 26));
        floatingBackBtn.setElevation(dp(3));
        if (Build.VERSION.SDK_INT >= 28) {
            floatingBackBtn.setOutlineAmbientShadowColor(0x180f172a);
            floatingBackBtn.setOutlineSpotShadowColor(0x240f172a);
        }
        floatingBackBtn.setStateListAnimator(null);
        floatingBackBtn.setPadding(0, 0, 0, 0);
        floatingBackBtn.setContentDescription("Quay lại");
        floatingBackBtn.setVisibility(View.GONE);
        floatingBackBtn.setOnClickListener(v -> navigateBackFromDrillDown());
        LinearLayout.LayoutParams bLp = new LinearLayout.LayoutParams(dp(50), dp(50));
        bLp.rightMargin = dp(10);
        floatingBar.addView(floatingBackBtn, bLp);

        LinearLayout pill = new LinearLayout(activity);
        pill.setOrientation(LinearLayout.HORIZONTAL);
        pill.setGravity(Gravity.CENTER_VERTICAL);
        pill.setBackground(round(0xccffffff, 0x80cbd5e1, 1, 28));
        pill.setElevation(dp(3));
        if (Build.VERSION.SDK_INT >= 28) {
            pill.setOutlineAmbientShadowColor(0x180f172a);
            pill.setOutlineSpotShadowColor(0x240f172a);
        }
        pill.setPadding(dp(5), dp(5), dp(5), dp(5));

        pillLibraryBtn = new Button(activity);
        pillLibraryBtn.setText("Thư viện");
        pillLibraryBtn.setAllCaps(false);
        pillLibraryBtn.setTextSize(14.5f);
        pillLibraryBtn.setTypeface(Typeface.DEFAULT_BOLD);
        pillLibraryBtn.setElevation(0);
        pillLibraryBtn.setStateListAnimator(null);
        pillLibraryBtn.setPadding(dp(18), 0, dp(18), 0);
        pillLibraryBtn.setOnClickListener(v -> switchSubTab(0));
        pill.addView(pillLibraryBtn, new LinearLayout.LayoutParams(-2, dp(42)));

        pillExploreBtn = new Button(activity);
        pillExploreBtn.setText("Khám phá");
        pillExploreBtn.setAllCaps(false);
        pillExploreBtn.setTextSize(14.5f);
        pillExploreBtn.setTypeface(Typeface.DEFAULT_BOLD);
        pillExploreBtn.setElevation(0);
        pillExploreBtn.setStateListAnimator(null);
        pillExploreBtn.setPadding(dp(18), 0, dp(18), 0);
        pillExploreBtn.setOnClickListener(v -> switchSubTab(1));
        LinearLayout.LayoutParams exLp = new LinearLayout.LayoutParams(-2, dp(42));
        exLp.leftMargin = dp(4);
        pill.addView(pillExploreBtn, exLp);

        floatingBar.addView(pill);

        floatingSearchBtn = new Button(activity);
        floatingSearchBtn.setText("🔍");
        floatingSearchBtn.setTextSize(17);
        floatingSearchBtn.setTextColor(ink);
        floatingSearchBtn.setBackground(round(0xccffffff, 0x80cbd5e1, 1, 26));
        floatingSearchBtn.setElevation(dp(3));
        if (Build.VERSION.SDK_INT >= 28) {
            floatingSearchBtn.setOutlineAmbientShadowColor(0x180f172a);
            floatingSearchBtn.setOutlineSpotShadowColor(0x240f172a);
        }
        floatingSearchBtn.setStateListAnimator(null);
        floatingSearchBtn.setPadding(0, 0, 0, 0);
        floatingSearchBtn.setContentDescription("Tìm kiếm thư viện PC");
        floatingSearchBtn.setOnClickListener(v -> showSearchDialog());
        LinearLayout.LayoutParams sLp = new LinearLayout.LayoutParams(dp(50), dp(50));
        sLp.leftMargin = dp(10);
        floatingBar.addView(floatingSearchBtn, sLp);

        FrameLayout.LayoutParams barLp = new FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        barLp.bottomMargin = dp(6);
        overlayHost.addView(floatingBar, barLp);
        updateFloatingPillStyle();
    }

    private void updateFloatingPillStyle() {
        boolean inDrillDown = drillTitle != null || showingAllAlbums;
        boolean libActive = subTab == 0 && !inDrillDown;
        boolean expActive = subTab == 1 || inDrillDown;
        floatingBackBtn.setVisibility(inDrillDown ? View.VISIBLE : View.GONE);
        int pillPad = dp(inDrillDown ? 13 : 18);
        pillLibraryBtn.setPadding(pillPad, 0, pillPad, 0);
        pillExploreBtn.setPadding(pillPad, 0, pillPad, 0);
        pillLibraryBtn.setBackground(round(libActive ? 0xd9dcecf8 : Color.TRANSPARENT, 0, 0, 22));
        pillLibraryBtn.setTextColor(libActive ? 0xff0d4f8b : ink);
        pillExploreBtn.setBackground(round(expActive ? 0xd9dcecf8 : Color.TRANSPARENT, 0, 0, 22));
        pillExploreBtn.setTextColor(expActive ? 0xff0d4f8b : ink);
    }

    private void snapshotCurrentScroll() {
        if (subTab == 0 && drillTitle == null && !showingAllAlbums && gridLayoutManager != null) {
            int first = gridLayoutManager.findFirstVisibleItemPosition();
            if (first >= 0) {
                View topView = gridLayoutManager.findViewByPosition(first);
                savedLibraryPos = first;
                savedLibraryOffset = topView == null ? 0 : topView.getTop();
            }
            return;
        }
        int sy = scrollView.getScrollY();
        if (subTab == 1 && drillTitle == null && !showingAllAlbums) savedExploreScrollY = sy;
        else if (showingAllAlbums) savedAllAlbumsScrollY = sy;
    }

    private void applyPendingScrollRestore() {
        if (isShowingMediaGrid()) {
            final int pos = pendingRestoreRecyclerPos;
            final int off = pendingRestoreRecyclerOffset;
            if (pos >= 0 && gridLayoutManager != null) {
                mediaRecycler.post(() -> {
                    gridLayoutManager.scrollToPositionWithOffset(pos, off);
                    pendingRestoreRecyclerPos = -1;
                });
            }
            return;
        }
        final int target = pendingRestoreScrollY;
        if (target < 0) return;
        scrollView.post(() -> {
            scrollView.scrollTo(0, target);
            scrollView.post(() -> {
                scrollView.scrollTo(0, target);
                pendingRestoreScrollY = -1;
                loadVisibleThumbnails();
            });
        });
    }

    private void updateInfoRowVisibility() {
        boolean show = busyBar.getVisibility() == View.VISIBLE
            || (infoCountView.getText() != null && infoCountView.getText().length() > 0);
        infoRow.setVisibility(show ? View.VISIBLE : View.GONE);
    }

    private void switchSubTab(int nextTab) {
        if (subTab == nextTab && drillTitle == null && !showingAllAlbums) return;
        snapshotCurrentScroll();
        subTab = nextTab;
        drillTitle = null;
        drillFilter = "all";
        drillAlbumId = null;
        drillPersonId = null;
        drillPlaceName = null;
        drillSearch = null;
        showingAllAlbums = false;
        drillFromAllAlbums = false;
        if (nextTab == 0) {
            pendingRestoreRecyclerPos = savedLibraryPos;
            pendingRestoreRecyclerOffset = savedLibraryOffset;
            pendingRestoreScrollY = -1;
        } else {
            pendingRestoreRecyclerPos = -1;
            pendingRestoreScrollY = savedExploreScrollY;
        }
        clearSelection();
        updateFloatingPillStyle();
        reload(false);
    }

    private void openDrillDown(String title, String filter, Long albumId, Long personId, String placeName, String search) {
        snapshotCurrentScroll();
        drillFromAllAlbums = showingAllAlbums;
        drillTitle = title;
        drillFilter = filter;
        drillAlbumId = albumId;
        drillPersonId = personId;
        drillPlaceName = placeName;
        drillSearch = search;
        showingAllAlbums = false;
        pendingRestoreScrollY = 0;
        pendingRestoreRecyclerPos = 0;
        pendingRestoreRecyclerOffset = 0;
        clearSelection();
        updateFloatingPillStyle();
        reload(false);
    }

    private void openAllAlbums() {
        snapshotCurrentScroll();
        drillFromAllAlbums = false;
        drillTitle = "Tất cả album";
        drillFilter = "all";
        drillAlbumId = null;
        drillPersonId = null;
        drillPlaceName = null;
        drillSearch = null;
        showingAllAlbums = true;
        pendingRestoreScrollY = 0;
        pendingRestoreRecyclerPos = -1;
        clearSelection();
        updateFloatingPillStyle();
        reload(false);
    }

    private void navigateBackFromDrillDown() {
        if (drillFromAllAlbums && !showingAllAlbums) {
            drillFromAllAlbums = false;
            drillTitle = "Tất cả album";
            drillFilter = "all";
            drillAlbumId = null;
            drillPersonId = null;
            drillPlaceName = null;
            drillSearch = null;
            showingAllAlbums = true;
            pendingRestoreScrollY = savedAllAlbumsScrollY;
            pendingRestoreRecyclerPos = -1;
            clearSelection();
            updateFloatingPillStyle();
            reload(false);
            return;
        }
        exitDrillDown();
    }

    private void exitDrillDown() {
        drillTitle = null;
        drillFilter = "all";
        drillAlbumId = null;
        drillPersonId = null;
        drillPlaceName = null;
        drillSearch = null;
        showingAllAlbums = false;
        drillFromAllAlbums = false;
        if (subTab == 1) {
            pendingRestoreScrollY = savedExploreScrollY;
            pendingRestoreRecyclerPos = -1;
        } else {
            pendingRestoreScrollY = -1;
            pendingRestoreRecyclerPos = savedLibraryPos;
            pendingRestoreRecyclerOffset = savedLibraryOffset;
        }
        clearSelection();
        updateFloatingPillStyle();
        reload(false);
    }

    boolean handleBack() {
        if (!selectedIds.isEmpty()) {
            clearSelection();
            return true;
        }
        if (drillTitle != null || showingAllAlbums) {
            navigateBackFromDrillDown();
            return true;
        }
        if (subTab == 1) {
            switchSubTab(0);
            return true;
        }
        return false;
    }

    private void showSearchDialog() {
        android.app.Dialog dlg = new android.app.Dialog(activity);
        dlg.requestWindowFeature(Window.FEATURE_NO_TITLE);

        LinearLayout card = new LinearLayout(activity);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setBackground(round(0xfaffffff, 0xffe2e8f0, 1, 24));
        card.setPadding(dp(20), dp(12), dp(20), dp(18));

        // Subtle drag handle bar
        View handle = new View(activity);
        handle.setBackground(round(0xffcbd5e1, 0, 0, 3));
        LinearLayout.LayoutParams hLp = new LinearLayout.LayoutParams(dp(38), dp(4));
        hLp.gravity = Gravity.CENTER_HORIZONTAL;
        hLp.bottomMargin = dp(14);
        card.addView(handle, hLp);

        TextView title = new TextView(activity);
        title.setText("Tìm kiếm trong kho PC");
        title.setTextSize(20);
        title.setTypeface(Typeface.DEFAULT_BOLD);
        title.setTextColor(ink);
        card.addView(title);

        TextView sub = new TextView(activity);
        sub.setText("Nhập tên tệp, tên album hoặc định dạng…");
        sub.setTextSize(13);
        sub.setTextColor(muted);
        sub.setPadding(0, dp(4), 0, dp(14));
        card.addView(sub);

        // Rounded search input box
        LinearLayout inputBox = new LinearLayout(activity);
        inputBox.setOrientation(LinearLayout.HORIZONTAL);
        inputBox.setGravity(Gravity.CENTER_VERTICAL);
        inputBox.setBackground(round(0xfff1f5f9, 0xffcbd5e1, 1, 24));
        inputBox.setPadding(dp(14), 0, dp(10), 0);

        TextView searchIcon = new TextView(activity);
        searchIcon.setText("🔍");
        searchIcon.setTextSize(15);
        searchIcon.setPadding(0, 0, dp(8), 0);
        inputBox.addView(searchIcon);

        EditText input = new EditText(activity);
        input.setHint("Tìm kiếm tệp hoặc album…");
        input.setHintTextColor(0xff94a3b8);
        input.setTextColor(ink);
        input.setTextSize(15);
        input.setSingleLine(true);
        input.setBackground(null);
        input.setImeOptions(android.view.inputmethod.EditorInfo.IME_ACTION_SEARCH);
        if (drillSearch != null) {
            input.setText(drillSearch);
            input.setSelection(drillSearch.length());
        }
        inputBox.addView(input, new LinearLayout.LayoutParams(0, dp(46), 1));

        TextView clearBtn = new TextView(activity);
        clearBtn.setText("✕");
        clearBtn.setTextSize(11);
        clearBtn.setTypeface(Typeface.DEFAULT_BOLD);
        clearBtn.setTextColor(Color.WHITE);
        clearBtn.setGravity(Gravity.CENTER);
        clearBtn.setBackground(round(0xff64748b, 0, 0, 12));
        clearBtn.setVisibility(input.getText().length() > 0 ? View.VISIBLE : View.GONE);
        clearBtn.setOnClickListener(v -> input.setText(""));
        inputBox.addView(clearBtn, new LinearLayout.LayoutParams(dp(22), dp(22)));

        input.addTextChangedListener(new android.text.TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) {
                clearBtn.setVisibility(s.length() > 0 ? View.VISIBLE : View.GONE);
            }
            @Override public void afterTextChanged(android.text.Editable s) {}
        });

        LinearLayout.LayoutParams ibLp = new LinearLayout.LayoutParams(-1, dp(48));
        ibLp.bottomMargin = dp(12);
        card.addView(inputBox, ibLp);

        // Quick filter chips (Ảnh, Video, Tài liệu, Gần đây)
        HorizontalScrollView chipScroll = new HorizontalScrollView(activity);
        chipScroll.setHorizontalScrollBarEnabled(false);
        LinearLayout chipRow = new LinearLayout(activity);
        chipRow.setOrientation(LinearLayout.HORIZONTAL);
        chipScroll.addView(chipRow);

        String[][] chips = {
            {"🖼", "Ảnh", "all"},
            {"🎬", "Video", "videos"},
            {"📄", "Tài liệu", "documents"},
            {"🕒", "Gần đây", "recent"}
        };
        for (String[] c : chips) {
            TextView chip = new TextView(activity);
            chip.setText(c[0] + "  " + c[1]);
            chip.setTextSize(12.5f);
            chip.setTypeface(Typeface.DEFAULT_BOLD);
            chip.setTextColor(ink);
            chip.setBackground(round(Color.WHITE, 0xffcbd5e1, 1, 18));
            chip.setPadding(dp(12), dp(7), dp(12), dp(7));
            chip.setOnClickListener(v -> {
                dlg.dismiss();
                if ("all".equals(c[2])) {
                    switchSubTab(0);
                } else {
                    String titleLabel = "recent".equals(c[2]) ? "Mới thêm gần đây" : c[1];
                    openDrillDown(titleLabel, c[2], null, null, null, null);
                }
            });
            LinearLayout.LayoutParams cLp = new LinearLayout.LayoutParams(-2, -2);
            cLp.rightMargin = dp(8);
            chipRow.addView(chip, cLp);
        }
        LinearLayout.LayoutParams csLp = new LinearLayout.LayoutParams(-1, -2);
        csLp.bottomMargin = dp(18);
        card.addView(chipScroll, csLp);

        Runnable doSearch = () -> {
            String q = input.getText().toString().trim();
            dlg.dismiss();
            if (!q.isEmpty()) {
                openDrillDown("Tìm: \"" + q + "\"", "all", null, null, null, q);
            } else if (drillSearch != null) {
                exitDrillDown();
            }
        };
        input.setOnEditorActionListener((v, actionId, event) -> {
            if (actionId == android.view.inputmethod.EditorInfo.IME_ACTION_SEARCH) {
                doSearch.run();
                return true;
            }
            return false;
        });

        // Bottom actions: Hủy | 🔍 Tìm kiếm
        LinearLayout actions = new LinearLayout(activity);
        actions.setOrientation(LinearLayout.HORIZONTAL);
        actions.setGravity(Gravity.CENTER_VERTICAL);

        Button cancelBtn = new Button(activity);
        cancelBtn.setText("Hủy");
        cancelBtn.setAllCaps(false);
        cancelBtn.setTextSize(15);
        cancelBtn.setTypeface(Typeface.DEFAULT_BOLD);
        cancelBtn.setTextColor(muted);
        cancelBtn.setBackground(round(Color.TRANSPARENT, 0, 0, 18));
        cancelBtn.setElevation(0);
        cancelBtn.setStateListAnimator(null);
        cancelBtn.setPadding(dp(14), 0, dp(14), 0);
        cancelBtn.setOnClickListener(v -> dlg.dismiss());
        actions.addView(cancelBtn, new LinearLayout.LayoutParams(-2, dp(44)));

        actions.addView(new View(activity), new LinearLayout.LayoutParams(0, 1, 1));

        Button submitBtn = new Button(activity);
        submitBtn.setText("🔍  Tìm kiếm");
        submitBtn.setAllCaps(false);
        submitBtn.setTextSize(15);
        submitBtn.setTypeface(Typeface.DEFAULT_BOLD);
        submitBtn.setTextColor(Color.WHITE);
        submitBtn.setBackground(round(0xff1d6fe2, 0, 0, 22));
        submitBtn.setElevation(dp(2));
        submitBtn.setStateListAnimator(null);
        submitBtn.setPadding(dp(20), 0, dp(22), 0);
        submitBtn.setOnClickListener(v -> doSearch.run());
        actions.addView(submitBtn, new LinearLayout.LayoutParams(-2, dp(44)));

        card.addView(actions, new LinearLayout.LayoutParams(-1, -2));

        FrameLayout wrap = new FrameLayout(activity);
        wrap.setPadding(dp(16), 0, dp(16), 0);
        wrap.addView(card, new FrameLayout.LayoutParams(-1, -2));
        dlg.setContentView(wrap);
        if (dlg.getWindow() != null) {
            dlg.getWindow().setBackgroundDrawable(new android.graphics.drawable.ColorDrawable(Color.TRANSPARENT));
            dlg.getWindow().setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
            dlg.getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_VISIBLE);
        }
        dlg.show();
        input.requestFocus();
    }

    private boolean isShowingMediaGrid() {
        return (subTab == 0 && drillTitle == null) || (drillTitle != null && !showingAllAlbums);
    }

    void onTabShown() {
        refreshState();
        if (subTab == 0 && drillTitle == null && savedLibraryPos > 0 && gridLayoutManager != null) {
            mediaRecycler.post(() -> gridLayoutManager.scrollToPositionWithOffset(savedLibraryPos, savedLibraryOffset));
        } else if (!isShowingMediaGrid()) {
            scheduleThumbLoad();
        }
    }

    void onTick() {
        refreshState();
        updateAllStatusBadges();
    }

    private void refreshState() {
        boolean paired = prefs.contains("token");
        boolean online = paired && SyncService.contact > 0 && SystemClock.elapsedRealtime() - SyncService.contact < 12000;
        String pcName = prefs.getString("vault", "");
        if (pcName.isEmpty()) pcName = prefs.getString("usbPc", "Chưa ghép nối PC");
        pcNameView.setText(pcName);

        JSONObject bp = SyncService.browsePermission;
        if (bp == null) {
            try {
                bp = new JSONObject(prefs.getString("config", "{}")).optJSONObject("browsePermission");
            } catch (JSONException ignored) {}
        }
        boolean browseEnabled = bp == null || bp.optBoolean("enabled", true);
        int permVersion = bp != null ? bp.optInt("version", 1) : 1;

        if (DownloadWorker.lastDownloadCompletedAt > seenCompletedAt && DownloadWorker.lastDownloadCompletedCount > 0) {
            doneBannerText.setText("Đã tải xong " + DownloadWorker.lastDownloadCompletedCount + " mục vào album LocalVault");
            doneBanner.setVisibility(View.VISIBLE);
        }

        JSONObject curJob = DownloadWorker.currentJob;
        boolean hasWaitingJob = !online && curJob != null
            && ("queued".equals(curJob.optString("status")) || "running".equals(curJob.optString("status")));
        if (hasWaitingJob) {
            int left = curJob.optInt("pendingItems", curJob.optInt("totalItems"));
            offlineJobText.setText("Đang chờ kết nối PC để tiếp tục tải " + left + " mục về album LocalVault.");
            offlineJobCard.setVisibility(View.VISIBLE);
        } else {
            offlineJobCard.setVisibility(View.GONE);
        }

        if (!paired) {
            setBadge("Chưa ghép nối", 0xfff1f5f9, muted);
            showGuidance("Chưa ghép nối Wi-Fi với PC",
                "Quét mã QR trong LocalVault trên PC (Đồng bộ điện thoại → Ghép Wi-Fi) để duyệt kho ảnh và tải bản gốc qua mạng nội bộ.",
                "Quét QR ghép nối", activity::scan);
            lastOnline = false;
            lastBrowseEnabled = false;
            return;
        }

        if (!online) {
            setBadge("PC ngoại tuyến", 0xfffff1d2, 0xff9a3412);
            showGuidance("PC đang ngoại tuyến",
                "Hãy mở LocalVault trên " + pcName + " và kết nối cùng mạng Wi-Fi để duyệt thư viện và tải ảnh.",
                "Thử kết nối lại", () -> { SyncService.dirty = true; activity.start(); });
            lastOnline = false;
            return;
        }

        if (!browseEnabled) {
            setBadge("Đã tắt quyền", 0xffffe4e6, 0xff9f1239);
            if (lastBrowseEnabled || lastPermVersion != permVersion) {
                LibraryCache.clear(activity);
                thumbRequested.clear();
                items.clear();
                gridEntries.clear();
                activeTileHolders.clear();
                if (mediaAdapter != null) mediaAdapter.notifyDataSetChanged();
                gridHost.removeAllViews();
                clearSelection();
            }
            lastBrowseEnabled = false;
            lastPermVersion = permVersion;
            lastOnline = true;
            showGuidance("PC đang tắt quyền xem thư viện",
                "Mở LocalVault trên " + pcName + " → Đồng bộ điện thoại → Kết nối → nhấn biểu tượng Cài đặt (⚙) cạnh thiết bị này để bật quyền xem thư viện.",
                "Kiểm tra lại", () -> { SyncService.dirty = true; activity.start(); });
            return;
        }

        setBadge("● Trực tuyến", 0xffdcfce7, 0xff15803d);
        guidanceCard.setVisibility(View.GONE);
        contentContainer.setVisibility(View.VISIBLE);
        floatingBar.setVisibility(View.VISIBLE);

        boolean permChanged = lastPermVersion != permVersion;
        boolean justCameOnline = !lastOnline || !lastBrowseEnabled;
        if (permChanged) {
            LibraryCache.ensureVersion(activity, permVersion);
            thumbRequested.clear();
            clearSelection();
            drillTitle = null;
            showingAllAlbums = false;
            drillFromAllAlbums = false;
            updateFloatingPillStyle();
        }
        lastOnline = true;
        lastBrowseEnabled = true;
        lastPermVersion = permVersion;

        boolean hasContent = isShowingMediaGrid() ? !gridEntries.isEmpty() : gridHost.getChildCount() > 0;
        if (permChanged || justCameOnline || (!hasContent && !loadingPage)) {
            reload(false);
        }
    }

    private void setBadge(String text, int bg, int fg) {
        // LV-025: Skip redundant drawable allocation and relayout on 750ms ticks when badge state is unchanged.
        String key = text + "|" + bg + "|" + fg;
        if (key.equals(lastBadgeKey)) return;
        lastBadgeKey = key;
        connBadge.setText(text);
        connBadge.setTextColor(fg);
        connBadge.setBackground(round(bg, 0, 0, 14));
    }

    private void showGuidance(String title, String body, String btnText, Runnable action) {
        guidanceCard.setVisibility(View.VISIBLE);
        contentContainer.setVisibility(View.GONE);
        floatingBar.setVisibility(View.GONE);
        guidanceTitle.setText(title);
        guidanceBody.setText(body);
        guidanceAction.setText(btnText);
        guidanceAction.setOnClickListener(v -> action.run());
    }

    private void reload(boolean forceClearCache) {
        if (forceClearCache) {
            LibraryCache.clear(activity);
        }
        ++requestSeq;
        loadingPage = false;
        busyBar.setVisibility(View.GONE);
        ++thumbGen;
        thumbRequested.clear();
        thumbExec.getQueue().clear();
        items.clear();
        gridEntries.clear();
        activeTileHolders.clear();
        thumbViews.clear();
        dayItemIds.clear();
        if (mediaAdapter != null) mediaAdapter.notifyDataSetChanged();
        gridHost.removeAllViews();
        nextCursorDate = null;
        nextCursorId = null;
        firstCursorDate = null;
        firstCursorId = null;
        hasMore = false;
        hasMorePrev = false;
        loadingPrevPage = false;
        totalCount = 0;
        windowStartOffset = 0;
        drillCountPill.setVisibility(View.GONE);
        if (subTab != 0 || drillTitle != null || showingAllAlbums) {
            mainCountPill.setVisibility(View.GONE);
        }
        boolean mediaMode = isShowingMediaGrid();
        mediaRecycler.setVisibility(mediaMode ? View.VISIBLE : View.GONE);
        scrollView.setVisibility(mediaMode ? View.GONE : View.VISIBLE);
        if (densityBar != null) densityBar.setVisibility(mediaMode ? View.VISIBLE : View.GONE);
        if (timelineScrubber != null) {
            timelineScrubber.setVisibility(mediaMode ? View.VISIBLE : View.GONE);
            timelineScrubber.clearTimeline();
        }
        if (!mediaMode && pendingRestoreScrollY <= 0) {
            scrollView.scrollTo(0, 0);
        } else if (mediaMode && pendingRestoreRecyclerPos <= 0 && gridLayoutManager != null) {
            gridLayoutManager.scrollToPositionWithOffset(0, 0);
        }
        updateInfoRowVisibility();

        boolean inDrill = drillTitle != null || showingAllAlbums;
        if (inDrill) {
            titleCol.setVisibility(View.GONE);
            topBackBtn.setVisibility(View.VISIBLE);
            topHeaderSpacer.setVisibility(View.VISIBLE);
            drillHeaderRow.setVisibility(View.VISIBLE);
            drillHeaderTitle.setText(drillTitle != null ? drillTitle : "Tất cả album");
        } else {
            titleCol.setVisibility(View.VISIBLE);
            topBackBtn.setVisibility(View.GONE);
            topHeaderSpacer.setVisibility(View.GONE);
            drillHeaderRow.setVisibility(View.GONE);
        }

        if (showingAllAlbums) {
            loadAllAlbums();
        } else if (subTab == 1 && drillTitle == null) {
            loadExplore();
        } else {
            loadNextPage();
            loadTimelineIndex();
        }
    }

    private static String normalizeDensityMode(String mode) {
        if ("large".equalsIgnoreCase(mode)) return "large";
        if ("compact".equalsIgnoreCase(mode)) return "compact";
        return "medium";
    }

    private static int spanCountForDensity(String mode) {
        if ("large".equals(mode)) return 3;
        if ("compact".equals(mode)) return 5;
        return 4;
    }

    private int tileMarginPx() {
        if (gridSpanCount >= 5) return dp(1);
        if (gridSpanCount == 4) return dp(2);
        return dp(3);
    }

    private int tileCornerDp() {
        if (gridSpanCount >= 5) return 2;
        if (gridSpanCount == 4) return 4;
        return 10;
    }

    private void applyRecyclerGridPadding() {
        if (mediaRecycler == null) return;
        int hPad = gridSpanCount >= 5 ? dp(2) : (gridSpanCount == 4 ? dp(4) : dp(9));
        mediaRecycler.setPadding(hPad, 0, hPad, dp(84));
    }

    private int computeTileHeightForSpan(int span) {
        int screenW = activity.getResources().getDisplayMetrics().widthPixels;
        int hPad = span >= 5 ? dp(4) : (span == 4 ? dp(8) : dp(18));
        int m = span >= 5 ? dp(2) : (span == 4 ? dp(4) : dp(6));
        int cell = Math.max(dp(64), (screenW - hPad - span * m) / Math.max(1, span));
        return cell;
    }

    private FrameLayout wrapDensityBtn(DensityIconView icon, String desc, String mode) {
        FrameLayout f = new FrameLayout(activity);
        f.setClickable(true);
        f.setFocusable(true);
        f.setContentDescription(desc);
        f.addView(icon, new FrameLayout.LayoutParams(dp(16), dp(16), Gravity.CENTER));
        f.setOnClickListener(v -> setGridDensityMode(mode));
        return f;
    }

    private void setGridDensityMode(String mode) {
        String norm = normalizeDensityMode(mode);
        if (norm.equals(gridDensityMode)) return;
        gridDensityMode = norm;
        gridSpanCount = spanCountForDensity(norm);
        mediaTileHeight = computeTileHeightForSpan(gridSpanCount);
        prefs.edit().putString("lib_grid_density", norm).apply();
        updateDensityButtonsUi();

        if (gridLayoutManager != null && mediaRecycler != null && mediaAdapter != null) {
            int anchorPos = gridLayoutManager.findFirstVisibleItemPosition();
            applyRecyclerGridPadding();
            gridLayoutManager.setSpanCount(gridSpanCount);
            mediaRecycler.getRecycledViewPool().clear();
            mediaAdapter.notifyDataSetChanged();
            if (anchorPos > 0 && anchorPos < gridEntries.size()) {
                gridLayoutManager.scrollToPositionWithOffset(anchorPos, 0);
            }
        }
    }

    private void updateDensityButtonsUi() {
        applyDensityBtnStyle(btnDensityLarge, iconDensityLarge, "large".equals(gridDensityMode));
        applyDensityBtnStyle(btnDensityMedium, iconDensityMedium, "medium".equals(gridDensityMode));
        applyDensityBtnStyle(btnDensityCompact, iconDensityCompact, "compact".equals(gridDensityMode));
    }

    private void applyDensityBtnStyle(View btn, DensityIconView icon, boolean active) {
        if (btn == null || icon == null) return;
        btn.setBackground(active ? round(0xffdbeafe, 0xff93c5fd, 1, 10) : null);
        icon.setColor(active ? 0xff1a73e8 : 0xff64748b);
    }

    private static final class DensityIconView extends View {
        private final int mode; // 0=large (1 box), 1=medium (2x2), 2=compact (3x3)
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final RectF rect = new RectF();

        DensityIconView(Context ctx, int mode) {
            super(ctx);
            this.mode = mode;
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(ctx.getResources().getDisplayMetrics().density * 1.4f);
            paint.setColor(0xff64748b);
        }

        void setColor(int c) {
            paint.setColor(c);
            invalidate();
        }

        @Override
        protected void onDraw(Canvas canvas) {
            super.onDraw(canvas);
            float w = getWidth(), h = getHeight();
            float pad = w * 0.1f;
            if (mode == 0) {
                float r = w * 0.14f;
                rect.set(pad, pad, w - pad, h - pad);
                canvas.drawRoundRect(rect, r, r, paint);
            } else if (mode == 1) {
                float gap = w * 0.12f;
                float cell = (w - pad * 2 - gap) / 2f;
                float r = cell * 0.22f;
                for (int row = 0; row < 2; row++) {
                    for (int col = 0; col < 2; col++) {
                        float l = pad + col * (cell + gap);
                        float t = pad + row * (cell + gap);
                        rect.set(l, t, l + cell, t + cell);
                        canvas.drawRoundRect(rect, r, r, paint);
                    }
                }
            } else {
                float gap = w * 0.08f;
                float cell = (w - pad * 2 - gap * 2) / 3f;
                float r = cell * 0.2f;
                for (int row = 0; row < 3; row++) {
                    for (int col = 0; col < 3; col++) {
                        float l = pad + col * (cell + gap);
                        float t = pad + row * (cell + gap);
                        rect.set(l, t, l + cell, t + cell);
                        canvas.drawRoundRect(rect, r, r, paint);
                    }
                }
            }
        }
    }

    private void loadTimelineIndex() {
        if (timelineScrubber == null || !isShowingMediaGrid()) return;
        final int tSeq = ++timelineSeq;
        final String filterToSend = drillTitle != null ? drillFilter : "all";
        final Long albId = drillTitle != null ? drillAlbumId : null;
        final Long pId = drillTitle != null ? drillPersonId : null;
        final String plName = drillTitle != null ? drillPlaceName : null;
        final String sQuery = drillTitle != null ? drillSearch : null;

        apiExec.execute(() -> {
            try {
                JSONObject res = client.fetchTimeline(filterToSend, albId, sQuery, pId, plName);
                int total = res.optInt("totalCount", 0);
                JSONArray arr = res.optJSONArray("buckets");
                List<TimelineScrubberView.Bucket> list = new ArrayList<>();
                if (arr != null) {
                    for (int i = 0; i < arr.length(); i++) {
                        JSONObject b = arr.getJSONObject(i);
                        String jCursor = b.isNull("jumpCursorDate") ? null : b.optString("jumpCursorDate", null);
                        list.add(new TimelineScrubberView.Bucket(
                            b.optInt("year", 0),
                            b.optInt("month", 0),
                            b.optInt("day", 0),
                            b.optInt("count", 0),
                            b.optInt("offset", 0),
                            jCursor));
                    }
                }
                ui.post(() -> {
                    if (tSeq != timelineSeq || timelineScrubber == null || !isShowingMediaGrid()) return;
                    timelineScrubber.setTimeline(total, list);
                });
            } catch (Exception ignored) {
                // Older PC server without /browse/timeline gracefully falls back to no scrubber
            }
        });
    }

    private void jumpToTimelineBucket(TimelineScrubberView.Bucket bucket) {
        if (!isShowingMediaGrid() || bucket == null) return;
        ++requestSeq; // Cancel any in-flight page load
        ++thumbGen;
        loadingPage = false;
        loadingPrevPage = false;
        thumbRequested.clear();
        thumbExec.getQueue().clear();
        items.clear();
        gridEntries.clear();
        activeTileHolders.clear();
        dayItemIds.clear();
        if (mediaAdapter != null) mediaAdapter.notifyDataSetChanged();

        windowStartOffset = Math.max(0, bucket.offset);
        nextCursorDate = bucket.jumpCursorDate;
        nextCursorId = bucket.jumpCursorDate == null ? null : Long.MAX_VALUE;
        firstCursorDate = null;
        firstCursorId = null;
        hasMore = true;
        hasMorePrev = bucket.offset > 0 && bucket.jumpCursorDate != null;
        if (gridLayoutManager != null) gridLayoutManager.scrollToPositionWithOffset(0, 0);
        loadNextPage();
    }

    private void loadPreviousPage() {
        if (loadingPrevPage || !hasMorePrev || firstCursorDate == null || firstCursorId == null) return;
        final int seq = requestSeq;
        loadingPrevPage = true;
        final String filterToSend = drillTitle != null ? drillFilter : "all";
        final Long albId = drillTitle != null ? drillAlbumId : null;
        final Long pId = drillTitle != null ? drillPersonId : null;
        final String plName = drillTitle != null ? drillPlaceName : null;
        final String sQuery = drillTitle != null ? drillSearch : null;
        final String cDate = firstCursorDate;
        final Long cId = firstCursorId;

        apiExec.execute(() -> {
            try {
                JSONObject res = client.fetchItems(filterToSend, albId, sQuery, cDate, cId, 60, pId, plName, "prev");
                boolean morePrev = res.optBoolean("hasMore", false);
                String fDate = res.isNull("firstCursorDate") ? null : res.optString("firstCursorDate", null);
                Long fId = res.isNull("firstCursorId") ? null : res.optLong("firstCursorId");
                JSONArray arr = res.optJSONArray("items");
                List<LibraryViewerActivity.Item> batch = new ArrayList<>();
                if (arr != null) {
                    for (int i = 0; i < arr.length(); i++) {
                        batch.add(new LibraryViewerActivity.Item(arr.getJSONObject(i)));
                    }
                }
                ui.post(() -> {
                    loadingPrevPage = false;
                    if (seq != requestSeq) return;
                    hasMorePrev = morePrev && !batch.isEmpty();
                    if (batch.isEmpty()) return;
                    if (fDate != null && fId != null) {
                        firstCursorDate = fDate;
                        firstCursorId = fId;
                    }
                    // Anchor current top visible item so prepending newer items never jerks scroll!
                    long anchorMediaId = -1;
                    int anchorTop = 0;
                    int firstVis = gridLayoutManager != null ? gridLayoutManager.findFirstVisibleItemPosition() : 0;
                    if (firstVis >= 0 && firstVis < gridEntries.size()) {
                        for (int k = firstVis; k < Math.min(gridEntries.size(), firstVis + 8); k++) {
                            GridEntry ge = gridEntries.get(k);
                            if (ge.type == TYPE_MEDIA_TILE && ge.item != null) {
                                anchorMediaId = ge.item.id;
                                View v = gridLayoutManager.findViewByPosition(k);
                                anchorTop = v != null ? v.getTop() : 0;
                                break;
                            }
                        }
                    }

                    items.addAll(0, batch);
                    windowStartOffset = Math.max(0, windowStartOffset - batch.size());
                    dayItemIds.clear();
                    appendMediaTiles(items, 0);

                    if (anchorMediaId > 0 && gridLayoutManager != null) {
                        for (int k = 0; k < gridEntries.size(); k++) {
                            GridEntry ge = gridEntries.get(k);
                            if (ge.type == TYPE_MEDIA_TILE && ge.item != null && ge.item.id == anchorMediaId) {
                                gridLayoutManager.scrollToPositionWithOffset(k, anchorTop);
                                break;
                            }
                        }
                    }
                    runLocalExistenceCheck(batch);
                });
            } catch (Exception ignored) {
                ui.post(() -> loadingPrevPage = false);
            }
        });
    }

    private void registerThumbView(long mediaId, ImageView iv) {
        if (mediaId <= 0) return;
        thumbViews.computeIfAbsent(mediaId, k -> new ArrayList<>()).add(iv);
        Bitmap cached = LibraryCache.getMem(mediaId);
        if (cached != null) iv.setImageBitmap(cached);
    }

    private void loadExplore() {
        final int seq = ++requestSeq;
        loadingPage = true;
        busyBar.setVisibility(View.VISIBLE);
        loadMoreBtn.setVisibility(View.GONE);
        infoCountView.setText("Đang tải mục Khám phá…");
        updateInfoRowVisibility();

        apiExec.execute(() -> {
            try {
                JSONObject res = client.fetchExplore();
                ui.post(() -> {
                    if (seq != requestSeq) return;
                    loadingPage = false;
                    busyBar.setVisibility(View.GONE);
                    renderExplore(res);
                });
            } catch (SecurityException sec) {
                ui.post(this::handleRevokedOrNarrowed);
            } catch (Exception ex) {
                ui.post(() -> {
                    if (seq != requestSeq) return;
                    loadingPage = false;
                    busyBar.setVisibility(View.GONE);
                    infoCountView.setText("Không tải được Khám phá: " + ex.getMessage());
                    updateInfoRowVisibility();
                });
            }
        });
    }

    private void renderExplore(JSONObject res) {
        gridHost.removeAllViews();
        thumbViews.clear();
        infoCountView.setText("");
        updateInfoRowVisibility();

        JSONObject counts = res.optJSONObject("counts");
        int photoCount = counts != null ? counts.optInt("photos", 0) : 0;
        int favCount = counts != null ? counts.optInt("favorites", 0) : 0;
        int vidCount = counts != null ? counts.optInt("videos", 0) : 0;
        int shotCount = counts != null ? counts.optInt("screenshots", 0) : 0;
        int docCount = counts != null ? counts.optInt("documents", 0) : 0;
        int liveCount = counts != null ? counts.optInt("livePhotos", 0) : 0;
        int lockedCount = counts != null ? counts.optInt("locked", 0) : 0;
        int trashCount = counts != null ? counts.optInt("trash", 0) : 0;
        int archivedCount = counts != null ? counts.optInt("archived", 0) : 0;

        // 1. Top 4 Quick Shortcut Cards (evenly distributed, no heading text)
        LinearLayout quickRow = new LinearLayout(activity);
        quickRow.setOrientation(LinearLayout.HORIZONTAL);
        quickRow.setPadding(0, dp(2), 0, dp(2));

        addQuickShortcut(quickRow, R.drawable.ic_exp_photos, 0xff3b82f6, 0xff2563eb, "Ảnh", photoCount, () -> openDrillDown("Ảnh", "photos", null, null, null, null), false);
        addQuickShortcut(quickRow, R.drawable.ic_exp_video, 0xff6366f1, 0xff4f46e5, "Video", vidCount, () -> openDrillDown("Video", "videos", null, null, null, null), false);
        addQuickShortcut(quickRow, R.drawable.ic_exp_live, 0xff14b8a6, 0xff0284c7, "Ảnh động", liveCount, () -> openDrillDown("Ảnh động", "live", null, null, null, null), false);
        addQuickShortcut(quickRow, R.drawable.ic_exp_heart, 0xfff43f5e, 0xffe11d48, "Yêu thích", favCount, () -> openDrillDown("Yêu thích", "favorites", null, null, null, null), true);

        LinearLayout.LayoutParams qsLp = new LinearLayout.LayoutParams(-1, -2);
        qsLp.bottomMargin = dp(14);
        gridHost.addView(quickRow, qsLp);

        // 2. Album carousel
        JSONArray albums = res.optJSONArray("albums");
        if (albums != null && albums.length() > 0) {
            addSectionHeader("Album", "Xem tất cả", this::openAllAlbums);
            HorizontalScrollView albScroll = new HorizontalScrollView(activity);
            albScroll.setHorizontalScrollBarEnabled(false);
            LinearLayout albRow = new LinearLayout(activity);
            albRow.setOrientation(LinearLayout.HORIZONTAL);
            albScroll.addView(albRow);

            for (int i = 0; i < albums.length(); i++) {
                JSONObject a = albums.optJSONObject(i);
                if (a == null) continue;
                long id = a.optLong("id");
                String name = a.optString("name", "Album");
                int cnt = a.optInt("count", 0);
                long coverId = a.optLong("coverMediaId", -1);
                addPortraitPhotoCard(albRow, name, cnt + " mục", coverId, () -> openDrillDown(name, "album", id, null, null, null));
            }
            LinearLayout.LayoutParams asLp = new LinearLayout.LayoutParams(-1, -2);
            asLp.bottomMargin = dp(16);
            gridHost.addView(albScroll, asLp);
        }

        // 3. Người và thú cưng carousel
        JSONArray people = res.optJSONArray("people");
        if (people != null && people.length() > 0) {
            addSectionHeader("Người và thú cưng", null, null);
            HorizontalScrollView pScroll = new HorizontalScrollView(activity);
            pScroll.setHorizontalScrollBarEnabled(false);
            LinearLayout pRow = new LinearLayout(activity);
            pRow.setOrientation(LinearLayout.HORIZONTAL);
            pScroll.addView(pRow);

            for (int i = 0; i < people.length(); i++) {
                JSONObject pe = people.optJSONObject(i);
                if (pe == null) continue;
                long pid = pe.optLong("id");
                String name = pe.optString("name", "Chưa đặt tên");
                long coverId = pe.optLong("coverMediaId", -1);
                addPersonCircleCard(pRow, name, coverId, () -> openDrillDown(name, "person", null, pid, null, null));
            }
            LinearLayout.LayoutParams psLp = new LinearLayout.LayoutParams(-1, -2);
            psLp.bottomMargin = dp(16);
            gridHost.addView(pScroll, psLp);
        }

        // 4. Địa điểm carousel
        JSONArray places = res.optJSONArray("places");
        if (places != null && places.length() > 0) {
            addSectionHeader("Địa điểm", null, null);
            HorizontalScrollView plScroll = new HorizontalScrollView(activity);
            plScroll.setHorizontalScrollBarEnabled(false);
            LinearLayout plRow = new LinearLayout(activity);
            plRow.setOrientation(LinearLayout.HORIZONTAL);
            plScroll.addView(plRow);

            for (int i = 0; i < places.length(); i++) {
                JSONObject pl = places.optJSONObject(i);
                if (pl == null) continue;
                String name = pl.optString("name", "");
                int cnt = pl.optInt("count", 0);
                long coverId = pl.optLong("coverMediaId", -1);
                addPlaceCard(plRow, name, cnt, coverId, () -> openDrillDown(name, "place", null, null, name, null));
            }
            LinearLayout.LayoutParams plLp = new LinearLayout.LayoutParams(-1, -2);
            plLp.bottomMargin = dp(16);
            gridHost.addView(plScroll, plLp);
        }

        // 5. Bộ sưu tập khác (2-column clean white cards)
        TextView otherTitle = new TextView(activity);
        otherTitle.setText("Bộ sưu tập khác");
        otherTitle.setTextSize(18);
        otherTitle.setTypeface(Typeface.DEFAULT_BOLD);
        otherTitle.setTextColor(ink);
        otherTitle.setPadding(dp(2), dp(4), 0, dp(10));
        gridHost.addView(otherTitle);

        int albumsCount = albums != null ? albums.length() : 0;
        addCollectionRow(
            R.drawable.ic_exp_photos, 0xff3b82f6, 0xff2563eb, "Ảnh", photoCount, () -> openDrillDown("Ảnh", "photos", null, null, null, null),
            R.drawable.ic_exp_live, 0xff14b8a6, 0xff0284c7, "Ảnh động", liveCount, () -> openDrillDown("Ảnh động", "live", null, null, null, null)
        );
        addCollectionRow(
            R.drawable.ic_exp_video, 0xff6366f1, 0xff4f46e5, "Video", vidCount, () -> openDrillDown("Video", "videos", null, null, null, null),
            R.drawable.ic_exp_heart, 0xfff43f5e, 0xffe11d48, "Yêu thích", favCount, () -> openDrillDown("Yêu thích", "favorites", null, null, null, null)
        );
        addCollectionRow(
            R.drawable.ic_exp_albums, 0xff8b5cf6, 0xff6366f1, "Albums", albumsCount, this::openAllAlbums,
            R.drawable.ic_exp_screenshot, 0xffa855f7, 0xff7c3aed, "Ảnh chụp màn hình", shotCount, () -> openDrillDown("Ảnh chụp màn hình", "screenshots", null, null, null, null)
        );
        addCollectionRow(
            R.drawable.ic_exp_doc, 0xff0ea5e9, 0xff0284c7, "Tài liệu", docCount, () -> openDrillDown("Tài liệu", "documents", null, null, null, null),
            R.drawable.ic_exp_history, 0xff475569, 0xff334155, "Mới thêm gần đây", -1, () -> openDrillDown("Mới thêm gần đây", "recent", null, null, null, null)
        );
        if (lockedCount > 0 || trashCount > 0) {
            addCollectionRow(
                R.drawable.ic_exp_archive, 0xff0d9488, 0xff0f766e, "Lưu trữ", archivedCount, () -> openDrillDown("Lưu trữ", "archive", null, null, null, null),
                R.drawable.ic_exp_lock, 0xfff59e0b, 0xffd97706, "Thư mục khóa", lockedCount, () -> openDrillDown("Thư mục khóa", "locked", null, null, null, null)
            );
            // Single-left-column row for Thùng rác
            LinearLayout trashRow = new LinearLayout(activity);
            trashRow.setOrientation(LinearLayout.HORIZONTAL);
            addCollectionPill(trashRow, R.drawable.ic_exp_trash, 0xffef4444, 0xffdc2626, "Thùng rác", trashCount, () -> openDrillDown("Thùng rác", "trash", null, null, null, null), true);
            LinearLayout.LayoutParams emptyRightLp = new LinearLayout.LayoutParams(0, 1, 1);
            emptyRightLp.leftMargin = dp(5);
            trashRow.addView(new View(activity), emptyRightLp);
            LinearLayout.LayoutParams trLp = new LinearLayout.LayoutParams(-1, -2);
            trLp.bottomMargin = dp(10);
            gridHost.addView(trashRow, trLp);
        } else if (archivedCount > 0) {
            LinearLayout archRow = new LinearLayout(activity);
            archRow.setOrientation(LinearLayout.HORIZONTAL);
            addCollectionPill(archRow, R.drawable.ic_exp_archive, 0xff0d9488, 0xff0f766e, "Lưu trữ", archivedCount, () -> openDrillDown("Lưu trữ", "archive", null, null, null, null), true);
            LinearLayout.LayoutParams emptyRightLp = new LinearLayout.LayoutParams(0, 1, 1);
            emptyRightLp.leftMargin = dp(5);
            archRow.addView(new View(activity), emptyRightLp);
            LinearLayout.LayoutParams arLp = new LinearLayout.LayoutParams(-1, -2);
            arLp.bottomMargin = dp(10);
            gridHost.addView(archRow, arLp);
        }

        applyPendingScrollRestore();
        ui.postDelayed(this::loadVisibleThumbnails, 100);
    }

    private FrameLayout makeGradientIconBadge(int drawableRes, int startColor, int endColor, int sizeDp, int radiusDp, int iconSizeDp) {
        FrameLayout box = new FrameLayout(activity);
        GradientDrawable bg = new GradientDrawable(GradientDrawable.Orientation.TL_BR, new int[]{startColor, endColor});
        bg.setCornerRadius(dp(radiusDp));
        box.setBackground(bg);
        ImageView iv = new ImageView(activity);
        iv.setImageResource(drawableRes);
        iv.setScaleType(ImageView.ScaleType.FIT_CENTER);
        box.addView(iv, new FrameLayout.LayoutParams(dp(iconSizeDp), dp(iconSizeDp), Gravity.CENTER));
        return box;
    }

    private void addQuickShortcut(LinearLayout parent, int drawableRes, int gradStart, int gradEnd, String label, int count, Runnable onClick, boolean last) {
        LinearLayout card = new LinearLayout(activity);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setGravity(Gravity.CENTER_HORIZONTAL);
        card.setBackground(round(Color.WHITE, 0xffe2e8f0, 1, 16));
        card.setElevation(0);
        card.setPadding(dp(6), dp(11), dp(6), dp(11));

        FrameLayout badge = makeGradientIconBadge(drawableRes, gradStart, gradEnd, 44, 13, 23);
        card.addView(badge, new LinearLayout.LayoutParams(dp(44), dp(44)));

        TextView txt = new TextView(activity);
        txt.setText(label);
        txt.setTextSize(12.5f);
        txt.setTypeface(Typeface.DEFAULT_BOLD);
        txt.setTextColor(ink);
        txt.setGravity(Gravity.CENTER);
        txt.setSingleLine(true);
        txt.setEllipsize(TextUtils.TruncateAt.END);
        txt.setPadding(0, dp(8), 0, 0);
        card.addView(txt, new LinearLayout.LayoutParams(-1, -2));

        TextView sub = new TextView(activity);
        sub.setText(String.format(Locale.forLanguageTag("vi-VN"), "%,d mục", Math.max(0, count)));
        sub.setTextSize(11);
        sub.setTextColor(muted);
        sub.setGravity(Gravity.CENTER);
        sub.setPadding(0, dp(2), 0, 0);
        card.addView(sub, new LinearLayout.LayoutParams(-1, -2));

        card.setOnClickListener(v -> onClick.run());
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, -2, 1);
        if (!last) lp.rightMargin = dp(7);
        parent.addView(card, lp);
    }

    private void addSectionHeader(String title, String actionText, Runnable onAction) {
        LinearLayout row = new LinearLayout(activity);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setPadding(dp(2), dp(4), dp(2), dp(10));

        TextView t = new TextView(activity);
        t.setText(title);
        t.setTextSize(18);
        t.setTypeface(Typeface.DEFAULT_BOLD);
        t.setTextColor(ink);
        row.addView(t, new LinearLayout.LayoutParams(0, -2, 1));

        if (actionText != null && onAction != null) {
            TextView act = new TextView(activity);
            act.setText(actionText + "  ›");
            act.setTextSize(13.5f);
            act.setTypeface(Typeface.DEFAULT_BOLD);
            act.setTextColor(blue);
            act.setPadding(dp(8), dp(4), dp(2), dp(4));
            act.setOnClickListener(v -> onAction.run());
            row.addView(act);
        }
        gridHost.addView(row);
    }

    private void addPortraitPhotoCard(LinearLayout parent, String title, String subtitle, long coverId, Runnable onClick) {
        FrameLayout card = new FrameLayout(activity);
        card.setBackground(round(0xffe2e8f0, 0, 0, 16));
        card.setClipToOutline(true);

        ImageView img = new ImageView(activity);
        img.setScaleType(ImageView.ScaleType.CENTER_CROP);
        card.addView(img, new FrameLayout.LayoutParams(-1, -1));
        registerThumbView(coverId, img);

        LinearLayout scrim = new LinearLayout(activity);
        scrim.setOrientation(LinearLayout.VERTICAL);
        scrim.setBackgroundColor(0x78000000);
        scrim.setPadding(dp(10), dp(6), dp(10), dp(8));
        TextView t = new TextView(activity);
        t.setText(title);
        t.setTextColor(Color.WHITE);
        t.setTextSize(13);
        t.setTypeface(Typeface.DEFAULT_BOLD);
        t.setSingleLine(true);
        t.setEllipsize(TextUtils.TruncateAt.END);
        TextView sub = new TextView(activity);
        sub.setText(subtitle);
        sub.setTextColor(0xffe2e8f0);
        sub.setTextSize(11);
        scrim.addView(t);
        scrim.addView(sub);
        card.addView(scrim, new FrameLayout.LayoutParams(-1, -2, Gravity.BOTTOM));

        card.setOnClickListener(v -> onClick.run());
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(dp(124), dp(164));
        lp.rightMargin = dp(8);
        parent.addView(card, lp);
    }

    private void addPersonCircleCard(LinearLayout parent, String name, long coverId, Runnable onClick) {
        LinearLayout card = new LinearLayout(activity);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setGravity(Gravity.CENTER_HORIZONTAL);
        card.setPadding(dp(2), dp(2), dp(2), dp(4));

        ImageView avatar = new ImageView(activity);
        avatar.setScaleType(ImageView.ScaleType.CENTER_CROP);
        avatar.setBackground(round(0xffcbd5e1, 0xff94a3b8, 1, 38));
        avatar.setClipToOutline(true);
        card.addView(avatar, new LinearLayout.LayoutParams(dp(76), dp(76)));
        registerThumbView(coverId, avatar);

        TextView txt = new TextView(activity);
        txt.setText(name);
        txt.setTextSize(13);
        txt.setTypeface(Typeface.DEFAULT_BOLD);
        txt.setTextColor(ink);
        txt.setGravity(Gravity.CENTER);
        txt.setSingleLine(true);
        txt.setEllipsize(TextUtils.TruncateAt.END);
        txt.setPadding(0, dp(7), 0, 0);
        card.addView(txt);

        card.setOnClickListener(v -> onClick.run());
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(dp(86), -2);
        lp.rightMargin = dp(10);
        parent.addView(card, lp);
    }

    private void addPlaceCard(LinearLayout parent, String name, int count, long coverId, Runnable onClick) {
        LinearLayout card = new LinearLayout(activity);
        card.setOrientation(LinearLayout.VERTICAL);
        card.setGravity(Gravity.CENTER_HORIZONTAL);
        card.setBackground(round(0xfff1f5f0, 0, 0, 16));
        card.setPadding(dp(8), dp(8), dp(8), dp(10));

        ImageView img = new ImageView(activity);
        img.setScaleType(ImageView.ScaleType.CENTER_CROP);
        img.setBackground(round(0xffcbd5e1, 0, 0, 12));
        img.setClipToOutline(true);
        card.addView(img, new LinearLayout.LayoutParams(dp(106), dp(96)));
        registerThumbView(coverId, img);

        TextView txt = new TextView(activity);
        txt.setText(name);
        txt.setTextSize(13);
        txt.setTypeface(Typeface.DEFAULT_BOLD);
        txt.setTextColor(ink);
        txt.setSingleLine(true);
        txt.setEllipsize(TextUtils.TruncateAt.END);
        txt.setPadding(0, dp(6), 0, 0);
        card.addView(txt);

        TextView sub = new TextView(activity);
        sub.setText(count + " mục");
        sub.setTextSize(11);
        sub.setTextColor(muted);
        card.addView(sub);

        card.setOnClickListener(v -> onClick.run());
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(dp(122), -2);
        lp.rightMargin = dp(8);
        parent.addView(card, lp);
    }

    private void addCollectionRow(
            int icon1, int start1, int end1, String title1, int count1, Runnable act1,
            int icon2, int start2, int end2, String title2, int count2, Runnable act2) {
        LinearLayout row = new LinearLayout(activity);
        row.setOrientation(LinearLayout.HORIZONTAL);
        addCollectionPill(row, icon1, start1, end1, title1, count1, act1, true);
        addCollectionPill(row, icon2, start2, end2, title2, count2, act2, false);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(-1, -2);
        lp.bottomMargin = dp(10);
        gridHost.addView(row, lp);
    }

    private void addCollectionPill(LinearLayout row, int drawableRes, int gradStart, int gradEnd, String title, int count, Runnable onClick, boolean left) {
        LinearLayout pill = new LinearLayout(activity);
        pill.setOrientation(LinearLayout.HORIZONTAL);
        pill.setGravity(Gravity.CENTER_VERTICAL);
        pill.setBackground(round(Color.WHITE, 0xffe2e8f0, 1, 16));
        pill.setElevation(0);
        pill.setPadding(dp(12), dp(12), dp(10), dp(12));

        FrameLayout ic = makeGradientIconBadge(drawableRes, gradStart, gradEnd, 40, 11, 21);
        LinearLayout.LayoutParams icLp = new LinearLayout.LayoutParams(dp(40), dp(40));
        icLp.rightMargin = dp(10);
        pill.addView(ic, icLp);

        LinearLayout col = new LinearLayout(activity);
        col.setOrientation(LinearLayout.VERTICAL);
        TextView t = new TextView(activity);
        t.setText(title);
        t.setTextSize(13.5f);
        t.setTypeface(Typeface.DEFAULT_BOLD);
        t.setTextColor(ink);
        t.setSingleLine(true);
        t.setEllipsize(TextUtils.TruncateAt.END);
        col.addView(t);

        TextView sub = new TextView(activity);
        sub.setText(count >= 0 ? String.format(Locale.forLanguageTag("vi-VN"), "%,d mục", count) : "Hôm nay");
        sub.setTextSize(11.5f);
        sub.setTextColor(muted);
        sub.setPadding(0, dp(2), 0, 0);
        col.addView(sub);

        pill.addView(col, new LinearLayout.LayoutParams(0, -2, 1));
        pill.setOnClickListener(v -> onClick.run());

        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, -2, 1);
        if (left) lp.rightMargin = dp(5);
        else lp.leftMargin = dp(5);
        row.addView(pill, lp);
    }

    private void loadAllAlbums() {
        final int seq = ++requestSeq;
        loadingPage = true;
        busyBar.setVisibility(View.VISIBLE);
        loadMoreBtn.setVisibility(View.GONE);
        apiExec.execute(() -> {
            try {
                JSONObject res = client.fetchAlbums(null);
                JSONArray arr = res.optJSONArray("albums");
                ui.post(() -> {
                    if (seq != requestSeq) return;
                    loadingPage = false;
                    busyBar.setVisibility(View.GONE);
                    renderAllAlbumsGrid(arr);
                });
            } catch (SecurityException sec) {
                ui.post(this::handleRevokedOrNarrowed);
            } catch (Exception ex) {
                ui.post(() -> {
                    if (seq != requestSeq) return;
                    loadingPage = false;
                    busyBar.setVisibility(View.GONE);
                    infoCountView.setText("Không tải được danh sách album: " + ex.getMessage());
                });
            }
        });
    }

    private void renderAllAlbumsGrid(JSONArray arr) {
        gridHost.removeAllViews();
        thumbViews.clear();
        int count = arr == null ? 0 : arr.length();
        infoCountView.setText(count == 0 ? "Không có album nào." : count + " album");
        if (count == 0) return;

        int cols = 2;
        LinearLayout row = null;
        for (int i = 0; i < count; i++) {
            JSONObject a = arr.optJSONObject(i);
            if (a == null) continue;
            if (i % cols == 0) {
                row = new LinearLayout(activity);
                row.setOrientation(LinearLayout.HORIZONTAL);
                gridHost.addView(row);
            }
            long id = a.optLong("id");
            String name = a.optString("name", "Album");
            int cnt = a.optInt("count", 0);
            long coverId = a.optLong("coverMediaId", -1);

            LinearLayout card = new LinearLayout(activity);
            card.setOrientation(LinearLayout.VERTICAL);
            card.setBackground(round(Color.WHITE, 0xffdfe5ec, 1, 14));
            card.setPadding(dp(8), dp(8), dp(8), dp(8));

            ImageView cover = new ImageView(activity);
            cover.setScaleType(ImageView.ScaleType.CENTER_CROP);
            cover.setBackground(round(0xffe2e8f0, 0, 0, 10));
            cover.setClipToOutline(true);
            card.addView(cover, new LinearLayout.LayoutParams(-1, dp(130)));
            registerThumbView(coverId, cover);

            TextView title = new TextView(activity);
            title.setText(name);
            title.setTextSize(14);
            title.setTypeface(Typeface.DEFAULT_BOLD);
            title.setTextColor(ink);
            title.setSingleLine(true);
            title.setEllipsize(TextUtils.TruncateAt.END);
            title.setPadding(dp(2), dp(6), dp(2), 0);
            card.addView(title);

            TextView sub = new TextView(activity);
            sub.setText(String.format(Locale.forLanguageTag("vi-VN"), "%,d mục", cnt));
            sub.setTextSize(12);
            sub.setTextColor(muted);
            sub.setPadding(dp(2), dp(1), dp(2), 0);
            card.addView(sub);

            card.setOnClickListener(v -> openDrillDown(name, "album", id, null, null, null));
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, -2, 1);
            lp.setMargins(dp(4), dp(4), dp(4), dp(6));
            row.addView(card, lp);
        }
        if (count % cols != 0 && row != null) {
            row.addView(new View(activity), new LinearLayout.LayoutParams(0, 1, 1));
        }
        applyPendingScrollRestore();
        ui.postDelayed(this::loadVisibleThumbnails, 100);
    }

    private void loadNextPage() {
        if (loadingPage) return;
        final int seq = ++requestSeq;
        loadingPage = true;
        busyBar.setVisibility(View.VISIBLE);
        updateInfoRowVisibility();
        final String filterToSend = drillTitle != null ? drillFilter : "all";
        final Long albId = drillTitle != null ? drillAlbumId : null;
        final Long pId = drillTitle != null ? drillPersonId : null;
        final String plName = drillTitle != null ? drillPlaceName : null;
        final String sQuery = drillTitle != null ? drillSearch : null;
        final String cDate = nextCursorDate;
        final Long cId = nextCursorId;

        apiExec.execute(() -> {
            try {
                JSONObject res = client.fetchItems(filterToSend, albId, sQuery, cDate, cId, 60, pId, plName);
                int total = res.optInt("totalCount", 0);
                boolean more = res.optBoolean("hasMore", false);
                String nDate = res.isNull("nextCursorDate") ? null : res.optString("nextCursorDate", null);
                Long nId = res.isNull("nextCursorId") ? null : res.optLong("nextCursorId");
                String fDate = res.isNull("firstCursorDate") ? null : res.optString("firstCursorDate", null);
                Long fId = res.isNull("firstCursorId") ? null : res.optLong("firstCursorId");
                JSONArray arr = res.optJSONArray("items");
                List<LibraryViewerActivity.Item> batch = new ArrayList<>();
                if (arr != null) {
                    for (int i = 0; i < arr.length(); i++) {
                        batch.add(new LibraryViewerActivity.Item(arr.getJSONObject(i)));
                    }
                }
                ui.post(() -> {
                    if (seq != requestSeq) return;
                    loadingPage = false;
                    busyBar.setVisibility(View.GONE);
                    totalCount = total;
                    hasMore = more;
                    nextCursorDate = nDate;
                    nextCursorId = nId;
                    int startIdx = items.size();
                    if (startIdx == 0 && fDate != null && fId != null) {
                        firstCursorDate = fDate;
                        firstCursorId = fId;
                    }
                    items.addAll(batch);
                    appendMediaTiles(batch, startIdx);
                    if (drillTitle != null) {
                        drillCountPill.setText(String.format(Locale.forLanguageTag("vi-VN"), "%,d mục", totalCount));
                        drillCountPill.setVisibility(View.VISIBLE);
                        mainCountPill.setVisibility(View.GONE);
                        infoCountView.setText(totalCount == 0 ? "Không có ảnh hoặc video nào." : "");
                    } else {
                        drillCountPill.setVisibility(View.GONE);
                        if (totalCount > 0) {
                            mainCountPill.setText(String.format(Locale.forLanguageTag("vi-VN"), "%,d mục", totalCount));
                            mainCountPill.setVisibility(View.VISIBLE);
                            infoCountView.setText("");
                        } else {
                            mainCountPill.setVisibility(View.GONE);
                            infoCountView.setText("Không có ảnh hoặc video nào.");
                        }
                    }
                    updateInfoRowVisibility();
                    if (startIdx == 0) applyPendingScrollRestore();
                    runLocalExistenceCheck(batch);
                });
            } catch (SecurityException sec) {
                ui.post(this::handleRevokedOrNarrowed);
            } catch (Exception ex) {
                ui.post(() -> {
                    if (seq != requestSeq) return;
                    loadingPage = false;
                    busyBar.setVisibility(View.GONE);
                    infoCountView.setText("Lỗi tải thư viện: " + ex.getMessage());
                    updateInfoRowVisibility();
                });
            }
        });
    }

    private void runLocalExistenceCheck(List<LibraryViewerActivity.Item> batch) {
        if (batch.isEmpty()) return;
        if (!DownloadWorker.hasFullMediaReadPermission(activity)) {
            localCheckCompleted = false;
            updateAllStatusBadges();
            return;
        }
        Map<String, Long> map = new HashMap<>();
        for (LibraryViewerActivity.Item it : batch) {
            if (localExistingHashes.contains(it.sha256) || DownloadWorker.completedDownloadHashes.contains(it.sha256)) {
                localCheckedHashes.add(it.sha256);
            } else if (!localCheckedHashes.contains(it.sha256)) {
                map.put(it.sha256, it.size);
            }
        }
        if (map.isEmpty()) {
            localCheckCompleted = true;
            updateAllStatusBadges();
            return;
        }
        final Set<String> checkedKeys = new HashSet<>(map.keySet());
        localCheckExec.execute(() -> {
            Set<String> found = DownloadWorker.findExistingHashesOnDevice(activity, map);
            localExistingHashes.addAll(found);
            localCheckedHashes.addAll(checkedKeys);
            localCheckCompleted = true;
            ui.post(this::updateAllStatusBadges);
        });
    }

    private String lastDateHeader = "";

    private void appendMediaTiles(List<LibraryViewerActivity.Item> batch, int startIdx) {
        if (startIdx == 0) {
            lastDateHeader = "";
            gridEntries.clear();
        } else if (!gridEntries.isEmpty() && gridEntries.get(gridEntries.size() - 1).type == TYPE_LOAD_MORE) {
            int rmIdx = gridEntries.size() - 1;
            gridEntries.remove(rmIdx);
            mediaAdapter.notifyItemRemoved(rmIdx);
        }
        int insertStart = gridEntries.size();
        SimpleDateFormat dayFmt = new SimpleDateFormat("d 'tháng' M, yyyy", Locale.forLanguageTag("vi-VN"));
        String today = dayFmt.format(new Date());

        for (int i = 0; i < batch.size(); i++) {
            LibraryViewerActivity.Item it = batch.get(i);
            int globalIdx = startIdx + i;
            String day = it.dateTakenMs > 0 ? dayFmt.format(new Date(it.dateTakenMs)) : "Không rõ ngày";
            if (day.equals(today)) day = "Hôm nay · " + day;

            if (!day.equals(lastDateHeader)) {
                lastDateHeader = day;
                gridEntries.add(new GridEntry(TYPE_DAY_HEADER, day, null, -1));
            }
            dayItemIds.computeIfAbsent(day, k -> new ArrayList<>()).add(it.id);
            gridEntries.add(new GridEntry(TYPE_MEDIA_TILE, day, it, globalIdx));
        }
        if (hasMore) {
            gridEntries.add(new GridEntry(TYPE_LOAD_MORE, null, null, -1));
        }
        if (startIdx == 0) {
            mediaAdapter.notifyDataSetChanged();
        } else {
            int added = gridEntries.size() - insertStart;
            if (added > 0) mediaAdapter.notifyItemRangeInserted(insertStart, added);
        }
    }

    private void requestRecyclerThumb(long mediaId, TileViewHolder holder) {
        Bitmap mem = LibraryCache.getMem(mediaId);
        if (mem != null && !mem.isRecycled()) {
            holder.img.setImageBitmap(mem);
            return;
        }
        holder.img.setImageDrawable(null);
        if (!thumbRequested.add(mediaId)) return;
        final int myGen = thumbGen;
        thumbExec.execute(() -> {
            try {
                // Skip LAN fetch if view changed or user already scrolled past this tile
                if (myGen != thumbGen || !activeTileHolders.containsKey(mediaId)) {
                    thumbRequested.remove(mediaId);
                    return;
                }
                Bitmap cached = LibraryCache.get(activity, mediaId);
                if (cached == null) {
                    if (myGen != thumbGen || !activeTileHolders.containsKey(mediaId)) {
                        thumbRequested.remove(mediaId);
                        return;
                    }
                    byte[] bytes = client.fetchThumb(mediaId);
                    cached = LibraryCache.put(activity, mediaId, bytes);
                }
                Bitmap finalBmp = cached;
                ui.post(() -> {
                    thumbRequested.remove(mediaId);
                    if (myGen != thumbGen || finalBmp == null) return;
                    TileViewHolder active = activeTileHolders.get(mediaId);
                    if (active != null && active.boundMediaId == mediaId) {
                        active.img.setImageBitmap(finalBmp);
                    }
                });
            } catch (SecurityException sec) {
                thumbRequested.remove(mediaId);
                ui.post(this::handleRevokedOrNarrowed);
            } catch (Exception ex) {
                android.util.Log.w("LocalVault", "Thumb " + mediaId + ": " + ex.getMessage());
                thumbRequested.remove(mediaId);
            }
        });
    }

    private final class DayHeaderViewHolder extends RecyclerView.ViewHolder {
        final TextView dayChk;
        final TextView dayTitle;
        String boundDayKey;

        DayHeaderViewHolder(LinearLayout row, TextView dayChk, TextView dayTitle) {
            super(row);
            this.dayChk = dayChk;
            this.dayTitle = dayTitle;
            row.setOnClickListener(v -> {
                if (boundDayKey != null) toggleSelectDay(boundDayKey);
            });
        }
    }

    private final class TileViewHolder extends RecyclerView.ViewHolder {
        final ImageView img;
        final TextView dur;
        final FrameLayout playCircle;
        final FrameLayout liveCircle;
        final TextView fav;
        final TextView pill;
        final TextView chk;
        long boundMediaId = -1;
        int boundItemIndex = -1;

        TileViewHolder(FrameLayout tile, ImageView img, TextView dur, FrameLayout playCircle, FrameLayout liveCircle,
                       TextView fav, TextView pill, TextView chk) {
            super(tile);
            this.img = img;
            this.dur = dur;
            this.playCircle = playCircle;
            this.liveCircle = liveCircle;
            this.fav = fav;
            this.pill = pill;
            this.chk = chk;
            tile.setOnClickListener(v -> {
                if (boundMediaId <= 0) return;
                if (!selectedIds.isEmpty()) toggleSelect(boundMediaId);
                else if (boundItemIndex >= 0 && boundItemIndex < items.size()) openViewer(boundItemIndex);
            });
            tile.setOnLongClickListener(v -> {
                if (boundMediaId > 0) toggleSelect(boundMediaId);
                return true;
            });
        }
    }

    private final class LoadMoreViewHolder extends RecyclerView.ViewHolder {
        LoadMoreViewHolder(Button btn) {
            super(btn);
            btn.setOnClickListener(v -> loadNextPage());
        }
    }

    private final class MediaGridAdapter extends RecyclerView.Adapter<RecyclerView.ViewHolder> {
        @Override
        public int getItemViewType(int position) {
            return gridEntries.get(position).type;
        }

        @Override
        public long getItemId(int position) {
            GridEntry e = gridEntries.get(position);
            if (e.type == TYPE_MEDIA_TILE && e.item != null) return e.item.id;
            if (e.type == TYPE_DAY_HEADER && e.dayKey != null) return -1000L - (e.dayKey.hashCode() & 0x7fffffffL);
            return -1L;
        }

        @Override
        public int getItemCount() {
            return gridEntries.size();
        }

        @Override
        public RecyclerView.ViewHolder onCreateViewHolder(ViewGroup parent, int viewType) {
            if (viewType == TYPE_DAY_HEADER) {
                LinearLayout dhRow = new LinearLayout(activity);
                dhRow.setOrientation(LinearLayout.HORIZONTAL);
                dhRow.setGravity(Gravity.CENTER_VERTICAL);
                dhRow.setPadding(dp(5), dp(12), dp(6), dp(6));
                dhRow.setLayoutParams(new RecyclerView.LayoutParams(-1, -2));

                TextView dayChk = new TextView(activity);
                dayChk.setGravity(Gravity.CENTER);
                dayChk.setText("✓");
                dayChk.setTextSize(12);
                dayChk.setTypeface(Typeface.DEFAULT_BOLD);
                dayChk.setTextColor(Color.WHITE);
                dayChk.setBackground(round(0xff6b7280, 0, 0, 11));
                LinearLayout.LayoutParams dcLp = new LinearLayout.LayoutParams(dp(22), dp(22));
                dcLp.rightMargin = dp(8);
                dhRow.addView(dayChk, dcLp);

                TextView dh = new TextView(activity);
                dh.setTextSize(14.5f);
                dh.setTypeface(Typeface.DEFAULT_BOLD);
                dh.setTextColor(ink);
                dhRow.addView(dh, new LinearLayout.LayoutParams(0, -2, 1));
                return new DayHeaderViewHolder(dhRow, dayChk, dh);
            }
            if (viewType == TYPE_LOAD_MORE) {
                Button btn = new Button(activity);
                btn.setText("Tải thêm…");
                btn.setAllCaps(false);
                btn.setTextColor(blue);
                btn.setBackground(round(Color.WHITE, 0xffdfe5ec, 1, 10));
                btn.setElevation(0);
                btn.setStateListAnimator(null);
                RecyclerView.LayoutParams lp = new RecyclerView.LayoutParams(-1, dp(42));
                lp.setMargins(dp(3), dp(10), dp(3), dp(14));
                btn.setLayoutParams(lp);
                return new LoadMoreViewHolder(btn);
            }

            FrameLayout tile = new FrameLayout(activity);
            tile.setBackground(round(0xffe2e8f0, 0, 0, tileCornerDp()));
            tile.setClipToOutline(true);
            RecyclerView.LayoutParams tLp = new RecyclerView.LayoutParams(-1, mediaTileHeight);
            int m = tileMarginPx();
            tLp.setMargins(m, m, m, m);
            tile.setLayoutParams(tLp);

            ImageView img = new ImageView(activity);
            img.setScaleType(ImageView.ScaleType.CENTER_CROP);
            tile.addView(img, new FrameLayout.LayoutParams(-1, -1));

            TextView dur = new TextView(activity);
            dur.setTextSize(10);
            dur.setTextColor(Color.WHITE);
            dur.setBackground(round(0xA6000000, 0, 0, 6));
            dur.setPadding(dp(5), dp(1), dp(5), dp(1));
            dur.setVisibility(View.GONE);
            FrameLayout.LayoutParams dLp = new FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.START);
            dLp.setMargins(dp(4), 0, 0, dp(4));
            tile.addView(dur, dLp);

            FrameLayout playCircle = new FrameLayout(activity);
            playCircle.setBackground(round(0x7A000000, 0, 0, 13));
            playCircle.setVisibility(View.GONE);
            ImageView playIc = new ImageView(activity);
            playIc.setImageResource(R.drawable.ic_badge_play);
            playCircle.addView(playIc, new FrameLayout.LayoutParams(dp(13), dp(13), Gravity.CENTER));
            FrameLayout.LayoutParams pcLp = new FrameLayout.LayoutParams(dp(26), dp(26), Gravity.TOP | Gravity.END);
            pcLp.setMargins(0, dp(5), dp(5), 0);
            tile.addView(playCircle, pcLp);

            FrameLayout liveCircle = new FrameLayout(activity);
            liveCircle.setBackground(round(0x7A000000, 0, 0, 14));
            liveCircle.setVisibility(View.GONE);
            ImageView liveIc = new ImageView(activity);
            liveIc.setImageResource(R.drawable.ic_exp_live);
            liveCircle.addView(liveIc, new FrameLayout.LayoutParams(dp(18), dp(18), Gravity.CENTER));
            FrameLayout.LayoutParams lcLp = new FrameLayout.LayoutParams(dp(28), dp(28), Gravity.TOP | Gravity.END);
            lcLp.setMargins(0, dp(5), dp(5), 0);
            tile.addView(liveCircle, lcLp);

            TextView fav = new TextView(activity);
            fav.setText("♥");
            fav.setTextSize(12);
            fav.setTextColor(0xfff43f5e);
            fav.setVisibility(View.GONE);
            FrameLayout.LayoutParams fLp = new FrameLayout.LayoutParams(-2, -2, Gravity.TOP | Gravity.START);
            fLp.setMargins(dp(5), dp(3), 0, 0);
            tile.addView(fav, fLp);

            TextView pill = new TextView(activity);
            pill.setTextSize(10);
            pill.setTextColor(ink);
            pill.setTypeface(Typeface.DEFAULT_BOLD);
            pill.setPadding(dp(7), dp(2), dp(7), dp(2));
            FrameLayout.LayoutParams pLp = new FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.END);
            pLp.setMargins(0, 0, dp(6), dp(6));
            tile.addView(pill, pLp);

            TextView chk = new TextView(activity);
            chk.setGravity(Gravity.CENTER);
            chk.setTextSize(11);
            chk.setTextColor(Color.WHITE);
            chk.setVisibility(View.GONE);
            FrameLayout.LayoutParams cLp = new FrameLayout.LayoutParams(dp(22), dp(22), Gravity.TOP | Gravity.END);
            cLp.setMargins(0, dp(4), dp(4), 0);
            tile.addView(chk, cLp);

            return new TileViewHolder(tile, img, dur, playCircle, liveCircle, fav, pill, chk);
        }

        @Override
        public void onBindViewHolder(RecyclerView.ViewHolder holder, int position, List<Object> payloads) {
            if (!payloads.isEmpty()) {
                GridEntry e = gridEntries.get(position);
                if (holder instanceof TileViewHolder tvh && e.item != null) {
                    if (payloads.contains(PAYLOAD_SELECTION)) bindTileSelection(tvh, e.item.id);
                    if (payloads.contains(PAYLOAD_STATUS)) applyStatusPill(tvh.pill, e.item);
                    return;
                }
                if (holder instanceof DayHeaderViewHolder dvh && e.dayKey != null) {
                    if (payloads.contains(PAYLOAD_SELECTION)) bindDaySelection(dvh, e.dayKey);
                    return;
                }
            }
            onBindViewHolder(holder, position);
        }

        @Override
        public void onBindViewHolder(RecyclerView.ViewHolder holder, int position) {
            GridEntry e = gridEntries.get(position);
            if (holder instanceof DayHeaderViewHolder dvh) {
                dvh.boundDayKey = e.dayKey;
                dvh.dayTitle.setText(e.dayKey);
                bindDaySelection(dvh, e.dayKey);
            } else if (holder instanceof TileViewHolder tvh && e.item != null) {
                LibraryViewerActivity.Item it = e.item;
                if (tvh.boundMediaId > 0 && tvh.boundMediaId != it.id) {
                    if (activeTileHolders.get(tvh.boundMediaId) == tvh) activeTileHolders.remove(tvh.boundMediaId);
                }
                tvh.boundMediaId = it.id;
                tvh.boundItemIndex = e.itemIndex;
                activeTileHolders.put(it.id, tvh);

                ViewGroup.LayoutParams curLp = tvh.itemView.getLayoutParams();
                if (curLp != null && curLp.height != mediaTileHeight) {
                    curLp.height = mediaTileHeight;
                    tvh.itemView.setLayoutParams(curLp);
                }
                boolean compactTile = gridSpanCount >= 4;
                int circleSz = compactTile ? dp(19) : dp(26);
                int circleMargin = compactTile ? dp(3) : dp(5);
                FrameLayout.LayoutParams pcCur = (FrameLayout.LayoutParams) tvh.playCircle.getLayoutParams();
                if (pcCur != null && pcCur.width != circleSz) {
                    pcCur.width = circleSz;
                    pcCur.height = circleSz;
                    pcCur.setMargins(0, circleMargin, circleMargin, 0);
                    tvh.playCircle.setLayoutParams(pcCur);
                    if (tvh.playCircle.getChildCount() > 0) {
                        View ic = tvh.playCircle.getChildAt(0);
                        int icSz = compactTile ? dp(9) : dp(13);
                        ic.setLayoutParams(new FrameLayout.LayoutParams(icSz, icSz, Gravity.CENTER));
                    }
                }
                FrameLayout.LayoutParams lcCur = (FrameLayout.LayoutParams) tvh.liveCircle.getLayoutParams();
                if (lcCur != null && lcCur.width != circleSz) {
                    lcCur.width = circleSz;
                    lcCur.height = circleSz;
                    lcCur.setMargins(0, circleMargin, circleMargin, 0);
                    tvh.liveCircle.setLayoutParams(lcCur);
                    if (tvh.liveCircle.getChildCount() > 0) {
                        View ic = tvh.liveCircle.getChildAt(0);
                        int icSz = compactTile ? dp(11) : dp(15);
                        ic.setLayoutParams(new FrameLayout.LayoutParams(icSz, icSz, Gravity.CENTER));
                    }
                }
                tvh.dur.setTextSize(compactTile ? 8.5f : 10f);
                tvh.dur.setPadding(compactTile ? dp(4) : dp(6), dp(1), compactTile ? dp(4) : dp(6), dp(1));
                FrameLayout.LayoutParams durLp = (FrameLayout.LayoutParams) tvh.dur.getLayoutParams();
                if (durLp != null) {
                    int dm = compactTile ? dp(3) : dp(6);
                    if (durLp.leftMargin != dm || durLp.bottomMargin != dm) {
                        durLp.setMargins(dm, 0, 0, dm);
                        tvh.dur.setLayoutParams(durLp);
                    }
                }
                FrameLayout.LayoutParams pillLp = (FrameLayout.LayoutParams) tvh.pill.getLayoutParams();
                if (pillLp != null) {
                    int pm = compactTile ? dp(3) : dp(6);
                    if (pillLp.rightMargin != pm || pillLp.bottomMargin != pm) {
                        pillLp.setMargins(0, 0, pm, pm);
                        tvh.pill.setLayoutParams(pillLp);
                    }
                }

                if (it.mediaType == 1) {
                    tvh.dur.setText("▶ " + formatDuration(it.durationMs));
                    tvh.dur.setVisibility(View.VISIBLE);
                    tvh.playCircle.setVisibility(View.VISIBLE);
                    tvh.liveCircle.setVisibility(View.GONE);
                } else if (it.mediaType == 2) {
                    tvh.dur.setVisibility(View.GONE);
                    tvh.playCircle.setVisibility(View.GONE);
                    tvh.liveCircle.setVisibility(View.VISIBLE);
                } else {
                    tvh.dur.setVisibility(View.GONE);
                    tvh.playCircle.setVisibility(View.GONE);
                    tvh.liveCircle.setVisibility(View.GONE);
                }
                tvh.fav.setVisibility(it.isFavorite ? View.VISIBLE : View.GONE);

                tvh.pill.setTag(null);
                applyStatusPill(tvh.pill, it);
                bindTileSelection(tvh, it.id);
                requestRecyclerThumb(it.id, tvh);
            }
        }

        @Override
        public void onViewRecycled(RecyclerView.ViewHolder holder) {
            if (holder instanceof TileViewHolder tvh) {
                if (tvh.boundMediaId > 0 && activeTileHolders.get(tvh.boundMediaId) == tvh) {
                    activeTileHolders.remove(tvh.boundMediaId);
                }
                tvh.boundMediaId = -1;
                tvh.boundItemIndex = -1;
                tvh.img.setImageDrawable(null);
            }
            super.onViewRecycled(holder);
        }

        private void bindTileSelection(TileViewHolder tvh, long id) {
            boolean selecting = !selectedIds.isEmpty();
            boolean sel = selectedIds.contains(id);
            String tag = selecting + "|" + sel;
            if (tag.equals(tvh.chk.getTag())) return;
            tvh.chk.setTag(tag);
            tvh.chk.setVisibility(selecting ? View.VISIBLE : View.GONE);
            tvh.chk.setText(sel ? "✓" : "");
            tvh.chk.setBackground(round(sel ? blue : 0x88000000, Color.WHITE, 1, 11));
        }

        private void bindDaySelection(DayHeaderViewHolder dvh, String dayKey) {
            List<Long> ids = dayItemIds.get(dayKey);
            boolean allSel = ids != null && !ids.isEmpty();
            if (allSel) {
                for (Long id : ids) {
                    if (!selectedIds.contains(id)) { allSel = false; break; }
                }
            }
            Boolean prev = (Boolean) dvh.dayChk.getTag();
            if (prev != null && prev == allSel) return;
            dvh.dayChk.setTag(allSel);
            dvh.dayChk.setBackground(round(allSel ? blue : 0xff6b7280, 0, 0, 11));
        }
    }

    private void loadVisibleThumbnails() {
        if (thumbViews.isEmpty()) return;
        Rect visible = new Rect();
        boolean hasViewport = scrollView.getGlobalVisibleRect(visible) && visible.height() > 0;
        if (hasViewport) {
            int margin = dp(420);
            visible.top -= margin;
            visible.bottom += margin;
        }

        int eagerBudget = 24;
        int checked = 0;
        for (Map.Entry<Long, List<ImageView>> entry : thumbViews.entrySet()) {
            long mediaId = entry.getKey();
            List<ImageView> views = entry.getValue();
            boolean anyNeedsImage = false;
            boolean anyVisible = false;
            for (ImageView iv : views) {
                if (iv.getDrawable() == null) {
                    anyNeedsImage = true;
                    if (hasViewport) {
                        Rect r = new Rect();
                        if (iv.getGlobalVisibleRect(r) && Rect.intersects(visible, r)) {
                            anyVisible = true;
                        }
                    }
                }
            }
            if (!anyNeedsImage) continue;
            checked++;
            if (hasViewport && !anyVisible && checked > eagerBudget) continue;
            if (!hasViewport && checked > eagerBudget) break;
            if (!thumbRequested.add(mediaId)) continue;
            final int thumbSeq = requestSeq;

            thumbExec.execute(() -> {
                try {
                    Bitmap cached = LibraryCache.get(activity, mediaId);
                    if (cached == null) {
                        byte[] bytes = client.fetchThumb(mediaId);
                        cached = LibraryCache.put(activity, mediaId, bytes);
                    }
                    Bitmap finalBmp = cached;
                    if (finalBmp != null) {
                        ui.post(() -> {
                            thumbRequested.remove(mediaId);
                            if (thumbSeq != requestSeq) return;
                            List<ImageView> targets = thumbViews.get(mediaId);
                            if (targets != null) {
                                for (ImageView iv : targets) iv.setImageBitmap(finalBmp);
                            }
                        });
                    } else {
                        thumbRequested.remove(mediaId);
                    }
                } catch (SecurityException sec) {
                    thumbRequested.remove(mediaId);
                    ui.post(this::handleRevokedOrNarrowed);
                } catch (Exception ex) {
                    android.util.Log.w("LocalVault", "Thumb " + mediaId + ": " + ex.getMessage());
                    thumbRequested.remove(mediaId);
                }
            });
        }
    }

    private void handleRevokedOrNarrowed() {
        LibraryCache.clear(activity);
        thumbRequested.clear();
        thumbExec.getQueue().clear();
        items.clear();
        gridEntries.clear();
        activeTileHolders.clear();
        if (mediaAdapter != null) mediaAdapter.notifyDataSetChanged();
        gridHost.removeAllViews();
        clearSelection();
        SyncService.dirty = true;
        activity.start();
        refreshState();
    }

    private String statusFor(LibraryViewerActivity.Item it) {
        if (DownloadWorker.activeDownloadHashes.contains(it.sha256)) return "Đang tải";
        if (DownloadWorker.failedDownloadHashes.contains(it.sha256)) return "Lỗi";
        if (DownloadWorker.completedDownloadHashes.contains(it.sha256) || localExistingHashes.contains(it.sha256))
            return "Đã có trên điện thoại";
        if (!DownloadWorker.hasFullMediaReadPermission(activity) || !localCheckedHashes.contains(it.sha256))
            return "Chưa kiểm tra";
        return "Chỉ có trên PC";
    }

    private void setPillWithIcon(TextView pill, int drawableRes, String text, int bgColor, int textColor) {
        boolean iconOnly = drawableRes != 0 && (text == null || text.isEmpty());
        pill.setText(text == null ? "" : text);
        pill.setTextColor(textColor);
        pill.setIncludeFontPadding(false);
        pill.setBackground(round(bgColor, 0, 0, iconOnly ? 9 : 13));
        pill.setGravity(Gravity.CENTER);
        if (iconOnly) {
            pill.setPadding(dp(4), dp(3), dp(4), dp(3));
            pill.setMinWidth(0);
            pill.setMinHeight(0);
        } else {
            pill.setPadding(dp(7), dp(2), dp(8), dp(2));
        }
        if (drawableRes != 0) {
            android.graphics.drawable.Drawable d = activity.getDrawable(drawableRes);
            if (d != null) {
                d = d.mutate();
                d.setTint(textColor);
                int sz = iconOnly ? dp(10) : dp(12);
                d.setBounds(0, 0, sz, sz);
                pill.setCompoundDrawables(d, null, null, null);
                pill.setCompoundDrawablePadding(iconOnly ? 0 : dp(4));
                return;
            }
        }
        pill.setCompoundDrawables(null, null, null, null);
        pill.setCompoundDrawablePadding(0);
    }

    private void applyStatusPill(TextView pill, LibraryViewerActivity.Item it) {
        String st = statusFor(it);
        boolean compact = gridSpanCount >= 4;
        String tagKey = st + (compact ? ":c" : ":n");
        if (tagKey.equals(pill.getTag())) return;
        pill.setTag(tagKey);
        if (compact) {
            pill.setPadding(dp(4), dp(2), dp(4), dp(2));
            pill.setTextSize(9f);
        } else {
            pill.setPadding(dp(7), dp(2), dp(7), dp(2));
            pill.setTextSize(10f);
        }
        switch (st) {
            case "Đã có trên điện thoại" ->
                setPillWithIcon(pill, R.drawable.ic_badge_cloud, compact ? "" : "Đã có", 0xD916A34A, Color.WHITE);
            case "Đang tải" ->
                setPillWithIcon(pill, 0, compact ? "↓" : "↓ Đang tải", 0xE02563EB, Color.WHITE);
            case "Lỗi" ->
                setPillWithIcon(pill, 0, compact ? "!" : "! Lỗi", 0xE0DC2626, Color.WHITE);
            case "Chưa kiểm tra" ->
                setPillWithIcon(pill, 0, compact ? "?" : "? Chưa KT", 0xCC475569, Color.WHITE);
            default ->
                setPillWithIcon(pill, R.drawable.lv_pc, compact ? "" : "PC", 0xB80F172A, Color.WHITE);
        }
    }

    private void updateAllStatusBadges() {
        if (mediaAdapter != null && !gridEntries.isEmpty() && isShowingMediaGrid()) {
            int first = gridLayoutManager != null ? Math.max(0, gridLayoutManager.findFirstVisibleItemPosition() - 3) : 0;
            int last = gridLayoutManager != null ? Math.min(gridEntries.size() - 1, gridLayoutManager.findLastVisibleItemPosition() + 3) : gridEntries.size() - 1;
            if (last >= first) {
                mediaAdapter.notifyItemRangeChanged(first, last - first + 1, PAYLOAD_STATUS);
            }
        }
    }

    private void toggleSelect(long id) {
        if (selectedIds.contains(id)) selectedIds.remove(id);
        else selectedIds.add(id);
        refreshSelectionUi();
    }

    private void toggleSelectDay(String dayKey) {
        List<Long> ids = dayItemIds.get(dayKey);
        if (ids == null || ids.isEmpty()) return;
        boolean allSelected = true;
        for (Long id : ids) {
            if (!selectedIds.contains(id)) {
                allSelected = false;
                break;
            }
        }
        if (allSelected) {
            selectedIds.removeAll(ids);
        } else {
            selectedIds.addAll(ids);
        }
        refreshSelectionUi();
    }

    private void clearSelection() {
        selectedIds.clear();
        refreshSelectionUi();
    }

    private void refreshSelectionUi() {
        boolean selecting = !selectedIds.isEmpty();
        selectionBar.setVisibility(selecting ? View.VISIBLE : View.GONE);
        selectCountView.setText("Đã chọn " + selectedIds.size() + " mục");
        if (mediaAdapter != null && !gridEntries.isEmpty()) {
            mediaAdapter.notifyItemRangeChanged(0, gridEntries.size(), PAYLOAD_SELECTION);
        }
    }

    private void openViewer(int idx) {
        LibraryViewerActivity.handoffItems = new ArrayList<>(items);
        LibraryViewerActivity.handoffLocalHashes = new HashSet<>(localExistingHashes);
        LibraryViewerActivity.handoffLocalChecked = localCheckCompleted;
        LibraryViewerActivity.handoffPermVersion = lastPermVersion;
        Intent intent = new Intent(activity, LibraryViewerActivity.class);
        intent.putExtra("index", idx);
        activity.startActivity(intent);
    }

    private void confirmBatchDownload() {
        if (selectedIds.isEmpty()) return;
        List<LibraryViewerActivity.Item> chosen = new ArrayList<>();
        for (LibraryViewerActivity.Item it : items) {
            if (selectedIds.contains(it.id)) chosen.add(it);
        }
        if (chosen.isEmpty()) return;

        int alreadyCount = 0;
        int toDownloadCount = 0;
        long bytesToDownload = 0;
        List<Long> idsToRequest = new ArrayList<>();
        Set<String> alreadyHashes = new HashSet<>();

        for (LibraryViewerActivity.Item it : chosen) {
            boolean exists = DownloadWorker.completedDownloadHashes.contains(it.sha256)
                || localExistingHashes.contains(it.sha256);
            if (exists) {
                alreadyCount++;
                alreadyHashes.add(it.sha256);
            } else {
                toDownloadCount++;
                bytesToDownload += it.size;
                idsToRequest.add(it.id);
            }
        }

        if (toDownloadCount == 0) {
            long alreadyBytes = 0;
            for (LibraryViewerActivity.Item it : chosen) alreadyBytes += it.size;
            LibraryViewerActivity.showDownloadSummaryDialog(activity, true, 0, alreadyCount, alreadyBytes, null);
            return;
        }

        final int finalDownloadCount = toDownloadCount;
        LibraryViewerActivity.showDownloadSummaryDialog(
            activity,
            false,
            toDownloadCount,
            alreadyCount,
            bytesToDownload,
            () -> {
                seenCompletedAt = DownloadWorker.lastDownloadCompletedAt;
                doneBanner.setVisibility(View.GONE);
                apiExec.execute(() -> {
                    try {
                        client.requestDownload(idsToRequest, alreadyHashes);
                        for (LibraryViewerActivity.Item it : chosen) {
                            if (idsToRequest.contains(it.id)) {
                                DownloadWorker.activeDownloadHashes.add(it.sha256);
                                DownloadWorker.failedDownloadHashes.remove(it.sha256);
                            }
                        }
                        SyncService.dirty = true;
                        ui.post(() -> {
                            clearSelection();
                            activity.start();
                            updateAllStatusBadges();
                            Toast.makeText(activity, "Đã xếp " + finalDownloadCount + " mục vào hàng đợi tải về album LocalVault", Toast.LENGTH_SHORT).show();
                        });
                    } catch (SecurityException sec) {
                        ui.post(this::handleRevokedOrNarrowed);
                    } catch (Exception ex) {
                        ui.post(() -> Toast.makeText(activity, "Không thể tạo tác vụ tải: " + ex.getMessage(), Toast.LENGTH_LONG).show());
                    }
                });
            });
    }

    private void openLocalVaultAlbum() {
        seenCompletedAt = DownloadWorker.lastDownloadCompletedAt;
        doneBanner.setVisibility(View.GONE);
        try {
            Intent intent = new Intent(Intent.ACTION_VIEW);
            intent.setDataAndType(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, "image/*");
            activity.startActivity(intent);
        } catch (Exception e) {
            try {
                Intent fallback = new Intent(Intent.ACTION_MAIN);
                fallback.addCategory(Intent.CATEGORY_APP_GALLERY);
                activity.startActivity(fallback);
            } catch (Exception ignored) {
                Toast.makeText(activity, "Mở ứng dụng Thư viện → Album LocalVault", Toast.LENGTH_SHORT).show();
            }
        }
    }

    private static String formatDuration(long ms) {
        long sec = Math.max(0, ms / 1000);
        long m = sec / 60;
        long s = sec % 60;
        return String.format(Locale.ROOT, "%d:%02d", m, s);
    }

    void destroy() {
        ui.removeCallbacks(thumbLoadRunnable);
        apiExec.shutdownNow();
        thumbExec.shutdownNow();
        localCheckExec.shutdownNow();
    }
}
