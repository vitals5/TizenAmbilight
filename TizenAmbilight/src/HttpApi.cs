using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TizenAmbilight
{
    static partial class Ambilight
    {
        // ================================================================ embedded on-TV REST API
        // Allows Home Assistant (or any HTTP client on the LAN) to read status, read/update all
        // settings persistently (<StateDir>/settings.json), and trigger actions without external
        // helper scripts or TPK rebuilds.

        const int HttpMaxBodyBytes = 65536;
        static TcpListener _httpListener;
        static int _httpApiStarted;
        static byte[] _uiHtmlCache;

        static byte[] LoadUiHtml()
        {
            byte[] cached = Volatile.Read(ref _uiHtmlCache);
            if (cached != null) return cached;
            string[] candidates = new[]
            {
                Path.Combine(ResDir(), "ui.html"),
                Path.Combine(BinResDir(), "ui.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? "", "res", "ui.html")
            };
            foreach (string p in candidates)
            {
                try
                {
                    if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
                    byte[] data = File.ReadAllBytes(p);
                    if (data.Length > 0)
                    {
                        Volatile.Write(ref _uiHtmlCache, data);
                        return data;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }

        static void StartHttpApi(Config cfg, Stats st)
        {
            if (cfg.ApiPort <= 0)
            {
                L("http api disabled (apiPort=0)");
                return;
            }
            if (Interlocked.Exchange(ref _httpApiStarted, 1) != 0) return;

            var t = new Thread(() => HttpApiLoop(cfg, st));
            t.IsBackground = true;
            t.Start();
        }

        static void HttpApiLoop(Config cfg, Stats st)
        {
            try
            {
                _httpListener = new TcpListener(IPAddress.Any, cfg.ApiPort);
                _httpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _httpListener.Start();
                L("http api listening on 0.0.0.0:" + cfg.ApiPort);
            }
            catch (Exception e)
            {
                L("http api FAILED to bind port " + cfg.ApiPort + ": " + e.GetType().Name + ": " + e.Message);
                return;
            }

            while (!_stopping)
            {
                try
                {
                    TcpClient client = _httpListener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ => HandleHttpClient(client, cfg, st));
                }
                catch (SocketException)
                {
                    if (_stopping) break;
                    Thread.Sleep(200);
                }
                catch (Exception e)
                {
                    L("http api accept error: " + e.GetType().Name + ": " + e.Message);
                    Thread.Sleep(200);
                }
            }
        }

        static void HandleHttpClient(TcpClient client, Config cfg, Stats st)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    NetworkStream ns = client.GetStream();

                    string method, path, body;
                    int readErr;
                    bool wantsHtml;
                    if (!ReadHttpRequest(ns, out method, out path, out body, out readErr, out wantsHtml))
                    {
                        if (readErr == 413)
                            WriteHttpResponse(ns, 413, "Payload Too Large",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", "body too large" } }));
                        else
                            WriteHttpResponse(ns, 400, "Bad Request",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", "malformed http request" } }));
                        return;
                    }

                    if (method == "OPTIONS")
                    {
                        WriteHttpResponse(ns, 204, "No Content", "");
                        return;
                    }

                    if (method == "GET" && (path == "/ui" || path == "/ui/" || path == "/index.html" || (path == "/" && wantsHtml)))
                    {
                        byte[] html = LoadUiHtml();
                        if (html == null)
                        {
                            WriteHttpResponse(ns, 404, "Not Found",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", "ui.html not found" } }));
                            return;
                        }
                        WriteHttpBytes(ns, 200, "OK", "text/html; charset=utf-8", html, "Cache-Control: no-cache\r\n");
                        return;
                    }

                    if (method == "GET" && (path == "/" || path == "/api/health"))
                    {
                        var h = new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "app", AppId },
                            { "version", Version },
                            { "model", _modelName ?? "" },
                            { "api_port", (long)cfg.ApiPort }
                        };
                        WriteHttpResponse(ns, 200, "OK", Json.ToJson(h));
                        return;
                    }

                    if (method == "GET" && path == "/api/config")
                    {
                        Dictionary<string, object> snap;
                        lock (_cfgLock) { snap = cfg.ToSettingsJson(true); }
                        WriteHttpResponse(ns, 200, "OK", Json.ToJson(snap));
                        return;
                    }

                    if ((method == "POST" || method == "PUT" || method == "PATCH") && path == "/api/config")
                    {
                        Dictionary<string, object> patch;
                        try { patch = ConfigFile.Parse(string.IsNullOrEmpty(body) ? "{}" : body); }
                        catch (Exception ex)
                        {
                            WriteHttpResponse(ns, 400, "Bad Request",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } }));
                            return;
                        }
                        List<string> applied = ApplySettingsPatch(cfg, patch, true);
                        Dictionary<string, object> snap;
                        lock (_cfgLock) { snap = cfg.ToSettingsJson(true); }
                        var resp = new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "applied", applied },
                            { "config", snap }
                        };
                        WriteHttpResponse(ns, 200, "OK", Json.ToJson(resp));
                        return;
                    }

                    if (method == "GET" && path == "/api/status")
                    {
                        WriteHttpResponse(ns, 200, "OK", Json.ToJson(BuildApiStatus(cfg, st)));
                        return;
                    }

                    if (method == "POST" && path == "/api/action")
                    {
                        Dictionary<string, object> req;
                        try { req = ConfigFile.Parse(string.IsNullOrEmpty(body) ? "{}" : body); }
                        catch (Exception ex)
                        {
                            WriteHttpResponse(ns, 400, "Bad Request",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } }));
                            return;
                        }
                        object actObj;
                        string act = (req.TryGetValue("action", out actObj) && actObj is string)
                            ? ((string)actObj).Trim().ToLowerInvariant()
                            : "";
                        if (act.Length == 0)
                        {
                            WriteHttpResponse(ns, 400, "Bad Request",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", "missing action" } }));
                            return;
                        }

                        string err = ExecuteApiAction(cfg, act);
                        if (err != null)
                        {
                            WriteHttpResponse(ns, 400, "Bad Request",
                                Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", err } }));
                            return;
                        }
                        Dictionary<string, object> snap;
                        lock (_cfgLock) { snap = cfg.ToSettingsJson(true); }
                        WriteHttpResponse(ns, 200, "OK",
                            Json.ToJson(new Dictionary<string, object> { { "ok", true }, { "action", act }, { "config", snap } }));
                        return;
                    }

                    WriteHttpResponse(ns, 404, "Not Found",
                        Json.ToJson(new Dictionary<string, object> { { "ok", false }, { "error", "not found" } }));
                }
                catch { /* socket closed or timed out */ }
            }
        }

        static string ExecuteApiAction(Config cfg, string act)
        {
            switch (act)
            {
                case "pause":
                    _capturePaused = true;
                    _pausedByApi = true;
                    return null;
                case "run":
                    _capturePaused = false;
                    _pausedByApi = false;
                    _pauseLogged = false;
                    return null;
                case "test_on":
                    cfg.TestPattern = true;
                    return null;
                case "test_off":
                    cfg.TestPattern = false;
                    return null;
                case "blackout":
                    if (cfg.HasWled) WledOutput.SendBlackout(cfg.WledIp, cfg.WledPort, cfg.LedCount);
                    return null;
                case "reset_config":
                    ResetRuntimeSettings(cfg);
                    return null;
                default:
                    return "unknown action '" + act + "'";
            }
        }

        static string PackZoneHex(ZoneColors c)
        {
            if (c == null || c.Count <= 0) return "";
            var sb = new StringBuilder(c.Count * 6);
            for (int i = 0; i < c.Count; i++)
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:x2}{1:x2}{2:x2}", c.R[i], c.G[i], c.B[i]);
            return sb.ToString();
        }

        static Dictionary<string, object> BuildApiStatus(Config cfg, Stats st)
        {
            ZoneLayout layout = _liveLayout;
            ZoneColors smoothed = _liveSmoothed;
            ZoneColors preview = (cfg.TestPattern && layout != null)
                ? ZoneLayout.BuildTestPattern(layout) : smoothed;
            double runSec = (DateTime.UtcNow - st.RunStart).TotalSeconds;
            double winSec = st.Window.Elapsed.TotalSeconds;
            double winFps = winSec > 0 ? st.WindowFrames / winSec : 0.0;
            if (winFps <= 0.0 && st.LastWindowFps > 0.0) winFps = st.LastWindowFps;

            var w = new Dictionary<string, object>
            {
                { "app", AppId },
                { "version", Version },
                { "model", _modelName ?? "" },
                { "uptime_s", runSec },
                { "power_state", st.PowerState ?? "unknown" },
                { "paused", _capturePaused },
                { "test_pattern", cfg.TestPattern },
                { "output_enabled", cfg.OutputEnabled },
                { "capture_ok", st.CaptureOk },
                { "capture_fail", st.CaptureFail },
                { "consecutive_fail", st.ConsecutiveFails },
                { "loop_exceptions", st.LoopExceptions },
                { "window_fps", winFps },
                { "achieved_fps", runSec > 0 ? st.Frames / runSec : 0.0 },
                { "mean_capture_ms", st.WindowFrames > 0 ? st.SumCapture / st.WindowFrames : st.LastMeanCaptureMs },
                { "last_status", st.LastStatus ?? "" },
                { "last_dims", st.LastDims ?? "" },
                { "backend_active", st.BackendActive ?? VideoPlaneCapture.BackendName },
                { "wled_ip", cfg.WledIp ?? "" },
                { "wled_port", (long)cfg.WledPort },
                { "wled_sent_ok", st.SendOk },
                { "wled_sent_fail", st.SendFail },
                { "zone_count", (long)cfg.ZoneCount },
                { "led_count", (long)cfg.LedCount },
                { "band_px", (long)cfg.BandPx },
                { "band_frac", cfg.BandFrac },
                { "map_offset", (long)cfg.MapOffset },
                { "map_reverse", cfg.MapReverse },
                { "api_port", (long)cfg.ApiPort },
                { "settings_path", RuntimeSettingsPath },
                { "config_source", ConfigFile.Source },
                { "signal", SignalDetect.Describe() + " p995=" + Math.Round(SignalDetect.LastP995, 3) + " switches=" + SignalDetect.Switches },
                { "adaptive", "enabled=" + cfg.AdaptiveGamma + " gammaEff=" + Math.Round(cfg.AdaptiveGamma ? _adaptGamma : cfg.Gamma, 3) },
                { "tone", "black=" + cfg.Black + " gamma=" + Math.Round(cfg.AdaptiveGamma ? _adaptGamma : cfg.Gamma, 3) + " gain=" + cfg.Gain },
            };

            if (layout != null)
            {
                w["zone_layout"] = layout.Describe();
                w["band_x"] = (long)layout.BandX;
                w["band_y"] = (long)layout.BandY;
                w["edges"] = new Dictionary<string, object>
                {
                    { "top", (long)layout.TopCount },
                    { "right", (long)layout.RightCount },
                    { "bottom", (long)layout.BottomCount },
                    { "left", (long)layout.LeftCount }
                };
            }
            else
            {
                w["zone_layout"] = "";
                w["band_x"] = 0L;
                w["band_y"] = 0L;
                w["edges"] = new Dictionary<string, object>
                {
                    { "top", (long)cfg.LedsTop },
                    { "right", (long)cfg.LedsRight },
                    { "bottom", (long)cfg.LedsBottom },
                    { "left", (long)cfg.LedsLeft }
                };
            }

            w["bars"] = new Dictionary<string, object>
            {
                { "enabled", cfg.Bars },
                { "row_test", cfg.BarRows },
                { "top", (long)st.BarTopNow },
                { "bottom", (long)st.BarBottomNow },
                { "left", (long)st.BarLeftNow },
                { "right", (long)st.BarRightNow },
                { "adopted", st.BarsAdopted }
            };

            var sample = new List<object>();
            if (preview != null && preview.Count > 0 && layout != null && layout.Zones.Length > 0)
            {
                int want = Math.Min(12, preview.Count);
                for (int i = 0; i < want; i++)
                {
                    int idx = (int)((long)i * preview.Count / want);
                    if (idx >= preview.Count) idx = preview.Count - 1;
                    Zone zn = layout.Zones[idx];
                    sample.Add(zn.Edge + "[" + zn.Slot + "]=" +
                               Colors.Hex(preview.R[idx], preview.G[idx], preview.B[idx]));
                }
            }
            w["zone_sample_hex"] = sample;
            w["zone_colors_hex"] = PackZoneHex(preview);
            w["output_note"] = !cfg.HasWled
                ? "IDLE: no wledIp configured"
                : cfg.OutputEnabled
                ? "sending DRGB to " + cfg.WledIp + ":" + cfg.WledPort
                : "outputEnabled is FALSE";
            return w;
        }

        static bool ReadHttpRequest(NetworkStream ns, out string method, out string path, out string body, out int errCode, out bool wantsHtml)
        {
            method = ""; path = "/"; body = ""; errCode = 400; wantsHtml = false;
            var ms = new MemoryStream();
            var buf = new byte[2048];
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int n = ns.Read(buf, 0, buf.Length);
                if (n <= 0) return false;
                ms.Write(buf, 0, n);
                if (ms.Length > 16384) return false;
                byte[] cur = ms.GetBuffer();
                int len = (int)ms.Length;
                for (int i = 0; i <= len - 4; i++)
                {
                    if (cur[i] == '\r' && cur[i + 1] == '\n' && cur[i + 2] == '\r' && cur[i + 3] == '\n')
                    {
                        headerEnd = i;
                        break;
                    }
                }
            }

            byte[] all = ms.GetBuffer();
            int totalRead = (int)ms.Length;
            string headText = Encoding.ASCII.GetString(all, 0, headerEnd);
            string[] lines = headText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return false;

            string[] reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2) return false;
            method = reqParts[0].Trim().ToUpperInvariant();
            path = reqParts[1].Trim();
            int q = path.IndexOf('?');
            if (q >= 0) path = path.Substring(0, q);

            int contentLen = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int col = lines[i].IndexOf(':');
                if (col <= 0) continue;
                string hk = lines[i].Substring(0, col).Trim();
                if (string.Equals(hk, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(lines[i].Substring(col + 1).Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out contentLen);
                }
                else if (string.Equals(hk, "Accept", StringComparison.OrdinalIgnoreCase))
                {
                    string hv = lines[i].Substring(col + 1);
                    if (hv.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0)
                        wantsHtml = true;
                }
            }

            if (contentLen < 0 || contentLen > HttpMaxBodyBytes) { errCode = 413; return false; }

            if (contentLen > 0)
            {
                int bodyStart = headerEnd + 4;
                int already = totalRead - bodyStart;
                var bodyBytes = new byte[contentLen];
                int copied = Math.Min(already, contentLen);
                if (copied > 0) Buffer.BlockCopy(all, bodyStart, bodyBytes, 0, copied);
                int off = copied;
                while (off < contentLen)
                {
                    int n = ns.Read(bodyBytes, off, contentLen - off);
                    if (n <= 0) return false;
                    off += n;
                }
                body = Encoding.UTF8.GetString(bodyBytes);
            }
            return true;
        }

        static void WriteHttpResponse(NetworkStream ns, int code, string reason, string jsonBody)
        {
            byte[] bodyBytes = string.IsNullOrEmpty(jsonBody) ? new byte[0] : Encoding.UTF8.GetBytes(jsonBody);
            WriteHttpBytes(ns, code, reason, "application/json; charset=utf-8", bodyBytes, null);
        }

        static void WriteHttpBytes(NetworkStream ns, int code, string reason, string contentType, byte[] bodyBytes, string extraHeaders)
        {
            int len = bodyBytes == null ? 0 : bodyBytes.Length;
            string head = "HTTP/1.1 " + code + " " + reason + "\r\n" +
                          "Content-Type: " + contentType + "\r\n" +
                          "Content-Length: " + len + "\r\n" +
                          "Access-Control-Allow-Origin: *\r\n" +
                          "Access-Control-Allow-Methods: GET, POST, PUT, PATCH, OPTIONS\r\n" +
                          "Access-Control-Allow-Headers: Content-Type\r\n" +
                          (extraHeaders ?? "") +
                          "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            ns.Write(headBytes, 0, headBytes.Length);
            if (len > 0) ns.Write(bodyBytes, 0, len);
            ns.Flush();
        }
    }
}
