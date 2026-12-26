using UnityEngine;
using VRCast.Avatars;
using VRCast.Core;
using VRCast.Platform;
using VRCast.Tracking;

namespace VRCast.UI
{
    /// <summary>
    /// 全身トラッキング(ベータ)タブ。MediaPipe の腰・脚・部屋移動をここで切り替える。
    /// 通常のトラッキングタブとは操作を分け、ON のあいだは競合する体の動きを止める。
    /// </summary>
    public class FullBodyBetaSection
    {
        private readonly AvatarSession _session;
        private readonly AvatarComponentCache _avatar;
        private readonly IFaceTrackingProvider _face;
        private readonly IBodyTrackingProvider _body;
        private readonly TrackingSkeletonView _skeleton;
        private readonly TiltCalibrationRecorder _tiltCalibration;
        private readonly VrchatOscSender _vrchatOsc;
        private readonly AppSettings _settings;

        // 入力途中の VRChat OSC ポート
        private string _vrchatPortInput;

        // 入力途中のカメラ画角
        private string _lensFovInput;

        // 直立キャリブの残り秒数（止まっているときは負）
        private float _uprightRemaining = -1f;

        // 案内オーバーレイ（テーマが替わったら作り直す）
        private static GUIStyle _uprightPromptStyle;
        private static UiTheme _uprightPromptTheme;
        private static FullBodyBetaSection _uprightOverlaySection;
        private static UiTheme _uprightOverlayTheme;
        private const float UprightOverlayWidth = 560f;
        private const float UprightOverlayHeight = 150f;
        private const float UprightOverlayTop = 40f;
        private const int UprightPromptFontSize = 30;
        private const int UprightOverlayWindowId = 0x5662;

        // ベータの開発ブランチ（コントリビューター・テスター募集）
        private const string ContributorUrl =
            "https://github.com/coffin299/VRCast/tree/feat/fullbody-tracking-beta";

        public FullBodyBetaSection(
            AvatarSession session, IFaceTrackingProvider tracker, TrackingSkeletonView skeleton,
            TiltCalibrationRecorder tiltCalibration, VrchatOscSender vrchatOsc, AppSettings settings)
        {
            _session = session;
            _avatar = new AvatarComponentCache(session);
            _face = tracker;
            _body = tracker as IBodyTrackingProvider;
            _skeleton = skeleton;
            _tiltCalibration = tiltCalibration;
            _vrchatOsc = vrchatOsc;
            _settings = settings;
            _vrchatPortInput = settings.trackingVrchatOscPort.ToString();
            _lensFovInput = settings.trackingLensFov.ToString("F0");
        }

        /// <summary>
        /// 設定値を直接書き換えた後（全設定のリセット等）に、入力途中のポートを設定に合わせ直す。
        /// </summary>
        public void SyncFromSettings()
        {
            _vrchatPortInput = _settings.trackingVrchatOscPort.ToString();
            _lensFovInput = _settings.trackingLensFov.ToString("F0");
        }

        /// <summary>
        /// 直立キャリブのカウントダウン中なら true。
        /// </summary>
        public bool UprightCalibrationRunning => _uprightRemaining >= 0f;

        /// <summary>
        /// 直立キャリブの残り秒数（切り上げ表示用）。
        /// </summary>
        public float UprightCalibrationRemaining => Mathf.Max(0f, _uprightRemaining);

        /// <summary>
        /// 毎フレーム呼ぶ（パネルを隠していても直立キャリブのカウントダウンを進める）。
        /// </summary>
        public void Update()
        {
            if (_uprightRemaining < 0f)
            {
                return;
            }

            _uprightRemaining -= Mathf.Max(0f, Time.unscaledDeltaTime);
            if (_uprightRemaining > 0f)
            {
                return;
            }

            _uprightRemaining = -1f;
            CalibrateUpright();
        }

