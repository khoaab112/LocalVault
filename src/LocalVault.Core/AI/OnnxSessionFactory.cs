using Microsoft.ML.OnnxRuntime;

namespace LocalVault.Core.AI;

/// <summary>
/// Tạo phiên ONNX Runtime hỗ trợ tăng tốc GPU đa hãng qua DirectML (NVIDIA / AMD / Intel)
/// và tự động chuyển mượt về CPU nếu máy đích không có GPU tương thích.
/// </summary>
public static class OnnxSessionFactory
{
    // Khóa tuần tự hóa khởi tạo native InferenceSession (tránh race OrtEnv / DirectML gây 0xc0000005 khi nhiều luồng AI cùng nạp model)
    private static readonly object InitLock = new();

    public static (InferenceSession Session, string ProviderLabel) Create(string modelPath, bool preferGpu = true)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"Không tìm thấy file mô hình AI: {modelPath}", modelPath);

        lock (InitLock)
        {
            if (preferGpu)
            {
                try
                {
                    using var dmlOptions = new SessionOptions
                    {
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        // DirectML yêu cầu tắt MemoryPattern và chạy tuần tự để tránh lỗi VRAM / crash driver
                        EnableMemoryPattern = false,
                        ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
                    };
                    dmlOptions.AppendExecutionProvider_DML(0);
                    var session = new InferenceSession(modelPath, dmlOptions);
                    GC.KeepAlive(dmlOptions);
                    return (session, "GPU (DirectML)");
                }
                catch
                {
                    // Fallback mượt sang CPU trên máy không có GPU DirectX 12
                }
            }

            using var cpuOptions = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6),
                InterOpNumThreads = 1
            };
            var cpuSession = new InferenceSession(modelPath, cpuOptions);
            GC.KeepAlive(cpuOptions);
            return (cpuSession, "CPU");
        }
    }
}
