using Xunit;

namespace HaltechRead.Tests;

/// <summary>Shared fixture helpers for the replay/simulate-driven test classes.</summary>
internal static class TestSupport
{
    /// <summary>Writes a big-endian integer into a region image at the given offset.</summary>
    public static void Put(byte[] buffer, int offset, long value, int bytes)
    {
        for (var i = 0; i < bytes; i++)
            buffer[offset + i] = (byte)(value >> (8 * (bytes - 1 - i)));
    }

    /// <summary>Waits for a logger condition to become true; fails the test on timeout.</summary>
    public static void SpinUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            Thread.Sleep(50);
        Assert.True(condition(), "condition not reached in time");
    }
}
