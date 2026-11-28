# KK_QuickScreencap（快捷比例截图器）

> **v1.4.3** ｜ License: **[GNU GPL v3.0](./LICENSE)** ｜ Authors: **[MEI-Podargidae (`槑雕`)](https://www.pixiv.net/users/126202762) & Gemini-4-Hydrogen (`氢基米`)**  
> Runtime Compatibility: **Koikatu (KK, Unity 5.6)** & **Koikatsu Sunshine (KKS, Unity 2019.4)** / **CharaStudio**  
> Language: [简体中文](#简体中文) | [English](#english) | [日本語](#日本語) | [Changelog](./CHANGELOG.md) | [Pixiv 主页](https://www.pixiv.net/users/126202762)

---

<a id="简体中文"></a>
## 简体中文

### 插件定位与碎碎念
> 这其实只是一个 KK 创作者为了解决日常几个小痛点，一点点“重复造轮子 + 堆料”拼出来的小工具。  
> 整个思路就是把最常用的几个基础功能集成到一起，尽量做到**简单化、傻瓜化、点开就能用**。  
> 如果你需要更专业、参数更细腻完整的画质调校、后期渲染或录像管线，**依然强烈建议使用前辈们已经非常完备的成熟插件**（如 `Screencap`、`VideoExport`、`Graphics`、`Timeline` 等）。  
> 要说本插件算得上一点小创新的地方，大概就是加了一个**可预览任意比例（哪怕超出当前屏幕宽度，例如 `16:9` 屏幕实时预览 `21:9` 或竖屏 `9:16`）的实时取景框**，所见即所得，点击即拍即录。

### 核心功能
1. **多比例实时取景预览 & 独立拍照（`◈ 拍照截图`）**
   - 即使在 `16:9` 主屏上，也能在取景小窗内实时看到 `21:9`、`4:3`、`1:1` 或竖版 `9:16` / `9:21` / `3:4` 的真实构图与对齐亮度，支持三分线与“主屏视野对比框”叠加。
   - **独立单次导出**：支持按插件内设定随时截取 PNG（常规 / `rgAlpha` 透明抠图 / `blackout` 纯黑抠图）与 JPG（`60–100`），检测到 `Screencap` 时自动协同其景深与后期钩子。
   - 支持 **完整模式 / 精简模式** 一键切换、**中 / 英 / 日** 三语切换，以及在 CharaStudio 悬停/拖拽窗口或滑条时自动屏蔽镜头旋转与指针锁死（同时对游戏本体 / Maker 捏人界面保持零扫描零开销）。
2. **轻量化视频 / GIF 录制（`● 录制视频 / GIF`）**
   - 直接联动当前取景比例录制 `360p / 480p / 720p / 1080p`，Raw `RGB24` 帧通过内存队列直推本机 FFmpeg `stdin` 管道（支持 **MP4** `h264_nvenc`/`libx264`、**WebM** `libvpx-vp9`、调色板 **GIF**）；**没有 FFmpeg 时也能用内置纯 C# 引擎直接录 GIF**。
   - 录制前实时检测本机显存 / 内存 / CPU / 磁盘余量并给出 **“量力而行”负载提示与一键优化**；支持 `逐帧丝滑` / `实时不减速`、时长上限及 `Timeline` 自动起止；**支持勾选 `录声音`（自动切至实时模式通过 `AudioListener` 捕获游戏内原声混流进 MP4 / WebM，不录桌面杂音）**。
3. **可选「✦ 简易后期」（关闭时 0 性能开销）**
   - 仅带简单强度条的傻瓜式后期：**全图高斯模糊**、**径向动感模糊**（支持直接在预览图上点击/拖动中心点）、**边缘色散**、**第一人称睁眼**（椭圆形模糊暗角遮蔽，可选录制时缓慢睁眼/周期眨眼动态）。关闭总开关或参数归零时 `0 ms` 短路。

### 安装与默认快捷键
1. 前往右侧 **[Releases](../../releases)** 下载最新压缩包（`KK_QuickScreencap_v*.zip`），解压后将包内的 `BepInEx` 文件夹合并到游戏根目录（确保 `BepInEx\plugins\KK_QuickScreencap.dll` 就位）。
2. 推荐前置：**BepInEx 5.x**；软依赖：`Screencap.dll`（缺失时自动降级相机直出）、`ffmpeg.exe`（仅 MP4/WebM 需要，自动复用 `VideoExport\ffmpeg\ffmpeg-64.exe`）。

| 默认快捷键 | 功能 | 说明 |
|---|---|---|
| **`Ctrl + F12`** | 打开 / 关闭面板 | 避开原版常用的 `F11` 与 `F12` 快捷键 |
| **`Ctrl + Shift + F12`** | 后台直接截一张 | 不弹窗按当前插件设定直接导出，默认保存至 `UserData\cap\` |
| **`Ctrl + Alt + F12`** | 开始 / 停止录制 | 隐藏面板录制时顶部显示轻量悬浮 `● REC` 停止条 |

---

<a id="english"></a>
## English

### Project Positioning
> **Honest Note:** This is a humble, personal utility built piece by piece by a Koikatu creator to scratch a few everyday itching pain points—basically reinventing a few tiny wheels and stacking everyday conveniences together into one **foolproof, click-and-go** UI.  
> If you need deep, studio-grade rendering control, color grading, or full capture pipelines, **please rely on the mature, comprehensive classics made by our predecessors** (`Screencap`, `VideoExport`, `Graphics`, `Timeline`, etc.).  
> The only small original twist here is a **live multi-aspect viewfinder window** that lets you preview compositions even wider/taller than your monitor (e.g., `21:9` or portrait `9:16` on a `16:9` display) before you shoot or record.

### Highlights
- **Live Aspect Viewfinder & Photo Capture (`◈ Photo Capture`)**: True-brightness linear-corrected preview (`4:3`, `16:9`, `21:9`, `1:1`, portrait `3:4` / `9:16` / `9:21`, custom ratios), Rule-of-Thirds grid, main-screen FOV comparison frame, Full / Compact mode switch, and `EN / 中文 / 日本語` UI. Uses `Screencap` hooks per shot (`PNG` with `Alpha/Blackout` or `JPG`, `1x–4x` SS) and works on both **KK (Unity 5.6)** and **KKS (Unity 2019.4)**.
- **Lightweight Streaming Video / GIF Recorder (`● Record Video / GIF`)**: Streams bounded raw `RGB24` queues straight into your existing `ffmpeg` (`VideoExport\ffmpeg\ffmpeg-64.exe` / PATH) for **MP4** (`h264_nvenc` / `libx264`), **WebM** (`libvpx-vp9`), or palette **GIF**—or falls back to the built-in pure-C# GIF89a encoder with zero external tools. Includes hardware budget checks + 1-click **Auto-Tune**, optional **Timeline** sync, and an optional **`Audio`** toggle (captures in-game `AudioListener` sound into MP4/WebM in `Live-FPS` mode without desktop noise).
- **Optional Simple Post-FX (`✦ Post-FX`, 0 ms overhead when OFF)**: Four slider-only effects (**Gaussian Blur**, **Radial Blur** with click-to-focus on preview, **Edge Chromatic Aberration**, and **POV Eyelid Blur/Mask** with static/wake-open/blink modes). Preserves PNG alpha and runs on the background writer thread during recording.

### Installation & Hotkeys
Download the release zip from **[Releases](../../releases)** and merge `BepInEx` into your Koikatu / KKS / CharaStudio root directory.
- **`Ctrl + F12`**: Toggle window
- **`Ctrl + Shift + F12`**: Instant background screenshot (`UserData\cap\`)
- **`Ctrl + Alt + F12`**: Start / Stop Video or GIF recording

---

<a id="日本語"></a>
## 日本語

### プラグインの位置づけについて
> 本プラグインは、コイカツの一作者が制作中の小さな不便を解消するために、少しずつ「車輪の再発明」と便利機能を積み上げて作った素朴な個人用ツールです。  
> あくまで**基本的な機能をシンプルかつ直感的にまとめた「お気楽ツール」**であり、本格的で細かな画質設定・ポストエフェクト・動画収録を行う場合は、**偉大な先人たちの完成度の高いプラグイン（`Screencap`・`VideoExport`・`Graphics`・`Timeline` 等）のご利用をおすすめします**。  
> ささやかな工夫点としては、**現在お使いのモニター比率を超える画角（例：`16:9` 画面で `21:9` や縦長 `9:16`）をそのまま確認できるリアルタイム比率プレビュー窓**を備えたところです。

### 主な機能・導入方法
- **`◈ 静止画撮影`**: `4:3` / `16:9` / `21:9` / `1:1` / 縦 `3:4` / `9:16` / `9:21` / 自由比率プレビュー、`PNG`（透過対応）・`JPG`・`1x–4x` SS（KK / KKS 両対応、完全版・簡易版・3言語切替）。
- **`● 動画 / GIF 録画`**: 中間連番ファイル無しの軽量ストリーミング録画（`MP4` / `WebM` / `GIF`、FFmpeg 無し時は内蔵 GIF89a で動作）＋ VRAM/負荷見積り＆ワンクリック最適化。任意の **`音声`** チェックでゲーム内サウンドも MP4 / WebM へ同時録音可能（実時間モードで動作）。
- **`✦ 簡易補正`（オフ時負荷ゼロ）**: スライダー中心の軽量エフェクト（全体ぼかし / プレビュークリック中心指定の放射ぼかし / 周辺色収差 / 一人称開眼マスク＆まばたき動画）。
- **導入**: **[Releases](../../releases)** から Zip を落とし、`BepInEx` フォルダをゲームルートにコピーしてください（`Ctrl+F12` 開閉 / `Ctrl+Shift+F12` 即時撮影 / `Ctrl+Alt+F12` 録画）。

---

## Build from Source / 从源码编译

Requires `.NET Framework 4.x` (`csc.exe`), `Python 3`, and a local Koikatu / KKS / CharaStudio installation (for assembly references — game DLLs are never distributed in this repository):

```bat
set KK_GAME_DIR=C:\Path\To\Koikatu
python 编译.py
powershell -ExecutionPolicy Bypass -File 工具\成员核验.ps1
```

Compiled output will be written to `发布\KK_QuickScreencap.dll`. (Developers may also place `"kk_dir"` inside a git-ignored `.local_paths.json` file.)

---

## Acknowledgements / 前辈项目致谢

This plugin builds upon or softly integrates at runtime via reflection / external CLI with these outstanding community projects (no third-party source code or binaries are bundled in this repository):
- **[BepInEx](https://github.com/BepInEx/BepInEx)** (LGPL-2.1) — Modding framework
- **[IllusionMods / BepisPlugins (`Screencap`)](https://github.com/IllusionMods/BepisPlugins)** (GPL-3.0) — Inspiration and optional per-shot capture hook integration
- **VideoExport / FFmpeg** — Inspiration and optional external CLI pipe support if installed by user
- **Timeline** — Optional runtime playback sync in CharaStudio

---

## Author / 作者主页 / 作者プロフィール

- **Pixiv**: https://www.pixiv.net/users/126202762 （槑雕 / MEI-Podargidae — 平时主要发些恋活工作室场景与摄影图，插件用着顺手的话欢迎来 Pixiv 逛逛～ / Feel free to drop by my Pixiv for Koikatu studio works & screenshots! / コイカツのスタジオ作品などを投稿しています。よければ Pixiv にも遊びに来てください！）

---

## License

Licensed under the **[GNU General Public License v3.0](./LICENSE)**.
