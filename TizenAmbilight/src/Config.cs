using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Tizen.Applications;

namespace TizenAmbilight
{
    static partial class Ambilight
    {
        // ================================================================ config

        /// <summary>Every tunable the app reads, resolved once at startup by <see cref="ReadConfig"/>
        /// and then adjusted live by the control channel (<see cref="ApplyControl"/>).</summary>
        sealed class Config
        {
            public bool OutputEnabled;          // master switch for UDP output; gates every send
            public int ZoneCount;
            public ScreenEdges Edges;
            public double Alpha;
            // ---- output brightness shaping ----
            public double Gain;
            public double Gamma;
            public double Black;        // blacks at/below this go to zero (kills the "milky" haze)
            // ---- adaptive temporal + spatial smoothing ----
            public double AlphaCut;     // mean per-channel frame delta above which we react FAST
            public double AlphaFast;    // alpha used for those frames (scene cuts)
            public double Spatial;      // perimeter neighbour blend, 0 = off
            // ---- letterbox / pillarbox handling ----
            public bool Bars;           // master switch for black-bar detection
            public bool BarRows;        // also test ROWS (letterbox); see the ReadConfig note
            public int BarThresh;       // a row/column is bar if >=90% of it is below this
            public int BarHold;         // frames a new bar size must persist before being adopted
            // ---- ambience ----
            public double Punch;        // brief brightness/saturation overshoot on a cut, 0 = off
            public int PunchFrames;     // how many frames the punch decays over
            public double Floor;        // minimum zone level; 0 = true blacks
            // ---- stale content: a frozen picture must not hold the strip lit forever ----
            public double StaleMs;      // fade after the picture has not moved this long (0 = never)
            public double StaleLevel;   // dim factor to fade to (0.35 = 35%)
            // ---- colour handling ----
            public double Saturation;   // chroma expansion about neutral, applied before the matrix
            public bool Gamut;          // convert BT.2020 primaries -> BT.709 for the strip
            public int ZoneSample;      // pixel stride when averaging zones (1 = every pixel)
            public bool ZoneHexAll;     // report every zone in zone_sample_hex (audit tool)
            // ---- adaptive tone curve (see SceneGammaTarget) ----
            public bool AdaptiveGamma;          // drive gamma from the scene's brightness
            public double GammaMin, GammaMax;   // clamp range for the adapted gamma
            public double AdaptTauS;            // EMA time constant of the adaptation
            public int TargetFps;               // cap on the capture rate; 0 = uncapped
            public double WhiteR, WhiteG, WhiteB;   // per-channel white balance
            public double BandFrac;
            public int BandPx;          // fixed capture-plane border width in px (0 = use BandFrac)
            public int ApiPort;         // embedded HTTP REST API port (0 = disabled)
            // ---- endpoints. Empty = that feature is off; nothing is sent anywhere by default. ----
            public string WledIp;
            public int WledPort;
            public int WledTimeout;
            public string Endpoint;     // telemetry collector base URL
            public int StatsIntervalSec;
            public string PowerUrl;     // the TV's own local API (loopback)
            public string ControlUrl;   // live control channel; GET returns the token body
            // ---- legacy file backend request ----
            public int RequestWidth;
            public int RequestHeight;
            // "video_plane" : secvideo_api_capture_video_main -> the VIDEO plane, in memory (no file)
            // "file"        : the legacy dc_request_capture_to_file_sync PNG-file path
            // "ppi"         : the libvideoenhance ppi_ve_* hardware pixel sampler (forced; the plane also
            //                 falls back to it automatically on rc=-4)
            public string CaptureBackend;
            // ---- zone -> LED mapping (see WledOutput.BuildDrgbMapped) ----
            public int MapOffset;
            public bool MapReverse;
            public int LedCount;        // physical LEDs to drive; LEDs past ZoneCount are sent black
            public int RequestedLedCount;
            public bool EdgeTop = true, EdgeRight = true, EdgeBottom = true, EdgeLeft = true;
            public int LedsTop, LedsRight, LedsBottom, LedsLeft;
            public int RawLedsTop, RawLedsRight, RawLedsBottom, RawLedsLeft;
            public bool TestPattern;    // send the 4-edge colour test instead of the ambilight
            public int CompressType;    // always CaptureApi.CompressPng; kept so the report keeps compress_type

            public bool HasWled { get { return !string.IsNullOrEmpty(WledIp); } }
            public bool HasTelemetry { get { return !string.IsNullOrEmpty(Endpoint); } }
            public bool HasControl { get { return !string.IsNullOrEmpty(ControlUrl); } }

            public Dictionary<string, object> ToJson()
            {
                return new Dictionary<string, object>
                {
                    { "config_source", ConfigFile.Source },
                    { "output_enabled", OutputEnabled },
                    { "zone_count", (long)ZoneCount },
                    { "edge_top", (Edges & ScreenEdges.Top) != 0 },
                    { "edge_right", (Edges & ScreenEdges.Right) != 0 },
                    { "edge_bottom", (Edges & ScreenEdges.Bottom) != 0 },
                    { "edge_left", (Edges & ScreenEdges.Left) != 0 },
                    { "leds_top", (long)LedsTop },
                    { "leds_right", (long)LedsRight },
                    { "leds_bottom", (long)LedsBottom },
                    { "leds_left", (long)LedsLeft },
                    { "led_count", (long)LedCount },
                    { "smoothing_alpha", Alpha },
                    { "border_band_frac", BandFrac },
                    { "band_px", (long)BandPx },
                    { "api_port", (long)ApiPort },
                    { "wled_ip", WledIp },
                    { "wled_port", (long)WledPort },
                    { "wled_timeout_s", (long)WledTimeout },
                    { "probe_endpoint", Endpoint },
                    { "control_url", ControlUrl },
                    { "stats_interval_s", (long)StatsIntervalSec },
                    { "power_state_url", PowerUrl },
                    { "capture_backend", CaptureBackend },
                    { "request_width", (long)RequestWidth },
                    { "request_height", (long)RequestHeight },
                    { "compress_type", (long)CompressType },
                };
            }

