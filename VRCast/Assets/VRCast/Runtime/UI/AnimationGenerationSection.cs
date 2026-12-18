using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using VRCast.Avatars;
using VRCast.Core;
using VRCast.Platform;
using VRCast.Tracking;

namespace VRCast.UI
{
    /// <summary>Creates a Humanoid animation clip by sampling a video with the MediaPipe pose model.</summary>
    public sealed class AnimationGenerationSection : IDisposable
    {
        private readonly AvatarSession _session;
        private readonly AppSettings _settings;
        private readonly FbtSidecarProcess _sidecar;
        private readonly Queue<string> _lines = new Queue<string>();
        private string _videoPath = string.Empty;
        private string _outputPath = string.Empty;
        private string _temporaryJsonl;
        private string _status = string.Empty;
        private string _progress = string.Empty;
        private int _sampleFps = 15;
        private NativeProcess _process;
        private LoadedAvatar _targetAvatar;

        public AnimationGenerationSection(AvatarSession session, AppSettings settings, FbtSidecarProcess sidecar)
        {
            _session = session;
            _settings = settings;
            _sidecar = sidecar;
        }

        public void Draw()
        {
            DrainOutput();
            CompleteIfExited();
            GuiControls.BeginCard(Loc.T("Generate an animation from video", ".anim生成", "동영상에서 애니메이션 생성",
                "从视频生成动画", "從影片產生動畫"));
            GuiControls.Hint(Loc.T(
                "Sample a video with MediaPipe and export the detected body pose as a Humanoid .anim clip.",
                "動画をMediaPipeで解析し、検出した全身ポーズをHumanoid用.animとして出力します。",
                "MediaPipe로 영상을 분석해 전신 포즈를 Humanoid .anim으로 내보냅니다.",
                "使用 MediaPipe 分析视频，并将检测到的全身姿势导出为 Humanoid .anim。",
                "使用 MediaPipe 分析影片，並將偵測到的全身姿勢匯出為 Humanoid .anim。"));

            LoadedAvatar avatar = _session != null ? _session.Current : null;
            bool ready = avatar != null && avatar.IsHumanoid;
            GuiControls.Hint(ready
                ? Loc.T("Target avatar: ", "対象アバター: ", "대상 아바타: ", "目标虚拟形象：", "目標虛擬形象：") + avatar.Name
                : Loc.T("Load a Humanoid avatar first.", "先にHumanoidアバターを読み込んでください。", "먼저 Humanoid 아바타를 불러오세요.",
                    "请先加载 Humanoid 虚拟形象。", "請先載入 Humanoid 虛擬形象。"));

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T("Choose video", "動画を選択", "영상 선택", "选择视频", "選擇影片"), GUILayout.Height(30f)))
                ChooseVideo();
            GUILayout.Label(string.IsNullOrEmpty(_videoPath) ? Loc.T("No video selected", "動画未選択", "영상 미선택", "未选择视频", "未選擇影片") : Path.GetFileName(_videoPath),
                UiTheme.Current.Hint, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T("Output .anim", ".animの保存先", ".anim 저장 위치", ".anim 输出位置", ".anim 輸出位置"), GUILayout.Height(30f)))
                ChooseOutput();
            GUILayout.Label(string.IsNullOrEmpty(_outputPath) ? Loc.T("No output selected", "保存先未選択", "저장 위치 미선택", "未选择输出位置", "未選擇輸出位置") : Path.GetFileName(_outputPath),
                UiTheme.Current.Hint, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("Sampling rate", "サンプリング", "샘플링", "采样率", "取樣率"), GUILayout.Width(100f));
            if (GUILayout.Toggle(_sampleFps == 15, "15 FPS", GUI.skin.button)) _sampleFps = 15;
            if (GUILayout.Toggle(_sampleFps == 30, "30 FPS", GUI.skin.button)) _sampleFps = 30;
            GUILayout.EndHorizontal();

            bool working = _process != null;
            GUI.enabled = ready && _sidecar != null && _sidecar.ModelFilesReady && !working
                && !string.IsNullOrEmpty(_videoPath) && !string.IsNullOrEmpty(_outputPath);
            if (GUILayout.Button(working ? Loc.T("Analyzing video…", "動画を解析中…", "영상 분석 중…", "正在分析视频…", "正在分析影片…")
                    : Loc.T("Generate .anim", ".animを生成", ".anim 생성", "生成 .anim", "產生 .anim"), GUILayout.Height(34f)))
                StartExport();
            GUI.enabled = true;
            if (_sidecar != null && !_sidecar.ModelFilesReady)
                GuiControls.Hint(Loc.T("Install the MediaPipe models from the Full-body tracking tab first.",
                    "先に全身トラッキングタブでMediaPipeモデルを取得してください。", "먼저 전신 트래킹 탭에서 MediaPipe 모델을 받으세요.",
                    "请先在全身追踪页面获取 MediaPipe 模型。", "請先在全身追蹤頁面取得 MediaPipe 模型。"));

            if (working && GUILayout.Button(Loc.T("Cancel", "キャンセル", "취소", "取消", "取消"))) Cancel();
            if (!string.IsNullOrEmpty(_progress)) GuiControls.Hint(_progress);
            if (!string.IsNullOrEmpty(_status)) GuiControls.Hint(_status);
            GuiControls.EndCard();
        }

        private void ChooseVideo()
        {
            string path = FileDialog.OpenFile(Loc.T("Choose video", "動画を選択", "영상 선택", "选择视频", "選擇影片"),
                "Video", new[] { ".mp4", ".mov", ".avi", ".mkv" }, _videoPath);
            if (path != null) _videoPath = path;
        }

        private void ChooseOutput()
        {
            string initial = !string.IsNullOrEmpty(_outputPath) ? _outputPath : _videoPath;
            string fileName = !string.IsNullOrEmpty(_videoPath) ? Path.GetFileNameWithoutExtension(_videoPath) + ".anim" : "motion.anim";
            string path = FileDialog.SaveFile(Loc.T("Save animation clip", ".animを保存", ".anim 저장", ".anim 저장", ".anim 저장"),
                "Unity animation", ".anim", initial, fileName);
            if (path != null) _outputPath = path;
        }

        private void StartExport()
        {
            try
            {
                _temporaryJsonl = Path.Combine(Application.temporaryCachePath, "vrcast-animation-" + Guid.NewGuid().ToString("N") + ".jsonl");
                _targetAvatar = _session.Current;
                _progress = string.Empty;
                _status = Loc.T("Starting MediaPipe…", "MediaPipeを起動中…", "MediaPipe 시작 중…", "正在启动 MediaPipe…", "正在啟動 MediaPipe…");
                _process = _sidecar.StartVideoPoseExport(_videoPath, _temporaryJsonl, _sampleFps,
                    _settings.experimentalFbtUseGpu, line => { lock (_lines) _lines.Enqueue(line); });
            }
            catch (Exception e)
            {
                _process?.Dispose();
                _process = null;
                _status = Loc.T("Could not start video analysis: ", "動画解析を開始できません: ", "영상 분석을 시작할 수 없습니다: ",
                    "无法启动视频分析：", "無法啟動影片分析：") + e.Message;
            }
        }

        private void DrainOutput()
        {
            lock (_lines)
            {
                while (_lines.Count > 0)
                {
                    string line = _lines.Dequeue();
                    if (line.StartsWith("PROGRESS:", StringComparison.Ordinal)) _progress = line.Substring(9).Trim();
                    else if (!string.IsNullOrWhiteSpace(line)) _status = line;
                }
            }
        }

        private void CompleteIfExited()
        {
            if (_process == null || !_process.HasExited) return;
            int exitCode = _process.ExitCode;
            _process.Dispose();
            _process = null;
            if (exitCode != 0)
            {
                _status = Loc.T("Video analysis failed. Check the log for details.", "動画解析に失敗しました。ログを確認してください。",
                    "영상 분석에 실패했습니다. 로그를 확인하세요.", "视频分析失败，请查看日志。", "影片分析失敗，請查看記錄。");
                CleanupTemporary();
                return;
            }

            try
            {
                var frames = new List<FbtFrame>();
                using (var reader = new StreamReader(_temporaryJsonl, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        if (FbtPacket.TryParseFrame(line, out FbtFrame frame)) frames.Add(frame);
                }
                LoadedAvatar avatar = _session != null ? _session.Current : null;
                if (avatar == null || avatar != _targetAvatar || !avatar.IsHumanoid)
                    throw new InvalidOperationException("The target avatar changed during video analysis. Start again with the intended Humanoid avatar loaded.");
                FbtAnimationClipExporter.Export(_outputPath, _targetAvatar.Animator, frames, _settings.experimentalFbtUserHeight);
                _status = Loc.T("Saved ", "保存しました: ", "저장됨: ", "已保存：", "已儲存：") + _outputPath;
                _progress = "100%";
            }
            catch (Exception e)
            {
                _status = Loc.T("Could not create .anim: ", ".animを作成できません: ", ".anim을 만들 수 없습니다: ",
                    "无法创建 .anim：", "無法建立 .anim：") + e.Message;
                Debug.LogException(e);
            }
            finally
            {
                CleanupTemporary();
                _targetAvatar = null;
            }
        }

        private void Cancel()
        {
            if (_process != null)
            {
                _process.Kill();
                _process.Dispose();
                _process = null;
            }
            CleanupTemporary();
            _targetAvatar = null;
            _status = Loc.T("Canceled", "キャンセルしました", "취소됨", "已取消", "已取消");
        }

        private void CleanupTemporary()
        {
            if (string.IsNullOrEmpty(_temporaryJsonl)) return;
            try { if (File.Exists(_temporaryJsonl)) File.Delete(_temporaryJsonl); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _temporaryJsonl = null;
        }

        public void Dispose()
        {
            if (_process != null)
            {
                _process.Kill();
                _process.Dispose();
                _process = null;
            }
            CleanupTemporary();
            _targetAvatar = null;
        }
    }
}
