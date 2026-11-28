# Changelog / 更新日志

> **Plugin:** `KK_QuickScreencap`（快捷比例截图器）｜ **GUID:** `meijiang.kk.quickscreencap`  
> **Authors / 作者:** `Mei-Podaeguss & Gemini-4-Hydrogen`（`槑雕 & 氢基米`）

---

## v1.4.3 (2026-11-28)
- **全代码库深度体检与零开销 / 防抖 / 线程安全加固 / Deep Audit & Zero-Overhead Hardening**：
  1. **消除拖拽与滑条时的磁盘 I/O 卡顿（配置防抖保存）**：关闭 `Config.SaveOnConfigSet` 即时写盘，改为监听 `SettingChanged` 后防抖 `0.8s` 延迟落盘（并在 `OnDestroy` 强制兜底保存），彻底告别滑块微调、`ApplyDimensions`（原连续 5 次写盘）或「一键归零」（原 11 次写盘）带来的磁盘 I/O 卡帧。
  2. **彻底消除隐藏闲置与 IMGUI 事件期的 `Camera.main` 场景扫描 + 反思缓存**：
     - 重排 `OnGUI()` 与 `SchedulePreviewUpdate()` 早退顺序，隐藏闲置或手动预览静止时 **0 次标签查找**；并新增 0.25s 活体缓存 `GetMainCameraCached()`（内部用 `CompareTag` 零字符串 GC）。
     - 在 `DrawRecordBody()` 改用 `GetCachedResourceEstimate()` 并缓存 VRAM / 系统内存 / CPU 核心数（2s 状态键缓存），消除每帧 Layout/Repaint 重复反射与 GC。
  3. **消除简易后期 LOH 内存飙升与眼睑硬接缝**：
     - 新增 `PostFxWorkspace` 工作区缓冲区复用池：预览图与后台录制线程全程复用既有缓冲区（**0 次逐帧 LOH 大数组分配**，避免长时间录屏堆内存碎片膨胀）。
     - 修复 `ApplyEyelidMask()` 在眼角与微眯低开合度下的分母截断问题（保留未截断 `colInner[x]`），消除过渡带边缘黑边硬接缝。
  4. **录屏后端并发与背压修复**：修复 `Fixed-FPS` 背压等待超时仍向满队列强塞帧的问题；为 `_recProcess` 补充 `_recProcessLock` 销毁互斥与 `CleanupRecorder()` 等待后台线程退出（防止提前关闭 `AutoResetEvent`）；后台线程文案改走纯数据 `TrByLang(_recActiveLang, ...)` 不再跨线程访问 `ConfigEntry`。
  5. **可选捕获游戏内声音（`录声音`）**：在 MP4 / WebM 模式下新增默认关闭的 `录声音` 复选框（关闭 0 开销）；开启后自动采用「实时不减速」墙钟对齐模式挂载轻量 `QuickAudioCaptureTap`（基于 Unity `AudioListener.OnAudioFilterRead`，只录游戏内原声不录桌面杂音），并在成片末尾自动 `-c:v copy -c:a aac/libopus` 无损合流音画。

## v1.4.2 (2026-11-28)
- **修复游戏本体 / 捏人界面（Maker）每帧卡成 PPT 问题 / Fix Severe Lag in Main Game & Character Maker**：
  - **根因（通过 `Assembly-CSharp.dll` IL 验证）**：① 恋活游戏本体与 `CharaStudio` 共用 `Assembly-CSharp.dll`，其中依然声明了 `Studio.Studio : Singleton<Studio.Studio>`；② `Singleton<T>.get_Instance()` 在单例为 `null` 时会调用 `UnityEngine.Object.FindObjectOfType<T>()` 扫描当前场景所有对象；③ 在捏人界面与游戏本体中并不存在 `Studio` 实例，`EnsureStudioCameraHook()` 却在每帧 `Update()` 里访问 `Studio.Studio.Instance`，导致每帧在海量捏人层级对象上全量扫描，引发严重卡顿。
  - **修复**：
    1. 在 `Awake()` 时依据 `Paths.ProcessName` 判定是否为工作室进程（`_isStudioProcess`，`studio` 字样）；非工作室进程（`Koikatu` / `KoikatsuSunshine` 游戏本体、Maker 捏人界面、VR）直接跳过 `EnsureStudioCameraHook()` 与 `Timeline` 查找，彻底做到 **0 次场景查找、0 反射开销**。
    2. 在工作室内亦增加 `Studio.Studio.IsInstance()` 前置哨兵检查，确保加载过渡期也不会因访问 `.Instance` 而触发无谓的 `FindObjectOfType`。