            public Dictionary<string, object> ToSettingsJson(bool includeEphemeral)
            {
                var d = new Dictionary<string, object>
                {
                    { "wledIp", WledIp ?? "" },
                    { "wledPort", (long)WledPort },
                    { "wledTimeout", (long)WledTimeout },
                    { "outputEnabled", OutputEnabled },
                    { "ledCount", (long)RequestedLedCount },
                    { "ledsTop", (long)RawLedsTop },
                    { "ledsRight", (long)RawLedsRight },
                    { "ledsBottom", (long)RawLedsBottom },
                    { "ledsLeft", (long)RawLedsLeft },
                    { "edgeTop", EdgeTop },
                    { "edgeRight", EdgeRight },
                    { "edgeBottom", EdgeBottom },
                    { "edgeLeft", EdgeLeft },
                    { "mapOffset", (long)MapOffset },
                    { "mapReverse", MapReverse ? 1L : 0L },
                    { "bandPx", (long)BandPx },
                    { "bandFrac", BandFrac },
                    { "hdr", (long)SignalDetect.HdrMode },
                    { "range", (long)SignalDetect.RangeMode },
                    { "peak", VideoPlaneCapture.HdrPeakNits },
                    { "hdrLinear", VideoPlaneCapture.LinearHdrDecode },
                    { "gamut", Gamut },
                    { "gamma", Gamma },
                    { "adaptiveGamma", AdaptiveGamma ? 1L : 0L },
                    { "gammaMin", GammaMin },
                    { "gammaMax", GammaMax },
                    { "adaptTau", AdaptTauS },
                    { "saturation", Saturation },
                    { "gain", Gain },
                    { "black", Black },
                    { "floor", Floor },
                    { "chromaFadeLo", VideoPlaneCapture.ChromaFadeLo },
                    { "chromaFadeHi", VideoPlaneCapture.ChromaFadeHi },
                    { "alpha", Alpha },
                    { "alphaFast", AlphaFast },
                    { "alphaCut", AlphaCut },
                    { "spatial", Spatial },
                    { "punch", Punch },
                    { "punchFrames", (long)PunchFrames },
                    { "bars", Bars ? 1L : 0L },
                    { "barRows", BarRows ? 1L : 0L },
                    { "barThresh", (long)BarThresh },
                    { "barHold", (long)BarHold },
                    { "staleMs", StaleMs },
                    { "staleLevel", StaleLevel },
                    { "targetFps", (long)TargetFps },
                    { "zoneSample", (long)ZoneSample },
                    { "whiteR", WhiteR },
                    { "whiteG", WhiteG },
                    { "whiteB", WhiteB },
                    { "ppiZones", (long)PpiCapture.PzRequested },
                    { "ppiSettleMs", (long)PpiCapture.SleepOverrideMs },
                    { "captureBackend", CaptureBackend ?? VideoPlaneCapture.BackendName },
                    { "controlUrl", ControlUrl ?? "" },
                    { "probeEndpoint", Endpoint ?? "" },
                    { "statsIntervalSec", (long)StatsIntervalSec },
                    { "apiPort", (long)ApiPort },
                };
                if (includeEphemeral)
                {
                    d["testPattern"] = TestPattern;
                    d["paused"] = _capturePaused;
                }
                return d;
            }
        }

        // ---- setting lookup: Tizen Preference (if the app ever set one) > config.json > default ----

        static bool PrefBool(string key, bool dflt)
        {
            try
            {
                if (Preference.Contains(key))
                {
                    object v = Preference.Get<bool>(key);
                    return (v is bool) && (bool)v;
                }
            }
            catch { }
            double d;
            return ConfigFile.TryGetDouble(key, out d) ? d != 0 : dflt;
        }

        static int PrefInt(string key, int dflt)
        {
            try { if (Preference.Contains(key)) return Preference.Get<int>(key); }
            catch { }
            double d;
            if (ConfigFile.TryGetDouble(key, out d) && d >= int.MinValue && d <= int.MaxValue)
                return (int)Math.Round(d);
            return dflt;
        }

        static double PrefDouble(string key, double dflt)
        {
            try
            {
                if (Preference.Contains(key))
                {
                    object v = Preference.Get<double>(key);
                    if (v != null) return Convert.ToDouble(v);
                }
            }
            catch { }
            double d;
            return ConfigFile.TryGetDouble(key, out d) ? d : dflt;
        }

