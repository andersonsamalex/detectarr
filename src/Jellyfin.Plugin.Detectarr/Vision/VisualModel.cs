using System.Diagnostics;
using System.Numerics.Tensors;
using Jellyfin.Plugin.Detectarr.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Where and how to run the image half of a model.</summary>
/// <param name="Device">The choice of the user.</param>
/// <param name="Threads">CPU threads.</param>
/// <param name="LibraryFolder">A folder with a Vulkan loader, for systems without their own.</param>
/// <param name="CrashMarker">A file that exists while the graphics card is being tried.</param>
public sealed record ModelHost(ComputeDevice Device, int Threads, string LibraryFolder, string CrashMarker);

/// <summary>The image half of a model, on the graphics card if that works and is worth it, otherwise on the processor.</summary>
public sealed class VisualModel : IDisposable
{
    private const int TestViews = 9;

    private readonly string _path;
    private readonly ViewFormat _views;
    private readonly ModelHost _host;
    private readonly ILogger _logger;
    private InferenceSession? _session;

    public VisualModel(string path, ViewFormat views, ModelHost host, ILogger logger)
    {
        _path = path;
        _views = views;
        _host = host;
        _logger = logger;
        _session = (host.Device == ComputeDevice.Cpu ? null : TryGraphicsCard()) ?? CreateCpuSession();
    }

    public bool IsOnGraphicsCard { get; private set; }

    /// <summary>Returns one normalised embedding per view.</summary>
    public float[][] Embed(float[] views, int count)
    {
        long[] shape = [count, 3, _views.Size, _views.Size];
        if (IsOnGraphicsCard)
        {
            try
            {
                return Embeddings.Run(_session!, views, shape);
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException)
            {
                // Happens when a driver resets or runs out of memory, for example because of transcoding.
                _logger.LogWarning(ex, "Detectarr: The graphics card failed. Continuing on the processor");
                _session!.Dispose();
                IsOnGraphicsCard = false;
                _session = CreateCpuSession();
            }
        }

        return Embeddings.Run(_session ??= CreateCpuSession(), views, shape);
    }

    /// <summary>Frees the memory until the model is needed again. Loading it again is quick, unlike the graphics card test.</summary>
    public void Rest()
    {
        if (!IsOnGraphicsCard)
        {
            _session?.Dispose();
            _session = null;
        }
    }

    public void Dispose() => _session?.Dispose();

    private InferenceSession CreateCpuSession()
    {
        using var options = new SessionOptions { IntraOpNumThreads = _host.Threads, EnableCpuMemArena = false };
        return new InferenceSession(_path, options);
    }

    /// <summary>Returns a session on the graphics card if it gives the right results and, unless the user insists on it, is faster.</summary>
    private InferenceSession? TryGraphicsCard()
    {
        // A bad driver can take the whole server down. Do not let that happen twice.
        var isForced = _host.Device == ComputeDevice.Gpu;
        if (File.Exists(_host.CrashMarker) && !isForced)
        {
            _logger.LogWarning(
                "Detectarr: Not using the graphics card, because the server stopped while it was being tested. Delete {Marker} to try again",
                _host.CrashMarker);
            return null;
        }

        InferenceSession? gpu = null;
        InferenceSession? cpu = null;
        try
        {
            File.WriteAllText(_host.CrashMarker, string.Empty);
            if (NativeRuntime.FindGraphicsCard(_host.LibraryFolder) is not { } card)
            {
                _logger.LogInformation("Detectarr: No graphics card found. Using the processor");
                return null;
            }

            using var options = new SessionOptions { IntraOpNumThreads = _host.Threads, EnableCpuMemArena = false };
            options.AppendExecutionProvider(OrtEnv.Instance(), [card], new Dictionary<string, string>());
            gpu = new InferenceSession(_path, options);
            cpu = CreateCpuSession();
            var (gpuResult, gpuTime) = Measure(gpu);
            var (cpuResult, cpuTime) = Measure(cpu);
            var agreement = gpuResult.Zip(cpuResult, (a, b) => TensorPrimitives.Dot<float>(a, b)).Min();
            if (agreement < 0.999f)
            {
                _logger.LogWarning("Detectarr: The graphics card gives wrong results (agreement {Agreement:F3}). Using the processor", agreement);
                return null;
            }

            var isChosen = isForced || gpuTime < cpuTime;
            _logger.LogInformation(
                "Detectarr: Using the {Device}. Test batch: {Gpu:F0} ms on the graphics card ({Vendor}), {Cpu:F0} ms on the processor",
                isChosen ? "graphics card" : "processor",
                gpuTime.TotalMilliseconds,
                VendorName(card.HardwareDevice.VendorId),
                cpuTime.TotalMilliseconds);
            if (!isChosen)
            {
                return null;
            }

            IsOnGraphicsCard = true;
            var chosen = gpu;
            gpu = null; // keep it
            return chosen;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidDataException or IOException or UnauthorizedAccessException or DllNotFoundException)
        {
            var reason = ex is OnnxRuntimeException ? "its driver is missing, too old or not accessible to Jellyfin" : ex.Message;
            _logger.Log(isForced ? LogLevel.Warning : LogLevel.Information, "Detectarr: The graphics card cannot be used: {Reason}. Using the processor", reason);
            _logger.LogDebug(ex, "Detectarr: Details about the graphics card");
            return null;
        }
        finally
        {
            gpu?.Dispose();
            cpu?.Dispose();
            File.Delete(_host.CrashMarker);
        }
    }

    private (float[][] Result, TimeSpan Time) Measure(InferenceSession session)
    {
        var random = new Random(1);
        var views = new float[TestViews * _views.Length];
        for (var i = 0; i < views.Length; i++)
        {
            views[i] = (random.NextSingle() * 3) - 1.5f;
        }

        // The first run includes one-time work such as compiling shaders.
        long[] shape = [TestViews, 3, _views.Size, _views.Size];
        Embeddings.Run(session, views, shape);
        var clock = Stopwatch.StartNew();
        return (Embeddings.Run(session, views, shape), clock.Elapsed);
    }

    private static string VendorName(uint id) => id switch
    {
        0x10de => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        0x106b => "Apple",
        _ => $"vendor {id:x4}"
    };
}
