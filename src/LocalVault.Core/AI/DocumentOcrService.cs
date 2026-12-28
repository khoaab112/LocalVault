using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ImageMagick;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;
using Tesseract;

namespace LocalVault.Core.AI;

public sealed class DocumentScanProgress
{
    public bool IsRunning { get; init; }
    public string StageName { get; init; } = string.Empty; // "Scanning", "Done", "Cancelled", "Failed"
    public int Processed { get; init; }
    public int Total { get; init; }
    public int DocumentsFound { get; init; }
    public string CurrentItemName { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }

    public double ProgressPercent => Total > 0 ? Math.Clamp((double)Processed / Total * 100.0, 0.0, 100.0) : 0.0;
}

/// <summary>
/// Dịch vụ nhận diện Tài liệu & OCR song ngữ Việt–Anh 100% Offline bằng Tesseract 5 (`vie+eng`, ~4.6 MB):
/// - Chạy thuần CPU (không tốn 1 MB VRAM GPU nào), hỗ trợ Hủy/Dừng tức thì giữ nguyên tiến độ đã quét.
/// - Đọc ảnh ở kích thước tối đa 1600px (giữ sắc nét dấu tiếng Việt như ă, â, đ, ê, ô, ơ, ư), chuyển xám tăng tương phản.
/// - Chỉ mục toàn văn SQLite FTS5 cả có dấu lẫn không dấu (tìm "hoa don" ra "Hóa đơn").
/// - Tuyệt đối tôn trọng cờ chỉnh sửa thủ công is_doc_manual_override.
/// </summary>
public sealed partial class DocumentOcrService : IDisposable
{
    private static readonly string[] DocumentKeywordsNormalized =
    {
        "hoa don", "bien lai", "hop dong", "cong hoa xa hoi", "can cuoc cong dan", "cccd", "cmnd",
        "giay chung nhan", "bang diem", "giay phep", "so do", "giay khai sinh", "chuyen khoan",
        "tong cong", "thanh tien", "ma so thue", "khach hang", "nguoi mua", "nguoi ban",
        "invoice", "receipt", "subtotal", "total", "payment", "transaction", "account", "contract",
        "certificate", "statement", "tax", "order summary", "vietcombank", "techcombank",
        "mbbank", "bidv", "agribank", "tpbank", "vpbank", "acb", "momo", "zalopay"
    };

    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;
    private readonly Func<bool>? _shouldYieldForUi;
    private readonly object _sync = new();

    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private DocumentScanProgress _latestProgress = new();
    private bool _disposed;

    public event Action<DocumentScanProgress>? ProgressChanged;
    public event Action<DocumentScanProgress>? ScanCompleted;

    public bool HasOcrModels =>
        File.Exists(Path.Combine(_paths.OcrModelsDirectory, "vie.traineddata"))
        || File.Exists(Path.Combine(_paths.OcrModelsDirectory, "eng.traineddata"));

    public string AvailableLanguages
    {
        get
        {
            bool hasVie = File.Exists(Path.Combine(_paths.OcrModelsDirectory, "vie.traineddata"));
            bool hasEng = File.Exists(Path.Combine(_paths.OcrModelsDirectory, "eng.traineddata"));
            if (hasVie && hasEng) return "vie+eng";
            if (hasVie) return "vie";
            if (hasEng) return "eng";
            return string.Empty;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return _activeTask is { IsCompleted: false };
        }
    }

    public DocumentScanProgress LatestProgress
    {
        get
        {
            lock (_sync)
                return _latestProgress;
        }
    }

    public DocumentOcrService(VaultPaths paths, VaultRepository repo, Func<bool>? shouldYieldForUi = null)
    {
        _paths = paths;
        _repo = repo;
        _shouldYieldForUi = shouldYieldForUi;
    }

    public bool TryStartScan(bool rescanAll = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!HasOcrModels)
            return false;

        lock (_sync)
        {
            if (_activeTask is { IsCompleted: false })
                return false;

            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            var ct = _activeCts.Token;

            _activeTask = Task.Factory.StartNew(
                () => RunScanLoop(rescanAll, ct),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return true;
        }
    }

    public void CancelScan()
    {
        lock (_sync)
        {
            try { _activeCts?.Cancel(); } catch { }
        }
    }

