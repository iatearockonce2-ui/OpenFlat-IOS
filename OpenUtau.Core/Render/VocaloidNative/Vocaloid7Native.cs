using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenUtau.Core.Render.VocaloidNative;

internal sealed record Vocaloid7RenderResult(
    float[] Samples,
    float[] Pitches,
    double PitchFrameMs,
    string PhonemesJson,
    string PositionsJson);

/// <summary>
/// Managed ownership boundary for the native VOCALOID 7 engine ABI.
/// The native archive is linked by the iOS app; no engine is loaded until a
/// caller invokes one of these methods.
/// </summary>
internal static class Vocaloid7Native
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
        public IntPtr PhonemesJson;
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

    [DllImport(Library, EntryPoint = "openv7_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Free(IntPtr pointer);

    [DllImport(Library, EntryPoint = "openv7_manifest_json", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ManifestJson(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string directory,
        out IntPtr error);

    [DllImport(Library, EntryPoint = "openv7_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern VoiceHandle Open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string directory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? voiceType,
        int speaker,
        int nativeLanguage,
        out IntPtr error);

    [DllImport(Library, EntryPoint = "openv7_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeClose(IntPtr voice);

    [DllImport(Library, EntryPoint = "openv7_speakers_json", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SpeakersJson(VoiceHandle voice);

    [DllImport(Library, EntryPoint = "openv7_render", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Render(
        VoiceHandle voice,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string scoreJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? nativeDirectory,
        ref NativeRender result,
        out IntPtr error);

    [DllImport(Library, EntryPoint = "openv7_render_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void RenderFree(ref NativeRender result);

    internal static string ReadManifest(string directory)
    {
        IntPtr error;
        IntPtr json = ManifestJson(directory, out error);
        if (json == IntPtr.Zero)
        {
            throw TakeError(error, "The voicebank manifest could not be read.");
        }
        try
        {
            return Marshal.PtrToStringUTF8(json) ?? "{}";
        }
        finally
        {
            Free(json);
        }
    }

    internal static VoiceHandle OpenVoice(
        string directory,
        string? voiceType = null,
        int speaker = -1,
        int nativeLanguage = 0)
    {
        IntPtr error;
        VoiceHandle voice = Open(directory, voiceType, speaker, nativeLanguage, out error);
        if (voice.IsInvalid)
        {
            voice.Dispose();
            throw TakeError(error, "The voicebank could not be opened.");
        }
        ReleaseError(error);
        return voice;
    }

    internal static string ReadSpeakers(VoiceHandle voice)
    {
        IntPtr json = SpeakersJson(voice);
        if (json == IntPtr.Zero)
        {
            throw new InvalidOperationException("The voicebank speaker list could not be read.");
        }
        try
        {
            return Marshal.PtrToStringUTF8(json) ?? "[]";
        }
        finally
        {
            Free(json);
        }
    }

    internal static Vocaloid7RenderResult RenderScore(
        VoiceHandle voice,
        string scoreJson,
        string? nativeDirectory = null)
    {
        // The native English G2P frontend reads this bundled data file when a
        // note has no explicit phoneme hint. Detect the missing dependency here,
        // before entering native code, and explain exactly how to fix the install.
        ValidateG2pDependencies(scoreJson, nativeDirectory);

        NativeRender native = default;
        IntPtr error;
        try
        {
            if (Render(voice, scoreJson, nativeDirectory, ref native, out error) == 0)
            {
                throw TakeError(error, "The score could not be rendered.");
            }
            ReleaseError(error);

            int sampleCount = CheckedLength(native.SampleCount, "sample");
            int pitchCount = CheckedLength(native.PitchCount, "pitch");
            var samples = new float[sampleCount];
            var pitches = new float[pitchCount];
            if (sampleCount > 0)
            {
                if (native.Samples == IntPtr.Zero) throw new InvalidOperationException("The native renderer returned a null sample buffer.");
                Marshal.Copy(native.Samples, samples, 0, sampleCount);
            }
            if (pitchCount > 0)
            {
                if (native.Pitches == IntPtr.Zero) throw new InvalidOperationException("The native renderer returned a null pitch buffer.");
                Marshal.Copy(native.Pitches, pitches, 0, pitchCount);
            }
            return new Vocaloid7RenderResult(
                samples,
                pitches,
                native.PitchFrameMs,
                ReadUtf8(native.PhonemesJson),
                ReadUtf8(native.PositionsJson));
        }
        finally
        {
            RenderFree(ref native);
        }
    }

    private static void ValidateG2pDependencies(string scoreJson, string? nativeDirectory)
    {
        using JsonDocument score = JsonDocument.Parse(scoreJson);
        if (!score.RootElement.TryGetProperty("notes", out JsonElement notes)
            || notes.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        bool needsEnglishDictionary = notes.EnumerateArray().Any(note =>
        {
            int language = note.TryGetProperty("languageId", out JsonElement id)
                && id.TryGetInt32(out int value)
                    ? value
                    : score.RootElement.TryGetProperty("languageId", out JsonElement scoreId)
                        && scoreId.TryGetInt32(out int scoreLanguage)
                            ? scoreLanguage
                            : 0;
            bool hasHint = note.TryGetProperty("phonemes", out JsonElement phonemes)
                && phonemes.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(phonemes.GetString());
            return language == 1 && !hasHint;
        });

        if (!needsEnglishDictionary)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(nativeDirectory))
        {
            throw new InvalidOperationException(
                "VOCALOID 7 English phonemization requires the native dependency folder, but no dependency path was provided.");
        }

        string dictionary = Path.Combine(nativeDirectory, "G2PAManager_ENG.dll");
        if (!File.Exists(dictionary))
        {
            throw new FileNotFoundException(
                "VOCALOID 7 cannot phonemize English lyrics because G2PAManager_ENG.dll is missing from the native dependency folder. Restore the complete VOCALOID 7 runtime dependencies and try again.",
                dictionary);
        }
    }

    private static int CheckedLength(nuint length, string bufferName)
    {
        if (length > int.MaxValue)
        {
            throw new InvalidOperationException($"The native {bufferName} buffer is too large.");
        }
        return (int)length;
    }

    private static string ReadUtf8(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return "[]";
        return Marshal.PtrToStringUTF8(pointer) ?? "[]";
    }

    private static Exception TakeError(IntPtr error, string fallback)
    {
        if (error == IntPtr.Zero)
        {
            return new InvalidOperationException(fallback);
        }
        try
        {
            string message = Marshal.PtrToStringUTF8(error) ?? fallback;
            return new InvalidOperationException(message);
        }
        finally
        {
            Free(error);
        }
    }

    private static void ReleaseError(IntPtr error)
    {
        if (error != IntPtr.Zero)
        {
            Free(error);
        }
    }
}