        static string PrefString(string key, string dflt)
        {
            try
            {
                if (Preference.Contains(key))
                {
                    string v = Preference.Get<string>(key);
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch { }
            string s;
            return ConfigFile.TryGetString(key, out s) ? s.Trim() : dflt;
        }

        static readonly object _cfgLock = new object();
        static int _configRevision;

        static string RuntimeSettingsPath { get { return System.IO.Path.Combine(StateDir, "settings.json"); } }

        /// <summary>Find and load bundled config.json plus persistent runtime settings.json.</summary>
        static void LoadConfigFile()
        {
            string resDir = ResDir();
            VideoPlaneCapture.StubDir = resDir;   // set here, before the capture backend initialises
            string bundled = System.IO.Path.Combine(resDir, "config.json");
            if (!System.IO.File.Exists(bundled)) bundled = System.IO.Path.Combine(BinResDir(), "config.json");
            ConfigFile.LoadLayered(bundled, RuntimeSettingsPath);
        }

        /// <summary>The TPK's res/ folder: the framework's answer, else the sibling of bin/.</summary>
        static string ResDir()
        {
            string resDir = null;
            try { resDir = Application.Current?.DirectoryInfo?.Resource; } catch { }
            return string.IsNullOrEmpty(resDir) ? BinResDir() : resDir;
        }

        static string BinResDir() { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? "", "..", "res"); }

        static void RecomputeGeometry(Config c)
        {
            int leds = c.RequestedLedCount;
            int zones = 0;
            if (leds <= 0) { c.LedCount = DefaultZoneCount; c.ZoneCount = DefaultZoneCount; }
            else
            {
                zones = leds;
                c.ZoneCount = Math.Max(4, Math.Min(WledOutput.MaxDrgbLeds, zones));
                c.LedCount = Math.Max(4, Math.Min(WledOutput.MaxDrgbLeds, leds));
            }

            c.Edges = ScreenEdges.None;
            if (c.EdgeTop) c.Edges |= ScreenEdges.Top;
            if (c.EdgeRight) c.Edges |= ScreenEdges.Right;
            if (c.EdgeBottom) c.Edges |= ScreenEdges.Bottom;
            if (c.EdgeLeft) c.Edges |= ScreenEdges.Left;

            int lt = c.EdgeTop ? Math.Max(0, c.RawLedsTop) : 0;
            int lr = c.EdgeRight ? Math.Max(0, c.RawLedsRight) : 0;
            int lb = c.EdgeBottom ? Math.Max(0, c.RawLedsBottom) : 0;
            int ll = c.EdgeLeft ? Math.Max(0, c.RawLedsLeft) : 0;
            int edgeSum = lt + lr + lb + ll;
            if (edgeSum > 0)
            {
                int[] ec = { lt, lr, lb, ll };
                while (edgeSum > WledOutput.MaxDrgbLeds)
                {
                    int big = 0;
                    for (int i = 1; i < 4; i++) if (ec[i] > ec[big]) big = i;
                    ec[big]--;
                    edgeSum--;
                }
                c.LedsTop = ec[0]; c.LedsRight = ec[1]; c.LedsBottom = ec[2]; c.LedsLeft = ec[3];
                c.Edges = ScreenEdges.None;
                if (c.LedsTop > 0) c.Edges |= ScreenEdges.Top;
                if (c.LedsRight > 0) c.Edges |= ScreenEdges.Right;
                if (c.LedsBottom > 0) c.Edges |= ScreenEdges.Bottom;
                if (c.LedsLeft > 0) c.Edges |= ScreenEdges.Left;
                c.ZoneCount = edgeSum;
                c.LedCount = Math.Max(edgeSum, Math.Min(WledOutput.MaxDrgbLeds, leds > 0 ? leds : edgeSum));
            }
            else
            {
                c.LedsTop = c.LedsRight = c.LedsBottom = c.LedsLeft = 0;
            }
            c.MapOffset = c.ZoneCount > 0 ? ((c.MapOffset % c.ZoneCount) + c.ZoneCount) % c.ZoneCount : 0;
        }

        static Config ReadConfig(Config target = null)
        {
            LoadConfigFile();
            var c = target ?? new Config();
            c.OutputEnabled = PrefBool("outputEnabled", true);

            c.RequestedLedCount = Math.Max(0, Math.Min(WledOutput.MaxDrgbLeds, PrefInt("ledCount", 0)));
            c.EdgeTop = PrefBool("edgeTop", true);
            c.EdgeRight = PrefBool("edgeRight", true);
            c.EdgeBottom = PrefBool("edgeBottom", true);
            c.EdgeLeft = PrefBool("edgeLeft", true);
            c.RawLedsTop = Math.Max(0, PrefInt("ledsTop", 0));
            c.RawLedsRight = Math.Max(0, PrefInt("ledsRight", 0));
            c.RawLedsBottom = Math.Max(0, PrefInt("ledsBottom", 0));
            c.RawLedsLeft = Math.Max(0, PrefInt("ledsLeft", 0));
            c.MapOffset = PrefInt("mapOffset", 0);
            RecomputeGeometry(c);
            int zonesPref = PrefInt("zoneCount", 0);
            if (c.LedsTop + c.LedsRight + c.LedsBottom + c.LedsLeft == 0 && zonesPref > 0)
            {
                c.ZoneCount = Math.Max(4, Math.Min(WledOutput.MaxDrgbLeds, zonesPref));
                if (c.RequestedLedCount <= 0) c.LedCount = c.ZoneCount;
                c.MapOffset = c.ZoneCount > 0 ? ((c.MapOffset % c.ZoneCount) + c.ZoneCount) % c.ZoneCount : 0;
            }

            c.Alpha = PrefDouble("alpha", 0.25);
            if (c.Alpha <= 0.0) c.Alpha = 1.0;
            if (c.Alpha > 1.0) c.Alpha = 1.0;
            c.Gain = PrefDouble("gain", 1.0);
            if (c.Gain < 0.1) c.Gain = 0.1;
            if (c.Gain > 8.0) c.Gain = 8.0;
            // Brightness belongs in GAMMA, not gain: gain multiplies the top of the range and clips it
            // (gain 1.25 flattened everything above a zone average of ~200 to 255), whereas gamma lifts
            // the mid-tones and cannot clip.
            // 1.5 because the plane is PRE-TONE-MAP and the TV brightens it substantially for display,
            // so a faithful mapping reads darker than the screen. Measured on a real film: 96% of its
            // pixels sat at PQ codes 16-31 (0.09-0.28 nits), where gamma 1.2 left the LEDs at 0.2%.
            // This is the manual curve; with adaptiveGamma on it is only the fallback.
            c.Gamma = PrefDouble("gamma", 1.5);
            if (c.Gamma < 1.0) c.Gamma = 1.0;
            if (c.Gamma > 4.0) c.Gamma = 4.0;
            // ADAPTIVE TONE CURVE. One static gamma cannot suit both a film sitting at 0.09-0.28 nits
            // and a bright game. The surround-gamma rule says a darker viewing condition wants a
            // HIGHER gamma; taking the scene itself as the "surround" gives a content-adaptive curve,
            // the same idea as HDR10+ / SMPTE ST 2094 dynamic metadata and madVR's dynamic target nits.
            c.ZoneHexAll = PrefInt("zoneHexAll", 0) != 0;
            c.AdaptiveGamma = PrefInt("adaptiveGamma", 1) != 0;
            c.GammaMin = Math.Max(0.5, Math.Min(3.0, PrefDouble("gammaMin", 1.15)));
            c.GammaMax = Math.Max(c.GammaMin, Math.Min(4.0, PrefDouble("gammaMax", 1.6)));
            // ~2 s: slow enough that the strip never visibly pumps between scenes, which is the failure
            // mode of any content-adaptive tone curve. Game engines use tau ~1.1 s for tonemapping.
            c.AdaptTauS = Math.Max(0.2, Math.Min(60.0, PrefDouble("adaptTau", 2.0)));
            // Black crush. MUST STAY BELOW `floor` when a floor is used: the floor is applied BEFORE
            // this tone map, so a black level above it maps the floored value to 0 and silently turns
            // the floor off. 12 because the content's black level is PQ code 16 (0.087 nits), which the
            // transfer maps to ~10: 12 keeps code 16 at exactly 0 while letting code 24 reach 17. At 20
            // it deleted most of a dark film (66% of its pixels sat at codes 16-23). Raise it only if
            // blacks look lifted; lower it only if a genuinely black frame glows.
            c.Black = PrefDouble("black", 12);
            if (c.Black < 0) c.Black = 0;
            if (c.Black > 200) c.Black = 200;
            c.AlphaCut = PrefDouble("alphaCut", 18);
            if (c.AlphaCut < 0) c.AlphaCut = 0;
            c.AlphaFast = PrefDouble("alphaFast", 0.75);
            if (c.AlphaFast < 0.02) c.AlphaFast = 0.02;
            if (c.AlphaFast > 1.0) c.AlphaFast = 1.0;
            if (c.AlphaFast < c.Alpha) c.AlphaFast = c.Alpha;
            // 0.50 because the blur is applied once per frame to an output copy. It used to be applied
            // in place to the EMA state, so it compounded frame over frame and a smaller number gave
            // a far wider halo than it suggested.
            c.Spatial = PrefDouble("spatial", 0.50);
            if (c.Spatial < 0) c.Spatial = 0;
            if (c.Spatial > 1.0) c.Spatial = 1.0;
            // Bar detection. Columns (pillarbox) detected real 4:3 content on hardware. Rows
            // (letterbox) default OFF: the video plane is scaled to fill the requested box, so on the
            // reference TV it carried no letterbox rows and the row test only produced false
            // positives (observed cropping 25% of the picture). `barRows=1` re-enables it for a
            // device whose plane does carry them.
            c.Bars = PrefInt("bars", 0) != 0;   // OFF: one switch covers rows+columns, rows false-trigger
            c.BarRows = PrefInt("barRows", 0) != 0;
            // 18, not 24. A genuine bar reads the PQ black level (16, measured); dark PICTURE reads
            // 21-26, so 24 cropped real picture whenever a scene went dark. The detector also
            // requires flatness, so this only has to clear the black level.
            c.BarThresh = PrefInt("barThresh", 18);
            if (c.BarThresh < 17) c.BarThresh = 17;   // bars read exactly 16 and the test is `< thr`,
                                                      // so anything <= 16 matches nothing at all
            if (c.BarThresh > 80) c.BarThresh = 80;
            c.BarHold = PrefInt("barHold", 8);
            if (c.BarHold < 1) c.BarHold = 1;
            if (c.BarHold > 90) c.BarHold = 90;
            c.Punch = PrefDouble("punch", 0.15);
            if (c.Punch < 0) c.Punch = 0;
            if (c.Punch > 1.0) c.Punch = 1.0;
            c.PunchFrames = PrefInt("punchFrames", 5);
            if (c.PunchFrames < 0) c.PunchFrames = 0;
            if (c.PunchFrames > 60) c.PunchFrames = 60;
            // Ambient floor, default 0 = true blacks. A floor and true blacks are mutually exclusive:
            // the floor lifts exactly the zones that should be off. Must exceed `black` to have any
            // effect (see the Black note above).
            c.Floor = PrefDouble("floor", 0);
            if (c.Floor < 0) c.Floor = 0;
            if (c.Floor > 255) c.Floor = 255;
            c.StaleMs = PrefDouble("staleMs", 6000);
            if (c.StaleMs < 0) c.StaleMs = 0;
            c.StaleLevel = PrefDouble("staleLevel", 0);   // approved: frozen picture fades to black
            if (c.StaleLevel < 0) c.StaleLevel = 0;
            if (c.StaleLevel > 1.0) c.StaleLevel = 1.0;
            // 1.0 = no chroma exaggeration. Scaling chroma preserves hue and cannot create colour in
            // a grey zone; it compensates for per-zone U/V averaging, which is a vector mean and pulls
            // mixed-hue content toward neutral (measured mean output saturation 0.17 at 1.0 vs 0.31 at
            // 1.8). Raise toward ~1.4 for a deliberately more vivid look; above ~1.5 the soft gamut
            // map starts pulling chroma back.
            c.Saturation = PrefDouble("saturation", 1.0);
            if (c.Saturation < 0.0) c.Saturation = 0.0;
            if (c.Saturation > 4.0) c.Saturation = 4.0;
            // The plane carries PQ-encoded HDR on the reference TV (luma ceiling 148 on two unrelated
            // contents = the PQ code for 203 nits); hdr=1 forces that, as before.
            // hdr: 0 = SDR, 1 = PQ (default), 2 = follow the TV (SignalDetect, AVOC first). Use 2 where
            // sources differ: the Jellyfin app delivers SDR as limited-range BT.709, the PC input PQ.
            // range: 0 = automatic (see SignalDetect.RangeMode), 1 = full, 2 = limited.
            // Any other non-zero value meant PQ before mode 2 existed, so it still does.
            int hdrPref = PrefInt("hdr", 1);
            SignalDetect.HdrMode = hdrPref == 0 ? 0 : hdrPref == 2 ? 2 : 1;
            if (SignalDetect.HdrMode == 2) AvocHdr.Start();   // opt-in: the default never touches avocd
            SignalDetect.RangeMode = Math.Max(0, Math.Min(2, PrefInt("range", 0)));
            // HDR reference white in nits: what maps to full scale. 203 is the BT.2408 diffuse white.
            VideoPlaneCapture.HdrPeakNits = Math.Max(100.0, Math.Min(4000.0, PrefDouble("peak", 203.0)));
            VideoPlaneCapture.LinearHdrDecode = PrefInt("hdrLinear", 1) != 0;
            VideoPlaneCapture.ChromaFadeLo = Math.Max(0.0, Math.Min(255.0, PrefDouble("chromaFadeLo", 18.0)));
            VideoPlaneCapture.ChromaFadeHi = Math.Max(0.0, Math.Min(255.0, PrefDouble("chromaFadeHi", 40.0)));
            c.Gamut = PrefInt("gamut", 1) != 0;
            c.ZoneSample = Math.Max(1, Math.Min(8, PrefInt("zoneSample", 3)));
            c.TargetFps = Math.Max(0, Math.Min(120, PrefInt("targetFps", 25)));
            c.WhiteR = Math.Max(0.1, Math.Min(4.0, PrefDouble("whiteR", 1.0)));
            c.WhiteG = Math.Max(0.1, Math.Min(4.0, PrefDouble("whiteG", 1.0)));
            c.WhiteB = Math.Max(0.1, Math.Min(4.0, PrefDouble("whiteB", 1.0)));
            c.BandFrac = PrefDouble("bandFrac", 0.08);
            if (c.BandFrac <= 0.0) c.BandFrac = 0.08;
            if (c.BandFrac > 0.5) c.BandFrac = 0.5;
            c.BandPx = Math.Max(0, Math.Min(300, PrefInt("bandPx", 0)));
            int ap = PrefInt("apiPort", 8765);
            c.ApiPort = (ap == 0) ? 0 : Math.Max(1024, Math.Min(65535, ap));

            // ---- endpoints: all empty by default, so a fresh install sends nothing anywhere ----
            c.WledIp = PrefString("wledIp", "");
            c.WledPort = PrefInt("wledPort", WledOutput.DefaultPort);
            if (c.WledPort < 1 || c.WledPort > 65535) c.WledPort = WledOutput.DefaultPort;
            c.WledTimeout = PrefInt("wledTimeout", WledOutput.DefaultTimeoutSeconds);
            if (c.WledTimeout < 1) c.WledTimeout = 1;
            if (c.WledTimeout > 255) c.WledTimeout = 255;
            c.Endpoint = PrefString("probeEndpoint", "").TrimEnd('/');
            c.StatsIntervalSec = PrefInt("statsIntervalSec", 5);
            if (c.StatsIntervalSec < 1) c.StatsIntervalSec = 1;
            c.PowerUrl = PrefString("powerStateUrl", PowerStateProbe.DefaultUrl);
            c.ControlUrl = PrefString("controlUrl", "");

            // ---- mapping: which LED shows zone 0, and which way the ring runs ----
            c.MapOffset = PrefInt("mapOffset", 0);
            c.MapOffset = c.ZoneCount > 0 ? ((c.MapOffset % c.ZoneCount) + c.ZoneCount) % c.ZoneCount : 0;
            c.MapReverse = PrefInt("mapReverse", 0) != 0;

            c.CaptureBackend = PrefString("captureBackend", VideoPlaneCapture.BackendName);
            if (c.CaptureBackend != VideoPlaneCapture.BackendName && c.CaptureBackend != "file" && c.CaptureBackend != PpiCapture.BackendName)
                c.CaptureBackend = VideoPlaneCapture.BackendName;
            // ppi_ve fallback tunables (only used while the plane is DRM-withheld, or with captureBackend "ppi").
            // pz: positions measured round the ring. More = finer picture, slower per-zone refresh.
            // ppiSettleMs: -1 = the settle time the TV reports (default); >=0 overrides it.
            PpiCapture.PzRequested = Math.Max(4, Math.Min(73, PrefInt("ppiZones", 24)));
            PpiCapture.SleepOverrideMs = Math.Max(-1, Math.Min(200, PrefInt("ppiSettleMs", -1)));
            c.RequestWidth = PrefInt("requestWidth", CaptureApi.RequestWidth);
            if (c.RequestWidth < 16) c.RequestWidth = 16;
            if (c.RequestWidth > 3840) c.RequestWidth = 3840;
            c.RequestHeight = PrefInt("requestHeight", CaptureApi.RequestHeight);
            if (c.RequestHeight < 16) c.RequestHeight = 16;
            if (c.RequestHeight > 2160) c.RequestHeight = 2160;
            // PNG is the only format the file backend decodes, so it is not a setting.
            c.CompressType = CaptureApi.CompressPng;
            return c;
        }

        static bool TryObjBool(object o, out bool val)
        {
            val = false;
            if (o is bool) { val = (bool)o; return true; }
            if (o is double)
            {
                double d = (double)o;
                if (double.IsNaN(d) || double.IsInfinity(d)) return false;
                val = d != 0.0; return true;
            }
            if (o is string)
            {
                string s = ((string)o).Trim().ToLowerInvariant();
                if (s == "true" || s == "1" || s == "yes" || s == "on") { val = true; return true; }
                if (s == "false" || s == "0" || s == "no" || s == "off") { val = false; return true; }
            }
            return false;
        }

        static bool TryObjDouble(object o, out double val)
        {
            val = 0;
            if (o is double) val = (double)o;
            else if (o is bool) val = (bool)o ? 1.0 : 0.0;
            else if (o is string)
            {
                if (!double.TryParse(((string)o).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                    return false;
            }
            else return false;
            return !double.IsNaN(val) && !double.IsInfinity(val);
        }

        static bool TryObjInt(object o, out int val)
        {
            val = 0;
            double d;
            if (!TryObjDouble(o, out d) || d < int.MinValue || d > int.MaxValue) return false;
            val = (int)Math.Round(d);
            return true;
        }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }
        static int ClampInt(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        static void SaveRuntimeSettingsLocked(Config cfg)
        {
            string dir = StateDir;
            System.IO.Directory.CreateDirectory(dir);
            string path = RuntimeSettingsPath;
            string tmp = path + ".tmp";
            System.IO.File.WriteAllText(tmp, Json.ToJson(cfg.ToSettingsJson(false)) + "\n", System.Text.Encoding.UTF8);
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            System.IO.File.Move(tmp, path);
        }

        static List<string> ApplySettingsPatch(Config cfg, Dictionary<string, object> patch, bool persist)
        {
            var applied = new List<string>();
            bool geomChanged = false;
            bool needBlackout = false;
            string prevIp = null;
            int prevPort = 21324, prevLeds = 0;

            lock (_cfgLock)
            {
                bool prevOut = cfg.OutputEnabled;
                prevIp = cfg.WledIp;
                prevPort = cfg.WledPort;
                prevLeds = cfg.LedCount;

                foreach (var kv in patch)
                {
                    string k = kv.Key;
                    object v = kv.Value;
                    bool bv; int iv; double dv;
                    switch (k)
                    {
                        case "wledIp":
                            if (v is string) { cfg.WledIp = ((string)v).Trim(); applied.Add(k); }
                            break;
                        case "wledPort":
                            if (TryObjInt(v, out iv)) { cfg.WledPort = ClampInt(iv, 1, 65535); applied.Add(k); }
                            break;
                        case "wledTimeout":
                            if (TryObjInt(v, out iv)) { cfg.WledTimeout = ClampInt(iv, 1, 255); applied.Add(k); }
                            break;
                        case "outputEnabled":
                            if (TryObjBool(v, out bv)) { cfg.OutputEnabled = bv; applied.Add(k); }
                            break;
                        case "ledCount":
                            if (TryObjInt(v, out iv)) { cfg.RequestedLedCount = ClampInt(iv, 0, WledOutput.MaxDrgbLeds); geomChanged = true; applied.Add(k); }
                            break;
                        case "ledsTop":
                            if (TryObjInt(v, out iv)) { cfg.RawLedsTop = Math.Max(0, iv); geomChanged = true; applied.Add(k); }
                            break;
                        case "ledsRight":
                            if (TryObjInt(v, out iv)) { cfg.RawLedsRight = Math.Max(0, iv); geomChanged = true; applied.Add(k); }
                            break;
                        case "ledsBottom":
                            if (TryObjInt(v, out iv)) { cfg.RawLedsBottom = Math.Max(0, iv); geomChanged = true; applied.Add(k); }
                            break;
                        case "ledsLeft":
                            if (TryObjInt(v, out iv)) { cfg.RawLedsLeft = Math.Max(0, iv); geomChanged = true; applied.Add(k); }
                            break;
                        case "edgeTop":
                            if (TryObjBool(v, out bv)) { cfg.EdgeTop = bv; geomChanged = true; applied.Add(k); }
                            break;
                        case "edgeRight":
                            if (TryObjBool(v, out bv)) { cfg.EdgeRight = bv; geomChanged = true; applied.Add(k); }
                            break;
                        case "edgeBottom":
                            if (TryObjBool(v, out bv)) { cfg.EdgeBottom = bv; geomChanged = true; applied.Add(k); }
                            break;
                        case "edgeLeft":
                            if (TryObjBool(v, out bv)) { cfg.EdgeLeft = bv; geomChanged = true; applied.Add(k); }
                            break;
                        case "mapOffset":
                            if (TryObjInt(v, out iv)) { cfg.MapOffset = iv; geomChanged = true; applied.Add(k); }
                            break;
                        case "mapReverse":
                            if (TryObjBool(v, out bv)) { cfg.MapReverse = bv; applied.Add(k); }
                            break;
                        case "bandPx":
                            if (TryObjInt(v, out iv)) { cfg.BandPx = ClampInt(iv, 0, 300); geomChanged = true; applied.Add(k); }
                            break;
                        case "bandFrac":
                            if (TryObjDouble(v, out dv) && dv > 0.0) { cfg.BandFrac = Clamp(dv, 0.01, 0.5); geomChanged = true; applied.Add(k); }
                            break;
                        case "hdr":
                            if (TryObjInt(v, out iv))
                            {
                                SignalDetect.HdrMode = iv == 0 ? 0 : iv == 2 ? 2 : 1;
                                if (SignalDetect.HdrMode == 2) AvocHdr.Start();
                                applied.Add(k);
                            }
                            break;
                        case "range":
                            if (TryObjInt(v, out iv)) { SignalDetect.RangeMode = ClampInt(iv, 0, 2); applied.Add(k); }
                            break;
                        case "peak":
                            if (TryObjDouble(v, out dv)) { VideoPlaneCapture.HdrPeakNits = Clamp(dv, 100.0, 4000.0); applied.Add(k); }
                            break;
                        case "hdrLinear":
                            if (TryObjBool(v, out bv)) { VideoPlaneCapture.LinearHdrDecode = bv; applied.Add(k); }
                            break;
                        case "gamut":
                            if (TryObjBool(v, out bv)) { cfg.Gamut = bv; applied.Add(k); }
                            break;
                        case "gamma":
                            if (TryObjDouble(v, out dv)) { cfg.Gamma = Clamp(dv, 1.0, 4.0); applied.Add(k); }
                            break;
                        case "adaptiveGamma":
                            if (TryObjBool(v, out bv)) { cfg.AdaptiveGamma = bv; applied.Add(k); }
                            break;
                        case "gammaMin":
                            if (TryObjDouble(v, out dv)) { cfg.GammaMin = Clamp(dv, 0.5, 3.0); if (cfg.GammaMax < cfg.GammaMin) cfg.GammaMax = cfg.GammaMin; applied.Add(k); }
                            break;
                        case "gammaMax":
                            if (TryObjDouble(v, out dv)) { cfg.GammaMax = Clamp(dv, cfg.GammaMin, 4.0); applied.Add(k); }
                            break;
                        case "adaptTau":
                            if (TryObjDouble(v, out dv)) { cfg.AdaptTauS = Clamp(dv, 0.2, 60.0); applied.Add(k); }
                            break;
                        case "saturation":
                            if (TryObjDouble(v, out dv)) { cfg.Saturation = Clamp(dv, 0.0, 4.0); applied.Add(k); }
                            break;
                        case "gain":
                            if (TryObjDouble(v, out dv)) { cfg.Gain = Clamp(dv, 0.1, 8.0); applied.Add(k); }
                            break;
                        case "black":
                            if (TryObjDouble(v, out dv)) { cfg.Black = Clamp(dv, 0.0, 200.0); applied.Add(k); }
                            break;
                        case "floor":
                            if (TryObjDouble(v, out dv)) { cfg.Floor = Clamp(dv, 0.0, 255.0); applied.Add(k); }
                            break;
                        case "chromaFadeLo":
                            if (TryObjDouble(v, out dv)) { VideoPlaneCapture.ChromaFadeLo = Clamp(dv, 0.0, 255.0); applied.Add(k); }
                            break;
                        case "chromaFadeHi":
                            if (TryObjDouble(v, out dv)) { VideoPlaneCapture.ChromaFadeHi = Clamp(dv, 0.0, 255.0); applied.Add(k); }
                            break;
                        case "alpha":
                            if (TryObjDouble(v, out dv)) { cfg.Alpha = Clamp(dv, 0.02, 1.0); if (cfg.AlphaFast < cfg.Alpha) cfg.AlphaFast = cfg.Alpha; applied.Add(k); }
                            break;
                        case "alphaFast":
                            if (TryObjDouble(v, out dv)) { cfg.AlphaFast = Clamp(dv, cfg.Alpha, 1.0); applied.Add(k); }
                            break;
                        case "alphaCut":
                            if (TryObjDouble(v, out dv)) { cfg.AlphaCut = Clamp(dv, 0.0, 200.0); applied.Add(k); }
                            break;
                        case "spatial":
                            if (TryObjDouble(v, out dv)) { cfg.Spatial = Clamp(dv, 0.0, 1.0); applied.Add(k); }
                            break;
                        case "punch":
                            if (TryObjDouble(v, out dv)) { cfg.Punch = Clamp(dv, 0.0, 1.0); applied.Add(k); }
                            break;
                        case "punchFrames":
                            if (TryObjInt(v, out iv)) { cfg.PunchFrames = ClampInt(iv, 0, 60); applied.Add(k); }
                            break;
                        case "bars":
                            if (TryObjBool(v, out bv)) { cfg.Bars = bv; applied.Add(k); }
                            break;
                        case "barRows":
                            if (TryObjBool(v, out bv)) { cfg.BarRows = bv; applied.Add(k); }
                            break;
                        case "barThresh":
                            if (TryObjInt(v, out iv)) { cfg.BarThresh = ClampInt(iv, 17, 80); applied.Add(k); }
                            break;
                        case "barHold":
                            if (TryObjInt(v, out iv)) { cfg.BarHold = ClampInt(iv, 1, 90); applied.Add(k); }
                            break;
                        case "staleMs":
                            if (TryObjDouble(v, out dv)) { cfg.StaleMs = Math.Max(0.0, dv); applied.Add(k); }
                            break;
                        case "staleLevel":
                            if (TryObjDouble(v, out dv)) { cfg.StaleLevel = Clamp(dv, 0.0, 1.0); applied.Add(k); }
                            break;
                        case "targetFps":
                            if (TryObjInt(v, out iv)) { cfg.TargetFps = ClampInt(iv, 0, 120); applied.Add(k); }
                            break;
                        case "zoneSample":
                            if (TryObjInt(v, out iv)) { cfg.ZoneSample = ClampInt(iv, 1, 8); applied.Add(k); }
                            break;
                        case "whiteR":
                            if (TryObjDouble(v, out dv)) { cfg.WhiteR = Clamp(dv, 0.1, 4.0); applied.Add(k); }
                            break;
                        case "whiteG":
                            if (TryObjDouble(v, out dv)) { cfg.WhiteG = Clamp(dv, 0.1, 4.0); applied.Add(k); }
                            break;
                        case "whiteB":
                            if (TryObjDouble(v, out dv)) { cfg.WhiteB = Clamp(dv, 0.1, 4.0); applied.Add(k); }
                            break;
                        case "ppiZones":
                            if (TryObjInt(v, out iv)) { PpiCapture.PzRequested = ClampInt(iv, 4, 73); applied.Add(k); }
                            break;
                        case "ppiSettleMs":
                            if (TryObjInt(v, out iv)) { PpiCapture.SleepOverrideMs = ClampInt(iv, -1, 200); applied.Add(k); }
                            break;
                        case "captureBackend":
                            if (v is string)
                            {
                                string bs = ((string)v).Trim();
                                if (bs == VideoPlaneCapture.BackendName || bs == "file" || bs == PpiCapture.BackendName)
                                { cfg.CaptureBackend = bs; applied.Add(k); }
                            }
                            break;
                        case "controlUrl":
                            if (v is string) { cfg.ControlUrl = ((string)v).Trim(); applied.Add(k); }
                            break;
                        case "probeEndpoint":
                            if (v is string) { cfg.Endpoint = ((string)v).Trim().TrimEnd('/'); applied.Add(k); }
                            break;
                        case "statsIntervalSec":
                            if (TryObjInt(v, out iv)) { cfg.StatsIntervalSec = Math.Max(1, iv); applied.Add(k); }
                            break;
                        case "apiPort":
                            if (TryObjInt(v, out iv)) { cfg.ApiPort = (iv == 0) ? 0 : ClampInt(iv, 1024, 65535); applied.Add(k); }
                            break;
                        case "testPattern":
                            if (TryObjBool(v, out bv)) { cfg.TestPattern = bv; applied.Add(k); }
                            break;
                        case "paused":
                            if (TryObjBool(v, out bv)) { _capturePaused = bv; _pausedByApi = bv; if (!bv) _pauseLogged = false; applied.Add(k); }
                            break;
                    }
                }

                if (geomChanged)
                {
                    RecomputeGeometry(cfg);
                    Interlocked.Increment(ref _configRevision);
                }

                if (prevOut && !string.IsNullOrEmpty(prevIp) && (!cfg.OutputEnabled || cfg.WledIp != prevIp))
                    needBlackout = true;

                if (persist) SaveRuntimeSettingsLocked(cfg);
            }

            if (needBlackout) WledOutput.SendBlackout(prevIp, prevPort, prevLeds);
            L("settings updated (" + string.Join(",", applied.ToArray()) + ")");
            return applied;
        }

        static void ResetRuntimeSettings(Config cfg)
        {
            string prevIp; int prevPort, prevLeds; bool prevOut;
            lock (_cfgLock)
            {
                prevOut = cfg.OutputEnabled;
                prevIp = cfg.WledIp;
                prevPort = cfg.WledPort;
                prevLeds = cfg.LedCount;
                if (System.IO.File.Exists(RuntimeSettingsPath)) System.IO.File.Delete(RuntimeSettingsPath);
                ReadConfig(cfg);
                cfg.TestPattern = false;
                _capturePaused = false;
                _pausedByApi = false;
                _pauseLogged = false;
                Interlocked.Increment(ref _configRevision);
            }
            if (prevOut && !string.IsNullOrEmpty(prevIp) && (!cfg.OutputEnabled || cfg.WledIp != prevIp))
                WledOutput.SendBlackout(prevIp, prevPort, prevLeds);
            L("runtime settings reset to bundled defaults");
        }

        /// <summary>Zones (and LEDs) when neither ledCount nor zoneCount is configured.</summary>
        const int DefaultZoneCount = 73;
    }
}
