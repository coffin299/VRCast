using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using VRCast.Animations;
using VRCast.Avatars;
using VRCast.Core;
using VRCast.Platform;
using VRCast.Tracking;

namespace VRCast.UI
{
    /// <summary>Creates a Humanoid animation clip by sampling a video with the selected full-body pose model, and previews it on the loaded avatar.</summary>
    public sealed class AnimationGenerationSection : IDisposable
    {
        private readonly AvatarSession _session;
        private readonly AppSettings _settings;
        private readonly FbtSidecarProcess _sidecar;
        private readonly Queue<string> _lines = new Queue<string>();
        private string _videoPath = string.Empty;
        private string _outputPath = string.Empty;
        private string _previewPath = string.Empty;
        private string _temporaryJsonl;
        private string _status = string.Empty;
        private string _progress = string.Empty;
        private string _previewStatus = string.Empty;
        private int _sampleFps = 15;
        private bool _previewLoop = true;
        private NativeProcess _process;
        private LoadedAvatar _targetAvatar;
        private BodyAnimationPreview _preview;
        private int _previewAvatarId;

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
            SyncPreviewLifecycle();

            GuiControls.BeginCard(Loc.T("Generate an animation from video", ".anim生成", "동영상에서 애니메이션 생성",
                "从视频生成动画", "從影片產生動畫"));
            GuiControls.Hint(Loc.T(
                "Sample a video with the selected full-body model and export the detected pose as a Humanoid .anim clip.",
                "選んでいる全身モデルで動画を解析し、検出した全身ポーズをHumanoid用.animとして出力します。",
                "선택한 전신 모델로 영상을 분석해 전신 포즈를 Humanoid .anim으로 내보냅니다.",
                "使用所选全身模型分析视频，并将检测到的全身姿势导出为 Humanoid .anim。",
                "使用所選全身模型分析影片，並將偵測到的全身姿勢匯出為 Humanoid .anim。"));

