// KK_QuickScreencap —— 恋活 / CharaStudio「快捷比例截图器」插件
// 目标运行时：Unity 5.6.2f1 / Mono 2.0（CLR 2.0.50727） / BepInEx 5.4.23.4
// 编译要求：C# 5 语法（/langversion:5 /nostdlib+ /noconfig）
//
// 设计目标：
//   1. 不取代 F11，也不改写 Screencap 的任何配置（ResolutionX/Y、DownscalingRate、UseJpg 等完全不动），
//      只通过反射调用 Screencap 的 CaptureRender(w, h, ss, alphaMode) + Pre/PostCapture 钩子独立渲染并导出，
//      保证与 F11 同等的后期/景深/透明抠图/画框兼容，同时彻底互不干扰。
//   2. 提供带实时画面预览小窗的独立面板：即使当前游戏窗口是 16:9，也能在小窗里直观看到 21:9、4:3、
//      竖版 9:16、9:21、3:4 或任意自定义比例的真实构图视野，支持三分线与“主屏视野对比框”叠加。
//   3. 支持 4:3 / 16:9 / 21:9 及其竖版（3:4 / 9:16 / 9:21）、随主屏、自定义比例、任意分辨率、
//      锁定比例/自由宽高、横竖互换、1x~4x 超采样、PNG / JPG（含质量滑块）独立导出。

