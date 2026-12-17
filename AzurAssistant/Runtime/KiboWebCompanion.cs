using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace AzurAssistant.Runtime;

/// <summary>
/// Manages the optional local KiboWebViewer web server and isolated pro-kibo Cloudflare Tunnel
/// so they start automatically with AzurAssistant and stop cleanly when AzurAssistant exits.
/// Strictly matches executables inside %LOCALAPPDATA%\Programs\AzurAssistant-KiboWeb and never
/// touches any unrelated cloudflared tunnels on the host.
/// </summary>
internal sealed class KiboWebCompanion : IDisposable
{
    private const string CompanionFolderName = "AzurAssistant-KiboWeb";
    private const string TunnelName = "pro-kibo";

    private readonly string _serverExe;
    private readonly string _cloudflaredExe;
    private readonly DailyLogStore? _log;
    private readonly nint _jobHandle;
    private Process? _serverProcess;
    private Process? _tunnelProcess;
    private bool _disposed;

    private KiboWebCompanion(string serverExe, string cloudflaredExe, DailyLogStore? log, nint jobHandle, Process? serverProcess, Process? tunnelProcess)
    {
        _serverExe = serverExe;
        _cloudflaredExe = cloudflaredExe;
        _log = log;
        _jobHandle = jobHandle;
        _serverProcess = serverProcess;
        _tunnelProcess = tunnelProcess;
    }

    public static KiboWebCompanion? StartIfInstalled(string userDirectory, DailyLogStore? log, string? companionDirectoryOverride = null)
    {
        try
        {
            var companionDir = companionDirectoryOverride
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", CompanionFolderName);
            var serverExe = Path.GetFullPath(Path.Combine(companionDir, "app", "KiboWebViewer.exe"));
            if (!File.Exists(serverExe))
                return null;

            var cloudflaredExe = Path.GetFullPath(Path.Combine(companionDir, "cloudflared.exe"));
            var tunnelConfig = Path.GetFullPath(Path.Combine(companionDir, "cloudflared-config.yml"));
            var logDir = Path.Combine(userDirectory, "logs");
            Directory.CreateDirectory(logDir);

            var jobHandle = TryCreateKillOnCloseJob();
            Process? serverProc = null;
            Process? tunnelProc = null;

            var serverAlreadyRunning = IsExecutableRunning("KiboWebViewer", serverExe);
            if (!serverAlreadyRunning)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = serverExe,
                    WorkingDirectory = Path.GetDirectoryName(serverExe) ?? companionDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                var defaultDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AzurAssistant");
                psi.Environment["KIBO_WEB_CONFIG"] = Path.Combine(defaultDataDir, "kibo-web-config.json");
                psi.Environment["KIBO_MARKER_ROOT"] = Path.Combine(logDir, "特殊标记");
                serverProc = Process.Start(psi);
                if (serverProc is not null && jobHandle != 0)
                    AssignProcessToJobObject(jobHandle, serverProc.Handle);
            }

            var hasTunnel = File.Exists(cloudflaredExe) && File.Exists(tunnelConfig);
            var tunnelAlreadyRunning = hasTunnel && IsExecutableRunning("cloudflared", cloudflaredExe);
            if (hasTunnel && !tunnelAlreadyRunning)
            {
                var tunnelLog = Path.Combine(logDir, "kibo-tunnel.log");
                var tpsi = new ProcessStartInfo
                {
                    FileName = cloudflaredExe,
                    WorkingDirectory = companionDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                tpsi.ArgumentList.Add("tunnel");
                tpsi.ArgumentList.Add("--no-autoupdate");
                tpsi.ArgumentList.Add("--metrics");
                tpsi.ArgumentList.Add("127.0.0.1:0");
                tpsi.ArgumentList.Add("--config");
                tpsi.ArgumentList.Add(tunnelConfig);
                tpsi.ArgumentList.Add("--logfile");
                tpsi.ArgumentList.Add(tunnelLog);
                tpsi.ArgumentList.Add("run");
                tpsi.ArgumentList.Add("--protocol");
                tpsi.ArgumentList.Add("http2");
                tpsi.ArgumentList.Add(TunnelName);

                tunnelProc = Process.Start(tpsi);
                if (tunnelProc is not null && jobHandle != 0)
                    AssignProcessToJobObject(jobHandle, tunnelProc.Handle);
            }

            if (hasTunnel)
                log?.Write("特殊奇波网页端已随助手启动：https://pro.cluy.fun");
            else
                log?.Write("特殊奇波本地网页端已随助手启动：http://127.0.0.1:18765");

            return new KiboWebCompanion(serverExe, cloudflaredExe, log, jobHandle, serverProc, tunnelProc);
        }
        catch (Exception ex)
        {
            log?.Write($"特殊奇波网页端随助手启动失败（不影响助手主功能）：{ex.Message}", LogLevel.Warning);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        TryTerminate(_tunnelProcess);
        TryTerminate(_serverProcess);
        _tunnelProcess = null;
        _serverProcess = null;

        // Also stop any matching companion instance started outside this handle (strict path match only).
        StopProcessesByExactPath("cloudflared", _cloudflaredExe);
        StopProcessesByExactPath("KiboWebViewer", _serverExe);

        if (_jobHandle != 0)
            CloseHandle(_jobHandle);

        _log?.Write("特殊奇波网页端与隧道已随助手退出停止");
    }

    private static bool IsExecutableRunning(string processName, string expectedFullPath)
    {
        foreach (var proc in Process.GetProcessesByName(processName))
        {
            using (proc)
            {
                if (MatchesExecutablePath(proc, expectedFullPath))
                    return true;
            }
        }
        return false;
    }

    private static void StopProcessesByExactPath(string processName, string expectedFullPath)
    {
        if (string.IsNullOrWhiteSpace(expectedFullPath))
            return;

        foreach (var proc in Process.GetProcessesByName(processName))
        {
            using (proc)
            {
                if (!MatchesExecutablePath(proc, expectedFullPath))
                    continue;
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch { }
            }
        }
    }

    private static bool MatchesExecutablePath(Process proc, string expectedFullPath)
    {
        try
        {
            var actual = proc.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(actual))
                return false;
            return string.Equals(Path.GetFullPath(actual), expectedFullPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryTerminate(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private static nint TryCreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(0, null);
        if (job == 0) return 0;

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };

        var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)length))
            {
                CloseHandle(job);
                return 0;
            }
            return job;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint hJob, int infoType, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
