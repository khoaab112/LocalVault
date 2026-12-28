using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace LocalVault.Core.AI;

/// <summary>
/// Bộ mã hóa đặc trưng khuôn mặt MobileFaceNet (w600k_mbf.onnx từ InsightFace buffalo_sc):
/// - Căn chỉnh xoay/tỷ lệ khuôn mặt 112x112 bằng phép biến đổi đồng dạng 5 điểm mốc (Umeyama Similarity Transform)
/// - Xuất vector 512 chiều chuẩn hóa L2 để gom nhóm chính xác cùng một người ở nhiều góc chụp/ánh sáng khác nhau.
/// </summary>
public sealed class ArcFaceRecognizer : IDisposable
{
    private const int FaceSize = 112;

    // 5 điểm mốc chuẩn ArcFace trên khung 112x112 (mắt trái, mắt phải, chóp mũi, khóe miệng trái, khóe miệng phải)
    private static readonly Point2F[] RefLandmarks =
    {
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f)
    };

    private readonly InferenceSession _session;
    private readonly string _inputName;
    public string ProviderLabel { get; }

    public ArcFaceRecognizer(string modelPath, bool preferGpu = true)
    {
        (_session, ProviderLabel) = OnnxSessionFactory.Create(modelPath, preferGpu);
        _inputName = _session.InputMetadata.Keys.First();
    }

    public float[] ExtractEmbedding(byte[] rgbPixels, int imgW, int imgH, DetectedFace face)
    {
        float[] alignedTensor = face.Landmarks.Length == 5
            ? AlignFaceBy5Landmarks(rgbPixels, imgW, imgH, face.Landmarks)
            : CropFaceFallback(rgbPixels, imgW, imgH, face);

        var inputTensor = new DenseTensor<float>(alignedTensor, new[] { 1, 3, FaceSize, FaceSize });
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, inputTensor) });
        float[] raw = results.First().AsTensor<float>().ToArray();
        return L2Normalize(raw);
    }

    /// <summary>
    /// Tính phép biến đổi đồng dạng ngược (dst 112x112 -> src image):
    /// srcX = a * dstX - b * dstY + tx
    /// srcY = b * dstX + a * dstY + ty
    /// bằng bình phương tối thiểu đóng kín (tương đương Umeyama 2D similarity, cực nhanh và chính xác).
    /// </summary>
    private static float[] AlignFaceBy5Landmarks(byte[] rgb, int imgW, int imgH, Point2F[] srcPts)
    {
        double dstMeanX = 0, dstMeanY = 0, srcMeanX = 0, srcMeanY = 0;
        for (int i = 0; i < 5; i++)
        {
            dstMeanX += RefLandmarks[i].X;
            dstMeanY += RefLandmarks[i].Y;
            srcMeanX += srcPts[i].X;
            srcMeanY += srcPts[i].Y;
        }
        dstMeanX /= 5.0; dstMeanY /= 5.0;
        srcMeanX /= 5.0; srcMeanY /= 5.0;

        double numA = 0, numB = 0, denom = 0;
        for (int i = 0; i < 5; i++)
        {
            double dx = RefLandmarks[i].X - dstMeanX;
            double dy = RefLandmarks[i].Y - dstMeanY;
            double sx = srcPts[i].X - srcMeanX;
            double sy = srcPts[i].Y - srcMeanY;

            numA += dx * sx + dy * sy;
            numB += dx * sy - dy * sx;
            denom += dx * dx + dy * dy;
        }

        if (denom < 1e-6)
            return CropFaceFallback(rgb, imgW, imgH, new DetectedFace { X1 = 0, Y1 = 0, X2 = imgW, Y2 = imgH });

        double a = numA / denom;
        double b = numB / denom;
        double tx = srcMeanX - (a * dstMeanX - b * dstMeanY);
        double ty = srcMeanY - (b * dstMeanX + a * dstMeanY);

        var tensor = new float[3 * FaceSize * FaceSize];
        int plane = FaceSize * FaceSize;

        for (int y = 0; y < FaceSize; y++)
        {
            int dstRow = y * FaceSize;
            for (int x = 0; x < FaceSize; x++)
            {
                double sx = a * x - b * y + tx;
                double sy = b * x + a * y + ty;
                SampleBilinearNormalized(rgb, imgW, imgH, sx, sy, out float r, out float g, out float bl);

                int idx = dstRow + x;
                tensor[idx] = r;
                tensor[plane + idx] = g;
                tensor[2 * plane + idx] = bl;
            }
        }

        return tensor;
    }

    private static float[] CropFaceFallback(byte[] rgb, int imgW, int imgH, DetectedFace face)
    {
        var tensor = new float[3 * FaceSize * FaceSize];
        int plane = FaceSize * FaceSize;
        float w = Math.Max(1, face.Width);
        float h = Math.Max(1, face.Height);

        for (int y = 0; y < FaceSize; y++)
        {
            double sy = face.Y1 + (y + 0.5) * h / FaceSize;
            int dstRow = y * FaceSize;
            for (int x = 0; x < FaceSize; x++)
            {
                double sx = face.X1 + (x + 0.5) * w / FaceSize;
                SampleBilinearNormalized(rgb, imgW, imgH, sx, sy, out float r, out float g, out float bl);

                int idx = dstRow + x;
                tensor[idx] = r;
                tensor[plane + idx] = g;
                tensor[2 * plane + idx] = bl;
            }
        }

        return tensor;
    }

    private static void SampleBilinearNormalized(
        byte[] rgb, int imgW, int imgH, double sx, double sy,
        out float rNorm, out float gNorm, out float bNorm)
    {
        int x0 = Math.Clamp((int)Math.Floor(sx), 0, imgW - 1);
        int y0 = Math.Clamp((int)Math.Floor(sy), 0, imgH - 1);
        int x1 = Math.Clamp(x0 + 1, 0, imgW - 1);
        int y1 = Math.Clamp(y0 + 1, 0, imgH - 1);

        double fx = Math.Clamp(sx - x0, 0.0, 1.0);
        double fy = Math.Clamp(sy - y0, 0.0, 1.0);

        double w00 = (1 - fx) * (1 - fy);
        double w10 = fx * (1 - fy);
        double w01 = (1 - fx) * fy;
        double w11 = fx * fy;

        int i00 = (y0 * imgW + x0) * 3;
        int i10 = (y0 * imgW + x1) * 3;
        int i01 = (y1 * imgW + x0) * 3;
        int i11 = (y1 * imgW + x1) * 3;

        double r = rgb[i00] * w00 + rgb[i10] * w10 + rgb[i01] * w01 + rgb[i11] * w11;
        double g = rgb[i00 + 1] * w00 + rgb[i10 + 1] * w10 + rgb[i01 + 1] * w01 + rgb[i11 + 1] * w11;
        double b = rgb[i00 + 2] * w00 + rgb[i10 + 2] * w10 + rgb[i01 + 2] * w01 + rgb[i11 + 2] * w11;

        rNorm = (float)((r - 127.5) / 127.5);
        gNorm = (float)((g - 127.5) / 127.5);
        bNorm = (float)((b - 127.5) / 127.5);
    }

    public static float[] L2Normalize(float[] v)
    {
        double sumSq = 0;
        for (int i = 0; i < v.Length; i++)
            sumSq += v[i] * (double)v[i];

        float norm = (float)Math.Sqrt(sumSq);
        if (norm < 1e-12f)
            return v;

        var res = new float[v.Length];
        for (int i = 0; i < v.Length; i++)
            res[i] = v[i] / norm;
        return res;
    }

    public static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0f;

        int i = 0;
        float dot = 0f;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
        {
            var acc = Vector<float>.Zero;
            int simdLimit = a.Length - Vector<float>.Count;
            for (; i <= simdLimit; i += Vector<float>.Count)
            {
                var va = new Vector<float>(a, i);
                var vb = new Vector<float>(b, i);
                acc += va * vb;
            }
            dot = Vector.Sum(acc);
        }

        for (; i < a.Length; i++)
            dot += a[i] * b[i];
        return dot;
    }

    public void Dispose() => _session.Dispose();
}