    public static bool IsScreenshotFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        string lower = fileName.Trim().ToLowerInvariant();
        return lower.Contains("screenshot")
            || lower.Contains("screen shot")
            || lower.Contains("screen_shot")
            || lower.Contains("screencap")
            || lower.Contains("scrcpy")
            || lower.StartsWith("snip")
            || lower.StartsWith("capture")
            || lower.Contains("anh chup man hinh")
            || lower.Contains("ảnh chụp màn hình");
    }

    /// <summary>
    /// Nhận diện ảnh chụp màn hình đa tín hiệu: tên tệp chuẩn + thiếu EXIF camera kết hợp tỷ lệ màn hình điện thoại (>= 1.85)
    /// hoặc ảnh PNG không EXIF đúng độ phân giải màn hình phổ biến (iPhone / PC 16:9).
    /// </summary>
    public static bool IsLikelyScreenshot(MediaItem item)
    {
        if (item.MediaType != MediaKind.Image)
            return false;

        if (IsScreenshotFileName(item.OriginalFileName))
            return true;

        bool hasCameraExif = !string.IsNullOrWhiteSpace(item.CameraMake) || !string.IsNullOrWhiteSpace(item.CameraModel);
        if (hasCameraExif || item.Width <= 0 || item.Height <= 0)
            return false;

        // Tỷ lệ màn hình smartphone dọc hiện đại (19:9, 19.5:9, 20:9, 21:9 -> 1.85..2.45) không có Camera EXIF
        if (item.Height > item.Width && item.Width >= 360)
        {
            double portraitRatio = (double)item.Height / item.Width;
            if (portraitRatio >= 1.85 && portraitRatio <= 2.45)
                return true;
        }

        // Ảnh PNG không Camera EXIF có độ phân giải màn hình chuẩn (PC 16:9 / iPhone)
        if (string.Equals(item.Extension, ".png", StringComparison.OrdinalIgnoreCase))
        {
            int w = item.Width;
            int h = item.Height;
            if ((w == 1920 && h == 1080) || (w == 1080 && h == 1920)
                || (w == 2560 && h == 1440) || (w == 1440 && h == 2560)
                || (w == 3840 && h == 2160) || (w == 2160 && h == 3840)
                || (w == 1366 && h == 768) || (w == 1280 && h == 720)
                || (w == 750 && h == 1334) || (w == 828 && h == 1792))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Phân loại nhanh xem một văn bản OCR có phải ảnh Tài liệu (hóa đơn, giấy tờ, văn bản, ghi chú, bảng biểu...) hay không.
    /// Loại trừ ảnh chụp màn hình điện thoại/máy tính (đã có mục Ảnh chụp màn hình riêng).
    /// </summary>
    public static bool ClassifyAsDocument(string? cleanedText, string? normalizedText, float meanConfidence, string? originalFileName = null)
    {
        if (IsScreenshotFileName(originalFileName))
            return false;

        if (string.IsNullOrWhiteSpace(cleanedText) || string.IsNullOrWhiteSpace(normalizedText))
            return false;

        // Loại trừ ảnh chỉ dính rác nhiễu/watermark
        int alphaNumChars = normalizedText.Count(char.IsLetterOrDigit);
        if (alphaNumChars < 24)
            return false;

        var words = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int meaningfulWords = words.Count(w => w.Length >= 2 && w.Any(char.IsLetter));

        // 1. Khớp từ khóa giấy tờ/hóa đơn Việt–Anh đặc trưng (nhận tốt cả CCCD/bill ngắn ít chữ)
        bool hasDocKeyword = DocumentKeywordsNormalized.Any(kw => normalizedText.Contains(kw, StringComparison.Ordinal));
        if (hasDocKeyword && meaningfulWords >= 5 && meanConfidence >= 0.36f)
            return true;

        // 2. Mật độ chữ cao rõ ràng (trang sách, hợp đồng, ghi chú, ảnh chụp slide, văn bản in)
        if (meaningfulWords >= 18 && alphaNumChars >= 80 && meanConfidence >= 0.45f)
            return true;

        // 3. Gợi ý nhẹ từ tên tệp (ví dụ scan_*.jpg, invoice_*.png) khi vẫn đọc được ít chữ thật
        if (!string.IsNullOrWhiteSpace(originalFileName))
        {
            string lowerName = originalFileName.ToLowerInvariant();
            if ((lowerName.Contains("scan") || lowerName.Contains("invoice") || lowerName.Contains("receipt") ||
                 lowerName.Contains("doc") || lowerName.Contains("cccd") || lowerName.Contains("hoadon"))
                && meaningfulWords >= 6 && meanConfidence >= 0.35f)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Chạy OCR trực tiếp trên 1 tệp ảnh bằng TesseractEngine (dùng cho unit test hoặc quét đơn lẻ).
    /// </summary>
    public static (string CleanedText, string NormalizedText, float MeanConfidence) ExtractTextFromImage(
        TesseractEngine engine,
        string imagePath)
    {
        const uint maxDim = 1600;
        var readSettings = new MagickReadSettings();
        string ext = Path.GetExtension(imagePath);
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            // Bật DCT downsampling của libjpeg: giải mã nhanh gấp 5x và tốn ít RAM hơn 10x cho ảnh 12-50MP
            readSettings.SetDefine(MagickFormat.Jpeg, "size", $"{maxDim}x{maxDim}");
        }

        using var magick = new MagickImage(imagePath, readSettings);
        magick.AutoOrient();

        // Giữ kích thước đủ nét để nhận chính xác dấu tiếng Việt (ă, â, đ, ê, ô, ơ, ư), tránh quá lớn gây chậm CPU
        if (magick.Width > maxDim || magick.Height > maxDim)
        {
            magick.Resize(new MagickGeometry(maxDim, maxDim) { IgnoreAspectRatio = false });
        }

        magick.ColorSpace = ColorSpace.Gray;
        magick.Normalize();
        // Dùng PGM (ảnh xám 8-bit thô không nén, Leptonica đọc trực tiếp trong <1 ms, bỏ hoàn toàn chi phí nén PNG!)
        magick.Format = MagickFormat.Pgm;
        byte[] rawBytes = magick.ToByteArray();

        using var pix = Pix.LoadFromMemory(rawBytes);
        using var page = engine.Process(pix, PageSegMode.Auto);
        string raw = page.GetText() ?? string.Empty;
        float conf = page.GetMeanConfidence();

        string cleaned = VietnameseTextNormalizer.CleanOcrDisplayText(raw);
        string normalized = VietnameseTextNormalizer.NormalizeForSearch(cleaned);
        return (cleaned, normalized, conf);
    }

    private void RunScanLoop(bool rescanAll, CancellationToken ct)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }

        int docsFound = 0;
        try
        {
            if (rescanAll)
                _repo.ResetDocumentScanFlags();

            var pending = new List<MediaItem>();
            long lastId = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var batch = _repo.GetUnscannedMediaForDocuments(limit: 5000, afterId: lastId);
                if (batch.Count == 0) break;
                pending.AddRange(batch);
                lastId = batch[^1].Id;
                if (batch.Count < 5000) break;
            }

            if (pending.Count == 0)
            {
                var idleDone = new DocumentScanProgress { IsRunning = false, StageName = "Done", Processed = 0, Total = 0 };
                Publish(idleDone);
                ScanCompleted?.Invoke(idleDone);
                return;
            }

            // Cấm OpenMP nội bộ của Tesseract & Magick.NET đẻ thêm hàng trăm luồng phụ làm nghẽn ThreadPool / UI!
            try { Environment.SetEnvironmentVariable("OMP_THREAD_LIMIT", "1"); } catch { }
            try { ResourceLimits.Thread = 1; } catch { }

            string langs = AvailableLanguages;
            int maxWorkers = Math.Clamp(Environment.ProcessorCount / 3, 2, 4);
            int targetActiveWorkers = maxWorkers;
            int nextIndex = -1;
            int processedCount = 0;
            object dbWriteLock = new();
            var pendingOcrBatch = new List<(long MediaId, string CleanedText, string NormalizedText, bool IsDocument)>(40);

            void EnqueueOcrResult(long mediaId, string cleaned, string normalized, bool isDoc)
            {
                List<(long MediaId, string CleanedText, string NormalizedText, bool IsDocument)>? toFlush = null;
                lock (dbWriteLock)
                {
                    pendingOcrBatch.Add((mediaId, cleaned, normalized, isDoc));
                    if (pendingOcrBatch.Count >= 32)
                    {
                        toFlush = new List<(long, string, string, bool)>(pendingOcrBatch);
                        pendingOcrBatch.Clear();
                    }
                }
                if (toFlush is not null)
                    _repo.SaveMediaOcrResultsBatch(toFlush);
            }

            void FlushOcrBatch()
            {
                List<(long MediaId, string CleanedText, string NormalizedText, bool IsDocument)>? toFlush = null;
                lock (dbWriteLock)
                {
                    if (pendingOcrBatch.Count > 0)
                    {
                        toFlush = new List<(long, string, string, bool)>(pendingOcrBatch);
                        pendingOcrBatch.Clear();
                    }
                }
                if (toFlush is not null)
                    _repo.SaveMediaOcrResultsBatch(toFlush);
            }

            using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var monitorTask = Task.Run(() =>
            {
                // Theo dõi CPU & RAM toàn hệ thống mỗi 2 giây:
                // - Nếu CPU >= 85% hoặc RAM >= 85%: tự hạ số luồng OCR xuống để nhường tài nguyên, bảo vệ máy & app khác.
                // - Nếu CPU <= 68% và RAM <= 78% ổn định 2 chu kỳ: tự tăng dần lại tối đa maxWorkers (6 luồng).
                TryReadSystemCpuTimes(out ulong prevIdle, out ulong prevKernel, out ulong prevUser);
                int calmStreak = 0;

                while (!monitorCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        monitorCts.Token.WaitHandle.WaitOne(2000);
                        if (monitorCts.Token.IsCancellationRequested)
                            break;

                        double cpuPct = SampleSystemCpuPercent(ref prevIdle, ref prevKernel, ref prevUser);
                        uint ramPct = GetSystemMemoryLoadPercent();
                        int cur = Volatile.Read(ref targetActiveWorkers);

                        if (cpuPct >= 93.0 || ramPct >= 90)
                        {
                            calmStreak = 0;
                            int next = Math.Max(1, cur / 2);
                            Volatile.Write(ref targetActiveWorkers, next);
                        }
                        else if (cpuPct >= 85.0 || ramPct >= 85)
                        {
                            calmStreak = 0;
                            int next = Math.Max(1, cur - 1);
                            Volatile.Write(ref targetActiveWorkers, next);
                        }
                        else if (cpuPct <= 68.0 && ramPct <= 78)
                        {
                            calmStreak++;
                            if (calmStreak >= 2 && cur < maxWorkers)
                            {
                                Volatile.Write(ref targetActiveWorkers, cur + 1);
                                calmStreak = 0;
                            }
                        }
                        else
                        {
                            calmStreak = 0;
                        }
                    }
                    catch { }
                }
            }, CancellationToken.None);

            try
            {
                var workerTasks = new Task[maxWorkers];
                for (int w = 0; w < maxWorkers; w++)
                {
                    int workerId = w;
                    workerTasks[w] = Task.Factory.StartNew(() =>
                    {
                        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                        using var engine = new TesseractEngine(_paths.OcrModelsDirectory, langs, EngineMode.Default);
                        engine.DefaultPageSegMode = PageSegMode.Auto;

                        while (!ct.IsCancellationRequested)
                        {
                            // Ưu tiên tuyệt đối cho UI & Game: hễ giao diện bận hoặc đang chơi game toàn màn hình, tạm nhường ngay!
                            while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                            {
                                FlushOcrBatch();
                                ct.WaitHandle.WaitOne(150);
                            }

                            // Tự ngủ nhẹ khi bộ điều tiết hạ mức luồng để bảo vệ máy lúc đang bận
                            while (workerId >= Volatile.Read(ref targetActiveWorkers) && !ct.IsCancellationRequested)
                            {
                                ct.WaitHandle.WaitOne(400);
                            }
                            ct.ThrowIfCancellationRequested();

                            int idx = Interlocked.Increment(ref nextIndex);
                            if (idx >= pending.Count)
                                break;

                            var item = pending[idx];
                            try
                            {
                                string fullPath = _paths.ToFullPath(item.RelativePath);
                                if (item.MediaType == MediaKind.Video || IsLikelyScreenshot(item))
                                {
                                    EnqueueOcrResult(item.Id, string.Empty, string.Empty, isDoc: false);
                                }
                                else if (File.Exists(fullPath))
                                {
                                    var (cleaned, normalized, conf) = ExtractTextFromImage(engine, fullPath);
                                    bool isDoc = ClassifyAsDocument(cleaned, normalized, conf, item.OriginalFileName);
                                    EnqueueOcrResult(item.Id, cleaned, normalized, isDoc);
                                    if (isDoc)
                                        Interlocked.Increment(ref docsFound);
                                }
                                // Nếu tệp ảnh tạm thời chưa truy cập được (ví dụ ổ di động bận), không đánh dấu scanned để tự quét bù sau.
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // Lỗi đọc file tạm thời / khóa tệp -> giữ ai_doc_scanned = 0 để lần sau tự quét lại
                            }
                            catch
                            {
                                // Đánh dấu đã quét cho ảnh hỏng cấu trúc giải mã để không kẹt lặp vô hạn
                                try
                                {
                                    EnqueueOcrResult(item.Id, string.Empty, string.Empty, isDoc: false);
                                }
                                catch { }
                            }

                            int doneNow = Interlocked.Increment(ref processedCount);
                            Publish(new DocumentScanProgress
                            {
                                IsRunning = true,
                                StageName = "Scanning",
                                Processed = doneNow,
                                Total = pending.Count,
                                DocumentsFound = Volatile.Read(ref docsFound),
                                CurrentItemName = item.OriginalFileName
                            });
                        }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }

                Task.WaitAll(workerTasks);
            }
            catch (AggregateException aex) when (aex.InnerExceptions.All(e => e is OperationCanceledException))
            {
                throw new OperationCanceledException(ct);
            }
            finally
            {
                try { FlushOcrBatch(); } catch { }
                monitorCts.Cancel();
                try { monitorTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            }

            var done = new DocumentScanProgress
            {
                IsRunning = false,
                StageName = "Done",
                Processed = pending.Count,
                Total = pending.Count,
                DocumentsFound = Volatile.Read(ref docsFound)
            };
            Publish(done);
            ScanCompleted?.Invoke(done);
        }
        catch (OperationCanceledException)
        {
            var cancelled = new DocumentScanProgress
            {
                IsRunning = false,
                StageName = "Cancelled",
                DocumentsFound = docsFound
            };
            Publish(cancelled);
            ScanCompleted?.Invoke(cancelled);
        }
        catch (Exception ex)
        {
            var failed = new DocumentScanProgress
            {
                IsRunning = false,
                StageName = "Failed",
                DocumentsFound = docsFound,
                ErrorMessage = ex.Message
            };
            Publish(failed);
            ScanCompleted?.Invoke(failed);
        }
    }

    private void Publish(DocumentScanProgress progress)
    {
        lock (_sync)
            _latestProgress = progress;
        ProgressChanged?.Invoke(progress);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private static bool TryReadSystemCpuTimes(out ulong idle, out ulong kernel, out ulong user)
    {
        if (GetSystemTimes(out var i, out var k, out var u))
        {
            idle = i.ToUInt64();
            kernel = k.ToUInt64();
            user = u.ToUInt64();
            return true;
        }
        idle = kernel = user = 0;
        return false;
    }

    private static double SampleSystemCpuPercent(ref ulong prevIdle, ref ulong prevKernel, ref ulong prevUser)
    {
        if (!TryReadSystemCpuTimes(out ulong curIdle, out ulong curKernel, out ulong curUser))
            return 0.0;

        ulong dIdle = curIdle >= prevIdle ? curIdle - prevIdle : 0;
        ulong dKernel = curKernel >= prevKernel ? curKernel - prevKernel : 0;
        ulong dUser = curUser >= prevUser ? curUser - prevUser : 0;

        prevIdle = curIdle;
        prevKernel = curKernel;
        prevUser = curUser;

        ulong total = dKernel + dUser;
        if (total == 0)
            return 0.0;

        ulong busy = total >= dIdle ? total - dIdle : 0;
        return Math.Clamp((double)busy * 100.0 / total, 0.0, 100.0);
    }

    private static uint GetSystemMemoryLoadPercent()
    {
        var st = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref st) ? st.dwMemoryLoad : 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelScan();
        try { _activeTask?.Wait(TimeSpan.FromSeconds(3)); } catch { }
        _activeCts?.Dispose();
    }
}
