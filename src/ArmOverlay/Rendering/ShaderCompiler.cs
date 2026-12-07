using System.Runtime.InteropServices;

namespace ArmOverlay.Rendering;

/// <summary>
/// Thin wrapper over D3DCompile (d3dcompiler_47.dll, shipped with Windows). Runtime compilation is
/// used by the prototype; production builds precompile shaders/Filters.hlsl with fxc into Filters.cso
/// at CI time and this class simply loads the blob.
/// </summary>
public static class ShaderCompiler
{
    [DllImport("d3dcompiler_47.dll", SetLastError = true)]
    private static extern int D3DCompile(
        IntPtr pSrcData, UIntPtr SrcDataSize, string? pSourceName, IntPtr pDefines, IntPtr pInclude,
        string pEntrypoint, string pShaderProfile, uint Flags1, uint Flags2,
        out IntPtr ppCode, out IntPtr ppErrorMsgs);

    // D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_ENABLE_STRICTNESS
    private const uint CompileFlags = 0x400 | 0x2;

    /// <summary>Compiles HLSL source to shader bytecode; returns null and logs errors on failure.</summary>
    public static byte[]? CompileToBlob(string hlslSource, string entryPoint, string profile)
    {
        byte[] srcBytes = System.Text.Encoding.UTF8.GetBytes(hlslSource + "\0");
        IntPtr srcPtr = Marshal.AllocHGlobal(srcBytes.Length);
        try
        {
            Marshal.Copy(srcBytes, 0, srcPtr, srcBytes.Length);
            int hr = D3DCompile(srcPtr, (UIntPtr)srcBytes.Length, "Filters.hlsl",
                                IntPtr.Zero, IntPtr.Zero, entryPoint, profile,
                                CompileFlags, 0, out IntPtr code, out IntPtr errors);
            if (errors != IntPtr.Zero)
            {
                string msg = Marshal.PtrToStringAnsi(errors) ?? "";
                if (!string.IsNullOrWhiteSpace(msg))
                    System.Diagnostics.Debug.WriteLine($"[{entryPoint}/{profile}] {msg}");
            }
            if (hr != 0 || code == IntPtr.Zero) return null;

            // ID3DBlob: GetBufferSize at vtbl slot 2 (after QueryInterface/AddRef/Release), GetBufferPointer slot 1.
            var vtbl = Marshal.ReadIntPtr(code);
            var getBuf = Marshal.ReadIntPtr(vtbl, 1 * IntPtr.Size);
            var getSize = Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size);
            IntPtr buf = Marshal.GetDelegateForFunctionPointer<GetBufferPtr>(getBuf)(code);
            nuint size = Marshal.GetDelegateForFunctionPointer<GetSizeT>(getSize)(code);
            var result = new byte[(int)size];
            Marshal.Copy(buf, result, 0, result.Length);

            Marshal.Release(code);
            if (errors != IntPtr.Zero) Marshal.Release(errors);
            return result;
        }
        finally { Marshal.FreeHGlobal(srcPtr); }
    }

    private delegate IntPtr GetBufferPtr(IntPtr blob);
    private delegate nuint GetSizeT(IntPtr blob);
}
