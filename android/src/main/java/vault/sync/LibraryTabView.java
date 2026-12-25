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
import org.json.*;

import java.text.SimpleDateFormat;
import java.util.*;
import java.util.concurrent.*;

final class LibraryTabView {
    private final MainActivity activity;
    private final SharedPreferences prefs;
    private final LibraryClient client;
    private final FrameLayout overlayHost;
    private final ScrollView scrollView;
    private final LinearLayout root;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private final ExecutorService apiExec = Executors.newSingleThreadExecutor();
    private final ExecutorService thumbExec = Executors.newFixedThreadPool(4);
    private final ExecutorService localCheckExec = Executors.newSingleThreadExecutor();

    private TextView pcNameView, mainCountPill, connBadge, infoCountView, selectCountView, doneBannerText;
    private LinearLayout titleCol, infoRow, guidanceCard, contentContainer, drillHeaderRow, selectionBar, doneBanner, gridHost, offlineJobCard;
    private TextView guidanceTitle, guidanceBody, drillHeaderTitle, drillCountPill, offlineJobText;
    private Button topBackBtn, guidanceAction, loadMoreBtn;
    private View topHeaderSpacer;
    private ProgressBar busyBar;

    // Floating Google Photos-style bottom pill menu: (←) [ Thư viện | Khám phá ] (🔍)
    private LinearLayout floatingBar;
    private Button floatingBackBtn, pillLibraryBtn, pillExploreBtn, floatingSearchBtn;

    private final List<LibraryViewerActivity.Item> items = new ArrayList<>();
    private final Map<Long, List<ImageView>> thumbViews = new LinkedHashMap<>();
    private final Map<Long, View> tileViews = new LinkedHashMap<>();
    private final Map<String, List<Long>> dayItemIds = new LinkedHashMap<>();
    private final Map<String, TextView> dayCheckMarks = new LinkedHashMap<>();
    private final Map<Long, TextView> statusPills = new LinkedHashMap<>();
    private final Map<Long, TextView> checkMarks = new LinkedHashMap<>();
    private final Set<Long> thumbRequested = ConcurrentHashMap.newKeySet();
    private final Set<Long> selectedIds = new LinkedHashSet<>();
    private final Set<Long> dragToggledIds = new HashSet<>();
    private boolean dragSelectActive = false;
    private float dragStartX, dragStartY;
    private final Set<String> localExistingHashes = ConcurrentHashMap.newKeySet();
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
    private boolean hasMore = false;
    private int totalCount = 0;
    private boolean loadingPage = false;
    private int lastPermVersion = -1;
    private boolean lastBrowseEnabled = false;
    private boolean lastOnline = false;
    private long seenCompletedAt = 0;
    private int savedLibraryScrollY = 0;
    private int savedExploreScrollY = 0;
    private int savedAllAlbumsScrollY = 0;
    private int pendingRestoreScrollY = -1;
    private int requestSeq = 0;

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
        root.addView(header);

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
        root.addView(doneBanner, dbLp);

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
        root.addView(offlineJobCard, ojLp);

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
        root.addView(guidanceCard, new LinearLayout.LayoutParams(-1, -2));

        // Main browse content container
        contentContainer = new LinearLayout(activity);
        contentContainer.setOrientation(LinearLayout.VERTICAL);
        contentContainer.setVisibility(View.GONE);
        root.addView(contentContainer, new LinearLayout.LayoutParams(-1, -2));

        // Drill-down page title (Image 5 style: Video  [26 mục])
        drillHeaderRow = new LinearLayout(activity);
        drillHeaderRow.setOrientation(LinearLayout.HORIZONTAL);
        drillHeaderRow.setGravity(Gravity.CENTER_VERTICAL);
        drillHeaderRow.setPadding(dp(2), dp(6), dp(2), dp(4));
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

        // Info count & busy bar (hidden when empty to avoid blank gaps)
        infoRow = new LinearLayout(activity);
        infoRow.setOrientation(LinearLayout.HORIZONTAL);
        infoRow.setGravity(Gravity.CENTER_VERTICAL);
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