        public void Draw()
        {
            _avatar.Refresh();
            GuiControls.BeginCard(Loc.T(
                "Full body tracking (beta)", "全身トラッキング(ベータ)", "전신 트래킹 (베타)",
                "全身追踪（测试版）", "全身追蹤（測試版）"));

            GuiControls.Hint(Loc.T(
                "Beta. Uses the webcam body estimate to move the hips, spine, legs and feet. Face, arms and hands stay on the Tracking tab. Off by default.",
                "ベータ機能です。Web カメラの体の推定で、腰・背骨・脚・足を動かします。顔・腕・手はトラッキングタブのままです。既定は OFF。",
                "베타 기능입니다. 웹캠 몸 추정으로 허리·척추·다리·발을 움직입니다. 얼굴·팔·손은 트래킹 탭 그대로입니다. 기본은 꺼짐.",
                "测试功能。用摄像头的身体估计移动腰、脊柱、腿和脚。面部、手臂和手仍在追踪标签页。默认关闭。",
                "測試功能。用攝影機的身體估計移動腰、脊柱、腿和腳。臉部、手臂和手仍在追蹤分頁。預設關閉。"));

            DrawContributorCall();

            // MediaPipe の体が無い入力元では使えない
            if (!TrackingSourceInfo.HasArms(_settings.trackingSource)
                || TrackingSourceInfo.HasFullBody(_settings.trackingSource))
            {
                GuiControls.Hint(Loc.T(
                    "This needs a MediaPipe source (including iPhone face + webcam arms). VMC full body stays on the Tracking tab.",
                    "MediaPipe の入力元（iPhone の顔 + Web カメラの腕の併用を含む）で使えます。VMC の全身はトラッキングタブのままです。",
                    "MediaPipe 입력(아이폰 얼굴 + 웹캠 팔 병용 포함)에서 사용할 수 있습니다. VMC 전신은 트래킹 탭 그대로입니다.",
                    "需要 MediaPipe 输入源（包括 iPhone 面部 + 摄像头手臂）。VMC 全身仍在追踪标签页。",
                    "需要 MediaPipe 輸入來源（包括 iPhone 臉部 + 攝影機手臂）。VMC 全身仍在追蹤分頁。"));
                DrawVrchatOsc();
                GuiControls.EndCard();
                return;
            }

            _settings.trackingLegs = GUILayout.Toggle(
                _settings.trackingLegs,
                Loc.T("Enable full body tracking (beta)", "全身トラッキング(ベータ)を有効にする",
                    "전신 트래킹 (베타) 사용", "启用全身追踪（测试版）", "啟用全身追蹤（測試版）"));

            DrawPoseModel();
            DrawSmoothing();
            DrawLens();
            DrawCalibration();
            DrawRawView();
            DrawVisibility();

            if (!_settings.trackingLegs)
            {
                DrawVrchatOsc();
                GuiControls.EndCard();
                return;
            }

            // 歩き回る（既定 OFF。OFF のあいだはその場で、しゃがみなどの上下だけ動く）
            _settings.trackingLegsWalk = GUILayout.Toggle(
                _settings.trackingLegsWalk,
                Loc.T("Walk around the room (not fixed)", "部屋を歩き回る（固定しない）", "방 안을 걸어 다니기 (고정 안 함)",
                    "在房间里走动（不固定）", "在房間裡走動（不固定）"));
            GuiControls.Hint(Loc.T(
                "Moves left/right, nearer/farther and up/down with where you stand. The hips are the origin when they are visible; otherwise the shoulders and chest are used. Walking still works when the feet are out of frame, and the upper body keeps tracking. The first position is the start. Reset Head sets the start again. Off by default: you stay in place, but crouching and jumping still move the hips up and down.",
                "立っている位置に合わせて、左右・奥行き・上下へ動きます。腰が見えていれば腰を原点にし、腰が無いときは肩と胸を使います。足が映っていなくても上半身は動き続けます。最初に映った場所が開始位置です。顔の向きのリセットで開始位置も取り直します。既定は OFF で、その場に固定したまま、しゃがみやジャンプの上下だけ動きます。",
                "서 있는 위치에 맞춰 좌우·앞뒤·위아래로 움직입니다. 허리가 보이면 허리를 원점으로 하고, 없으면 어깨와 가슴을 씁니다. 발이 보이지 않아도 상체는 계속 움직입니다. 처음 보인 곳이 시작 위치입니다. 얼굴 방향 초기화로 시작 위치도 다시 잡습니다. 기본은 꺼짐이며, 제자리에 고정된 채 앉기·점프의 위아래만 움직입니다.",
                "按站立位置左右、前后、上下移动。腰可见时以腰为原点，否则用肩和胸部。即使脚不在画面中，上半身也会继续追踪。第一次出现的位置是起点。重置头部朝向时也会重设起点。默认关闭：停在原地，但蹲下和跳跃仍会上下移动腰部。",
                "按站立位置左右、前後、上下移動。腰可見時以腰為原點，否則用肩和胸部。即使腳不在畫面中，上半身也會繼續追蹤。第一次出現的位置是起點。重設頭部朝向時也會重設起點。預設關閉：停在原地，但蹲下和跳躍仍會上下移動腰部。"));

            _settings.trackingHipTilt = GuiControls.Slider(
                Loc.T("Hip tilt strength", "腰の傾きの強さ", "허리 기울기 강도", "腰部倾斜强度", "腰部傾斜強度"),
                _settings.trackingHipTilt, 0f, 1f);
            _settings.trackingHipMove = GuiControls.Slider(
                Loc.T("Hip move strength", "腰の移動の強さ", "허리 이동 강도", "腰部移动强度", "腰部移動強度"),
                _settings.trackingHipMove, 0f, 1f);

            var driver = _avatar.Get<LegTrackingDriver>();
            if (driver == null)
            {
                DrawVrchatOsc();
                GuiControls.EndCard();
                return;
            }

            if (!driver.IsAvailable)
            {
                GuiControls.Hint(Loc.T("Full body: not available for this avatar", "全身: このアバターでは使えません",
                    "전신: 이 아바타에서는 사용할 수 없음", "全身：此虚拟形象不可用", "全身：此虛擬形象無法使用"));
            }
            else if (driver.LegsVisible)
            {
                GuiControls.Hint(driver.IsTracking
                    ? Loc.T("Legs: visible (tracking)", "脚: 映っています（トラッキング中）",
                        "다리: 보임 (트래킹 중)", "腿：可见（追踪中）", "腿：可見（追蹤中）")
                    : Loc.T("Legs: visible", "脚: 映っています", "다리: 보임", "腿：可见", "腿：可見"));
            }
            else
            {
                GuiControls.Hint(_settings.trackingLegsWalk
                    ? Loc.T("Legs: not visible (upper body and walking continue)", "脚: 映っていません（上半身と移動は続けます）",
                        "다리: 보이지 않음 (상체와 이동은 계속)", "腿：未拍到（上半身和移动会继续）", "腿：未拍到（上半身和移動會繼續）")
                    : Loc.T("Legs: not visible (upper body continues)", "脚: 映っていません（上半身は続けます）",
                        "다리: 보이지 않음 (상체는 계속)", "腿：未拍到（上半身会继续）", "腿：未拍到（上半身會繼續）"));
            }

            GuiControls.Hint(Loc.T(
                "While this is on, “Don't track unless a face is found”, idle motion, body motion, keep feet planted, and shoulder twist/tilt are turned off. Face, arms and hands keep working. Turning this off restores those settings.",
                "ON のあいだは「顔が見つからないときはトラッキングしない」「呼吸・体の揺れ」「体の動き」「全身モード（足を固定）」「上半身のひねり・傾き」を使えません。顔・腕・手はそのまま動きます。OFF にすると、それまでの設定に戻ります。",
                "켜져 있는 동안에는 \"얼굴을 찾지 못하면 트래킹하지 않기\", 대기 모션, 몸 움직임, 발 고정, 어깨 비틀기·기울기를 사용할 수 없습니다. 얼굴·팔·손은 그대로 움직입니다. 끄면 이전 설정으로 돌아갑니다.",
                "开启期间无法使用“找不到脸时不进行追踪”、待机动作、身体动作、固定脚部和肩部扭转/倾斜。面部、手臂和手仍会移动。关闭后会恢复原来的设置。",
                "開啟期間無法使用「找不到臉時不進行追蹤」、待機動作、身體動作、固定腳部和肩部扭轉／傾斜。臉部、手臂和手仍會移動。關閉後會恢復原來的設定。"));
            DrawVrchatOsc();
            GuiControls.EndCard();
        }

