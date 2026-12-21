using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LocalVault.Core.AI;

public readonly record struct Point2F(float X, float Y);

public sealed class DetectedFace
{
    public float X1 { get; init; }
    public float Y1 { get; init; }
    public float X2 { get; init; }
    public float Y2 { get; init; }
    public float Score { get; init; }
    public Point2F[] Landmarks { get; init; } = Array.Empty<Point2F>();
    public float Width => Math.Max(0, X2 - X1);
    public float Height => Math.Max(0, Y2 - Y1);
}

/// <summary>
/// Bộ phát hiện khuôn mặt SCRFD-500MF (det_500m.onnx từ InsightFace buffalo_sc):
/// - Nhẹ (~2.5 MB), cực nhanh trên cả GPU DirectML lẫn CPU
/// - Xuất đồng thời khung khuôn mặt + 5 điểm mốc (2 mắt, mũi, 2 khóe miệng) để căn chỉnh chuẩn ArcFace.
/// </summary>
public sealed class ScrfdFaceDetector : IDisposable
{
    private const int InputSize = 640;
    private static readonly int[] Strides = { 8, 16, 32 };
    private const int NumAnchors = 2;

    private readonly InferenceSession _session;
    private readonly string _inputName;
    public string ProviderLabel { get; }

    public ScrfdFaceDetector(string modelPath, bool preferGpu = true)
    {
        (_session, ProviderLabel) = OnnxSessionFactory.Create(modelPath, preferGpu);
        _inputName = _session.InputMetadata.Keys.First();
    }

