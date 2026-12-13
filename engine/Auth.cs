using System;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading;

namespace LingServe
{
    // Gate for destructive commands (removing a site from the collection).
    // Windows: the account password, verified by the OS with LogonUser (UAC cannot prompt from the background engine).
    // Linux / macOS: the sudo password, checked with `sudo -S -k -v` (the password is never stored or logged).
    public static class Auth
    {
        public const string UacArg = "--uac-confirm";

        public static bool NeedsPassword { get { return true; } }

        public static bool Confirm(string password, out string why)
        {
            why = "";
            try
            {
                bool ok = OperatingSystem.IsWindows() ? WinPassword(password, out why) : Sudo(password, out why);
                if (!ok) Thread.Sleep(2000); // slow down guessing
                return ok;
            }
            catch (Exception e) { why = e.Message; return false; }
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        // LOGON32_LOGON_NETWORK (3): checks the password without keeping a session. The password is never stored or logged.
        static bool WinPassword(string password, out string why)
        {
            why = "";
            if (string.IsNullOrEmpty(password)) { why = "password required"; return false; }
            IntPtr tok;
            if (LogonUser(Environment.UserName, Environment.UserDomainName, password, 3, 0, out tok)) { CloseHandle(tok); return true; }
            why = "wrong password";
            return false;
        }

        static bool Uac(out string why)
        {
            why = "";
            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath,
                Arguments = UacArg,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    if (p == null) { why = "could not start the elevation helper"; return false; }
                    if (!p.WaitForExit(120000)) { try { p.Kill(); } catch (Exception) { } why = "UAC prompt timed out"; return false; }
                    if (p.ExitCode != 0) { why = "elevation helper refused"; return false; }
                }
            }
            catch (System.ComponentModel.Win32Exception) { why = "UAC prompt was declined"; return false; }
            return true;
        }

        // Runs in the elevated child: only succeeds when it really holds an administrator token.
        public static int ElevatedChild()
        {
            using (var id = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator) ? 0 : 3;
        }

        static bool Sudo(string password, out string why)
        {
            why = "";
            if (string.IsNullOrEmpty(password)) { why = "password required"; return false; }
            var psi = new ProcessStartInfo
            {
                FileName = "sudo",
                Arguments = "-S -k -v -p \"\"",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using (var p = Process.Start(psi))
            {
                p.StandardInput.WriteLine(password);
                p.StandardInput.Close();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch (Exception) { } why = "sudo timed out"; return false; }
                if (p.ExitCode != 0) { why = "wrong password"; return false; }
            }
            try { Process.Start(new ProcessStartInfo { FileName = "sudo", Arguments = "-k", UseShellExecute = false })?.WaitForExit(2000); } catch (Exception) { }
            return true;
        }
    }
}
