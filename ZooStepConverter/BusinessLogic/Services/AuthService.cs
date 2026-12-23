using System;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using ZooStepConverter.BusinessLogic.Common;
using ZooStepConverter.DataAccess;

namespace ZooStepConverter.BusinessLogic.Services
{
    public delegate string PostForm(string url, string body, out int status);

    /// <summary>
    /// Business Logic Layer: Handles Zoo authentication, OAuth2 device flow, and account preflight validation.
    /// </summary>
    public class AuthService
    {
        private const int LoginTimeoutSeconds = 900;

        private readonly ZooProcessRunner _processRunner;

        public AuthService(ZooProcessRunner processRunner)
        {
            _processRunner = processRunner ?? new ZooProcessRunner();
        }

        public void Preflight(string apiToken, Func<bool> isCancelRequested, Action<string> log, Action<string, Color> setStatus)
        {
            log("Checking Zoo CLI...");
            string outp;
            int code = Run("version", apiToken, isCancelRequested, out outp);
            if (code == ZooProcessRunner.NotFound)
            {
                log("[ERROR] The Zoo CLI is not installed (or not in PATH).");
                log("Click \"Update CLI\" to install it, or see https://zoo.dev/docs/developer-tools/cli");
                setStatus("Zoo CLI missing", Color.Firebrick);
                return;
            }
            if (Interrupted(code, log, setStatus)) return;
            if (code != 0)
            {
                log("[ERROR] The Zoo CLI does not run properly: " + TextHelpers.CleanErrorSummary(outp));
                log("Click \"Update CLI\" to reinstall it.");
                setStatus("Zoo CLI broken", Color.Firebrick);
                return;
            }

            string verLine = TextHelpers.FirstLine(outp);
            log("  Zoo CLI found: " + verLine);

            // CLI versions before 0.2.204 lack stable KCL 3.0 support
            var verMatch = Regex.Match(verLine, @"\b(\d+\.\d+\.\d+)\b");
            Version version;
            if (verMatch.Success && Version.TryParse(verMatch.Groups[1].Value, out version))
            {
                if (version < new Version(0, 2, 204))
                {
                    log("  [!] KCL 3.0 projects need Zoo CLI v0.2.204 or later, and you have v" + version + ".");
                    log("      Click \"Update CLI\" to upgrade.");
                }
                else
                {
                    log("  [+] CLI version supports KCL 1.0, 2.0, and 3.0 natively.");
                }
            }

            code = Run("auth status", apiToken, isCancelRequested, out outp);
            if (Interrupted(code, log, setStatus)) return;
            if (code != 0)
            {
                log("[!] Not logged in. Click \"Login with Zoo\" - a browser opens, you approve, done.");
                setStatus("Not logged in", Color.Firebrick);
                return;
            }
            log("  Logged in: " + TextHelpers.FirstLine(outp));

            // The engine's "Please send { Authorization: Bearer <token> }" websocket error
            // is usually NOT an auth problem - it is what a credit/billing-blocked account
            // sees (github.com/KittyCAD/cli/issues/1745). Only the REST API tells the truth,
            // so check the real balance here.
            code = Run("api /user/payment/balance", apiToken, isCancelRequested, out outp);
            if (Interrupted(code, log, setStatus)) return;

            // Only trust "402" in an error: a normal reply can contain it in a balance or an id.
            if (code != 0 && (outp.Contains("missing_payment_method") || Regex.IsMatch(outp, @"\b402\b")))
            {
                log("[!] ACCOUNT BLOCKED: no credits remaining and no payment method on file.");
                log("    This is what causes the misleading \"Bearer <token>\" websocket error.");
                log("    Fix it at https://zoo.dev/account (add payment method or wait for the monthly reset).");
                setStatus("Out of credits", Color.Firebrick);
                return;
            }

            double? monthly = TextHelpers.JsonNumber(outp, "monthly_api_credits_remaining");
            double? stable = TextHelpers.JsonNumber(outp, "stable_api_credits_remaining");
            if (code == 0 && (monthly.HasValue || stable.HasValue))
            {
                double m = monthly ?? 0;
                double s = stable ?? 0;
                log(string.Format("  Credits remaining - monthly: {0}, purchased: {1}", m, s));
                if (m <= 0 && s <= 0)
                {
                    log("[!] ZERO CREDITS LEFT. Engine commands will fail with the misleading");
                    log("    \"Bearer <token>\" websocket error until credits reset or a payment");
                    log("    method is added at https://zoo.dev/account");
                    setStatus("Out of credits", Color.Firebrick);
                    return;
                }
            }
            else
            {
                log("  [!] Could not read your credit balance. Conversions may still work.");
            }
            log("Ready.");
            setStatus("Ready", Color.ForestGreen);
        }