    public List<DetectedFace> Detect(byte[] rgbPixels, int imgW, int imgH, float scoreThreshold = 0.50f, float nmsThreshold = 0.40f)
    {
        if (imgW <= 0 || imgH <= 0 || rgbPixels.Length < imgW * imgH * 3)
            return new List<DetectedFace>();

        // Letterbox resize giữ đúng tỷ lệ vào khung 640x640 (giống InsightFace chuẩn)
        float scale = Math.Min((float)InputSize / imgW, (float)InputSize / imgH);
        int newW = Math.Max(1, (int)Math.Round(imgW * scale));
        int newH = Math.Max(1, (int)Math.Round(imgH * scale));

        var tensorData = new float[3 * InputSize * InputSize];
        int planeSize = InputSize * InputSize;

        // Điền nền 0 (pixel=0 -> (0 - 127.5)/128 = -0.99609375)
        const float padVal = -127.5f / 128.0f;
        Array.Fill(tensorData, padVal);

        for (int y = 0; y < newH; y++)
        {
            float srcYf = (y + 0.5f) / scale - 0.5f;
            int srcY = Math.Clamp((int)Math.Round(srcYf), 0, imgH - 1);
            int dstRow = y * InputSize;
            int srcRow = srcY * imgW;

            for (int x = 0; x < newW; x++)
            {
                float srcXf = (x + 0.5f) / scale - 0.5f;
                int srcX = Math.Clamp((int)Math.Round(srcXf), 0, imgW - 1);
                int srcIdx = (srcRow + srcX) * 3;
                int dstIdx = dstRow + x;

                // SCRFD nhận chuẩn hóa (v - 127.5) / 128.0 theo kênh RGB
                tensorData[dstIdx] = (rgbPixels[srcIdx] - 127.5f) / 128.0f;
                tensorData[planeSize + dstIdx] = (rgbPixels[srcIdx + 1] - 127.5f) / 128.0f;
                tensorData[2 * planeSize + dstIdx] = (rgbPixels[srcIdx + 2] - 127.5f) / 128.0f;
            }
        }

        var inputTensor = new DenseTensor<float>(tensorData, new[] { 1, 3, InputSize, InputSize });
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, inputTensor) });
        var outputs = results.ToList();

        // SCRFD det_500m có 9 output theo thứ tự: 3 tensor scores (s8,s16,s32), 3 tensor bboxes, 3 tensor kps
        // Phân loại tự động theo kích thước cột cuối (1 = score, 4 = bbox, 10 = 5 landmarks)
        var scoreMaps = new Dictionary<int, float[]>();
        var bboxMaps = new Dictionary<int, float[]>();
        var kpsMaps = new Dictionary<int, float[]>();

        foreach (var outVal in outputs)
        {
            var t = outVal.AsTensor<float>();
            int totalElems = (int)t.Length;
            int lastDim = t.Dimensions.Length >= 2 ? t.Dimensions[^1] : 1;
            int rows = totalElems / Math.Max(1, lastDim);

            int matchedStride = 0;
            foreach (int stride in Strides)
            {
                int grid = InputSize / stride;
                if (rows == grid * grid * NumAnchors)
                {
                    matchedStride = stride;
                    break;
                }
            }
            if (matchedStride == 0)
                continue;

            float[] arr = t.ToArray();
            if (lastDim == 1) scoreMaps[matchedStride] = arr;
            else if (lastDim == 4) bboxMaps[matchedStride] = arr;
            else if (lastDim == 10) kpsMaps[matchedStride] = arr;
        }

        var candidates = new List<DetectedFace>();

        foreach (int stride in Strides)
        {
            if (!scoreMaps.TryGetValue(stride, out var scores) || !bboxMaps.TryGetValue(stride, out var bboxes))
                continue;
            kpsMaps.TryGetValue(stride, out var kps);

            int gridW = InputSize / stride;
            int gridH = InputSize / stride;
            int idx = 0;

            for (int gy = 0; gy < gridH; gy++)
            {
                float cy = gy * stride;
                for (int gx = 0; gx < gridW; gx++)
                {
                    float cx = gx * stride;
                    for (int a = 0; a < NumAnchors; a++, idx++)
                    {
                        float score = scores[idx];
                        if (score < scoreThreshold)
                            continue;

                        int bOff = idx * 4;
                        float x1 = Math.Clamp((cx - bboxes[bOff] * stride) / scale, 0, imgW);
                        float y1 = Math.Clamp((cy - bboxes[bOff + 1] * stride) / scale, 0, imgH);
                        float x2 = Math.Clamp((cx + bboxes[bOff + 2] * stride) / scale, 0, imgW);
                        float y2 = Math.Clamp((cy + bboxes[bOff + 3] * stride) / scale, 0, imgH);

                        if (x2 - x1 < 14 || y2 - y1 < 14)
                            continue;

                        var lms = new Point2F[5];
                        if (kps is not null)
                        {
                            int kOff = idx * 10;
                            for (int k = 0; k < 5; k++)
                            {
                                float lx = Math.Clamp((cx + kps[kOff + k * 2] * stride) / scale, 0, imgW);
                                float ly = Math.Clamp((cy + kps[kOff + k * 2 + 1] * stride) / scale, 0, imgH);
                                lms[k] = new Point2F(lx, ly);
                            }
                        }

                        candidates.Add(new DetectedFace
                        {
                            X1 = x1,
                            Y1 = y1,
                            X2 = x2,
                            Y2 = y2,
                            Score = score,
                            Landmarks = lms
                        });
                    }
                }
            }
        }

        return ApplyNms(candidates, nmsThreshold);
    }

    private static List<DetectedFace> ApplyNms(List<DetectedFace> boxes, float iouThreshold)
    {
        var sorted = boxes.OrderByDescending(b => b.Score).ToList();
        var kept = new List<DetectedFace>();

        foreach (var cand in sorted)
        {
            bool suppressed = false;
            foreach (var k in kept)
            {
                if (ComputeIoU(cand, k) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }
            if (!suppressed)
                kept.Add(cand);
        }

        return kept;
    }

    private static float ComputeIoU(DetectedFace a, DetectedFace b)
    {
        float interX1 = Math.Max(a.X1, b.X1);
        float interY1 = Math.Max(a.Y1, b.Y1);
        float interX2 = Math.Min(a.X2, b.X2);
        float interY2 = Math.Min(a.Y2, b.Y2);
        float interArea = Math.Max(0, interX2 - interX1) * Math.Max(0, interY2 - interY1);
        float union = a.Width * a.Height + b.Width * b.Height - interArea;
        return union > 0 ? interArea / union : 0;
    }

    public void Dispose() => _session.Dispose();
}
