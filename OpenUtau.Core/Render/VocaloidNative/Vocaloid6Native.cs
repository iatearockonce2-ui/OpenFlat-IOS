using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenUtau.Core.Render.VocaloidNative;

internal sealed record Vocaloid6RenderResult(
    float[] Samples,
    float[] Pitches,
    double PitchFrameMs,
    string NotesJson,
    string PositionsJson);

/// <summary>
/// Managed ownership boundary for the native VOCALOID 6 Rust bridge.
/// The iOS app links the bridge as a static archive.
/// </summary>
internal static class Vocaloid6Native
{
    private const string Library = "__Internal";

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRender
    {
        public IntPtr Samples;
        public nuint SampleCount;
        public IntPtr Pitches;
        public nuint PitchCount;
        public double PitchFrameMs;
        public IntPtr NotesJson;
        public IntPtr PositionsJson;
    }

    internal sealed class VoiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public VoiceHandle() : base(true) { }

        protected override bool ReleaseHandle()
        {
            NativeClose(handle);
            return true;
        }
    }

    [DllImport(Library, EntryPoint = "vocaloid6_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Free(IntPtr pointer);

    [DllImport(Library, EntryPoint = "vocaloid6_scan", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Scan(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string root,
        out IntPtr error);

    internal static string ScanVoices(string root)
    {
        IntPtr json = Scan(root, out IntPtr error);
        if (json == IntPtr.Zero)
        {
            throw TakeError(error, "VOCALOID6 voicebanks could not be scanned.");
        }
        ReleaseError(error);
        try { return Marshal.PtrToStringUTF8(json) ?? "{\"voices\":[],\"warnings\":[]}"; }
        finally { Free(json); }
    }

    [DllImport(Library, EntryPoint = "vocaloid6_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern VoiceHandle Open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string directory,
        int speaker,
        out IntPtr error);

    [DllImport(Library, EntryPoint = "vocaloid6_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeClose(IntPtr engine);

    [DllImport(Library, EntryPoint = "vocaloid6_render", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Render(
        VoiceHandle engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string scoreJson,
        ref NativeRender result,
        out IntPtr error);

    [DllImport(Library, EntryPoint = "vocaloid6_render_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void RenderFree(ref NativeRender result);

    internal static VoiceHandle OpenVoice(string directory, int speaker = -1)
    {
        VoiceHandle engine = Open(directory, speaker, out IntPtr error);
        if (engine.IsInvalid)
        {
            engine.Dispose();
            throw TakeError(error, "The VOCALOID6 voicebank could not be opened.");
        }
        ReleaseError(error);
        return engine;
    }

    internal static Vocaloid6RenderResult RenderScore(VoiceHandle engine, string scoreJson)
    {
        NativeRender native = default;
        try
        {
            if (Render(engine, scoreJson, ref native, out IntPtr error) == 0)
            {
                throw TakeError(error, "The VOCALOID6 score could not be rendered.");
            }
            ReleaseError(error);

            int sampleCount = CheckedLength(native.SampleCount, "sample");
            int pitchCount = CheckedLength(native.PitchCount, "pitch");
            var samples = new float[sampleCount];
            var pitches = new float[pitchCount];
            if (sampleCount > 0)
            {
                if (native.Samples == IntPtr.Zero) throw new InvalidOperationException("The VOCALOID6 renderer returned a null sample buffer.");
                Marshal.Copy(native.Samples, samples, 0, sampleCount);
            }
            if (pitchCount > 0)
            {
                if (native.Pitches == IntPtr.Zero) throw new InvalidOperationException("The VOCALOID6 renderer returned a null pitch buffer.");
                Marshal.Copy(native.Pitches, pitches, 0, pitchCount);
            }
            return new Vocaloid6RenderResult(
                samples,
                pitches,
                native.PitchFrameMs,
                ReadUtf8(native.NotesJson),
                ReadUtf8(native.PositionsJson));
        }
        finally
        {
            RenderFree(ref native);
        }
    }

    private static int CheckedLength(nuint length, string bufferName)
    {
        if (length > int.MaxValue) throw new InvalidOperationException($"The native VOCALOID6 {bufferName} buffer is too large.");
        return (int)length;
    }

    private static string ReadUtf8(IntPtr pointer)
        => pointer == IntPtr.Zero ? "[]" : Marshal.PtrToStringUTF8(pointer) ?? "[]";

    private static Exception TakeError(IntPtr error, string fallback)
    {
        if (error == IntPtr.Zero) return new InvalidOperationException(fallback);
        try { return new InvalidOperationException(Marshal.PtrToStringUTF8(error) ?? fallback); }
        finally { Free(error); }
    }

    private static void ReleaseError(IntPtr error)
    {
        if (error != IntPtr.Zero) Free(error);
    }
}
