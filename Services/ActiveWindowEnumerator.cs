using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HardwareMonitor.Services;

public sealed record AttachableWindowItem(
    int ProcessId,
    IntPtr WindowHandle,
    string WindowTitle,
    string ProcessName,
    string? ExecutablePath,
    ImageSource? Icon)
{
  public string DisplayTitle => string.IsNullOrWhiteSpace(WindowTitle) ? ProcessName : WindowTitle;

  public string CompactName => string.IsNullOrWhiteSpace(ProcessName) ? DisplayTitle : ProcessName;

  public string Subtitle => string.IsNullOrWhiteSpace(ProcessName)
      ? $"PID {ProcessId}"
      : $"{ProcessName}.exe · PID {ProcessId}";
}

/// <summary>
/// Enumerates visible, non-cloaked top-level user application windows cleanly via Win32
/// without scanning every background OS service or leaking extracted GDI icon handles.
/// </summary>
public static class ActiveWindowEnumerator
{
  private const uint GwOwner = 4;
  private const int GwlExStyle = -20;
  private const long WsExToolWindow = 0x00000080L;
  private const long WsExAppWindow = 0x00040000L;
  private const int DwmwaCloaked = 14;
  private const uint ProcessQueryLimitedInformation = 0x1000;
  private const uint ShgfiIcon = 0x000000100;
  private const uint ShgfiLargeIcon = 0x000000000;
  private const uint WmGetIcon = 0x007F;
  private const uint SmtoAbortIfHung = 0x0002;
  private const int GclpHIcon = -14;
  private const int GclpHIconSm = -34;
  private static readonly IntPtr[] IconLookupKinds = [new(1), IntPtr.Zero, new(2)];

  public static IReadOnlyList<AttachableWindowItem> EnumerateWindows()
  {
    int selfPid = Environment.ProcessId;
    var items = new List<AttachableWindowItem>();
    var seenPids = new HashSet<int>();

    _ = EnumWindows((hwnd, lParam) =>
    {
      if (!IsWindowVisible(hwnd))
        return true;

      long exStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle);
      if ((exStyle & WsExToolWindow) != 0)
        return true;

      if ((exStyle & WsExAppWindow) == 0 && GetWindow(hwnd, GwOwner) != IntPtr.Zero)
        return true;

      if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
        return true;

      string title = ReadWindowTitle(hwnd);
      if (!IsValidWindowCandidate(0, title, seenPids, selfPid, checkPid: false))
        return true;

      _ = GetWindowThreadProcessId(hwnd, out uint rawPid);
      int pid = unchecked((int)rawPid);
      if (!IsValidWindowCandidate(pid, title, seenPids, selfPid, checkPid: true))
        return true;

      // Skip protected/elevated processes that cannot be opened with standard-user rights.
      if (!TryResolveExecutablePath(pid, out string? exePath))
        return true;

      seenPids.Add(pid);

      string processName = !string.IsNullOrWhiteSpace(exePath)
          ? Path.GetFileNameWithoutExtension(exePath)
          : $"Process {pid}";

      ImageSource? icon = ExtractWindowIcon(hwnd, exePath);
      items.Add(new AttachableWindowItem(pid, hwnd, title, processName, exePath, icon));
      return true;
    }, IntPtr.Zero);