        public void OAuthLogin(Func<bool> isCancelRequested, Action<string> log, Action<string, Color> setStatus, Action<string> onTokenReceived, Action onPreflightNeeded)
        {
            log("");
            log("Starting Zoo login...");
            int status;
            string resp = ZooApiClient.HttpPostForm(ZooApiClient.ApiHost + "oauth2/device/auth", "client_id=" + ZooApiClient.ClientId, out status);
            string deviceCode = TextHelpers.JsonStr(resp, "device_code");
            string userCode = TextHelpers.JsonStr(resp, "user_code");
            string uri = TextHelpers.JsonStr(resp, "verification_uri_complete");
            if (uri == null) uri = TextHelpers.JsonStr(resp, "verification_uri");
            if (deviceCode == null || uri == null)
            {
                log("[ERROR] Unexpected response from Zoo: " + TextHelpers.Truncate(resp, 300));
                return;
            }

            int interval = 5;
            var im = Regex.Match(resp, "\"interval\"\\s*:\\s*(\\d+)");
            if (im.Success) interval = Math.Max(1, int.Parse(im.Groups[1].Value));

            uri = uri.Replace("\\u0026", "&");
            log("A browser window is opening. Approve the login there.");
            if (userCode != null) log("The page should show this code: " + userCode);
            try { Process.Start(uri); }
            catch { log("Could not open a browser automatically. Open this URL yourself: " + uri); }

            setStatus("Waiting for browser…", Color.DarkOrange);
            string token = WaitForToken(deviceCode, interval, ZooApiClient.HttpPostForm, isCancelRequested, log, setStatus);
            if (token == null) return;

            bool saved = TokenRepository.SaveToken(token);
            if (onTokenReceived != null) onTokenReceived(token);
            string email = null;
            try { email = TextHelpers.JsonStr(ZooApiClient.HttpGet(ZooApiClient.ApiHost + "user", token), "email"); } catch { }
            log("Logged in" + (email != null ? " as " + email : "") + ".");
            log(saved ? "Login saved for next time." : "[!] The login could not be saved, so you will need to log in again next time.");
            if (onPreflightNeeded != null) onPreflightNeeded();
        }

        // Polls until the login is approved. Returns null if it failed or was cancelled (already logged).
        public static string WaitForToken(string deviceCode, int interval, PostForm post, Func<bool> isCancelRequested, Action<string> log, Action<string, Color> setStatus)
        {
            string body = "grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code"
                + "&device_code=" + Uri.EscapeDataString(deviceCode)
                + "&client_id=" + ZooApiClient.ClientId;
            bool warnedNetwork = false;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < LoginTimeoutSeconds)
            {
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < interval * 1000)
                {
                    if (isCancelRequested != null && isCancelRequested())
                    {
                        log("[!] Login cancelled.");
                        setStatus("Login cancelled", Color.DarkOrange);
                        return null;
                    }
                    Thread.Sleep(100);
                }

                int status;
                string resp;
                try { resp = post(ZooApiClient.ApiHost + "oauth2/device/token", body, out status); }
                catch (WebException ex)
                {
                    // A dropped connection should not throw away a login in progress.
                    if (!warnedNetwork) log("[!] Network problem (" + ex.Message + "). Still trying...");
                    warnedNetwork = true;
                    continue;
                }

                string token = TextHelpers.JsonStr(resp, "access_token");
                if (token != null) return token;

                if (resp.Contains("slow_down")) interval += 5;
                else if (resp.Contains("expired"))
                {
                    log("[ERROR] The login code expired. Click \"Login with Zoo\" to try again.");
                    setStatus("Login expired", Color.Firebrick);
                    return null;
                }
                else if (!resp.Contains("authorization_pending") && status >= 400 && status < 500)
                {
                    log("[ERROR] Login failed: " + TextHelpers.Truncate(resp, 300));
                    setStatus("Login failed", Color.Firebrick);
                    return null;
                }
            }
            log("[ERROR] Login timed out. Click \"Login with Zoo\" to try again.");
            setStatus("Login timed out", Color.Firebrick);
            return null;
        }

        private int Run(string args, string apiToken, Func<bool> isCancelRequested, out string outp)
        {
            return _processRunner.RunZoo(args, null, apiToken, isCancelRequested, ZooProcessRunner.DefaultTimeoutMs, out outp);
        }

        private static bool Interrupted(int code, Action<string> log, Action<string, Color> setStatus)
        {
            if (code == ZooProcessRunner.Cancelled)
            {
                log("[!] Check cancelled.");
                setStatus("Check cancelled", Color.DarkOrange);
                return true;
            }
            if (code == ZooProcessRunner.TimedOut)
            {
                log("[ERROR] The Zoo CLI did not answer in time. Check your internet connection and try again.");
                setStatus("Check timed out", Color.Firebrick);
                return true;
            }
            return false;
        }
    }
}