        private void DrawVrchatOsc()
        {
            // VRChat の OSC トラッカーへ、全身の位置と向きを送る
            GuiControls.Hint(Loc.T(
                "Send full body tracking to VRChat",
                "VRChat へ全身トラッキングを送る",
                "VRChat으로 전신 트래킹 보내기",
                "将全身追踪发送到 VRChat",
                "將全身追蹤傳送到 VRChat"));
            _settings.trackingVrchatOsc = GUILayout.Toggle(
                _settings.trackingVrchatOsc,
                Loc.T("Send OSC to VRChat", "VRChat に OSC を送る", "VRChat에 OSC 보내기",
                    "向 VRChat 发送 OSC", "向 VRChat 傳送 OSC"));
            GuiControls.Hint(Loc.T(
                "Sends head, hips, chest, feet, knees and elbows as VRChat OSC trackers. VRChat must be in VR, with OSC enabled, then calibrate full body. Desktop mode does not apply OSC trackers. The default port is 9000.",
                "頭・腰・胸・足・膝・肘を VRChat の OSC トラッカーとして送ります。VRChat は VR モードで起動し、OSC を ON にしてから全身をキャリブレーションしてください。デスクトップモードでは OSC トラッカーは反映されません。ポートの既定は 9000 です。",
                "머리·허리·가슴·발·무릎·팔꿈치를 VRChat OSC 트래커로 보냅니다. VRChat은 VR 모드로 실행하고 OSC를 켠 뒤 전신을 보정하세요. 데스크톱 모드에서는 OSC 트래커가 반영되지 않습니다. 기본 포트는 9000입니다.",
                "将头、腰、胸、脚、膝和肘作为 VRChat OSC 追踪器发送。请以 VR 模式启动 VRChat，打开 OSC 后再校准全身。桌面模式不会应用 OSC 追踪器。默认端口为 9000。",
                "將頭、腰、胸、腳、膝和肘作為 VRChat OSC 追蹤器傳送。請以 VR 模式啟動 VRChat，開啟 OSC 後再校正全身。桌面模式不會套用 OSC 追蹤器。預設連接埠為 9000。"));

            if (!_settings.trackingVrchatOsc)
            {
                return;
            }

            _settings.trackingVrchatOscAddress = GuiControls.TextField(
                Loc.T("VRChat IP address", "VRChat の IP アドレス", "VRChat IP 주소", "VRChat 的 IP 地址", "VRChat 的 IP 位址"),
                _settings.trackingVrchatOscAddress, 45).Trim();
            _settings.trackingVrchatOscPort = GuiControls.PortField(
                Loc.T("VRChat OSC port", "VRChat の OSC ポート", "VRChat OSC 포트", "VRChat OSC 端口", "VRChat OSC 連接埠"),
                ref _vrchatPortInput, _settings.trackingVrchatOscPort,
                AppSettings.MinTrackingPort, AppSettings.MaxTrackingPort);
            GuiControls.Hint(Loc.T(
                "While sending, the avatar is hidden and only the skeleton is shown to reduce load.",
                "送信中は負荷を下げるため、アバターを出さず骨格だけを表示します。",
                "보내는 동안에는 부하를 줄이기 위해 아바타 대신 골격만 표시합니다.",
                "发送期间为降低负载，不显示虚拟形象，只显示骨架。",
                "傳送期間為降低負載，不顯示虛擬形象，只顯示骨架。"));

            if (!_settings.trackingLegs || !_settings.trackingEnabled)
            {
                GuiControls.Hint(Loc.T(
                    "Turn on tracking and full body tracking (beta) to send.",
                    "送るにはトラッキングと全身トラッキング(ベータ)を ON にしてください。",
                    "보내려면 트래킹과 전신 트래킹 (베타)를 켜세요.",
                    "要发送，请打开追踪和全身追踪（测试版）。",
                    "要傳送，請開啟追蹤和全身追蹤（測試版）。"));
                return;
            }

            string status = _vrchatOsc != null ? _vrchatOsc.Status : string.Empty;
            if (status == "sending")
            {
                GuiControls.Hint(Loc.T("OSC: sending", "OSC: 送信中", "OSC: 보내는 중", "OSC：发送中", "OSC：傳送中"));
            }
            else if (status == "no-body")
            {
                GuiControls.Hint(Loc.T("OSC: waiting for the body", "OSC: 体が映るのを待っています",
                    "OSC: 몸이 보이기를 기다리는 중", "OSC：正在等待身体出现", "OSC：正在等待身體出現"));
            }
            else if (status == "bad-address" || status == "send-failed")
            {
                GuiControls.Hint(Loc.T("OSC: could not send. Check the IP address and port.",
                    "OSC: 送れません。IP アドレスとポートを確認してください。",
                    "OSC: 보낼 수 없습니다. IP 주소와 포트를 확인하세요.",
                    "OSC：无法发送。请检查 IP 地址和端口。",
                    "OSC：無法傳送。請檢查 IP 位址和連接埠。"));
            }
        }

