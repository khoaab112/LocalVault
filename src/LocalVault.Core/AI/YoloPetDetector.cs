using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LocalVault.Core.AI;

public sealed class DetectedPet
{
    public string PetKind { get; init; } = string.Empty; // "dog", "cat", "bird", "horse", "other"
    public float Confidence { get; init; }
    public float X1 { get; init; }
    public float Y1 { get; init; }
    public float X2 { get; init; }
    public float Y2 { get; init; }
}

/// <summary>
/// Bộ nhận diện thú cưng ngoại tuyến bằng YOLOv8 Nano (yolov8n.onnx ~12 MB, COCO 80 lớp):
/// Phát hiện Chó (16), Mèo (15), Chim (14), Ngựa (17), Cừu (18), Bò (19), Gấu (21)...
/// </summary>
public sealed class YoloPetDetector : IDisposable
{
    private const int InputSize = 640;

    // Ánh xạ chỉ số lớp COCO -> nhóm thú cưng chuẩn
    private static readonly Dictionary<int, string> PetClassMap = new()
    {
        [14] = "bird",
        [15] = "cat",
        [16] = "dog",
        [17] = "horse",
        [18] = "other", // sheep
        [19] = "other", // cow
        [21] = "other"  // bear
    };

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly float[] _tensorBuffer = new float[3 * InputSize * InputSize];
    public string ProviderLabel { get; }

    public YoloPetDetector(string modelPath, bool preferGpu = true)
    {
        (_session, ProviderLabel) = OnnxSessionFactory.Create(modelPath, preferGpu);
        _inputName = _session.InputMetadata.Keys.First();
    }

