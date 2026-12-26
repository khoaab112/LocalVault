using ImageMagick;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;

namespace LocalVault.Core.AI;

public sealed class AiScanProgress
{
    public bool IsRunning { get; init; }
    public string StageName { get; init; } = string.Empty; // "Pets", "People", "Clustering", "Done"
    public string ProviderLabel { get; init; } = string.Empty;
    public int Processed { get; init; }
    public int Total { get; init; }
    public int FacesFound { get; init; }
    public int PetsFound { get; init; }
    public string CurrentItemName { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }

    public double ProgressPercent => Total > 0 ? Math.Clamp((double)Processed / Total * 100.0, 0.0, 100.0) : 0.0;
}

/// <summary>
/// Dịch vụ quét AI Local 100% Offline (People + Pets):
/// - Nạp tuần tự từng model (Pets -> giải phóng VRAM -> People -> giải phóng VRAM -> Clustering)
///   đảm bảo không bao giờ tràn 4 GB VRAM và chạy mượt cả trên CPU fallback.
/// - Đọc ưu tiên từ thumbnail WebP (~20 KB) để giảm >95% tải đọc trên ổ cứng HDD cơ 1 TB.
/// - Tuyệt đối không gửi bất kỳ dữ liệu hay ảnh nào ra mạng ngoài.
/// </summary>
public sealed class LocalAiScanService : IDisposable
{
    private const float FaceClusterThreshold = 0.42f;

    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;
    private readonly object _sync = new();

    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private AiScanProgress _latestProgress = new();
    private bool _disposed;

    public event Action<AiScanProgress>? ProgressChanged;
    public event Action<AiScanProgress>? ScanCompleted;

    public bool HasFaceModels =>
        File.Exists(_paths.FaceDetectorModelPath) && File.Exists(_paths.FaceRecognizerModelPath);