            LoadedAvatar avatar = _session != null ? _session.Current : null;
            bool ready = avatar != null && avatar.IsHumanoid;
            GuiControls.Hint(ready
                ? Loc.T("Target avatar: ", "対象アバター: ", "대상 아바타: ", "目标虚拟形象：", "目標虛擬形象：") + avatar.Name
                : Loc.T("Load a Humanoid avatar first.", "先にHumanoidアバターを読み込んでください。", "먼저 Humanoid 아바타를 불러오세요.",
                    "请先加载 Humanoid 虚拟形象。", "請先載入 Humanoid 虛擬形象。"));

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T("Choose video", "動画を選択", "영상 선택", "选择视频", "選擇影片"), GUILayout.Height(30f)))
                ChooseVideo();
            if (GUILayout.Button(Loc.T("Pose replay", "姿勢リプレイ", "자세 리플레이", "姿态回放", "姿態重播"), GUILayout.Height(30f)))
            {
                string path = FileDialog.OpenFile("Pose replay", "JSON Lines", new[] { ".jsonl" }, _videoPath);
                if (path != null) _videoPath = path;
            }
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

            bool replay = string.Equals(Path.GetExtension(_videoPath), ".jsonl", StringComparison.OrdinalIgnoreCase);
            bool working = _process != null;
            GUI.enabled = ready && (replay || (_sidecar != null && _sidecar.ModelFilesReady)) && !working
                && !string.IsNullOrEmpty(_videoPath) && !string.IsNullOrEmpty(_outputPath);
            if (GUILayout.Button(working ? Loc.T("Analyzing video…", "動画を解析中…", "영상 분석 중…", "正在分析视频…", "正在分析影片…")
                    : Loc.T("Generate .anim", ".animを生成", ".anim 생성", "生成 .anim", "產生 .anim"), GUILayout.Height(34f)))
                StartExport();
            GUI.enabled = true;
            if (!replay && _sidecar != null && !_sidecar.ModelFilesReady)
                GuiControls.Hint(Loc.T("Download the full-body tracking models first.",
                    "先に全身トラッキングタブでモデルを取得してください。", "먼저 전신 트래킹 탭에서 모델을 받으세요.",
                    "请先在全身追踪页面下载模型。", "請先在全身追蹤頁面下載模型。"));

            if (working && GUILayout.Button(Loc.T("Cancel", "キャンセル", "취소", "取消", "取消"))) Cancel();
            if (!string.IsNullOrEmpty(_progress)) GuiControls.Hint(_progress);
            if (!string.IsNullOrEmpty(_status)) GuiControls.Hint(_status);
            GuiControls.EndCard();

            DrawPreviewCard(avatar, ready);
        }

        private void DrawPreviewCard(LoadedAvatar avatar, bool ready)
        {
            GuiControls.BeginCard(Loc.T("Preview on avatar", "アバターでプレビュー", "아바타에서 미리보기",
                "在虚拟形象上预览", "在虛擬形象上預覽"));
            GuiControls.Hint(Loc.T(
                "Play a generated .anim on the loaded Humanoid avatar. Body tracking and idle motion pause while previewing.",
                "生成した.animを読み込み中のHumanoidアバターで再生します。プレビュー中は体のトラッキングと待機モーションを止めます。",
                "생성한 .anim을 불러온 Humanoid 아바타에서 재생합니다. 미리보기 중에는 몸 트래킹과 대기 모션을 멈춥니다.",
                "在已加载的 Humanoid 虚拟形象上播放生成的 .anim。预览期间会暂停身体追踪和待机动作。",
                "在已載入的 Humanoid 虛擬形象上播放產生的 .anim。預覽期間會暫停身體追蹤與待機動作。"));

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T("Choose .anim", ".animを選択", ".anim 선택", "选择 .anim", "選擇 .anim"), GUILayout.Height(30f)))
                ChoosePreview();
            GUILayout.Label(string.IsNullOrEmpty(_previewPath)
                    ? Loc.T("No .anim selected", ".anim未選択", ".anim 미선택", "未选择 .anim", "未選擇 .anim")
                    : Path.GetFileName(_previewPath),
                UiTheme.Current.Hint, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            _previewLoop = GUILayout.Toggle(_previewLoop, Loc.T("Loop", "ループ", "반복", "循环", "循環"));

            bool playing = _preview != null && _preview.IsPlaying;
            if (playing && _preview.Loop != _previewLoop)
                _preview.Loop = _previewLoop;

            GUILayout.BeginHorizontal();
            GUI.enabled = ready && !string.IsNullOrEmpty(_previewPath) && File.Exists(_previewPath) && !playing;
            if (GUILayout.Button(Loc.T("Play", "再生", "재생", "播放", "播放"), GUILayout.Height(34f)))
                StartPreview(avatar);
            GUI.enabled = playing;
            if (GUILayout.Button(Loc.T("Stop", "停止", "정지", "停止", "停止"), GUILayout.Height(34f)))
                StopPreview();
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            if (playing)
            {
                float length = Mathf.Max(_preview.Length, 0.0001f);
                float t = Mathf.Clamp(_preview.Time, 0f, length);
                GuiControls.Hint(string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} s", t, length));
            }

            if (!string.IsNullOrEmpty(_previewStatus)) GuiControls.Hint(_previewStatus);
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
            if (path != null)
            {
                _outputPath = path;
                _previewPath = path;
            }
        }

        private void ChoosePreview()
        {
            string initial = !string.IsNullOrEmpty(_previewPath) ? _previewPath : _outputPath;
            string path = FileDialog.OpenFile(Loc.T("Choose animation clip", ".animを選択", ".anim 선택", "选择 .anim", "選擇 .anim"),
                "Unity animation", new[] { ".anim" }, initial);
            if (path != null) _previewPath = path;
        }

        private void StartExport()
        {
            StopPreview();
            if (string.Equals(Path.GetExtension(_videoPath), ".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                _targetAvatar = _session.Current;
                BuildClip(_videoPath, true);
                return;
            }
            try
            {
                _temporaryJsonl = Path.Combine(Application.temporaryCachePath, "vrcast-animation-" + Guid.NewGuid().ToString("N") + ".jsonl");
                _targetAvatar = _session.Current;
                _progress = string.Empty;
                _status = Loc.T("Starting pose analysis…", "姿勢の解析を開始しています…", "자세 분석을 시작하는 중…", "正在开始姿势分析…", "正在開始姿勢分析…");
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

            BuildClip(_temporaryJsonl, false);
        }

        private void BuildClip(string source, bool replay)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(_outputPath), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Choose a different output path.");
                if (replay && new FileInfo(source).Length > 64L * 1024 * 1024)
                    throw new IOException("Replay limit: 64 MiB per clip. Split the capture before importing it.");
                var frames = new List<FbtFrame>();
                using (var reader = new StreamReader(source, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        if (FbtPacket.TryParseFrame(line, out FbtFrame frame)) frames.Add(frame);
                }
                LoadedAvatar avatar = _session != null ? _session.Current : null;
                if (avatar == null || avatar != _targetAvatar || !avatar.IsHumanoid)
                    throw new InvalidOperationException("The target avatar changed during video analysis. Start again with the intended Humanoid avatar loaded.");
                FbtAnimationClipExporter.Export(_outputPath, _targetAvatar.Animator, frames, _settings.experimentalFbtUserHeight,
                    _settings.experimentalFbtStandWhenFeetHidden, _settings.BodyMirror);
                _status = Loc.T("Saved ", "保存しました: ", "저장됨: ", "已保存：", "已儲存：") + _outputPath;
                _progress = "100%";
                _previewPath = _outputPath;
                _previewStatus = Loc.T("Ready to preview.", "プレビューできます。", "미리볼 수 있습니다.", "可以预览。", "可以預覽。");
            }
            catch (Exception e)
            {
                _status = Loc.T("Could not create .anim: ", ".animを作成できません: ", ".anim을 만들 수 없습니다: ",
                    "无法创建 .anim：", "無法建立 .anim：") + e.Message;
                Debug.LogException(e);
            }
            finally
            {
                if (!replay) CleanupTemporary();
                _targetAvatar = null;
            }
        }

        private void StartPreview(LoadedAvatar avatar)
        {
            if (avatar == null || avatar.Instance == null || !avatar.IsHumanoid)
            {
                _previewStatus = Loc.T("Load a Humanoid avatar first.", "先にHumanoidアバターを読み込んでください。",
                    "먼저 Humanoid 아바타를 불러오세요.", "请先加载 Humanoid 虚拟形象。", "請先載入 Humanoid 虛擬形象。");
                return;
            }

            if (string.IsNullOrEmpty(_previewPath) || !File.Exists(_previewPath))
            {
                _previewStatus = Loc.T("Choose a .anim file first.", "先に.animを選んでください。", ".anim을 먼저 선택하세요.",
                    "请先选择 .anim 文件。", "請先選擇 .anim 檔案。");
                return;
            }

            if (!BodyAnimationClip.TryLoad(_previewPath, out BodyAnimationClip clip, out BodyAnimationError error))
            {
                _previewStatus = DescribePreviewError(error);
                return;
            }

            BodyAnimationPreview player = avatar.Instance.GetComponent<BodyAnimationPreview>()
                ?? avatar.Instance.AddComponent<BodyAnimationPreview>();
            if (!player.Play(avatar.Instance.transform, clip, _previewLoop))
            {
                _previewStatus = Loc.T(
                    "No matching bones found. Preview with the same Humanoid avatar used to generate the .anim.",
                    "一致するボーンがありません。生成時と同じHumanoidアバターでプレビューしてください。",
                    "일치하는 본이 없습니다. 생성에 사용한 것과 같은 Humanoid 아바타로 미리보세요.",
                    "未找到匹配的骨骼。请用生成 .anim 时相同的 Humanoid 虚拟形象预览。",
                    "找不到相符的骨骼。請用產生 .anim 時相同的 Humanoid 虛擬形象預覽。");
                return;
            }

            _preview = player;
            _previewAvatarId = avatar.Instance.GetInstanceID();
            _previewStatus = Loc.T("Playing…", "再生中…", "재생 중…", "播放中…", "播放中…");
        }

        private void StopPreview()
        {
            bool wasPlaying = _preview != null && _preview.IsPlaying;
            if (_preview != null)
            {
                _preview.Stop();
                _preview = null;
            }

            _previewAvatarId = 0;
            if (wasPlaying)
                _previewStatus = Loc.T("Stopped.", "停止しました。", "정지됨.", "已停止。", "已停止。");
        }

        private void SyncPreviewLifecycle()
        {
            if (_preview == null) return;

            LoadedAvatar avatar = _session != null ? _session.Current : null;
            GameObject instance = avatar != null ? avatar.Instance : null;

            // アバター差し替え・破棄を追従する
            if (instance == null || instance.GetInstanceID() != _previewAvatarId)
            {
                StopPreview();
                return;
            }

            // ループなし再生の自然終了
            if (!_preview.IsPlaying)
            {
                _preview = null;
                _previewAvatarId = 0;
                _previewStatus = Loc.T("Finished.", "再生が終わりました。", "재생이 끝났습니다.", "播放结束。", "播放結束。");
            }
        }

        private static string DescribePreviewError(BodyAnimationError error)
        {
            switch (error)
            {
                case BodyAnimationError.TooLarge:
                    return Loc.T("The .anim file is too large (max about 2 GB).",
                        ".animが大きすぎます（上限は約 2 GB）。",
                        ".anim이 너무 큽니다(상한 약 2 GB).",
                        ".anim 文件过大（上限约 2 GB）。",
                        ".anim 檔案過大（上限約 2 GB）。");
                case BodyAnimationError.NotText:
                    return Loc.T("Binary .anim files cannot be previewed. Use a text .anim.",
                        "バイナリ形式の.animはプレビューできません。テキスト形式を使ってください。",
                        "바이너리 .anim은 미리볼 수 없습니다. 텍스트 형식을 사용하세요.",
                        "无法预览二进制 .anim。请使用文本格式。",
                        "無法預覽二進位 .anim。請使用文字格式。");
                case BodyAnimationError.NotAnimationClip:
                    return Loc.T("This file is not an AnimationClip.", "AnimationClipではありません。",
                        "AnimationClip이 아닙니다.", "不是 AnimationClip。", "不是 AnimationClip。");
                case BodyAnimationError.NoTransformCurves:
                    return Loc.T("No body bone curves found in this .anim.",
                        "この.animに体のボーンのカーブがありません。",
                        "이 .anim에 몸 본 커브가 없습니다.",
                        "此 .anim 中没有身体骨骼曲线。",
                        "此 .anim 中沒有身體骨骼曲線。");
                case BodyAnimationError.Malformed:
                    return Loc.T("Could not parse the .anim file.", ".animを読めませんでした。",
                        ".anim을 읽지 못했습니다.", "无法解析 .anim。", "無法解析 .anim。");
                default:
                    return Loc.T("Could not open the .anim file.", ".animを開けませんでした。",
                        ".anim을 열 수 없습니다.", "无法打开 .anim。", "無法開啟 .anim。");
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
            StopPreview();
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
