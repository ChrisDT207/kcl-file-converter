using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ZooStepConverter.BusinessLogic.Common;
using ZooStepConverter.DataAccess;

namespace ZooStepConverter.BusinessLogic.Services
{
    /// <summary>
    /// Business Logic Layer: Coordinates batch KCL-to-STEP conversion and mode filtering.
    /// </summary>
    public class StepConversionService
    {
        public const string OutputFolderName = "STEP_Exports";
        public const string LogFileName = "conversion_log.txt";

        // Large assemblies can take minutes; anything beyond this is treated as stuck.
        private const int FileTimeoutMinutes = 15;

        private enum FileResult { Converted, Skipped, Failed, Stop }

        private readonly ZooProcessRunner _processRunner;

        public StepConversionService(ZooProcessRunner processRunner)
        {
            _processRunner = processRunner ?? new ZooProcessRunner();
        }

        public void ConvertFolder(
            string folder,
            ConversionMode mode,
            bool includeSubfolders,
            string apiToken,
            Func<bool> isCancelRequested,
            Action<string> log,
            Action<int, int> updateProgress,
            Action<string> onOutputDirectoryReady)
        {
            folder = Path.GetFullPath(folder);
            var files = FindFiles(folder, mode, includeSubfolders, log);
            if (files.Count == 0)
            {
                log("[INFO] No matching .kcl files for the selected mode in " + folder);
                return;
            }

            string outDir = Path.Combine(folder, OutputFolderName);
            string tmpRoot = Path.Combine(Path.GetTempPath(), "ZooStepConverter_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outDir);
            Directory.CreateDirectory(tmpRoot);
            if (onOutputDirectoryReady != null) onOutputDirectoryReady(outDir);
            updateProgress(0, files.Count);

            log("");
            log(string.Format("Converting {0} file(s) from: {1}", files.Count, folder));

            int ok = 0, skipped = 0, failed = 0;
            bool sawAuthError = false;
            var details = new StringBuilder();
            details.AppendLine("Conversion of " + folder + " on " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    if (isCancelRequested != null && isCancelRequested())
                    {
                        log("[!] Conversion cancelled.");
                        break;
                    }

                    string relative = files[i].Substring(folder.Length).TrimStart('\\', '/');
                    log(string.Format("[{0}/{1}] {2} ...", i + 1, files.Count, relative));

                    string output = "";
                    FileResult result;
                    try
                    {
                        string dest = Path.Combine(outDir, Path.ChangeExtension(relative, ".step"));
                        // A fresh folder per file, so one file's result can never be taken for another's.
                        string tmpDir = Path.Combine(tmpRoot, i.ToString());
                        Directory.CreateDirectory(tmpDir);
                        result = ConvertFile(files[i], dest, tmpDir, apiToken, isCancelRequested, log, out output);
                    }
                    catch (Exception ex)
                    {
                        // A problem with one file must not stop the rest of the batch.
                        log("    [!] FAILED: " + ex.Message);
                        output += Environment.NewLine + ex.Message;
                        result = FileResult.Failed;
                    }

                    if (!string.IsNullOrEmpty(apiToken)) output = output.Replace(apiToken, "<token>");
                    details.AppendLine().AppendLine("=== " + relative + " - " + result).AppendLine(output);

                    if (result == FileResult.Stop) break;
                    if (result == FileResult.Converted) ok++;
                    else if (result == FileResult.Skipped) skipped++;
                    else
                    {
                        failed++;
                        if (output.Contains("Authorization") && output.Contains("websocket")) sawAuthError = true;
                    }
                    updateProgress(i + 1, files.Count);
                }
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }

            log("");
            log(string.Format("Done: {0} converted, {1} skipped, {2} failed.", ok, skipped, failed));
            if (ok > 0) log("STEP files are in: " + outDir);
            try
            {
                string logPath = Path.Combine(outDir, LogFileName);
                File.WriteAllText(logPath, details.ToString(), Encoding.UTF8);
                log("Full Zoo output: " + logPath);
            }
            catch (Exception ex)
            {
                log("[!] Could not write the log file: " + ex.Message);
            }

            if (sawAuthError)
            {
                log("");
                log("The \"Bearer <token>\" websocket error usually means the account is OUT OF");
                log("CREDITS, not that the login is wrong (the CLI reports it misleadingly).");
                log("Click \"Check Account\" to confirm, and see https://zoo.dev/account");
            }
        }

        private FileResult ConvertFile(string file, string dest, string tmpDir, string apiToken, Func<bool> isCancelRequested, Action<string> log, out string output)
        {
            output = "";
            Directory.CreateDirectory(Path.GetDirectoryName(dest));

            // Check this before converting, so no Zoo credits are spent on a result that cannot be saved.
            if (IsLocked(dest))
            {
                output = dest + " is open in another program or read-only.";
                log("    [!] FAILED: " + Path.GetFileName(dest) + " is open in another program or read-only. Close it and convert again.");
                return FileResult.Failed;
            }

            // Relative imports resolve from the file's own folder
            int code = _processRunner.RunZoo(
                string.Format("kcl export --output-format=step \"{0}\" \"{1}\"", file, tmpDir),
                Path.GetDirectoryName(file), apiToken, isCancelRequested, FileTimeoutMinutes * 60 * 1000, out output);

            if (code == ZooProcessRunner.NotFound)
            {
                output = "The Zoo CLI could not be started.";
                log("[ERROR] The Zoo CLI is not installed. Click \"Update CLI\" to install it.");
                return FileResult.Stop;
            }
            if (code == ZooProcessRunner.Cancelled)
            {
                log("[!] Conversion cancelled.");
                return FileResult.Stop;
            }
            if (code == ZooProcessRunner.TimedOut)
            {
                log("    [!] FAILED: stopped after " + FileTimeoutMinutes + " minutes without a result.");
                return FileResult.Failed;
            }
            if (code != 0)
            {
                log("    [!] FAILED: " + TextHelpers.CleanErrorSummary(output));
                if (output.Contains("Unrecognized version"))
                    log("        This file needs a newer Zoo CLI. Click \"Update CLI\", then convert again.");
                return FileResult.Failed;
            }

            var produced = Directory.GetFiles(tmpDir, "*.step");
            if (produced.Length == 0)
            {
                // Parameters / dimensions files contain constants but no geometry
                log("    [-] Skipped: no geometry to export (the file may only define constants/parameters).");
                return FileResult.Skipped;
            }

            File.Delete(dest);
            File.Move(produced[0], dest);
            log("    [+] Saved " + Path.GetFileName(dest));
            return FileResult.Converted;
        }

        private static bool IsLocked(string path)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return false;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }

        private static List<string> FindFiles(string folder, ConversionMode mode, bool includeSubfolders, Action<string> log)
        {
            var found = new List<string>();
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                try
                {
                    foreach (string f in Directory.GetFiles(dir, "*.kcl"))
                    {
                        bool isMain = string.Equals(Path.GetFileName(f), "main.kcl", StringComparison.OrdinalIgnoreCase);
                        if (mode == ConversionMode.AllFiles || isMain == (mode == ConversionMode.AssemblyOnly)) found.Add(f);
                    }
                    if (!includeSubfolders) break;
                    foreach (string sub in Directory.GetDirectories(dir))
                    {
                        if (string.Equals(Path.GetFileName(sub), OutputFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (FolderLinks.IsLink(sub)) continue; // junctions can loop back on themselves
                        pending.Push(sub);
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    log("[!] No permission to read " + dir + ", skipping it.");
                }
                catch (IOException ex)
                {
                    log("[!] Could not read " + dir + ": " + ex.Message);
                }
            }
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }
    }
}