using System;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace MeiJiang.KKQuickScreencap
{
    [BepInPlugin(Guid, PluginName, Version)]
    [BepInDependency("com.bepis.bepinex.screenshotmanager", BepInDependency.DependencyFlags.SoftDependency)]
    public partial class QuickScreencapPlugin : BaseUnityPlugin
    {
        public const string Guid = "meijiang.kk.quickscreencap";
        public const string PluginName = "快捷比例截图器 (Quick Screencap)";
        public const string Version = "1.4.3";

        private const string WindowTitleZh = "快捷比例截图器";
        private const string WindowTitleEn = "Quick Screencap";
        private const string WindowTitleJp = "クイック比率撮影";
        private const float FullBaseWidth = 780f;
        private const float FullBaseHeight = 796f;
        private const float CompactBaseWidth = 460f;
        private const float CompactBaseHeight = 446f;
        private const float HeaderBaseHeight = 34f;
        private const int WindowId = 0x51534331;

        // ── 配置项 ──────────────────────────────────────────────
        private ConfigEntry<KeyboardShortcut> _hotkeyToggle;
        private ConfigEntry<KeyboardShortcut> _hotkeyCapture;
        private ConfigEntry<bool> _showOnStart;
        private ConfigEntry<bool> _startupToast;
        private ConfigEntry<bool> _compactMode;
        private ConfigEntry<int> _language; // 0=中文, 1=English, 2=日本語
        private ConfigEntry<Vector2> _windowPos;
        private ConfigEntry<float> _uiScale;
        private ConfigEntry<bool> _useOsDynamicFont;

        private ConfigEntry<int> _targetWidth;
        private ConfigEntry<int> _targetHeight;
        private ConfigEntry<int> _baseShortSide;
        private ConfigEntry<bool> _lockRatio;
        private ConfigEntry<float> _lockedRatio;
        private ConfigEntry<int> _supersampling;
        private ConfigEntry<bool> _exportJpg;
        private ConfigEntry<int> _jpgQuality;
        private ConfigEntry<int> _alphaModeIdx; // 0=None, 1=rgAlpha, 2=blackout
        private ConfigEntry<string> _customSaveDir;

        private ConfigEntry<int> _previewMode; // 0=智能, 1=实时, 2=手动
        private ConfigEntry<bool> _showGrid;
        private ConfigEntry<bool> _showScreenGuide;
        private ConfigEntry<bool> _showMainScreenMask;
        private ConfigEntry<bool> _enableDebugLog;

        // ── 运行时状态 ──────────────────────────────────────────
        private bool _visible;
        private Vector2 _pos;
        private bool _dragging;
        private Vector2 _dragOffset;

        private string _widthText = "2520";
        private string _heightText = "1080";
        private string _ratioWText = "21";
        private string _ratioHText = "9";

        private bool _capturing;
        private int _captureSeq;
        private float _captureStartRealtime;
        private string _captureStage = "";
        private float _previewStartRealtime;
        private int _previewVerboseLeft;
        private bool _envLoggedOnce;
        private string _statusText = "就绪 · 选比例后点击下方截图，不影响 F11 设置。";
        private string _lastSavedPath = "";
        private float _toastUntil = -1f;
        private string _toastTitle = "";
        private string _toastBody = "";
        private bool _pendingStartupToast;

        // ── 预览纹理与刷新控制 ──────────────────────────────────
        private RenderTexture _previewRt;
        private Texture2D _previewTex;
        private int _previewRtW;
        private int _previewRtH;
        private bool _previewDirty = true;
        private bool _previewRoutineRunning;
        private float _nextPreviewAt;
        private Vector3 _lastCamPos;
        private Quaternion _lastCamRot;
        private float _lastCamFov = -1f;
        private bool _hasCamSnapshot;
        private Camera _cachedMainCam;
        private float _nextCamLookupRealtime;
        private bool _configDirty;
        private float _configSaveAtRealtime;

        // ── 样式与辅助纹理 ──────────────────────────────────────
        private Font _zhFont;
        private bool _zhFontAttempted;
        private bool _zhFontCreated;
        private float _styleScale = -1f;
        private GUIStyle _labelStyle, _smallStyle, _singleLineSmallStyle, _toggleStyle, _boldStyle, _headerTitleStyle, _creditStyle, _buttonStyle, _activeBtnStyle, _captureBtnStyle, _recStartBtnStyle, _recStopBtnStyle, _modeBtnStyle, _closeStyle, _fieldStyle;
        private Texture2D _whiteTex;
        private Texture2D _activeBtnTex;
        private Texture2D _captureBtnTex;
        private Texture2D _recStartBtnTex;
        private Texture2D _recStopBtnTex;
        private Texture2D _modeBtnTex;
        private Texture2D _closeTex;
        private Texture2D _closeHoverTex;

        // ── CharaStudio 镜头/鼠标锁定屏蔽（反射链式委托） ───────
        private bool _isStudioProcess;
        private bool _studioTypesLookedUp;
        private Type _studioType;
        private PropertyInfo _studioInstProp;
        private MethodInfo _studioIsInstanceMethod;
        private PropertyInfo _studioCamCtrlProp;
        private FieldInfo _fiNoCtrlCondition;
        private FieldInfo _fiZoomCondition;
        private Type _noCtrlDelegateType;
        private object _hookedCamCtrl;
        private Delegate _origNoCtrl;
        private Delegate _origZoom;
        private Delegate _wrappedNoCtrl;
        private Delegate _wrappedZoom;
        private Delegate _lastAcceptedNoCtrl;
        private Delegate _lastAcceptedZoom;
        private bool _inNoCtrl;
        private bool _inZoom;
        private bool _probingNoCtrl;
        private bool _probeHitNoCtrl;
        private bool _probeReturnNoCtrl;
        private bool _probingZoom;
        private bool _probeHitZoom;
        private bool _probeReturnZoom;
        private float _nextHookProbeRealtime;
        private bool _panelMouseCaptured;

        // ── Screencap 反射缓存 ──────────────────────────────────
        private bool _scResolved;
        private bool _scAvailable;
        private MethodInfo _scPreCapture;
        private MethodInfo _scPostCapture;
        private MethodInfo _scCaptureRender;
        private MethodInfo _scGetScreenshotDir;
        private Type _scAlphaModeType;
        private object[] _scAlphaValues;

        // ── PNG/JPG 编码器反射缓存（兼容 KK Unity 5.6 与 KKS Unity 2019.4+） ──
        private bool _encoderResolved;
        private MethodInfo _encodeToJpgMethod;
        private bool _encodeToJpgStatic;
        private MethodInfo _encodeToPngMethod;
        private bool _encodeToPngStatic;

        private struct AspectPreset
        {
            public string Label;
            public int RW;
            public int RH;
            public AspectPreset(string label, int rw, int rh)
            {
                Label = label;
                RW = rw;
                RH = rh;
            }
        }

        private static readonly AspectPreset[] LandscapePresets = new AspectPreset[]
        {
            new AspectPreset("4:3", 4, 3),
            new AspectPreset("16:9", 16, 9),
            new AspectPreset("21:9", 21, 9)
        };

        private static readonly AspectPreset[] PortraitPresets = new AspectPreset[]
        {
            new AspectPreset("3:4", 3, 4),
            new AspectPreset("9:16", 9, 16),
            new AspectPreset("9:21", 9, 21)
        };

        private bool IsCompact { get { return _compactMode != null && _compactMode.Value; } }

        private int Lang { get { return _language != null ? Mathf.Clamp(_language.Value, 0, 2) : 0; } }

        private static string TrByLang(int l, string zh, string en, string jp)
        {
            if (l == 1) return en;
            if (l == 2) return jp;
            return zh;
        }

        private string Tr(string zh, string en, string jp)
        {
            return TrByLang(Lang, zh, en, jp);
        }

        private float BaseWidth { get { return IsCompact ? CompactBaseWidth : FullBaseWidth; } }
        private float BaseHeight { get { return IsCompact ? CompactBaseHeight : FullBaseHeight; } }
        private float HeaderRightReservedBase { get { return IsCompact ? 122f : 206f; } }

        private float S
        {
            get
            {
                float userScale = Mathf.Clamp(_uiScale.Value, 0.7f, 2.0f);
                // 高分屏（2K / 4K）自动适当放大，低分屏自动限幅以免超出屏幕
                float dpiBoost = Screen.height > 1150 ? Mathf.Clamp(Screen.height / 1080f, 1.0f, 1.8f) : 1.0f;
                float raw = userScale * dpiBoost;
                float fitW = Screen.width > 100 ? (Screen.width * 0.96f) / BaseWidth : raw;
                float fitH = Screen.height > 100 ? (Screen.height * 0.95f) / BaseHeight : raw;
                return Mathf.Max(0.55f, Mathf.Min(raw, Mathf.Min(fitW, fitH)));
            }
        }

        private float CurrentWindowWidth { get { return BaseWidth * S; } }
        private float CurrentWindowHeight { get { return BaseHeight * S; } }

        private void Awake()
        {
            _hotkeyToggle = Config.Bind<KeyboardShortcut>("热键", "显示/隐藏面板",
                new KeyboardShortcut(KeyCode.F12, KeyCode.LeftControl),
                "打开或关闭快捷比例截图器窗口（避开 F11 截图与 F12 画面旋转）");
            _hotkeyCapture = Config.Bind<KeyboardShortcut>("热键", "后台直接截图",
                new KeyboardShortcut(KeyCode.F12, KeyCode.LeftControl, KeyCode.LeftShift),
                "不弹窗也可直接按本插件当前设定的比例/格式截一张图");

            _showOnStart = Config.Bind<bool>("界面", "启动时显示窗口", false, "游戏/工作室启动时是否直接弹出面板");
            _startupToast = Config.Bind<bool>("界面", "启动时提示热键", true, "启动后在屏幕角落短暂提示打开面板的快捷键");
            _compactMode = Config.Bind<bool>("界面", "精简模式", false, "true=小窗精简模式（只留预览与常用比例/截图），false=大窗完整模式");
            _language = Config.Bind<int>("界面", "界面语言", 0,
                new ConfigDescription("0=简体中文, 1=English, 2=日本語", new AcceptableValueRange<int>(0, 2)));
            _windowPos = Config.Bind<Vector2>("界面", "窗口位置", new Vector2(48f, 48f), "窗口左上角坐标");
            _uiScale = Config.Bind<float>("界面", "界面缩放", 1.0f,
                new ConfigDescription("界面文字与预览窗口缩放倍率", new AcceptableValueRange<float>(0.7f, 2.0f)));
            _useOsDynamicFont = Config.Bind<bool>("界面", "使用系统动态字体", false,
                "默认关闭（使用 Unity 内置安全字体，避免 Unity 5.6 在部分 Win11 字体环境下调用 CreateDynamicFontFromOSFont 闪退）；仅当界面中文显示方框时再尝试开启");

            _targetWidth = Config.Bind<int>("截图", "目标宽度", 2520,
                new ConfigDescription("导出图片宽度（像素）", new AcceptableValueRange<int>(64, 7680)));
            _targetHeight = Config.Bind<int>("截图", "目标高度", 1080,
                new ConfigDescription("导出图片高度（像素）", new AcceptableValueRange<int>(64, 7680)));
            _baseShortSide = Config.Bind<int>("截图", "基准短边", 1080,
                new ConfigDescription("切换预设比例时的短边参考像素", new AcceptableValueRange<int>(360, 4320)));
            _lockRatio = Config.Bind<bool>("截图", "锁定比例", true, "改宽或高时按当前比例自动换算另一边");
            _lockedRatio = Config.Bind<float>("截图", "当前比例值", 21f / 9f,
                new ConfigDescription("宽 / 高 比值", new AcceptableValueRange<float>(0.25f, 4.0f)));
            _supersampling = Config.Bind<int>("截图", "超采样倍率", 1,
                new ConfigDescription("内部渲染超采样倍率（1~4，不影响 F11 配置）", new AcceptableValueRange<int>(1, 4)));
            _exportJpg = Config.Bind<bool>("截图", "导出为 JPG", false, "false=PNG（无损/支持透明），true=JPG");
            _jpgQuality = Config.Bind<int>("截图", "JPG 质量", 95,
                new ConfigDescription("导出 JPG 时的画质（60~100）", new AcceptableValueRange<int>(60, 100)));
            _alphaModeIdx = Config.Bind<int>("截图", "PNG 透明模式", 0,
                new ConfigDescription("0=常规不透明, 1=透明背景(rgAlpha), 2=纯黑抠图(blackout)", new AcceptableValueRange<int>(0, 2)));
            _customSaveDir = Config.Bind<string>("截图", "自定义保存目录", "",
                "留空则自动保存到 Screencap 默认截图目录（通常为 UserData\\cap）");

            _previewMode = Config.Bind<int>("预览", "刷新模式", 0,
                new ConfigDescription("0=智能省性能, 1=实时高刷, 2=手动刷新", new AcceptableValueRange<int>(0, 2)));
            _showGrid = Config.Bind<bool>("预览", "显示三分线", true, "在预览小窗中叠加九宫格三分线与中心十字");
            _showScreenGuide = Config.Bind<bool>("预览", "显示主屏对比框", true, "在预览小窗内标出当前游戏窗口视野范围，对比多出或裁掉的区域");
            _showMainScreenMask = Config.Bind<bool>("预览", "主屏裁切参考框", false, "若当前比例比游戏主屏窄，在主屏上画一条极细的裁切提示框（不进入成图）");

            _enableDebugLog = Config.Bind<bool>("调试", "生成运行日志", false,
                "勾选后将预览与截图每一步状态实时落盘到 KK_QuickScreencap_DebugLog.txt，便于排查卡在渲染或黑屏问题");

            string procName = (Paths.ProcessName ?? "").ToLowerInvariant();
            _isStudioProcess = procName.IndexOf("studio", StringComparison.Ordinal) >= 0;

            _visible = _showOnStart.Value;
            _pos = _windowPos.Value;
            InitRecorder();
            InitPostFx();
            Config.SaveOnConfigSet = false;
            Config.SettingChanged += OnAnyConfigChanged;
            SyncTextFromTarget();
            _statusText = Tr(
                "就绪 · 选比例后点击下方截图，不影响 F11 设置。",
                "Ready · Pick an aspect & shoot (F11 settings untouched).",
                "準備完了 · 比率を選んで撮影（F11設定は変更しません）");

            if (_startupToast.Value)
                _pendingStartupToast = true;

            Logger.LogInfo(string.Format("{0} v{1} 已加载。显示/隐藏：{2} ｜ 快捷截图：{3}",
                PluginName, Version, _hotkeyToggle.Value, _hotkeyCapture.Value));

            if (_enableDebugLog.Value)
            {
                _previewVerboseLeft = 3;
                LogEnvironmentSnapshot("Awake");
            }
        }

        private void SyncTextFromTarget()
        {
            _widthText = _targetWidth.Value.ToString(CultureInfo.InvariantCulture);
            _heightText = _targetHeight.Value.ToString(CultureInfo.InvariantCulture);
            UpdateRatioTextFrom(_targetWidth.Value, _targetHeight.Value);
        }

        private void UpdateRatioTextFrom(int w, int h)
        {
            int g = Gcd(Math.Max(1, w), Math.Max(1, h));
            int rw = w / g;
            int rh = h / g;
            if (rw <= 32 && rh <= 32)
            {
                _ratioWText = rw.ToString(CultureInfo.InvariantCulture);
                _ratioHText = rh.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                float r = (float)w / Mathf.Max(1, h);
                if (r >= 1f)
                {
                    _ratioWText = r.ToString("0.##", CultureInfo.InvariantCulture);
                    _ratioHText = "1";
                }
                else
                {
                    _ratioWText = "1";
                    _ratioHText = (1f / Mathf.Max(0.01f, r)).ToString("0.##", CultureInfo.InvariantCulture);
                }
            }
        }

        private static int Gcd(int a, int b)
        {
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return Math.Max(1, a);
        }

        private void Update()
        {
            try
            {
                if (_hotkeyCapture.Value.IsDown())
                {
                    TriggerCapture();
                }
                else if (_hotkeyToggle.Value.IsDown())
                {
                    _visible = !_visible;
                    if (_visible)
                    {
                        _previewDirty = true;
                        if (_enableDebugLog.Value)
                        {
                            _previewVerboseLeft = 3;
                            if (!_envLoggedOnce) LogEnvironmentSnapshot("PanelOpened");
                        }
                    }
                }

                CheckWatchdogs();
                UpdateRecorder();
                EnsureStudioCameraHook();
                UpdatePanelMouseCapture();
                HandleDrag();
                UpdatePostFxPreviewAnim();
                SchedulePreviewUpdate();
                FlushConfigIfDue(false);
            }
            catch (Exception e)
            {
                Logger.LogError("Update 异常：" + e.Message);
            }
        }

        private void OnAnyConfigChanged(object sender, SettingChangedEventArgs e)
        {
            _configDirty = true;
            _configSaveAtRealtime = Time.realtimeSinceStartup + 0.8f;
        }

        private void FlushConfigIfDue(bool force)
        {
            if (!_configDirty) return;
            if (!force && Time.realtimeSinceStartup < _configSaveAtRealtime) return;
            _configDirty = false;
            try { Config.Save(); } catch { }
        }

        private Camera GetMainCameraCached()
        {
            Camera cam = _cachedMainCam;
            if (cam != null && cam.enabled && cam.gameObject.activeInHierarchy && cam.CompareTag("MainCamera"))
                return cam;

            float now = Time.realtimeSinceStartup;
            if (now < _nextCamLookupRealtime)
                return null;

            _nextCamLookupRealtime = now + 0.25f;
            _cachedMainCam = Camera.main;
            return _cachedMainCam;
        }

        // ── 运行日志与超时保护（v1.2.1） ─────────────────────────
        private string GetDebugLogPath()
        {
            string dir = null;
            string custom = _customSaveDir != null ? _customSaveDir.Value : "";
            if (!string.IsNullOrEmpty(custom))
            {
                try { dir = Path.GetFullPath(custom.Trim()); }
                catch { dir = null; }
            }
            if (string.IsNullOrEmpty(dir) && _scGetScreenshotDir != null)
            {
                try { dir = _scGetScreenshotDir.Invoke(null, null) as string; }
                catch { dir = null; }
            }
            if (string.IsNullOrEmpty(dir))
                dir = Path.Combine(Paths.GameRootPath, Path.Combine("UserData", "cap"));

            try { Directory.CreateDirectory(dir); }
            catch { dir = Paths.PluginPath; }

            return Path.Combine(dir, "KK_QuickScreencap_DebugLog.txt");
        }

        private void WriteDebugLog(string category, string message)
        {
            if (_enableDebugLog == null || !_enableDebugLog.Value) return;
            try
            {
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                string line = string.Format("[{0}] [{1}] {2}", stamp, category, message);
                Logger.LogInfo("[QuickScreencap][DBG] " + line);
                File.AppendAllText(GetDebugLogPath(), line + Environment.NewLine, System.Text.Encoding.UTF8);
            }
            catch { }
        }

        private void LogEnvironmentSnapshot(string trigger)
        {
            if (_enableDebugLog == null || !_enableDebugLog.Value) return;
            _envLoggedOnce = true;
            try
            {
                WriteDebugLog("ENV", "================ Diagnostic Snapshot (" + trigger + ") ================");
                WriteDebugLog("ENV", string.Format("Plugin=v{0}, App={1}, Unity={2}, Process={3}",
                    Version, Application.productName, Application.unityVersion, Paths.ProcessName));
                WriteDebugLog("ENV", string.Format("Screen={0}x{1}, ColorSpace={2}, Gfx={3} ({4}), TimeScale={5}",
                    Screen.width, Screen.height, QualitySettings.activeColorSpace,
                    SystemInfo.graphicsDeviceName, SystemInfo.graphicsDeviceType, Time.timeScale));

                Camera mainCam = Camera.main;
                if (mainCam == null)
                {
                    WriteDebugLog("ENV", "Camera.main = NULL");
                }
                else
                {
                    MonoBehaviour[] mbs = mainCam.GetComponents<MonoBehaviour>();
                    System.Text.StringBuilder compSb = new System.Text.StringBuilder();
                    for (int i = 0; i < mbs.Length; i++)
                    {
                        if (mbs[i] == null) continue;
                        if (compSb.Length > 0) compSb.Append(", ");
                        compSb.Append(mbs[i].GetType().Name);
                        if (!mbs[i].enabled) compSb.Append("(off)");
                    }
                    WriteDebugLog("ENV", string.Format("Camera.main='{0}' enabled={1} active={2} clear={3} mask={4} depth={5} fov={6:F1} hdr={7} rt={8} comps=[{9}]",
                        mainCam.name, mainCam.enabled, mainCam.gameObject.activeInHierarchy,
                        mainCam.clearFlags, mainCam.cullingMask, mainCam.depth, mainCam.fieldOfView,
                        mainCam.allowHDR, mainCam.targetTexture != null ? mainCam.targetTexture.name : "null",
                        compSb.ToString()));
                }

                Camera[] all = Camera.allCameras;
                WriteDebugLog("ENV", "Camera.allCameras count=" + all.Length);
                for (int i = 0; i < all.Length; i++)
                {
                    Camera c = all[i];
                    if (c == null) continue;
                    WriteDebugLog("ENV", string.Format("  Cam[{0}] '{1}' tag='{2}' enabled={3} depth={4} clear={5} rt={6}",
                        i, c.name, c.tag, c.enabled, c.depth, c.clearFlags, c.targetTexture != null ? c.targetTexture.name : "null"));
                }

                EnsureScreencapResolved();
                EnsureEncoderResolved();
                EnsureRecorderEnvInitialized(false);
                WriteDebugLog("ENV", string.Format("HookedStudioCam={0}, Target={1}x{2} SS={3} Format={4} AlphaIdx={5}",
                    _hookedCamCtrl != null, _targetWidth.Value, _targetHeight.Value, _supersampling.Value,
                    _exportJpg.Value ? "JPG" : "PNG", _alphaModeIdx.Value));
                WriteDebugLog("ENV", string.Format("Recorder: FFmpeg={0} ({1}), NVENC={2}(probed={3}), Timeline={4}, VRAM={5}MB, RAM={6}MB, Cores={7}",
                    !string.IsNullOrEmpty(_ffmpegPath) ? _ffmpegPath : "none", _ffmpegSourceTag,
                    _nvencSupported, _nvencProbed, _timelineAvailable,
                    SystemInfo.graphicsMemorySize, SystemInfo.systemMemorySize, SystemInfo.processorCount));
            }
            catch (Exception e)
            {
                WriteDebugLog("ENV", "Snapshot exception: " + e);
            }
        }

        private void CheckWatchdogs()
        {
            float now = Time.realtimeSinceStartup;

            if (_previewRoutineRunning && (now - _previewStartRealtime) > 5.0f)
            {
                WriteDebugLog("WATCHDOG", string.Format("Preview routine stalled >5.0s (elapsed={0:F2}s), resetting _previewRoutineRunning.", now - _previewStartRealtime));
                _previewRoutineRunning = false;
            }

            if (_capturing)
            {
                float elapsed = now - _captureStartRealtime;
                if (_captureStage == "WaitForEndOfFrame" && elapsed > 1.5f)
                {
                    WriteDebugLog("WATCHDOG", string.Format("WaitForEndOfFrame stalled {0:F2}s! Switching to direct fallback capture.", elapsed));
                    int seq = ++_captureSeq;
                    _captureStage = "SyncFallbackRun";
                    RunExecuteCaptureSafe(seq, _targetWidth.Value, _targetHeight.Value, _supersampling.Value,
                        _exportJpg.Value, _jpgQuality.Value, _alphaModeIdx.Value);
                }
                else if (elapsed > 15.0f)
                {
                    WriteDebugLog("WATCHDOG", string.Format("Capture stalled >15s at stage '{0}', resetting _capturing.", _captureStage));
                    _captureSeq++;
                    _capturing = false;
                    _captureStage = "TimedOutReset";
                    _statusText = Tr(
                        "渲染超时（已自动复位），请开启运行日志并把日志发给作者排查。",
                        "Render timed out (auto-reset). Enable Runtime Log to inspect.",
                        "描画がタイムアウトしました（自動リセット済）。ログを有効にして確認してください。");
                }
            }
        }

        private void OpenDebugLogFile()
        {
            try
            {
                string logPath = GetDebugLogPath();
                if (!File.Exists(logPath))
                {
                    File.WriteAllText(logPath,
                        "[KK_QuickScreencap] Debug log initialized at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + Environment.NewLine,
                        System.Text.Encoding.UTF8);
                }
                Process.Start("explorer.exe", "/select,\"" + logPath + "\"");
            }
            catch (Exception e)
            {
                _statusText = Tr("打开日志失败：", "Failed to open log: ", "ログを開けませんでした：") + e.Message;
            }
        }

        // ── CharaStudio 镜头旋转与指针锁定屏蔽 ──────────────────
        private void UpdatePanelMouseCapture()
        {
            if (!_visible || !Input.GetMouseButton(0))
            {
                _panelMouseCaptured = false;
                _fxDraggingCenter = false;
                return;
            }
            if (Input.GetMouseButtonDown(0))
            {
                Vector2 mp = MouseToGui();
                Rect win = new Rect(_pos.x, _pos.y, CurrentWindowWidth, CurrentWindowHeight);
                if (win.Contains(mp))
                    _panelMouseCaptured = true;
            }
        }

        private bool ShouldBlockStudioCamera()
        {
            Vector2 mp = MouseToGui();
            if (_recStateInt != RecIdle && !_visible && _recFloatingPillRect.Contains(mp))
                return true;
            if (!_visible) return false;
            if (_dragging || _fxDraggingCenter || _panelMouseCaptured) return true;
            Rect win = new Rect(_pos.x, _pos.y, CurrentWindowWidth, CurrentWindowHeight);
            return win.Contains(mp);
        }

        private bool WrappedNoCtrlCondition()
        {
            if (_probingNoCtrl)
            {
                _probeHitNoCtrl = true;
                return _probeReturnNoCtrl;
            }
            if (_inNoCtrl) return false;
            if (ShouldBlockStudioCamera()) return true;
            if (_origNoCtrl != null)
            {
                _inNoCtrl = true;
                try { return InvokeNoCtrlChain(_origNoCtrl); }
                catch { }
                finally { _inNoCtrl = false; }
            }
            return false;
        }

        private bool WrappedZoomCondition()
        {
            // CameraControl.LateUpdate()：zoomCondition 返回 false 时屏蔽滚轮缩放，返回 true 时允许缩放
            if (_probingZoom)
            {
                _probeHitZoom = true;
                return _probeReturnZoom;
            }
            if (_inZoom) return true;
            if (ShouldBlockStudioCamera()) return false;
            if (_origZoom != null)
            {
                _inZoom = true;
                try { return InvokeZoomChain(_origZoom); }
                catch { }
                finally { _inZoom = false; }
            }
            return true;
        }

        private static bool InvokeNoCtrlChain(Delegate chain)
        {
            if (chain == null) return false;
            Delegate[] list = chain.GetInvocationList();
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i] == null) continue;
                try
                {
                    object r = list[i].DynamicInvoke(null);
                    if (r is bool && (bool)r) return true;
                }
                catch { }
            }
            return false;
        }

        private static bool InvokeZoomChain(Delegate chain)
        {
            if (chain == null) return true;
            Delegate[] list = chain.GetInvocationList();
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i] == null) continue;
                try
                {
                    object r = list[i].DynamicInvoke(null);
                    if (r is bool && !(bool)r) return false;
                }
                catch { }
            }
            return true;
        }

        private void EnsureStudioCameraHook()
        {
            if (!_isStudioProcess) return;
            try
            {
                if (Time.frameCount < 20) return;

                if (!_studioTypesLookedUp)
                {
                    _studioTypesLookedUp = true;
                    Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < asms.Length; i++)
                    {
                        Type st = asms[i].GetType("Studio.Studio", false);
                        if (st != null)
                        {
                            _studioType = st;
                            _studioInstProp = st.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                            _studioIsInstanceMethod = st.GetMethod("IsInstance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                            _studioCamCtrlProp = st.GetProperty("cameraCtrl", BindingFlags.Public | BindingFlags.Instance);
                            Type ccType = asms[i].GetType("Studio.CameraControl", false);
                            if (ccType != null)
                            {
                                _fiNoCtrlCondition = ccType.GetField("noCtrlCondition", BindingFlags.Public | BindingFlags.Instance);
                                _fiZoomCondition = ccType.GetField("zoomCondition", BindingFlags.Public | BindingFlags.Instance);
                                _noCtrlDelegateType = ccType.GetNestedType("NoCtrlFunc", BindingFlags.Public | BindingFlags.NonPublic);
                            }
                            if (_noCtrlDelegateType != null)
                            {
                                MethodInfo miNo = typeof(QuickScreencapPlugin).GetMethod("WrappedNoCtrlCondition", BindingFlags.Instance | BindingFlags.NonPublic);
                                MethodInfo miZoom = typeof(QuickScreencapPlugin).GetMethod("WrappedZoomCondition", BindingFlags.Instance | BindingFlags.NonPublic);
                                _wrappedNoCtrl = Delegate.CreateDelegate(_noCtrlDelegateType, this, miNo);
                                _wrappedZoom = Delegate.CreateDelegate(_noCtrlDelegateType, this, miZoom);
                            }
                            break;
                        }
                    }
                }

                if (_studioInstProp == null || _studioCamCtrlProp == null || _fiNoCtrlCondition == null || _wrappedNoCtrl == null)
                    return;

                if (_studioIsInstanceMethod != null)
                {
                    object hasInst = _studioIsInstanceMethod.Invoke(null, null);
                    if (!(hasInst is bool) || !(bool)hasInst) return;
                }

                object studioInst = _studioInstProp.GetValue(null, null);
                if (studioInst == null) return;
                object camCtrl = _studioCamCtrlProp.GetValue(studioInst, null);
                if (camCtrl == null) return;

                if (!object.ReferenceEquals(_hookedCamCtrl, camCtrl))
                {
                    _hookedCamCtrl = camCtrl;
                    _origNoCtrl = null;
                    _origZoom = null;
                    _lastAcceptedNoCtrl = null;
                    _lastAcceptedZoom = null;
                    _nextHookProbeRealtime = 0f;
                }

                Delegate curNo = _fiNoCtrlCondition.GetValue(camCtrl) as Delegate;
                Delegate curZoom = (_fiZoomCondition != null && _wrappedZoom != null)
                    ? (_fiZoomCondition.GetValue(camCtrl) as Delegate)
                    : null;

                bool noOk = object.ReferenceEquals(curNo, _wrappedNoCtrl)
                    || (curNo != null && object.ReferenceEquals(curNo, _lastAcceptedNoCtrl));
                bool zoomOk = (_fiZoomCondition == null || _wrappedZoom == null)
                    || object.ReferenceEquals(curZoom, _wrappedZoom)
                    || (curZoom != null && object.ReferenceEquals(curZoom, _lastAcceptedZoom));

                if (noOk && zoomOk) return;

                float now = Time.realtimeSinceStartup;
                if (now < _nextHookProbeRealtime) return;
                _nextHookProbeRealtime = now + 0.25f;

                if (!noOk)
                    ReconcileNoCtrlHook(camCtrl, curNo);
                if (!zoomOk)
                    ReconcileZoomHook(camCtrl, curZoom);
            }
            catch (Exception e)
            {
                if (_studioHookWarned == false)
                {
                    _studioHookWarned = true;
                    Logger.LogWarning("工作室镜头兼容挂载跳过：" + e.Message);
                }
            }
        }

        private void ReconcileNoCtrlHook(object camCtrl, Delegate curNo)
        {
            Delegate cleaned = curNo != null ? Delegate.RemoveAll(curNo, _wrappedNoCtrl) : null;
            if (cleaned == null)
            {
                _origNoCtrl = null;
                _fiNoCtrlCondition.SetValue(camCtrl, _wrappedNoCtrl);
                _lastAcceptedNoCtrl = _wrappedNoCtrl;
                return;
            }

            bool hit = false;
            bool rFalse = false;
            bool rTrue = false;
            _probingNoCtrl = true;
            try
            {
                _probeHitNoCtrl = false;
                _probeReturnNoCtrl = false;
                object o0 = cleaned.DynamicInvoke(null);
                rFalse = (o0 is bool) && (bool)o0;
                hit = _probeHitNoCtrl;
                if (hit)
                {
                    _probeReturnNoCtrl = true;
                    object o1 = cleaned.DynamicInvoke(null);
                    rTrue = (o1 is bool) && (bool)o1;
                }
            }
            catch
            {
                // 探测异常时不冒险二次包壳，保留当前链防递归崩溃
                _lastAcceptedNoCtrl = curNo;
                return;
            }
            finally
            {
                _probingNoCtrl = false;
            }

            if (hit)
            {
                // 已在调用链中，绝不二次套娃避免 StackOverflowException
                _lastAcceptedNoCtrl = curNo;
                return;
            }

            // 其它插件当前正在短路拦截（返回 true），下一轮空闲时再复测
            if (rFalse) return;

            _origNoCtrl = cleaned;
            _fiNoCtrlCondition.SetValue(camCtrl, _wrappedNoCtrl);
            _lastAcceptedNoCtrl = _wrappedNoCtrl;
        }

        private void ReconcileZoomHook(object camCtrl, Delegate curZoom)
        {
            Delegate cleaned = curZoom != null ? Delegate.RemoveAll(curZoom, _wrappedZoom) : null;
            if (cleaned == null)
            {
                _origZoom = null;
                _fiZoomCondition.SetValue(camCtrl, _wrappedZoom);
                _lastAcceptedZoom = _wrappedZoom;
                return;
            }

            bool hit = false;
            bool rTrue = true;
            _probingZoom = true;
            try
            {
                _probeHitZoom = false;
                _probeReturnZoom = true;
                object o0 = cleaned.DynamicInvoke(null);
                rTrue = !(o0 is bool) || (bool)o0;
                hit = _probeHitZoom;
                if (hit)
                {
                    _probeReturnZoom = false;
                    cleaned.DynamicInvoke(null);
                }
            }
            catch
            {
                _lastAcceptedZoom = curZoom;
                return;
            }
            finally
            {
                _probingZoom = false;
            }

            if (hit)
            {
                _lastAcceptedZoom = curZoom;
                return;
            }

            // 其它插件当前正在短路拦截滚轮（返回 false），下一轮空闲时再复测
            if (!rTrue) return;

            _origZoom = cleaned;
            _fiZoomCondition.SetValue(camCtrl, _wrappedZoom);
            _lastAcceptedZoom = _wrappedZoom;
        }

        private bool _studioHookWarned;

        // ── 窗口拖动与边缘钳位 ──────────────────────────────────
        private static Vector2 MouseToGui()
        {
            return new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        }

        private Rect TitleBarRect
        {
            get
            {
                float s = S;
                float w = Mathf.Max(60f, CurrentWindowWidth - HeaderRightReservedBase * s);
                return new Rect(_pos.x, _pos.y, w, HeaderBaseHeight * s);
            }
        }

        private void ClampWindowPos()
        {
            float w = CurrentWindowWidth;
            float h = CurrentWindowHeight;
            _pos = new Vector2(
                Mathf.Clamp(_pos.x, 0f, Mathf.Max(0f, Screen.width - w)),
                Mathf.Clamp(_pos.y, 0f, Mathf.Max(0f, Screen.height - h)));
        }

        private void ToggleWindowMode()
        {
            _compactMode.Value = !_compactMode.Value;
            _styleScale = -1f;
            ClampWindowPos();
            _windowPos.Value = _pos;
            _previewDirty = true;
        }

        private void HandleDrag()
        {
            if (!_visible) { _dragging = false; return; }

            if (!_dragging)
            {
                if (Input.GetMouseButtonDown(0))
                {
                    Vector2 mp = MouseToGui();
                    if (TitleBarRect.Contains(mp))
                    {
                        _dragging = true;
                        _dragOffset = mp - _pos;
                    }
                }
                return;
            }

            if (Input.GetMouseButton(0))
            {
                Vector2 mp = MouseToGui();
                float w = CurrentWindowWidth;
                float h = CurrentWindowHeight;
                _pos = new Vector2(
                    Mathf.Clamp(mp.x - _dragOffset.x, 0f, Mathf.Max(0f, Screen.width - w)),
                    Mathf.Clamp(mp.y - _dragOffset.y, 0f, Mathf.Max(0f, Screen.height - h)));
            }
            else
            {
                _dragging = false;
                _windowPos.Value = _pos;
            }
        }

        // ── 实时比例小窗预览调度 ────────────────────────────────
        private void SchedulePreviewUpdate()
        {
            if (!_visible || _capturing || _recStateInt != RecIdle || _previewRoutineRunning) return;

            int mode = _previewMode.Value;
            if (!_previewDirty && mode == 2) return;

            Camera cam = GetMainCameraCached();
            if (cam == null) return;

            bool camMoved = false;
            if (!_hasCamSnapshot)
            {
                camMoved = true;
            }
            else
            {
                if ((cam.transform.position - _lastCamPos).sqrMagnitude > 1e-7f ||
                    Quaternion.Angle(cam.transform.rotation, _lastCamRot) > 0.02f ||
                    Mathf.Abs(cam.fieldOfView - _lastCamFov) > 0.01f)
                {
                    camMoved = true;
                }
            }

            if (!camMoved && !_previewDirty && mode == 0 && Time.realtimeSinceStartup < _nextPreviewAt + 0.45f)
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            bool shouldRender = false;

            if (_previewDirty)
            {
                shouldRender = true;
            }
            else if (mode == 1) // 实时
            {
                shouldRender = true;
            }
            else if (mode == 0) // 智能
            {
                if (camMoved && now >= _nextPreviewAt)
                    shouldRender = true;
                else if (now >= _nextPreviewAt + 0.45f) // 静止时约 2 FPS，动画或摆动作也能跟上
                    shouldRender = true;
            }

            if (!shouldRender) return;

            _previewDirty = false;
            _nextPreviewAt = now + (camMoved ? 0.07f : 0.15f);
            _lastCamPos = cam.transform.position;
            _lastCamRot = cam.transform.rotation;
            _lastCamFov = cam.fieldOfView;
            _hasCamSnapshot = true;

            _previewRoutineRunning = true;
            _previewStartRealtime = now;
            if (_previewVerboseLeft > 0)
                WriteDebugLog("PREVIEW", string.Format("Schedule coroutine target={0}x{1}, cam={2}, camMoved={3}, mode={4}",
                    _targetWidth.Value, _targetHeight.Value, cam.name, camMoved, mode));
            StartCoroutine(RenderPreviewAtEndOfFrame());
        }

        private void EnsurePreviewRt(int targetW, int targetH)
        {
            float aspect = Mathf.Clamp((float)targetW / Mathf.Max(1, targetH), 0.2f, 5.0f);
            int maxSide = IsCompact ? 384 : 520;
            int pw, ph;
            if (aspect >= 1f)
            {
                pw = maxSide;
                ph = Mathf.Max(48, Mathf.RoundToInt(maxSide / aspect));
            }
            else
            {
                ph = maxSide;
                pw = Mathf.Max(48, Mathf.RoundToInt(maxSide * aspect));
            }

            if (_previewRt != null && _previewTex != null && _previewRtW == pw && _previewRtH == ph && _previewRt.IsCreated())
                return;

            ReleasePreviewRt();
            _previewRt = new RenderTexture(pw, ph, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
            _previewRt.name = "KK_QuickScreencap_PreviewRT";
            _previewRt.hideFlags = HideFlags.HideAndDontSave;
            _previewRt.Create();

            // linear=true：CharaStudio 运行在 Linear 色彩空间，IMGUI DrawTexture 若读 sRGB 纹理会额外做一次 ^2.2 压暗；
            // 用 linear=true 直接按原始 sRGB 像素显示，预览亮度与主视口及导出 PNG 完全一致。
            _previewTex = new Texture2D(pw, ph, TextureFormat.RGB24, false, true);
            _previewTex.name = "KK_QuickScreencap_PreviewTex";
            _previewTex.hideFlags = HideFlags.HideAndDontSave;
            _previewTex.filterMode = FilterMode.Bilinear;
            _previewTex.wrapMode = TextureWrapMode.Clamp;

            _previewRtW = pw;
            _previewRtH = ph;
        }

        private void ReleasePreviewRt()
        {
            if (_previewRt != null)
            {
                try { _previewRt.Release(); } catch { }
                try { Destroy(_previewRt); } catch { }
                _previewRt = null;
            }
            if (_previewTex != null)
            {
                try { Destroy(_previewTex); } catch { }
                _previewTex = null;
            }
            _previewRtW = 0;
            _previewRtH = 0;
            if (_previewFxWorkspace != null) _previewFxWorkspace.Clear();
        }

        private IEnumerator RenderPreviewAtEndOfFrame()
        {
            yield return new WaitForEndOfFrame();
            bool verbose = _previewVerboseLeft > 0;
            if (verbose) _previewVerboseLeft--;

            try
            {
                if (_visible && !_capturing)
                {
                    Camera cam = GetMainCameraCached();
                    if (cam == null)
                    {
                        if (verbose) WriteDebugLog("PREVIEW", "WaitForEndOfFrame resumed but Camera.main is null.");
                    }
                    else
                    {
                        EnsurePreviewRt(_targetWidth.Value, _targetHeight.Value);
                        if (_previewRt != null && _previewTex != null)
                        {
                            if (verbose)
                                WriteDebugLog("PREVIEW", string.Format("Rendering cam='{0}' -> RT {1}x{2} created={3} sRGB={4}",
                                    cam.name, _previewRtW, _previewRtH, _previewRt.IsCreated(), _previewRt.sRGB));

                            RenderTexture prevActive = RenderTexture.active;
                            RenderTexture prevTarget = cam.targetTexture;
                            Rect prevRect = cam.rect;
                            try
                            {
                                RenderTexture.active = _previewRt;
                                cam.targetTexture = _previewRt;
                                cam.rect = new Rect(0f, 0f, 1f, 1f);
                                cam.Render();

                                RenderTexture.active = _previewRt;
                                _previewTex.ReadPixels(new Rect(0f, 0f, _previewRtW, _previewRtH), 0, 0, false);
                                if (HasActivePostFx() && !_fxCompareOriginal)
                                {
                                    PostFxParams fxSnap = CapturePostFxParams();
                                    float animSec = _fxPreviewAnimPlaying ? ((Time.realtimeSinceStartup - _fxPreviewAnimStart) % 4.0f) : 0f;
                                    if (_previewFxWorkspace == null) _previewFxWorkspace = new PostFxWorkspace();
                                    ApplyPostFxToTexture2D(_previewTex, 3, fxSnap, animSec, _fxPreviewAnimPlaying, _previewFxWorkspace);
                                }
                                _previewTex.Apply(false, false);

                                if (verbose)
                                {
                                    Color c = _previewTex.GetPixel(_previewRtW / 2, _previewRtH / 2);
                                    Color cCorner = _previewTex.GetPixel(2, 2);
                                    WriteDebugLog("PREVIEW", string.Format("ReadPixels OK. centerRGB=({0:F3},{1:F3},{2:F3}) cornerRGB=({3:F3},{4:F3},{5:F3})",
                                        c.r, c.g, c.b, cCorner.r, cCorner.g, cCorner.b));
                                }
                            }
                            finally
                            {
                                cam.rect = prevRect;
                                cam.targetTexture = prevTarget;
                                RenderTexture.active = prevActive;
                            }
                        }
                        else if (verbose)
                        {
                            WriteDebugLog("PREVIEW", "EnsurePreviewRt left _previewRt or _previewTex null.");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning("预览渲染异常：" + e.Message);
                WriteDebugLog("PREVIEW", "Exception: " + e);
            }
            finally
            {
                _previewRoutineRunning = false;
            }
        }

        // ── 比例与分辨率控制 ────────────────────────────────────
        private void SetPresetRatio(int rw, int rh)
        {
            float ratio = (float)rw / Mathf.Max(1, rh);
            _lockedRatio.Value = ratio;

            int baseSide = Mathf.Clamp(_baseShortSide.Value, 360, 4320);
            int w, h;
            if (ratio >= 1f)
            {
                h = baseSide;
                w = MakeEven(Mathf.RoundToInt(baseSide * ratio));
            }
            else
            {
                w = baseSide;
                h = MakeEven(Mathf.RoundToInt(baseSide / ratio));
            }
            ApplyDimensions(w, h, false);
            _ratioWText = rw.ToString(CultureInfo.InvariantCulture);
            _ratioHText = rh.ToString(CultureInfo.InvariantCulture);
        }

        private void SetCustomRatio(float rw, float rh)
        {
            if (rw <= 0.01f || rh <= 0.01f) return;
            float ratio = Mathf.Clamp(rw / rh, 0.25f, 4.0f);
            _lockedRatio.Value = ratio;

            int baseSide = Mathf.Clamp(_baseShortSide.Value, 360, 4320);
            int w, h;
            if (ratio >= 1f)
            {
                h = baseSide;
                w = MakeEven(Mathf.RoundToInt(baseSide * ratio));
            }
            else
            {
                w = baseSide;
                h = MakeEven(Mathf.RoundToInt(baseSide / ratio));
            }
            ApplyDimensions(w, h, false);
        }

        private void SetBaseShortSide(int baseSide)
        {
            _baseShortSide.Value = Mathf.Clamp(baseSide, 360, 4320);
            float ratio = Mathf.Clamp(_lockedRatio.Value, 0.25f, 4.0f);
            int w, h;
            if (ratio >= 1f)
            {
                h = _baseShortSide.Value;
                w = MakeEven(Mathf.RoundToInt(h * ratio));
            }
            else
            {
                w = _baseShortSide.Value;
                h = MakeEven(Mathf.RoundToInt(w / ratio));
            }
            ApplyDimensions(w, h, false);
        }

        private void SwapWidthHeight()
        {
            int w = _targetHeight.Value;
            int h = _targetWidth.Value;
            _lockedRatio.Value = Mathf.Clamp((float)w / Mathf.Max(1, h), 0.25f, 4.0f);
            ApplyDimensions(w, h, true);
        }

        private void ApplyDimensions(int w, int h, bool refreshRatioText)
        {
            w = Mathf.Clamp(w, 64, 7680);
            h = Mathf.Clamp(h, 64, 7680);
            _targetWidth.Value = w;
            _targetHeight.Value = h;
            _lockedRatio.Value = Mathf.Clamp((float)w / h, 0.25f, 4.0f);
            _baseShortSide.Value = Mathf.Clamp(Math.Min(w, h), 360, 4320);

            _widthText = w.ToString(CultureInfo.InvariantCulture);
            _heightText = h.ToString(CultureInfo.InvariantCulture);
            if (refreshRatioText)
                UpdateRatioTextFrom(w, h);

            _previewDirty = true;
        }

        private void TryApplyTypedDimensions(bool editedWidth)
        {
            int w, h;
            if (!int.TryParse(_widthText, out w)) w = _targetWidth.Value;
            if (!int.TryParse(_heightText, out h)) h = _targetHeight.Value;
            w = Mathf.Clamp(w, 64, 7680);
            h = Mathf.Clamp(h, 64, 7680);

            if (_lockRatio.Value)
            {
                float ratio = Mathf.Clamp(_lockedRatio.Value, 0.25f, 4.0f);
                if (editedWidth)
                    h = Mathf.Clamp(MakeEven(Mathf.RoundToInt(w / ratio)), 64, 7680);
                else
                    w = Mathf.Clamp(MakeEven(Mathf.RoundToInt(h * ratio)), 64, 7680);
                ApplyDimensions(w, h, false);
            }
            else
            {
                ApplyDimensions(w, h, true);
            }
        }

        private static int MakeEven(int v)
        {
            if (v < 64) return 64;
            return (v & 1) == 1 ? v + 1 : v;
        }

        // ── Screencap 反射与截图执行 ────────────────────────────
        private void EnsureScreencapResolved()
        {
            if (_scResolved) return;
            _scResolved = true;

            try
            {
                Assembly scAsm = null;
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    Type t = asms[i].GetType("Screencap.ScreenshotManager", false);
                    if (t != null) { scAsm = asms[i]; break; }
                }
                if (scAsm == null)
                {
                    WriteDebugLog("SC", "Screencap.ScreenshotManager NOT found in loaded assemblies (" + asms.Length + "). Will use CaptureFallback.");
                    return;
                }

                WriteDebugLog("SC", "Found Screencap assembly: " + scAsm.FullName);

                Type sm = scAsm.GetType("Screencap.ScreenshotManager", false);
                Type alpha = scAsm.GetType("Screencap.AlphaMode", false);
                if (sm == null || alpha == null || !alpha.IsEnum)
                {
                    WriteDebugLog("SC", string.Format("Screencap types incomplete: sm={0}, alpha={1}", sm != null, alpha != null));
                    return;
                }

                _scPreCapture = sm.GetMethod("FirePreCapture", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                _scPostCapture = sm.GetMethod("FirePostCapture", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);

                Type nullableInt = typeof(int?);
                Type nullableAlpha = typeof(Nullable<>).MakeGenericType(alpha);
                _scCaptureRender = sm.GetMethod("CaptureRender", BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { nullableInt, nullableInt, nullableInt, nullableAlpha }, null);

                if (_scCaptureRender == null)
                {
                    MethodInfo[] allSmMethods = sm.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                    System.Text.StringBuilder sigSb = new System.Text.StringBuilder();
                    for (int i = 0; i < allSmMethods.Length; i++)
                    {
                        if (allSmMethods[i].Name.IndexOf("Capture", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (sigSb.Length > 0) sigSb.Append(" | ");
                            ParameterInfo[] ps = allSmMethods[i].GetParameters();
                            sigSb.Append(allSmMethods[i].Name).Append("(");
                            for (int p = 0; p < ps.Length; p++)
                            {
                                if (p > 0) sigSb.Append(", ");
                                sigSb.Append(ps[p].ParameterType.Name);
                            }
                            sigSb.Append(")");
                        }
                    }
                    WriteDebugLog("SC", "4-arg CaptureRender not found. Capture* methods: " + sigSb.ToString());
                }

                PropertyInfo dirProp = sm.GetProperty("ScreenshotDir", BindingFlags.Public | BindingFlags.Static);
                if (dirProp != null) _scGetScreenshotDir = dirProp.GetGetMethod(true);

                _scAlphaModeType = alpha;
                _scAlphaValues = new object[3];
                _scAlphaValues[0] = Enum.Parse(alpha, "None");
                _scAlphaValues[1] = Enum.IsDefined(alpha, "rgAlpha") ? Enum.Parse(alpha, "rgAlpha") : _scAlphaValues[0];
                _scAlphaValues[2] = Enum.IsDefined(alpha, "blackout") ? Enum.Parse(alpha, "blackout") : _scAlphaValues[0];

                _scAvailable = (_scPreCapture != null && _scPostCapture != null && _scCaptureRender != null);
                WriteDebugLog("SC", string.Format("Resolved: scAvailable={0}, pre={1}, post={2}, capRender={3}, dirProp={4}",
                    _scAvailable, _scPreCapture != null, _scPostCapture != null, _scCaptureRender != null, _scGetScreenshotDir != null));
            }
            catch (Exception e)
            {
                Logger.LogWarning("检测 Screencap 接口失败，将使用备用直出截图路径：" + e.Message);
                WriteDebugLog("SC", "Resolve exception: " + e);
                _scAvailable = false;
            }
        }

        private string ResolveSaveDir()
        {
            string custom = _customSaveDir.Value;
            if (!string.IsNullOrEmpty(custom))
            {
                try { return Path.GetFullPath(custom.Trim()); }
                catch { }
            }

            EnsureScreencapResolved();
            if (_scGetScreenshotDir != null)
            {
                try
                {
                    string dir = _scGetScreenshotDir.Invoke(null, null) as string;
                    if (!string.IsNullOrEmpty(dir)) return dir;
                }
                catch { }
            }

            return Path.Combine(Paths.GameRootPath, Path.Combine("UserData", "cap"));
        }

        private string BuildOutputPath(int w, int h, bool isJpg)
        {
            string dir = ResolveSaveDir();
            Directory.CreateDirectory(dir);

            string ext = isJpg ? "jpg" : "png";
            string stamp = DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture);
            string baseName = string.Format("QuickCap_{0}x{1}_{2}", w, h, stamp);
            string path = Path.Combine(dir, baseName + "." + ext);
            int idx = 1;
            while (File.Exists(path) && idx < 100)
            {
                path = Path.Combine(dir, string.Format("{0}_{1}.{2}", baseName, idx, ext));
                idx++;
            }
            return path;
        }

        private void TriggerCapture()
        {
            if (_recStateInt != RecIdle)
            {
                _statusText = Tr("正在录制视频/GIF，请先停止录制再截图。", "Recording in progress. Stop recording before snapshot.", "録画中です。停止してから撮影してください。");
                return;
            }
            if (_capturing)
            {
                WriteDebugLog("CAPTURE", string.Format("Ignored click: already _capturing=true (stage={0}, elapsed={1:F2}s)",
                    _captureStage, Time.realtimeSinceStartup - _captureStartRealtime));
                _statusText = Tr("正在渲染导出中，请稍候…", "Rendering screenshot, please wait...", "書き出し中です。少々お待ちください…");
                return;
            }
            if (Camera.main == null)
            {
                WriteDebugLog("CAPTURE", "Aborted: Camera.main is NULL.");
                _statusText = Tr("当前画面未找到主摄像机，无法截图。", "Main camera not found.", "メインカメラが見つかりません。");
                return;
            }

            int w = _targetWidth.Value;
            int h = _targetHeight.Value;
            int ss = _supersampling.Value;
            long totalPixels = (long)w * h * ss * ss;
            if (totalPixels > 100000000L)
            {
                _statusText = string.Format(
                    Tr("渲染像素过大（{0}×{1}×{2}²），请调低分辨率或超采样以免爆显存。",
                       "Resolution too large ({0}x{1}x{2}^2). Lower size or SS.",
                       "画素数が大きすぎます（{0}×{1}×{2}²）。解像度か倍率を下げてください。"),
                    w, h, ss);
                return;
            }

            if (_enableDebugLog.Value && !_envLoggedOnce)
                LogEnvironmentSnapshot("FirstCapture");

            int seq = ++_captureSeq;
            _capturing = true;
            _captureStartRealtime = Time.realtimeSinceStartup;
            _captureStage = "WaitForEndOfFrame";
            _statusText = string.Format(Tr("正在渲染 {0}×{1}（{2}x）…", "Rendering {0}x{1} ({2}x)...", "描画中 {0}×{1} ({2}x)…"), w, h, ss);

            WriteDebugLog("CAPTURE", string.Format("Trigger seq={0}: {1}x{2} SS={3} fmt={4} jpgQ={5} alpha={6} enabled={7} active={8}",
                seq, w, h, ss, _exportJpg.Value ? "JPG" : "PNG", _jpgQuality.Value, _alphaModeIdx.Value,
                this.enabled, this.gameObject.activeInHierarchy));

            StartCoroutine(CaptureCoroutine(seq, w, h, ss, _exportJpg.Value, _jpgQuality.Value, _alphaModeIdx.Value));
        }

        private IEnumerator CaptureCoroutine(int seq, int w, int h, int ss, bool isJpg, int jpgQuality, int alphaIdx)
        {
            WriteDebugLog("CAPTURE", string.Format("seq={0} coroutine started, yielding WaitForEndOfFrame...", seq));
            yield return new WaitForEndOfFrame();

            if (seq != _captureSeq || !_capturing)
            {
                WriteDebugLog("CAPTURE", string.Format("seq={0} woke up stale (curSeq={1}, _capturing={2}), skipping.", seq, _captureSeq, _capturing));
                yield break;
            }

            WriteDebugLog("CAPTURE", string.Format("seq={0} resumed after WaitForEndOfFrame (wait={1:F0}ms).",
                seq, (Time.realtimeSinceStartup - _captureStartRealtime) * 1000f));
            RunExecuteCaptureSafe(seq, w, h, ss, isJpg, jpgQuality, alphaIdx);
        }

        private void RunExecuteCaptureSafe(int seq, int w, int h, int ss, bool isJpg, int jpgQuality, int alphaIdx)
        {
            try
            {
                ExecuteCaptureCore(seq, w, h, ss, isJpg, jpgQuality, alphaIdx);
            }
            catch (Exception e)
            {
                Exception root = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                _statusText = Tr("截图失败：", "Capture failed: ", "撮影失敗：") + root.Message;
                Logger.LogError("[QuickScreencap] 外层截图异常（stage=" + _captureStage + "）：" + root);
                WriteDebugLog("CAPTURE", "OUTER EXCEPTION at stage '" + _captureStage + "': " + root);
            }
            finally
            {
                if (_capturing && seq == _captureSeq)
                {
                    _captureStage = "Idle";
                    _capturing = false;
                    _previewDirty = true;
                }
            }
        }

        private void EnsureEncoderResolved()
        {
            if (_encoderResolved) return;
            _encoderResolved = true;

            Type imgConv = null;
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    Type t = asms[i].GetType("UnityEngine.ImageConversion", false);
                    if (t != null) { imgConv = t; break; }
                }
                if (imgConv == null)
                    imgConv = Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule", false);
                if (imgConv == null)
                    imgConv = Type.GetType("UnityEngine.ImageConversion, UnityEngine", false);
            }
            catch { }

            if (imgConv != null)
            {
                _encodeToJpgMethod = imgConv.GetMethod("EncodeToJPG", BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(Texture2D), typeof(int) }, null);
                _encodeToJpgStatic = (_encodeToJpgMethod != null);

                _encodeToPngMethod = imgConv.GetMethod("EncodeToPNG", BindingFlags.Public | BindingFlags.Static, null,
                    new Type[] { typeof(Texture2D) }, null);
                _encodeToPngStatic = (_encodeToPngMethod != null);
            }

            if (_encodeToJpgMethod == null)
            {
                _encodeToJpgMethod = typeof(Texture2D).GetMethod("EncodeToJPG", BindingFlags.Public | BindingFlags.Instance, null,
                    new Type[] { typeof(int) }, null);
                _encodeToJpgStatic = false;
            }
            if (_encodeToPngMethod == null)
            {
                _encodeToPngMethod = typeof(Texture2D).GetMethod("EncodeToPNG", BindingFlags.Public | BindingFlags.Instance, null,
                    Type.EmptyTypes, null);
                _encodeToPngStatic = false;
            }

            WriteDebugLog("ENCODE", string.Format("Encoder resolved: imgConv={0}, jpg={1}(static={2}), png={3}(static={4})",
                imgConv != null ? imgConv.Assembly.FullName : "null",
                _encodeToJpgMethod != null, _encodeToJpgStatic,
                _encodeToPngMethod != null, _encodeToPngStatic));
        }

        private byte[] EncodeTextureBytes(Texture2D tex, bool isJpg, int jpgQuality)
        {
            EnsureEncoderResolved();
            if (isJpg)
            {
                if (_encodeToJpgMethod == null)
                    throw new MissingMethodException("Texture2D.EncodeToJPG / ImageConversion.EncodeToJPG not found.");
                int q = Mathf.Clamp(jpgQuality, 1, 100);
                return (byte[])(_encodeToJpgStatic
                    ? _encodeToJpgMethod.Invoke(null, new object[] { tex, q })
                    : _encodeToJpgMethod.Invoke(tex, new object[] { q }));
            }
            else
            {
                if (_encodeToPngMethod == null)
                    throw new MissingMethodException("Texture2D.EncodeToPNG / ImageConversion.EncodeToPNG not found.");
                return (byte[])(_encodeToPngStatic
                    ? _encodeToPngMethod.Invoke(null, new object[] { tex })
                    : _encodeToPngMethod.Invoke(tex, null));
            }
        }

        private void ExecuteCaptureCore(int seq, int w, int h, int ss, bool isJpg, int jpgQuality, int alphaIdx)
        {
            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevActive = null;
            bool hasPrevActive = false;
            bool preFired = false;
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                _captureStage = "ResolveScreencap";
                EnsureScreencapResolved();
                EnsureEncoderResolved();
                prevActive = RenderTexture.active;
                hasPrevActive = true;

                int effectiveAlpha = isJpg ? 0 : Mathf.Clamp(alphaIdx, 0, 2);

                if (_scAvailable)
                {
                    _captureStage = "FirePreCapture";
                    WriteDebugLog("CAPTURE", "Calling Screencap.FirePreCapture()");
                    _scPreCapture.Invoke(null, null);
                    preFired = true;

                    _captureStage = "Screencap.CaptureRender";
                    object alphaObj = _scAlphaValues[effectiveAlpha];
                    WriteDebugLog("CAPTURE", string.Format("Calling Screencap.CaptureRender({0}, {1}, {2}, {3})", w, h, ss, alphaObj));
                    rt = _scCaptureRender.Invoke(null, new object[] { (int?)w, (int?)h, (int?)ss, alphaObj }) as RenderTexture;
                }
                else
                {
                    _captureStage = "CaptureFallback";
                    WriteDebugLog("CAPTURE", string.Format("Calling CaptureFallback({0}, {1})", w, h));
                    rt = CaptureFallback(w, h);
                }

                if (rt == null)
                    throw new InvalidOperationException("渲染返回空纹理（RenderTexture 为 null）。");

                WriteDebugLog("CAPTURE", string.Format("Render returned RT {0}x{1} fmt={2} sRGB={3} created={4}",
                    rt.width, rt.height, rt.format, rt.sRGB, rt.IsCreated()));

                _captureStage = "ReadPixels";
                RenderTexture.active = rt;
                TextureFormat fmt = isJpg ? TextureFormat.RGB24 : TextureFormat.RGBA32;
                tex = new Texture2D(rt.width, rt.height, fmt, false);
                tex.hideFlags = HideFlags.HideAndDontSave;
                tex.ReadPixels(new Rect(0f, 0f, rt.width, rt.height), 0, 0);

                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
                rt = null;

                if (HasActivePostFx())
                {
                    _captureStage = "PostFx";
                    PostFxParams fxSnap = CapturePostFxParams();
                    int fxCh = isJpg ? 3 : 4;
                    ApplyPostFxToTexture2D(tex, fxCh, fxSnap, 0f, false, null);
                    WriteDebugLog("CAPTURE", "PostFx applied (ch=" + fxCh + ").");
                }
                tex.Apply(false, false);

                _captureStage = "Encode";
                WriteDebugLog("CAPTURE", "ReadPixels OK. Encoding " + (isJpg ? ("JPG q=" + jpgQuality) : "PNG"));
                byte[] bytes = EncodeTextureBytes(tex, isJpg, jpgQuality);
                DestroyImmediate(tex);
                tex = null;
                WriteDebugLog("CAPTURE", string.Format("Encode OK ({0} bytes).", bytes != null ? bytes.Length : -1));

                _captureStage = "WriteFile";
                string outPath = BuildOutputPath(w, h, isJpg);
                WriteDebugLog("CAPTURE", "Writing file: " + outPath);
                File.WriteAllBytes(outPath, bytes);
                sw.Stop();

                _lastSavedPath = outPath;
                double kb = bytes.Length / 1024.0;
                string sizeStr = kb >= 1024.0
                    ? string.Format("{0:F2} MB", kb / 1024.0)
                    : string.Format("{0:F0} KB", kb);

                _statusText = string.Format(Tr("已保存：{0}（{1}，{2} ms）", "Saved: {0} ({1}, {2} ms)", "保存完了：{0}（{1}, {2} ms）"),
                    Path.GetFileName(outPath), sizeStr, sw.ElapsedMilliseconds);
                Logger.LogInfo(string.Format("[QuickScreencap] {0}x{1} SS={2} {3} → {4} ({5}, {6}ms)",
                    w, h, ss, isJpg ? "JPG" : "PNG", outPath, sizeStr, sw.ElapsedMilliseconds));
                WriteDebugLog("CAPTURE", string.Format("Done seq={0} in {1} ms -> {2}", seq, sw.ElapsedMilliseconds, outPath));

                ShowToast(Tr("比例截图已保存", "Quick Screencap Saved", "スクリーンショット保存完了"),
                    Path.GetFileName(outPath) + "  (" + w + "×" + h + ", " + sizeStr + ")", 4.0f);
            }
            catch (Exception e)
            {
                Exception root = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                _statusText = Tr("截图失败：", "Capture failed: ", "撮影失敗：") + root.Message;
                Logger.LogError("[QuickScreencap] 截图异常（stage=" + _captureStage + "）：" + root);
                WriteDebugLog("CAPTURE", "EXCEPTION at stage '" + _captureStage + "': " + root);
            }
            finally
            {
                if (hasPrevActive)
                {
                    try { RenderTexture.active = prevActive; } catch { }
                }
                if (rt != null)
                {
                    try { RenderTexture.ReleaseTemporary(rt); } catch { }
                }
                if (tex != null)
                {
                    try { DestroyImmediate(tex); } catch { }
                }
                if (preFired && _scPostCapture != null)
                {
                    try
                    {
                        WriteDebugLog("CAPTURE", "Calling Screencap.FirePostCapture()");
                        _scPostCapture.Invoke(null, null);
                    }
                    catch (Exception postEx)
                    {
                        WriteDebugLog("CAPTURE", "FirePostCapture exception: " + postEx);
                    }
                }
                _captureStage = "Idle";
                _capturing = false;
                _previewDirty = true;
            }
        }

        private static RenderTexture CaptureFallback(int w, int h)
        {
            Camera cam = Camera.main;
            if (cam == null) return null;
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default, 1);
            RenderTexture prevTarget = cam.targetTexture;
            Rect prevRect = cam.rect;
            try
            {
                RenderTexture.active = rt;
                cam.targetTexture = rt;
                cam.rect = new Rect(0f, 0f, 1f, 1f);
                cam.Render();
            }
            finally
            {
                cam.rect = prevRect;
                cam.targetTexture = prevTarget;
            }
            return rt;
        }

        private void ShowToast(string title, string body, float seconds)
        {
            _toastTitle = title;
            _toastBody = body;
            _toastUntil = Time.realtimeSinceStartup + seconds;
        }

        // ── IMGUI 绘制 ──────────────────────────────────────────
        private void OnGUI()
        {
            try
            {
                if (Time.frameCount < 15) return;

                if (_toastUntil > 0f && Time.realtimeSinceStartup >= _toastUntil)
                    _toastUntil = -1f;

                bool hasToast = _pendingStartupToast || _toastUntil > 0f;
                if (!_visible && _recStateInt == RecIdle && !hasToast) return;

                if (GetMainCameraCached() == null) return;

                if (_pendingStartupToast)
                {
                    _pendingStartupToast = false;
                    ShowToast(
                        Tr("快捷比例截图器已就绪", "Quick Screencap Ready", "クイック比率撮影 準備完了"),
                        Tr("按 ", "Toggle: ", "開閉: ") + FormatShortcutShort(_hotkeyToggle.Value) + Tr(" 面板 ｜ 截图：", " | Snap: ", " | 撮影: ") + FormatShortcutShort(_hotkeyCapture.Value) + Tr(" ｜ 录制：", " | Rec: ", " | 録画: ") + FormatShortcutShort(_hotkeyRecord.Value),
                        5.5f);
                }

                EnsureStyles();

                if (_showMainScreenMask.Value && _visible)
                    DrawMainScreenGuide();

                if (_toastUntil > 0f && Time.realtimeSinceStartup < _toastUntil)
                    DrawToast();

                DrawRecorderOverlay();

                if (!_visible) return;

                GUI.depth = -200;
                ClampWindowPos();

                float w = CurrentWindowWidth;
                float h = CurrentWindowHeight;
                Rect winRect = new Rect(_pos.x, _pos.y, w, h);

                // 不再调用 Input.ResetInputAxes()，否则会重置鼠标按住状态导致无法拖动与滑块失灵
                GUI.Window(WindowId, winRect, DrawWindow, "", GUIStyle.none);
            }
            catch (Exception e)
            {
                Logger.LogError("OnGUI 异常：" + e.Message);
            }
        }

        private void DrawToast()
        {
            float s = S;
            float w = Mathf.Min(Screen.width * 0.9f, 520f * s);
            float h = 54f * s;
            Rect r = new Rect((Screen.width - w) * 0.5f, 18f * s, w, h);

            Color oldCol = GUI.color;
            GUI.color = new Color(0.08f, 0.09f, 0.12f, 0.94f);
            GUI.DrawTexture(r, _whiteTex);
            GUI.color = new Color(0.35f, 0.65f, 0.95f, 0.90f);
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, 2f), _whiteTex);
            GUI.color = oldCol;

            GUI.Label(new Rect(r.x + 12f * s, r.y + 6f * s, r.width - 24f * s, 20f * s), _toastTitle, _boldStyle);
            GUI.Label(new Rect(r.x + 12f * s, r.y + 26f * s, r.width - 24f * s, 22f * s), _toastBody, _smallStyle);
        }

        private void DrawMainScreenGuide()
        {
            float targetAspect = (float)_targetWidth.Value / Mathf.Max(1, _targetHeight.Value);
            float screenAspect = (float)Screen.width / Mathf.Max(1, Screen.height);
            if (targetAspect >= screenAspect - 0.005f) return;

            float cropW = Screen.height * targetAspect;
            float marginX = (Screen.width - cropW) * 0.5f;

            Color oldCol = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.35f);
            GUI.DrawTexture(new Rect(0f, 0f, marginX, Screen.height), _whiteTex);
            GUI.DrawTexture(new Rect(Screen.width - marginX, 0f, marginX, Screen.height), _whiteTex);
            GUI.color = new Color(1f, 0.78f, 0.25f, 0.75f);
            GUI.DrawTexture(new Rect(marginX, 0f, 1f, Screen.height), _whiteTex);
            GUI.DrawTexture(new Rect(Screen.width - marginX - 1f, 0f, 1f, Screen.height), _whiteTex);
            GUI.color = oldCol;
        }

        private static Texture2D MakeSolidTex(Color col)
        {
            Texture2D t = new Texture2D(1, 1, TextureFormat.ARGB32, false, true);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.SetPixel(0, 0, col);
            t.Apply();
            return t;
        }

        private void CycleLanguage()
        {
            _language.Value = (Lang + 1) % 3;
            if (!_capturing && string.IsNullOrEmpty(_lastSavedPath))
            {
                _statusText = Tr(
                    "就绪 · 选比例后点击下方截图，不影响 F11 设置。",
                    "Ready · Pick an aspect & shoot (F11 settings untouched).",
                    "準備完了 · 比率を選んで撮影（F11設定は変更しません）");
            }
        }

        private void EnsureStyles()
        {
            float s = S;
            bool texRecreated = false;
            if (_whiteTex == null) { _whiteTex = MakeSolidTex(Color.white); texRecreated = true; }
            if (_activeBtnTex == null) { _activeBtnTex = MakeSolidTex(new Color(0.16f, 0.44f, 0.76f, 0.96f)); texRecreated = true; }
            if (_captureBtnTex == null) { _captureBtnTex = MakeSolidTex(new Color(0.13f, 0.50f, 0.34f, 0.98f)); texRecreated = true; }
            if (_recStartBtnTex == null) { _recStartBtnTex = MakeSolidTex(new Color(0.68f, 0.22f, 0.24f, 0.98f)); texRecreated = true; }
            if (_recStopBtnTex == null) { _recStopBtnTex = MakeSolidTex(new Color(0.84f, 0.28f, 0.14f, 1.0f)); texRecreated = true; }
            if (_modeBtnTex == null) { _modeBtnTex = MakeSolidTex(new Color(0.20f, 0.27f, 0.40f, 0.96f)); texRecreated = true; }
            if (_closeTex == null) { _closeTex = MakeSolidTex(new Color(0.62f, 0.17f, 0.20f, 0.94f)); texRecreated = true; }
            if (_closeHoverTex == null) { _closeHoverTex = MakeSolidTex(new Color(0.84f, 0.22f, 0.24f, 1.0f)); texRecreated = true; }

            bool useOsFont = (_useOsDynamicFont != null && _useOsDynamicFont.Value);
            bool fontRecreated = false;
            if (!useOsFont)
            {
                if (_zhFont != null || _zhFontCreated)
                {
                    _zhFont = null;
                    _zhFontCreated = false;
                    _zhFontAttempted = false;
                    fontRecreated = true;
                }
            }
            else if (_zhFont == null && (!_zhFontAttempted || _zhFontCreated))
            {
                string[] candidates = new string[] { "Microsoft YaHei UI", "Microsoft YaHei", "Yu Gothic UI", "SimHei", "MS Gothic" };
                for (int i = 0; i < candidates.Length && _zhFont == null; i++)
                {
                    try { _zhFont = Font.CreateDynamicFontFromOSFont(candidates[i], Mathf.RoundToInt(16f * s)); }
                    catch { _zhFont = null; }
                }
                _zhFontAttempted = true;
                if (_zhFont != null)
                {
                    _zhFont.hideFlags = HideFlags.HideAndDontSave;
                    _zhFontCreated = true;
                    fontRecreated = true;
                }
            }

            if (!texRecreated && !fontRecreated && _labelStyle != null && Mathf.Abs(_styleScale - s) < 0.001f) return;
            _styleScale = s;

            _labelStyle = new GUIStyle(GUI.skin.label);
            _labelStyle.fontSize = Mathf.RoundToInt(13.5f * s);
            _labelStyle.wordWrap = true;
            _labelStyle.normal.textColor = new Color(0.92f, 0.94f, 0.97f, 1f);

            _smallStyle = new GUIStyle(GUI.skin.label);
            _smallStyle.fontSize = Mathf.RoundToInt(12.2f * s);
            _smallStyle.wordWrap = true;
            _smallStyle.alignment = TextAnchor.MiddleLeft;
            _smallStyle.normal.textColor = new Color(0.84f, 0.87f, 0.92f, 1f);

            _singleLineSmallStyle = new GUIStyle(_smallStyle);
            _singleLineSmallStyle.wordWrap = false;
            _singleLineSmallStyle.clipping = TextClipping.Clip;

            _toggleStyle = new GUIStyle(GUI.skin.toggle);
            _toggleStyle.fontSize = Mathf.RoundToInt(12.2f * s);
            _toggleStyle.alignment = TextAnchor.MiddleLeft;
            _toggleStyle.normal.textColor = new Color(0.86f, 0.89f, 0.94f, 1f);
            _toggleStyle.onNormal.textColor = Color.white;

            _boldStyle = new GUIStyle(GUI.skin.label);
            _boldStyle.fontSize = Mathf.RoundToInt(13.5f * s);
            _boldStyle.fontStyle = FontStyle.Bold;
            _boldStyle.alignment = TextAnchor.MiddleCenter;
            _boldStyle.normal.textColor = Color.white;

            _headerTitleStyle = new GUIStyle(GUI.skin.label);
            _headerTitleStyle.fontSize = Mathf.RoundToInt(14.8f * s);
            _headerTitleStyle.fontStyle = FontStyle.Bold;
            _headerTitleStyle.alignment = TextAnchor.MiddleLeft;
            _headerTitleStyle.normal.textColor = Color.white;

            _creditStyle = new GUIStyle(GUI.skin.label);
            _creditStyle.fontSize = Mathf.RoundToInt(11.8f * s);
            _creditStyle.fontStyle = FontStyle.Bold;
            _creditStyle.alignment = TextAnchor.MiddleRight;
            _creditStyle.normal.textColor = new Color(0.76f, 0.86f, 1.0f, 0.92f);

            _buttonStyle = new GUIStyle(GUI.skin.button);
            _buttonStyle.fontSize = Mathf.RoundToInt(12.8f * s);

            _activeBtnStyle = new GUIStyle(GUI.skin.button);
            _activeBtnStyle.fontSize = Mathf.RoundToInt(12.8f * s);
            _activeBtnStyle.fontStyle = FontStyle.Bold;
            _activeBtnStyle.normal.background = _activeBtnTex;
            _activeBtnStyle.normal.textColor = Color.white;
            _activeBtnStyle.hover.background = _activeBtnTex;
            _activeBtnStyle.hover.textColor = Color.white;

            _captureBtnStyle = new GUIStyle(GUI.skin.button);
            _captureBtnStyle.fontSize = Mathf.RoundToInt(15.5f * s);
            _captureBtnStyle.fontStyle = FontStyle.Bold;
            _captureBtnStyle.normal.background = _captureBtnTex;
            _captureBtnStyle.normal.textColor = Color.white;
            _captureBtnStyle.hover.background = _captureBtnTex;
            _captureBtnStyle.hover.textColor = Color.white;

            _recStartBtnStyle = new GUIStyle(_captureBtnStyle);
            _recStartBtnStyle.normal.background = _recStartBtnTex;
            _recStartBtnStyle.hover.background = _recStartBtnTex;

            _recStopBtnStyle = new GUIStyle(_captureBtnStyle);
            _recStopBtnStyle.normal.background = _recStopBtnTex;
            _recStopBtnStyle.hover.background = _recStopBtnTex;

            _modeBtnStyle = new GUIStyle(GUI.skin.button);
            _modeBtnStyle.fontSize = Mathf.RoundToInt(12f * s);
            _modeBtnStyle.fontStyle = FontStyle.Bold;
            _modeBtnStyle.alignment = TextAnchor.MiddleCenter;
            _modeBtnStyle.padding = new RectOffset(2, 2, 0, 0);
            _modeBtnStyle.normal.background = _modeBtnTex;
            _modeBtnStyle.normal.textColor = Color.white;
            _modeBtnStyle.hover.background = _activeBtnTex;
            _modeBtnStyle.hover.textColor = Color.white;

            _closeStyle = new GUIStyle(GUI.skin.button);
            _closeStyle.fontSize = Mathf.RoundToInt(16.5f * s);
            _closeStyle.fontStyle = FontStyle.Bold;
            _closeStyle.alignment = TextAnchor.MiddleCenter;
            _closeStyle.padding = new RectOffset(0, 0, 0, 1);
            _closeStyle.normal.background = _closeTex;
            _closeStyle.normal.textColor = Color.white;
            _closeStyle.hover.background = _closeHoverTex;
            _closeStyle.hover.textColor = Color.white;
            _closeStyle.active.background = _closeHoverTex;
            _closeStyle.active.textColor = Color.white;

            _fieldStyle = new GUIStyle(GUI.skin.textField);
            _fieldStyle.fontSize = Mathf.RoundToInt(13f * s);
            _fieldStyle.alignment = TextAnchor.MiddleCenter;

            if (_zhFont != null)
            {
                _labelStyle.font = _zhFont;
                _smallStyle.font = _zhFont;
                _singleLineSmallStyle.font = _zhFont;
                _toggleStyle.font = _zhFont;
                _boldStyle.font = _zhFont;
                _headerTitleStyle.font = _zhFont;
                _creditStyle.font = _zhFont;
                _buttonStyle.font = _zhFont;
                _activeBtnStyle.font = _zhFont;
                _captureBtnStyle.font = _zhFont;
                _recStartBtnStyle.font = _zhFont;
                _recStopBtnStyle.font = _zhFont;
                _modeBtnStyle.font = _zhFont;
                _closeStyle.font = _zhFont;
                _fieldStyle.font = _zhFont;
            }
        }

        private static string FormatShortcutShort(KeyboardShortcut ks)
        {
            string raw = ks.ToString();
            if (string.IsNullOrEmpty(raw)) return "";
            string[] parts = raw.Split(new char[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            System.Collections.Generic.List<string> mods = new System.Collections.Generic.List<string>();
            System.Collections.Generic.List<string> keys = new System.Collections.Generic.List<string>();
            for (int i = 0; i < parts.Length; i++)
            {
                string t = parts[i].Trim();
                if (t == "LeftControl" || t == "RightControl") mods.Add("Ctrl");
                else if (t == "LeftShift" || t == "RightShift") mods.Add("Shift");
                else if (t == "LeftAlt" || t == "RightAlt") mods.Add("Alt");
                else if (t.Length > 0) keys.Add(t);
            }
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < mods.Count; i++)
            {
                if (sb.Length > 0) sb.Append("+");
                sb.Append(mods[i]);
            }
            for (int i = 0; i < keys.Count; i++)
            {
                if (sb.Length > 0) sb.Append("+");
                sb.Append(keys[i]);
            }
            return sb.ToString();
        }

        private bool IsNearRatio(float rw, float rh)
        {
            float target = (float)_targetWidth.Value / Mathf.Max(1, _targetHeight.Value);
            return Mathf.Abs(target - (rw / rh)) < 0.015f;
        }

        private void DrawWindow(int id)
        {
            float s = S;
            float winW = CurrentWindowWidth;
            float winH = CurrentWindowHeight;
            float headerH = HeaderBaseHeight * s;

            // 自绘深色面板背景与边框，避免受工作室皮肤透明度或标题边距干扰
            Color oldCol = GUI.color;
            GUI.color = new Color(0.10f, 0.11f, 0.15f, 0.96f);
            GUI.DrawTexture(new Rect(0f, 0f, winW, winH), _whiteTex);
            GUI.color = new Color(0.16f, 0.21f, 0.30f, 1.0f);
            GUI.DrawTexture(new Rect(0f, 0f, winW, headerH), _whiteTex);
            GUI.color = new Color(0.32f, 0.56f, 0.88f, 0.88f);
            GUI.DrawTexture(new Rect(0f, headerH - 1f, winW, 1f), _whiteTex);
            DrawRectOutline(new Rect(0f, 0f, winW, winH), new Color(0.30f, 0.45f, 0.68f, 0.90f), 1f);
            GUI.color = oldCol;

            string baseTitle = Tr(WindowTitleZh, WindowTitleEn, WindowTitleJp);
            string titleText = IsCompact
                ? (baseTitle + Tr(" · 精简", " · Mini", " · 簡易"))
                : (baseTitle + Tr(" · 完整版（拖标题栏移动）", " · Full (Drag Header)", " · 完全版（ここをドラッグ）"));
            float rightReserved = HeaderRightReservedBase * s;
            GUI.Label(new Rect(12f * s, 2f * s, winW - rightReserved - 12f * s, headerH - 4f * s), titleText, _headerTitleStyle);

            // 完整模式右上角增加三语切换按钮（中文 / English / 日本語）
            if (!IsCompact)
            {
                string langLabel = Tr("语言:中文", "Lang:EN", "言語:日本語");
                if (GUI.Button(new Rect(winW - 202f * s, 4f * s, 80f * s, headerH - 8f * s), langLabel, _modeBtnStyle))
                    CycleLanguage();
            }

            string modeBtnText = IsCompact
                ? Tr("切为完整", "Full Mode", "完全版へ")
                : Tr("切为精简", "Compact", "簡易版へ");
            if (GUI.Button(new Rect(winW - 118f * s, 4f * s, 76f * s, headerH - 8f * s), modeBtnText, _modeBtnStyle))
                ToggleWindowMode();

            if (GUI.Button(new Rect(winW - 36f * s, 3f * s, 32f * s, headerH - 6f * s), "×", _closeStyle))
            {
                _visible = false;
                _dragging = false;
                return;
            }

            float padX = 12f * s;
            float padTop = 8f * s;
            float padBottom = 10f * s;
            Rect bodyRect = new Rect(padX, headerH + padTop, winW - padX * 2f, winH - headerH - padTop - padBottom);

            GUILayout.BeginArea(bodyRect);
            if (IsCompact)
                DrawCompactBody(s, bodyRect.width);
            else
                DrawFullBody(s, bodyRect.width);
            GUILayout.EndArea();
        }

        private void DrawCompactBody(float s, float bodyW)
        {
            GUILayout.BeginVertical();

            DrawPreviewStage(s, bodyW, 220f * s);
            GUILayout.Space(6f * s);

            DrawPresetRows(s, 26f * s, 0f);
            GUILayout.Space(6f * s);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("PNG", !_exportJpg.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Width(54f * s), GUILayout.Height(26f * s)))
                _exportJpg.Value = false;
            if (GUILayout.Button("JPG", _exportJpg.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Width(54f * s), GUILayout.Height(26f * s)))
                _exportJpg.Value = true;

            int shortSide = Math.Min(_targetWidth.Value, _targetHeight.Value);
            string tierText = shortSide == 720 ? "720p" : (shortSide == 1080 ? "1080p" : (shortSide == 1440 ? "2K" : (shortSide == 2160 ? "4K" : shortSide + "p")));
            if (GUILayout.Button(Tr("档:", "Tier:", "基準:") + tierText, _buttonStyle, GUILayout.Height(26f * s)))
            {
                int next = shortSide < 1080 ? 1080 : (shortSide < 1440 ? 1440 : (shortSide < 2160 ? 2160 : 720));
                SetBaseShortSide(next);
            }

            if (GUILayout.Button(Tr("刷新", "Refresh", "更新"), _buttonStyle, GUILayout.Width(56f * s), GUILayout.Height(26f * s)))
                _previewDirty = true;

            if (GUILayout.Button(_showGrid.Value ? Tr("三分:开", "Grid:ON", "線:入") : Tr("三分:关", "Grid:OFF", "線:切"),
                _showGrid.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Width(72f * s), GUILayout.Height(26f * s)))
                _showGrid.Value = !_showGrid.Value;
            GUILayout.EndHorizontal();

            GUILayout.Space(6f * s);

            GUILayout.BeginHorizontal();
            string fmtTag = _exportJpg.Value ? "JPG" : "PNG";
            string capLabel = _capturing
                ? Tr("渲染中…", "Rendering...", "撮影中…")
                : string.Format(Tr("截图 [{0} {1}×{2}]", "Snap [{0} {1}×{2}]", "撮影 [{0} {1}×{2}]"),
                    fmtTag, _targetWidth.Value, _targetHeight.Value);
            if (GUILayout.Button(capLabel, _captureBtnStyle, GUILayout.Height(38f * s)))
                TriggerCapture();

            if (_recStateInt == RecIdle)
            {
                string recFmtTag = _recFormat.Value == 1 ? "GIF" : (_recFormat.Value == 2 ? "WebM" : "MP4");
                if (GUILayout.Button("● " + recFmtTag, _recStartBtnStyle, GUILayout.Width(86f * s), GUILayout.Height(38f * s)))
                    StartRecording();
            }
            else if (_recStateInt == RecRecording)
            {
                if (GUILayout.Button(Tr("■ 停止", "■ Stop", "■ 停止"), _recStopBtnStyle, GUILayout.Width(86f * s), GUILayout.Height(38f * s)))
                    StopRecording();
            }
            else
            {
                GUILayout.Button(Tr("合成中", "Saving", "書出中"), _buttonStyle, GUILayout.Width(86f * s), GUILayout.Height(38f * s));
            }

            if (GUILayout.Button(Tr("目录", "Folder", "開く"), _buttonStyle, GUILayout.Width(58f * s), GUILayout.Height(38f * s)))
                OpenSaveDirectory();
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);
            GUILayout.Label(_statusText, _smallStyle, GUILayout.Height(22f * s));
            GUILayout.EndVertical();
        }

        private void DrawFullBody(float s, float bodyW)
        {
            GUILayout.BeginVertical();

            // 0. 模式页签切换：拍照截图 / 录制视频·GIF / 简易后期
            GUILayout.BeginHorizontal();
            int curWorkMode = _workMode != null ? Mathf.Clamp(_workMode.Value, 0, 2) : 0;
            bool isPhotoTab = (curWorkMode == 0);
            bool isRecTab = (curWorkMode == 1);
            bool isFxTab = (curWorkMode == 2);
            bool fxOn = HasActivePostFx();

            if (GUILayout.Button(Tr("◈ 拍照截图", "◈ Photo Capture", "◈ 静止画撮影"),
                isPhotoTab ? _activeBtnStyle : _modeBtnStyle, GUILayout.Height(26f * s)))
            {
                if (_recStateInt == RecIdle) _workMode.Value = 0;
            }
            string recTabText = _recStateInt == RecRecording
                ? Tr("● 录制视频 / GIF（录制中）", "● Video / GIF (REC)", "● 動画 / GIF（録画中）")
                : Tr("● 录制视频 / GIF", "● Record Video / GIF", "● 動画 / GIF 録画");
            if (GUILayout.Button(recTabText,
                isRecTab ? _activeBtnStyle : _modeBtnStyle, GUILayout.Height(26f * s)))
            {
                _workMode.Value = 1;
            }
            string fxTabText = fxOn
                ? Tr("✦ 简易后期 (开)", "✦ Post-FX (ON)", "✦ 簡易補正 (入)")
                : Tr("✦ 简易后期", "✦ Post-FX", "✦ 簡易補正");
            if (GUILayout.Button(fxTabText,
                isFxTab ? _activeBtnStyle : _modeBtnStyle, GUILayout.Height(26f * s)))
            {
                if (_recStateInt == RecIdle) _workMode.Value = 2;
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(4f * s);

            // 1. 超大实时取景预览画布
            DrawPreviewStage(s, bodyW, 282f * s);
            GUILayout.Space(4f * s);

            // 2. 预览控制行（三模式共用）
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Tr("刷新预览", "Refresh", "プレビュー更新"), _buttonStyle, GUILayout.Height(28f * s), GUILayout.Width(104f * s)))
                _previewDirty = true;

            string[] modeNames = new string[]
            {
                Tr("智能刷新", "Smart", "自動"),
                Tr("实时高刷", "Live", "常時"),
                Tr("手动刷新", "Manual", "手動")
            };
            int curMode = Mathf.Clamp(_previewMode.Value, 0, 2);
            if (GUILayout.Button(Tr("预览:", "Preview:", "更新:") + modeNames[curMode], _buttonStyle, GUILayout.Height(28f * s), GUILayout.Width(140f * s)))
            {
                _previewMode.Value = (curMode + 1) % 3;
                _previewDirty = true;
            }

            if (GUILayout.Button(_showGrid.Value ? Tr("三分线:开", "Grid:ON", "三分割:入") : Tr("三分线:关", "Grid:OFF", "三分割:切"),
                _showGrid.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Height(28f * s)))
                _showGrid.Value = !_showGrid.Value;

            if (GUILayout.Button(_showScreenGuide.Value ? Tr("主屏对比框:开", "ScreenFrame:ON", "画面枠:入") : Tr("主屏对比框:关", "ScreenFrame:OFF", "画面枠:切"),
                _showScreenGuide.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Height(28f * s)))
                _showScreenGuide.Value = !_showScreenGuide.Value;

            if (GUILayout.Button(_showMainScreenMask.Value ? Tr("主屏裁切遮罩:开", "CropMask:ON", "クロップ枠:入") : Tr("主屏裁切遮罩:关", "CropMask:OFF", "クロップ枠:切"),
                _showMainScreenMask.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Height(28f * s)))
                _showMainScreenMask.Value = !_showMainScreenMask.Value;
            GUILayout.EndHorizontal();

            GUILayout.Space(6f * s);

            if (isRecTab)
            {
                DrawRecordBody(s, bodyW);
            }
            else if (isFxTab)
            {
                DrawPostFxBody(s, bodyW);
            }
            else
            {

            // 3. 预设比例（横版 + 竖版）
            DrawPresetRows(s, 30f * s, 46f * s);

            GUILayout.Space(6f * s);

            // 4. 自由比例输入与滑块
            bool enterPressed = (Event.current.type == EventType.KeyDown &&
                (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter));
            string focused = GUI.GetNameOfFocusedControl();

            if (enterPressed && (focused == "QSC_RatioW" || focused == "QSC_RatioH"))
            {
                float rwEnter, rhEnter;
                if (float.TryParse(_ratioWText, NumberStyles.Float, CultureInfo.InvariantCulture, out rwEnter) &&
                    float.TryParse(_ratioHText, NumberStyles.Float, CultureInfo.InvariantCulture, out rhEnter))
                {
                    SetCustomRatio(rwEnter, rhEnter);
                }
                Event.current.Use();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("比例", "Ratio", "比率"), _smallStyle, GUILayout.Width(46f * s), GUILayout.Height(28f * s));
            GUI.SetNextControlName("QSC_RatioW");
            _ratioWText = GUILayout.TextField(_ratioWText, _fieldStyle, GUILayout.Width(58f * s), GUILayout.Height(26f * s));
            GUILayout.Label(":", _boldStyle, GUILayout.Width(14f * s), GUILayout.Height(26f * s));
            GUI.SetNextControlName("QSC_RatioH");
            _ratioHText = GUILayout.TextField(_ratioHText, _fieldStyle, GUILayout.Width(58f * s), GUILayout.Height(26f * s));
            if (GUILayout.Button(Tr("套用比例", "Apply Ratio", "比率適用"), _buttonStyle, GUILayout.Width(92f * s), GUILayout.Height(28f * s)))
            {
                float rw, rh;
                if (float.TryParse(_ratioWText, NumberStyles.Float, CultureInfo.InvariantCulture, out rw) &&
                    float.TryParse(_ratioHText, NumberStyles.Float, CultureInfo.InvariantCulture, out rh))
                {
                    SetCustomRatio(rw, rh);
                }
            }
            GUILayout.Space(10f * s);
            float curRatio = Mathf.Clamp((float)_targetWidth.Value / Mathf.Max(1, _targetHeight.Value), 0.35f, 3.2f);
            float newRatio = GUILayout.HorizontalSlider(curRatio, 0.35f, 3.2f);
            if (Mathf.Abs(newRatio - curRatio) > 0.005f)
            {
                SetCustomRatio(newRatio, 1f);
                UpdateRatioTextFrom(_targetWidth.Value, _targetHeight.Value);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f * s);

            // 5. 短边档位 + 自由像素宽高（整行排版）
            if (enterPressed && (focused == "QSC_W" || focused == "QSC_H"))
            {
                TryApplyTypedDimensions(focused == "QSC_W");
                Event.current.Use();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("档位", "Tier", "基準"), _smallStyle, GUILayout.Width(46f * s), GUILayout.Height(28f * s));
            int[] bases = new int[] { 720, 1080, 1440, 2160 };
            string[] baseLabels = new string[] { "720p", "1080p", "2K", "4K" };
            int shortSide = Math.Min(_targetWidth.Value, _targetHeight.Value);
            for (int i = 0; i < bases.Length; i++)
            {
                bool act = (shortSide == bases[i]);
                if (GUILayout.Button(baseLabels[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Width(58f * s), GUILayout.Height(28f * s)))
                    SetBaseShortSide(bases[i]);
            }

            GUILayout.Space(12f * s);
            GUILayout.Label(Tr("像素", "Size", "画素"), _smallStyle, GUILayout.Width(42f * s), GUILayout.Height(28f * s));
            string prevW = _widthText;
            string prevH = _heightText;
            GUI.SetNextControlName("QSC_W");
            _widthText = GUILayout.TextField(_widthText, _fieldStyle, GUILayout.Width(72f * s), GUILayout.Height(26f * s));
            GUILayout.Label("×", _boldStyle, GUILayout.Width(16f * s), GUILayout.Height(26f * s));
            GUI.SetNextControlName("QSC_H");
            _heightText = GUILayout.TextField(_heightText, _fieldStyle, GUILayout.Width(72f * s), GUILayout.Height(26f * s));
            if (GUILayout.Button(Tr("应用", "Set", "適用"), _buttonStyle, GUILayout.Width(56f * s), GUILayout.Height(28f * s)))
                TryApplyTypedDimensions(_widthText != prevW || _heightText == prevH);

            GUILayout.Space(8f * s);
            bool newLock = GUILayout.Toggle(_lockRatio.Value, Tr("锁比例", "Lock", "比率固定"), _toggleStyle, GUILayout.Height(24f * s));
            if (newLock != _lockRatio.Value)
            {
                _lockRatio.Value = newLock;
                if (newLock) _lockedRatio.Value = Mathf.Clamp((float)_targetWidth.Value / Mathf.Max(1, _targetHeight.Value), 0.25f, 4.0f);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f * s);

            // 6. 格式 + 超采样 + 透明通道 / JPG 质量（整行排版）
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("格式", "Fmt", "形式"), _smallStyle, GUILayout.Width(46f * s), GUILayout.Height(28f * s));
            if (GUILayout.Button("PNG", !_exportJpg.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Width(58f * s), GUILayout.Height(28f * s)))
                _exportJpg.Value = false;
            if (GUILayout.Button("JPG", _exportJpg.Value ? _activeBtnStyle : _buttonStyle, GUILayout.Width(58f * s), GUILayout.Height(28f * s)))
                _exportJpg.Value = true;

            GUILayout.Space(12f * s);
            GUILayout.Label(Tr("超采样", "SS", "倍率"), _smallStyle, GUILayout.Width(50f * s), GUILayout.Height(28f * s));
            for (int ss = 1; ss <= 4; ss++)
            {
                bool act = (_supersampling.Value == ss);
                if (GUILayout.Button(ss + "x", act ? _activeBtnStyle : _buttonStyle, GUILayout.Width(38f * s), GUILayout.Height(28f * s)))
                    _supersampling.Value = ss;
            }

            GUILayout.Space(12f * s);
            if (_exportJpg.Value)
            {
                GUILayout.Label(string.Format(Tr("JPG 质量 {0}", "Quality {0}", "JPG品質 {0}"), _jpgQuality.Value),
                    _smallStyle, GUILayout.Width(96f * s), GUILayout.Height(28f * s));
                float q = GUILayout.HorizontalSlider(_jpgQuality.Value, 60f, 100f);
                int qi = Mathf.RoundToInt(q);
                if (qi != _jpgQuality.Value) _jpgQuality.Value = qi;
            }
            else
            {
                string[] alphaNames = new string[]
                {
                    Tr("常规背景", "Opaque", "通常背景"),
                    Tr("透明抠图", "Alpha", "透過PNG"),
                    Tr("纯黑抠图", "Blackout", "黒背景抜")
                };
                for (int i = 0; i < alphaNames.Length; i++)
                {
                    bool act = (_alphaModeIdx.Value == i);
                    if (GUILayout.Button(alphaNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Height(28f * s)))
                        _alphaModeIdx.Value = i;
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f * s);

            // 7. 截图触发 + 打开目录
            DrawCaptureActionRow(s, 42f * s, 122f * s, Tr("打开目录", "Open Folder", "保存先を開く"));
            }

            GUILayout.Space(4f * s);
            GUILayout.Label(_statusText, _singleLineSmallStyle, GUILayout.Height(22f * s));

            // 8. 热键提示 + 手动缩放档位
            GUILayout.BeginHorizontal();
            GUILayout.Label(string.Format(
                Tr("独立于 F11 ｜ 面板：{0} ｜ 截图：{1} ｜ 录制：{2}",
                   "F11 untouched | UI: {0} | Snap: {1} | Rec: {2}",
                   "F11非干渉 | 開閉: {0} | 撮影: {1} | 録画: {2}"),
                FormatShortcutShort(_hotkeyToggle.Value),
                FormatShortcutShort(_hotkeyCapture.Value),
                FormatShortcutShort(_hotkeyRecord.Value)),
                _singleLineSmallStyle, GUILayout.Height(22f * s));
            if (GUILayout.Button("A-", _buttonStyle, GUILayout.Width(36f * s), GUILayout.Height(22f * s)))
            {
                _uiScale.Value = Mathf.Max(0.7f, Mathf.Round((_uiScale.Value - 0.1f) * 100f) / 100f);
                ClampWindowPos();
            }
            if (GUILayout.Button("1x", _buttonStyle, GUILayout.Width(36f * s), GUILayout.Height(22f * s)))
            {
                _uiScale.Value = 1.0f;
                ClampWindowPos();
            }
            if (GUILayout.Button("A+", _buttonStyle, GUILayout.Width(36f * s), GUILayout.Height(22f * s)))
            {
                _uiScale.Value = Mathf.Min(2.0f, Mathf.Round((_uiScale.Value + 0.1f) * 100f) / 100f);
                ClampWindowPos();
            }
            GUILayout.EndHorizontal();

            // 9. 底部角落：不改 Screencap 提示 + 勾选生成运行日志 + 打开日志 + 作者署名
            GUILayout.Space(2f * s);
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("不改 F11 原配置", "F11 untouched", "F11変更なし"),
                _singleLineSmallStyle, GUILayout.Width(104f * s), GUILayout.Height(24f * s));

            bool newLog = GUILayout.Toggle(_enableDebugLog.Value,
                Tr("生成运行日志", "Runtime Log", "動作ログ"),
                _toggleStyle, GUILayout.Width(112f * s), GUILayout.Height(24f * s));
            if (newLog != _enableDebugLog.Value)
            {
                _enableDebugLog.Value = newLog;
                if (newLog)
                {
                    _previewVerboseLeft = 3;
                    _envLoggedOnce = false;
                    LogEnvironmentSnapshot("UserToggledOn");
                    _statusText = Tr("已开启运行日志 → ", "Debug Log ON -> ", "動作ログ有効 → ") + Path.GetFileName(GetDebugLogPath());
                }
                else
                {
                    _statusText = Tr("已关闭运行日志。", "Debug Log OFF.", "動作ログを無効にしました。");
                }
            }

            if (GUILayout.Button(Tr("打开日志", "Open Log", "ログ開く"), _buttonStyle, GUILayout.Width(72f * s), GUILayout.Height(24f * s)))
                OpenDebugLogFile();

            GUILayout.FlexibleSpace();
            GUILayout.Label(Tr("作者：槑雕 & 氢基米",
                "By: Mei-Podaeguss & Gemini-4-Hydrogen",
                "制作：槑雕 & 氢基米 (Gemini-4-Hydrogen)"),
                _creditStyle, GUILayout.Height(24f * s));
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawPresetRows(float s, float btnH, float labelW)
        {
            GUILayout.BeginHorizontal();
            if (labelW > 0f) GUILayout.Label(Tr("横版", "Land", "横型"), _smallStyle, GUILayout.Width(labelW), GUILayout.Height(btnH));
            for (int i = 0; i < LandscapePresets.Length; i++)
            {
                AspectPreset p = LandscapePresets[i];
                bool act = IsNearRatio(p.RW, p.RH);
                if (GUILayout.Button(p.Label, act ? _activeBtnStyle : _buttonStyle, GUILayout.Height(btnH)))
                    SetPresetRatio(p.RW, p.RH);
            }
            if (GUILayout.Button(Tr("随主屏", "Match Screen", "画面比率"), _buttonStyle, GUILayout.Height(btnH)))
                SetPresetRatio(Screen.width, Screen.height);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            GUILayout.BeginHorizontal();
            if (labelW > 0f) GUILayout.Label(Tr("竖版", "Port", "縦型"), _smallStyle, GUILayout.Width(labelW), GUILayout.Height(btnH));
            for (int i = 0; i < PortraitPresets.Length; i++)
            {
                AspectPreset p = PortraitPresets[i];
                bool act = IsNearRatio(p.RW, p.RH);
                if (GUILayout.Button(p.Label, act ? _activeBtnStyle : _buttonStyle, GUILayout.Height(btnH)))
                    SetPresetRatio(p.RW, p.RH);
            }
            if (GUILayout.Button(Tr("⇄ 互换", "⇄ Swap", "⇄ 入替"), _buttonStyle, GUILayout.Height(btnH)))
                SwapWidthHeight();
            GUILayout.EndHorizontal();
        }

        private void DrawCaptureActionRow(float s, float btnH, float dirW, string dirLabel)
        {
            GUILayout.BeginHorizontal();
            string fmtTag = _exportJpg.Value ? "JPG" : "PNG";
            string capLabel = _capturing
                ? Tr("正在渲染截图…", "Rendering screenshot...", "撮影中…")
                : string.Format(Tr("立即截图  [{0} · {1}×{2}]", "Capture Now  [{0} · {1}×{2}]", "今すぐ撮影  [{0} · {1}×{2}]"),
                    fmtTag, _targetWidth.Value, _targetHeight.Value);
            if (GUILayout.Button(capLabel, _captureBtnStyle, GUILayout.Height(btnH)))
                TriggerCapture();

            if (GUILayout.Button(dirLabel, _buttonStyle, GUILayout.Width(dirW), GUILayout.Height(btnH)))
                OpenSaveDirectory();
            GUILayout.EndHorizontal();
        }

        private void DrawPreviewStage(float s, float boxW, float boxH)
        {
            Rect stage = GUILayoutUtility.GetRect(boxW, boxH, GUILayout.Width(boxW), GUILayout.Height(boxH));

            Color oldCol = GUI.color;
            GUI.color = new Color(0.05f, 0.06f, 0.08f, 1f);
            GUI.DrawTexture(stage, _whiteTex);
            GUI.color = oldCol;

            float targetAspect = (float)_targetWidth.Value / Mathf.Max(1, _targetHeight.Value);
            float stageAspect = stage.width / Mathf.Max(1f, stage.height);

            float drawW, drawH;
            if (targetAspect >= stageAspect)
            {
                drawW = stage.width - 10f * s;
                drawH = drawW / targetAspect;
            }
            else
            {
                drawH = stage.height - 10f * s;
                drawW = drawH * targetAspect;
            }
            Rect imgRect = new Rect(
                stage.x + (stage.width - drawW) * 0.5f,
                stage.y + (stage.height - drawH) * 0.5f,
                drawW,
                drawH);

            Texture2D displayTex = (_recStateInt == RecRecording && _recTex != null) ? _recTex : _previewTex;
            if (displayTex != null)
            {
                GUI.DrawTexture(imgRect, displayTex, ScaleMode.StretchToFill, false);
            }
            else
            {
                GUI.Label(imgRect, Tr("等待摄像机渲染预览…", "Waiting for camera preview...", "プレビュー描画待機中…"), _smallStyle);
            }

            // 预览框外边线（录制中改为亮红色边框）
            DrawRectOutline(imgRect,
                _recStateInt == RecRecording ? new Color(0.95f, 0.24f, 0.24f, 0.96f) : new Color(0.95f, 0.95f, 0.95f, 0.88f),
                _recStateInt == RecRecording ? 2f : 1f);

            if (_recStateInt == RecRecording)
            {
                float recSec = (float)_recCapturedFrames / Mathf.Max(1, _recActiveFps);
                string recHud = string.Format(CultureInfo.InvariantCulture,
                    " ● REC {0:00}:{1:00.0} · {2}f ", (int)(recSec / 60f), recSec % 60f, _recCapturedFrames);
                Rect recPill = new Rect(stage.x + 6f * s, stage.y + 6f * s, Mathf.Min(stage.width - 12f * s, 180f * s), 20f * s);
                GUI.color = new Color(0.75f, 0.12f, 0.14f, 0.90f);
                GUI.DrawTexture(recPill, _whiteTex);
                GUI.color = Color.white;
                GUI.Label(recPill, recHud, _smallStyle);
            }

            // 三分线与中心十字
            if (_showGrid.Value)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.30f);
                GUI.DrawTexture(new Rect(imgRect.x + imgRect.width / 3f, imgRect.y, 1f, imgRect.height), _whiteTex);
                GUI.DrawTexture(new Rect(imgRect.x + imgRect.width * 2f / 3f, imgRect.y, 1f, imgRect.height), _whiteTex);
                GUI.DrawTexture(new Rect(imgRect.x, imgRect.y + imgRect.height / 3f, imgRect.width, 1f), _whiteTex);
                GUI.DrawTexture(new Rect(imgRect.x, imgRect.y + imgRect.height * 2f / 3f, imgRect.width, 1f), _whiteTex);
                float cx = imgRect.x + imgRect.width * 0.5f;
                float cy = imgRect.y + imgRect.height * 0.5f;
                GUI.DrawTexture(new Rect(cx - 8f * s, cy, 16f * s, 1f), _whiteTex);
                GUI.DrawTexture(new Rect(cx, cy - 8f * s, 1f, 16f * s), _whiteTex);
            }

            // 主屏视野对比框：在 16:9 屏里直观标出当前主屏左右边界，对比 21:9 多出的视野
            if (_showScreenGuide.Value && Screen.height > 0)
            {
                float screenAspect = (float)Screen.width / Screen.height;
                if (targetAspect > screenAspect + 0.02f)
                {
                    float sw = imgRect.height * screenAspect;
                    float mx = (imgRect.width - sw) * 0.5f;
                    Rect innerScreen = new Rect(imgRect.x + mx, imgRect.y + 1f, sw, imgRect.height - 2f);
                    DrawRectOutline(innerScreen, new Color(0.25f, 0.88f, 1.0f, 0.82f), 1f);
                }
            }

            // 角标：显示实际比例与目标像素（录制页签显示当前录制分辨率与帧率）
            string fxFlag = HasActivePostFx() ? " · FX" : "";
            string badge;
            if (!IsCompact && _workMode != null && _workMode.Value == 1)
            {
                int rw, rh;
                GetRecordingDimensions(out rw, out rh);
                badge = string.Format(" {0}:{1}  REC {2}×{3} · {4}fps{5} ",
                    _ratioWText, _ratioHText, rw, rh, GetActiveRecordingFps(), fxFlag);
            }
            else
            {
                badge = string.Format(" {0}:{1} ({2:F2}:1)  {3}×{4}{5} ",
                    _ratioWText, _ratioHText, targetAspect, _targetWidth.Value, _targetHeight.Value, fxFlag);
            }
            float badgeW = Mathf.Min(stage.width - 12f * s, 280f * s);
            Rect badgeRect = new Rect(stage.x + 6f * s, stage.y + stage.height - 22f * s, badgeW, 18f * s);
            GUI.color = new Color(0f, 0f, 0f, 0.68f);
            GUI.DrawTexture(badgeRect, _whiteTex);
            GUI.color = Color.white;
            GUI.Label(badgeRect, badge, _smallStyle);

            DrawPostFxPreviewOverlay(imgRect, s);

            GUI.color = oldCol;
        }

        private void DrawRectOutline(Rect r, Color col, float thickness)
        {
            GUI.color = col;
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, thickness), _whiteTex);
            GUI.DrawTexture(new Rect(r.x, r.y + r.height - thickness, r.width, thickness), _whiteTex);
            GUI.DrawTexture(new Rect(r.x, r.y, thickness, r.height), _whiteTex);
            GUI.DrawTexture(new Rect(r.x + r.width - thickness, r.y, thickness, r.height), _whiteTex);
        }

        private void OpenSaveDirectory()
        {
            try
            {
                string dir = ResolveSaveDir();
                Directory.CreateDirectory(dir);
                if (!string.IsNullOrEmpty(_lastSavedPath) && File.Exists(_lastSavedPath))
                    Process.Start("explorer.exe", "/select,\"" + _lastSavedPath + "\"");
                else
                    Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception e)
            {
                _statusText = Tr("打开目录失败：", "Failed to open folder: ", "フォルダを開けませんでした：") + e.Message;
            }
        }

        private void OnDestroy()
        {
            try
            {
                if (_hookedCamCtrl != null)
                {
                    if (_fiNoCtrlCondition != null)
                    {
                        Delegate curNo = _fiNoCtrlCondition.GetValue(_hookedCamCtrl) as Delegate;
                        if (object.ReferenceEquals(curNo, _wrappedNoCtrl))
                            _fiNoCtrlCondition.SetValue(_hookedCamCtrl, _origNoCtrl);
                        else if (curNo != null && _wrappedNoCtrl != null)
                            _fiNoCtrlCondition.SetValue(_hookedCamCtrl, Delegate.RemoveAll(curNo, _wrappedNoCtrl));
                    }
                    if (_fiZoomCondition != null)
                    {
                        Delegate curZoom = _fiZoomCondition.GetValue(_hookedCamCtrl) as Delegate;
                        if (object.ReferenceEquals(curZoom, _wrappedZoom))
                            _fiZoomCondition.SetValue(_hookedCamCtrl, _origZoom);
                        else if (curZoom != null && _wrappedZoom != null)
                            _fiZoomCondition.SetValue(_hookedCamCtrl, Delegate.RemoveAll(curZoom, _wrappedZoom));
                    }
                }
            }
            catch { }

            CleanupRecorder();
            ReleasePreviewRt();
            Config.SettingChanged -= OnAnyConfigChanged;
            FlushConfigIfDue(true);
            Texture2D[] texes = new Texture2D[] { _whiteTex, _activeBtnTex, _captureBtnTex, _recStartBtnTex, _recStopBtnTex, _modeBtnTex, _closeTex, _closeHoverTex };
            for (int i = 0; i < texes.Length; i++)
            {
                if (texes[i] != null) { try { Destroy(texes[i]); } catch { } }
            }
            _whiteTex = null;
            _activeBtnTex = null;
            _captureBtnTex = null;
            _recStartBtnTex = null;
            _recStopBtnTex = null;
            _modeBtnTex = null;
            _closeTex = null;
            _closeHoverTex = null;
        }
    }
}
