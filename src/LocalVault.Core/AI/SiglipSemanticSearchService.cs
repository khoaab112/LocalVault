using System.Collections.Concurrent;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using ImageMagick;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace LocalVault.Core.AI;

public sealed class SemanticIndexProgress
{
    public bool IsRunning { get; init; }
    public string StageName { get; init; } = string.Empty; // "Indexing", "Done", "Cancelled", "Failed"
    public int Processed { get; init; }
    public int Total { get; init; }
    public int IndexedCount { get; init; }
    public string CurrentItemName { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }

    public double ProgressPercent => Total > 0 ? Math.Clamp((double)Processed / Total * 100.0, 0.0, 100.0) : 0.0;
}

public sealed record SemanticSearchHit(long MediaId, float Score);

/// <summary>
/// Dịch vụ Tìm kiếm ngữ nghĩa song ngữ Việt–Anh 100% Offline bằng Google SigLIP 2 (siglip2-base-patch16-224 int8):
/// - Hỗ trợ tự nhiên tiếng Việt (có dấu & không dấu) và tiếng Anh qua Gemma SentencePiece tokenizer (4 MB)
/// - Tách rời vision_model_int8.onnx (~90 MB, chỉ nạp khi lập chỉ mục từ thumbnail WebP rồi giải phóng ngay)
///   và text_model_int8.onnx (~270 MB, chỉ nạp khi người dùng tìm kiếm) -> dùng 0 MB VRAM GPU, an toàn mọi máy
/// - So khớp vector 768 chiều bằng SIMD TensorPrimitives.Dot (~8ms / 100.000 ảnh)
/// </summary>
public sealed class SiglipSemanticSearchService : IDisposable
{
    public const string ModelId = "siglip2-base-p16-224-int8";
    public const int ImageSize = 224;
    public const int MaxTextLength = 64;
    private const int PadTokenId = 0;
    private const int EosTokenId = 1;

    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;
    private readonly object _indexSync = new();
    private readonly object _textSync = new();
    private readonly object _cacheSync = new();

    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private SemanticIndexProgress _latestProgress = new();

    private InferenceSession? _textSession;
    private SentencePieceTokenizer? _tokenizer;
    private Dictionary<long, (bool IsLocked, float[] Vec)>? _embeddingCache;
    private bool _disposed;

    public event Action<SemanticIndexProgress>? ProgressChanged;
    public event Action<SemanticIndexProgress>? IndexCompleted;

    public bool HasModels =>
        File.Exists(_paths.SemanticVisionModelPath)
        && File.Exists(_paths.SemanticTextModelPath)
        && File.Exists(_paths.SemanticTokenizerPath);

    public bool IsIndexing
    {
        get
        {
            lock (_indexSync)
                return _activeTask is { IsCompleted: false };
        }
    }

    public SemanticIndexProgress LatestProgress
    {
        get
        {
            lock (_indexSync)
                return _latestProgress;
        }
    }

    private readonly Func<bool>? _shouldYieldForUi;

    public SiglipSemanticSearchService(VaultPaths paths, VaultRepository repo, Func<bool>? shouldYieldForUi = null)
    {
        _paths = paths;
        _repo = repo;
        _shouldYieldForUi = shouldYieldForUi;
    }

    public (int IndexedCount, int TotalActiveCount) GetIndexCounts() =>
        _repo.GetSemanticIndexCounts(ModelId);

    public bool TryStartIndex(bool reindexAll = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!HasModels)
            return false;

        lock (_indexSync)
        {
            if (_activeTask is { IsCompleted: false })
                return false;

            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            var ct = _activeCts.Token;

            _activeTask = Task.Factory.StartNew(
                () => RunIndexLoop(reindexAll, ct),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return true;
        }
    }

    public void CancelIndex()
    {
        lock (_indexSync)
            _activeCts?.Cancel();
    }

    public void InvalidateCache()
    {
        lock (_cacheSync)
            _embeddingCache = null;
    }