        // Main content host (media grid or Explore cards)
        gridHost = new LinearLayout(activity);
        gridHost.setOrientation(LinearLayout.VERTICAL);
        gridHost.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> {
            if (!thumbViews.isEmpty()) ui.post(this::loadVisibleThumbnails);
        });
        contentContainer.addView(gridHost, new LinearLayout.LayoutParams(-1, -2));

        // Load more button
        loadMoreBtn = new Button(activity);
        loadMoreBtn.setText("Tải thêm…");
        loadMoreBtn.setAllCaps(false);
        loadMoreBtn.setTextColor(blue);
        loadMoreBtn.setBackground(round(Color.WHITE, 0xffdfe5ec, 1, 10));
        loadMoreBtn.setElevation(0);
        loadMoreBtn.setStateListAnimator(null);
        loadMoreBtn.setVisibility(View.GONE);
        loadMoreBtn.setOnClickListener(v -> loadNextPage());
        LinearLayout.LayoutParams lmLp = new LinearLayout.LayoutParams(-1, dp(42));
        lmLp.topMargin = dp(10);
        lmLp.bottomMargin = dp(14);
        contentContainer.addView(loadMoreBtn, lmLp);

        // Viewport-aware thumbnail loading & infinite scroll
        scrollView.setOnScrollChangeListener((v, sx, sy, osx, osy) -> {
            if (pendingRestoreScrollY < 0) {
                if (subTab == 0 && drillTitle == null && !showingAllAlbums) savedLibraryScrollY = sy;
                else if (subTab == 1 && drillTitle == null && !showingAllAlbums) savedExploreScrollY = sy;
                else if (showingAllAlbums) savedAllAlbumsScrollY = sy;
            }
            loadVisibleThumbnails();
            if (hasMore && !loadingPage && gridHost.getHeight() > 0 && isShowingMediaGrid()) {
                int bottomDist = gridHost.getBottom() - (sy + scrollView.getHeight());
                if (bottomDist < dp(450)) {
                    loadNextPage();
                }
            }
        });

        // Build Google Photos-style floating pill menu: [ Thư viện | Khám phá ]  (🔍)
        buildFloatingPillMenu();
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
        int sy = scrollView.getScrollY();
        if (subTab == 0 && drillTitle == null && !showingAllAlbums) savedLibraryScrollY = sy;
        else if (subTab == 1 && drillTitle == null && !showingAllAlbums) savedExploreScrollY = sy;
        else if (showingAllAlbums) savedAllAlbumsScrollY = sy;
    }

    private void applyPendingScrollRestore() {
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
        pendingRestoreScrollY = nextTab == 0 ? savedLibraryScrollY : savedExploreScrollY;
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
        pendingRestoreScrollY = subTab == 1 ? savedExploreScrollY : savedLibraryScrollY;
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
        if (subTab == 0 && drillTitle == null && savedLibraryScrollY > 0) {
            scrollView.post(() -> {
                scrollView.scrollTo(0, savedLibraryScrollY);
                loadVisibleThumbnails();
            });
        } else {
            ui.postDelayed(this::loadVisibleThumbnails, 80);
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

        if (permChanged || justCameOnline || (gridHost.getChildCount() == 0 && !loadingPage)) {
            reload(false);
        }
    }

    private void setBadge(String text, int bg, int fg) {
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
        thumbRequested.clear();
        items.clear();
        thumbViews.clear();
        tileViews.clear();
        dayItemIds.clear();
        dayCheckMarks.clear();
        statusPills.clear();
        checkMarks.clear();
        gridHost.removeAllViews();
        nextCursorDate = null;
        nextCursorId = null;
        hasMore = false;
        totalCount = 0;
        drillCountPill.setVisibility(View.GONE);
        if (subTab != 0 || drillTitle != null || showingAllAlbums) {
            mainCountPill.setVisibility(View.GONE);
        }
        if (pendingRestoreScrollY <= 0) {
            scrollView.scrollTo(0, 0);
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
        }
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
                    items.addAll(batch);
                    appendMediaTiles(batch, startIdx);
                    loadMoreBtn.setVisibility(hasMore ? View.VISIBLE : View.GONE);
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
                    ui.postDelayed(this::loadVisibleThumbnails, 80);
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
            if (!localExistingHashes.contains(it.sha256) && !DownloadWorker.completedDownloadHashes.contains(it.sha256)) {
                map.put(it.sha256, it.size);
            }
        }
        if (map.isEmpty()) {
            localCheckCompleted = true;
            updateAllStatusBadges();
            return;
        }
        localCheckExec.execute(() -> {
            Set<String> found = DownloadWorker.findExistingHashesOnDevice(activity, map);
            localExistingHashes.addAll(found);
            localCheckCompleted = true;
            ui.post(this::updateAllStatusBadges);
        });
    }

    private String lastDateHeader = "";
    private LinearLayout currentGridRow = null;
    private int currentRowCount = 0;

    private void appendMediaTiles(List<LibraryViewerActivity.Item> batch, int startIdx) {
        if (startIdx == 0) {
            lastDateHeader = "";
            currentGridRow = null;
            currentRowCount = 0;
        }
        int cols = 3;
        int tileHeight = Math.max(dp(106), (activity.getResources().getDisplayMetrics().widthPixels - dp(42)) / cols);
        SimpleDateFormat dayFmt = new SimpleDateFormat("d 'tháng' M, yyyy", Locale.forLanguageTag("vi-VN"));
        String today = dayFmt.format(new Date());

        for (int i = 0; i < batch.size(); i++) {
            LibraryViewerActivity.Item it = batch.get(i);
            int globalIdx = startIdx + i;
            String day = it.dateTakenMs > 0 ? dayFmt.format(new Date(it.dateTakenMs)) : "Không rõ ngày";
            if (day.equals(today)) day = "Hôm nay · " + day;

            if (!day.equals(lastDateHeader)) {
                padCurrentRow(cols);
                lastDateHeader = day;
                final String dayKey = day;
                LinearLayout dhRow = new LinearLayout(activity);
                dhRow.setOrientation(LinearLayout.HORIZONTAL);
                dhRow.setGravity(Gravity.CENTER_VERTICAL);
                dhRow.setPadding(dp(2), dp(12), dp(4), dp(6));

                TextView dayChk = new TextView(activity);
                dayChk.setGravity(Gravity.CENTER);
                dayChk.setText("✓");
                dayChk.setTextSize(12);
                dayChk.setTypeface(Typeface.DEFAULT_BOLD);
                dayChk.setTextColor(Color.WHITE);
                dayChk.setBackground(round(0xff6b7280, 0, 0, 11));
                dayChk.setVisibility(View.VISIBLE);
                LinearLayout.LayoutParams dcLp = new LinearLayout.LayoutParams(dp(22), dp(22));
                dcLp.rightMargin = dp(8);
                dhRow.addView(dayChk, dcLp);
                dayCheckMarks.put(dayKey, dayChk);

                TextView dh = new TextView(activity);
                dh.setText(day);
                dh.setTextSize(14.5f);
                dh.setTypeface(Typeface.DEFAULT_BOLD);
                dh.setTextColor(ink);
                dhRow.addView(dh, new LinearLayout.LayoutParams(0, -2, 1));

                dhRow.setOnClickListener(v -> toggleSelectDay(dayKey));
                gridHost.addView(dhRow);
                currentGridRow = null;
                currentRowCount = 0;
            }
            dayItemIds.computeIfAbsent(day, k -> new ArrayList<>()).add(it.id);

            if (currentGridRow == null || currentRowCount >= cols) {
                currentGridRow = new LinearLayout(activity);
                currentGridRow.setOrientation(LinearLayout.HORIZONTAL);
                gridHost.addView(currentGridRow);
                currentRowCount = 0;
            }

            FrameLayout tile = new FrameLayout(activity);
            tile.setBackground(round(0xffe2e8f0, 0, 0, 12));
            tile.setClipToOutline(true);

            ImageView img = new ImageView(activity);
            img.setScaleType(ImageView.ScaleType.CENTER_CROP);
            tile.addView(img, new FrameLayout.LayoutParams(-1, -1));
            registerThumbView(it.id, img);

            if (it.mediaType == 1) {
                TextView dur = new TextView(activity);
                dur.setText("▶ " + formatDuration(it.durationMs));
                dur.setTextSize(10);
                dur.setTextColor(Color.WHITE);
                dur.setBackground(round(0xA6000000, 0, 0, 6));
                dur.setPadding(dp(5), dp(1), dp(5), dp(1));
                FrameLayout.LayoutParams dLp = new FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.START);
                dLp.setMargins(dp(4), 0, 0, dp(4));
                tile.addView(dur, dLp);

                FrameLayout playCircle = new FrameLayout(activity);
                playCircle.setBackground(round(0x7A000000, 0, 0, 13));
                ImageView playIc = new ImageView(activity);
                playIc.setImageResource(R.drawable.ic_badge_play);
                playCircle.addView(playIc, new FrameLayout.LayoutParams(dp(13), dp(13), Gravity.CENTER));
                FrameLayout.LayoutParams pcLp = new FrameLayout.LayoutParams(dp(26), dp(26), Gravity.TOP | Gravity.END);
                pcLp.setMargins(0, dp(5), dp(5), 0);
                tile.addView(playCircle, pcLp);
            } else if (it.mediaType == 2) {
                FrameLayout liveCircle = new FrameLayout(activity);
                liveCircle.setBackground(round(0x7A000000, 0, 0, 14));
                ImageView liveIc = new ImageView(activity);
                liveIc.setImageResource(R.drawable.ic_exp_live);
                liveCircle.addView(liveIc, new FrameLayout.LayoutParams(dp(18), dp(18), Gravity.CENTER));
                FrameLayout.LayoutParams lcLp = new FrameLayout.LayoutParams(dp(28), dp(28), Gravity.TOP | Gravity.END);
                lcLp.setMargins(0, dp(5), dp(5), 0);
                tile.addView(liveCircle, lcLp);
            }

            if (it.isFavorite) {
                TextView fav = new TextView(activity);
                fav.setText("♥");
                fav.setTextSize(12);
                fav.setTextColor(0xfff43f5e);
                FrameLayout.LayoutParams fLp = new FrameLayout.LayoutParams(-2, -2, Gravity.TOP | Gravity.START);
                fLp.setMargins(dp(5), dp(3), 0, 0);
                tile.addView(fav, fLp);
            }

            TextView pill = new TextView(activity);
            pill.setTextSize(10);
            pill.setTextColor(ink);
            pill.setTypeface(Typeface.DEFAULT_BOLD);
            pill.setPadding(dp(7), dp(2), dp(7), dp(2));
            FrameLayout.LayoutParams pLp = new FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.END);
            pLp.setMargins(0, 0, dp(6), dp(6));
            tile.addView(pill, pLp);
            statusPills.put(it.id, pill);
            applyStatusPill(pill, it);

            TextView chk = new TextView(activity);
            chk.setGravity(Gravity.CENTER);
            chk.setTextSize(11);
            chk.setTextColor(Color.WHITE);
            chk.setVisibility(View.GONE);
            FrameLayout.LayoutParams cLp = new FrameLayout.LayoutParams(dp(22), dp(22), Gravity.TOP | Gravity.END);
            cLp.setMargins(0, dp(4), dp(4), 0);
            tile.addView(chk, cLp);
            checkMarks.put(it.id, chk);

            tileViews.put(it.id, tile);
            tile.setOnClickListener(v -> {
                if (!selectedIds.isEmpty()) toggleSelect(it.id);
                else openViewer(globalIdx);
            });
            tile.setOnLongClickListener(v -> {
                toggleSelect(it.id);
                return true;
            });
            tile.setOnTouchListener((v, ev) -> handleTileDragSelect(v, ev, it.id));

            LinearLayout.LayoutParams tLp = new LinearLayout.LayoutParams(0, tileHeight, 1);
            tLp.setMargins(dp(3), dp(3), dp(3), dp(3));
            currentGridRow.addView(tile, tLp);
            currentRowCount++;
        }
        padCurrentRow(cols);
    }

    private void padCurrentRow(int cols) {
        if (currentGridRow != null && currentRowCount > 0 && currentRowCount < cols) {
            for (int k = currentRowCount; k < cols; k++) {
                currentGridRow.addView(new View(activity), new LinearLayout.LayoutParams(0, 1, 1));
            }
            currentRowCount = cols;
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
        items.clear();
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
        if (!DownloadWorker.hasFullMediaReadPermission(activity) || !localCheckCompleted)
            return "Chưa kiểm tra";
        return "Chỉ có trên PC";
    }

    private boolean handleTileDragSelect(View v, MotionEvent ev, long startId) {
        if (selectedIds.isEmpty()) return false;
        int action = ev.getActionMasked();
        if (action == MotionEvent.ACTION_DOWN) {
            dragStartX = ev.getRawX();
            dragStartY = ev.getRawY();
            dragSelectActive = false;
            dragToggledIds.clear();
            return false;
        }
        if (action == MotionEvent.ACTION_MOVE) {
            float dx = ev.getRawX() - dragStartX;
            float dy = ev.getRawY() - dragStartY;
            if (!dragSelectActive && Math.hypot(dx, dy) > dp(12) && Math.abs(dx) >= Math.abs(dy) * 0.55f) {
                dragSelectActive = true;
                if (v.getParent() != null) v.getParent().requestDisallowInterceptTouchEvent(true);
                scrollView.requestDisallowInterceptTouchEvent(true);
                if (dragToggledIds.add(startId)) toggleSelect(startId);
            }
            if (dragSelectActive) {
                if (v.getParent() != null) v.getParent().requestDisallowInterceptTouchEvent(true);
                scrollView.requestDisallowInterceptTouchEvent(true);
                Long hit = findTileAtRaw(ev.getRawX(), ev.getRawY());
                if (hit != null && dragToggledIds.add(hit)) {
                    toggleSelect(hit);
                }
                return true;
            }
            return false;
        }
        if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) {
            if (dragSelectActive) {
                dragSelectActive = false;
                dragToggledIds.clear();
                return true;
            }
            dragToggledIds.clear();
        }
        return false;
    }

    private Long findTileAtRaw(float rawX, float rawY) {
        int[] loc = new int[2];
        for (Map.Entry<Long, View> e : tileViews.entrySet()) {
            View tv = e.getValue();
            if (!tv.isShown()) continue;
            tv.getLocationOnScreen(loc);
            if (rawX >= loc[0] && rawX <= loc[0] + tv.getWidth()
                && rawY >= loc[1] && rawY <= loc[1] + tv.getHeight()) {
                return e.getKey();
            }
        }
        return null;
    }

    private void setPillWithIcon(TextView pill, int drawableRes, String text, int bgColor, int textColor) {
        pill.setText(text);
        pill.setTextColor(textColor);
        pill.setBackground(round(bgColor, 0, 0, 13));
        pill.setGravity(Gravity.CENTER_VERTICAL);
        pill.setPadding(dp(7), dp(2), dp(8), dp(2));
        if (drawableRes != 0) {
            android.graphics.drawable.Drawable d = activity.getDrawable(drawableRes);
            if (d != null) {
                d = d.mutate();
                d.setTint(textColor);
                int sz = dp(12);
                d.setBounds(0, 0, sz, sz);
                pill.setCompoundDrawables(d, null, null, null);
                pill.setCompoundDrawablePadding(dp(4));
                return;
            }
        }
        pill.setCompoundDrawables(null, null, null, null);
    }

    private void applyStatusPill(TextView pill, LibraryViewerActivity.Item it) {
        String st = statusFor(it);
        switch (st) {
            case "Đã có trên điện thoại" ->
                setPillWithIcon(pill, R.drawable.ic_badge_cloud, "Đã có", 0xEB16A34A, Color.WHITE);
            case "Đang tải" ->
                setPillWithIcon(pill, 0, "↓ Đang tải", 0xE02563EB, Color.WHITE);
            case "Lỗi" ->
                setPillWithIcon(pill, 0, "! Lỗi", 0xE0DC2626, Color.WHITE);
            case "Chưa kiểm tra" ->
                setPillWithIcon(pill, 0, "? Chưa KT", 0xCC475569, Color.WHITE);
            default ->
                setPillWithIcon(pill, R.drawable.lv_pc, "PC", 0xEB16A34A, Color.WHITE);
        }
    }

    private void updateAllStatusBadges() {
        for (LibraryViewerActivity.Item it : items) {
            TextView pill = statusPills.get(it.id);
            if (pill != null) applyStatusPill(pill, it);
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
        for (Map.Entry<Long, TextView> e : checkMarks.entrySet()) {
            boolean sel = selectedIds.contains(e.getKey());
            TextView chk = e.getValue();
            chk.setVisibility(selecting ? View.VISIBLE : View.GONE);
            chk.setText(sel ? "✓" : "");
            chk.setBackground(round(sel ? blue : 0x88000000, Color.WHITE, 1, 11));
        }
        for (Map.Entry<String, TextView> e : dayCheckMarks.entrySet()) {
            TextView dchk = e.getValue();
            dchk.setVisibility(View.VISIBLE);
            List<Long> ids = dayItemIds.get(e.getKey());
            boolean allSel = ids != null && !ids.isEmpty();
            if (allSel) {
                for (Long id : ids) {
                    if (!selectedIds.contains(id)) { allSel = false; break; }
                }
            }
            dchk.setText("✓");
            dchk.setBackground(round(allSel ? blue : 0xff6b7280, 0, 0, 11));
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

        boolean canCheck = DownloadWorker.hasFullMediaReadPermission(activity);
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
        apiExec.shutdownNow();
        thumbExec.shutdownNow();
        localCheckExec.shutdownNow();
    }
}
