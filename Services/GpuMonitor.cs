using System.Runtime.InteropServices;

namespace HardwareMonitor.Services;

/// <summary>
/// Monitors the primary high-performance discrete GPU (falling back to iGPU if none exists),
/// filtered strictly by adapter LUID and gaming-relevant engines (3D / Compute / Graphics / VR).
/// </summary>
public sealed class GpuMonitor : IDisposable
{
  private const uint DxgiAdapterFlagSoftware = 2;
  private const uint DxgiGpuPreferenceHighPerformance = 2;
  private const uint NvidiaVendorId = 0x10DE;
  private const int IDxgiFactory1EnumAdapters1Slot = 12;
  private const int IDxgiFactory6EnumAdapterByGpuPreferenceSlot = 29;
  private const int IDxgiAdapter1GetDesc1Slot = 10;
  private const uint KmtQueryAdapterType = 15;
  private const int EmptyTicksBeforeReinit = 3;
  private static readonly TimeSpan ReinitCooldown = TimeSpan.FromSeconds(5);

  private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
  private static readonly Guid IidDxgiFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
  private static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");

  private readonly PdhQuerySession _pdh = new();
  private readonly List<(string InstanceName, double Value)> _engineSampleScratch = new();
  private readonly Dictionary<string, double> _primaryEngineGroups = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<string, double> _fallbackEngineGroups = new(StringComparer.OrdinalIgnoreCase);

  private GpuAdapterInfo? _adapter;
  private NvApiGpuTelemetry? _nvApi;
  private IntPtr _engineCounter;
  private IntPtr _dedicatedCounter;
  private IntPtr _sharedCounter;
  private bool _engineCounterAdded;
  private int _consecutiveEmptyOrFailedTicks;
  private DateTime _lastInitUtc = DateTime.MinValue;
  private bool _disposed;

  public GpuMonitor()
  {
    Initialize();
  }

  public GpuSnapshot Read()
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    double? nvUsage = null;
    int? temperatureCelsius = null;
    if (_nvApi is not null)
      _ = _nvApi.TryRead(out nvUsage, out temperatureCelsius);

    if (!nvUsage.HasValue && !_engineCounterAdded && _adapter is not null && _pdh.IsOpen)
      EnsureEngineCounterAdded(FormatLuidToken(_adapter.LuidHighPart, _adapter.LuidLowPart));

    if (_adapter is null || !_pdh.IsOpen || !_pdh.Collect())
    {
      if (nvUsage.HasValue)
        _consecutiveEmptyOrFailedTicks = 0;
      else
        HandleEmptyOrFailedTick();

      return new GpuSnapshot(
          _adapter?.Name,
          _adapter?.IsIntegrated ?? false,
          nvUsage,
          temperatureCelsius,
          null,
          _adapter?.DedicatedTotalBytes,
          null,
          _adapter?.SharedTotalBytes);
    }

    double? usage = nvUsage ?? ReadGamingEngineUsage();
    ulong? dedicatedUsed = ReadMemorySum(_dedicatedCounter);
    ulong? sharedUsed = ReadMemorySum(_sharedCounter);

    if (usage is null && dedicatedUsed is null)
      HandleEmptyOrFailedTick();
    else
      _consecutiveEmptyOrFailedTicks = 0;

