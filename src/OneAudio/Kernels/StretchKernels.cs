using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace OneAudio.Kernels;

/// <summary>
/// The waveform-similarity inner loop of the time stretcher: a dot product of two equally long windows of interleaved
/// samples. The caller has already sized both spans. <see cref="DotScalar"/> is the reference; the vector versions add
/// the same products in a different order, so results agree to float rounding, not bit for bit.
/// </summary>
internal static class StretchKernels
{
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (Vector512.IsHardwareAccelerated && a.Length >= 64) return DotV512(a, b);
        if (Vector256.IsHardwareAccelerated && a.Length >= 32) return DotV256(a, b);
        if (Vector128.IsHardwareAccelerated && a.Length >= 16) return DotV128(a, b);
        return DotScalar(a, b);
    }

    public static float DotScalar(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        Check(a, b);
        float s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        int i = 0;
        for (; i + 4 <= a.Length; i += 4)
        {
            s0 += a[i] * b[i];
            s1 += a[i + 1] * b[i + 1];
            s2 += a[i + 2] * b[i + 2];
            s3 += a[i + 3] * b[i + 3];
        }
        for (; i < a.Length; i++) s0 += a[i] * b[i];
        return (s0 + s1) + (s2 + s3);
    }

    public static float DotV128(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        Check(a, b);
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);
        Vector128<float> s0 = default, s1 = default, s2 = default, s3 = default;
        int i = 0, n = a.Length;
        for (; i + 16 <= n; i += 16)
        {
            s0 += Vector128.LoadUnsafe(ref ra, (nuint)i) * Vector128.LoadUnsafe(ref rb, (nuint)i);
            s1 += Vector128.LoadUnsafe(ref ra, (nuint)i + 4) * Vector128.LoadUnsafe(ref rb, (nuint)i + 4);
            s2 += Vector128.LoadUnsafe(ref ra, (nuint)i + 8) * Vector128.LoadUnsafe(ref rb, (nuint)i + 8);
            s3 += Vector128.LoadUnsafe(ref ra, (nuint)i + 12) * Vector128.LoadUnsafe(ref rb, (nuint)i + 12);
        }
        float sum = Vector128.Sum((s0 + s1) + (s2 + s3));
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    public static float DotV256(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        Check(a, b);
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);
        Vector256<float> s0 = default, s1 = default, s2 = default, s3 = default;
        int i = 0, n = a.Length;
        for (; i + 32 <= n; i += 32)
        {
            s0 += Vector256.LoadUnsafe(ref ra, (nuint)i) * Vector256.LoadUnsafe(ref rb, (nuint)i);
            s1 += Vector256.LoadUnsafe(ref ra, (nuint)i + 8) * Vector256.LoadUnsafe(ref rb, (nuint)i + 8);
            s2 += Vector256.LoadUnsafe(ref ra, (nuint)i + 16) * Vector256.LoadUnsafe(ref rb, (nuint)i + 16);
            s3 += Vector256.LoadUnsafe(ref ra, (nuint)i + 24) * Vector256.LoadUnsafe(ref rb, (nuint)i + 24);
        }
        float sum = Vector256.Sum((s0 + s1) + (s2 + s3));
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    public static float DotV512(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        Check(a, b);
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);
        Vector512<float> s0 = default, s1 = default, s2 = default, s3 = default;
        int i = 0, n = a.Length;
        for (; i + 64 <= n; i += 64)
        {
            s0 += Vector512.LoadUnsafe(ref ra, (nuint)i) * Vector512.LoadUnsafe(ref rb, (nuint)i);
            s1 += Vector512.LoadUnsafe(ref ra, (nuint)i + 16) * Vector512.LoadUnsafe(ref rb, (nuint)i + 16);
            s2 += Vector512.LoadUnsafe(ref ra, (nuint)i + 32) * Vector512.LoadUnsafe(ref rb, (nuint)i + 32);
            s3 += Vector512.LoadUnsafe(ref ra, (nuint)i + 48) * Vector512.LoadUnsafe(ref rb, (nuint)i + 48);
        }
        float sum = Vector512.Sum((s0 + s1) + (s2 + s3));
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    private static void Check(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) throw new ArgumentException("Window lengths differ.");
    }
}