        private void DrawContributorCall()
        {
            // タブ内に募集文を出し、GitHub と公式 Discord を開く
            GuiControls.Hint(Loc.T(
                "Looking for contributors and testers\n(" + ContributorUrl + ")",
                "コントリビューター・テスターを募集しています\n(" + ContributorUrl + ")",
                "기여자와 테스터를 모집합니다\n(" + ContributorUrl + ")",
                "正在招募贡献者和测试者\n(" + ContributorUrl + ")",
                "正在招募貢獻者和測試者\n(" + ContributorUrl + ")"));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(
                    Loc.T("Open GitHub", "GitHubを開く", "GitHub 열기", "打开 GitHub", "開啟 GitHub"),
                    GuiControls.Shrinkable))
            {
                // 開発ブランチを開く
                Application.OpenURL(ContributorUrl);
            }

            if (GUILayout.Button(
                    Loc.T("Open Discord", "Discordを開く", "Discord 열기", "打开 Discord", "開啟 Discord"),
                    GuiControls.Shrinkable))
            {
                // テスターの連絡先として公式 Discord を開く
                Application.OpenURL(DiscordWidget.InviteUrl);
            }

            GUILayout.EndHorizontal();

            // 募集文とボタンをひとまとまりにし、線はボタンの下へ移す
            GuiControls.EndHintGroup();
        }

