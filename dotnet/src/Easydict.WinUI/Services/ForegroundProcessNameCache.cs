using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Easydict.WinUI.Services;

/// <summary>
/// Resolves the foreground process name without taking a system process snapshot,
/// and reuses the result until the foreground window or process changes.
/// </summary>
internal sealed class ForegroundProcessNameCache
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private static readonly ForegroundProcessNameCache SharedInstance = new();

    private readonly object _gate = new();
    private readonly Func<uint, string?> _resolveProcessName;
    private IntPtr _window;
    private uint _processId;
    private string? _processName;
    private bool _hasEntry;

    internal ForegroundProcessNameCache(Func<uint, string?>? resolveProcessName = null)
    {
        _resolveProcessName = resolveProcessName ?? ResolveProcessName;
    }

    internal static ForegroundProcessNameCache Shared => SharedInstance;

    internal string? Get(IntPtr window, uint processId)
    {
        if (window == IntPtr.Zero || processId == 0)
            return null;

        lock (_gate)
        {
            if (_hasEntry && _window == window && _processId == processId)
                return _processName;

            var processName = _resolveProcessName(processId);
            if (string.IsNullOrWhiteSpace(processName))
            {
                _hasEntry = false;
                _window = IntPtr.Zero;
                _processId = 0;
                _processName = null;
                return null;
            }

            _window = window;
            _processId = processId;
            _processName = processName;
            _hasEntry = true;
            return processName;
        }
    }

    internal void Invalidate()
    {
        lock (_gate)
        {
            _hasEntry = false;
            _window = IntPtr.Zero;
            _processId = 0;
            _processName = null;
        }
    }

    private static string? ResolveProcessName(uint processId)
    {
        var processHandle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (processHandle != IntPtr.Zero)
        {
            try
            {
                var executablePath = new StringBuilder(1024);
                uint pathLength = (uint)executablePath.Capacity;
                if (QueryFullProcessImageName(processHandle, 0, executablePath, ref pathLength))
                    return Path.GetFileNameWithoutExtension(executablePath.ToString());
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }

        // Preserve the old lookup as a fallback for processes where the limited
        // information query is denied or unavailable.
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder executablePath, ref uint pathLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
