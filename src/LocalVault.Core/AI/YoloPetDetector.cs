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
    public string ProviderLabel { get; }

    public YoloPetDetector(string modelPath, bool preferGpu = true)
    {
        (_session, ProviderLabel) = OnnxSessionFactory.Create(modelPath, preferGpu);
        _inputName = _session.InputMetadata.Keys.First();
    }

    public List<DetectedPet> Detect(byte[] rgbPixels, int imgW, int imgH, float confidenceThreshold = 0.42f, float nmsThreshold = 0.45f)
    {
        if (imgW <= 0 || imgH <= 0 || rgbPixels.Length < imgW * imgH * 3)
            return new List<DetectedPet>();

        // Letterbox resize vào 640x640 (nền xám chuẩn Ultralytics 114/255)
        float scale = Math.Min((float)InputSize / imgW, (float)InputSize / imgH);
        int newW = Math.Max(1, (int)Math.Round(imgW * scale));
        int newH = Math.Max(1, (int)Math.Round(imgH * scale));
        int padX = (InputSize - newW) / 2;
        int padY = (InputSize - newH) / 2;

        var tensorData = new float[3 * InputSize * InputSize];
        int planeSize = InputSize * InputSize;
        Array.Fill(tensorData, 114.0f / 255.0f);

        for (int y = 0; y < newH; y++)
        {
            int srcY = Math.Clamp((int)Math.Floor(y / scale), 0, imgH - 1);
            int dstRow = (y + padY) * InputSize;
            int srcRow = srcY * imgW;

            for (int x = 0; x < newW; x++)
            {
                int srcX = Math.Clamp((int)Math.Floor(x / scale), 0, imgW - 1);
                int srcIdx = (srcRow + srcX) * 3;
                int dstIdx = dstRow + (x + padX);

                tensorData[dstIdx] = rgbPixels[srcIdx] / 255.0f;
                tensorData[planeSize + dstIdx] = rgbPixels[srcIdx + 1] / 255.0f;
                tensorData[2 * planeSize + dstIdx] = rgbPixels[srcIdx + 2] / 255.0f;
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

        for (int i = 0; i < numAnchors; i++)
        {
            float bestScore = 0;
            string? bestKind = null;

            foreach (var kv in PetClassMap)
            {
                int attrIdx = 4 + kv.Key;
                if (attrIdx >= numAttrs) continue;
                float prob = transposed ? data[attrIdx * numAnchors + i] : data[i * numAttrs + attrIdx];
                if (prob > bestScore)
                {
                    bestScore = prob;
                    bestKind = kv.Value;
                }
            }

            if (bestKind is null || bestScore < confidenceThreshold)
                continue;

            float cx = transposed ? data[0 * numAnchors + i] : data[i * numAttrs + 0];
            float cy = transposed ? data[1 * numAnchors + i] : data[i * numAttrs + 1];
            float bw = transposed ? data[2 * numAnchors + i] : data[i * numAttrs + 2];
            float bh = transposed ? data[3 * numAnchors + i] : data[i * numAttrs + 3];

            float x1 = Math.Clamp((cx - bw / 2f - padX) / scale, 0, imgW);
            float y1 = Math.Clamp((cy - bh / 2f - padY) / scale, 0, imgH);
            float x2 = Math.Clamp((cx + bw / 2f - padX) / scale, 0, imgW);
            float y2 = Math.Clamp((cy + bh / 2f - padY) / scale, 0, imgH);

            if (x2 - x1 < 12 || y2 - y1 < 12)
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
