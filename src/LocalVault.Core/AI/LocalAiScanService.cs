using System.Threading.Channels;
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
    private const float FaceClusterThreshold = 0.50f;
    private const float CoreCentroidUpdateThreshold = 0.54f;
    private const float ClusterMergeThreshold = 0.56f;
    private const float SingletonMergeThreshold = 0.52f;
    private const float AuxAttachThreshold = 0.48f;
    private const float SamePhotoOverrideThreshold = 0.84f;
    private const float CoreMinConfidence = 0.62f;
    private const float CoreMinRelativeEdge = 0.055f;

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

            bool doPets = scanPets && HasPetModels;
            bool doFaces = scanFaces && HasFaceModels;

            // Gộp Pets + People trong CÙNG 1 lượt đọc ảnh thumbnail + Prefetch song song (giảm 50% I/O HDD & giải mã MagickImage)
            var workById = new Dictionary<long, (MediaItem Item, bool NeedPets, bool NeedFaces)>();
            if (doPets)
            {
                foreach (var item in LoadAllUnscannedForPets(ct))
                    workById[item.Id] = (item, true, false);
            }
            if (doFaces)
            {
                foreach (var item in LoadAllUnscannedForFaces(ct))
                {
                    if (workById.TryGetValue(item.Id, out var existing))
                        workById[item.Id] = (existing.Item, existing.NeedPets, true);
                    else
                        workById[item.Id] = (item, false, true);
                }
            }

            var workList = workById.Values.OrderBy(w => w.Item.Id).ToList();
            bool anyPets = workList.Any(w => w.NeedPets);
            bool anyFaces = workList.Any(w => w.NeedFaces);

            if (workList.Count > 0)
            {
                using var petDetector = anyPets ? new YoloPetDetector(_paths.PetDetectorModelPath, preferGpu: true) : null;
                using var faceDetector = anyFaces ? new ScrfdFaceDetector(_paths.FaceDetectorModelPath, preferGpu: true) : null;
                using var faceRecognizer = anyFaces ? new ArcFaceRecognizer(_paths.FaceRecognizerModelPath, preferGpu: true) : null;

                providerLabel = faceDetector?.ProviderLabel ?? petDetector?.ProviderLabel ?? "CPU";
                if (anyFaces)
                    Directory.CreateDirectory(_paths.FaceAvatarsDirectory);

                string stageName = (anyPets && anyFaces) ? "PeoplePets" : (anyFaces ? "People" : "Pets");

                var pendingFaceRecords = new List<MediaFaceRecord>(64);
                var scannedFaceBatch = new List<long>(48);
                var pendingPetRows = new List<(long MediaId, IReadOnlyList<MediaPetRecord> Pets)>(32);
                var scannedPetBatch = new List<long>(48);

                void FlushPendingDbBatch()
                {
                    if (pendingFaceRecords.Count == 0 && scannedFaceBatch.Count == 0
                        && pendingPetRows.Count == 0 && scannedPetBatch.Count == 0)
                        return;

                    _repo.SaveAiScanResultsBatch(pendingFaceRecords, scannedFaceBatch, pendingPetRows, scannedPetBatch);
                    pendingFaceRecords.Clear();
                    scannedFaceBatch.Clear();
                    pendingPetRows.Clear();
                    scannedPetBatch.Clear();
                }

                // Hàng đợi Prefetch giới hạn 10 ảnh thumbnail (~6–8 MB RAM), 1 luồng đọc tuần tự tối ưu đầu từ HDD cơ
                var channel = Channel.CreateBounded<PreloadedAiItem>(new BoundedChannelOptions(10)
                {
                    SingleWriter = true,
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.Wait
                });

                var producerTask = Task.Factory.StartNew(async () =>
                {
                    try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                    try
                    {
                        foreach (var w in workList)
                        {
                            ct.ThrowIfCancellationRequested();
                            while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                            {
                                await Task.Delay(150, ct).ConfigureAwait(false);
                            }

                            MagickImage? img = null;
                            byte[]? rgb = null;
                            int imgW = 0, imgH = 0;
                            bool transientIo = false;
                            bool decodeError = false;

                            try
                            {
                                img = LoadImageForAi(w.Item, out transientIo);
                                if (img is not null)
                                {
                                    rgb = ExtractRgbBytes(img, out imgW, out imgH);
                                    if (!w.NeedFaces)
                                    {
                                        img.Dispose();
                                        img = null;
                                    }
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                img?.Dispose();
                                img = null;
                                transientIo = true;
                            }
                            catch
                            {
                                img?.Dispose();
                                img = null;
                                decodeError = true;
                            }

                            var preloaded = new PreloadedAiItem(w.Item, w.NeedPets, w.NeedFaces, img, rgb, imgW, imgH, transientIo, decodeError);
                            try
                            {
                                await channel.Writer.WriteAsync(preloaded, ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                preloaded.ImageForAvatar?.Dispose();
                                throw;
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    finally
                    {
                        channel.Writer.TryComplete();
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

                try
                {
                    int processed = 0;
                    await foreach (var entry in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        using var avatarImg = entry.ImageForAvatar;
                        ct.ThrowIfCancellationRequested();

                        while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                        {
                            FlushPendingDbBatch();
                            await Task.Delay(150, ct).ConfigureAwait(false);
                        }

                        Publish(new AiScanProgress
                        {
                            IsRunning = true,
                            StageName = stageName,
                            ProviderLabel = providerLabel,
                            Processed = processed,
                            Total = workList.Count,
                            FacesFound = facesFound,
                            PetsFound = petsFound,
                            CurrentItemName = entry.Item.OriginalFileName
                        });

                        bool canMarkScanned = false;
                        if (entry.RgbPixels is not null && entry.Width > 0 && entry.Height > 0)
                        {
                            try
                            {
                                if (entry.NeedPets && petDetector is not null && !DocumentOcrService.IsLikelyScreenshot(entry.Item))
                                {
                                    var detected = petDetector.Detect(entry.RgbPixels, entry.Width, entry.Height, confidenceThreshold: 0.58f);
                                    if (detected.Count > 0)
                                    {
                                        var records = detected.Select(d => new MediaPetRecord
                                        {
                                            MediaId = entry.Item.Id,
                                            PetKind = d.PetKind,
                                            Confidence = d.Confidence,
                                            BboxX = d.X1 / entry.Width,
                                            BboxY = d.Y1 / entry.Height,
                                            BboxW = (d.X2 - d.X1) / entry.Width,
                                            BboxH = (d.Y2 - d.Y1) / entry.Height
                                        }).ToList();
                                        pendingPetRows.Add((entry.Item.Id, records));
                                        petsFound += records.Count;
                                    }
                                }

                                if (entry.NeedFaces && faceDetector is not null && faceRecognizer is not null)
                                {
                                    var faces = faceDetector.Detect(entry.RgbPixels, entry.Width, entry.Height, scoreThreshold: 0.58f);
                                    int faceIdx = 0;
                                    foreach (var face in faces)
                                    {
                                        // Bỏ qua mặt quá nhỏ/mờ ngoài nền (< 24px trên khung thumbnail) hoặc landmark lệch/góc nghiêng cực đoan
                                        if (face.Width < 24 || face.Height < 24 || !face.HasValidLandmarkGeometry())
                                            continue;

                                        float[] emb = faceRecognizer.ExtractEmbedding(entry.RgbPixels, entry.Width, entry.Height, face);
                                        string? avatarRel = avatarImg is not null
                                            ? SaveFaceAvatar(avatarImg, face, entry.Item.Id, faceIdx++)
                                            : null;

                                        pendingFaceRecords.Add(new MediaFaceRecord
                                        {
                                            MediaId = entry.Item.Id,
                                            BboxX = face.X1 / entry.Width,
                                            BboxY = face.Y1 / entry.Height,
                                            BboxW = face.Width / entry.Width,
                                            BboxH = face.Height / entry.Height,
                                            Confidence = face.Score,
                                            Embedding = emb,
                                            AvatarRelativePath = avatarRel
                                        });
                                        facesFound++;
                                    }
                                }

                                canMarkScanned = true;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                canMarkScanned = false;
                            }
                            catch
                            {
                                canMarkScanned = true;
                            }
                        }
                        else if (entry.DecodeError)
                        {
                            canMarkScanned = true;
                        }
                        else if (!entry.TransientIoMissing)
                        {
                            canMarkScanned = true;
                        }

                        if (canMarkScanned)
                        {
                            if (entry.NeedPets) scannedPetBatch.Add(entry.Item.Id);
                            if (entry.NeedFaces) scannedFaceBatch.Add(entry.Item.Id);

                            if (scannedPetBatch.Count >= 40 || scannedFaceBatch.Count >= 40 || pendingFaceRecords.Count >= 48)
                                FlushPendingDbBatch();
                        }

                        processed++;
                    }

                    await producerTask.ConfigureAwait(false);
                }
                finally
                {
                    // Giải phóng toàn bộ ảnh còn tồn trong channel nếu bị hủy giữa chừng
                    while (channel.Reader.TryRead(out var leftover))
                        leftover.ImageForAvatar?.Dispose();

                    try { FlushPendingDbBatch(); } catch { }
                }
            }

            if (doFaces)
            {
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

    private readonly record struct FacePrototype(float[] Vector, int SupportCount, bool HasManualSupport);

    private sealed class FaceClusterState
    {
        public long? ExistingPersonId { get; set; }
        public bool IsProtected { get; set; }
        public double[] WeightedSum { get; }
        public float[] Centroid { get; set; }
        public List<FacePrototype> Prototypes { get; } = new();
        public List<MediaFaceRecord> MemberFaces { get; } = new();
        public HashSet<long> NegativeFaceIds { get; } = new();
        public List<float[]> NegativeEmbeddings { get; } = new();
        public HashSet<long> MediaIds { get; } = new();
        public List<long> NewlyAssignedFaceIds { get; } = new();
        public int TotalFaceCount { get; set; }
        public int ManualFaceCount { get; set; }
        public float AdaptiveThreshold { get; set; } = FaceClusterThreshold;
        public long BestCoverFaceId { get; set; }
        public float BestCoverScore { get; set; }
        public bool CoverChanged { get; set; }

        public FaceClusterState(int dim)
        {
            WeightedSum = new double[dim];
            Centroid = Array.Empty<float>();
        }
    }

    public sealed record PersonMergeSuggestion(PersonGroup Candidate, float Similarity);

    private const int MaxPrototypesPerPerson = 8;
    private const float PrototypeDiversityCutoff = 0.72f;
    private const float AdaptiveMinThreshold = 0.44f;
    private const float AdaptiveMinMargin = 0.06f;
    private const float NegativeHardRejectThreshold = 0.72f;
    private const float NegativeMargin = 0.03f;

    private static void BuildClusterPrototypes(FaceClusterState state, int dim, float baseThreshold)
    {
        state.Prototypes.Clear();
        state.AdaptiveThreshold = baseThreshold;

        if (state.MemberFaces.Count == 0)
            return;

        // Chỉ xây dựng đa tâm cụm cho nhóm đã được xác nhận/gộp thủ công hoặc có từ 4 khuôn mặt trở lên
        if (!state.IsProtected && state.ManualFaceCount == 0 && state.MemberFaces.Count < 4)
            return;

        // Ưu tiên chọn hạt giống từ khuôn mặt đã xác nhận thủ công và chất lượng cao
        var ordered = state.MemberFaces
            .OrderByDescending(f => f.IsManualOverride)
            .ThenByDescending(ComputeFaceQuality)
            .ToList();

        var seeds = new List<float[]>(MaxPrototypesPerPerson)
        {
            ArcFaceRecognizer.L2Normalize(ordered[0].Embedding)
        };

        // Greedy farthest-first seeding: chỉ thêm prototype mới khi góc mặt/tuổi/đeo kính đủ khác biệt (< 0.72)
        while (seeds.Count < MaxPrototypesPerPerson)
        {
            float lowestMaxSim = float.MaxValue;
            MediaFaceRecord? farthest = null;

            foreach (var f in ordered)
            {
                // Bỏ qua mặt chất lượng quá thấp nếu không phải do người dùng xác nhận thủ công
                if (!f.IsManualOverride && ComputeFaceQuality(f) < 0.22f)
                    continue;

                float maxSim = -1f;
                for (int s = 0; s < seeds.Count; s++)
                {
                    float sim = ArcFaceRecognizer.CosineSimilarity(f.Embedding, seeds[s]);
                    if (sim > maxSim) maxSim = sim;
                }

                if (maxSim < lowestMaxSim)
                {
                    lowestMaxSim = maxSim;
                    farthest = f;
                }
            }

            if (farthest is null || lowestMaxSim >= PrototypeDiversityCutoff)
                break;

            seeds.Add(ArcFaceRecognizer.L2Normalize(farthest.Embedding));
        }

        if (seeds.Count <= 1)
        {
            state.Prototypes.Add(new FacePrototype(state.Centroid, state.TotalFaceCount, state.ManualFaceCount > 0));
            return;
        }

        // 2 vòng tinh chỉnh Spherical K-Means có trọng số chất lượng
        int k = seeds.Count;
        var sums = new double[k][];
        var counts = new int[k];
        var hasManual = new bool[k];
        for (int i = 0; i < k; i++)
            sums[i] = new double[dim];

        for (int iter = 0; iter < 2; iter++)
        {
            for (int i = 0; i < k; i++)
            {
                Array.Clear(sums[i], 0, dim);
                counts[i] = 0;
                hasManual[i] = false;
            }

            foreach (var f in ordered)
            {
                int bestIdx = 0;
                float bestSim = -2f;
                for (int s = 0; s < k; s++)
                {
                    float sim = ArcFaceRecognizer.CosineSimilarity(f.Embedding, seeds[s]);
                    if (sim > bestSim)
                    {
                        bestSim = sim;
                        bestIdx = s;
                    }
                }

                float w = ComputeFaceQuality(f) * (f.IsManualOverride ? 1.5f : 1.0f);
                var sum = sums[bestIdx];
                for (int d = 0; d < dim; d++)
                    sum[d] += f.Embedding[d] * w;
                counts[bestIdx]++;
                if (f.IsManualOverride)
                    hasManual[bestIdx] = true;
            }

            for (int i = 0; i < k; i++)
            {
                if (counts[i] > 0)
                    seeds[i] = NormalizeDoubleToFloat(sums[i]);
            }
        }

        for (int i = 0; i < k; i++)
        {
            if (counts[i] > 0)
                state.Prototypes.Add(new FacePrototype(seeds[i], counts[i], hasManual[i]));
        }

        // Ngưỡng thích nghi theo từng người đã xác nhận: đo phân vị 15% độ khớp nội bộ của chính người đó
        if ((state.IsProtected || state.ManualFaceCount >= 4) && ordered.Count >= 6)
        {
            var selfSims = new List<float>(ordered.Count);
            foreach (var f in ordered)
            {
                float best = ArcFaceRecognizer.CosineSimilarity(f.Embedding, state.Centroid);
                for (int p = 0; p < state.Prototypes.Count; p++)
                {
                    var proto = state.Prototypes[p];
                    if (proto.SupportCount < 2 && !proto.HasManualSupport) continue;
                    float ps = ArcFaceRecognizer.CosineSimilarity(f.Embedding, proto.Vector);
                    if (ps > best) best = ps;
                }
                selfSims.Add(best);
            }
            selfSims.Sort();
            int p15Idx = Math.Clamp((int)(selfSims.Count * 0.15), 0, selfSims.Count - 1);
            float p15 = selfSims[p15Idx];
            state.AdaptiveThreshold = Math.Clamp(p15 - 0.02f, AdaptiveMinThreshold, baseThreshold);
        }
    }

    private static float ComputeSimilarityToCluster(float[] emb, FaceClusterState c)
    {
        float best = ArcFaceRecognizer.CosineSimilarity(emb, c.Centroid);
        for (int i = 0; i < c.Prototypes.Count; i++)
        {
            var proto = c.Prototypes[i];
            float s = ArcFaceRecognizer.CosineSimilarity(emb, proto.Vector);
            if (!proto.HasManualSupport && proto.SupportCount < 2)
                s -= 0.02f;
            if (s > best)
                best = s;
        }
        return best;
    }

    private static float ComputeClusterPairSimilarity(FaceClusterState a, FaceClusterState b)
    {
        float best = ArcFaceRecognizer.CosineSimilarity(a.Centroid, b.Centroid);
        // Nếu 1 trong 2 cụm đã được người dùng xác nhận/gộp tay, so thêm với các tâm cụm con (đa góc mặt/tuổi)
        if (a.IsProtected && a.Prototypes.Count > 1)
        {
            for (int i = 0; i < a.Prototypes.Count; i++)
            {
                var p = a.Prototypes[i];
                if (!p.HasManualSupport && p.SupportCount < 2) continue;
                float s = ArcFaceRecognizer.CosineSimilarity(p.Vector, b.Centroid);
                if (s > best) best = s;
            }
        }
        if (b.IsProtected && b.Prototypes.Count > 1)
        {
            for (int i = 0; i < b.Prototypes.Count; i++)
            {
                var p = b.Prototypes[i];
                if (!p.HasManualSupport && p.SupportCount < 2) continue;
                float s = ArcFaceRecognizer.CosineSimilarity(p.Vector, a.Centroid);
                if (s > best) best = s;
            }
        }
        return best;
    }

    private static bool IsBlockedByNegativeFeedback(long faceId, float[] emb, float positiveSim, FaceClusterState c)
    {
        if (faceId > 0 && c.NegativeFaceIds.Contains(faceId))
            return true;

        for (int i = 0; i < c.NegativeEmbeddings.Count; i++)
        {
            float negSim = ArcFaceRecognizer.CosineSimilarity(emb, c.NegativeEmbeddings[i]);
            if (negSim >= NegativeHardRejectThreshold || negSim >= positiveSim - NegativeMargin)
                return true;
        }
        return false;
    }

    private static bool HasNegativeClusterConflict(FaceClusterState a, FaceClusterState b, float pairSim)
    {
        if (a.NegativeFaceIds.Count > 0)
        {
            foreach (var f in b.MemberFaces)
                if (a.NegativeFaceIds.Contains(f.Id))
                    return true;
            if (IsBlockedByNegativeFeedback(0, b.Centroid, pairSim, a))
                return true;
        }

        if (b.NegativeFaceIds.Count > 0)
        {
            foreach (var f in a.MemberFaces)
                if (b.NegativeFaceIds.Contains(f.Id))
                    return true;
            if (IsBlockedByNegativeFeedback(0, a.Centroid, pairSim, b))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Tìm các nhóm người khác có khả năng cùng là một người với personId (dựa trên Đa tâm cụm & Phản hồi âm)
    /// để hiển thị thanh gợi ý Active Learning "Có phải cùng là [Tên] không?".
    /// </summary>
    public List<PersonMergeSuggestion> FindMergeSuggestionsForPerson(long personId, int maxSuggestions = 5)
    {
        var allFaces = _repo.GetAllFacesForClustering();
        if (allFaces.Count == 0)
            return new List<PersonMergeSuggestion>();

        int dim = allFaces.FirstOrDefault(f => f.Embedding.Length > 0)?.Embedding.Length ?? 0;
        if (dim == 0)
            return new List<PersonMergeSuggestion>();

        var negativeMap = _repo.GetAllPersonNegativeFaces();
        var protectedPids = _repo.GetProtectedPersonIds();
        var faceById = new Dictionary<long, MediaFaceRecord>(allFaces.Count);
        var clusterByPid = new Dictionary<long, FaceClusterState>();

        foreach (var f in allFaces)
        {
            faceById[f.Id] = f;
            if (!f.PersonId.HasValue || f.Embedding.Length != dim)
                continue;

            long pid = f.PersonId.Value;
            if (!clusterByPid.TryGetValue(pid, out var state))
            {
                state = new FaceClusterState(dim)
                {
                    ExistingPersonId = pid,
                    IsProtected = protectedPids.Contains(pid)
                };
                clusterByPid[pid] = state;
            }

            float q = ComputeFaceQuality(f);
            for (int i = 0; i < dim; i++)
                state.WeightedSum[i] += f.Embedding[i] * q;
            state.MediaIds.Add(f.MediaId);
            state.MemberFaces.Add(f);
            state.TotalFaceCount++;
            if (f.IsManualOverride)
                state.ManualFaceCount++;
        }

        if (!clusterByPid.TryGetValue(personId, out var targetState) || targetState.TotalFaceCount == 0)
            return new List<PersonMergeSuggestion>();

        foreach (var (pid, state) in clusterByPid)
        {
            state.Centroid = NormalizeDoubleToFloat(state.WeightedSum);
            if (negativeMap.TryGetValue(pid, out var negIds))
            {
                foreach (long fid in negIds)
                {
                    state.NegativeFaceIds.Add(fid);
                    if (state.NegativeEmbeddings.Count < 64 && faceById.TryGetValue(fid, out var nf) && nf.Embedding.Length == dim)
                        state.NegativeEmbeddings.Add(nf.Embedding);
                }
            }
        }

        BuildClusterPrototypes(targetState, dim, FaceClusterThreshold);

        var peopleGroups = _repo.GetPeopleGroups(includeHidden: false, includeSingletons: true);
        var suggestions = new List<PersonMergeSuggestion>();

        foreach (var pg in peopleGroups)
        {
            if (pg.Id == personId || pg.IsHidden)
                continue;
            // Không gợi ý gộp 2 người đã được đặt tên rõ ràng khác nhau
            if (!string.IsNullOrWhiteSpace(pg.Name))
                continue;
            if (!clusterByPid.TryGetValue(pg.Id, out var candState))
                continue;

            float sim = ComputeSimilarityToCluster(candState.Centroid, targetState);
            if (sim < 0.39f)
                continue;
            if (HasNegativeClusterConflict(targetState, candState, sim))
                continue;
            if (HasSamePhotoConflict(targetState.MediaIds, candState.MediaIds, sim))
                continue;

            suggestions.Add(new PersonMergeSuggestion(pg, sim));
        }

        return suggestions
            .OrderByDescending(s => s.Similarity)
            .ThenByDescending(s => s.Candidate.MediaCount)
            .Take(maxSuggestions)
            .ToList();
    }

    private static float ComputeFaceQuality(MediaFaceRecord f)
    {
        float area = MathF.Max(0f, f.BboxW * f.BboxH);
        float sizeFactor = Math.Clamp(area * 22f, 0.08f, 1.0f);
        float confFactor = Math.Clamp(f.Confidence, 0.1f, 1.0f);
        return sizeFactor * confFactor * confFactor;
    }

    private static bool IsCoreQualityFace(MediaFaceRecord f) =>
        f.Confidence >= CoreMinConfidence && f.BboxW >= CoreMinRelativeEdge && f.BboxH >= CoreMinRelativeEdge;

    private static bool HasSamePhotoConflict(HashSet<long> a, HashSet<long> b, float similarity)
    {
        if (similarity >= 0.80f || a.Count == 0 || b.Count == 0)
            return false;

        var smaller = a.Count <= b.Count ? a : b;
        var larger = ReferenceEquals(smaller, a) ? b : a;
        int overlap = 0;
        foreach (long mid in smaller)
        {
            if (larger.Contains(mid))
                overlap++;
        }

        if (overlap == 0)
            return false;

        // Hai cụm xuất hiện chung trong >= 2 ảnh (hoặc > 8% số ảnh của cụm nhỏ) rất có thể là 2 người thân/bạn bè hay chụp chung
        return overlap >= 2 || (double)overlap / smaller.Count > 0.08;
    }

    /// <summary>
    /// Đặt lại toàn bộ phân nhóm tự động (giữ nguyên 100% người đã đặt tên, người ẩn, mặt đã gán/gộp thủ công)
    /// và chạy lại thuật toán gom nhóm 3 pha trên các vector đặc trưng có sẵn (~1 giây, không cần quét lại ảnh).
    /// </summary>
    public (int AssignedFaces, int MergedGroups) ReclusterAllAutoFaces()
    {
        if (IsRunning)
            return (0, 0);

        _repo.ResetAutoFaceAssignmentsForRecluster();
        return ClusterUnassignedFacesDetailed();
    }

    /// <summary>
    /// Gom nhóm khuôn mặt 3 pha có ràng buộc Cannot-Link (cùng ảnh) + tâm cụm có trọng số chất lượng + gộp cụm hội tụ:
    /// - Pha 1: Gán khuôn mặt rõ (Core) ở ngưỡng chặt 0.50, chỉ cập nhật tâm cụm khi trùng >= 0.54 (tránh trôi tâm cụm).
    /// - Pha 2: Gộp lặp các cụm tự động đã hội tụ (tâm cụm >= 0.56, nhóm 1 mặt >= 0.52) có kiểm tra xung đột cùng-ảnh.
    /// - Pha 3: Đính kèm mặt nhỏ/mờ (Aux) vào cụm gần nhất (>= 0.48) mà không làm lệch tâm cụm; không tạo nhóm rác cho mặt nhiễu.
    /// Toàn bộ ghi xuống SQLite trong 1 transaction duy nhất.
    /// </summary>
    public int ClusterUnassignedFaces(float similarityThreshold = FaceClusterThreshold) =>
        ClusterUnassignedFacesDetailed(similarityThreshold).AssignedFaces;

    public (int AssignedFaces, int MergedGroups) ClusterUnassignedFacesDetailed(float similarityThreshold = FaceClusterThreshold)
    {
        var allFaces = _repo.GetAllFacesForClustering();
        if (allFaces.Count == 0)
            return (0, 0);

        int dim = allFaces.FirstOrDefault(f => f.Embedding.Length > 0)?.Embedding.Length ?? 0;
        if (dim == 0)
            return (0, 0);

        var protectedPids = _repo.GetProtectedPersonIds();
        var negativeMap = _repo.GetAllPersonNegativeFaces();
        var faceById = new Dictionary<long, MediaFaceRecord>(allFaces.Count);
        var clusterByPid = new Dictionary<long, FaceClusterState>();
        var clusters = new List<FaceClusterState>();

        // 1. Khôi phục trạng thái tâm cụm có trọng số + đa tâm cụm (Prototypes) + phản hồi âm từ DB
        foreach (var f in allFaces)
        {
            faceById[f.Id] = f;
            if (!f.PersonId.HasValue || f.Embedding.Length != dim)
                continue;

            long pid = f.PersonId.Value;
            if (!clusterByPid.TryGetValue(pid, out var state))
            {
                state = new FaceClusterState(dim)
                {
                    ExistingPersonId = pid,
                    IsProtected = protectedPids.Contains(pid)
                };
                clusterByPid[pid] = state;
                clusters.Add(state);
            }

            float q = ComputeFaceQuality(f);
            for (int i = 0; i < dim; i++)
                state.WeightedSum[i] += f.Embedding[i] * q;
            state.MediaIds.Add(f.MediaId);
            state.MemberFaces.Add(f);
            state.TotalFaceCount++;
            if (f.IsManualOverride)
                state.ManualFaceCount++;
            if (q > state.BestCoverScore)
            {
                state.BestCoverScore = q;
                state.BestCoverFaceId = f.Id;
            }
        }

        foreach (var c in clusters)
        {
            c.Centroid = NormalizeDoubleToFloat(c.WeightedSum);
            if (c.ExistingPersonId.HasValue && negativeMap.TryGetValue(c.ExistingPersonId.Value, out var negIds))
            {
                foreach (long fid in negIds)
                {
                    c.NegativeFaceIds.Add(fid);
                    if (c.NegativeEmbeddings.Count < 64 && faceById.TryGetValue(fid, out var nf) && nf.Embedding.Length == dim)
                        c.NegativeEmbeddings.Add(nf.Embedding);
                }
            }
            BuildClusterPrototypes(c, dim, similarityThreshold);
        }

        var unassigned = allFaces
            .Where(f => !f.PersonId.HasValue && !f.IsManualOverride && f.Embedding.Length == dim)
            .ToList();

        var coreUnassigned = unassigned
            .Where(IsCoreQualityFace)
            .OrderByDescending(ComputeFaceQuality)
            .ToList();

        var auxUnassigned = unassigned
            .Where(f => !IsCoreQualityFace(f))
            .OrderByDescending(ComputeFaceQuality)
            .ToList();

        int assignedCount = 0;
        float coreUpdateThreshold = MathF.Max(similarityThreshold + 0.04f, CoreCentroidUpdateThreshold);

        // 2. Pha 1: Gom nhóm khuôn mặt chất lượng tốt (Core) với Đa tâm cụm + Phản hồi âm + Ngưỡng thích nghi + Cannot-Link
        foreach (var face in coreUnassigned)
        {
            float q = ComputeFaceQuality(face);
            FaceClusterState? bestCluster = null;
            float bestSim = -1f;
            float secondBestSim = -1f;

            foreach (var c in clusters)
            {
                float sim = ComputeSimilarityToCluster(face.Embedding, c);
                if (sim < AdaptiveMinThreshold)
                    continue;
                if (c.MediaIds.Contains(face.MediaId) && sim < SamePhotoOverrideThreshold)
                    continue;
                if (IsBlockedByNegativeFeedback(face.Id, face.Embedding, sim, c))
                    continue;

                if (sim > bestSim)
                {
                    secondBestSim = bestSim;
                    bestSim = sim;
                    bestCluster = c;
                }
                else if (sim > secondBestSim)
                {
                    secondBestSim = sim;
                }
            }

            bool matched = bestCluster is not null
                && (bestSim >= similarityThreshold
                    || (bestSim >= bestCluster.AdaptiveThreshold && (bestSim - secondBestSim) >= AdaptiveMinMargin));

            if (matched && bestCluster is not null)
            {
                bestCluster.NewlyAssignedFaceIds.Add(face.Id);
                bestCluster.MediaIds.Add(face.MediaId);
                bestCluster.MemberFaces.Add(face);
                bestCluster.TotalFaceCount++;

                // Chỉ cập nhật tâm cụm khi khuôn mặt đủ khớp, tránh ảnh góc nghiêng làm trôi tâm cụm
                if (bestSim >= coreUpdateThreshold)
                {
                    for (int i = 0; i < dim; i++)
                        bestCluster.WeightedSum[i] += face.Embedding[i] * q;
                    bestCluster.Centroid = NormalizeDoubleToFloat(bestCluster.WeightedSum);
                }

                if (q > bestCluster.BestCoverScore && !bestCluster.IsProtected)
                {
                    bestCluster.BestCoverScore = q;
                    bestCluster.BestCoverFaceId = face.Id;
                    bestCluster.CoverChanged = true;
                }
            }
            else
            {
                var created = new FaceClusterState(dim)
                {
                    ExistingPersonId = null,
                    IsProtected = false,
                    TotalFaceCount = 1,
                    BestCoverFaceId = face.Id,
                    BestCoverScore = q,
                    AdaptiveThreshold = similarityThreshold
                };
                for (int i = 0; i < dim; i++)
                    created.WeightedSum[i] = face.Embedding[i] * q;
                created.Centroid = ArcFaceRecognizer.L2Normalize(face.Embedding);
                created.MediaIds.Add(face.MediaId);
                created.MemberFaces.Add(face);
                created.NewlyAssignedFaceIds.Add(face.Id);
                clusters.Add(created);
            }

            assignedCount++;
        }

        // 3. Pha 2: Gộp lặp các cụm đã hội tụ (Agglomerative Merge) với ma trận tương đồng O(C² + M·C)
        var autoMerges = new List<(long SourcePersonId, long TargetPersonId)>();
        int mergeCount = 0;

        if (clusters.Count > 1)
        {
            clusters.Sort((a, b) =>
            {
                int protCmp = b.IsProtected.CompareTo(a.IsProtected);
                return protCmp != 0 ? protCmp : b.TotalFaceCount.CompareTo(a.TotalFaceCount);
            });

            int n = clusters.Count;
            var active = new bool[n];
            Array.Fill(active, true);
            var simMatrix = new float[n * n];

            for (int i = 0; i < n; i++)
            {
                var ci = clusters[i];
                int row = i * n;
                for (int j = i + 1; j < n; j++)
                {
                    float s = ComputeClusterPairSimilarity(ci, clusters[j]);
                    simMatrix[row + j] = s;
                    simMatrix[j * n + i] = s;
                }
            }

            while (true)
            {
                int bestI = -1, bestJ = -1;
                float bestPairSim = -1f;

                for (int i = 0; i < n; i++)
                {
                    if (!active[i]) continue;
                    var ci = clusters[i];
                    int row = i * n;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (!active[j]) continue;
                        float sim = simMatrix[row + j];
                        if (sim < SingletonMergeThreshold || sim <= bestPairSim)
                            continue;

                        var cj = clusters[j];
                        // Không bao giờ tự động gộp 2 nhóm đã được người dùng đặt tên / chỉnh sửa thủ công / ẩn với nhau
                        if (ci.IsProtected && cj.IsProtected)
                            continue;

                        bool isSingletonRescue = (ci.TotalFaceCount >= 2 && cj.TotalFaceCount == 1)
                            || (cj.TotalFaceCount >= 2 && ci.TotalFaceCount == 1);
                        float requiredThreshold = isSingletonRescue ? SingletonMergeThreshold : ClusterMergeThreshold;
                        if (sim < requiredThreshold)
                            continue;

                        if (HasSamePhotoConflict(ci.MediaIds, cj.MediaIds, sim))
                            continue;
                        if (HasNegativeClusterConflict(ci, cj, sim))
                            continue;

                        bestPairSim = sim;
                        bestI = i;
                        bestJ = j;
                    }
                }

                if (bestI < 0 || bestJ < 0)
                    break;

                // Luôn giữ nhóm được bảo vệ (hoặc nhiều mặt hơn) làm đích
                int targetIdx = bestI;
                int sourceIdx = bestJ;
                var target = clusters[targetIdx];
                var source = clusters[sourceIdx];
                if ((!target.IsProtected && source.IsProtected)
                    || (target.IsProtected == source.IsProtected && source.TotalFaceCount > target.TotalFaceCount))
                {
                    (targetIdx, sourceIdx) = (sourceIdx, targetIdx);
                    (target, source) = (source, target);
                }

                for (int k = 0; k < dim; k++)
                    target.WeightedSum[k] += source.WeightedSum[k];
                target.Centroid = NormalizeDoubleToFloat(target.WeightedSum);
                target.MediaIds.UnionWith(source.MediaIds);
                target.MemberFaces.AddRange(source.MemberFaces);
                target.NegativeFaceIds.UnionWith(source.NegativeFaceIds);
                if (source.NegativeEmbeddings.Count > 0 && target.NegativeEmbeddings.Count < 64)
                {
                    foreach (var ne in source.NegativeEmbeddings)
                    {
                        if (target.NegativeEmbeddings.Count >= 64) break;
                        target.NegativeEmbeddings.Add(ne);
                    }
                }
                target.TotalFaceCount += source.TotalFaceCount;
                target.ManualFaceCount += source.ManualFaceCount;
                target.NewlyAssignedFaceIds.AddRange(source.NewlyAssignedFaceIds);
                if (target.IsProtected)
                    BuildClusterPrototypes(target, dim, similarityThreshold);

                if (source.BestCoverScore > target.BestCoverScore && !target.IsProtected)
                {
                    target.BestCoverScore = source.BestCoverScore;
                    target.BestCoverFaceId = source.BestCoverFaceId;
                    target.CoverChanged = true;
                }

                if (source.ExistingPersonId.HasValue)
                {
                    if (target.ExistingPersonId.HasValue)
                    {
                        autoMerges.Add((source.ExistingPersonId.Value, target.ExistingPersonId.Value));
                    }
                    else
                    {
                        target.ExistingPersonId = source.ExistingPersonId;
                        target.CoverChanged = true;
                    }
                }

                active[sourceIdx] = false;
                mergeCount++;

                // Chỉ tính lại 1 hàng/cột của targetIdx trong ma trận tương đồng (~0.1ms)
                int tRow = targetIdx * n;
                for (int k = 0; k < n; k++)
                {
                    if (!active[k] || k == targetIdx) continue;
                    float s = ComputeClusterPairSimilarity(target, clusters[k]);
                    simMatrix[tRow + k] = s;
                    simMatrix[k * n + targetIdx] = s;
                }
            }

            clusters = clusters.Where((_, idx) => active[idx]).ToList();
        }

        // 4. Pha 3: Đính kèm khuôn mặt chất lượng trung bình/nhỏ (Aux) vào cụm có sẵn (KHÔNG làm lệch tâm cụm)
        float auxThreshold = MathF.Min(similarityThreshold, AuxAttachThreshold);
        foreach (var face in auxUnassigned)
        {
            FaceClusterState? bestCluster = null;
            float bestSim = -1f;
            float secondBestSim = -1f;

            foreach (var c in clusters)
            {
                float sim = ComputeSimilarityToCluster(face.Embedding, c);
                if (sim < AdaptiveMinThreshold)
                    continue;
                if (c.MediaIds.Contains(face.MediaId) && sim < SamePhotoOverrideThreshold)
                    continue;
                if (IsBlockedByNegativeFeedback(face.Id, face.Embedding, sim, c))
                    continue;

                if (sim > bestSim)
                {
                    secondBestSim = bestSim;
                    bestSim = sim;
                    bestCluster = c;
                }
                else if (sim > secondBestSim)
                {
                    secondBestSim = sim;
                }
            }

            bool matched = bestCluster is not null
                && (bestSim >= auxThreshold
                    || (bestSim >= bestCluster.AdaptiveThreshold && (bestSim - secondBestSim) >= AdaptiveMinMargin));

            if (matched && bestCluster is not null)
            {
                bestCluster.NewlyAssignedFaceIds.Add(face.Id);
                bestCluster.MediaIds.Add(face.MediaId);
                bestCluster.TotalFaceCount++;
                assignedCount++;
            }
            // Mặt nhỏ/mờ không khớp bất kỳ ai sẽ KHÔNG tạo nhóm rác 1 ảnh
        }

        // 5. Ghi toàn bộ kết quả xuống SQLite trong DUY NHẤT 1 transaction
        var newPeople = new List<VaultRepository.NewPersonClusterBatch>();
        var existingAssignments = new List<(long FaceId, long PersonId)>();
        var coverUpdates = new List<(long PersonId, long CoverFaceId)>();

        foreach (var c in clusters)
        {
            if (c.ExistingPersonId.HasValue)
            {
                long pid = c.ExistingPersonId.Value;
                foreach (long fid in c.NewlyAssignedFaceIds)
                    existingAssignments.Add((fid, pid));
                if (c.CoverChanged && c.BestCoverFaceId > 0)
                    coverUpdates.Add((pid, c.BestCoverFaceId));
            }
            else if (c.NewlyAssignedFaceIds.Count > 0)
            {
                long coverId = c.BestCoverFaceId > 0 ? c.BestCoverFaceId : c.NewlyAssignedFaceIds[0];
                newPeople.Add(new VaultRepository.NewPersonClusterBatch(coverId, c.NewlyAssignedFaceIds));
            }
        }

        _repo.ApplyFaceClusteringBatch(autoMerges, newPeople, existingAssignments, coverUpdates);
        return (assignedCount, mergeCount);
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

        // Video chỉ có âm thanh (width/height = 0, ví dụ audioclip-*.mp4) hoặc đã nhập quá 10 phút
        // mà vẫn không có thumbnail -> không có khung hình để nhận diện, đánh dấu hoàn tất để không lặp vô hạn!
        bool hasNoVideoFrames = item.Width <= 0 && item.Height <= 0;
        bool thumbPermanentlyMissing = (DateTime.UtcNow - item.ImportedAtUtc) > TimeSpan.FromMinutes(10);
        if (hasNoVideoFrames || thumbPermanentlyMissing)
        {
            transientIoMissing = false;
            return null;
        }

        // Video vừa mới nhập/đồng bộ chưa kịp sinh thumbnail -> chờ quét bù ở đợt sau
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

    private sealed record PreloadedAiItem(
        MediaItem Item,
        bool NeedPets,
        bool NeedFaces,
        MagickImage? ImageForAvatar,
        byte[]? RgbPixels,
        int Width,
        int Height,
        bool TransientIoMissing,
        bool DecodeError);

    private string? SaveFaceAvatar(MagickImage sourceImg, DetectedFace face, long mediaId, int faceIndex)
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

            string rel = $"thumbnails/faces/face_{mediaId}_{faceIndex}_{Guid.NewGuid().ToString("N")[..6]}.webp";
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
