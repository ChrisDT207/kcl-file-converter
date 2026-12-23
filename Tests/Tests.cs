using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using ZooStepConverter.BusinessLogic.Common;
using ZooStepConverter.BusinessLogic.Services;
using ZooStepConverter.DataAccess;

// Plain console tests, so they build with the same built-in compiler as the app.
// They never call Zoo, use credits, or touch the saved login or installed CLI.
static class Tests
{
    class FakeZoo : ZooProcessRunner
    {
        public string Balance = "{\"monthly_api_credits_remaining\":100}";
        public int BalanceCode = 0;
        public Func<string, int> OnExport = f => 0;
        public string ExportOutput = "";
        public bool WriteStep = true;
        public List<string> Exported = new List<string>();
        public List<string> WorkingDirs = new List<string>();

        public override int RunZoo(string args, string workingDir, string token, Func<bool> cancel, int timeoutMs, out string output)
        {
            output = "zoo 0.2.204";
            if (args == "version" || args == "auth status") return 0;
            if (args.StartsWith("api ")) { output = Balance; return BalanceCode; }

            var m = Regex.Matches(args, "\"([^\"]*)\"");
            string file = m[0].Groups[1].Value;
            Exported.Add(file);
            WorkingDirs.Add(workingDir);
            output = ExportOutput;
            int code = OnExport(file);
            if (code == 0 && WriteStep) File.WriteAllText(Path.Combine(m[1].Groups[1].Value, "output.step"), "step of " + Path.GetFileName(file));
            return code;
        }
    }

