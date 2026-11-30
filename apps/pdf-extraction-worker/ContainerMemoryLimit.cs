namespace Taslim.PdfExtractionWorker;

public static class ContainerMemoryLimit
{
    private const long V1UnlimitedSentinelFloor = 1L << 60;

    /// <summary>
    /// Reads the hard memory limit visible to this process from cgroup v2 or v1. A missing file,
    /// cgroup "max", or the v1 unlimited sentinel is not containment and returns null.
    /// </summary>
    public static long? ReadFiniteLimitBytes(string cgroupV2Path = "/sys/fs/cgroup/memory.max", string cgroupV1Path = "/sys/fs/cgroup/memory/memory.limit_in_bytes")
    {
        var v2 = ReadLimitFile(cgroupV2Path, v1: false);
        if (v2.HasValue) return v2;
        return ReadLimitFile(cgroupV1Path, v1: true);
    }

    public static bool TryParseFiniteLimit(string? value, bool v1, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "max", StringComparison.OrdinalIgnoreCase)) return false;
        if (!long.TryParse(value.Trim(), out var parsed) || parsed <= 0) return false;
        if (v1 && parsed >= V1UnlimitedSentinelFloor) return false;
        bytes = parsed;
        return true;
    }

    private static long? ReadLimitFile(string path, bool v1)
    {
        try
        {
            return File.Exists(path) && TryParseFiniteLimit(File.ReadAllText(path), v1, out var bytes) ? bytes : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
