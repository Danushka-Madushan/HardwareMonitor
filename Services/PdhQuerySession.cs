using System.Runtime.InteropServices;

namespace HardwareMonitor.Services;

/// <summary>
/// Manages a native Windows PDH query with a reusable unmanaged buffer for array counters.
/// </summary>
internal sealed class PdhQuerySession : IDisposable
{
  internal const uint ErrorSuccess = 0x00000000;
  private const uint PdhMoreData = 0x800007D2;
  internal const uint PdhFmtDouble = 0x00000200;
  internal const uint PdhFmtLarge = 0x00000400;
  private const uint PdhCstatusValidData = 0x00000000;
  private const uint PdhCstatusNewData = 0x00000001;

  private static readonly int CounterItemStructSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();

  private IntPtr _query;
  private IntPtr _arrayBuffer;
  private uint _arrayBufferCapacity;
  private bool _disposed;

  public bool IsOpen => _query != IntPtr.Zero;

  public bool Open()
  {
    if (_disposed || _query != IntPtr.Zero)
      return _query != IntPtr.Zero;

    if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _query) != ErrorSuccess)
    {
      _query = IntPtr.Zero;
      return false;
    }

    return true;
  }

  public IntPtr TryAddEnglishCounter(string path)
  {
    if (_query == IntPtr.Zero)
      return IntPtr.Zero;

    return PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out IntPtr counter) == ErrorSuccess
        ? counter
        : IntPtr.Zero;
  }

  public bool Collect()
  {
    if (_query == IntPtr.Zero)
      return false;

    return PdhCollectQueryData(_query) == ErrorSuccess;
  }

  public bool TryReadDouble(IntPtr counter, out double value)
  {
    value = 0;
    if (counter == IntPtr.Zero)
      return false;

    if (PdhGetFormattedCounterValue(counter, PdhFmtDouble, out _, out PDH_FMT_COUNTERVALUE raw) != ErrorSuccess)
      return false;

    if (!IsValidStatus(raw.CStatus) || !double.IsFinite(raw.doubleValue))
      return false;

    value = raw.doubleValue;
    return true;
  }

  public bool ReadArray(
      IntPtr counter,
      uint format,
      Action<string, PDH_FMT_COUNTERVALUE> visitor,
      bool skipNonPositiveDoubleNames = false)
  {
    if (!TryPopulateArrayBuffer(counter, format, out uint itemCount))
      return false;

    bool anyValidSample = false;
    for (int i = 0; i < itemCount; i++)
    {
      IntPtr itemPtr = IntPtr.Add(_arrayBuffer, i * CounterItemStructSize);
      var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);

      if (!IsValidStatus(item.FmtValue.CStatus))
        continue;

      anyValidSample = true;

      if (skipNonPositiveDoubleNames &&
          format == PdhFmtDouble &&
          (!double.IsFinite(item.FmtValue.doubleValue) || item.FmtValue.doubleValue <= 0))
      {
        continue;
      }

      string name = Marshal.PtrToStringUni(item.szName) ?? string.Empty;
      visitor(name, item.FmtValue);
    }

    return anyValidSample;
  }

  public bool ReadMatchingPidDoubles(
      IntPtr counter,
      IReadOnlySet<int> targetPids,
      List<(string InstanceName, double Value)> targetSamples)
  {
    if (targetPids.Count == 0 || !TryPopulateArrayBuffer(counter, PdhFmtDouble, out uint itemCount))
      return false;

    bool anyValidSample = false;
    for (int i = 0; i < itemCount; i++)
    {
      IntPtr itemPtr = IntPtr.Add(_arrayBuffer, i * CounterItemStructSize);
      var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);

      if (!IsValidStatus(item.FmtValue.CStatus))
        continue;

      anyValidSample = true;

      if (!double.IsFinite(item.FmtValue.doubleValue) || item.FmtValue.doubleValue <= 0)
        continue;

      if (!TryParseInstancePid(item.szName, out int pid) || !targetPids.Contains(pid))
        continue;

      string name = Marshal.PtrToStringUni(item.szName) ?? string.Empty;
      targetSamples.Add((name, item.FmtValue.doubleValue));
    }

    return anyValidSample;
  }

  public bool TrySumMatchingPidLargeArray(
      IntPtr counter,
      IReadOnlySet<int> targetPids,
      out ulong total,
      out bool matchedAnyPid)
  {
    total = 0;
    matchedAnyPid = false;
    if (targetPids.Count == 0 || !TryPopulateArrayBuffer(counter, PdhFmtLarge, out uint itemCount))
      return false;

    bool hasSample = false;
    for (int i = 0; i < itemCount; i++)
    {
      IntPtr itemPtr = IntPtr.Add(_arrayBuffer, i * CounterItemStructSize);
      var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);

      if (!IsValidStatus(item.FmtValue.CStatus))
        continue;

      hasSample = true;

      if (!TryParseInstancePid(item.szName, out int pid) || !targetPids.Contains(pid))
        continue;

      matchedAnyPid = true;
      if (item.FmtValue.largeValue > 0)
        total += (ulong)item.FmtValue.largeValue;
    }

    return hasSample;
  }

  internal static bool TryParseInstancePid(IntPtr szName, out int pid)
  {
    pid = 0;
    if (szName == IntPtr.Zero)
      return false;

    // Inspect "pid_<N>_" directly in native UTF-16 memory to avoid allocating non-matching instance strings.
    if (ToAsciiLower((char)Marshal.ReadInt16(szName, 0)) != 'p' ||
        ToAsciiLower((char)Marshal.ReadInt16(szName, 2)) != 'i' ||
        ToAsciiLower((char)Marshal.ReadInt16(szName, 4)) != 'd' ||
        Marshal.ReadInt16(szName, 6) != '_')
    {
      return false;
    }

    int parsed = 0;
    int offset = 8;
    bool hasDigit = false;
    while (offset < 40)
    {
      char ch = (char)Marshal.ReadInt16(szName, offset);
      if (ch == '_')
        return hasDigit && (pid = parsed) > 0;

      if (ch is < '0' or > '9')
        return false;

      hasDigit = true;
      int digit = ch - '0';
      if (parsed > (int.MaxValue - digit) / 10)
        return false;

      parsed = parsed * 10 + digit;
      offset += 2;
    }

    return false;
  }

  private static char ToAsciiLower(char ch) => ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch;

  public bool TrySumLargeArray(IntPtr counter, out ulong total)
  {
    total = 0;
    if (!TryPopulateArrayBuffer(counter, PdhFmtLarge, out uint itemCount))
      return false;

    bool hasSample = false;
    for (int i = 0; i < itemCount; i++)
    {
      IntPtr itemPtr = IntPtr.Add(_arrayBuffer, i * CounterItemStructSize);
      var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);

      if (!IsValidStatus(item.FmtValue.CStatus))
        continue;

      hasSample = true;
      if (item.FmtValue.largeValue > 0)
        total += (ulong)item.FmtValue.largeValue;
    }

    return hasSample;
  }

  private bool TryPopulateArrayBuffer(IntPtr counter, uint format, out uint itemCount)
  {
    itemCount = 0;
    if (counter == IntPtr.Zero)
      return false;

    uint status;
    uint bufferSize;

    // Fast path: reuse existing buffer with one PDH call instead of probing size=0 every tick.
    if (_arrayBuffer != IntPtr.Zero && _arrayBufferCapacity > 0)
    {
      bufferSize = _arrayBufferCapacity;
      status = PdhGetFormattedCounterArrayW(
          counter,
          format,
          ref bufferSize,
          out itemCount,
          _arrayBuffer);

      if (status == ErrorSuccess)
        return itemCount > 0;

      if (status != PdhMoreData)
        return false;
    }
    else
    {
      bufferSize = 0;
      status = PdhGetFormattedCounterArrayW(
          counter,
          format,
          ref bufferSize,
          out itemCount,
          IntPtr.Zero);

      if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
        return false;
    }

    if (bufferSize <= _arrayBufferCapacity)
    {
      bufferSize = 0;
      status = PdhGetFormattedCounterArrayW(
          counter,
          format,
          ref bufferSize,
          out itemCount,
          IntPtr.Zero);

      if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
        return false;
    }

    if (!EnsureBufferCapacity(bufferSize))
      return false;

    bufferSize = _arrayBufferCapacity;
    status = PdhGetFormattedCounterArrayW(
        counter,
        format,
        ref bufferSize,
        out itemCount,
        _arrayBuffer);

    if (status == PdhMoreData && bufferSize > _arrayBufferCapacity)
    {
      if (!EnsureBufferCapacity(bufferSize))
        return false;

      bufferSize = _arrayBufferCapacity;
      status = PdhGetFormattedCounterArrayW(
          counter,
          format,
          ref bufferSize,
          out itemCount,
          _arrayBuffer);
    }

    return status == ErrorSuccess && itemCount > 0;
  }

  private bool EnsureBufferCapacity(uint requiredBytes)
  {
    if (requiredBytes <= _arrayBufferCapacity && _arrayBuffer != IntPtr.Zero)
      return true;

    IntPtr newBuffer = _arrayBuffer == IntPtr.Zero
        ? Marshal.AllocHGlobal((int)requiredBytes)
        : Marshal.ReAllocHGlobal(_arrayBuffer, (IntPtr)requiredBytes);

    if (newBuffer == IntPtr.Zero)
      return false;

    _arrayBuffer = newBuffer;
    _arrayBufferCapacity = requiredBytes;
    return true;
  }

  private static bool IsValidStatus(uint status)
  {
    return status == PdhCstatusValidData || status == PdhCstatusNewData;
  }

  public void Reset()
  {
    if (_query != IntPtr.Zero)
    {
      _ = PdhCloseQuery(_query);
      _query = IntPtr.Zero;
    }
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    Reset();

    if (_arrayBuffer != IntPtr.Zero)
    {
      Marshal.FreeHGlobal(_arrayBuffer);
      _arrayBuffer = IntPtr.Zero;
      _arrayBufferCapacity = 0;
    }
  }

  [StructLayout(LayoutKind.Explicit, Size = 16)]
  internal struct PDH_FMT_COUNTERVALUE
  {
    [FieldOffset(0)]
    public uint CStatus;

    [FieldOffset(8)]
    public long largeValue;

    [FieldOffset(8)]
    public double doubleValue;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct PDH_FMT_COUNTERVALUE_ITEM
  {
    public IntPtr szName;
    public PDH_FMT_COUNTERVALUE FmtValue;
  }

  [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
  private static extern uint PdhOpenQueryW(
      IntPtr szDataSource,
      IntPtr dwUserData,
      out IntPtr phQuery);

  [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
  private static extern uint PdhAddEnglishCounterW(
      IntPtr hQuery,
      string szFullCounterPath,
      IntPtr dwUserData,
      out IntPtr phCounter);

  [DllImport("pdh.dll")]
  private static extern uint PdhCollectQueryData(IntPtr hQuery);

  [DllImport("pdh.dll")]
  private static extern uint PdhGetFormattedCounterValue(
      IntPtr hCounter,
      uint dwFormat,
      out uint lpdwType,
      out PDH_FMT_COUNTERVALUE pValue);

  [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
  private static extern uint PdhGetFormattedCounterArrayW(
      IntPtr hCounter,
      uint dwFormat,
      ref uint lpdwBufferSize,
      out uint lpdwItemCount,
      IntPtr itemBuffer);

  [DllImport("pdh.dll")]
  private static extern uint PdhCloseQuery(IntPtr hQuery);
}