## v1.4.1 (2026-11-27)
- **修复与工作室镜头打架 / 滑条与窗口拖不动回归 / Fix Studio Camera Fight & Cursor Lock Regression**：
  - **根因（通过 `Assembly-CSharp.dll` IL 定位）**：① `StudioScene.<Start>` 会在第 20 帧之后执行 `Delegate.Combine(noCtrlCondition, StudioScene.NoCtrlCondition)` 将自身追加到多播委托末尾，而 C# 多播委托仅保留最后一个成员的返回值，导致本插件在 `v1.3.4` 改为仅挂接一次后返回值被 `StudioScene` 覆盖失效，从而触发 `GameCursor.SetCursorLock(true)` 锁死指针并与镜头旋转冲突；② `CameraControl.LateUpdate()` 中 `zoomCondition` 的极性为 **`false` 拦截滚轮、`true` 放行滚轮**（与 `noCtrlCondition` 相反）。
  - **修复**：
    1. 新增 **`Delegate.RemoveAll` 剥离 + 双状态无环探测重校准**（`ReconcileNoCtrlHook` / `ReconcileZoomHook`）：既能把被 `StudioScene` 等多播追加后置的钩子重新置顶，又能精准识别 `VNGE` / `CharaAnime` 等闭包包壳且绝不二次套娃（彻底杜绝栈溢出）。
    2. 修正 `WrappedZoomCondition()` 拦截极性（拦截时返回 `false`，并逐一汇总调用链）。
    3. 新增 `_panelMouseCaptured`（按住左键拖拽滑条移出面板外也不丢焦点，直到松开左键才恢复镜头）。

## v1.4.0 (2026-11-27)
- **新增「✦ 简易后期」轻量滤镜模块 / New Lightweight Post-FX Tab (`✦ 简易后期`)**：
  - **独立页签零冗杂 · 关闭零性能开销**：完整模式顶部拓展为 **`◈ 拍照截图 / ● 录制视频 · GIF / ✦ 简易后期`** 三页签；当总开关关闭或参数全为 0 时直接零成本短路（`0 ms`），原有截图与录制流程完全不增加负担。
  - **纯 C# 5 跨版本兼容（KK + KKS 通用）**：零 AssetBundle / 自定义 Shader 依赖，不污染主摄像机也不修改 `F11` 配置；支持透明 `PNG`（完整保留 `RGBA32` Alpha 通道）与后台线程视频/GIF 流式套用（不卡工作室主线程帧率）。
  - **4 种实用轻后期**：
    1. **全图高斯模糊**（强度滑块 `0–100%`，O(1) 三次分离滑动盒滤波）；
    2. **径向动感模糊**（强度 + 中心清晰半径，支持直接在预览画布上**点击/拖动**任意焦点坐标或重置居中）；
    3. **边缘色散**（强度滑块，中心保持锐利、越靠近四角产生柔和红蓝像差偏移）；
    4. **第一人称睁眼**（椭圆形眼睑柔化模糊 + 暗角遮蔽，含**睁眼度**与**边缘模糊**双滑块，额外支持**静态固定 / 缓慢睁眼 / 周期眨眼**三种录屏动态模式及预览**试看动画**按钮）。
  - **原图对比 & 负载估算联动**：提供一键**原图对比**开关与**一键归零**；开启后期录屏时「量力而行」资源预算卡会同步标注 `+后期滤镜` 并结合分辨率与帧率动态提醒。

