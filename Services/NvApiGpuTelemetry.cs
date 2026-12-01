using System.Runtime.InteropServices;
using System.Text;

namespace HardwareMonitor.Services;

/// <summary>
/// Optional runtime-loaded NVIDIA NVAPI telemetry reader (nvapi64.dll / nvapi.dll).
/// Falls back cleanly with null/false on non-NVIDIA, ARM64, or unsupported systems.
/// </summary>
internal sealed class NvApiGpuTelemetry : IDisposable
{
  private const uint NvApiIdInitialize = 0x0150E828;
  private const uint NvApiIdUnload = 0xD22BDD7E;
  private const uint NvApiIdEnumPhysicalGpus = 0xE5AC921F;
  private const uint NvApiIdGpuGetFullName = 0xCEEE8E9F;
  private const uint NvApiIdGpuGetThermalSettings = 0xE3640A56;
  private const uint NvApiIdGpuGetDynamicPstatesInfoEx = 0x60DED2ED;

  private const int NvApiOk = 0;
  private const int NvApiMaxPhysicalGpus = 64;
  private const int NvApiShortStringMax = 64;
  private const int NvApiMaxThermalSensors = 3;
  private const int NvApiMaxUtilizationDomains = 8;
  private const uint NvApiThermalTargetAll = 15;
  private const int NvApiThermalTargetGpu = 1;

  private static readonly uint ThermalSettingsVersion = MakeStructVersion<NV_GPU_THERMAL_SETTINGS>(2);
  private static readonly uint PstatesInfoVersion = MakeStructVersion<NV_GPU_DYNAMIC_PSTATES_INFO_EX>(1);

  private IntPtr _moduleHandle;
  private IntPtr _gpuHandle;
  private NvApiUnloadDelegate? _unload;
  private NvApiGetThermalSettingsDelegate? _getThermalSettings;
  private NvApiGetDynamicPstatesInfoExDelegate? _getDynamicPstates;
  private bool _disposed;

  private NvApiGpuTelemetry(
      IntPtr moduleHandle,
      IntPtr gpuHandle,
      NvApiUnloadDelegate? unload,
      NvApiGetThermalSettingsDelegate? getThermalSettings,
      NvApiGetDynamicPstatesInfoExDelegate? getDynamicPstates)
  {
    _moduleHandle = moduleHandle;
    _gpuHandle = gpuHandle;
    _unload = unload;
    _getThermalSettings = getThermalSettings;
    _getDynamicPstates = getDynamicPstates;
  }

  public static NvApiGpuTelemetry? TryCreate(string? expectedAdapterName)
  {
    string? dllName = GetNvApiLibraryName(RuntimeInformation.ProcessArchitecture);
    if (dllName is null)
      return null;

    if (!NativeLibrary.TryLoad(dllName, out IntPtr moduleHandle))
      return null;

    try
    {
      if (!NativeLibrary.TryGetExport(moduleHandle, "nvapi_QueryInterface", out IntPtr queryInterfacePtr) ||
          queryInterfacePtr == IntPtr.Zero)
      {
        NativeLibrary.Free(moduleHandle);
        return null;
      }

      var queryInterface = Marshal.GetDelegateForFunctionPointer<NvApiQueryInterfaceDelegate>(queryInterfacePtr);
      var initialize = Resolve<NvApiInitializeDelegate>(queryInterface, NvApiIdInitialize);
      var enumGpus = Resolve<NvApiEnumPhysicalGpusDelegate>(queryInterface, NvApiIdEnumPhysicalGpus);

      if (initialize is null || enumGpus is null || initialize() != NvApiOk)
      {
        NativeLibrary.Free(moduleHandle);
        return null;
      }

      var unload = Resolve<NvApiUnloadDelegate>(queryInterface, NvApiIdUnload);
      IntPtr[] handles = new IntPtr[NvApiMaxPhysicalGpus];
      if (enumGpus(handles, out int gpuCount) != NvApiOk || gpuCount <= 0)
      {
        try { _ = unload?.Invoke(); } catch { }
        NativeLibrary.Free(moduleHandle);
        return null;
      }

      var getFullName = Resolve<NvApiGpuGetFullNameDelegate>(queryInterface, NvApiIdGpuGetFullName);
      IntPtr selectedGpu = SelectMatchingGpuHandle(handles, gpuCount, expectedAdapterName, getFullName);
      if (selectedGpu == IntPtr.Zero)
      {
        try { _ = unload?.Invoke(); } catch { }
        NativeLibrary.Free(moduleHandle);
        return null;
      }

      var getThermal = Resolve<NvApiGetThermalSettingsDelegate>(queryInterface, NvApiIdGpuGetThermalSettings);
      var getPstates = Resolve<NvApiGetDynamicPstatesInfoExDelegate>(queryInterface, NvApiIdGpuGetDynamicPstatesInfoEx);

      if (getThermal is null && getPstates is null)
      {
        try { _ = unload?.Invoke(); } catch { }
        NativeLibrary.Free(moduleHandle);
        return null;
      }

      return new NvApiGpuTelemetry(moduleHandle, selectedGpu, unload, getThermal, getPstates);
    }
    catch
    {
      NativeLibrary.Free(moduleHandle);
      return null;
    }
  }