        private void DrawSmoothing()
        {
            // なし / 低 / 中 / 高 / 最高。高いほど遅れても揺れを抑える
            string[] labels =
            {
                Loc.T("None", "なし", "없음", "无", "無"),
                Loc.T("Low", "低", "낮음", "低", "低"),
                Loc.T("Medium", "中", "보통", "中", "中"),
                Loc.T("High", "高", "높음", "高", "高"),
                Loc.T("Highest", "最高", "최고", "最高", "最高"),
            };
            int selected = GuiControls.EnumSelector(
                Loc.T("Smoothing", "スムージング", "부드러움", "平滑", "平滑"),
                labels, (int)_settings.trackingFullBodySmoothing);
            _settings.trackingFullBodySmoothing = (FullBodySmoothing)Mathf.Clamp(selected, 0, labels.Length - 1);
            GuiControls.Hint(_settings.trackingFullBodySmoothing == FullBodySmoothing.None
                ? Loc.T(
                    "None: the avatar follows the camera with the least delay. Raise this if the body looks shaky.",
                    "なし: カメラに一番遅れずに追従します。体が震えて見えるときは上げてください。",
                    "없음: 카메라를 가장 늦지 않게 따라갑니다. 몸이 떨려 보이면 올리세요.",
                    "无：以最小的延迟跟随摄像头。身体看起来抖动时请调高。",
                    "無：以最小的延遲跟隨攝影機。身體看起來抖動時請調高。")
                : Loc.T(
                    "Higher settings smooth shaking of the hips, legs, walking and upper body, but the avatar lags further behind the camera.",
                    "高いほど腰・脚・移動・上半身の揺れを抑えますが、そのぶん動きがカメラより遅れます。",
                    "높을수록 허리·다리·이동·상체의 흔들림을 억제하지만, 그만큼 카메라보다 늦어집니다.",
                    "越高越能抑制腰、腿、移动和上半身的抖动，但动作会比摄像头延迟更多。",
                    "越高越能抑制腰、腿、移動和上半身的抖動，但動作會比攝影機延遲更多。"));
        }

        private void DrawLens()
        {
            // スライダーでも欄への入力でも変えられる。0 で補正なし
            _settings.trackingLensFov = Mathf.Round(GuiControls.SliderOrField(
                Loc.T("Camera FOV", "カメラの画角", "카메라 화각", "摄像头视野", "攝影機視野"),
                _settings.trackingLensFov, 0f, 120f, ref _lensFovInput, "fullbody-lens-fov", "F0"));
            // 数字の直後で折り返さないよう、数字と次の語を離さない
            GuiControls.Hint(Loc.T(
                "0\u00A0turns the correction off. Raise this if standing at the edge of a wide camera makes the avatar turn sideways or drift in a curve.",
                "0\u00A0で補正しません。広角カメラの端で横向きになったり、円くずれるときは、カメラを向いたまま画角を合わせてください。",
                "0\u00A0이면 보정하지 않습니다. 광각 카메라 가장자리에서 옆을 보거나 원처럼 어긋나면, 카메라를 본 채로 화각을 맞추세요.",
                "0\u00A0表示不校正。广角摄像头边缘导致侧身或沿弧线偏移时，请面向摄像头调整视野。",
                "0\u00A0表示不校正。廣角攝影機邊緣導致側身或沿弧線偏移時，請面向攝影機調整視野。"));
        }