## v1.3.4 (2026-11-27)
- **修复多插件链式挂接 `CameraControl` 导致的栈溢出闪退 / Fix `CameraControl` Hook Recursion Crash**：
  - 根因：`EnsureStudioCameraHook()` 原先在每一帧检查 `camCtrl.noCtrlCondition != _wrappedNoCtrl` 时都会重新包装，当 `VNGE`、`CharaAnime` 等其它插件在后期启动后再包装一次 `noCtrlCondition` 时，双方形成 `A -> B -> A` 双向循环委托，在工作室 `LateUpdate` 引发静默栈溢出（`StackOverflowException`）。
  - 修复：每个 `camCtrl` 实例仅在 `Time.frameCount >= 20` 后挂接一次（不重复二次包装），并在 `WrappedNoCtrlCondition()` / `WrappedZoomCondition()` 内新增 `_inNoCtrl` / `_inZoom` 重入保护锁，彻底杜绝委托循环。

## v1.3.3 (2026-11-27)
- **Win11 / Unity 5.6 系统字体扫描闪退修复 / Fix Native Crash on `CreateDynamicFontFromOSFont`**：
  - 经第 3 帧 vs 第 15 帧对比定位：在部分装有特殊/可变字体的 Win11 系统上，Unity 5.6 调用 `Font.CreateDynamicFontFromOSFont` 扫描系统字体会触发原生 FreeType 崩溃（`0xc0000005`）。
  - 本版默认关闭系统动态字体扫描（`使用系统动态字体 = false`），直接使用 Unity 内置安全字体渲染中/英/日文；仅当个别精简环境显示方框时再由用户在 `F1` 配置中手动开启。
  - 同步优化 `OnGUI()`：隐藏且未录制/无 Toast 时直接早退，彻底避免后台无谓执行 `EnsureStyles()`。

## v1.3.2 (2026-11-26)
- **底栏排版与重叠修复 / Bottom UI Layout Fix**：
  - 新增 `FormatShortcutShort()`，将 `F12 + LeftControl + LeftShift` 等冗长热键自动缩写为 **`Ctrl+F12`** / **`Ctrl+Shift+F12`** / **`Ctrl+Alt+F12`**，配合单行不换行 `_singleLineSmallStyle`，彻底消除热键提示行折行重叠。
  - 将完整模式高度调整为 `796px`、预览框高微调为 `282px` 并收紧控件行间距，确保最底行（`不改 F11 原配置`、`生成运行日志`、`打开日志`、作者署名）完整露出不被窗口下沿截断。
  - 新增统一勾选框样式 `_toggleStyle`（统一中文字体与垂直居中对齐），美化 `锁比例`、`NVENC`、`随Timeline`、`生成运行日志`。

## v1.3.1 (2026-11-26)
- **启动期崩溃与资源回收加固 / Startup Crash & `UnloadUnusedAssets` Hardening**：
  - 为 `MakeSolidTex`、`_previewRt`/`_previewTex`、`_recRt`/`_recTex` 与动态字体 `_zhFont` 统一添加 `HideFlags.HideAndDontSave`，并在 `EnsureStyles()` 中检测纹理或字体被回收时强制重建全部样式。
  - 将 `OnGUI` 与启动 Toast 延迟至 `Time.frameCount >= 15 && Camera.main != null` 后再触发，彻底避开启动期 `StudioStart` 与第 3 帧 `Resources.UnloadUnusedAssets()`（同步规避 `XUnity.AutoTranslator` 字体 Hook 冲突）。
  - `InitRecorder()` 在 `Awake()` 阶段仅绑定配置项；将 `SystemInfo`、FFmpeg 路径扫描、`Timeline` 反射、`ProbeNvencWorker`（增设异步 `stderr` 排空线程）及 `AutoResetEvent` 全部延后至打开录制页签或首次开始录制时懒加载。

