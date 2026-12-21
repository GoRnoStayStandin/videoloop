using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VideoDisplayChecker
{
    internal static class PlaybackDiagnostics
    {
        public static void Write(Process player, TimeSpan uptime, string reason)
        {
            try
            {
                string vlc;
                player.Refresh();
                if (player.HasExited)
                    vlc = "PID=" + player.Id + "; код=0x" + player.ExitCode.ToString("X8", CultureInfo.InvariantCulture);
                else
                    vlc = Describe(player);
                var memory = new MemoryStatus();
                memory.Length = (uint)Marshal.SizeOf(typeof(MemoryStatus));
                string free = GlobalMemoryStatusEx(ref memory)
                    ? (memory.AvailablePhysical / 1048576).ToString(CultureInfo.InvariantCulture) + " МиБ"
                    : "неизвестно";
                using (Process self = Process.GetCurrentProcess())
                    Log.Write("Диагностика (" + reason + "): VLC " + vlc + "; работал=" + uptime
                        + "; VideoLoop " + Describe(self) + "; свободно ОЗУ=" + free);
            }
            catch (Exception ex)
            {
                // A process can exit during sampling; diagnostics must never trigger recovery.
                Log.Write("Диагностика недоступна: " + ex.Message);
            }
        }

        private static string Describe(Process process)
        {
            return string.Format(CultureInfo.InvariantCulture, "PID={0}; память={1} МиБ; private={2} МиБ; дескрипторов={3}",
                process.Id, process.WorkingSet64 / 1048576, process.PrivateMemorySize64 / 1048576, process.HandleCount);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
            public ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    }
}