    public List<DetectedPet> Detect(byte[] rgbPixels, int imgW, int imgH, float confidenceThreshold = 0.58f, float nmsThreshold = 0.45f)
    {
        if (imgW <= 0 || imgH <= 0 || rgbPixels.Length < imgW * imgH * 3)
            return new List<DetectedPet>();

        // Letterbox resize vào 640x640 (nền xám chuẩn Ultralytics 114/255) với nội suy Bilinear
        float scale = Math.Min((float)InputSize / imgW, (float)InputSize / imgH);
        int newW = Math.Max(1, (int)Math.Round(imgW * scale));
        int newH = Math.Max(1, (int)Math.Round(imgH * scale));
        int padX = (InputSize - newW) / 2;
        int padY = (InputSize - newH) / 2;

        var tensorData = _tensorBuffer;
        int planeSize = InputSize * InputSize;
        Array.Fill(tensorData, 114.0f / 255.0f);

        for (int y = 0; y < newH; y++)
        {
            float srcYf = (y + 0.5f) / scale - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(srcYf), 0, imgH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, imgH - 1);
            float fy = Math.Clamp(srcYf - y0, 0f, 1f);
            float wy0 = 1f - fy;

            int dstRow = (y + padY) * InputSize;
            int srcRow0 = y0 * imgW;
            int srcRow1 = y1 * imgW;

            for (int x = 0; x < newW; x++)
            {
                float srcXf = (x + 0.5f) / scale - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(srcXf), 0, imgW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, imgW - 1);
                float fx = Math.Clamp(srcXf - x0, 0f, 1f);
                float wx0 = 1f - fx;

                float w00 = wx0 * wy0;
                float w10 = fx * wy0;
                float w01 = wx0 * fy;
                float w11 = fx * fy;

                int i00 = (srcRow0 + x0) * 3;
                int i10 = (srcRow0 + x1) * 3;
                int i01 = (srcRow1 + x0) * 3;
                int i11 = (srcRow1 + x1) * 3;

                float r = rgbPixels[i00] * w00 + rgbPixels[i10] * w10 + rgbPixels[i01] * w01 + rgbPixels[i11] * w11;
                float g = rgbPixels[i00 + 1] * w00 + rgbPixels[i10 + 1] * w10 + rgbPixels[i01 + 1] * w01 + rgbPixels[i11 + 1] * w11;
                float b = rgbPixels[i00 + 2] * w00 + rgbPixels[i10 + 2] * w10 + rgbPixels[i01 + 2] * w01 + rgbPixels[i11 + 2] * w11;

                int dstIdx = dstRow + (x + padX);
                tensorData[dstIdx] = r / 255.0f;
                tensorData[planeSize + dstIdx] = g / 255.0f;
                tensorData[2 * planeSize + dstIdx] = b / 255.0f;
            }
        }

        var inputTensor = new DenseTensor<float>(tensorData, new[] { 1, 3, InputSize, InputSize });
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, inputTensor) });
        var output = results.First().AsTensor<float>();

        // YOLOv8 output shape: [1, 84, 8400] (4 bbox coords + 80 class probs)
        int dim1 = output.Dimensions[1];
        int dim2 = output.Dimensions[2];
        bool transposed = dim1 < dim2; // [1, 84, 8400] -> true
        int numAnchors = transposed ? dim2 : dim1;
        int numAttrs = transposed ? dim1 : dim2;
        if (numAttrs < 26)
            return new List<DetectedPet>();

        float[] data = output.ToArray();
        var candidates = new List<DetectedPet>();

        float secondaryThreshold = MathF.Max(confidenceThreshold, 0.65f);
        int numClasses = numAttrs - 4;

        for (int i = 0; i < numAnchors; i++)
        {
            float bestScore = 0;
            string? bestKind = null;
            int bestClassIdx = -1;

            foreach (var kv in PetClassMap)
            {
                int attrIdx = 4 + kv.Key;
                if (attrIdx >= numAttrs) continue;
                float prob = transposed ? data[attrIdx * numAnchors + i] : data[i * numAttrs + attrIdx];
                if (prob > bestScore)
                {
                    bestScore = prob;
                    bestKind = kv.Value;
                    bestClassIdx = kv.Key;
                }
            }

            if (bestKind is null)
                continue;

            float requiredScore = bestKind is "dog" or "cat" ? confidenceThreshold : secondaryThreshold;
            if (bestScore < requiredScore)
                continue;

            // Kiểm tra toàn bộ 80 lớp COCO: nếu 1 lớp không phải thú cưng (ví dụ teddy bear=77, person=0, couch=57)
            // có xác suất cao hơn -> loại bỏ để chống nhận nhầm gấu bông / người / đồ vật!
            bool dominatedByNonPet = false;
            for (int cls = 0; cls < numClasses; cls++)
            {
                if (cls == bestClassIdx || PetClassMap.ContainsKey(cls))
                    continue;
                int attrIdx = 4 + cls;
                float otherProb = transposed ? data[attrIdx * numAnchors + i] : data[i * numAttrs + attrIdx];
                if (otherProb >= bestScore)
                {
                    dominatedByNonPet = true;
                    break;
                }
            }
            if (dominatedByNonPet)
                continue;

            float cx = transposed ? data[0 * numAnchors + i] : data[i * numAttrs + 0];
            float cy = transposed ? data[1 * numAnchors + i] : data[i * numAttrs + 1];
            float bw = transposed ? data[2 * numAnchors + i] : data[i * numAttrs + 2];
            float bh = transposed ? data[3 * numAnchors + i] : data[i * numAttrs + 3];

            float x1 = Math.Clamp((cx - bw / 2f - padX) / scale, 0, imgW);
            float y1 = Math.Clamp((cy - bh / 2f - padY) / scale, 0, imgH);
            float x2 = Math.Clamp((cx + bw / 2f - padX) / scale, 0, imgW);
            float y2 = Math.Clamp((cy + bh / 2f - padY) / scale, 0, imgH);

            float boxW = x2 - x1;
            float boxH = y2 - y1;
            if (boxW < 24 || boxH < 24)
                continue;

            float relArea = (boxW / imgW) * (boxH / imgH);
            float aspect = MathF.Max(boxW, boxH) / MathF.Max(1f, MathF.Min(boxW, boxH));
            if (relArea < 0.012f || aspect > 5.0f)
                continue;

            candidates.Add(new DetectedPet
            {
                PetKind = bestKind,
                Confidence = bestScore,
                X1 = x1,
                Y1 = y1,
                X2 = x2,
                Y2 = y2
            });
        }

        return ApplyNms(candidates, nmsThreshold);
    }

    private static List<DetectedPet> ApplyNms(List<DetectedPet> boxes, float iouThreshold)
    {
        var sorted = boxes.OrderByDescending(b => b.Confidence).ToList();
        var kept = new List<DetectedPet>();

        foreach (var cand in sorted)
        {
            bool suppressed = false;
            foreach (var k in kept)
            {
                if (k.PetKind == cand.PetKind && ComputeIoU(cand, k) > iouThreshold)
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

    private static float ComputeIoU(DetectedPet a, DetectedPet b)
    {
        float ix1 = Math.Max(a.X1, b.X1);
        float iy1 = Math.Max(a.Y1, b.Y1);
        float ix2 = Math.Min(a.X2, b.X2);
        float iy2 = Math.Min(a.Y2, b.Y2);
        float inter = Math.Max(0, ix2 - ix1) * Math.Max(0, iy2 - iy1);
        float areaA = Math.Max(0, a.X2 - a.X1) * Math.Max(0, a.Y2 - a.Y1);
        float areaB = Math.Max(0, b.X2 - b.X1) * Math.Max(0, b.Y2 - b.Y1);
        float union = areaA + areaB - inter;
        return union > 0 ? inter / union : 0;
    }

    public void Dispose() => _session.Dispose();
}
