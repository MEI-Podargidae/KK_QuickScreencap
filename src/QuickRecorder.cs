// KK_QuickScreencap —— 轻量化多比例视频 / GIF 录制模块（v1.3.0）
// 编译目标：C# 5（/langversion:5），兼容 KK (Unity 5.6 / Mono 2.0) 与 KKS (Unity 2019.4)
// 核心特性：
//   1. 与当前取景比例实时联动，独立短边分辨率（360p/480p/720p/1080p/同截图）。
//   2. 零散帧落盘：Raw RGB24 通过内存有界队列流式管道直推 FFmpeg stdin；无 FFmpeg 时内置纯 C# GIF89a 引擎兜底。
//   3. 录制前实时硬件画像（显存 / 内存 / CPU / 磁盘剩余 / 像素吞吐 / 预估体积）并给出“量力而行”建议与一键优化。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace MeiJiang.KKQuickScreencap
{
    internal sealed class QuickAudioCaptureTap : MonoBehaviour
    {
        private readonly object _lock = new object();
        private volatile bool _recording;
        private FileStream _fs;
        private int _sampleRate = 48000;
        private int _channels;
        private long _dataBytes;
        private byte[] _pcmBuf;

        public void Begin(string wavPath, int sampleRate)
        {
            lock (_lock)
            {
                StopLocked();
                _sampleRate = sampleRate > 8000 ? sampleRate : 48000;
                _channels = 0;
                _dataBytes = 0;
                _fs = new FileStream(wavPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);
                byte[] placeholder = new byte[44];
                _fs.Write(placeholder, 0, 44);
                _recording = true;
            }
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            if (!_recording || data == null || data.Length == 0) return;

            lock (_lock)
            {
                if (!_recording || _fs == null) return;
                if (_channels <= 0)
                    _channels = channels > 0 ? channels : 2;

                int samples = data.Length;
                int need = samples * 2;
                if (_pcmBuf == null || _pcmBuf.Length < need)
                    _pcmBuf = new byte[need];

                int bi = 0;
                for (int i = 0; i < samples; i++)
                {
                    float s = data[i];
                    if (s > 1f) s = 1f;
                    else if (s < -1f) s = -1f;
                    int val = (int)(s >= 0f ? (s * 32767f + 0.5f) : (s * 32768f - 0.5f));
                    if (val > 32767) val = 32767;
                    else if (val < -32768) val = -32768;
                    _pcmBuf[bi++] = (byte)(val & 0xFF);
                    _pcmBuf[bi++] = (byte)((val >> 8) & 0xFF);
                }

                _fs.Write(_pcmBuf, 0, need);
                _dataBytes += need;
            }
        }

        public bool StopAndFinalize()
        {
            _recording = false;
            lock (_lock)
            {
                return StopLocked();
            }
        }

        private bool StopLocked()
        {
            _recording = false;
            if (_fs == null) return false;

            bool hasData = (_dataBytes > 0 && _channels > 0);
            try
            {
                if (_dataBytes > 0x7FFFFFC0L)
                    _dataBytes = 0x7FFFFFC0L;

                int ch = _channels > 0 ? _channels : 2;
                int sr = _sampleRate > 8000 ? _sampleRate : 48000;
                uint dataLen = (uint)_dataBytes;
                uint riffLen = 36u + dataLen;
                uint byteRate = (uint)(sr * ch * 2);
                ushort blockAlign = (ushort)(ch * 2);

                byte[] hdr = new byte[44];
                hdr[0] = (byte)'R'; hdr[1] = (byte)'I'; hdr[2] = (byte)'F'; hdr[3] = (byte)'F';
                WriteLe32(hdr, 4, riffLen);
                hdr[8] = (byte)'W'; hdr[9] = (byte)'A'; hdr[10] = (byte)'V'; hdr[11] = (byte)'E';
                hdr[12] = (byte)'f'; hdr[13] = (byte)'m'; hdr[14] = (byte)'t'; hdr[15] = (byte)' ';
                WriteLe32(hdr, 16, 16u);
                WriteLe16(hdr, 20, 1);
                WriteLe16(hdr, 22, (ushort)ch);
                WriteLe32(hdr, 24, (uint)sr);
                WriteLe32(hdr, 28, byteRate);
                WriteLe16(hdr, 32, blockAlign);
                WriteLe16(hdr, 34, 16);
                hdr[36] = (byte)'d'; hdr[37] = (byte)'a'; hdr[38] = (byte)'t'; hdr[39] = (byte)'a';
                WriteLe32(hdr, 40, dataLen);

                _fs.Flush();
                _fs.Seek(0, SeekOrigin.Begin);
                _fs.Write(hdr, 0, 44);
                _fs.Flush();
            }
            catch
            {
                hasData = false;
            }
            finally
            {
                try { _fs.Close(); } catch { }
                _fs = null;
            }
            return hasData;
        }

        private static void WriteLe16(byte[] b, int offset, ushort v)
        {
            b[offset] = (byte)(v & 0xFF);
            b[offset + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static void WriteLe32(byte[] b, int offset, uint v)
        {
            b[offset] = (byte)(v & 0xFF);
            b[offset + 1] = (byte)((v >> 8) & 0xFF);
            b[offset + 2] = (byte)((v >> 16) & 0xFF);
            b[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        private void OnDestroy()
        {
            StopAndFinalize();
        }
    }

    public partial class QuickScreencapPlugin
    {
        private const int RecIdle = 0;
        private const int RecRecording = 1;
        private const int RecFinalizing = 2;

        // ── 录制配置项 ──────────────────────────────────────────
        private ConfigEntry<KeyboardShortcut> _hotkeyRecord;
        private ConfigEntry<int> _workMode; // 0=拍照截图, 1=录制视频/GIF, 2=简易后期
        private ConfigEntry<int> _recFormat; // 0=MP4, 1=GIF, 2=WebM
        private ConfigEntry<int> _recShortSideVideo; // 360, 480, 720, 1080, 0=同截图
        private ConfigEntry<int> _recShortSideGif;   // 360, 480, 720, 1080, 0=同截图
        private ConfigEntry<int> _recFpsVideo;       // 15, 24, 30, 60
        private ConfigEntry<int> _recFpsGif;         // 10, 12, 15, 20, 24
        private ConfigEntry<int> _recQuality;        // 0=轻量, 1=均衡, 2=高清
        private ConfigEntry<int> _recSyncMode;       // 0=逐帧丝滑(Time.captureFramerate), 1=实时不减速
        private ConfigEntry<int> _recMaxDurationSec; // 0=不限, 5, 10, 15, 30
        private ConfigEntry<bool> _recUseHardwareEnc;
        private ConfigEntry<bool> _recSyncTimeline;
        private ConfigEntry<bool> _recRecordAudio;
        private ConfigEntry<string> _ffmpegCustomPath;

        // ── FFmpeg / NVENC / Timeline 探测状态 ──────────────────
        private string _ffmpegPath = "";
        private string _ffmpegSourceTag = "";
        private bool _recorderEnvInitialized;
        private bool _isNvidiaGpu;
        private volatile bool _nvencProbed;
        private volatile bool _nvencSupported;
        private volatile bool _nvencProbeRunning;

        private bool _timelineResolved;
        private bool _timelineAvailable;
        private object _timelineInstance;
        private PropertyInfo _tlPropIsPlaying;
        private PropertyInfo _tlPropPlaybackTime;
        private PropertyInfo _tlPropDuration;
        private MethodInfo _tlMethodPlay;
        private MethodInfo _tlMethodStop;
        private MethodInfo _tlMethodSeek;

        private float _cachedFreeDiskGB = -1f;
        private string _cachedFreeDiskDir = "";
        private float _nextDiskCheckRealtime = -10f;

        // ── 录制运行时状态 ──────────────────────────────────────
        private volatile int _recStateInt = RecIdle;
        private volatile bool _recStopRequested;
        private volatile bool _recWriterFailed;
        private volatile bool _recFinishedReady;
        private volatile bool _recFinishedSuccess;

        private RenderTexture _recRt;
        private Texture2D _recTex;

        private readonly object _recQueueLock = new object();
        private readonly Queue<byte[]> _recFrameQueue = new Queue<byte[]>();
        private AutoResetEvent _recQueueSignal;

        private int _recActiveW;
        private int _recActiveH;
        private int _recActiveFps;
        private int _recActiveFormat;
        private int _recActiveQuality;
        private int _recActiveSyncMode;
        private bool _recActiveUseNvenc;
        private bool _recActiveUseFfmpeg;
        private bool _recActiveTimelineSync;
        private bool _recActiveRecordAudio;
        private volatile bool _recAudioCapturedOk;
        private QuickAudioCaptureTap _recAudioTap;
        private int _recAudioSampleRate = 48000;
        private bool _recAudioStarted;
        private float _recFirstFrameRealtime;
        private PostFxParams _recActivePostFx;
        private int _recMaxQueueFrames = 10;
        private string _recActiveOutPath = "";
        private string _recTempVideoPath = "";
        private string _recTempAudioPath = "";

        private int _recPrevCaptureFramerate;
        private bool _recCaptureFramerateApplied;
        private float _recStartRealtime;
        private float _recNextFrameRealtime;
        private volatile int _recCapturedFrames;
        private volatile int _recEncodedFrames;
        private volatile int _recDroppedFrames;
        private float _recLastTimelineTime = -1f;

        private Process _recProcess;
        private readonly object _recProcessLock = new object();
        private int _recActiveLang;
        private readonly object _recStderrLock = new object();
        private readonly List<string> _recStderrTail = new List<string>();
        private Thread _recWriterThread;
        private Thread _recStderrThread;

        private int _cachedVramMB;
        private int _cachedSysRamMB;
        private int _cachedCpuCores;
        private bool _hasCachedRecEst;
        private RecResourceEstimate _cachedRecEst;
        private float _cachedRecEstExpireRealtime;
        private string _cachedRecEstKey = "";

        private string _recFinishedMessage = "";
        private string _recFinishedPath = "";
        private long _recFinishedBytes;
        private int _recFinishedFrames;
        private int _recFinishedDropped;
        private float _recFinishedDurationSec;

        private Rect _recFloatingPillRect;

        private struct RecResourceEstimate
        {
            public int RecW;
            public int RecH;
            public int Fps;
            public int Level; // 0=绿(轻载流畅), 1=黄(适中), 2=橙(偏高), 3=红(过载/阻断)
            public bool HardBlocked;
            public float ExtraVramMB;
            public float QueueRamMB;
            public float TotalRamMB;
            public float RawMBps;
            public float EstSizePer10sMB;
            public float FreeDiskGB;
            public int MaxQueueFrames;
            public int VramMB;
            public int SysRamMB;
            public int CpuCores;
            public bool UsingFfmpeg;
            public bool UsingNvenc;
            public string BadgeText;
            public string SummaryLine;
            public string AdviceText;
        }

        private void InitRecorder()
        {
            _hotkeyRecord = Config.Bind<KeyboardShortcut>("热键", "开始/停止录制",
                new KeyboardShortcut(KeyCode.F12, KeyCode.LeftControl, KeyCode.LeftAlt),
                "一键开始或停止视频/GIF 录制（避开 F11 / F12 / Ctrl+F12 / Ctrl+E）");
            _workMode = Config.Bind<int>("界面", "工作模式", 0,
                new ConfigDescription("0=拍照截图, 1=录制视频/GIF, 2=简易后期", new AcceptableValueRange<int>(0, 2)));

            _recFormat = Config.Bind<int>("录制", "输出格式", 0,
                new ConfigDescription("0=MP4 (H.264), 1=GIF 动图, 2=WebM (VP9)", new AcceptableValueRange<int>(0, 2)));
            _recShortSideVideo = Config.Bind<int>("录制", "视频基准短边", 720,
                new ConfigDescription("MP4/WebM 录制短边像素（0=跟随拍照目标像素）", new AcceptableValueRange<int>(0, 2160)));
            _recShortSideGif = Config.Bind<int>("录制", "GIF基准短边", 480,
                new ConfigDescription("GIF 录制短边像素（0=跟随拍照目标像素）", new AcceptableValueRange<int>(0, 2160)));
            _recFpsVideo = Config.Bind<int>("录制", "视频帧率", 30,
                new ConfigDescription("MP4/WebM 录制帧率", new AcceptableValueRange<int>(10, 60)));
            _recFpsGif = Config.Bind<int>("录制", "GIF帧率", 15,
                new ConfigDescription("GIF 录制帧率", new AcceptableValueRange<int>(5, 30)));
            _recQuality = Config.Bind<int>("录制", "画质档位", 1,
                new ConfigDescription("0=轻量流畅, 1=均衡推荐, 2=高清高质", new AcceptableValueRange<int>(0, 2)));
            _recSyncMode = Config.Bind<int>("录制", "录制同步模式", 0,
                new ConfigDescription("0=逐帧丝滑(Time.captureFramerate，不丢帧), 1=实时不减速", new AcceptableValueRange<int>(0, 1)));
            _recMaxDurationSec = Config.Bind<int>("录制", "时长上限秒", 0,
                new ConfigDescription("自动停止录制秒数（0=不限时长，手动停止）", new AcceptableValueRange<int>(0, 600)));
            _recUseHardwareEnc = Config.Bind<bool>("录制", "优先NVIDIA硬编", true,
                "检测到可用 h264_nvenc 且 FFmpeg 支持时优先使用显卡硬件编码 MP4");
            _recSyncTimeline = Config.Bind<bool>("录制", "随Timeline起止", false,
                "检测到 Timeline 插件时，开始录制自动从 0 秒播放并在播放完一轮后自动结束");
            _recRecordAudio = Config.Bind<bool>("录制", "录制游戏声音", false,
                "仅对 MP4 / WebM 生效；需配合实时不减速模式捕获游戏内声音（不录桌面其它程序声音）");
            _ffmpegCustomPath = Config.Bind<string>("录制", "自定义FFmpeg路径", "",
                "留空则自动探测 VideoExport / 插件目录 / 系统 PATH 中的 ffmpeg");
        }

        private void EnsureRecorderEnvInitialized(bool allowNvencProbe)
        {
            if (!_recorderEnvInitialized)
            {
                _recorderEnvInitialized = true;
                string gpu = SystemInfo.graphicsDeviceName ?? "";
                _isNvidiaGpu = gpu.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
                _cachedVramMB = SystemInfo.graphicsMemorySize > 0 ? SystemInfo.graphicsMemorySize : 4096;
                _cachedSysRamMB = SystemInfo.systemMemorySize > 0 ? SystemInfo.systemMemorySize : 8192;
                _cachedCpuCores = Math.Max(1, SystemInfo.processorCount);
                DiscoverFfmpegPathOnly();
            }

            if (_isStudioProcess && !_timelineAvailable && Time.frameCount > 30)
                ResolveTimeline();

            if (allowNvencProbe)
            {
                if (!string.IsNullOrEmpty(_ffmpegPath) && _isNvidiaGpu && !_nvencProbed && !_nvencProbeRunning)
                {
                    _nvencProbeRunning = true;
                    string exeCopy = _ffmpegPath;
                    Thread t = new Thread(delegate() { ProbeNvencWorker(exeCopy); });
                    t.IsBackground = true;
                    t.Start();
                }
                else if ((string.IsNullOrEmpty(_ffmpegPath) || !_isNvidiaGpu) && !_nvencProbed)
                {
                    _nvencProbed = true;
                    _nvencSupported = false;
                }
            }
        }

        private void DiscoverFfmpegPathOnly()
        {
            _ffmpegPath = "";
            _ffmpegSourceTag = "";

            string custom = _ffmpegCustomPath != null ? (_ffmpegCustomPath.Value ?? "").Trim().Trim('"') : "";
            if (!string.IsNullOrEmpty(custom) && File.Exists(custom))
            {
                _ffmpegPath = custom;
                _ffmpegSourceTag = "Custom";
            }

            if (string.IsNullOrEmpty(_ffmpegPath))
            {
                string[] candidates = new string[]
                {
                    Path.Combine(Paths.PluginPath, Path.Combine("VideoExport", Path.Combine("ffmpeg", "ffmpeg-64.exe"))),
                    Path.Combine(Paths.PluginPath, Path.Combine("KK_QuickScreencap", "ffmpeg.exe")),
                    Path.Combine(Paths.PluginPath, "ffmpeg.exe"),
                    Path.Combine(Paths.PluginPath, Path.Combine("VideoExport", Path.Combine("ffmpeg", "ffmpeg.exe"))),
                    Path.Combine(Paths.GameRootPath, "ffmpeg.exe")
                };
                string[] tags = new string[]
                {
                    "VideoExport 64-bit",
                    "Plugin",
                    "Plugins",
                    "VideoExport 32-bit",
                    "GameRoot"
                };
                for (int i = 0; i < candidates.Length; i++)
                {
                    try
                    {
                        if (File.Exists(candidates[i]))
                        {
                            _ffmpegPath = candidates[i];
                            _ffmpegSourceTag = tags[i];
                            break;
                        }
                    }
                    catch { }
                }
            }

            if (string.IsNullOrEmpty(_ffmpegPath))
            {
                try
                {
                    string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                    string[] dirs = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        string d = dirs[i].Trim().Trim('"');
                        if (string.IsNullOrEmpty(d)) continue;
                        string full = Path.Combine(d, "ffmpeg.exe");
                        if (File.Exists(full))
                        {
                            _ffmpegPath = full;
                            _ffmpegSourceTag = "System PATH";
                            break;
                        }
                    }
                }
                catch { }
            }
        }

        private void ProbeNvencWorker(string ffmpegExe)
        {
            bool ok = false;
            Process p = null;
            Thread errDrain = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = ffmpegExe;
                psi.Arguments = "-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:d=0.05 -c:v h264_nvenc -preset fast -rc vbr -cq 22 -b:v 0 -pix_fmt yuv420p -f mp4 -movflags +frag_keyframe+empty_moov NUL";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = false;

                p = Process.Start(psi);
                if (p != null)
                {
                    Process cap = p;
                    errDrain = new Thread(delegate()
                    {
                        try { cap.StandardError.ReadToEnd(); } catch { }
                    });
                    errDrain.IsBackground = true;
                    errDrain.Start();

                    if (p.WaitForExit(3500))
                    {
                        ok = (p.ExitCode == 0);
                    }
                    else
                    {
                        try { p.Kill(); } catch { }
                    }
                    try { errDrain.Join(300); } catch { }
                }
            }
            catch
            {
                ok = false;
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
                _nvencSupported = ok;
                _nvencProbed = true;
                _nvencProbeRunning = false;
            }
        }

        private void ResolveTimeline()
        {
            if (_timelineResolved) return;
            _timelineResolved = true;
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                Type tlType = null;
                for (int i = 0; i < asms.Length; i++)
                {
                    tlType = asms[i].GetType("Timeline.Timeline", false);
                    if (tlType != null) break;
                }
                if (tlType == null) return;

                _tlPropIsPlaying = tlType.GetProperty("isPlaying", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
                _tlPropPlaybackTime = tlType.GetProperty("playbackTime", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
                _tlPropDuration = tlType.GetProperty("duration", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
                _tlMethodPlay = tlType.GetMethod("Play", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _tlMethodStop = tlType.GetMethod("Stop", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _tlMethodSeek = tlType.GetMethod("Seek", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, null, new Type[] { typeof(float) }, null);

                bool needInstance = (_tlPropPlaybackTime != null && !_tlPropPlaybackTime.GetGetMethod(true).IsStatic);
                if (needInstance)
                {
                    UnityEngine.Object found = UnityEngine.Object.FindObjectOfType(tlType);
                    if (found == null) return;
                    _timelineInstance = found;
                }

                _timelineAvailable = (_tlPropIsPlaying != null && _tlPropPlaybackTime != null &&
                                      _tlPropDuration != null && _tlMethodPlay != null && _tlMethodSeek != null);
            }
            catch
            {
                _timelineAvailable = false;
            }
        }

        private bool TryReadTimelineState(out bool isPlaying, out float playbackTime, out float duration)
        {
            isPlaying = false;
            playbackTime = 0f;
            duration = 0f;
            if (!_timelineAvailable) return false;
            try
            {
                object inst = _timelineInstance;
                isPlaying = (bool)_tlPropIsPlaying.GetValue(inst, null);
                playbackTime = Convert.ToSingle(_tlPropPlaybackTime.GetValue(inst, null), CultureInfo.InvariantCulture);
                duration = Convert.ToSingle(_tlPropDuration.GetValue(inst, null), CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void GetRecordingDimensions(out int recW, out int recH)
        {
            int fmt = _recFormat != null ? Mathf.Clamp(_recFormat.Value, 0, 2) : 0;
            int shortSide = (fmt == 1)
                ? (_recShortSideGif != null ? _recShortSideGif.Value : 480)
                : (_recShortSideVideo != null ? _recShortSideVideo.Value : 720);

            int tw = _targetWidth != null ? _targetWidth.Value : 1920;
            int th = _targetHeight != null ? _targetHeight.Value : 1080;

            if (shortSide <= 0)
            {
                recW = Mathf.Clamp(tw, 64, 4096) & ~1;
                recH = Mathf.Clamp(th, 64, 4096) & ~1;
                if (recW < 64) recW = 64;
                if (recH < 64) recH = 64;
                return;
            }

            float ratio = (float)tw / Mathf.Max(1, th);
            int w, h;
            if (ratio >= 1f)
            {
                h = shortSide;
                w = Mathf.RoundToInt(shortSide * ratio);
            }
            else
            {
                w = shortSide;
                h = Mathf.RoundToInt(shortSide / Mathf.Max(0.1f, ratio));
            }
            recW = Mathf.Clamp(MakeEven(w), 64, 4096);
            recH = Mathf.Clamp(MakeEven(h), 64, 4096);
        }

        private int GetActiveRecordingFps()
        {
            int fmt = _recFormat != null ? Mathf.Clamp(_recFormat.Value, 0, 2) : 0;
            return fmt == 1
                ? Mathf.Clamp(_recFpsGif.Value, 5, 30)
                : Mathf.Clamp(_recFpsVideo.Value, 10, 60);
        }

        private float GetFreeDiskGBCached(string dir)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextDiskCheckRealtime && _cachedFreeDiskDir == dir && _cachedFreeDiskGB >= 0f)
                return _cachedFreeDiskGB;

            _nextDiskCheckRealtime = now + 5.0f;
            _cachedFreeDiskDir = dir;
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (!string.IsNullOrEmpty(root))
                {
                    DriveInfo di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        _cachedFreeDiskGB = (float)(di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0));
                        return _cachedFreeDiskGB;
                    }
                }
            }
            catch { }
            _cachedFreeDiskGB = -1f;
            return -1f;
        }

        private RecResourceEstimate GetCachedResourceEstimate()
        {
            int fmt = _recFormat != null ? Mathf.Clamp(_recFormat.Value, 0, 2) : 0;
            int qual = _recQuality != null ? Mathf.Clamp(_recQuality.Value, 0, 2) : 1;
            int recW, recH;
            GetRecordingDimensions(out recW, out recH);
            int fps = GetActiveRecordingFps();
            bool useHw = _recUseHardwareEnc != null && _recUseHardwareEnc.Value;
            bool recAud = _recRecordAudio != null && _recRecordAudio.Value;
            bool fxOn = HasActivePostFx();
            string customDir = _customSaveDir != null ? (_customSaveDir.Value ?? "") : "";
            string key = string.Format(CultureInfo.InvariantCulture,
                "{0}|{1}|{2}x{3}@{4}|{5}|{6}|{7}|{8}|{9}|{10}|{11}",
                fmt, qual, recW, recH, fps, _ffmpegPath, _nvencSupported, useHw, recAud, fxOn, Lang, customDir);

            float now = Time.realtimeSinceStartup;
            if (_hasCachedRecEst && key == _cachedRecEstKey && now < _cachedRecEstExpireRealtime)
                return _cachedRecEst;

            _cachedRecEst = ComputeResourceEstimate();
            _cachedRecEstKey = key;
            _cachedRecEstExpireRealtime = now + 2.0f;
            _hasCachedRecEst = true;
            return _cachedRecEst;
        }

        private RecResourceEstimate ComputeResourceEstimate()
        {
            RecResourceEstimate est = new RecResourceEstimate();
            int fmt = Mathf.Clamp(_recFormat.Value, 0, 2);
            int qual = Mathf.Clamp(_recQuality.Value, 0, 2);
            int recW, recH;
            GetRecordingDimensions(out recW, out recH);
            int fps = GetActiveRecordingFps();

            est.RecW = recW;
            est.RecH = recH;
            est.Fps = fps;
            est.VramMB = _cachedVramMB > 0 ? _cachedVramMB : (SystemInfo.graphicsMemorySize > 0 ? SystemInfo.graphicsMemorySize : 4096);
            est.SysRamMB = _cachedSysRamMB > 0 ? _cachedSysRamMB : (SystemInfo.systemMemorySize > 0 ? SystemInfo.systemMemorySize : 8192);
            est.CpuCores = _cachedCpuCores > 0 ? _cachedCpuCores : Math.Max(1, SystemInfo.processorCount);
            est.UsingFfmpeg = !string.IsNullOrEmpty(_ffmpegPath);
            est.UsingNvenc = (fmt == 0 && est.UsingFfmpeg && _recUseHardwareEnc.Value && _nvencSupported && recW >= 256 && recH >= 256);

            string saveDir = ResolveSaveDir();
            est.FreeDiskGB = GetFreeDiskGBCached(saveDir);

            long px = (long)recW * recH;
            double frameBytes = px * 3.0;
            est.RawMBps = (float)((frameBytes * fps) / (1024.0 * 1024.0));
            est.ExtraVramMB = (float)((px * 28.0) / (1024.0 * 1024.0));

            double ramBudgetMB = est.SysRamMB >= 24000 ? 200.0 : (est.SysRamMB >= 12000 ? 140.0 : 90.0);
            est.MaxQueueFrames = Mathf.Clamp((int)((ramBudgetMB * 1024.0 * 1024.0) / Math.Max(1.0, frameBytes)), 4, 20);
            est.QueueRamMB = (float)((est.MaxQueueFrames * frameBytes) / (1024.0 * 1024.0));

            float encoderRamMB = (fmt == 1 && !est.UsingFfmpeg) ? 16f : (fmt == 2 ? 180f : 90f);
            est.TotalRamMB = est.QueueRamMB + encoderRamMB;

            double bpp;
            if (fmt == 1)
                bpp = qual == 0 ? 0.45 : (qual == 1 ? 0.70 : 0.95);
            else if (fmt == 2)
                bpp = (qual == 0 ? 0.055 : (qual == 1 ? 0.12 : 0.24)) * 0.75;
            else
                bpp = qual == 0 ? 0.055 : (qual == 1 ? 0.12 : 0.24);

            est.EstSizePer10sMB = (float)((px * (double)fps * bpp * 10.0) / (8.0 * 1024.0 * 1024.0));

            bool noFfmpegForVideo = (fmt != 1 && !est.UsingFfmpeg);
            bool tooBigPx = px > 12000000L;
            bool gifTooLargePx = (fmt == 1 && px > 2600000L);
            bool diskDanger = (est.FreeDiskGB >= 0f && est.FreeDiskGB < 0.15f);

            est.HardBlocked = noFfmpegForVideo || tooBigPx || gifTooLargePx || diskDanger;

            bool fxOn = HasActivePostFx();

            if (est.HardBlocked || est.RawMBps > 650f || (fmt == 1 && est.EstSizePer10sMB > 45f) || (est.VramMB < 3500 && px >= 2000000L))
                est.Level = 3;
            else if (est.RawMBps > 240f || (fmt == 1 && (px > 1000000L || fps > 20 || est.EstSizePer10sMB > 18f)) ||
                     (fmt == 2 && px >= 1800000L && fps >= 30) || (est.VramMB < 5000 && px >= 2000000L) ||
                     (est.CpuCores <= 4 && !est.UsingNvenc && est.RawMBps > 120f) ||
                     (est.FreeDiskGB >= 0f && est.FreeDiskGB < 0.8f))
                est.Level = 2;
            else if (est.RawMBps > 100f || (fmt == 1 && (px > 500000L || fps > 15)) || px >= 2000000L)
                est.Level = 1;
            else
                est.Level = 0;

            if (fxOn && !est.HardBlocked && ((px >= 900000L && fps >= 24) || px >= 1800000L))
                est.Level = Math.Min(3, est.Level + 1);

            if (est.Level == 0)
                est.BadgeText = Tr("轻载流畅", "Smooth", "快適");
            else if (est.Level == 1)
                est.BadgeText = Tr("负载适中", "Moderate", "標準負荷");
            else if (est.Level == 2)
                est.BadgeText = Tr("负载偏高", "Heavy", "高負荷");
            else
                est.BadgeText = est.HardBlocked ? Tr("已阻断", "Blocked", "制限中") : Tr("过载预警", "Overload", "過負荷");

            string vramTotalStr = string.Format(CultureInfo.InvariantCulture, "{0:F0}GB", est.VramMB / 1024f);
            bool audOn = (fmt != 1 && est.UsingFfmpeg && _recRecordAudio != null && _recRecordAudio.Value);
            string audSumTag = audOn ? Tr(" ｜ +声音", " | +Audio", " | +音声") : "";
            string fxSumTag = (fxOn ? Tr(" ｜ +后期滤镜", " | +Post-FX", " | +簡易補正") : "") + audSumTag;
            string diskStr = (est.FreeDiskGB >= 0f
                ? string.Format(CultureInfo.InvariantCulture, " ｜ 盘余 {0:F1}GB", est.FreeDiskGB)
                : "") + fxSumTag;
            string diskStrEn = (est.FreeDiskGB >= 0f
                ? string.Format(CultureInfo.InvariantCulture, " | Disk {0:F1}GB", est.FreeDiskGB)
                : "") + fxSumTag;
            string diskStrJp = (est.FreeDiskGB >= 0f
                ? string.Format(CultureInfo.InvariantCulture, " | 空き {0:F1}GB", est.FreeDiskGB)
                : "") + fxSumTag;

            est.SummaryLine = string.Format(CultureInfo.InvariantCulture,
                Tr("显存 +{0:F0}MB/{1} ｜ 缓冲 ~{2:F0}MB ｜ 预计 ~{3:F1}MB/10s ｜ {4:F0}MB/s{5}",
                   "VRAM +{0:F0}MB/{1} | RAM ~{2:F0}MB | ~{3:F1}MB/10s | {4:F0}MB/s{5}",
                   "VRAM +{0:F0}MB/{1} | メモリ ~{2:F0}MB | ~{3:F1}MB/10秒 | {4:F0}MB/s{5}"),
                est.ExtraVramMB, vramTotalStr, est.TotalRamMB, est.EstSizePer10sMB, est.RawMBps,
                Lang == 1 ? diskStrEn : (Lang == 2 ? diskStrJp : diskStr));

            if (noFfmpegForVideo)
            {
                est.AdviceText = Tr(
                    "未检测到 ffmpeg.exe：MP4/WebM 需 ffmpeg；可先切 GIF 用内置引擎直录，或将 ffmpeg.exe 放入插件目录。",
                    "ffmpeg.exe not found: MP4/WebM needs ffmpeg. Switch to GIF (built-in) or put ffmpeg.exe in plugins.",
                    "ffmpeg.exe が見つかりません。GIFなら内蔵エンジンで録画可能、MP4/WebMはffmpegを導入してください。");
            }
            else if (tooBigPx)
            {
                est.AdviceText = Tr(
                    "录制像素已超 4K 上限，极易爆显存与内存，请调低短边档位（推荐 720p 或 1080p）。",
                    "Recording resolution exceeds 4K limit. Lower tier to 720p or 1080p.",
                    "録画解像度が4K上限を超えています。720pまたは1080pへ下げてください。");
            }
            else if (gifTooLargePx)
            {
                est.AdviceText = Tr(
                    "GIF 超过 1080p 体积与耗时都会暴涨，请降到 480p / 720p，或改用 MP4（清晰且体积小十倍）。",
                    "GIF above 1080p is huge and slow. Lower to 480p/720p or use MP4 instead.",
                    "1080p超のGIFは極めて重くなります。480p/720pへ下げるかMP4をご利用ください。");
            }
            else if (diskDanger)
            {
                est.AdviceText = Tr(
                    "目标磁盘剩余空间不足 150 MB，请先清理空间或更换保存目录后再录。",
                    "Free disk space below 150 MB. Free space or change output folder.",
                    "保存先ドライブの空き容量が150MB未満です。空き容量を確保してください。");
            }
            else if (est.Level == 3)
            {
                est.AdviceText = fxOn
                    ? Tr("硬件余量紧张（含后期逐帧计算），建议关掉后期或点「一键优化」降低分辨率/帧率。",
                         "Budget exceeded (incl. Post-FX). Disable Post-FX or click Auto-Tune.",
                         "負荷過大（簡易補正含む）。補正オフまたは「最適化」を推奨します。")
                    : Tr("硬件余量紧张，当前组合极可能掉帧或长时间合成，建议点右侧「一键优化」量力而行。",
                         "Hardware budget exceeded; high stall risk. Click Auto-Tune for smooth capture.",
                         "負荷が過大です。右の「最適化」で負荷を下げることを強く推奨します。");
            }
            else if (est.Level == 2)
            {
                if (fxOn)
                {
                    est.AdviceText = Tr(
                        "已开启简易后期（后台逐帧计算），若导出偏慢可关掉部分特效或点「一键优化」。",
                        "Post-FX active per frame; disable FX or click Auto-Tune for faster export.",
                        "簡易補正が毎フレーム動作中。遅い場合は補正オフや「最適化」をご利用ください。");
                }
                else
                {
                    est.AdviceText = (fmt == 1)
                        ? Tr("GIF 体积/编码压力偏高，建议 480p·15fps（长片段更推荐 MP4）。",
                             "GIF load/size is high; 480p 15fps or MP4 is recommended.",
                             "GIFの負荷・容量が高めです。480p/15fpsまたはMP4を推奨します。")
                        : Tr("高分辨率高帧率负载较高，若感卡顿可点「一键优化」降到轻量稳态。",
                             "High throughput load; click Auto-Tune if Studio feels sluggish.",
                             "負荷が高めです。重い場合は「最適化」をご検討ください。");
                }
            }
            else if (est.Level == 1)
            {
                est.AdviceText = est.UsingNvenc
                    ? Tr("已启用 NVIDIA 硬编，逐帧模式可稳出成片，注意控制录制时长。",
                         "NVIDIA NVENC active; Fixed-FPS yields smooth output.",
                         "NVIDIA NVENC有効。コマ落ちなしで安定録画できます。")
                    : Tr("当前参数可用；若需更小体积或更快导出，可调低一档画质或帧率。",
                         "Load is reasonable; lower quality or FPS for faster export.",
                         "標準的な負荷です。さらに軽くしたい場合は画質やFPSを調整してください。");
            }
            else
            {
                est.AdviceText = est.UsingNvenc
                    ? Tr("配置充裕（NVENC 硬编就绪），可放心流畅录制。",
                         "Plenty of headroom (NVENC ready). Smooth recording expected.",
                         "余裕のある設定です（NVENC対応）。快適に録画できます。")
                    : Tr("轻量稳态配置，显存与 CPU 余量充足，可放心录制。",
                         "Lightweight preset with plenty of VRAM/CPU headroom.",
                         "軽量で安定した設定です。快適に録画できます。");
            }

            return est;
        }

        private void AutoTuneSafeRecording()
        {
            int fmt = Mathf.Clamp(_recFormat.Value, 0, 2);
            int vram = SystemInfo.graphicsMemorySize > 0 ? SystemInfo.graphicsMemorySize : 4096;
            int cores = Math.Max(1, SystemInfo.processorCount);

            if (fmt == 1)
            {
                _recShortSideGif.Value = 480;
                _recFpsGif.Value = 15;
                _recQuality.Value = 1;
                _recSyncMode.Value = 0;
            }
            else
            {
                if (fmt == 2 && cores <= 4)
                    _recFormat.Value = 0; // 低核数 CPU 下 VP9 较吃力，优推 MP4
                _recShortSideVideo.Value = vram < 4000 ? 480 : 720;
                _recFpsVideo.Value = (cores <= 4 && !_nvencSupported) ? 24 : 30;
                _recQuality.Value = 1;
                _recSyncMode.Value = 0;
            }
            _statusText = Tr("已按当前硬件自动优化录制参数。", "Auto-tuned recording settings for your hardware.", "ハードウェアに合わせて録画設定を最適化しました。");
        }

        private void UpdateRecorder()
        {
            if (_hotkeyRecord != null && _hotkeyRecord.Value.IsDown())
            {
                if (_recStateInt == RecIdle)
                {
                    if (_capturing)
                    {
                        _statusText = Tr("正在单帧截图，请稍候后再录。", "Wait for snapshot to finish.", "撮影完了後に録画を開始してください。");
                    }
                    else
                    {
                        StartRecording();
                    }
                }
                else if (_recStateInt == RecRecording)
                {
                    StopRecording();
                }
            }

            if (_recStateInt == RecRecording && _recSyncMode.Value == 0 && _recCapturedFrames > 0)
            {
                // 逐帧模式下防止其它插件改写 Time.captureFramerate
                if (_recActiveFps > 0 && Time.captureFramerate != _recActiveFps)
                    Time.captureFramerate = _recActiveFps;
            }

            if (_recFinishedReady)
            {
                _recFinishedReady = false;
                CompleteRecorderOnMainThread();
            }
        }

        private void CompleteRecorderOnMainThread()
        {
            RestoreCaptureFramerateIfNeeded();
            ReleaseRecorderGpuResources();

            string path = _recFinishedPath;
            bool ok = _recFinishedSuccess;
            string msg = _recFinishedMessage;
            long bytes = _recFinishedBytes;
            int frames = _recFinishedFrames;
            int dropped = _recFinishedDropped;
            float dur = _recFinishedDurationSec;

            _recStateInt = RecIdle;
            _previewDirty = true;

            if (ok && !string.IsNullOrEmpty(path) && File.Exists(path))
            {
                _lastSavedPath = path;
                double kb = bytes / 1024.0;
                string sizeStr = kb >= 1024.0
                    ? string.Format(CultureInfo.InvariantCulture, "{0:F2} MB", kb / 1024.0)
                    : string.Format(CultureInfo.InvariantCulture, "{0:F0} KB", kb);
                string dropNote = dropped > 0
                    ? string.Format(Tr("（实时丢帧 {0}）", " ({0} dropped)", "（ドロップ {0}）"), dropped)
                    : "";

                _statusText = string.Format(CultureInfo.InvariantCulture,
                    Tr("录制完成：{0}（{1} 帧 · {2:F1}s · {3}{4}）",
                       "Saved: {0} ({1}f · {2:F1}s · {3}{4})",
                       "録画完了：{0}（{1}f · {2:F1}秒 · {3}{4}）"),
                    Path.GetFileName(path), frames, dur, sizeStr, dropNote);

                Logger.LogInfo(string.Format(CultureInfo.InvariantCulture,
                    "[QuickScreencap] REC {0}x{1}@{2}fps -> {3} ({4} frames, {5}, {6:F1}s, dropped={7})",
                    _recActiveW, _recActiveH, _recActiveFps, path, frames, sizeStr, dur, dropped));
                WriteDebugLog("REC", "Done -> " + path + " (" + sizeStr + ", " + frames + " frames)");

                ShowToast(
                    Tr("录制已保存", "Recording Saved", "録画を保存しました"),
                    Path.GetFileName(path) + "  (" + _recActiveW + "×" + _recActiveH + ", " + sizeStr + ")",
                    4.5f);
            }
            else
            {
                _statusText = Tr("录制失败：", "Record failed: ", "録画失敗：") + msg;
                Logger.LogError("[QuickScreencap] 录制失败：" + msg);
                WriteDebugLog("REC", "Failed: " + msg);
            }
        }

        private string BuildRecordOutputPath(int w, int h, int fps, int fmt)
        {
            string dir = ResolveSaveDir();
            Directory.CreateDirectory(dir);

            string ext = fmt == 1 ? "gif" : (fmt == 2 ? "webm" : "mp4");
            string prefix = fmt == 1 ? "QuickGif" : "QuickRec";
            string stamp = DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture);
            string baseName = string.Format(CultureInfo.InvariantCulture, "{0}_{1}x{2}_{3}fps_{4}", prefix, w, h, fps, stamp);
            string path = Path.Combine(dir, baseName + "." + ext);
            int idx = 1;
            while (File.Exists(path) && idx < 100)
            {
                path = Path.Combine(dir, string.Format(CultureInfo.InvariantCulture, "{0}_{1}.{2}", baseName, idx, ext));
                idx++;
            }
            return path;
        }

        private AudioListener FindActiveAudioListener()
        {
            Camera cam = GetMainCameraCached();
            if (cam != null)
            {
                AudioListener al = cam.GetComponent<AudioListener>();
                if (al != null && al.enabled && al.gameObject.activeInHierarchy)
                    return al;
            }
            UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(typeof(AudioListener));
            if (all != null)
            {
                for (int i = 0; i < all.Length; i++)
                {
                    AudioListener al = all[i] as AudioListener;
                    if (al != null && al.enabled && al.gameObject.activeInHierarchy)
                        return al;
                }
            }
            return null;
        }

        private void FinalizeAudioTapOnMainThread()
        {
            QuickAudioCaptureTap tap = _recAudioTap;
            _recAudioTap = null;
            if (tap != null)
            {
                bool ok = false;
                try { ok = tap.StopAndFinalize(); } catch { ok = false; }
                _recAudioCapturedOk = ok;
                try { Destroy(tap); } catch { }
            }
        }

        private void StartRecording()
        {
            if (_recStateInt != RecIdle || _capturing) return;
            EnsureRecorderEnvInitialized(true);

            if (GetMainCameraCached() == null)
            {
                _statusText = Tr("未找到主摄像机，无法录制。", "Main camera not found.", "メインカメラが見つかりません。");
                return;
            }

            RecResourceEstimate est = ComputeResourceEstimate();
            if (est.HardBlocked)
            {
                _statusText = est.AdviceText;
                ShowToast(Tr("当前配置无法录制", "Cannot Start Recording", "録画を開始できません"), est.AdviceText, 4.5f);
                return;
            }

            int fmt = Mathf.Clamp(_recFormat.Value, 0, 2);
            int qual = Mathf.Clamp(_recQuality.Value, 0, 2);
            int syncMode = Mathf.Clamp(_recSyncMode.Value, 0, 1);

            bool wantAudio = (fmt != 1 && est.UsingFfmpeg && _recRecordAudio != null && _recRecordAudio.Value);
            if (wantAudio && syncMode == 0)
                syncMode = 1; // 音画同步必须采用真实墙钟实时步进

            AudioListener activeListener = wantAudio ? FindActiveAudioListener() : null;
            if (wantAudio && activeListener == null)
            {
                wantAudio = false;
                WriteDebugLog("REC", "AudioListener not found; falling back to silent video.");
            }

            string outPath = BuildRecordOutputPath(est.RecW, est.RecH, est.Fps, fmt);
            string dir = Path.GetDirectoryName(outPath);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string tmpVid = "";
            string tmpAud = "";
            if (fmt == 1 && est.UsingFfmpeg)
            {
                tmpVid = Path.Combine(dir, "_tmp_qsc_" + stamp + ".mp4");
            }
            else if (wantAudio)
            {
                tmpVid = Path.Combine(dir, "_tmp_qsc_vid_" + stamp + (fmt == 2 ? ".webm" : ".mp4"));
                tmpAud = Path.Combine(dir, "_tmp_qsc_aud_" + stamp + ".wav");
            }

            try
            {
                FinalizeAudioTapOnMainThread();
                ReleaseRecorderGpuResources();

                _recRt = new RenderTexture(est.RecW, est.RecH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                _recRt.name = "KK_QuickScreencap_RecRT";
                _recRt.hideFlags = HideFlags.HideAndDontSave;
                _recRt.Create();

                _recTex = new Texture2D(est.RecW, est.RecH, TextureFormat.RGB24, false, true);
                _recTex.name = "KK_QuickScreencap_RecTex";
                _recTex.hideFlags = HideFlags.HideAndDontSave;
                _recTex.filterMode = FilterMode.Bilinear;
                _recTex.wrapMode = TextureWrapMode.Clamp;

                lock (_recQueueLock)
                {
                    _recFrameQueue.Clear();
                }
                if (_recQueueSignal == null) _recQueueSignal = new AutoResetEvent(false);
                _recQueueSignal.Reset();

                lock (_recStderrLock)
                {
                    _recStderrTail.Clear();
                }

                _recActiveW = est.RecW;
                _recActiveH = est.RecH;
                _recActiveFps = est.Fps;
                _recActiveFormat = fmt;
                _recActiveQuality = qual;
                _recActiveSyncMode = syncMode;
                _recActiveUseFfmpeg = est.UsingFfmpeg;
                _recActiveUseNvenc = est.UsingNvenc;
                _recMaxQueueFrames = est.MaxQueueFrames;
                _recActiveOutPath = outPath;
                _recTempVideoPath = tmpVid;
                _recTempAudioPath = tmpAud;
                _recActiveRecordAudio = wantAudio;
                _recAudioCapturedOk = false;
                _recAudioStarted = false;
                _recAudioSampleRate = AudioSettings.outputSampleRate > 8000 ? AudioSettings.outputSampleRate : 48000;
                _recActivePostFx = CapturePostFxParams();
                _recActiveLang = Lang;

                if (wantAudio)
                {
                    _recAudioTap = activeListener.gameObject.AddComponent<QuickAudioCaptureTap>();
                    _recAudioTap.hideFlags = HideFlags.HideAndDontSave;
                }

                _recStopRequested = false;
                _recWriterFailed = false;
                _recFinishedReady = false;
                _recFinishedSuccess = false;
                _recFinishedMessage = "";
                _recFinishedPath = outPath;
                _recFinishedBytes = 0;

                _recCapturedFrames = 0;
                _recEncodedFrames = 0;
                _recDroppedFrames = 0;
                _recStartRealtime = Time.realtimeSinceStartup;
                _recNextFrameRealtime = _recStartRealtime;
                _recFirstFrameRealtime = _recStartRealtime;
                _recLastTimelineTime = -1f;

                if (est.UsingFfmpeg)
                {
                    string targetPipeFile = !string.IsNullOrEmpty(tmpVid) ? tmpVid : outPath;
                    string args = BuildFfmpegPipeArgs(est.RecW, est.RecH, est.Fps, fmt, qual, est.UsingNvenc, targetPipeFile);

                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = _ffmpegPath;
                    psi.Arguments = args;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardInput = true;
                    psi.RedirectStandardError = true;
                    psi.RedirectStandardOutput = false;

                    _recProcess = Process.Start(psi);
                    if (_recProcess == null)
                        throw new InvalidOperationException("Failed to start FFmpeg process.");

                    Process capProc = _recProcess;
                    _recStderrThread = new Thread(delegate() { DrainStderrWorker(capProc); });
                    _recStderrThread.IsBackground = true;
                    _recStderrThread.Start();

                    WriteDebugLog("REC", string.Format(CultureInfo.InvariantCulture,
                        "Start FFmpeg: {0}x{1}@{2}fps fmt={3} nvenc={4} args={5}",
                        est.RecW, est.RecH, est.Fps, fmt, est.UsingNvenc, args));
                }
                else
                {
                    WriteDebugLog("REC", string.Format(CultureInfo.InvariantCulture,
                        "Start Built-in GIF89a: {0}x{1}@{2}fps -> {3}",
                        est.RecW, est.RecH, est.Fps, outPath));
                }

                _recWriterThread = new Thread(RecorderWriterLoop);
                _recWriterThread.IsBackground = true;
                _recWriterThread.Start();

                if (syncMode == 0)
                {
                    _prevCaptureFramerateBeforeRec();
                }

                _recActiveTimelineSync = false;
                if (_recSyncTimeline.Value && _timelineAvailable)
                {
                    bool tlPlay;
                    float tlTime, tlDur;
                    if (TryReadTimelineState(out tlPlay, out tlTime, out tlDur) && tlDur > 0.1f)
                    {
                        _tlMethodSeek.Invoke(_timelineInstance, new object[] { 0f });
                        _tlMethodPlay.Invoke(_timelineInstance, null);
                        _recActiveTimelineSync = true;
                        _recLastTimelineTime = 0f;
                    }
                }

                _recStateInt = RecRecording;
                _statusText = string.Format(CultureInfo.InvariantCulture,
                    Tr("正在录制 {0}×{1} @ {2}fps…（按 {3} 或点击停止）",
                       "Recording {0}x{1} @ {2}fps... (Press {3} or Stop)",
                       "録画中 {0}×{1} @ {2}fps…（{3} で停止）"),
                    est.RecW, est.RecH, est.Fps, FormatShortcutShort(_hotkeyRecord.Value));

                StartCoroutine(RecordCaptureCoroutine());
            }
            catch (Exception e)
            {
                WriteDebugLog("REC", "StartRecording failed: " + e);
                _statusText = Tr("启动录制失败：", "Failed to start recording: ", "録画開始エラー：") + e.Message;
                AbortRecorderImmediate();
            }
        }

        private void _prevCaptureFramerateBeforeRec()
        {
            _recPrevCaptureFramerate = Time.captureFramerate;
            Time.captureFramerate = _recActiveFps;
            _recCaptureFramerateApplied = true;
        }

        private void RestoreCaptureFramerateIfNeeded()
        {
            if (_recCaptureFramerateApplied)
            {
                Time.captureFramerate = _recPrevCaptureFramerate;
                _recCaptureFramerateApplied = false;
            }
        }

        private static string BuildFfmpegPipeArgs(int w, int h, int fps, int fmt, int qual, bool useNvenc, string outFile)
        {
            string inputSpec = string.Format(CultureInfo.InvariantCulture,
                "-y -hide_banner -loglevel warning -f rawvideo -pixel_format rgb24 -video_size {0}x{1} -framerate {2} -i pipe:0 -vf vflip",
                w, h, fps);

            if (fmt == 1)
            {
                // GIF Stage 1: 无损级极速中间流，零散帧落盘
                return inputSpec + " -c:v libx264 -preset ultrafast -crf 15 -pix_fmt yuv420p \"" + outFile + "\"";
            }

            if (fmt == 2)
            {
                int cpuUsed = qual == 0 ? 6 : (qual == 1 ? 4 : 2);
                int crf = qual == 0 ? 38 : (qual == 1 ? 32 : 26);
                return string.Format(CultureInfo.InvariantCulture,
                    "{0} -c:v libvpx-vp9 -deadline realtime -cpu-used {1} -crf {2} -b:v 0 -row-mt 1 -pix_fmt yuv420p \"{3}\"",
                    inputSpec, cpuUsed, crf, outFile);
            }

            if (useNvenc)
            {
                string preset = qual == 0 ? "fast" : (qual == 1 ? "medium" : "hq");
                int cq = qual == 0 ? 28 : (qual == 1 ? 22 : 18);
                return string.Format(CultureInfo.InvariantCulture,
                    "{0} -c:v h264_nvenc -preset {1} -rc vbr -cq {2} -b:v 0 -pix_fmt yuv420p -movflags +faststart \"{3}\"",
                    inputSpec, preset, cq, outFile);
            }
            else
            {
                string preset = qual == 0 ? "ultrafast" : (qual == 1 ? "veryfast" : "fast");
                int crf = qual == 0 ? 26 : (qual == 1 ? 20 : 16);
                return string.Format(CultureInfo.InvariantCulture,
                    "{0} -c:v libx264 -preset {1} -crf {2} -pix_fmt yuv420p -movflags +faststart \"{3}\"",
                    inputSpec, preset, crf, outFile);
            }
        }

        private void DrainStderrWorker(Process proc)
        {
            try
            {
                StreamReader sr = proc.StandardError;
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    lock (_recStderrLock)
                    {
                        if (_recStderrTail.Count >= 20)
                            _recStderrTail.RemoveAt(0);
                        _recStderrTail.Add(line);
                    }
                }
            }
            catch { }
        }

        private string GetStderrSummary()
        {
            lock (_recStderrLock)
            {
                if (_recStderrTail.Count == 0) return "";
                return string.Join(" | ", _recStderrTail.ToArray());
            }
        }

        private void StopRecording()
        {
            if (_recStateInt != RecRecording) return;
            FinalizeAudioTapOnMainThread();
            _recStopRequested = true;
            if (_recQueueSignal != null) _recQueueSignal.Set();
            RestoreCaptureFramerateIfNeeded();
            if (_recActiveTimelineSync && _timelineAvailable && _tlMethodStop != null)
            {
                try { _tlMethodStop.Invoke(_timelineInstance, null); } catch { }
                _recActiveTimelineSync = false;
            }
            _recStateInt = RecFinalizing;
            _statusText = Tr("正在停止并合成输出文件…", "Finalizing video/GIF...", "動画/GIF を書き出し中…");
        }

        private IEnumerator RecordCaptureCoroutine()
        {
            int expectedBytes = _recActiveW * _recActiveH * 3;
            int maxSec = _recMaxDurationSec != null ? _recMaxDurationSec.Value : 0;
            int maxFrames = maxSec > 0 ? (_recActiveFps * maxSec) : int.MaxValue;
            bool needPostFxCopy = _recActivePostFx.HasAnyEffect();

            try
            {
                while (_recStateInt == RecRecording && !_recStopRequested && !_recWriterFailed)
                {
                    yield return new WaitForEndOfFrame();

                    if (_recStateInt != RecRecording || _recStopRequested || _recWriterFailed)
                        break;

                    float now = Time.realtimeSinceStartup;
                    int targetFramesByClock = 0;

                    if (_recActiveRecordAudio)
                    {
                        if (_recAudioStarted)
                        {
                            float elapsed = Math.Max(0f, now - _recFirstFrameRealtime);
                            targetFramesByClock = 1 + (int)Math.Floor(elapsed * _recActiveFps);
                            if (_recCapturedFrames >= targetFramesByClock)
                                continue;
                        }
                    }
                    else if (_recActiveSyncMode == 1)
                    {
                        if (now < _recNextFrameRealtime)
                            continue;
                        float step = 1f / Mathf.Max(1, _recActiveFps);
                        _recNextFrameRealtime += step;
                        if (_recNextFrameRealtime < now - 0.5f)
                            _recNextFrameRealtime = now + step;
                    }

                    Camera cam = GetMainCameraCached();
                    if (cam == null || _recRt == null || _recTex == null)
                        break;

                    // 有界队列背压控制
                    int curCount;
                    lock (_recQueueLock) { curCount = _recFrameQueue.Count; }
                    if (curCount >= _recMaxQueueFrames)
                    {
                        if (_recActiveSyncMode == 1)
                        {
                            _recDroppedFrames++;
                            continue;
                        }
                        int waitLoops = 0;
                        while (curCount >= _recMaxQueueFrames && !_recStopRequested && !_recWriterFailed && waitLoops < 600)
                        {
                            Thread.Sleep(5);
                            waitLoops++;
                            lock (_recQueueLock) { curCount = _recFrameQueue.Count; }
                        }
                        if (_recStopRequested || _recWriterFailed)
                            break;
                        if (curCount >= _recMaxQueueFrames)
                        {
                            _recDroppedFrames++;
                            continue;
                        }
                    }

                    RenderTexture prevActive = RenderTexture.active;
                    RenderTexture prevTarget = cam.targetTexture;
                    Rect prevRect = cam.rect;
                    try
                    {
                        RenderTexture.active = _recRt;
                        cam.targetTexture = _recRt;
                        cam.rect = new Rect(0f, 0f, 1f, 1f);
                        cam.Render();

                        RenderTexture.active = _recRt;
                        _recTex.ReadPixels(new Rect(0f, 0f, _recActiveW, _recActiveH), 0, 0, false);
                        _recTex.Apply(false, false);
                    }
                    finally
                    {
                        cam.rect = prevRect;
                        cam.targetTexture = prevTarget;
                        RenderTexture.active = prevActive;
                    }

                    byte[] raw = _recTex.GetRawTextureData();
                    if (raw == null || raw.Length < expectedBytes)
                        break;

                    if (raw.Length != expectedBytes)
                    {
                        byte[] trimmed = new byte[expectedBytes];
                        Buffer.BlockCopy(raw, 0, trimmed, 0, expectedBytes);
                        raw = trimmed;
                    }

                    if (_recActiveRecordAudio && !_recAudioStarted && _recAudioTap != null)
                    {
                        _recAudioTap.Begin(_recTempAudioPath, _recAudioSampleRate);
                        _recFirstFrameRealtime = Time.realtimeSinceStartup;
                        _recAudioStarted = true;
                        targetFramesByClock = 1;
                    }

                    int enqTarget = _recActiveRecordAudio ? Math.Max(1, targetFramesByClock - _recCapturedFrames) : 1;
                    if (enqTarget > 4) enqTarget = 4;

                    lock (_recQueueLock)
                    {
                        _recFrameQueue.Enqueue(raw);
                        _recCapturedFrames++;

                        // 实时音频模式下若偶发掉帧则少量补帧锁住音画总时长，开启后期时克隆缓冲避免同帧重复滤波
                        for (int dup = 1; dup < enqTarget && _recFrameQueue.Count < _recMaxQueueFrames && _recCapturedFrames < maxFrames; dup++)
                        {
                            byte[] item = raw;
                            if (needPostFxCopy)
                            {
                                item = new byte[expectedBytes];
                                Buffer.BlockCopy(raw, 0, item, 0, expectedBytes);
                            }
                            _recFrameQueue.Enqueue(item);
                            _recCapturedFrames++;
                        }
                    }
                    if (_recQueueSignal != null) _recQueueSignal.Set();

                    if (_recCapturedFrames >= maxFrames)
                        break;

                    if (_recActiveTimelineSync && _recCapturedFrames > 2)
                    {
                        bool tlPlay;
                        float tlTime, tlDur;
                        if (TryReadTimelineState(out tlPlay, out tlTime, out tlDur))
                        {
                            bool looped = (_recLastTimelineTime > tlDur * 0.5f && tlTime < _recLastTimelineTime);
                            bool reachedEnd = (tlDur > 0.2f && tlTime >= tlDur - (0.5f / Mathf.Max(1, _recActiveFps)));
                            if (!tlPlay || looped || reachedEnd)
                                break;
                            _recLastTimelineTime = tlTime;
                        }
                    }
                }
            }
            finally
            {
                FinalizeAudioTapOnMainThread();
                RestoreCaptureFramerateIfNeeded();
                if (_recActiveTimelineSync && _timelineAvailable && _tlMethodStop != null)
                {
                    try { _tlMethodStop.Invoke(_timelineInstance, null); } catch { }
                    _recActiveTimelineSync = false;
                }
                _recStopRequested = true;
                if (_recQueueSignal != null) _recQueueSignal.Set();
                if (_recStateInt == RecRecording)
                    _recStateInt = RecFinalizing;
            }
        }

        private void RecorderWriterLoop()
        {
            SimpleGifEncoder gifEnc = null;
            Stream pipeStream = null;
            Process proc = null;
            PostFxWorkspace recFxWs = _recActivePostFx.HasAnyEffect() ? new PostFxWorkspace() : null;
            bool ok = true;
            string errMsg = "";
            int expectedBytes = _recActiveW * _recActiveH * 3;
            int activeLang = _recActiveLang;

            try
            {
                if (_recActiveUseFfmpeg)
                {
                    lock (_recProcessLock) { proc = _recProcess; }
                    if (proc == null)
                        throw new InvalidOperationException("FFmpeg process missing.");
                    pipeStream = proc.StandardInput.BaseStream;
                }
                else
                {
                    gifEnc = new SimpleGifEncoder(_recActiveOutPath, _recActiveW, _recActiveH, _recActiveFps);
                }

                while (true)
                {
                    byte[] frame = null;
                    bool shouldExit = false;

                    lock (_recQueueLock)
                    {
                        if (_recFrameQueue.Count > 0)
                            frame = _recFrameQueue.Dequeue();
                        else if (_recStopRequested)
                            shouldExit = true;
                    }

                    if (frame != null)
                    {
                        if (recFxWs != null)
                        {
                            float frameTimeSec = (float)_recEncodedFrames / Math.Max(1, _recActiveFps);
                            SimplePostFxProcessor.ApplyInPlace(frame, _recActiveW, _recActiveH, 3, _recActivePostFx, frameTimeSec, true, recFxWs);
                        }
                        if (_recActiveUseFfmpeg)
                        {
                            pipeStream.Write(frame, 0, expectedBytes);
                        }
                        else
                        {
                            gifEnc.WriteFrameBottomUpRgb24(frame);
                        }
                        _recEncodedFrames++;
                        continue;
                    }

                    if (shouldExit) break;
                    if (_recQueueSignal != null) _recQueueSignal.WaitOne(100);
                    else Thread.Sleep(20);
                }

                if (_recActiveUseFfmpeg)
                {
                    try { pipeStream.Flush(); } catch { }
                    try { proc.StandardInput.Close(); } catch { }

                    if (!proc.WaitForExit(120000))
                    {
                        try { proc.Kill(); } catch { }
                        throw new TimeoutException("FFmpeg finalize timed out (>120s).");
                    }

                    if (_recStderrThread != null)
                    {
                        try { _recStderrThread.Join(1000); } catch { }
                    }

                    if (proc.ExitCode != 0)
                    {
                        string stderr = GetStderrSummary();
                        throw new InvalidOperationException("FFmpeg exit=" + proc.ExitCode +
                            (string.IsNullOrEmpty(stderr) ? "" : (" (" + stderr + ")")));
                    }

                    if (_recActiveFormat == 1)
                    {
                        RunFfmpegGifPalettePass(_recTempVideoPath, _recActiveOutPath, _recActiveQuality);
                    }
                    else if (_recActiveRecordAudio)
                    {
                        if (_recAudioCapturedOk && !string.IsNullOrEmpty(_recTempAudioPath) && File.Exists(_recTempAudioPath))
                        {
                            RunFfmpegAudioMuxPass(_recTempVideoPath, _recTempAudioPath, _recActiveOutPath, _recActiveFormat);
                        }
                        else if (!string.IsNullOrEmpty(_recTempVideoPath) && File.Exists(_recTempVideoPath))
                        {
                            if (File.Exists(_recActiveOutPath)) File.Delete(_recActiveOutPath);
                            File.Move(_recTempVideoPath, _recActiveOutPath);
                            _recTempVideoPath = "";
                        }
                    }
                }
                else
                {
                    gifEnc.Finish();
                }

                if (_recEncodedFrames <= 0)
                {
                    ok = false;
                    errMsg = TrByLang(activeLang, "未采集到有效帧。", "No frames captured.", "有効なフレームが記録されませんでした。");
                }
            }
            catch (Exception e)
            {
                ok = false;
                _recWriterFailed = true;
                errMsg = e.Message;
                string stderr = GetStderrSummary();
                if (!string.IsNullOrEmpty(stderr) && errMsg.IndexOf(stderr, StringComparison.Ordinal) < 0)
                    errMsg = errMsg + " | " + stderr;
            }
            finally
            {
                if (gifEnc != null)
                {
                    try { gifEnc.Dispose(); } catch { }
                }
                lock (_recProcessLock)
                {
                    if (proc != null)
                    {
                        try { proc.Dispose(); } catch { }
                    }
                    if (object.ReferenceEquals(_recProcess, proc))
                        _recProcess = null;
                }
                if (!string.IsNullOrEmpty(_recTempVideoPath))
                {
                    try { if (File.Exists(_recTempVideoPath)) File.Delete(_recTempVideoPath); } catch { }
                    _recTempVideoPath = "";
                }
                if (!string.IsNullOrEmpty(_recTempAudioPath))
                {
                    try { if (File.Exists(_recTempAudioPath)) File.Delete(_recTempAudioPath); } catch { }
                    _recTempAudioPath = "";
                }
                lock (_recQueueLock)
                {
                    _recFrameQueue.Clear();
                }

                long fileSize = 0;
                if (ok && File.Exists(_recActiveOutPath))
                {
                    try { fileSize = new FileInfo(_recActiveOutPath).Length; } catch { }
                    if (fileSize <= 0)
                    {
                        ok = false;
                        errMsg = TrByLang(activeLang, "输出文件为空。", "Output file is empty.", "出力ファイルが空です。");
                    }
                }

                _recFinishedPath = _recActiveOutPath;
                _recFinishedBytes = fileSize;
                _recFinishedFrames = _recEncodedFrames;
                _recFinishedDropped = _recDroppedFrames;
                _recFinishedDurationSec = (float)_recEncodedFrames / Mathf.Max(1, _recActiveFps);
                _recFinishedMessage = errMsg;
                _recFinishedSuccess = ok;
                _recFinishedReady = true;
            }
        }

        private void RunFfmpegAuxCommand(string args, string stageLabel)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = _ffmpegPath;
            psi.Arguments = args;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = false;

            lock (_recStderrLock) { _recStderrTail.Clear(); }
            Process p = null;
            try
            {
                p = Process.Start(psi);
                if (p == null)
                    throw new InvalidOperationException("Failed to start FFmpeg (" + stageLabel + ").");

                Process cap = p;
                Thread errThread = new Thread(delegate() { DrainStderrWorker(cap); });
                errThread.IsBackground = true;
                errThread.Start();

                if (!p.WaitForExit(120000))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException(stageLabel + " timed out (>120s).");
                }
                try { errThread.Join(1000); } catch { }

                if (p.ExitCode != 0)
                    throw new InvalidOperationException(stageLabel + " exit=" + p.ExitCode + " (" + GetStderrSummary() + ")");
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        private void RunFfmpegGifPalettePass(string tmpMp4, string outGif, int qual)
        {
            if (string.IsNullOrEmpty(tmpMp4) || !File.Exists(tmpMp4))
                throw new FileNotFoundException("Temporary video missing for GIF palette pass.");

            string vf;
            if (qual == 0)
                vf = "split[s0][s1];[s0]palettegen=max_colors=128:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle";
            else if (qual == 2)
                vf = "split[s0][s1];[s0]palettegen=max_colors=256:stats_mode=diff[p];[s1][p]paletteuse=dither=floyd_steinberg:diff_mode=rectangle";
            else
                vf = "split[s0][s1];[s0]palettegen=max_colors=256:stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3:diff_mode=rectangle";

            string args = string.Format(CultureInfo.InvariantCulture,
                "-y -hide_banner -loglevel warning -i \"{0}\" -vf \"{1}\" -loop 0 \"{2}\"",
                tmpMp4, vf, outGif);
            RunFfmpegAuxCommand(args, "GIF palette pass");
        }

        private void RunFfmpegAudioMuxPass(string tmpVid, string tmpAud, string outFile, int fmt)
        {
            if (string.IsNullOrEmpty(tmpVid) || !File.Exists(tmpVid))
                throw new FileNotFoundException("Temporary video missing for audio mux pass.");
            if (string.IsNullOrEmpty(tmpAud) || !File.Exists(tmpAud))
                throw new FileNotFoundException("Temporary WAV audio missing for audio mux pass.");

            string args = (fmt == 2)
                ? string.Format(CultureInfo.InvariantCulture,
                    "-y -hide_banner -loglevel warning -i \"{0}\" -i \"{1}\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a libopus -b:a 128k -ac 2 -shortest \"{2}\"",
                    tmpVid, tmpAud, outFile)
                : string.Format(CultureInfo.InvariantCulture,
                    "-y -hide_banner -loglevel warning -i \"{0}\" -i \"{1}\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a aac -b:a 192k -ac 2 -shortest -movflags +faststart \"{2}\"",
                    tmpVid, tmpAud, outFile);
            RunFfmpegAuxCommand(args, "Audio mux pass");
        }

        private void ReleaseRecorderGpuResources()
        {
            if (_recRt != null)
            {
                try { _recRt.Release(); } catch { }
                try { Destroy(_recRt); } catch { }
                _recRt = null;
            }
            if (_recTex != null)
            {
                try { Destroy(_recTex); } catch { }
                _recTex = null;
            }
        }

        private void AbortRecorderImmediate()
        {
            FinalizeAudioTapOnMainThread();
            RestoreCaptureFramerateIfNeeded();
            _recStopRequested = true;
            _recWriterFailed = true;
            if (_recQueueSignal != null)
            {
                try { _recQueueSignal.Set(); } catch { }
            }
            lock (_recProcessLock)
            {
                if (_recProcess != null)
                {
                    try { if (!_recProcess.HasExited) _recProcess.Kill(); } catch { }
                    try { _recProcess.Dispose(); } catch { }
                    _recProcess = null;
                }
            }
            if (!string.IsNullOrEmpty(_recTempVideoPath))
            {
                try { if (File.Exists(_recTempVideoPath)) File.Delete(_recTempVideoPath); } catch { }
                _recTempVideoPath = "";
            }
            if (!string.IsNullOrEmpty(_recTempAudioPath))
            {
                try { if (File.Exists(_recTempAudioPath)) File.Delete(_recTempAudioPath); } catch { }
                _recTempAudioPath = "";
            }
            lock (_recQueueLock) { _recFrameQueue.Clear(); }
            ReleaseRecorderGpuResources();
            _recStateInt = RecIdle;
        }

        private void CleanupRecorder()
        {
            AbortRecorderImmediate();
            if (_recWriterThread != null)
            {
                try { _recWriterThread.Join(1500); } catch { }
                _recWriterThread = null;
            }
            if (_recQueueSignal != null)
            {
                try { _recQueueSignal.Close(); } catch { }
                _recQueueSignal = null;
            }
        }

        // ── 录制页签 UI 与悬浮提示条 ────────────────────────────
        private void DrawRecordBody(float s, float bodyW)
        {
            EnsureRecorderEnvInitialized(true);
            int fmt = Mathf.Clamp(_recFormat.Value, 0, 2);
            RecResourceEstimate est = GetCachedResourceEstimate();
            bool isIdle = (_recStateInt == RecIdle);

            // 1. 精简比例预设行（含 1:1 动图常用比例）
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("比例", "Ratio", "比率"), _smallStyle, GUILayout.Width(44f * s), GUILayout.Height(26f * s));
            int[] pW = new int[] { 16, 21, 4, 1, 9, 3 };
            int[] pH = new int[] { 9, 9, 3, 1, 16, 4 };
            string[] pNames = new string[] { "16:9", "21:9", "4:3", "1:1", "9:16", "3:4" };
            for (int i = 0; i < pNames.Length; i++)
            {
                bool act = IsNearRatio(pW[i], pH[i]);
                if (GUILayout.Button(pNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Height(26f * s)))
                {
                    if (isIdle) SetPresetRatio(pW[i], pH[i]);
                }
            }
            if (GUILayout.Button(Tr("随屏", "Screen", "画面比"), _buttonStyle, GUILayout.Height(26f * s)))
            {
                if (isIdle) SetPresetRatio(Screen.width, Screen.height);
            }
            if (GUILayout.Button("⇄", _buttonStyle, GUILayout.Width(34f * s), GUILayout.Height(26f * s)))
            {
                if (isIdle) SwapWidthHeight();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 2. 格式 + 短边分辨率 + 实际录制分辨率读数
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("格式", "Fmt", "形式"), _smallStyle, GUILayout.Width(44f * s), GUILayout.Height(28f * s));
            string[] fmtNames = new string[] { "MP4", "GIF", "WebM" };
            for (int i = 0; i < 3; i++)
            {
                bool act = (fmt == i);
                if (GUILayout.Button(fmtNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Width(58f * s), GUILayout.Height(28f * s)))
                {
                    if (isIdle) _recFormat.Value = i;
                }
            }

            GUILayout.Space(10f * s);
            GUILayout.Label(Tr("短边", "Res", "解像"), _smallStyle, GUILayout.Width(38f * s), GUILayout.Height(28f * s));
            int curShort = (fmt == 1) ? _recShortSideGif.Value : _recShortSideVideo.Value;
            int[] tiers = new int[] { 360, 480, 720, 1080, 0 };
            string[] tierNames = new string[] { "360p", "480p", "720p", "1080p", Tr("同截图", "Match", "撮影同") };
            for (int i = 0; i < tiers.Length; i++)
            {
                bool act = (curShort == tiers[i]);
                if (GUILayout.Button(tierNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Height(28f * s)))
                {
                    if (isIdle)
                    {
                        if (fmt == 1) _recShortSideGif.Value = tiers[i];
                        else _recShortSideVideo.Value = tiers[i];
                    }
                }
            }
            GUILayout.Space(6f * s);
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}×{1}", est.RecW, est.RecH),
                _boldStyle, GUILayout.Width(86f * s), GUILayout.Height(28f * s));
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 3. 帧率 + 画质 + 同步模式
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("帧率", "FPS", "FPS"), _smallStyle, GUILayout.Width(44f * s), GUILayout.Height(28f * s));
            int[] fpsOpts = (fmt == 1) ? new int[] { 12, 15, 20, 24 } : new int[] { 15, 24, 30, 60 };
            for (int i = 0; i < fpsOpts.Length; i++)
            {
                bool act = (est.Fps == fpsOpts[i]);
                if (GUILayout.Button(fpsOpts[i].ToString(CultureInfo.InvariantCulture), act ? _activeBtnStyle : _buttonStyle,
                    GUILayout.Width(40f * s), GUILayout.Height(28f * s)))
                {
                    if (isIdle)
                    {
                        if (fmt == 1) _recFpsGif.Value = fpsOpts[i];
                        else _recFpsVideo.Value = fpsOpts[i];
                    }
                }
            }

            GUILayout.Space(8f * s);
            GUILayout.Label(Tr("画质", "Qual", "画質"), _smallStyle, GUILayout.Width(38f * s), GUILayout.Height(28f * s));
            string[] qNames = new string[] { Tr("轻量", "Light", "軽量"), Tr("均衡", "Bal", "標準"), Tr("高清", "High", "高画質") };
            for (int i = 0; i < 3; i++)
            {
                bool act = (_recQuality.Value == i);
                if (GUILayout.Button(qNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Width(52f * s), GUILayout.Height(28f * s)))
                {
                    if (isIdle) _recQuality.Value = i;
                }
            }

            GUILayout.Space(8f * s);
            bool fixedFps = (_recSyncMode.Value == 0);
            if (GUILayout.Button(fixedFps ? Tr("逐帧丝滑", "Fixed-FPS", "コマ落ち無") : Tr("实时不减速", "Live-FPS", "実時間"),
                fixedFps ? _activeBtnStyle : _buttonStyle, GUILayout.Height(28f * s)))
            {
                if (isIdle)
                {
                    int nextSync = fixedFps ? 1 : 0;
                    _recSyncMode.Value = nextSync;
                    if (nextSync == 0 && _recRecordAudio != null && _recRecordAudio.Value)
                    {
                        _recRecordAudio.Value = false;
                        _statusText = Tr("已切回「逐帧丝滑」，为防音画错位已自动关闭「录声音」。",
                            "Switched to Fixed-FPS; Audio disabled to avoid A/V drift.",
                            "コマ落ち無しへ切替：音ズレ防止のため音声録画を切にしました。");
                    }
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 4. 时长上限 + 录声音 + NVENC / Timeline 选项 + 编码器状态徽标
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("时长", "Limit", "上限"), _smallStyle, GUILayout.Width(44f * s), GUILayout.Height(26f * s));
            int[] durOpts = new int[] { 0, 5, 10, 15, 30 };
            string[] durNames = new string[] { Tr("不限", "None", "無制限"), "5s", "10s", "15s", "30s" };
            for (int i = 0; i < durOpts.Length; i++)
            {
                bool act = (_recMaxDurationSec.Value == durOpts[i]);
                if (GUILayout.Button(durNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Width(46f * s), GUILayout.Height(26f * s)))
                {
                    if (isIdle) _recMaxDurationSec.Value = durOpts[i];
                }
            }

            GUILayout.Space(6f * s);
            if (fmt != 1 && est.UsingFfmpeg && _recRecordAudio != null)
            {
                bool newAud = GUILayout.Toggle(_recRecordAudio.Value,
                    Tr("录声音", "Audio", "音声"), _toggleStyle, GUILayout.Height(26f * s));
                if (isIdle && newAud != _recRecordAudio.Value)
                {
                    _recRecordAudio.Value = newAud;
                    if (newAud && _recSyncMode.Value == 0)
                    {
                        _recSyncMode.Value = 1;
                        _statusText = Tr("已开启「录声音」，自动切至「实时不减速」保证音画同步。",
                            "Audio ON: switched to Live-FPS for A/V sync.",
                            "音声有効：音ズレ防止のため実時間モードへ切替えました。");
                    }
                }
            }

            if (_isNvidiaGpu && fmt == 0 && est.UsingFfmpeg)
            {
                bool newNv = GUILayout.Toggle(_recUseHardwareEnc.Value,
                    _nvencProbed ? (_nvencSupported ? "NVENC" : Tr("NVENC不可用", "No NVENC", "NVENC不可")) : "NVENC...",
                    _toggleStyle, GUILayout.Height(26f * s));
                if (isIdle && newNv != _recUseHardwareEnc.Value) _recUseHardwareEnc.Value = newNv;
            }

            if (_timelineAvailable)
            {
                bool newTl = GUILayout.Toggle(_recSyncTimeline.Value,
                    Tr("随Timeline", "Timeline", "Timeline連動"), _toggleStyle, GUILayout.Height(26f * s));
                if (isIdle && newTl != _recSyncTimeline.Value) _recSyncTimeline.Value = newTl;
            }

            GUILayout.FlexibleSpace();
            string encBadge = est.UsingFfmpeg
                ? (est.UsingNvenc ? "FFmpeg + NVENC" : ("FFmpeg (" + _ffmpegSourceTag + ")"))
                : Tr("内置 GIF89a", "Built-in GIF89a", "内蔵 GIF89a");
            GUILayout.Label(encBadge, _creditStyle, GUILayout.Height(26f * s));
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 5. 硬件资源预算与“量力而行”提示卡片
            DrawResourceBudgetCard(s, bodyW, est, isIdle);

            GUILayout.Space(5f * s);

            // 6. 录制主操作行
            DrawRecordActionRow(s, 42f * s, 122f * s, Tr("打开目录", "Open Folder", "保存先を開く"), est);
        }

        private void DrawResourceBudgetCard(float s, float bodyW, RecResourceEstimate est, bool isIdle)
        {
            float cardH = 48f * s;
            Rect card = GUILayoutUtility.GetRect(bodyW, cardH, GUILayout.Width(bodyW), GUILayout.Height(cardH));

            Color accent;
            if (est.Level == 0) accent = new Color(0.24f, 0.78f, 0.45f, 1f);
            else if (est.Level == 1) accent = new Color(0.90f, 0.76f, 0.24f, 1f);
            else if (est.Level == 2) accent = new Color(0.95f, 0.54f, 0.20f, 1f);
            else accent = new Color(0.92f, 0.25f, 0.26f, 1f);

            Color oldCol = GUI.color;
            GUI.color = new Color(0.07f, 0.09f, 0.13f, 0.98f);
            GUI.DrawTexture(card, _whiteTex);
            GUI.color = accent;
            GUI.DrawTexture(new Rect(card.x, card.y, 4f * s, card.height), _whiteTex);
            DrawRectOutline(card, new Color(accent.r, accent.g, accent.b, 0.45f), 1f);
            GUI.color = oldCol;

            float innerX = card.x + 10f * s;
            float badgeW = 76f * s;
            Rect badgeRect = new Rect(innerX, card.y + 4f * s, badgeW, 18f * s);
            GUI.color = new Color(accent.r, accent.g, accent.b, 0.22f);
            GUI.DrawTexture(badgeRect, _whiteTex);
            GUI.color = accent;
            GUI.Label(badgeRect, " " + est.BadgeText, _smallStyle);
            GUI.color = oldCol;

            Rect sumRect = new Rect(innerX + badgeW + 6f * s, card.y + 4f * s, card.width - badgeW - 20f * s, 18f * s);
            GUI.Label(sumRect, est.SummaryLine, _smallStyle);

            bool showTune = (isIdle && est.Level >= 2);
            float btnW = showTune ? 94f * s : 0f;
            Rect advRect = new Rect(innerX, card.y + 24f * s, card.width - 18f * s - (showTune ? btnW + 6f * s : 0f), 20f * s);
            GUI.Label(advRect, est.AdviceText, _smallStyle);

            if (showTune)
            {
                Rect tuneRect = new Rect(card.x + card.width - btnW - 6f * s, card.y + 23f * s, btnW, 21f * s);
                if (GUI.Button(tuneRect, Tr("一键优化", "Auto-Tune", "最適化"), _modeBtnStyle))
                    AutoTuneSafeRecording();
            }
        }

        private void DrawRecordActionRow(float s, float btnH, float dirW, string dirLabel, RecResourceEstimate est)
        {
            GUILayout.BeginHorizontal();
            if (_recStateInt == RecIdle)
            {
                string fmtTag = _recFormat.Value == 1 ? "GIF" : (_recFormat.Value == 2 ? "WebM" : "MP4");
                string label = est.HardBlocked
                    ? Tr("当前参数不可录（请看上方提示）", "Cannot Record (See Warning Above)", "録画不可（上の警告を確認）")
                    : string.Format(CultureInfo.InvariantCulture,
                        Tr("● 开始录制  [{0} · {1}×{2} · {3}fps]",
                           "● Start Record  [{0} · {1}x{2} · {3}fps]",
                           "● 録画開始  [{0} · {1}×{2} · {3}fps]"),
                        fmtTag, est.RecW, est.RecH, est.Fps);
                if (GUILayout.Button(label, est.HardBlocked ? _buttonStyle : _recStartBtnStyle, GUILayout.Height(btnH)))
                    StartRecording();
            }
            else if (_recStateInt == RecRecording)
            {
                float recSec = (float)_recCapturedFrames / Mathf.Max(1, _recActiveFps);
                string label = string.Format(CultureInfo.InvariantCulture,
                    Tr("■ 停止录制  ({0:F1}s · {1} 帧)", "■ Stop Recording  ({0:F1}s · {1}f)", "■ 録画停止  ({0:F1}秒 · {1}f)"),
                    recSec, _recCapturedFrames);
                if (GUILayout.Button(label, _recStopBtnStyle, GUILayout.Height(btnH)))
                    StopRecording();
            }
            else
            {
                GUILayout.Button(string.Format(CultureInfo.InvariantCulture,
                    Tr("正在合成输出… ({0}/{1} 帧)", "Finalizing output... ({0}/{1}f)", "書き出し中… ({0}/{1}f)"),
                    _recEncodedFrames, _recCapturedFrames), _buttonStyle, GUILayout.Height(btnH));
            }

            if (GUILayout.Button(dirLabel, _buttonStyle, GUILayout.Width(dirW), GUILayout.Height(btnH)))
                OpenSaveDirectory();
            GUILayout.EndHorizontal();
        }

        private void DrawRecorderOverlay()
        {
            if (_recStateInt == RecIdle || _visible)
            {
                _recFloatingPillRect = new Rect(0f, 0f, 0f, 0f);
                return;
            }

            float s = S;
            float w = 320f * s;
            float h = 36f * s;
            Rect r = new Rect((Screen.width - w) * 0.5f, 14f * s, w, h);
            _recFloatingPillRect = r;

            Color oldCol = GUI.color;
            GUI.color = new Color(0.08f, 0.09f, 0.13f, 0.92f);
            GUI.DrawTexture(r, _whiteTex);
            GUI.color = (_recStateInt == RecRecording) ? new Color(0.92f, 0.24f, 0.24f, 0.95f) : new Color(0.92f, 0.68f, 0.24f, 0.95f);
            GUI.DrawTexture(new Rect(r.x, r.y, 4f * s, r.height), _whiteTex);
            DrawRectOutline(r, new Color(1f, 1f, 1f, 0.22f), 1f);
            GUI.color = oldCol;

            if (_recStateInt == RecRecording)
            {
                float recSec = (float)_recCapturedFrames / Mathf.Max(1, _recActiveFps);
                string txt = string.Format(CultureInfo.InvariantCulture,
                    "● REC {0:00}:{1:00.0} · {2}f", (int)(recSec / 60f), recSec % 60f, _recCapturedFrames);
                GUI.Label(new Rect(r.x + 12f * s, r.y + 6f * s, w - 102f * s, 24f * s), txt, _boldStyle);
                if (GUI.Button(new Rect(r.x + w - 84f * s, r.y + 5f * s, 76f * s, 26f * s), Tr("■ 停止", "■ Stop", "■ 停止"), _recStopBtnStyle))
                    StopRecording();
            }
            else
            {
                string txt = string.Format(CultureInfo.InvariantCulture,
                    Tr("正在合成… ({0}/{1} 帧)", "Finalizing... ({0}/{1}f)", "書き出し中… ({0}/{1}f)"),
                    _recEncodedFrames, _recCapturedFrames);
                GUI.Label(new Rect(r.x + 12f * s, r.y + 6f * s, w - 24f * s, 24f * s), txt, _boldStyle);
            }
        }
    }
}
