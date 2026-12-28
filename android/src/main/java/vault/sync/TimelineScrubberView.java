package vault.sync;

import android.content.Context;
import android.graphics.*;
import android.os.Handler;
import android.os.Looper;
import android.view.MotionEvent;
import android.view.View;

import java.util.ArrayList;
import java.util.List;

/**
 * Google Photos-style right-edge timeline scrubber for LocalVault Sync.
 * - Shows a draggable white pill handle with up/down chevrons on the right edge when scrolling.
 * - While dragging: displays a floating "Thg M YYYY" date bubble next to the thumb and
 *   proportional year pills (2026, 2025, 2024...) along the right side.
 * - On release: invokes onJumpToBucket so the grid jumps immediately to that month/year.
 */
final class TimelineScrubberView extends View {
    static final class Bucket {
        final int year;
        final int month;
        final int day;
        final int count;
        final int offset;
        final String jumpCursorDate;

        Bucket(int year, int month, int day, int count, int offset, String jumpCursorDate) {
            this.year = year;
            this.month = month;
            this.day = day;
            this.count = count;
            this.offset = offset;
            this.jumpCursorDate = jumpCursorDate;
        }

        String label() {
            if (year > 0 && month >= 1 && month <= 12 && day >= 1 && day <= 31)
                return day + " thg " + month + ", " + year;
            if (year > 0 && month >= 1 && month <= 12) return "Thg " + month + " " + year;
            if (year > 0) return String.valueOf(year);
            return "Khác";
        }
    }

    private static final class YearMarker {
        final int year;
        final float ratio;
        final Bucket bucket;
        float drawnY;

        YearMarker(int year, float ratio, Bucket bucket) {
            this.year = year;
            this.ratio = ratio;
            this.bucket = bucket;
        }
    }

    interface Listener {
        void onJumpToBucket(Bucket bucket);
    }

    private final Listener listener;
    private final float density;
    private final Handler ui = new Handler(Looper.getMainLooper());

    private final List<Bucket> buckets = new ArrayList<>();
    private final List<YearMarker> yearMarkers = new ArrayList<>();
    private int totalCount = 0;

    private float thumbRatio = 0f;
    private boolean dragging = false;
    private boolean handleVisible = false;
    private float handleAlpha = 0f;
    private Bucket activeBucket = null;

    private final Paint handlePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint chevronPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint bubblePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint bubbleTextPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint yearPillPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint yearTextPaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint trackLinePaint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Path handlePath = new Path();
    private final Path chevronPath = new Path();
    private final RectF tmpRect = new RectF();

    private final Runnable hideHandleTask = () -> {
        if (!dragging) {
            handleVisible = false;
            animateAlphaTo(0f);
        }
    };

    TimelineScrubberView(Context ctx, Listener listener) {
        super(ctx);
        this.listener = listener;
        this.density = ctx.getResources().getDisplayMetrics().density;
        setLayerType(LAYER_TYPE_SOFTWARE, null); // Crisp drop shadows on pills

        handlePaint.setColor(0xFFFFFFFF);
        handlePaint.setStyle(Paint.Style.FILL);
        handlePaint.setShadowLayer(dp(4), 0, dp(1.5f), 0x38000000);

        chevronPaint.setColor(0xFF3C4043);
        chevronPaint.setStyle(Paint.Style.FILL);

        bubblePaint.setColor(0xFFFFFFFF);
        bubblePaint.setStyle(Paint.Style.FILL);
        bubblePaint.setShadowLayer(dp(5), 0, dp(2), 0x3A000000);

        bubbleTextPaint.setColor(0xFF1F2937);
        bubbleTextPaint.setTextSize(sp(14));
        bubbleTextPaint.setTypeface(Typeface.create(Typeface.DEFAULT, Typeface.BOLD));

        yearPillPaint.setColor(0xF5FFFFFF);
        yearPillPaint.setStyle(Paint.Style.FILL);
        yearPillPaint.setShadowLayer(dp(3), 0, dp(1), 0x2C000000);

        yearTextPaint.setColor(0xFF1F2937);
        yearTextPaint.setTextSize(sp(11.5f));
        yearTextPaint.setTypeface(Typeface.create(Typeface.DEFAULT, Typeface.BOLD));

        trackLinePaint.setColor(0x44FFFFFF);
        trackLinePaint.setStrokeWidth(dp(2));
        trackLinePaint.setStrokeCap(Paint.Cap.ROUND);
    }

