using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WebviewProcessBlocker
{
    /// <summary>
    /// Detalhes de um bloqueio realizado, usados para notificar a UI.
    /// </summary>
    public class ProcessBlockedEventArgs : EventArgs
    {
        public string ParentName { get; set; }
        public string ChildName { get; set; }
        public int ChildPid { get; set; }
    }

    /// <summary>
    /// Observa a criação de processos no sistema via polling rápido
    /// (CreateToolhelp32Snapshot) e encerra imediatamente qualquer processo
    /// WebView2 (msedgewebview2.exe) filho de um dos processos em
    /// "TargetProcessNames" (até 5, configurados pelo usuário).
    ///
    /// Diferente de uma abordagem baseada em evento, o polling também cobre
    /// processos que já estavam em execução no momento em que o monitoramento
    /// foi ligado (varredura inicial síncrona em Start()).
    ///
    /// Requer privilégios de administrador (para poder encerrar processos de
    /// outro usuário/elevados).
    /// </summary>
    public class ProcessMonitor : IDisposable
    {
        private const int PollIntervalMs = 150;

        // Foco exclusivo do app: só o WebView2 é bloqueado, não é configurável.
        private static readonly HashSet<string> BlockedProcessNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "msedgewebview2.exe" };

        private Timer _timer;
        private int _sweepGate; // 0 = livre, 1 = sweep em andamento (guarda contra sobreposição)

        public HashSet<string> TargetProcessNames { get; } =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase); // até 5 alvos, ex: "acad.exe"

        public event EventHandler<ProcessBlockedEventArgs> ProcessBlocked;
        public event EventHandler<string> LogMessage;

        public bool IsRunning => _timer != null;

        public void Start()
        {
            if (_timer != null) return;

            LogMessage?.Invoke(this,
                "Monitoring started. Running initial scan of already running processes...");

            int killedNow = SafeSweep();

            LogMessage?.Invoke(this, killedNow > 0
                ? $"Initial scan complete: {killedNow} already running process(es) were terminated."
                : "Initial scan complete: no blocked process found running.");

            _timer = new Timer(_ => SafeSweep(), null, PollIntervalMs, PollIntervalMs);
        }

        public void Stop()
        {
            if (_timer == null) return;

            _timer.Dispose();
            _timer = null;

            LogMessage?.Invoke(this, "Monitoring stopped.");
        }

        // Nunca deve lançar: é chamado tanto de dentro do Timer (thread do
        // ThreadPool, onde uma exceção não tratada derrubaria o processo)
        // quanto de Start() (thread chamadora).
        private int SafeSweep()
        {
            if (Interlocked.CompareExchange(ref _sweepGate, 1, 0) != 0)
                return 0; // sweep anterior ainda rodando

            try
            {
                return Sweep();
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[ERROR] Unexpected failure during process scan: {ex.Message}");
                return 0;
            }
            finally
            {
                Interlocked.Exchange(ref _sweepGate, 0);
            }
        }

        private int Sweep()
        {
            if (TargetProcessNames.Count == 0)
                return 0;

            Dictionary<uint, (string Name, uint ParentPid)> processes;
            try
            {
                processes = SnapshotProcesses();
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[ERROR] Failed to read process snapshot: {ex.Message}");
                return 0;
            }

            int killed = 0;
            foreach (var kvp in processes)
            {
                uint pid = kvp.Key;
                string name = kvp.Value.Name;

                if (!BlockedProcessNames.Contains(name))
                    continue;

                if (!processes.TryGetValue(kvp.Value.ParentPid, out var parent))
                    continue; // pai não está mais no snapshot (já saiu / PID reciclado)

                if (!TargetProcessNames.Contains(parent.Name))
                    continue;

                if (TryKill((int)pid, name, parent.Name))
                    killed++;
            }

            return killed;
        }

        private static Dictionary<uint, (string Name, uint ParentPid)> SnapshotProcesses()
        {
            var result = new Dictionary<uint, (string, uint)>();

            using SafeSnapshotHandle snapshot =
                NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);

            if (snapshot.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var entry = new NativeMethods.PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
            };

            if (!NativeMethods.Process32First(snapshot, ref entry))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            do
            {
                result[entry.th32ProcessID] = (entry.szExeFile ?? string.Empty, entry.th32ParentProcessID);
            } while (NativeMethods.Process32Next(snapshot, ref entry));

            return result;
        }

        private bool TryKill(int childPid, string childName, string parentName)
        {
            try
            {
                using Process proc = Process.GetProcessById(childPid);

                // Defesa contra reuso de PID: confirma que o processo vivo
                // ainda é o mesmo visto no snapshot antes de matar.
                string liveName = proc.ProcessName + ".exe";
                if (!string.Equals(liveName, childName, StringComparison.OrdinalIgnoreCase))
                    return false;

                proc.Kill();

                ProcessBlocked?.Invoke(this, new ProcessBlockedEventArgs
                {
                    ParentName = parentName,
                    ChildName = childName,
                    ChildPid = childPid
                });

                LogMessage?.Invoke(this,
                    $"[BLOCKED] {childName} (PID {childPid}), started by {parentName}, was terminated.");
                return true;
            }
            catch (ArgumentException)
            {
                // Processo já tinha saído entre o snapshot e agora.
                return false;
            }
            catch (InvalidOperationException)
            {
                // Kill() chamado sobre processo que já terminou nesse meio-tempo.
                return false;
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this,
                    $"[ERROR] Couldn't terminate {childName} (PID {childPid}): {ex.Message}");
                return false;
            }
        }

        public void Dispose() => Stop();
    }

    internal static class NativeMethods
    {
        internal const uint TH32CS_SNAPPROCESS = 0x00000002;
        private const int MAX_PATH = 260;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct PROCESSENTRY32W
        {
            internal uint dwSize;
            internal uint cntUsage;
            internal uint th32ProcessID;
            internal IntPtr th32DefaultHeapID; // ULONG_PTR -> IntPtr (não uint: desalinha em x64)
            internal uint th32ModuleID;
            internal uint cntThreads;
            internal uint th32ParentProcessID;
            internal int pcPriClassBase;
            internal uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAX_PATH)]
            internal string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern SafeSnapshotHandle CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Process32First(SafeSnapshotHandle hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool Process32Next(SafeSnapshotHandle hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr hObject);
    }

    /// <summary>
    /// Wrapper de SafeHandle para o handle de snapshot do Toolhelp32.
    /// CreateToolhelp32Snapshot retorna INVALID_HANDLE_VALUE (-1) em falha,
    /// não NULL, por isso SafeHandleZeroOrMinusOneIsInvalid é a base certa.
    /// </summary>
    internal sealed class SafeSnapshotHandle : SafeHandle
    {
        public SafeSnapshotHandle() : base(IntPtr.Zero, true) { }

        public override bool IsInvalid => handle == IntPtr.Zero || handle == new IntPtr(-1);

        protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
    }
}
