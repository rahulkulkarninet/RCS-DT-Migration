using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Diagnostics;

/// <summary>Manage memory usage during data processing operations.</summary>
public class MemoryManager
{
    private readonly double _maxMemoryPercent;
    private readonly ILogger<MemoryManager> _logger;

    public MemoryManager(ILogger<MemoryManager> logger, double maxMemoryPercent = 85.0)
    {
        _logger = logger;
        _maxMemoryPercent = maxMemoryPercent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    /// <summary>Current system-wide memory usage, as a percentage (equivalent to psutil.virtual_memory().percent).</summary>
    public double GetMemoryUsage()
    {
        var status = new MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
        };
        if (!GlobalMemoryStatusEx(ref status))
        {
            throw new InvalidOperationException(
                $"GlobalMemoryStatusEx failed: Win32 error {Marshal.GetLastWin32Error()}");
        }
        return status.dwMemoryLoad;
    }

    public bool CheckMemoryLimit()
    {
        var usage = GetMemoryUsage();
        if (usage > _maxMemoryPercent)
        {
            _logger.LogWarning("Memory usage high: {Usage:F1}%", usage);
            return false;
        }
        return true;
    }

    public T ProcessWithMemoryCheck<T>(Func<T> processFunc)
    {
        var memoryBefore = GetMemoryUsage();
        try
        {
            var result = processFunc();
            var memoryAfter = GetMemoryUsage();
            _logger.LogInformation("Memory: {Before:F1}% -> {After:F1}%", memoryBefore, memoryAfter);

            if (memoryAfter > _maxMemoryPercent)
            {
                _logger.LogWarning("Memory threshold exceeded, forcing cleanup");
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return result;
        }
        catch (OutOfMemoryException)
        {
            _logger.LogError("Out of memory during processing");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            throw;
        }
    }
}