    return new GpuSnapshot(
        _adapter.Name,
        _adapter.IsIntegrated,
        usage,
        temperatureCelsius,
        dedicatedUsed,
        _adapter.DedicatedTotalBytes,
        sharedUsed,
        _adapter.SharedTotalBytes);
  }

  private void HandleEmptyOrFailedTick()
  {
    _consecutiveEmptyOrFailedTicks++;
    if (_consecutiveEmptyOrFailedTicks >= EmptyTicksBeforeReinit &&
        DateTime.UtcNow - _lastInitUtc >= ReinitCooldown)
    {
      Initialize();
    }
  }

  private void Initialize()
  {
    _lastInitUtc = DateTime.UtcNow;
    _consecutiveEmptyOrFailedTicks = 0;

    _pdh.Reset();
    _nvApi?.Dispose();
    _nvApi = null;
    _engineCounter = IntPtr.Zero;
    _dedicatedCounter = IntPtr.Zero;
    _sharedCounter = IntPtr.Zero;
    _engineCounterAdded = false;

    _adapter = DiscoverPrimaryAdapter();
    if (_adapter is null)
      return;

    bool skipEngineCounter = false;
    if (_adapter.VendorId == NvidiaVendorId)
    {
      _nvApi = NvApiGpuTelemetry.TryCreate(_adapter.Name);
      if (_nvApi is not null &&
          _nvApi.TryRead(out double? primeUsage, out _) &&
          primeUsage.HasValue)
      {
        skipEngineCounter = true;
      }
    }

    if (!_pdh.Open())
      return;

    string luidToken = FormatLuidToken(_adapter.LuidHighPart, _adapter.LuidLowPart);
    if (!skipEngineCounter)
      EnsureEngineCounterAdded(luidToken);

    _dedicatedCounter = _pdh.TryAddEnglishCounter($@"\GPU Adapter Memory({luidToken}*)\Dedicated Usage");
    _sharedCounter = _pdh.TryAddEnglishCounter($@"\GPU Adapter Memory({luidToken}*)\Shared Usage");

    if (_engineCounter != IntPtr.Zero ||
        _dedicatedCounter != IntPtr.Zero ||
        _sharedCounter != IntPtr.Zero)
    {
      // Prime rate counters (Utilization Percentage) for the next sample.
      _ = _pdh.Collect();
    }
  }

  private void EnsureEngineCounterAdded(string luidToken)
  {
    if (_engineCounterAdded || !_pdh.IsOpen)
      return;

    _engineCounterAdded = true;
    _engineCounter = _pdh.TryAddEnglishCounter($@"\GPU Engine(*{luidToken}*)\Utilization Percentage");
  }

  private double? ReadGamingEngineUsage()
  {
    if (_engineCounter == IntPtr.Zero)
      return null;

    _engineSampleScratch.Clear();
    bool hasAnySample = _pdh.ReadArray(
        _engineCounter,
        PdhQuerySession.PdhFmtDouble,
        (name, value) => _engineSampleScratch.Add((name, value.doubleValue)),
        skipNonPositiveDoubleNames: true);

    if (!hasAnySample)
      return null;

    if (_engineSampleScratch.Count == 0)
      return 0.0;

    return AggregateGamingEngineUsage(
        _engineSampleScratch,
        _primaryEngineGroups,
        _fallbackEngineGroups) ?? 0.0;
  }

  private ulong? ReadMemorySum(IntPtr counter)
  {
    if (counter == IntPtr.Zero)
      return null;

    return _pdh.TrySumLargeArray(counter, out ulong total) ? total : null;
  }

  internal static string FormatLuidToken(int highPart, uint lowPart)
  {
    return $"luid_0x{highPart:x8}_0x{lowPart:x8}";
  }

  internal static double? AggregateGamingEngineUsage(
      IReadOnlyList<(string InstanceName, double Value)> samples,
      Dictionary<string, double>? primaryBuffer = null,
      Dictionary<string, double>? fallbackBuffer = null)
  {
    if (samples.Count == 0)
      return null;

    var primaryGroups = primaryBuffer ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    var fallbackGroups = fallbackBuffer ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    primaryGroups.Clear();
    fallbackGroups.Clear();

    var primaryLookup = primaryGroups.GetAlternateLookup<ReadOnlySpan<char>>();
    var fallbackLookup = fallbackGroups.GetAlternateLookup<ReadOnlySpan<char>>();

    foreach ((string instanceName, double value) in samples)
    {
      if (!double.IsFinite(value) || value < 0)
        continue;

      ReadOnlySpan<char> groupKey = StripPidPrefix(instanceName.AsSpan());
      ReadOnlySpan<char> engineType = ExtractEngineType(groupKey);

      if (IsGamingEngineType(engineType))
      {
        primaryLookup.TryGetValue(groupKey, out double existing);
        primaryLookup[groupKey] = existing + value;
      }
      else if (!IsExcludedNonRenderEngine(engineType))
      {
        fallbackLookup.TryGetValue(groupKey, out double existing);
        fallbackLookup[groupKey] = existing + value;
      }
    }

    if (primaryGroups.Count > 0)
      return primaryGroups.Values.Max(x => Math.Clamp(x, 0.0, 100.0));

    if (fallbackGroups.Count > 0)
      return fallbackGroups.Values.Max(x => Math.Clamp(x, 0.0, 100.0));

    return null;
  }

  internal static ReadOnlySpan<char> StripPidPrefix(ReadOnlySpan<char> instanceName)
  {
    int luidIdx = instanceName.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
    return luidIdx >= 0 ? instanceName[(luidIdx + 1)..] : instanceName;
  }

  internal static ReadOnlySpan<char> ExtractEngineType(ReadOnlySpan<char> instanceName)
  {
    const string token = "_engtype_";
    int idx = instanceName.LastIndexOf(token, StringComparison.OrdinalIgnoreCase);
    if (idx < 0)
      return ReadOnlySpan<char>.Empty;

    return instanceName[(idx + token.Length)..];
  }

  internal static bool IsGamingEngineType(ReadOnlySpan<char> engineType)
  {
    if (engineType.IsEmpty)
      return false;

    return engineType.Contains("3d", StringComparison.OrdinalIgnoreCase)
        || engineType.StartsWith("compute", StringComparison.OrdinalIgnoreCase)
        || engineType.StartsWith("graphics", StringComparison.OrdinalIgnoreCase)
        || engineType.Equals("vr", StringComparison.OrdinalIgnoreCase);
  }

  internal static bool IsExcludedNonRenderEngine(ReadOnlySpan<char> engineType)
  {
    if (engineType.IsEmpty)
      return true;

    return engineType.StartsWith("video", StringComparison.OrdinalIgnoreCase)
        || engineType.Equals("copy", StringComparison.OrdinalIgnoreCase)
        || engineType.Equals("security", StringComparison.OrdinalIgnoreCase)
        || engineType.Equals("legacyoverlay", StringComparison.OrdinalIgnoreCase);
  }

  internal static GpuAdapterInfo? SelectBestGamingAdapter(
      IReadOnlyList<GpuAdapterInfo> candidates,
      bool orderedByPreference)
  {
    GpuAdapterInfo? firstDiscrete = null;
    GpuAdapterInfo? bestDiscrete = null;
    GpuAdapterInfo? firstIntegrated = null;
    GpuAdapterInfo? bestIntegrated = null;

    foreach (var candidate in candidates)
    {
      if (candidate.IsSoftware || candidate.IsComputeOnly)
        continue;

      if (!candidate.IsIntegrated)
      {
        firstDiscrete ??= candidate;
        if (bestDiscrete is null || candidate.DedicatedTotalBytes > bestDiscrete.DedicatedTotalBytes)
          bestDiscrete = candidate;
      }
      else
      {
        firstIntegrated ??= candidate;
        ulong candidatePool = candidate.DedicatedTotalBytes + candidate.SharedTotalBytes;
        ulong bestPool = bestIntegrated is null
            ? 0
            : bestIntegrated.DedicatedTotalBytes + bestIntegrated.SharedTotalBytes;
        if (bestIntegrated is null || candidatePool > bestPool)
          bestIntegrated = candidate;
      }
    }

    if (orderedByPreference)
      return firstDiscrete ?? firstIntegrated;

    return bestDiscrete ?? bestIntegrated;
  }

  private static GpuAdapterInfo? DiscoverPrimaryAdapter()
  {
    var candidates = new List<GpuAdapterInfo>();
    bool orderedByPreference = TryEnumerateByHighPerformancePreference(candidates);

    if (!orderedByPreference)
    {
      candidates.Clear();
      TryEnumerateLegacyAdapters(candidates);
    }

    return SelectBestGamingAdapter(candidates, orderedByPreference);
  }

  private static bool TryEnumerateByHighPerformancePreference(List<GpuAdapterInfo> candidates)
  {
    Guid iidFactory6 = IidDxgiFactory6;
    if (CreateDXGIFactory1(in iidFactory6, out IntPtr factory) != 0 || factory == IntPtr.Zero)
      return false;

    try
    {
      IntPtr factoryVtable = Marshal.ReadIntPtr(factory);
      var enumByPref = Marshal.GetDelegateForFunctionPointer<EnumAdapterByGpuPreferenceDelegate>(
          Marshal.ReadIntPtr(factoryVtable, IDxgiFactory6EnumAdapterByGpuPreferenceSlot * IntPtr.Size));

      Guid iidAdapter1 = IidDxgiAdapter1;
      uint index = 0;

      while (enumByPref(
                 factory,
                 index++,
                 DxgiGpuPreferenceHighPerformance,
                 in iidAdapter1,
                 out IntPtr adapter) == 0 &&
             adapter != IntPtr.Zero)
      {
        try
        {
          if (TryReadAdapterCandidate(adapter, out GpuAdapterInfo? info) && info is not null)
            candidates.Add(info);
        }
        finally
        {
          Marshal.Release(adapter);
        }
      }

      return candidates.Count > 0;
    }
    catch
    {
      return false;
    }
    finally
    {
      Marshal.Release(factory);
    }
  }

  private static void TryEnumerateLegacyAdapters(List<GpuAdapterInfo> candidates)
  {
    Guid iidFactory1 = IidDxgiFactory1;
    if (CreateDXGIFactory1(in iidFactory1, out IntPtr factory) != 0 || factory == IntPtr.Zero)
      return;

    try
    {
      IntPtr factoryVtable = Marshal.ReadIntPtr(factory);
      var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
          Marshal.ReadIntPtr(factoryVtable, IDxgiFactory1EnumAdapters1Slot * IntPtr.Size));

      uint index = 0;
      while (enumAdapters1(factory, index++, out IntPtr adapter) == 0 && adapter != IntPtr.Zero)
      {
        try
        {
          if (TryReadAdapterCandidate(adapter, out GpuAdapterInfo? info) && info is not null)
            candidates.Add(info);
        }
        finally
        {
          Marshal.Release(adapter);
        }
      }
    }
    catch
    {
      // Best-effort adapter discovery.
    }
    finally
    {
      Marshal.Release(factory);
    }
  }

  private static bool TryReadAdapterCandidate(IntPtr adapter, out GpuAdapterInfo? info)
  {
    info = null;
    IntPtr adapterVtable = Marshal.ReadIntPtr(adapter);
    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
        Marshal.ReadIntPtr(adapterVtable, IDxgiAdapter1GetDesc1Slot * IntPtr.Size));

    if (getDesc1(adapter, out DXGI_ADAPTER_DESC1 desc) != 0)
      return false;

    bool dxgiSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0 ||
                        desc.Description.Contains("Microsoft Basic Render Driver", StringComparison.OrdinalIgnoreCase);

    bool isIntegrated;
    bool isSoftware = dxgiSoftware;
    bool isComputeOnly = false;

    if (TryQueryD3DKmtAdapterType(desc.LuidHighPart, desc.LuidLowPart, out uint typeFlags))
    {
      isSoftware |= (typeFlags & (1u << 2)) != 0;      // SoftwareDevice
      isIntegrated = (typeFlags & (1u << 5)) != 0;     // HybridIntegrated
      isComputeOnly = (typeFlags & (1u << 11)) != 0;   // ComputeOnly
    }
    else
    {
      isIntegrated = desc.DedicatedVideoMemory <= 512UL * 1024 * 1024 &&
                     desc.SharedSystemMemory > desc.DedicatedVideoMemory;
    }

    info = new GpuAdapterInfo(
        desc.Description?.Trim() ?? string.Empty,
        desc.LuidHighPart,
        desc.LuidLowPart,
        desc.DedicatedVideoMemory,
        desc.SharedSystemMemory,
        isIntegrated,
        isSoftware,
        isComputeOnly,
        desc.VendorId);
    return true;
  }

  private static bool TryQueryD3DKmtAdapterType(int luidHighPart, uint luidLowPart, out uint adapterTypeFlags)
  {
    adapterTypeFlags = 0;
    var openData = new D3DKMT_OPENADAPTERFROMLUID
    {
      AdapterLuid = new LUID { HighPart = luidHighPart, LowPart = luidLowPart }
    };

    if (D3DKMTOpenAdapterFromLuid(ref openData) != 0 || openData.hAdapter == 0)
      return false;

    IntPtr dataPtr = Marshal.AllocHGlobal(sizeof(uint));
    try
    {
      Marshal.WriteInt32(dataPtr, 0);
      var queryInfo = new D3DKMT_QUERYADAPTERINFO
      {
        hAdapter = openData.hAdapter,
        Type = KmtQueryAdapterType,
        pPrivateDriverData = dataPtr,
        PrivateDriverDataSize = sizeof(uint)
      };

      if (D3DKMTQueryAdapterInfo(ref queryInfo) != 0)
        return false;

      adapterTypeFlags = (uint)Marshal.ReadInt32(dataPtr);
      return true;
    }
    finally
    {
      Marshal.FreeHGlobal(dataPtr);
      var closeData = new D3DKMT_CLOSEADAPTER { hAdapter = openData.hAdapter };
      _ = D3DKMTCloseAdapter(ref closeData);
    }
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    _nvApi?.Dispose();
    _nvApi = null;
    _pdh.Dispose();
  }

  internal sealed record GpuAdapterInfo(
      string Name,
      int LuidHighPart,
      uint LuidLowPart,
      ulong DedicatedTotalBytes,
      ulong SharedTotalBytes,
      bool IsIntegrated,
      bool IsSoftware,
      bool IsComputeOnly,
      uint VendorId = 0);

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  private struct DXGI_ADAPTER_DESC1
  {
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string Description;
    public uint VendorId;
    public uint DeviceId;
    public uint SubSysId;
    public uint Revision;
    public nuint DedicatedVideoMemory;
    public nuint DedicatedSystemMemory;
    public nuint SharedSystemMemory;
    public uint LuidLowPart;
    public int LuidHighPart;
    public uint Flags;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct LUID
  {
    public uint LowPart;
    public int HighPart;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct D3DKMT_OPENADAPTERFROMLUID
  {
    public LUID AdapterLuid;
    public uint hAdapter;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct D3DKMT_CLOSEADAPTER
  {
    public uint hAdapter;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct D3DKMT_QUERYADAPTERINFO
  {
    public uint hAdapter;
    public uint Type;
    public IntPtr pPrivateDriverData;
    public uint PrivateDriverDataSize;
  }

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  private delegate int EnumAdapters1Delegate(IntPtr factory, uint index, out IntPtr adapter);

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  private delegate int EnumAdapterByGpuPreferenceDelegate(
      IntPtr factory,
      uint adapter,
      uint gpuPreference,
      in Guid riid,
      out IntPtr ppvAdapter);

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);

  [DllImport("dxgi.dll")]
  private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

  [DllImport("gdi32.dll")]
  private static extern uint D3DKMTOpenAdapterFromLuid(ref D3DKMT_OPENADAPTERFROMLUID pData);

  [DllImport("gdi32.dll")]
  private static extern uint D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO pData);

  [DllImport("gdi32.dll")]
  private static extern uint D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER pData);
}
