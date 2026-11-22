using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GorillaDesktop
{
    // Programları oyunun alt işlemi olarak değil, Windows masaüstünün (explorer) alt işlemi olarak başlatır.
    // Neden: paylaşım sesi "Gorilla Tag ve alt işlemleri hariç" yakalanır; oyunun açtığı Edge/Discord/Spotify
    // oyunun alt işlemi olursa onların sesi de gitmezdi. Olmazsa normal yolla başlatır.
    internal static class ProcessLauncher
    {
        // Başlatılan işlemin kimliği (bilinmiyorsa 0)
        public static int Start(string exe, string args, bool shellFallback = false)
        {
            try
            {
                var pid = StartUnderExplorer(exe, args);
                if (pid != 0) return pid;
            }
            catch (Exception e)
            {
                Plugin.Log?.LogInfo("Masaüstü altında başlatılamadı, normal başlatılıyor: " + e.Message);
            }
            using (var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = shellFallback }))
                return p?.Id ?? 0;
        }

        private static int StartUnderExplorer(string exe, string args)
        {
            GetWindowThreadProcessId(GetShellWindow(), out var explorerPid);
            if (explorerPid == 0) return 0;
            var parent = OpenProcess(PROCESS_CREATE_PROCESS, false, explorerPid);
            if (parent == IntPtr.Zero) return 0;

            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var list = Marshal.AllocHGlobal(size);
            var parentSlot = Marshal.AllocHGlobal(IntPtr.Size);
            var initialized = false;
            try
            {
                if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
                initialized = true;
                Marshal.WriteIntPtr(parentSlot, parent);
                if (!UpdateProcThreadAttribute(list, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PARENT_PROCESS, parentSlot,
                        (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();

                var si = new STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
                si.StartupInfo.lpDesktop = "winsta0\\default"; // kullanıcının masaüstü (yoksa program açılırken çöker)
                si.lpAttributeList = list;
                var commandLine = "\"" + exe + "\"" + (string.IsNullOrEmpty(args) ? "" : " " + args);
                var dir = System.IO.Path.GetDirectoryName(exe);
                if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                        EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, dir, ref si, out var pi))
                    throw new Win32Exception();
                CloseHandle(pi.hThread);
                try
                {
                    // Bu yolla açılamayan programlar (ör. komut satırı programları) hemen 0xC0000142 ile kapanır:
                    // o zaman normal yoldan başlatılsın
                    if (WaitForSingleObject(pi.hProcess, 400) == 0 && GetExitCodeProcess(pi.hProcess, out var code) &&
                        code == STATUS_DLL_INIT_FAILED)
                    {
                        Plugin.Log?.LogInfo("Masaüstü altında açılamadı, normal başlatılıyor");
                        return 0;
                    }
                }
                finally { CloseHandle(pi.hProcess); }
                return pi.dwProcessId;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
                Marshal.FreeHGlobal(parentSlot);
                CloseHandle(parent);
            }
        }

        private const uint STATUS_DLL_INIT_FAILED = 0xC0000142;
        [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);

        private const uint PROCESS_CREATE_PROCESS = 0x0080;
        private const int PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000, CREATE_UNICODE_ENVIRONMENT = 0x00000400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
        [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string app, string commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inherit,
            uint flags, IntPtr environment, string currentDirectory, ref STARTUPINFOEX startupInfo, out PROCESS_INFORMATION info);
    }
}
