using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Jellyfin.Plugin.Detectarr.Vision;

/// <summary>Lets the ONNX Runtime find its native library, which Jellyfin's plugin loader does not look for.</summary>
internal static class NativeRuntime
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            AssemblyLoadContext.GetLoadContext(typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly)!.ResolvingUnmanagedDll += (_, name) =>
                Candidates(name).Select(path => NativeLibrary.TryLoad(path, out var handle) ? handle : 0).FirstOrDefault(handle => handle != 0);
        }
    }

    private static IEnumerable<string> Candidates(string name)
    {
        if (!name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var file = OperatingSystem.IsWindows() ? "onnxruntime.dll" : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var folder = Path.GetDirectoryName(typeof(NativeRuntime).Assembly.Location)!;
        yield return Path.Combine(folder, "runtimes", $"{os}-{architecture}", "native", file);
    }
}
