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

    public DocumentOcrService(VaultPaths paths, VaultRepository repo)
    {
        _paths = paths;
        _repo = repo;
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

    /// <summary>
    /// Phân loại nhanh xem một văn bản OCR có phải ảnh Tài liệu (hóa đơn, giấy tờ, văn bản, ghi chú, bảng biểu...) hay không.
    /// </summary>
    public static bool ClassifyAsDocument(string? cleanedText, string? normalizedText, float meanConfidence, string? originalFileName = null)
    {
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
        using var magick = new MagickImage(imagePath);
        magick.AutoOrient();

        // Giữ kích thước đủ nét để nhận chính xác dấu tiếng Việt (ă, â, đ, ê, ô, ơ, ư), tránh quá lớn gây chậm CPU
        const uint maxDim = 1600;
        if (magick.Width > maxDim || magick.Height > maxDim)
        {
            magick.Resize(new MagickGeometry(maxDim, maxDim) { IgnoreAspectRatio = false });
        }

        magick.ColorSpace = ColorSpace.Gray;
        magick.Normalize();
        magick.Format = MagickFormat.Png;
        byte[] pngBytes = magick.ToByteArray();

        using var pix = Pix.LoadFromMemory(pngBytes);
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

            string langs = AvailableLanguages;
            using var engine = new TesseractEngine(_paths.OcrModelsDirectory, langs, EngineMode.Default);
            engine.DefaultPageSegMode = PageSegMode.Auto;

            for (int i = 0; i < pending.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = pending[i];

                Publish(new DocumentScanProgress
                {
                    IsRunning = true,
                    StageName = "Scanning",
                    Processed = i,
                    Total = pending.Count,
                    DocumentsFound = docsFound,
                    CurrentItemName = item.OriginalFileName
                });

                try
                {
                    string fullPath = _paths.ToFullPath(item.RelativePath);
                    if (File.Exists(fullPath) && item.MediaType != MediaKind.Video)
                    {
                        var (cleaned, normalized, conf) = ExtractTextFromImage(engine, fullPath);
                        bool isDoc = ClassifyAsDocument(cleaned, normalized, conf, item.OriginalFileName);
                        _repo.SaveMediaOcrResult(item.Id, cleaned, normalized, isDoc);
                        if (isDoc)
                            docsFound++;
                    }
                    else
                    {
                        _repo.SaveMediaOcrResult(item.Id, string.Empty, string.Empty, isDocument: false);
                    }
                }
                catch
                {
                    // Đánh dấu đã quét để không kẹt lặp vô hạn ở 1 ảnh lỗi định dạng
                    try { _repo.SaveMediaOcrResult(item.Id, string.Empty, string.Empty, isDocument: false); } catch { }
                }
            }

            var done = new DocumentScanProgress
            {
                IsRunning = false,
                StageName = "Done",
                Processed = pending.Count,
                Total = pending.Count,
                DocumentsFound = docsFound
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