    private float dp(float v) { return v * density; }
    private float sp(float v) { return v * getResources().getDisplayMetrics().scaledDensity; }

    void setTimeline(int total, List<Bucket> newBuckets) {
        buckets.clear();
        yearMarkers.clear();
        totalCount = Math.max(0, total);
        if (newBuckets != null) buckets.addAll(newBuckets);

        if (totalCount > 0 && !buckets.isEmpty()) {
            int lastYear = -1;
            for (Bucket b : buckets) {
                if (b.year > 0 && b.year != lastYear) {
                    float r = totalCount <= 1 ? 0f : Math.min(1f, Math.max(0f, (float) b.offset / (totalCount - 1)));
                    yearMarkers.add(new YearMarker(b.year, r, b));
                    lastYear = b.year;
                }
            }
            if (totalCount > 18) showHandleTemporarily();
        }
        invalidate();
    }

    void clearTimeline() {
        buckets.clear();
        yearMarkers.clear();
        totalCount = 0;
        dragging = false;
        handleVisible = false;
        handleAlpha = 0f;
        activeBucket = null;
        ui.removeCallbacks(hideHandleTask);
        invalidate();
    }

    void onGridScrolled(int globalItemIndex, int total) {
        if (dragging) return;
        if (total > 0) totalCount = total;
        if (!isEnabledForScrub()) return;

        thumbRatio = totalCount <= 1 ? 0f : Math.min(1f, Math.max(0f, (float) globalItemIndex / (totalCount - 1)));
        showHandleTemporarily();
        invalidate();
    }

    private boolean isEnabledForScrub() {
        return getVisibility() == VISIBLE && totalCount > 18 && !buckets.isEmpty();
    }

    private void showHandleTemporarily() {
        handleVisible = true;
        handleAlpha = 1f;
        ui.removeCallbacks(hideHandleTask);
        ui.postDelayed(hideHandleTask, 1800);
    }

    private void animateAlphaTo(float target) {
        handleAlpha = target;
        invalidate();
    }

    private float trackTop() { return dp(18); }
    private float trackBottom() { return Math.max(trackTop() + dp(40), getHeight() - dp(92)); }
    private float thumbCenterY() {
        float top = trackTop(), bot = trackBottom();
        return top + thumbRatio * (bot - top);
    }

    private Bucket bucketForRatio(float ratio) {
        if (buckets.isEmpty()) return null;
        int targetOffset = Math.round(ratio * Math.max(0, totalCount - 1));
        Bucket chosen = buckets.get(0);
        for (Bucket b : buckets) {
            if (b.offset <= targetOffset) chosen = b;
            else break;
        }
        return chosen;
    }

