using System.Reflection;
using System.Runtime.InteropServices;

namespace Yuai.Source;

/// <summary>
/// Cross-platform P/Invoke bindings to the Rust `yuai` C ABI (`libyuai.dylib` / `libyuai.so` / `yuai.dll`).
/// </summary>
public static class NativeBridge
{
    private const string LibName = "yuai";

    static NativeBridge()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeBridge).Assembly, ResolveLibrary);
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibName) return IntPtr.Zero;

        var envPath = Environment.GetEnvironmentVariable("YUAI_LIB_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && NativeLibrary.TryLoad(envPath, out var envHandle))
        {
            return envHandle;
        }

        var fileName = OperatingSystem.IsMacOS() ? "libyuai.dylib"
            : OperatingSystem.IsWindows() ? "yuai.dll"
            : "libyuai.so";

        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, fileName),
            Path.GetFullPath(Path.Combine(baseDir, "../../../../../yuai/target/release", fileName)),
            Path.GetFullPath(Path.Combine(baseDir, "../../../../../yuai/target/debug", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "../yuai/target/release", fileName)),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "../yuai/target/debug", fileName)),
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
            {
                return handle;
            }
        }

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallback)
            ? fallback
            : IntPtr.Zero;
    }

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_compile(byte[] srcPtr, nuint srcLen, out nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_init_with_target(
        byte[] bundlePtr,
        nuint bundleLen,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string routeJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string targetJson,
        out IntPtr outBatchJson
    );

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_restore(
        byte[] bundlePtr,
        nuint bundleLen,
        byte[] snapPtr,
        nuint snapLen
    );

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_dispatch(
        IntPtr vm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string inputJson
    );

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_set_target(
        IntPtr vm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string targetJson
    );

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_tree_json(IntPtr vm);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_stats_json(IntPtr vm);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_vm_snapshot(IntPtr vm, out nuint outLen);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void yuai_vm_free(IntPtr vm);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_snapshot_sign(
        byte[] snapPtr,
        nuint snapLen,
        byte[] secretPtr,
        nuint secretLen,
        out nuint outLen
    );

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr yuai_snapshot_verify(
        byte[] signedPtr,
        nuint signedLen,
        byte[] secretPtr,
        nuint secretLen,
        out nuint outLen
    );

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void yuai_string_free(IntPtr ptr);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void yuai_bytes_free(IntPtr ptr, nuint len);

    public static string? TakeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUTF8(ptr);
        }
        finally
        {
            yuai_string_free(ptr);
        }
    }

    public static byte[] TakeBytes(IntPtr ptr, nuint len)
    {
        if (ptr == IntPtr.Zero) return Array.Empty<byte>();
        try
        {
            var buf = new byte[(int)len];
            if (len > 0)
            {
                Marshal.Copy(ptr, buf, 0, (int)len);
            }
            return buf;
        }
        finally
        {
            yuai_bytes_free(ptr, len);
        }
    }
}
