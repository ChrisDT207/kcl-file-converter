using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ZooStepConverter.DataAccess
{
    /// <summary>
    /// Data Access Layer: Handles discovery and execution of the local Zoo CLI process.
    /// </summary>
    public class ZooProcessRunner
    {
        // Special results of RunZoo, next to the CLI's own exit codes.
        public const int NotFound = -1001;
        public const int Cancelled = -1002;
        public const int TimedOut = -1003;

        public const int DefaultTimeoutMs = 60 * 1000;

        private readonly string _exePath;
        private readonly object _lock = new object();
        private Process _current;

        public ZooProcessRunner() : this(null) { }

        // exePath overrides the normal discovery of zoo.exe (used by the tests).
        public ZooProcessRunner(string exePath)
        {
            _exePath = exePath;
        }

        // Discovers the path to zoo.exe: standard AppData location first, then PATH.
        public static string FindZooPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string defaultPath = Path.Combine(localAppData, "Zoo", "zoo.exe");
            if (File.Exists(defaultPath)) return defaultPath;

            return "zoo";
        }

        // Returns the CLI's exit code, or NotFound / Cancelled / TimedOut.
        // The process is killed when it is cancelled or runs longer than timeoutMs.
        public virtual int RunZoo(string args, string workingDir, string apiToken, Func<bool> isCancelRequested, int timeoutMs, out string output)
        {
            output = "";
            var psi = new ProcessStartInfo(_exePath ?? FindZooPath(), args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            if (!string.IsNullOrEmpty(workingDir) && Directory.Exists(workingDir))
            {
                psi.WorkingDirectory = workingDir;
            }
            if (!string.IsNullOrEmpty(apiToken)) psi.EnvironmentVariables["ZOO_API_TOKEN"] = apiToken;

            Process p;
            try { p = Process.Start(psi); }
            catch (Win32Exception) { return NotFound; }

            using (p)
            {
                lock (_lock) _current = p;
                try
                {
                    var so = p.StandardOutput.ReadToEndAsync();
                    var se = p.StandardError.ReadToEndAsync();
                    int stopped = 0;
                    var clock = Stopwatch.StartNew();
                    while (!p.WaitForExit(100))
                    {
                        if (isCancelRequested != null && isCancelRequested()) stopped = Cancelled;
                        else if (clock.ElapsedMilliseconds > timeoutMs) stopped = TimedOut;
                        if (stopped != 0)
                        {
                            Kill(p);
                            p.WaitForExit(5000);
                            break;
                        }
                    }

                    // After a kill, do not wait forever for streams a child may still hold open.
                    if (stopped == 0) Task.WaitAll(so, se);
                    else { try { Task.WaitAll(new Task[] { so, se }, 2000); } catch (AggregateException) { } }

                    output = (ResultOf(so) + "\n" + ResultOf(se)).Trim();
                    return stopped != 0 ? stopped : p.ExitCode;
                }
                finally
                {
                    lock (_lock) _current = null;
                }
            }
        }

        // Stops the running CLI process, if any, so closing the app does not leave it behind.
        public void KillCurrent()
        {
            lock (_lock)
            {
                if (_current != null) Kill(_current);
            }
        }

        private static void Kill(Process p)
        {
            try { p.Kill(); }
            catch (InvalidOperationException) { } // already exited
            catch (Win32Exception) { }            // already exiting
        }

        private static string ResultOf(Task<string> t)
        {
            return t.Status == TaskStatus.RanToCompletion ? t.Result : "";
        }
    }
}