    @Override
    protected void onDraw(Canvas canvas) {
        super.onDraw(canvas);
        if (!isEnabledForScrub() || (handleAlpha <= 0.01f && !dragging)) return;

        int w = getWidth();
        float top = trackTop();
        float bot = trackBottom();
        float cy = thumbCenterY();

        // 1. When dragging: draw subtle vertical guide line + proportional Year Pills along right edge
        if (dragging && !yearMarkers.isEmpty()) {
            float lineX = w - dp(18);
            canvas.drawLine(lineX, top, lineX, bot, trackLinePaint);

            float minGap = dp(26);
            float lastY = -9999f;
            float pillPadH = dp(10);
            float pillH = dp(22);

            for (YearMarker ym : yearMarkers) {
                float y = top + ym.ratio * (bot - top);
                if (y - lastY < minGap) continue;
                // Skip drawing a year pill directly behind the active date bubble
                if (Math.abs(y - cy) < dp(30)) continue;

                String txt = String.valueOf(ym.year);
                float tw = yearTextPaint.measureText(txt);
                float pw = tw + pillPadH * 2;
                float right = w - dp(44);
                float left = right - pw;
                tmpRect.set(left, y - pillH / 2f, right, y + pillH / 2f);
                canvas.drawRoundRect(tmpRect, pillH / 2f, pillH / 2f, yearPillPaint);

                Paint.FontMetrics fm = yearTextPaint.getFontMetrics();
                float textY = y - (fm.ascent + fm.descent) / 2f;
                canvas.drawText(txt, left + pillPadH, textY, yearTextPaint);

                ym.drawnY = y;
                lastY = y;
            }
        }

        // 2. Draggable white pill handle flush to right edge (Google Photos style)
        int alphaInt = dragging ? 255 : Math.round(handleAlpha * 255);
        handlePaint.setAlpha(alphaInt);
        chevronPaint.setAlpha(alphaInt);

        float handleW = dp(34);
        float handleH = dp(44);
        float handleLeft = w - handleW;
        float handleTop = cy - handleH / 2f;
        float r = handleH / 2f;

        handlePath.reset();
        tmpRect.set(handleLeft, handleTop, w, handleTop + handleH);
        float[] radii = { r, r, 0, 0, 0, 0, r, r };
        handlePath.addRoundRect(tmpRect, radii, Path.Direction.CW);
        canvas.drawPath(handlePath, handlePaint);

        // Up & Down chevrons inside handle
        float cx = handleLeft + handleW * 0.54f;
        float triW = dp(4.5f);
        float triH = dp(4.2f);
        float gap = dp(3.5f);

        chevronPath.reset();
        // Up triangle
        chevronPath.moveTo(cx, cy - gap - triH);
        chevronPath.lineTo(cx - triW, cy - gap);
        chevronPath.lineTo(cx + triW, cy - gap);
        chevronPath.close();
        // Down triangle
        chevronPath.moveTo(cx, cy + gap + triH);
        chevronPath.lineTo(cx - triW, cy + gap);
        chevronPath.lineTo(cx + triW, cy + gap);
        chevronPath.close();
        canvas.drawPath(chevronPath, chevronPaint);

        // 3. Floating "Thg M YYYY" date bubble to the left of the handle while dragging
        if (dragging && activeBucket != null) {
            String label = activeBucket.label();
            float tw = bubbleTextPaint.measureText(label);
            float padH = dp(16);
            float bubbleH = dp(36);
            float bubbleW = tw + padH * 2;
            float right = handleLeft - dp(12);
            float left = Math.max(dp(12), right - bubbleW);
            float bTop = cy - bubbleH / 2f;
            tmpRect.set(left, bTop, right, bTop + bubbleH);
            canvas.drawRoundRect(tmpRect, bubbleH / 2f, bubbleH / 2f, bubblePaint);

            Paint.FontMetrics fm = bubbleTextPaint.getFontMetrics();
            float textY = cy - (fm.ascent + fm.descent) / 2f;
            canvas.drawText(label, left + padH, textY, bubbleTextPaint);
        }
    }

    @Override
    public boolean onTouchEvent(MotionEvent ev) {
        if (!isEnabledForScrub()) return false;

        int action = ev.getActionMasked();
        float x = ev.getX();
        float y = ev.getY();
        int w = getWidth();

        if (action == MotionEvent.ACTION_DOWN) {
            float cy = thumbCenterY();
            boolean nearHandle = x >= w - dp(48) && Math.abs(y - cy) <= dp(34);
            boolean onEdgeWhenVisible = handleVisible && x >= w - dp(38) && y >= trackTop() - dp(12) && y <= trackBottom() + dp(12);
            if (!nearHandle && !onEdgeWhenVisible) return false;

            dragging = true;
            ui.removeCallbacks(hideHandleTask);
            if (getParent() != null) getParent().requestDisallowInterceptTouchEvent(true);
            updateDragPosition(y);
            return true;
        }

        if (!dragging) return false;

        if (action == MotionEvent.ACTION_MOVE) {
            updateDragPosition(y);
            return true;
        }

        if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) {
            updateDragPosition(y);
            Bucket target = activeBucket;
            dragging = false;
            showHandleTemporarily();
            invalidate();
            if (action == MotionEvent.ACTION_UP && target != null && listener != null) {
                listener.onJumpToBucket(target);
            }
            return true;
        }

        return false;
    }

    private void updateDragPosition(float y) {
        float top = trackTop();
        float bot = trackBottom();
        thumbRatio = Math.min(1f, Math.max(0f, (y - top) / Math.max(1f, bot - top)));
        activeBucket = bucketForRatio(thumbRatio);
        invalidate();
    }
}