  public bool TryRead(
      out double? coreUsagePercent,
      out int? temperatureCelsius,
      bool includeCoreUsage = true)
  {
    coreUsagePercent = null;
    temperatureCelsius = null;

    if (_disposed || _gpuHandle == IntPtr.Zero)
      return false;

    bool anySuccess = false;

    if (_getThermalSettings is not null)
    {
      var thermal = new NV_GPU_THERMAL_SETTINGS
      {
        version = ThermalSettingsVersion
      };

      if (_getThermalSettings(_gpuHandle, NvApiThermalTargetAll, ref thermal) == NvApiOk &&
          thermal.count > 0)
      {
        ReadOnlySpan<NV_GPU_THERMAL_SENSOR> sensors =
            MemoryMarshal.CreateReadOnlySpan(ref thermal.sensor0, NvApiMaxThermalSensors);
        int sensorCount = (int)Math.Min(thermal.count, (uint)sensors.Length);
        int? selectedTemp = null;

        for (int i = 0; i < sensorCount; i++)
        {
          NV_GPU_THERMAL_SENSOR sensor = sensors[i];
          if (sensor.currentTemp <= -40 || sensor.currentTemp >= 150)
            continue;

          if (sensor.target == NvApiThermalTargetGpu)
          {
            selectedTemp = sensor.currentTemp;
            break;
          }

          selectedTemp ??= sensor.currentTemp;
        }

        if (selectedTemp.HasValue)
        {
          temperatureCelsius = selectedTemp.Value;
          anySuccess = true;
        }
      }
    }

    if (includeCoreUsage && _getDynamicPstates is not null)
    {
      var pstates = new NV_GPU_DYNAMIC_PSTATES_INFO_EX
      {
        version = PstatesInfoVersion
      };

      if (_getDynamicPstates(_gpuHandle, ref pstates) == NvApiOk &&
          (pstates.util0.flags & 1u) != 0)
      {
        coreUsagePercent = Math.Clamp(pstates.util0.percentage, 0.0, 100.0);
        anySuccess = true;
      }
    }

    return anySuccess;
  }

  internal static string? GetNvApiLibraryName(Architecture arch) => arch switch
  {
    Architecture.X64 => "nvapi64.dll",
    Architecture.X86 => "nvapi.dll",
    _ => null
  };

  internal static uint MakeStructVersion<T>(int versionNumber) where T : struct
  {
    return (uint)(Marshal.SizeOf<T>() | (versionNumber << 16));
  }

