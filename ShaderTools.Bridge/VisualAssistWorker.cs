using Microsoft.Win32;
using ShaderTools.VisualStudio.Services;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ShaderTools.Bridge
{
    internal static class VisualAssistWorker
    {
        // QueryFullProcessImageName also works when the bridge is 32-bit and VS is 64-bit.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

        internal static int Run(int major)
        {
            try
            {
                WaitForVisualStudioExit(major);
                using var key = Registry.CurrentUser.OpenSubKey(VisualAssistRegistration.ProfilePrefix + major, writable: true);
                if (key != null)
                    VisualAssistRegistration.ApplyPending(key);
                return 0;
            }
            catch (Exception ex)
            {
                // The UI launches this process without a console. Surface failures at the next startup.
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShaderTools");
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "visual-assist-" + major + ".log"), ex.Message);
                return 1;
            }
        }

        private static void WaitForVisualStudioExit(int major)
        {
            using var self = Process.GetCurrentProcess();
            var cutoff = DateTime.MaxValue;
            while (true)
            {
                Process? host = null;
                var candidates = Process.GetProcessesByName("devenv");
                try
                {
                    foreach (var candidate in candidates)
                    {
                        try
                        {
                            if (candidate.SessionId != self.SessionId || candidate.HasExited || candidate.StartTime.ToUniversalTime() > cutoff)
                                continue;
                            var path = new StringBuilder(1024);
                            int size = path.Capacity;
                            if (!QueryFullProcessImageName(candidate.Handle, 0, path, ref size))
                                throw new Win32Exception(Marshal.GetLastWin32Error());
                            if (FileVersionInfo.GetVersionInfo(path.ToString()).FileMajorPart == major)
                            {
                                host = candidate;
                                break;
                            }
                        }
                        catch (InvalidOperationException) when (candidate.HasExited) { }
                    }
                    if (host == null)
                        return;
                    host.WaitForExit();
                    // Include overlapping instances, but do not wait on the replacement VS in a restart.
                    cutoff = host.ExitTime.ToUniversalTime();
                }
                finally
                {
                    foreach (var process in candidates)
                        process.Dispose();
                }
            }
        }
    }
}
