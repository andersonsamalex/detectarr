using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.ML.OnnxRuntime;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Loads the ONNX Runtime and its add-on for graphics cards, which Jellyfin's plugin loader does not look for.</summary>
internal static class NativeRuntime
{
    private static readonly Lock _lock = new();
    private static bool _isRegistered;
    private static bool _isGpuRegistered;

    public static void Register()
    {
        lock (_lock)
        {
            if (_isRegistered)
            {
                return;
            }

            AssemblyLoadContext.GetLoadContext(typeof(InferenceSession).Assembly)!.ResolvingUnmanagedDll += (_, name) =>
                name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) && NativeLibrary.TryLoad(GetPath("onnxruntime"), out var handle) ? handle : 0;

            // Its warnings would go to the server log as unformatted text. Errors arrive as exceptions as well.
            var options = new EnvironmentCreationOptions { logId = "Detectarr", logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL };
            OrtEnv.CreateInstanceWithOptions(ref options);
            _isRegistered = true;
        }
    }

    /// <summary>Returns the first graphics card that WebGPU might run on: Vulkan on Linux, Direct3D on Windows, Metal on macOS.</summary>
    /// <param name="libraryFolder">Where to look for a Vulkan loader if the system has none.</param>
    public static OrtEpDevice? FindGraphicsCard(string libraryFolder)
    {
        lock (_lock)
        {
            var library = GetPath("onnxruntime_providers_webgpu");
            if (!File.Exists(library))
            {
                return null;
            }

            if (!_isGpuRegistered)
            {
                // Jellyfin's ffmpeg comes with a loader and drivers for Intel and AMD. Once loaded, WebGPU finds it by its name.
                if (OperatingSystem.IsLinux() && !NativeLibrary.TryLoad("libvulkan.so.1", out _))
                {
                    NativeLibrary.TryLoad(Path.Combine(libraryFolder, "libvulkan.so.1"), out _);
                }

                OrtEnv.Instance().RegisterExecutionProviderLibrary("detectarr_webgpu", library);
                _isGpuRegistered = true;
            }
        }

        return OrtEnv.Instance().GetEpDevices().FirstOrDefault(d => d.EpName == "WebGpuExecutionProvider" && d.HardwareDevice.Type == OrtHardwareDeviceType.GPU);
    }

    private static string GetPath(string library)
    {
        var (os, file) = OperatingSystem.IsWindows() ? ("win", library + ".dll")
            : OperatingSystem.IsMacOS() ? ("osx", $"lib{library}.dylib")
            : ("linux", $"lib{library}.so");
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        return Path.Combine(Path.GetDirectoryName(typeof(NativeRuntime).Assembly.Location)!, "runtimes", $"{os}-{architecture}", "native", file);
    }
}