    public bool HasPetModels =>
        File.Exists(_paths.PetDetectorModelPath);

    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return _activeTask is { IsCompleted: false };
        }
    }

    public AiScanProgress LatestProgress
    {
        get
        {
            lock (_sync)
                return _latestProgress;
        }
    }

    private readonly Func<bool>? _shouldYieldForUi;

    public LocalAiScanService(VaultPaths paths, VaultRepository repo, Func<bool>? shouldYieldForUi = null)
    {
        _paths = paths;
        _repo = repo;
        _shouldYieldForUi = shouldYieldForUi;
    }

    public bool TryStartScan(bool scanFaces = true, bool scanPets = true, bool rescanAll = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (_activeTask is { IsCompleted: false })
                return false;

            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            var ct = _activeCts.Token;

            _activeTask = Task.Factory.StartNew(
                () => RunScanPipelineAsync(scanFaces, scanPets, rescanAll, ct),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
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

    private async Task RunScanPipelineAsync(bool scanFaces, bool scanPets, bool rescanAll, CancellationToken ct)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }

        int facesFound = 0;
        int petsFound = 0;
        string providerLabel = "CPU";

        try
        {
            if (rescanAll)
            {
                _repo.ResetAiScanFlags(scanFaces && HasFaceModels, scanPets && HasPetModels);
            }

            // Bước 1: Quét Thú cưng (YOLOv8n ~12 MB) — nạp xong giải phóng VRAM ngay trước khi nạp Face models!
            if (scanPets && HasPetModels)
            {
                var pendingPets = LoadAllUnscannedForPets(ct);
                if (pendingPets.Count > 0)
                {
                    using var petDetector = new YoloPetDetector(_paths.PetDetectorModelPath, preferGpu: true);
                    providerLabel = petDetector.ProviderLabel;
                    var scannedPetBatch = new List<long>(48);

                    try
                    {
                        for (int i = 0; i < pendingPets.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                            {
                                if (scannedPetBatch.Count > 0)
                                {
                                    _repo.MarkMediaPetsScannedBatch(scannedPetBatch);
                                    scannedPetBatch.Clear();
                                }
                                await Task.Delay(120, ct).ConfigureAwait(false);
                            }
                            var item = pendingPets[i];

                            Publish(new AiScanProgress
                            {
                                IsRunning = true,
                                StageName = "Pets",
                                ProviderLabel = providerLabel,
                                Processed = i,
                                Total = pendingPets.Count,
                                FacesFound = facesFound,
                                PetsFound = petsFound,
                                CurrentItemName = item.OriginalFileName
                            });

                            bool canMarkScanned = false;
                            try
                            {
                                using var img = LoadImageForAi(item, out bool transientIoMissing);
                                if (img is not null)
                                {
                                    byte[] rgb = ExtractRgbBytes(img, out int w, out int h);
                                    var detected = petDetector.Detect(rgb, w, h, confidenceThreshold: 0.42f);
                                    if (detected.Count > 0)
                                    {
                                        var records = detected.Select(d => new MediaPetRecord
                                        {
                                            MediaId = item.Id,
                                            PetKind = d.PetKind,
                                            Confidence = d.Confidence,
                                            BboxX = d.X1 / w,
                                            BboxY = d.Y1 / h,
                                            BboxW = (d.X2 - d.X1) / w,
                                            BboxH = (d.Y2 - d.Y1) / h
                                        }).ToList();

                                        _repo.InsertMediaPets(item.Id, records);
                                        petsFound += records.Count;
                                    }
                                    canMarkScanned = true;
                                }
                                else if (!transientIoMissing)
                                {
                                    // Video chưa có thumbnail hoặc định dạng không hỗ trợ decode trực tiếp -> đánh dấu đã xét qua
                                    canMarkScanned = item.MediaType != MediaKind.Video;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // Lỗi I/O tạm thời (file đang bị khóa / ổ đĩa bận) -> giữ = 0 để tự quét bù lần sau!
                                canMarkScanned = false;
                            }
                            catch
                            {
                                // Bỏ qua tệp lỗi giải mã định dạng đơn lẻ, tránh kẹt lặp vô hạn
                                canMarkScanned = true;
                            }

                            if (canMarkScanned)
                            {
                                scannedPetBatch.Add(item.Id);
                                if (scannedPetBatch.Count >= 40)
                                {
                                    _repo.MarkMediaPetsScannedBatch(scannedPetBatch);
                                    scannedPetBatch.Clear();
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (scannedPetBatch.Count > 0)
                        {
                            try { _repo.MarkMediaPetsScannedBatch(scannedPetBatch); } catch { }
                            scannedPetBatch.Clear();
                        }
                    }
                }
            }

            // Bước 2: Quét & trích xuất đặc trưng khuôn mặt (SCRFD-500MF + MobileFaceNet ~16 MB)
            if (scanFaces && HasFaceModels)
            {
                var pendingFaces = LoadAllUnscannedForFaces(ct);
                if (pendingFaces.Count > 0)
                {
                    using var faceDetector = new ScrfdFaceDetector(_paths.FaceDetectorModelPath, preferGpu: true);
                    using var faceRecognizer = new ArcFaceRecognizer(_paths.FaceRecognizerModelPath, preferGpu: true);
                    providerLabel = faceDetector.ProviderLabel;

                    Directory.CreateDirectory(_paths.FaceAvatarsDirectory);
                    var scannedFaceBatch = new List<long>(48);

                    try
                    {
                        for (int i = 0; i < pendingFaces.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                            {
                                if (scannedFaceBatch.Count > 0)
                                {
                                    _repo.MarkMediaFacesScannedBatch(scannedFaceBatch);
                                    scannedFaceBatch.Clear();
                                }
                                await Task.Delay(120, ct).ConfigureAwait(false);
                            }
                            var item = pendingFaces[i];

                            Publish(new AiScanProgress
                            {
                                IsRunning = true,
                                StageName = "People",
                                ProviderLabel = providerLabel,
                                Processed = i,
                                Total = pendingFaces.Count,
                                FacesFound = facesFound,
                                PetsFound = petsFound,
                                CurrentItemName = item.OriginalFileName
                            });

                            bool canMarkScanned = false;
                            try
                            {
                                using var img = LoadImageForAi(item, out bool transientIoMissing);
                                if (img is not null)
                                {
                                    byte[] rgb = ExtractRgbBytes(img, out int w, out int h);
                                    var faces = faceDetector.Detect(rgb, w, h, scoreThreshold: 0.52f);

                                    foreach (var face in faces)
                                    {
                                        // Bỏ qua mặt quá nhỏ/mờ ngoài nền (< 22px trên khung thumbnail)
                                        if (face.Width < 22 || face.Height < 22)
                                            continue;

                                        float[] emb = faceRecognizer.ExtractEmbedding(rgb, w, h, face);
                                        long faceId = _repo.InsertMediaFace(new MediaFaceRecord
                                        {
                                            MediaId = item.Id,
                                            BboxX = face.X1 / w,
                                            BboxY = face.Y1 / h,
                                            BboxW = face.Width / w,
                                            BboxH = face.Height / h,
                                            Confidence = face.Score,
                                            Embedding = emb
                                        });

                                        string? avatarRel = SaveFaceAvatar(img, face, faceId);
                                        if (!string.IsNullOrEmpty(avatarRel))
                                            _repo.UpdateFaceAvatarPath(faceId, avatarRel);

                                        facesFound++;
                                    }
                                    canMarkScanned = true;
                                }
                                else if (!transientIoMissing)
                                {
                                    canMarkScanned = item.MediaType != MediaKind.Video;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                canMarkScanned = false;
                            }
                            catch
                            {
                                // Bỏ qua tệp lỗi giải mã đơn lẻ
                                canMarkScanned = true;
                            }

                            if (canMarkScanned)
                            {
                                scannedFaceBatch.Add(item.Id);
                                if (scannedFaceBatch.Count >= 40)
                                {
                                    _repo.MarkMediaFacesScannedBatch(scannedFaceBatch);
                                    scannedFaceBatch.Clear();
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (scannedFaceBatch.Count > 0)
                        {
                            try { _repo.MarkMediaFacesScannedBatch(scannedFaceBatch); } catch { }
                            scannedFaceBatch.Clear();
                        }
                    }
                }

                // Bước 3: Gom nhóm khuôn mặt bằng Cosine Similarity (tôn trọng 100% chỉnh sửa thủ công)
                Publish(new AiScanProgress
                {
                    IsRunning = true,
                    StageName = "Clustering",
                    ProviderLabel = providerLabel,
                    Processed = 1,
                    Total = 1,
                    FacesFound = facesFound,
                    PetsFound = petsFound,
                    CurrentItemName = "Đang gom nhóm khuôn mặt..."
                });

                ClusterUnassignedFaces();
            }

            var done = new AiScanProgress
            {
                IsRunning = false,
                StageName = "Done",
                ProviderLabel = providerLabel,
                Processed = 1,
                Total = 1,
                FacesFound = facesFound,
                PetsFound = petsFound,
                CurrentItemName = string.Empty
            };
            Publish(done);
            ScanCompleted?.Invoke(done);
        }
        catch (OperationCanceledException)
        {
            var cancelled = new AiScanProgress
            {
                IsRunning = false,
                StageName = "Cancelled",
                ProviderLabel = providerLabel,
                FacesFound = facesFound,
                PetsFound = petsFound
            };
            Publish(cancelled);
            ScanCompleted?.Invoke(cancelled);
        }
        catch (Exception ex)
        {
            var failed = new AiScanProgress
            {
                IsRunning = false,
                StageName = "Failed",
                ProviderLabel = providerLabel,
                FacesFound = facesFound,
                PetsFound = petsFound,
                ErrorMessage = ex.Message
            };
            Publish(failed);
            ScanCompleted?.Invoke(failed);
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Gom nhóm tăng dần dựa trên tâm cụm (Centroid Cosine Similarity) với ngưỡng 0.42 chuẩn cho MobileFaceNet:
    /// - Giữ nguyên toàn bộ khuôn mặt đã gán thủ công hoặc đã có nhóm.
    /// - Mỗi khuôn mặt mới so sánh với tâm cụm các nhóm hiện có -> trùng >= 0.42 thì gom vào, ngược lại tạo nhóm Người mới.
    /// </summary>
    public int ClusterUnassignedFaces(float similarityThreshold = FaceClusterThreshold)
    {
        var allFaces = _repo.GetAllFacesForClustering();
        if (allFaces.Count == 0)
            return 0;

        // Xây dựng tâm cụm cho các nhóm người đã tồn tại
        var clusterSums = new Dictionary<long, double[]>();
        var clusterCounts = new Dictionary<long, int>();

        foreach (var f in allFaces)
        {
            if (!f.PersonId.HasValue || f.Embedding.Length == 0)
                continue;

            long pid = f.PersonId.Value;
            if (!clusterSums.TryGetValue(pid, out var sum))
            {
                sum = new double[f.Embedding.Length];
                clusterSums[pid] = sum;
                clusterCounts[pid] = 0;
            }
            for (int i = 0; i < f.Embedding.Length; i++)
                sum[i] += f.Embedding[i];
            clusterCounts[pid]++;
        }

        var centroids = new Dictionary<long, float[]>();
        foreach (var kv in clusterSums)
        {
            centroids[kv.Key] = NormalizeDoubleToFloat(kv.Value);
        }

        // Gán các khuôn mặt chưa có nhóm (ưu tiên khuôn mặt rõ, diện tích lớn trước làm hạt giống tâm cụm tốt nhất!)
        var unassigned = allFaces
            .Where(f => !f.PersonId.HasValue && !f.IsManualOverride && f.Embedding.Length > 0)
            .OrderByDescending(f => f.BboxW * f.BboxH * f.Confidence)
            .ToList();

        int assignedCount = 0;
        foreach (var face in unassigned)
        {
            long? bestPersonId = null;
            float bestSim = similarityThreshold;

            foreach (var kv in centroids)
            {
                float sim = ArcFaceRecognizer.CosineSimilarity(face.Embedding, kv.Value);
                if (sim >= bestSim)
                {
                    bestSim = sim;
                    bestPersonId = kv.Key;
                }
            }

            if (bestPersonId.HasValue)
            {
                long pid = bestPersonId.Value;
                _repo.AssignFaceToPerson(face.Id, pid, isManual: false);

                var sum = clusterSums[pid];
                for (int i = 0; i < face.Embedding.Length; i++)
                    sum[i] += face.Embedding[i];
                clusterCounts[pid]++;
                centroids[pid] = NormalizeDoubleToFloat(sum);
            }
            else
            {
                long newPid = _repo.CreatePerson(name: null, coverFaceId: face.Id);
                _repo.AssignFaceToPerson(face.Id, newPid, isManual: false);

                var sum = new double[face.Embedding.Length];
                for (int i = 0; i < face.Embedding.Length; i++)
                    sum[i] = face.Embedding[i];
                clusterSums[newPid] = sum;
                clusterCounts[newPid] = 1;
                centroids[newPid] = ArcFaceRecognizer.L2Normalize(face.Embedding);
            }
            assignedCount++;
        }

        return assignedCount;
    }

    private List<MediaItem> LoadAllUnscannedForPets(CancellationToken ct)
    {
        var all = new List<MediaItem>();
        long lastId = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = _repo.GetUnscannedMediaForPets(limit: 5000, afterId: lastId);
            if (batch.Count == 0) break;
            all.AddRange(batch);
            lastId = batch[^1].Id;
            if (batch.Count < 5000) break;
        }
        return all;
    }

    private List<MediaItem> LoadAllUnscannedForFaces(CancellationToken ct)
    {
        var all = new List<MediaItem>();
        long lastId = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = _repo.GetUnscannedMediaForFaces(limit: 5000, afterId: lastId);
            if (batch.Count == 0) break;
            all.AddRange(batch);
            lastId = batch[^1].Id;
            if (batch.Count < 5000) break;
        }
        return all;
    }

    private MagickImage? LoadImageForAi(MediaItem item, out bool transientIoMissing)
    {
        transientIoMissing = false;

        // Ưu tiên tuyệt đối thumbnail WebP (~20 KB, đã xoay chuẩn EXIF, áp dụng chung cho Ảnh + Live Photo + Video!)
        if (!string.IsNullOrWhiteSpace(item.ThumbnailRelativePath))
        {
            string thumbFull = _paths.ToFullPath(item.ThumbnailRelativePath);
            if (File.Exists(thumbFull))
            {
                return new MagickImage(thumbFull);
            }
        }

        // Fallback cho ảnh chưa có thumbnail (ví dụ ảnh vừa đồng bộ từ điện thoại đang chờ worker tạo thumb)
        if (item.MediaType != MediaKind.Video)
        {
            string origFull = _paths.ToFullPath(item.RelativePath);
            if (File.Exists(origFull))
            {
                var img = new MagickImage(origFull);
                img.AutoOrient();
                if (img.Width > 640 || img.Height > 640)
                    img.Resize(new MagickGeometry(640, 640) { IgnoreAspectRatio = false });
                return img;
            }
            transientIoMissing = true;
            return null;
        }

        // Video chưa kịp sinh thumbnail (ví dụ PhoneStore.Thumbnail đang xử lý nền) -> chờ quét bù ở đợt sau
        transientIoMissing = true;
        return null;
    }

    private static byte[] ExtractRgbBytes(MagickImage img, out int w, out int h)
    {
        w = (int)img.Width;
        h = (int)img.Height;
        using var pixels = img.GetPixelsUnsafe();
        return pixels.ToByteArray(PixelMapping.RGB) ?? Array.Empty<byte>();
    }

    private string? SaveFaceAvatar(MagickImage sourceImg, DetectedFace face, long faceId)
    {
        try
        {
            int imgW = (int)sourceImg.Width;
            int imgH = (int)sourceImg.Height;

            // Nở khung 38% đều 4 phía thành hình vuông để lấy trọn đầu/tóc tự nhiên như Google Photos
            float cx = (face.X1 + face.X2) * 0.5f;
            float cy = (face.Y1 + face.Y2) * 0.5f - face.Height * 0.06f;
            float side = Math.Max(face.Width, face.Height) * 1.65f;

            int cropSize = Math.Clamp((int)Math.Round(side), 24, Math.Min(imgW, imgH));
            int x = Math.Clamp((int)Math.Round(cx - cropSize * 0.5f), 0, Math.Max(0, imgW - cropSize));
            int y = Math.Clamp((int)Math.Round(cy - cropSize * 0.5f), 0, Math.Max(0, imgH - cropSize));

            using var clone = (MagickImage)sourceImg.Clone();
            clone.Crop(new MagickGeometry(x, y, (uint)cropSize, (uint)cropSize));
            clone.ResetPage();
            clone.Resize(new MagickGeometry(144, 144) { IgnoreAspectRatio = true });
            clone.Format = MagickFormat.WebP;
            clone.Quality = 82;

            string rel = $"thumbnails/faces/face_{faceId}.webp";
            string full = _paths.ToFullPath(rel);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            clone.Write(full);
            return rel;
        }
        catch
        {
            return null;
        }
    }

    private static float[] NormalizeDoubleToFloat(double[] sum)
    {
        double normSq = 0;
        for (int i = 0; i < sum.Length; i++)
            normSq += sum[i] * sum[i];
        double norm = Math.Sqrt(normSq);
        var res = new float[sum.Length];
        if (norm < 1e-12)
            return res;
        for (int i = 0; i < sum.Length; i++)
            res[i] = (float)(sum[i] / norm);
        return res;
    }

    private void Publish(AiScanProgress p)
    {
        lock (_sync)
            _latestProgress = p;
        ProgressChanged?.Invoke(p);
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
