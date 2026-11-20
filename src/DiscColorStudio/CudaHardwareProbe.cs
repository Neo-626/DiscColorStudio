using System.Diagnostics;
using ILGPU;
using ILGPU.Runtime;
using ILGPU.Runtime.Cuda;

namespace DiscColorStudio;

public sealed partial class CudaLadderFit
{
    private double cpuProbeMs, gpuProbeMs;
    private long cacheBudget;
    private int lastQueueLimit = 1;
    private Exception? runtimeFailure;

    // A prepared tile can use either processor. The CPU pool also has to prepare
    // images and encode sectors, so keep the number of waiting GPU jobs bounded.
    internal static int QueueLimit(double cpuMs, double gpuMs, int workers)
    {
        workers = Math.Max(1, workers);
        double share = cpuMs / (cpuMs + workers * gpuMs);
        return Math.Clamp((int)Math.Round(1 + 3 * share, MidpointRounding.AwayFromZero), 1, Math.Min(workers, 4));
    }

    private void ProbeHardware(bool spatial)
    {
        var design = new Design { ColourMethod = spatial ? "spatial-ladder" : "ladder",
            Geometry = new Geometry { InnerRadiusMm = 24, OuterRadiusMm = 58 } };
        var layer = new Layer { X = 38, Y = 4, Rotation = 27, BandingReduction = 1 };
        const int grid = 8192;
        var bounds = new Rectangle((int)((layer.X + 60) * grid / 120) - 32,
            (int)((layer.Y + 60) * grid / 120) - 32, 64, 64);
        var cpu = LadderField.Empty(design, layer, grid, bounds);
        var gpu = LadderField.Empty(design, layer, grid, bounds);
        var colors = new int[cpu.Alpha.Length];
        var random = new Random(8129);
        for (int i = 0; i < colors.Length; i++)
        {
            colors[i] = unchecked((int)0xff000000) | (i % 17 == 0 ? 0 : random.Next(1 << 24));
            cpu.Alpha[i] = gpu.Alpha[i] = i % 31 == 0 ? (byte)0 : (byte)255;
        }
        var reference = new LadderField.Prepared(cpu, colors);
        var measured = new LadderField.Prepared(gpu, colors);
        double[] cpuTimes = new double[3], gpuTimes = new double[3];
        // First pass compiles the actual field and scaling kernels. Exclude it from timing.
        for (int pass = -1; pass < 3; pass++)
        {
            long start = Stopwatch.GetTimestamp();
            LadderField.Fit(design, reference, default, 1);
            double cpuMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            FitField(design, measured, default, recordStatistics: false);
            if (pass >= 0)
            {
                gpuTimes[pass] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                cpuTimes[pass] = cpuMs;
            }
        }
        bool nonzero = false;
        for (int i = 0; i < colors.Length; i++)
        {
            nonzero |= cpu.Bands[i] != default;
            if (cpu.Alpha[i] != gpu.Alpha[i] || cpu.U[i] != gpu.U[i] || cpu.Bands[i] != gpu.Bands[i])
                throw new InvalidOperationException("CUDA field self-test failed at sample " + i);
        }
        if (!nonzero) throw new InvalidOperationException("Empty CUDA field self-test");
        Array.Sort(cpuTimes); Array.Sort(gpuTimes);
        cpuProbeMs = cpuTimes[1]; gpuProbeMs = gpuTimes[1];
        cacheBudget = Math.Min(3L << 30, ((CudaAccelerator)device).GetFreeMemory() / 3);
    }

    private static CudaLadderFit OpenCompatibleDevice(bool spatial)
    {
        var ctx = Context.Create(builder => builder.Cuda().EnableAlgorithms().Math(MathMode.Default));
        try
        {
            var errors = new List<string>();
            var devices = new List<CudaDevice>();
            foreach (var device in ctx.GetCudaDevices()) devices.Add(device);
            foreach (var card in devices.OrderByDescending(device => device.MemorySize))
            {
                try { return new CudaLadderFit(ctx, card, spatial); }
                catch (Exception e) { errors.Add(card.Name + ": " + e.GetBaseException().Message); }
            }
            throw new InvalidOperationException(errors.Count == 0 ? "No visible CUDA device" : string.Join(" | ", errors));
        }
        catch { ctx.Dispose(); throw; }
    }

    private CudaExportException DisableDevice(Exception cause)
    {
        Interlocked.CompareExchange(ref runtimeFailure, cause, null);
        lock (initGate) { unavailable.Add(model.IsSpatial); Failure = cause.Message; }
        return new CudaExportException(cause);
    }

    internal sealed class CudaExportException(Exception cause) :
        Exception("CUDA export failed.", cause);
}