        private void DrawPoseModel()
        {
            // Full が既定。Lite は負荷を下げたいとき
            string[] labels =
            {
                Loc.T("Full (default)", "標準（既定）", "표준 (기본)", "标准（默认）", "標準（預設）"),
                Loc.T("Lite (lower load)", "軽量（低負荷）", "경량 (저부하)", "轻量（低负载）", "輕量（低負載）"),
            };
            int selected = GuiControls.EnumSelector(
                Loc.T("Pose model", "体のモデル", "몸 모델", "身体模型", "身體模型"),
                labels, (int)_settings.trackingPoseModel);
            _settings.trackingPoseModel = selected == 1 ? PoseModel.Lite : PoseModel.Full;
            GuiControls.Hint(Loc.T(
                "Full is more accurate for legs and depth. Lite lowers CPU load. Changing this restarts the tracker.",
                "標準は脚と奥行きの精度を優先します。軽量は CPU 負荷を下げます。変えるとトラッカーを起動し直します。",
                "표준은 다리와 깊이 정확도를 우선합니다. 경량은 CPU 부하를 낮춥니다. 바꾸면 트래커를 다시 시작합니다.",
                "标准优先腿部和深度精度。轻量降低 CPU 负载。更改后会重新启动追踪器。",
                "標準優先腿部和深度精度。輕量降低 CPU 負載。變更後會重新啟動追蹤器。"));
        }

        private void DrawCalibration()
        {
            // カメラの傾きと直立の基準。押してから 5 秒後に取る（基準の取り方は今までどおり）
            GuiControls.Hint(Loc.T(
                "Stand straight with both shoulders visible, then press a button. After 5\u00A0seconds it records. Align camera tilt is optional and shared with the Tracking tab. Upright calibration sets the current pose as the front.",
                "両肩が見えるようまっすぐ立ってからボタンを押してください。5\u00A0秒後に記録します。カメラの傾きを合わせるは任意で、トラッキングタブと同じ補正です。直立キャリブレーションは今の姿勢を正面にします。",
                "양어깨가 보이게 바로 선 뒤 버튼을 누르세요. 5\u2060초 후 기록합니다. 카메라 기울기 맞추기는 선택이며 트래킹 탭과 같은 보정입니다. 바로 서기 보정은 지금 자세를 정면으로 합니다.",
                "请露出双肩并站直后再按按钮。5\u00A0秒后记录。对齐摄像头倾斜为可选，并与追踪标签页共用。直立校准会把当前姿势设为正面。",
                "請露出雙肩並站直後再按按鈕。5\u00A0秒後記錄。對齊攝影機傾斜為可選，並與追蹤分頁共用。直立校準會把目前姿勢設為正面。"));

            BodyTrackingFrame bodyFrame = default;
            bool canTilt = (_body != null && _body.TryGetBody(out bodyFrame)
                    && bodyFrame.Left.HasShoulder && bodyFrame.Right.HasShoulder)
                || (_face != null && _face.TryGetFrame(out _));
            GUILayout.BeginHorizontal();
            GUI.enabled = canTilt && _tiltCalibration != null;
            if (GUILayout.Button(
                    Loc.T("Align camera tilt", "カメラの傾きを合わせる", "카메라 기울기 맞추기", "对齐摄像头倾斜", "對齊攝影機傾斜"),
                    GuiControls.Shrinkable))
            {
                _uprightRemaining = -1f;
                _tiltCalibration.Start();
            }

            GUI.enabled = _settings.HasTrackingTiltCorrection;
            if (GuiControls.DangerButton(
                    Loc.T("Clear tilt correction", "傾き補正を解除", "기울기 보정 해제", "清除倾斜校正", "清除傾斜校正"),
                    GuiControls.Shrinkable))
            {
                if (_tiltCalibration != null)
                {
                    _tiltCalibration.Cancel();
                }

                _settings.TrackingTiltCorrection = Quaternion.identity;
                AppBootstrap.Save();
            }

            GUI.enabled = true;
            GUILayout.EndHorizontal();

            if (_tiltCalibration != null && _tiltCalibration.IsRunning)
            {
                int tiltSeconds = Mathf.CeilToInt(_tiltCalibration.Remaining);
                GuiControls.Hint(Loc.T(
                    $"Stand straight. Recording in {tiltSeconds}...",
                    $"まっすぐ立ってください。{tiltSeconds}\u00A0秒後に記録します…",
                    $"바로 서 주세요. {tiltSeconds}초 후 기록합니다…",
                    $"请站直。{tiltSeconds} 秒后记录…",
                    $"請站直。{tiltSeconds}\u00A0秒後記錄…"));
            }

            BodyTrackingFrame uprightFrame = default;
            bool canUpright = _settings.trackingEnabled
                && ((_body != null && _body.TryGetBody(out uprightFrame)
                        && (uprightFrame.Left.HasShoulder || uprightFrame.Right.HasShoulder
                            || uprightFrame.LeftLeg.HipVisibility >= 0.5f || uprightFrame.RightLeg.HipVisibility >= 0.5f))
                    || (_face != null && _face.TryGetFrame(out _)));
            GUI.enabled = canUpright;
            if (GUILayout.Button(
                    Loc.T("Upright calibration", "直立キャリブレーション", "바로 서기 보정", "直立校准", "直立校準"),
                    GuiControls.Shrinkable))
            {
                if (_tiltCalibration != null)
                {
                    _tiltCalibration.Cancel();
                }

                _uprightRemaining = TiltCalibrationRecorder.DelaySeconds;
            }

            GUI.enabled = true;
            if (UprightCalibrationRunning)
            {
                int uprightSeconds = Mathf.CeilToInt(UprightCalibrationRemaining);
                GuiControls.Hint(Loc.T(
                    $"Stand straight. Recording in {uprightSeconds}...",
                    $"まっすぐ立ってください。{uprightSeconds}\u00A0秒後に記録します…",
                    $"바로 서 주세요. {uprightSeconds}초 후 기록합니다…",
                    $"请站直。{uprightSeconds} 秒后记录…",
                    $"請站直。{uprightSeconds}\u00A0秒後記錄…"));
            }
        }

