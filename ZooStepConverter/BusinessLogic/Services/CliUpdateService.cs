using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ZooStepConverter.DataAccess;

namespace ZooStepConverter.BusinessLogic.Services
{
    /// <summary>
    /// Business Logic Layer: Installs the latest Zoo CLI, verifying the download and restoring the old version on failure.
    /// </summary>
    public class CliUpdateService
    {
        private const string DownloadUrl = "https://github.com/KittyCAD/cli/releases/latest/download/zoo-x86_64-pc-windows-gnu";

        public void UpdateCli(Action<string> log, Action onPreflightNeeded)
        {
            log("");
            log("Updating Zoo CLI...");

            string zooPath = ZooProcessRunner.FindZooPath();
            if (zooPath == "zoo")
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                zooPath = Path.Combine(localAppData, "Zoo", "zoo.exe");
            }
            string download = Path.Combine(Path.GetDirectoryName(zooPath), "zoo.download.exe");

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(zooPath));

                log("  [1/3] Downloading the latest version (over 100 MB, this can take a while)...");
                string checksum;
                using (var wc = new WebClient())
                {
                    wc.Headers["User-Agent"] = "ZooStepConverter";
                    checksum = wc.DownloadString(DownloadUrl + ".sha256");
                    wc.Headers["User-Agent"] = "ZooStepConverter";
                    wc.DownloadFile(DownloadUrl, download);
                }

                log("  [2/3] Verifying the download...");
                if (!MatchesSha256(download, checksum))
                    throw new InvalidDataException("the download does not match Zoo's published checksum.");

                log("  [3/3] Replacing zoo.exe...");
                ReplaceFile(download, zooPath);
            }
            catch (Exception ex)
            {
                TryDelete(download);
                log("[ERROR] Update failed: " + ex.Message);
                log("        Your existing Zoo CLI, if any, was kept. Try again later.");
                return;
            }

            log("  Zoo CLI updated successfully!");
            if (onPreflightNeeded != null) onPreflightNeeded();
        }

        // checksumText is the content of a .sha256 file: the hash, optionally followed by a file name.
        public static bool MatchesSha256(string file, string checksumText)
        {
            var expected = Regex.Match(checksumText ?? "", @"^\s*([0-9a-fA-F]{64})\b");
            if (!expected.Success) return false;
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(file))
            {
                string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                return string.Equals(actual, expected.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Moves newFile over target. A running .exe cannot be overwritten but can be renamed,
        // so the old file is moved aside first, and moved back if the new one cannot be placed.
        public static void ReplaceFile(string newFile, string target)
        {
            string backup = target + ".old";
            // Includes backups an earlier update could not delete because the old version was still running
            foreach (string old in Directory.GetFiles(Path.GetDirectoryName(target), Path.GetFileName(target) + "*.old")) TryDelete(old);
            if (File.Exists(backup)) backup = target + "." + Guid.NewGuid().ToString("N") + ".old";

            bool hadOld = File.Exists(target);
            if (hadOld) File.Move(target, backup);
            try
            {
                File.Move(newFile, target);
            }
            catch
            {
                if (hadOld) File.Move(backup, target);
                throw;
            }
            if (hadOld) TryDelete(backup);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