    return items;
  }

  internal static bool IsValidWindowCandidate(
      int pid,
      string? title,
      ISet<int> seenPids,
      int selfPid,
      bool checkPid = true)
  {
    if (string.IsNullOrWhiteSpace(title))
      return false;

    if (!checkPid)
      return true;

    return pid > 0 && pid != selfPid && !seenPids.Contains(pid);
  }

  private static string ReadWindowTitle(IntPtr hwnd)
  {
    int length = GetWindowTextLengthW(hwnd);
    if (length <= 0)
      return string.Empty;

    char[] buffer = ArrayPool<char>.Shared.Rent(length + 1);
    try
    {
      int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
      return copied > 0 ? new string(buffer, 0, copied).Trim() : string.Empty;
    }
    finally
    {
      ArrayPool<char>.Shared.Return(buffer);
    }
  }

  private static bool TryResolveExecutablePath(int pid, out string? exePath)
  {
    exePath = null;
    IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
    if (handle == IntPtr.Zero)
      return false;

    char[] buffer = ArrayPool<char>.Shared.Rent(1024);
    try
    {
      uint size = (uint)buffer.Length;
      if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
        exePath = new string(buffer, 0, (int)size);

      return true;
    }
    finally
    {
      ArrayPool<char>.Shared.Return(buffer);
      _ = CloseHandle(handle);
    }
  }

  private static ImageSource? ExtractWindowIcon(IntPtr hwnd, string? exePath)
  {
    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
    {
      var shinfo = new SHFILEINFO();
      IntPtr result = SHGetFileInfoW(
          exePath,
          0,
          ref shinfo,
          (uint)Marshal.SizeOf<SHFILEINFO>(),
          ShgfiIcon | ShgfiLargeIcon);

      if (result != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
      {
        try
        {
          return CreateFrozenIcon(shinfo.hIcon);
        }
        finally
        {
          // SHGetFileInfo(SHGFI_ICON) allocates an HICON copy that the caller owns.
          _ = DestroyIcon(shinfo.hIcon);
        }
      }
    }

    // Fallback to window/class shared icon handles (never call DestroyIcon on these).
    IntPtr sharedIcon = TryQueryWindowSharedIcon(hwnd);
    return sharedIcon != IntPtr.Zero ? CreateFrozenIcon(sharedIcon) : null;
  }

  private static IntPtr TryQueryWindowSharedIcon(IntPtr hwnd)
  {
    foreach (IntPtr iconKind in IconLookupKinds)
    {
      if (SendMessageTimeoutW(hwnd, WmGetIcon, iconKind, IntPtr.Zero, SmtoAbortIfHung, 40, out IntPtr hIcon) != IntPtr.Zero &&
          hIcon != IntPtr.Zero)
      {
        return hIcon;
      }
    }

    IntPtr classIcon = GetClassLongPtrCompat(hwnd, GclpHIcon);
    if (classIcon != IntPtr.Zero)
      return classIcon;

    return GetClassLongPtrCompat(hwnd, GclpHIconSm);
  }

  private static ImageSource? CreateFrozenIcon(IntPtr hIcon)
  {
    try
    {
      BitmapSource bitmap = Imaging.CreateBitmapSourceFromHIcon(
          hIcon,
          Int32Rect.Empty,
          BitmapSizeOptions.FromWidthAndHeight(32, 32));
      bitmap.Freeze();
      return bitmap;
    }
    catch
    {
      return null;
    }
  }

  private static long GetWindowLongPtrCompat(IntPtr hwnd, int index)
  {
    return IntPtr.Size == 8
        ? GetWindowLongPtr64(hwnd, index).ToInt64()
        : GetWindowLong32(hwnd, index);
  }

  private static IntPtr GetClassLongPtrCompat(IntPtr hwnd, int index)
  {
    return IntPtr.Size == 8
        ? GetClassLongPtr64(hwnd, index)
        : new IntPtr(GetClassLong32(hwnd, index));
  }

  private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  private struct SHFILEINFO
  {
    public IntPtr hIcon;
    public int iIcon;
    public uint dwAttributes;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
    public string szDisplayName;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
    public string szTypeName;
  }

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool IsWindowVisible(IntPtr hwnd);

  [DllImport("user32.dll")]
  private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

  [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
  private static extern int GetWindowLong32(IntPtr hwnd, int index);

  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
  private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);

  [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
  private static extern uint GetClassLong32(IntPtr hwnd, int index);

  [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
  private static extern IntPtr GetClassLongPtr64(IntPtr hwnd, int index);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetWindowTextLengthW(IntPtr hwnd);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetWindowTextW(IntPtr hwnd, [Out] char[] lpString, int nMaxCount);

  [DllImport("user32.dll")]
  private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr SendMessageTimeoutW(
      IntPtr hwnd,
      uint msg,
      IntPtr wParam,
      IntPtr lParam,
      uint fuFlags,
      uint uTimeout,
      out IntPtr lpdwResult);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool DestroyIcon(IntPtr hIcon);

  [DllImport("dwmapi.dll")]
  private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool QueryFullProcessImageNameW(
      IntPtr processHandle,
      uint flags,
      [Out] char[] exeName,
      ref uint size);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CloseHandle(IntPtr handle);

  [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr SHGetFileInfoW(
      string pszPath,
      uint fileAttributes,
      ref SHFILEINFO psfi,
      uint cbFileInfo,
      uint uFlags);
}