    /// <summary>
    /// Lập chỉ mục đồng bộ một tệp media cụ thể (dùng cho test hoặc gọi trực tiếp).
    /// </summary>
    public int IndexItemsSynchronously(IReadOnlyList<MediaItem> items, CancellationToken ct = default)
    {
        if (!HasModels || items.Count == 0)
            return 0;

        var (visionSession, _) = OnnxSessionFactory.Create(_paths.SemanticVisionModelPath, preferGpu: false);
        using (visionSession)
        {
            int indexed = 0;
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                string? imgPath = ResolveIndexImagePath(item);
                if (string.IsNullOrEmpty(imgPath))
                    continue;

                float[]? vec = EncodeImage(visionSession, imgPath);
                if (vec is null)
                    continue;

                _repo.SaveSemanticEmbedding(item.Id, ModelId, vec);
                UpsertCacheEntry(item.Id, item.IsLocked, vec);
                indexed++;
            }
            return indexed;
        }
    }

    /// <summary>
    /// Tìm kiếm ngữ nghĩa theo câu mô tả tiếng Việt hoặc tiếng Anh, trả về danh sách mediaId xếp theo độ tương đồng giảm dần.
    /// </summary>
    public List<SemanticSearchHit> Search(
        string query,
        bool onlyLocked = false,
        int topK = 120,
        float minScore = 0.065f)
    {
        if (string.IsNullOrWhiteSpace(query) || !HasModels || _disposed)
            return new List<SemanticSearchHit>();

        float[]? queryVec = EncodeText(query);
        if (queryVec is null || queryVec.Length == 0)
            return new List<SemanticSearchHit>();

        var cache = EnsureEmbeddingCache();
        if (cache.Count == 0)
            return new List<SemanticSearchHit>();

        var hits = new List<SemanticSearchHit>();
        ReadOnlySpan<float> qSpan = queryVec;

        foreach (var kv in cache)
        {
            if (kv.Value.IsLocked != onlyLocked)
                continue;

            float[] imgVec = kv.Value.Vec;
            if (imgVec.Length != qSpan.Length)
                continue;

            float sim = TensorPrimitives.Dot(qSpan, imgVec);
            if (sim >= minScore)
            {
                hits.Add(new SemanticSearchHit(kv.Key, sim));
            }
        }

        hits.Sort((a, b) => b.Score.CompareTo(a.Score));
        if (hits.Count > topK)
            hits.RemoveRange(topK, hits.Count - topK);

        return hits;
    }

    public float[]? EncodeText(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || !HasModels || _disposed)
            return null;

        EnsureTextEncoderLoaded();
        if (_textSession is null || _tokenizer is null)
            return null;

        string normalized = query.Trim().ToLowerInvariant();
        var ids = _tokenizer.EncodeToIds(normalized, addBeginningOfSentence: false, addEndOfSentence: false);

        long[] inputIds = new long[MaxTextLength];
        Array.Fill(inputIds, (long)PadTokenId);

        int copyLen = Math.Min(ids.Count, MaxTextLength - 1);
        for (int i = 0; i < copyLen; i++)
            inputIds[i] = ids[i];
        inputIds[copyLen] = EosTokenId;

        var inputs = new List<NamedOnnxValue>(2);
        var idTensor = new DenseTensor<long>(inputIds, new[] { 1, MaxTextLength });

        lock (_textSync)
        {
            if (_textSession is null)
                return null;

            string idInputName = _textSession.InputMetadata.ContainsKey("input_ids")
                ? "input_ids"
                : _textSession.InputMetadata.Keys.First();
            inputs.Add(NamedOnnxValue.CreateFromTensor(idInputName, idTensor));

            if (_textSession.InputMetadata.ContainsKey("attention_mask"))
            {
                long[] mask = new long[MaxTextLength];
                for (int i = 0; i <= copyLen; i++)
                    mask[i] = 1;
                inputs.Add(NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, new[] { 1, MaxTextLength })));
            }

            using var results = _textSession.Run(inputs);
            float[]? raw = ExtractEmbeddingOutput(results, preferName: "text_embeds");
            return raw is null ? null : L2Normalize(raw);
        }
    }

    public static float[]? PrepareImageTensor(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return null;

        try
        {
            using var img = new MagickImage(imagePath);
            img.AutoOrient();
            img.ColorSpace = ColorSpace.sRGB;
            img.Resize(new MagickGeometry(ImageSize, ImageSize) { IgnoreAspectRatio = true });

            byte[] rgb = img.ToByteArray(MagickFormat.Rgb);
            int pixelCount = ImageSize * ImageSize;
            if (rgb.Length < pixelCount * 3)
                return null;

            float[] chw = new float[3 * pixelCount];
            int rOff = 0;
            int gOff = pixelCount;
            int bOff = pixelCount * 2;
            const float inv = 1.0f / 127.5f;

            for (int i = 0; i < pixelCount; i++)
            {
                int src = i * 3;
                chw[rOff + i] = rgb[src] * inv - 1.0f;
                chw[gOff + i] = rgb[src + 1] * inv - 1.0f;
                chw[bOff + i] = rgb[src + 2] * inv - 1.0f;
            }
            return chw;
        }
        catch
        {
            return null;
        }
    }

    public static float[]? EncodeImage(InferenceSession visionSession, string imagePath)
    {
        float[]? chw = PrepareImageTensor(imagePath);
        if (chw is null)
            return null;

        string inputName = visionSession.InputMetadata.ContainsKey("pixel_values")
            ? "pixel_values"
            : visionSession.InputMetadata.Keys.First();

        return EncodeImageTensor(visionSession, inputName, chw);
    }

    private static float[]? EncodeImageTensor(InferenceSession visionSession, string inputName, float[] chw)
    {
        try
        {
            var tensor = new DenseTensor<float>(chw, new[] { 1, 3, ImageSize, ImageSize });
            using var results = visionSession.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
            float[]? raw = ExtractEmbeddingOutput(results, preferName: "image_embeds");
            return raw is null ? null : L2Normalize(raw);
        }
        catch
        {
            return null;
        }
    }

    private void RunIndexLoop(bool reindexAll, CancellationToken ct)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }

        int indexed = 0;
        int total = 0;

        try
        {
            var targets = _repo.GetUnindexedMediaForSemantic(ModelId, reindexAll);
            total = targets.Count;

            if (total == 0)
            {
                var doneEmpty = new SemanticIndexProgress { IsRunning = false, StageName = "Done", Processed = 0, Total = 0, IndexedCount = 0 };
                PublishProgress(doneEmpty, completed: true);
                return;
            }

            PublishProgress(new SemanticIndexProgress
            {
                IsRunning = true,
                StageName = "Indexing",
                Processed = 0,
                Total = total,
                CurrentItemName = "Đang nạp mô hình SigLIP 2..."
            });

            // Nạp riêng vision_model_int8.onnx (~90 MB) trên CPU (0 MB VRAM GPU) rồi giải phóng ngay sau khi quét xong!
            var (visionSession, _) = OnnxSessionFactory.Create(_paths.SemanticVisionModelPath, preferGpu: false);
            using (visionSession)
            {
                string inputName = visionSession.InputMetadata.ContainsKey("pixel_values")
                    ? "pixel_values"
                    : visionSession.InputMetadata.Keys.First();

                var pendingDbBatch = new List<(long MediaId, string ModelId, float[] Embedding)>(40);
                void FlushSemanticBatch()
                {
                    if (pendingDbBatch.Count == 0)
                        return;
                    _repo.SaveSemanticEmbeddingsBatch(pendingDbBatch);
                    pendingDbBatch.Clear();
                }

                // Hàng đợi Prefetch giới hạn 8 ảnh (~4.8 MB RAM) để giải mã thumbnail song song với suy luận ONNX
                using var prefetch = new BlockingCollection<(MediaItem Item, float[]? Tensor)>(boundedCapacity: 8);
                var producerTask = Task.Factory.StartNew(() =>
                {
                    try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                    try
                    {
                        foreach (var item in targets)
                        {
                            if (ct.IsCancellationRequested)
                                break;
                            while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                                Thread.Sleep(150);
                            if (ct.IsCancellationRequested)
                                break;

                            string? imgPath = ResolveIndexImagePath(item);
                            float[]? tensor = string.IsNullOrEmpty(imgPath) ? null : PrepareImageTensor(imgPath);
                            prefetch.Add((item, tensor), ct);
                        }
                    }
                    catch (OperationCanceledException) { }
                    finally
                    {
                        prefetch.CompleteAdding();
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                int processed = 0;
                try
                {
                    foreach (var (item, tensor) in prefetch.GetConsumingEnumerable(ct))
                    {
                        while (_shouldYieldForUi is not null && _shouldYieldForUi() && !ct.IsCancellationRequested)
                        {
                            FlushSemanticBatch();
                            Thread.Sleep(150);
                        }

                        if (ct.IsCancellationRequested)
                            break;

                        processed++;
                        PublishProgress(new SemanticIndexProgress
                        {
                            IsRunning = true,
                            StageName = "Indexing",
                            Processed = processed,
                            Total = total,
                            IndexedCount = indexed,
                            CurrentItemName = item.OriginalFileName
                        });

                        if (tensor is null)
                            continue;

                        float[]? vec = EncodeImageTensor(visionSession, inputName, tensor);
                        if (vec is null)
                            continue;

                        pendingDbBatch.Add((item.Id, ModelId, vec));
                        UpsertCacheEntry(item.Id, item.IsLocked, vec);
                        indexed++;

                        if (pendingDbBatch.Count >= 32)
                            FlushSemanticBatch();
                    }
                }
                catch (OperationCanceledException)
                {
                    try { FlushSemanticBatch(); } catch { }
                    PublishProgress(new SemanticIndexProgress
                    {
                        IsRunning = false,
                        StageName = "Cancelled",
                        Processed = processed,
                        Total = total,
                        IndexedCount = indexed
                    }, completed: true);
                    return;
                }
                finally
                {
                    try { FlushSemanticBatch(); } catch { }
                    try { producerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
                }

                if (ct.IsCancellationRequested)
                {
                    PublishProgress(new SemanticIndexProgress
                    {
                        IsRunning = false,
                        StageName = "Cancelled",
                        Processed = processed,
                        Total = total,
                        IndexedCount = indexed
                    }, completed: true);
                    return;
                }
            }

            PublishProgress(new SemanticIndexProgress
            {
                IsRunning = false,
                StageName = "Done",
                Processed = total,
                Total = total,
                IndexedCount = indexed
            }, completed: true);
        }
        catch (OperationCanceledException)
        {
            PublishProgress(new SemanticIndexProgress
            {
                IsRunning = false,
                StageName = "Cancelled",
                Processed = indexed,
                Total = total,
                IndexedCount = indexed
            }, completed: true);
        }
        catch (Exception ex)
        {
            PublishProgress(new SemanticIndexProgress
            {
                IsRunning = false,
                StageName = "Failed",
                Processed = indexed,
                Total = total,
                IndexedCount = indexed,
                ErrorMessage = ex.Message
            }, completed: true);
        }
    }

    private string? ResolveIndexImagePath(MediaItem item)
    {
        // Ưu tiên đọc từ thumbnail WebP nhẹ (~15 KB) để bảo vệ ổ HDD cơ & hoạt động cho cả ảnh lẫn video!
        if (!string.IsNullOrWhiteSpace(item.ThumbnailRelativePath))
        {
            string thumbFull = _paths.ToFullPath(item.ThumbnailRelativePath);
            if (File.Exists(thumbFull))
                return thumbFull;
        }

        if (item.MediaType != MediaKind.Video)
        {
            string full = _paths.ToFullPath(item.RelativePath);
            if (File.Exists(full))
                return full;
        }

        return null;
    }

    private void EnsureTextEncoderLoaded()
    {
        if (_textSession is not null && _tokenizer is not null)
            return;

        lock (_textSync)
        {
            if (_disposed)
                return;

            if (_tokenizer is null)
            {
                using var fs = File.OpenRead(_paths.SemanticTokenizerPath);
                _tokenizer = SentencePieceTokenizer.Create(fs);
            }

            if (_textSession is null)
            {
                var (session, _) = OnnxSessionFactory.Create(_paths.SemanticTextModelPath, preferGpu: false);
                _textSession = session;
            }
        }
    }

    private Dictionary<long, (bool IsLocked, float[] Vec)> EnsureEmbeddingCache()
    {
        lock (_cacheSync)
        {
            if (_embeddingCache is not null)
                return _embeddingCache;

            var loaded = _repo.LoadAllSemanticEmbeddings(ModelId);
            var map = new Dictionary<long, (bool, float[])>(loaded.Count);
            foreach (var (id, locked, vec) in loaded)
                map[id] = (locked, vec);

            _embeddingCache = map;
            return map;
        }
    }

    private void UpsertCacheEntry(long mediaId, bool isLocked, float[] vec)
    {
        lock (_cacheSync)
        {
            if (_embeddingCache is not null)
                _embeddingCache[mediaId] = (isLocked, vec);
        }
    }

    private static float[]? ExtractEmbeddingOutput(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, string preferName)
    {
        // Ưu tiên lấy pooler/embeds 2D [1, 768] thay vì last_hidden_state 3D [1, seq, 768]
        DisposableNamedOnnxValue? chosen = results.FirstOrDefault(r => string.Equals(r.Name, preferName, StringComparison.OrdinalIgnoreCase))
            ?? results.FirstOrDefault(r => string.Equals(r.Name, "pooler_output", StringComparison.OrdinalIgnoreCase))
            ?? results.FirstOrDefault(r => r.Value is Microsoft.ML.OnnxRuntime.Tensors.Tensor<float> t && t.Dimensions.Length == 2)
            ?? results.FirstOrDefault();

        if (chosen is null)
            return null;

        var tensor = chosen.AsTensor<float>();
        if (tensor.Dimensions.Length == 2)
        {
            int dim = tensor.Dimensions[1];
            float[] vec = new float[dim];
            for (int i = 0; i < dim; i++)
                vec[i] = tensor[0, i];
            return vec;
        }

        if (tensor.Dimensions.Length == 1)
        {
            return tensor.ToArray();
        }

        return null;
    }

    private static float[] L2Normalize(float[] vec)
    {
        float normSq = TensorPrimitives.Dot(vec, vec);
        if (normSq <= 1e-12f)
            return vec;

        float invNorm = 1.0f / MathF.Sqrt(normSq);
        float[] result = new float[vec.Length];
        for (int i = 0; i < vec.Length; i++)
            result[i] = vec[i] * invNorm;
        return result;
    }

    private void PublishProgress(SemanticIndexProgress p, bool completed = false)
    {
        lock (_indexSync)
            _latestProgress = p;

        ProgressChanged?.Invoke(p);
        if (completed)
            IndexCompleted?.Invoke(p);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        CancelIndex();
        lock (_textSync)
        {
            _textSession?.Dispose();
            _textSession = null;
        }
    }
}