## v1.3.0 (2026-11-26)
- **新增轻量化多比例视频 / GIF 录制引擎 / Lightweight Multi-Aspect Video & GIF Recorder**：
  - 完整模式顶部新增 **`◈ 拍照截图 / ● 录制视频 · GIF`** 双页签；精简模式同步新增一键录制/停止按钮；热键 **`Ctrl + Alt + F12`** 一键开始/停止录制；隐藏面板时屏幕顶部中央显示轻量悬浮 **`● REC`** 停止条。
  - **零散帧落盘流式管道**：Raw `RGB24` 帧经动态有界内存队列（4–20 帧）直推 FFmpeg `stdin` 管道；支持 **MP4**（`h264_nvenc` / `libx264`）、**WebM**（`libvpx-vp9`）与调色板优化 **GIF**（仅写单份临时流并自动清理）；自动优先探测 `VideoExport\ffmpeg\ffmpeg-64.exe` 及插件/系统 `ffmpeg.exe`。
  - **无 FFmpeg 纯 C# 兜底**：未安装 FFmpeg 时，GIF 录制自动使用零依赖纯 C# 5 `SimpleGifEncoder`（4×4 Bayer 有序抖动 + 6×6×6 RGB 立方体 + 32 阶灰度防偏色 + 零 GC 分配 LZW）直接输出动图。
  - **硬件画像与「量力而行」资源预算卡**：录制前实时计算额外显存（VRAM）、缓冲队列内存、像素吞吐（`MB/s`）、每 10 秒预估体积与磁盘剩余空间，分四档提示并在高负载时提供 **`一键优化`** 按钮，严重过载或磁盘空间不足时自动阻断保护。
  - **双同步模式与可选联动**：支持 **`逐帧丝滑`**（锁定 `Time.captureFramerate` 零丢帧）与 **`实时不减速`**（队列满时平滑丢帧保流畅）；支持时长上限（`不限 / 5s / 10s / 15s / 30s`）及可选 `Timeline` 自动从 0 秒同步起止。

## v1.2.2 (2026-11-22)
- **KK + KKS 双运行时兼容修复 / KK (Unity 5.6) & KKS (Unity 2019.4) Dual Compatibility**：
  - 将 `Texture2D.EncodeToJPG/EncodeToPNG` 改为运行时反射调度（`EnsureEncoderResolved`），在 KKS（`Unity 2019.4.9f1` + `KKS_Screencap`）优先调用 `UnityEngine.ImageConversion`，在 KK（`Unity 5.6`）回退 `Texture2D` 实例方法，消除 `ExecuteCaptureCore` 的 Mono JIT `MissingMethodException`。
  - 新增外层 `RunExecuteCaptureSafe()` 异常保护，防止任何异常导致 `_capturing` 状态锁死。

## v1.2.1 (2026-11-21)
- **运行日志与超时保护 / Runtime Debug Log & Stall Watchdogs**：
  - 完整模式底栏新增 **`生成运行日志`** 复选框与 **`打开日志`** 按钮，实时写入 `UserData\cap\KK_QuickScreencap_DebugLog.txt`。
  - 新增 `CheckWatchdogs()`：协程超时自动走同步兜底或复位，避免极端环境下长期卡在「正在渲染截图…」。

## v1.2.0 (2026-11-21)
- **拖动防回拉、真亮度预览与三语发布**：
  - 链式挂接 `Studio.CameraControl.noCtrlCondition` 与 `zoomCondition`，悬停或拖动窗口时不再触发镜头旋转与鼠标锁死。
  - 改用 `linear=true` 纹理加载预览像素与 UI 纯色纹理，修复 Linear 色彩空间下预览偏暗。
  - 新增标题栏 **`中文 / English / 日本語`** 三语切换与底部署名。

## v1.1.0 (2026-11-21)
- 热键改用 **`Ctrl + F12`**（开关面板）与 **`Ctrl + Shift + F12`**（后台截图），避开 `F11`（Screencap）与 `F12`（画面旋转）。
- 新增 **完整模式 / 精简模式** 一键切换与深色自绘面板、红色关闭按钮。

## v1.0.0 (2026-11-21)
- 初版发布：实时比例取景预览、横竖比例预设（`4:3` / `16:9` / `21:9` / `3:4` / `9:16` / `9:21` / `随主屏` / `⇄ 互换`）、自由比例与滑块、`720p–4K` 短边档位、独立 `PNG`（含 `rgAlpha` / `blackout`）/ `JPG` 导出及 `1x–4x` 超采样，全程不修改 `F11` 原版配置。