  private static IntPtr SelectMatchingGpuHandle(
      IntPtr[] handles,
      int gpuCount,
      string? expectedAdapterName,
      NvApiGpuGetFullNameDelegate? getFullName)
  {
    int count = Math.Min(gpuCount, handles.Length);
    if (count <= 0)
      return IntPtr.Zero;

    if (count == 1 || string.IsNullOrWhiteSpace(expectedAdapterName) || getFullName is null)
      return handles[0];

    byte[] nameBuffer = new byte[NvApiShortStringMax];
    for (int i = 0; i < count; i++)
    {
      if (handles[i] == IntPtr.Zero)
        continue;

      Array.Clear(nameBuffer);
      if (getFullName(handles[i], nameBuffer) != NvApiOk)
        continue;

      int nulIdx = Array.IndexOf(nameBuffer, (byte)0);
      int len = nulIdx >= 0 ? nulIdx : nameBuffer.Length;
      string nvName = Encoding.ASCII.GetString(nameBuffer, 0, len).Trim();

      if (expectedAdapterName.Contains(nvName, StringComparison.OrdinalIgnoreCase) ||
          nvName.Contains(expectedAdapterName, StringComparison.OrdinalIgnoreCase))
      {
        return handles[i];
      }
    }

    return handles[0];
  }

  private static TDelegate? Resolve<TDelegate>(NvApiQueryInterfaceDelegate queryInterface, uint id)
      where TDelegate : Delegate
  {
    IntPtr ptr = queryInterface(id);
    return ptr != IntPtr.Zero
        ? Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr)
        : null;
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    _gpuHandle = IntPtr.Zero;
    _getThermalSettings = null;
    _getDynamicPstates = null;

    try
    {
      _ = _unload?.Invoke();
    }
    catch
    {
      // Best-effort NVAPI unload.
    }
    finally
    {
      _unload = null;
      if (_moduleHandle != IntPtr.Zero)
      {
        NativeLibrary.Free(_moduleHandle);
        _moduleHandle = IntPtr.Zero;
      }
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct NV_GPU_THERMAL_SENSOR
  {
    public int controller;
    public int defaultMinTemp;
    public int defaultMaxTemp;
    public int currentTemp;
    public int target;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct NV_GPU_THERMAL_SETTINGS
  {
    public uint version;
    public uint count;
    public NV_GPU_THERMAL_SENSOR sensor0;
    public NV_GPU_THERMAL_SENSOR sensor1;
    public NV_GPU_THERMAL_SENSOR sensor2;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct NV_GPU_UTILIZATION_DATA
  {
    public uint flags;
    public uint percentage;
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct NV_GPU_DYNAMIC_PSTATES_INFO_EX
  {
    public uint version;
    public uint flags;
    public NV_GPU_UTILIZATION_DATA util0;
    public NV_GPU_UTILIZATION_DATA util1;
    public NV_GPU_UTILIZATION_DATA util2;
    public NV_GPU_UTILIZATION_DATA util3;
    public NV_GPU_UTILIZATION_DATA util4;
    public NV_GPU_UTILIZATION_DATA util5;
    public NV_GPU_UTILIZATION_DATA util6;
    public NV_GPU_UTILIZATION_DATA util7;
  }

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate IntPtr NvApiQueryInterfaceDelegate(uint id);

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate int NvApiInitializeDelegate();

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate int NvApiUnloadDelegate();

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate int NvApiEnumPhysicalGpusDelegate([Out] IntPtr[] handles, out int gpuCount);

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate int NvApiGpuGetFullNameDelegate(IntPtr gpuHandle, [Out] byte[] szName);

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate int NvApiGetThermalSettingsDelegate(
      IntPtr gpuHandle,
      uint sensorIndex,
      ref NV_GPU_THERMAL_SETTINGS settings);

  [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
  private delegate int NvApiGetDynamicPstatesInfoExDelegate(
      IntPtr gpuHandle,
      ref NV_GPU_DYNAMIC_PSTATES_INFO_EX info);
}
