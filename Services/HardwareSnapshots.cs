namespace HardwareMonitor.Services;

public sealed record CpuSnapshot(
    double UsagePercent,
    double PeakThreadPercent,
    double? EffectiveClockGhz,
    int PhysicalCores,
    int LogicalProcessors,
    bool HasHybridCores);

public sealed record GpuSnapshot(
    string? AdapterName,
    bool IsIntegrated,
    double? UsagePercent,
    int? TemperatureCelsius,
    ulong? DedicatedUsedBytes,
    ulong? DedicatedTotalBytes,
    ulong? SharedUsedBytes,
    ulong? SharedTotalBytes);

public sealed record RamSnapshot(
    double UsagePercent,
    ulong UsedBytes,
    ulong TotalBytes,
    ulong AvailableBytes,
    ulong CommitUsedBytes,
    ulong CommitLimitBytes,
    double CommitPercent,
    ulong SystemCacheBytes);

public sealed record HardwareSnapshot(
    CpuSnapshot Cpu,
    GpuSnapshot Gpu,
    RamSnapshot Ram);