    static int failures;
    static string root;
    static string logText;

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what);
        if (!ok) failures++;
    }

    static void Log(string s) { logText += s + "\n"; }

    static string Project(params string[] files)
    {
        string dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        foreach (string f in files)
        {
            string path = Path.Combine(dir, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "x = 1");
        }
        return dir;
    }

    static void Convert(FakeZoo zoo, string dir, ConversionMode mode, bool subfolders, Func<bool> cancel)
    {
        logText = "";
        new StepConversionService(zoo).ConvertFolder(dir, mode, subfolders, "secret-token", cancel, Log, delegate { }, null);
    }

    static string Step(string dir, string name) { return Path.Combine(dir, "STEP_Exports", name); }

    static void Conversion()
    {
        Console.WriteLine("Conversion");
        string dir = Project("a.kcl", "b.kcl", "c.kcl", @"STEP_Exports\a.step");
        var zoo = new FakeZoo();
        using (File.Open(Step(dir, "a.step"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        Check(logText.Contains("2 converted, 0 skipped, 1 failed"), "a locked .step file does not stop the batch");
        Check(zoo.Exported.Count == 2, "the locked file is not sent to Zoo");
        Check(File.ReadAllText(Step(dir, "a.step")) == "x = 1", "the locked file is left alone");

        Convert(new FakeZoo(), dir, ConversionMode.AllFiles, false, null);
        Check(File.ReadAllText(Step(dir, "a.step")) == "step of a.kcl", "an old .step file is replaced");

        zoo = new FakeZoo { OnExport = f => { if (f.EndsWith("a.kcl")) throw new IOException("boom"); return 0; } };
        Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        Check(logText.Contains("2 converted, 0 skipped, 1 failed"), "an unexpected error does not stop the batch");

        zoo = new FakeZoo { WriteStep = false };
        Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        Check(logText.Contains("0 converted, 3 skipped, 0 failed"), "files without geometry are skipped, not failed");

        zoo = new FakeZoo { OnExport = f => 1, ExportOutput = "first line\nUnrecognized version secret-token" };
        Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        string saved = File.ReadAllText(Step(dir, StepConversionService.LogFileName));
        Check(logText.Contains("Update CLI"), "an outdated CLI gives a hint to update");
        Check(saved.Contains("Unrecognized version") && !saved.Contains("secret-token"), "full output is logged without the token");

        zoo = new FakeZoo { OnExport = f => ZooProcessRunner.NotFound };
        Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        Check(zoo.Exported.Count == 1 && logText.Contains("not installed"), "a missing CLI stops the batch");

        zoo = new FakeZoo { OnExport = f => ZooProcessRunner.Cancelled };
        Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        Check(zoo.Exported.Count == 1 && logText.Contains("cancelled"), "cancelling stops the batch");

        dir = Project("main.kcl", "part.kcl", @"sub\main.kcl", @"sub\part.kcl", @"STEP_Exports\old.kcl");
        zoo = new FakeZoo();
        Convert(zoo, dir, ConversionMode.AllFiles, false, null);
        Check(zoo.Exported.Count == 2, "subfolders are ignored by default");
        zoo = new FakeZoo();
        Convert(zoo, dir, ConversionMode.AllFiles, true, null);
        Check(zoo.Exported.Count == 4 && File.Exists(Step(dir, @"sub\part.step")), "subfolders keep their layout, exports are not rescanned");
        Check(zoo.WorkingDirs.Contains(Path.Combine(dir, "sub")), "a file runs in its own folder");
        zoo = new FakeZoo();
        Convert(zoo, dir, ConversionMode.AssemblyOnly, true, null);
        Check(zoo.Exported.Count == 2 && zoo.Exported.TrueForAll(f => f.EndsWith("main.kcl")), "assembly mode only takes main.kcl");
        zoo = new FakeZoo();
        Convert(zoo, dir, ConversionMode.PartsOnly, true, null);
        Check(zoo.Exported.Count == 2 && zoo.Exported.TrueForAll(f => f.EndsWith("part.kcl")), "parts mode skips main.kcl");

        string link = Path.Combine(dir, "loop");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + dir + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })) p.WaitForExit();
        Check(Directory.Exists(link) && FolderLinks.IsLink(link) && !FolderLinks.IsLink(dir), "links are recognised");
        zoo = new FakeZoo();
        Convert(zoo, dir, ConversionMode.AllFiles, true, null);
        Check(zoo.Exported.Count == 4, "links are not followed");
        Directory.Delete(link);
    }

    static string Status(string balance, int code)
    {
        string status = null;
        logText = "";
        new AuthService(new FakeZoo { Balance = balance, BalanceCode = code }).Preflight(null, null, Log, (s, c) => status = s);
        return status;
    }

    static void Account()
    {
        Console.WriteLine("Account check");
        Check(Status("{\"monthly_api_credits_remaining\":1402,\"stable_api_credits_remaining\":0}", 0) == "Ready", "a balance containing 402 is not 'out of credits'");
        Check(Status("HTTP 402 Payment Required", 1) == "Out of credits", "a real 402 error is");
        Check(Status("{\"code\":\"missing_payment_method\"}", 1) == "Out of credits", "a missing payment method is");
        Check(Status("{\"monthly_api_credits_remaining\":0,\"stable_api_credits_remaining\":0}", 0) == "Out of credits", "a zero balance is");
        Thread.CurrentThread.CurrentCulture = new CultureInfo("en-ZA");
        Check(Status("{\"monthly_api_credits_remaining\":12.5}", 0) == "Ready", "decimals work with a decimal-comma region");
    }

    static void Login()
    {
        Console.WriteLine("Login");
        int calls = 0;
        PostForm post = delegate(string url, string body, out int status)
        {
            calls++;
            status = 400;
            if (calls == 1) throw new WebException("offline");
            if (calls == 2) return "{\"error\":\"authorization_pending\"}";
            status = 200;
            return "{\"access_token\":\"abc\"}";
        };
        Check(AuthService.WaitForToken("d", 0, post, null, Log, delegate { }) == "abc", "login survives a network glitch");

        post = delegate(string url, string body, out int status) { status = 400; return "{\"error\":\"access_denied\"}"; };
        Check(AuthService.WaitForToken("d", 0, post, null, Log, delegate { }) == null, "a denied login ends");

        var clock = Stopwatch.StartNew();
        Check(AuthService.WaitForToken("d", 30, post, () => clock.ElapsedMilliseconds > 300, Log, delegate { }) == null
            && clock.ElapsedMilliseconds < 5000, "login can be cancelled while waiting");
    }

    static void Processes()
    {
        Console.WriteLine("Running the CLI");
        string outp;
        var ping = new ZooProcessRunner("ping.exe");
        var clock = Stopwatch.StartNew();
        int code = ping.RunZoo("-n 30 127.0.0.1", null, null, () => clock.ElapsedMilliseconds > 500, 60000, out outp);
        Check(code == ZooProcessRunner.Cancelled && clock.ElapsedMilliseconds < 8000, "cancel kills the running process");
        clock = Stopwatch.StartNew();
        code = ping.RunZoo("-n 30 127.0.0.1", null, null, null, 500, out outp);
        Check(code == ZooProcessRunner.TimedOut && clock.ElapsedMilliseconds < 8000, "a stuck process times out");
        code = ping.RunZoo("-n 1 127.0.0.1", null, null, null, 60000, out outp);
        Check(code == 0 && outp.Contains("127.0.0.1"), "normal output and exit code are returned");
        code = new ZooProcessRunner("no-such-program.exe").RunZoo("", null, null, null, 1000, out outp);
        Check(code == ZooProcessRunner.NotFound, "a missing program is reported");
    }

    static void Updater()
    {
        Console.WriteLine("CLI updater");
        string dir = Project("new.exe", "zoo.exe");
        string fresh = Path.Combine(dir, "new.exe"), target = Path.Combine(dir, "zoo.exe");
        File.WriteAllText(fresh, "abc");
        const string abc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        Check(CliUpdateService.MatchesSha256(fresh, abc + "  /home/runner/zoo\n"), "a correct checksum passes");
        Check(!CliUpdateService.MatchesSha256(target, abc), "a wrong checksum fails");
        Check(!CliUpdateService.MatchesSha256(fresh, "Not Found"), "an unreadable checksum fails");

        CliUpdateService.ReplaceFile(fresh, target);
        Check(File.ReadAllText(target) == "abc" && Directory.GetFiles(dir).Length == 1, "the new version replaces the old one");
        bool threw = false;
        try { CliUpdateService.ReplaceFile(Path.Combine(dir, "missing.exe"), target); } catch (IOException) { threw = true; }
        Check(threw && File.ReadAllText(target) == "abc", "the old version comes back if replacing fails");
    }

    static int Main()
    {
        root = Path.Combine(Path.GetTempPath(), "ZooStepConverterTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { Conversion(); Account(); Login(); Processes(); Updater(); }
        finally { Directory.Delete(root, true); }
        Console.WriteLine(failures == 0 ? "\nAll tests passed." : "\n" + failures + " test(s) FAILED.");
        return failures == 0 ? 0 : 1;
    }
}