        private void CalibrateUpright()
        {
            // 今の向き・位置を正面にする（顔の向きのリセットと同じ基準）
            GameObject instance = _session != null && _session.Current != null ? _session.Current.Instance : null;
            if (instance == null)
            {
                return;
            }

            FaceTrackingDriver face = instance.GetComponent<FaceTrackingDriver>();
            if (face != null)
            {
                face.Calibrate();
                return;
            }

            LegTrackingDriver legs = instance.GetComponent<LegTrackingDriver>();
            if (legs != null)
            {
                legs.Calibrate();
            }
        }

        /// <summary>
        /// 直立キャリブのカウントダウン中なら、画面の上中央に案内を出す。
        /// </summary>
        public static void DrawUprightOverlay(FullBodyBetaSection section, float screenWidth)
        {
            if (section == null || !section.UprightCalibrationRunning)
            {
                return;
            }

            UiTheme theme = UiTheme.Current;
            if (_uprightPromptStyle == null || _uprightPromptTheme != theme)
            {
                _uprightPromptTheme = theme;
                _uprightPromptStyle = new GUIStyle(theme != null ? theme.Title : GUI.skin.label)
                {
                    fontSize = UprightPromptFontSize,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = true,
                };
            }

            float width = Mathf.Min(UprightOverlayWidth, screenWidth - 20f);
            var rect = new Rect((screenWidth - width) * 0.5f, UprightOverlayTop, width, UprightOverlayHeight);
            _uprightOverlaySection = section;
            _uprightOverlayTheme = theme;
            FrontPrompt.Draw(UprightOverlayWindowId, rect, theme != null ? theme.Card : GUI.skin.box, DrawUprightWindow);
        }

        private static void DrawUprightWindow(int id)
        {
            UiTheme theme = _uprightOverlayTheme;
            GUILayout.FlexibleSpace();
            GUILayout.Label(Loc.T(
                "Stand straight\n(both shoulders visible)",
                "まっすぐ立ってください\n（両肩が見えるように）",
                "바로 서 주세요\n(양어깨가 보이게)",
                "请站直\n（露出双肩）",
                "請站直\n（露出雙肩）"), _uprightPromptStyle);
            int seconds = Mathf.CeilToInt(_uprightOverlaySection.UprightCalibrationRemaining);
            GUILayout.Label(Loc.T($"Recording in {seconds}...", $"{seconds}\u00A0秒後に記録します…",
                $"{seconds}\u2060초 후 기록합니다…", $"{seconds}\u00A0秒后开始记录…", $"{seconds}\u00A0秒後開始記錄…"),
                theme != null ? theme.Centered : GUI.skin.label);
            GUILayout.FlexibleSpace();
        }

