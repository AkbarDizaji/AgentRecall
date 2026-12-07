using System.Runtime.InteropServices;

namespace AgentRecall.Infrastructure.Persistence;

/// <summary>Converts a vector to and from the little-endian float32 bytes it is stored as.</summary>
internal static class VectorBytes
{
    public static byte[] From(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    public static float[] To(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray();
}