        private void DrawRawView()
        {
            // トラッキングタブと同じ生データ表示。保存しない
            if (_skeleton == null)
            {
                return;
            }

            // OSC 送信中は骨格だけなので、生データの切り替えは固定する
            bool oscSkeleton = VrchatOscSender.SkeletonOnly(_settings);
            GUI.enabled = !oscSkeleton;
            bool rawVisible = GUILayout.Toggle(
                _skeleton.Visible || oscSkeleton, Loc.T("Raw view (skeleton instead of avatar)", "生データ(骨格表示)",
                    "원시 데이터 표시 (아바타 대신 골격)", "原始数据显示（以骨架代替虚拟形象）",
                    "原始資料顯示（以骨架代替虛擬形象）"));
            GUI.enabled = true;
            if (!oscSkeleton)
            {
                _skeleton.Visible = rawVisible;
            }

            if (_skeleton.Visible || oscSkeleton)
            {
                GuiControls.Hint(Loc.T(
                    "Shows the received skeleton instead of the avatar. Turn tracking on to see it.",
                    "アバターの代わりに受信した骨格を表示します。見るにはトラッキングを ON にしてください。",
                    "아바타 대신 수신한 골격을 표시합니다. 보려면 트래킹을 켜 주세요.",
                    "以接收到的骨架代替虚拟形象显示。需要打开追踪才能看到。",
                    "以接收到的骨架代替虛擬形象顯示。需要開啟追蹤才能看到。"));
            }
        }

        private void DrawVisibility()
        {
            // 今のフレームで各部位が認識できているか
            GuiControls.Hint(Loc.T("Body parts (recognized / not)", "体の部位（認識 / なし）",
                "몸 부위 (인식 / 없음)", "身体部位（识别 / 无）", "身體部位（辨識 / 無）"));

            bool face = _face != null && _face.TryGetFrame(out _);
            // out の途中打ち切りでも、後で部位を読むので先に空フレームを置く
            BodyTrackingFrame frame = default;
            bool hasBody = _body != null && _body.TryGetBody(out frame) && frame.HasPose;

            // 認識だけ緑にするため、色タグを解釈する補足で出す
            GuiControls.HintRich(Part(Loc.T("Face", "顔", "얼굴", "脸", "臉"), face)
                + "    " + Part(Loc.T("Body", "体", "몸", "身体", "身體"), hasBody));
            GuiControls.HintRich(Side("L", frame.Left, frame.LeftLeg, hasBody));
            GuiControls.HintRich(Side("R", frame.Right, frame.RightLeg, hasBody));
        }

        private static string Side(string side, ArmTrackingData arm, LegTrackingData leg, bool hasBody)
        {
            // 左右それぞれの肩・肘・手首・手・腰・膝・足首・足先
            return side
                + "  " + Part(Loc.T("shoulder", "肩", "어깨", "肩", "肩"), hasBody && arm.HasShoulder)
                + "  " + Part(Loc.T("elbow", "肘", "팔꿈치", "肘", "肘"), hasBody && arm.HasElbow)
                + "  " + Part(Loc.T("wrist", "手首", "손목", "手腕", "手腕"), hasBody && arm.HasWrist)
                + "  " + Part(Loc.T("hand", "手", "손", "手", "手"), hasBody && arm.HasHand)
                + "  " + Part(Loc.T("hip", "腰", "허리", "腰", "腰"), hasBody && HipSeen(leg))
                + "  " + Part(Loc.T("knee", "膝", "무릎", "膝", "膝"), hasBody && KneeSeen(leg))
                + "  " + Part(Loc.T("ankle", "足首", "발목", "脚踝", "腳踝"), hasBody && AnkleSeen(leg))
                + "  " + Part(Loc.T("foot", "足先", "발끝", "脚尖", "腳尖"), hasBody && FootSeen(leg));
        }

        private static bool HipSeen(LegTrackingData leg)
        {
            // 古い判定の HasLeg でも腰は見えている
            return leg.HasLeg || leg.HipVisibility >= 0.5f;
        }

        private static bool KneeSeen(LegTrackingData leg)
        {
            return leg.HasLeg || leg.KneeVisibility >= 0.5f;
        }

        private static bool AnkleSeen(LegTrackingData leg)
        {
            return leg.HasLeg || leg.AnkleVisibility >= 0.5f;
        }

        private static bool FootSeen(LegTrackingData leg)
        {
            return leg.HasFoot || leg.FootVisibility >= 0.5f;
        }

        private static string Part(string name, bool seen)
        {
            // 認識できた部位と、映っていない部位を並べる
            string state = seen
                ? Loc.T("yes", "認識", "인식", "识别", "辨識")
                : Loc.T("no", "なし", "없음", "无", "無");
            if (seen)
            {
                // 認識の文字だけテーマの緑にする。なしはこれまでの控えめな色のまま
                UiTheme theme = UiTheme.Current;
                Color color = theme != null
                    ? theme.HintSuccess.normal.textColor
                    : new Color(0.2f, 0.51f, 0.3f, 1f);
                state = "<color=#" + ColorUtility.ToHtmlStringRGB(color) + ">" + state + "</color>";
            }

            return name + " " + state;
        }
    }
}
