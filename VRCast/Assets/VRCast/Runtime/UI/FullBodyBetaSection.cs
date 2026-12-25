using UnityEngine;
using VRCast.Avatars;
using VRCast.Core;
using VRCast.Tracking;

namespace VRCast.UI
{
    /// <summary>
    /// 全身トラッキング(ベータ)タブ。MediaPipe の腰・脚・部屋移動をここで切り替える。
    /// 通常のトラッキングタブとは操作を分け、ON のあいだは競合する体の動きを止める。
    /// </summary>
    public class FullBodyBetaSection
    {
        private readonly AvatarComponentCache _avatar;
        private readonly AppSettings _settings;

        public FullBodyBetaSection(AvatarSession session, AppSettings settings)
        {
            _avatar = new AvatarComponentCache(session);
            _settings = settings;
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
                GuiControls.EndCard();
                return;
            }

            _settings.trackingLegs = GUILayout.Toggle(
                _settings.trackingLegs,
                Loc.T("Enable full body tracking (beta)", "全身トラッキング(ベータ)を有効にする",
                    "전신 트래킹 (베타) 사용", "启用全身追踪（测试版）", "啟用全身追蹤（測試版）"));

            DrawPoseModel();

            if (!_settings.trackingLegs)
            {
                GuiControls.EndCard();
                return;
            }

            // 歩き回る（既定 OFF。OFF のあいだはその場で、しゃがみなどの上下だけ動く）
            _settings.trackingLegsWalk = GUILayout.Toggle(
                _settings.trackingLegsWalk,
                Loc.T("Walk around the room (not fixed)", "部屋を歩き回る（固定しない）", "방 안을 걸어 다니기 (고정 안 함)",
                    "在房间里走动（不固定）", "在房間裡走動（不固定）"));
            GuiControls.Hint(Loc.T(
                "Moves left/right, nearer/farther and up/down with where you stand. Walking still works when the feet are out of frame, as long as the hips and shoulders are visible, and the feet step as if walking. The first position is the start. Reset Head sets the start again. Off by default: you stay in place, but crouching and jumping still move the hips up and down.",
                "立っている位置に合わせて、左右・奥行き・上下へ動きます。足が映っていなくても、腰と肩が映っていれば動きます。そのあいだ足は歩くように動きます。最初に映った場所が開始位置です。顔の向きのリセットで開始位置も取り直します。既定は OFF で、その場に固定したまま、しゃがみやジャンプの上下だけ動きます。",
                "서 있는 위치에 맞춰 좌우·앞뒤·위아래로 움직입니다. 발이 보이지 않아도 허리와 어깨가 보이면 움직입니다. 그동안 발은 걷는 것처럼 움직입니다. 처음 보인 곳이 시작 위치입니다. 얼굴 방향 초기화로 시작 위치도 다시 잡습니다. 기본은 꺼짐이며, 제자리에 고정된 채 앉기·점프의 위아래만 움직입니다.",
                "按站立位置左右、前后、上下移动。即使脚不在画面中，只要腰和肩可见也能走动。这时脚会像走路一样迈步。第一次出现的位置是起点。重置头部朝向时也会重设起点。默认关闭：停在原地，但蹲下和跳跃仍会上下移动腰部。",
                "按站立位置左右、前後、上下移動。即使腳不在畫面中，只要腰和肩可見也能走動。這時腳會像走路一樣邁步。第一次出現的位置是起點。重設頭部朝向時也會重設起點。預設關閉：停在原地，但蹲下和跳躍仍會上下移動腰部。"));

            _settings.trackingHipTilt = GuiControls.Slider(
                Loc.T("Hip tilt strength", "腰の傾きの強さ", "허리 기울기 강도", "腰部倾斜强度", "腰部傾斜強度"),
                _settings.trackingHipTilt, 0f, 1f);
            _settings.trackingHipMove = GuiControls.Slider(
                Loc.T("Hip move strength", "腰の移動の強さ", "허리 이동 강도", "腰部移动强度", "腰部移動強度"),
                _settings.trackingHipMove, 0f, 1f);

            var driver = _avatar.Get<LegTrackingDriver>();
            if (driver == null)
            {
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
                    ? Loc.T("Legs: not visible (walking uses hip position)", "脚: 映っていません（腰の位置で移動します）",
                        "다리: 보이지 않음 (허리 위치로 이동)", "腿：未拍到（按腰部位置移动）", "腿：未拍到（依腰部位置移動）")
                    : Loc.T("Legs: not visible (idle pose)", "脚: 映っていません（待機ポーズ）",
                        "다리: 보이지 않음 (대기 포즈)", "腿：未拍到（待机姿势）", "腿：未拍到（待機姿勢）"));
            }

            GuiControls.Hint(Loc.T(
                "While this is on, “Don't track unless a face is found”, idle motion, body motion, keep feet planted, and shoulder twist/tilt are turned off. Face, arms and hands keep working. Turning this off restores those settings.",
                "ON のあいだは「顔が見つからないときはトラッキングしない」「呼吸・体の揺れ」「体の動き」「全身モード（足を固定）」「上半身のひねり・傾き」を使えません。顔・腕・手はそのまま動きます。OFF にすると、それまでの設定に戻ります。",
                "켜져 있는 동안에는 \"얼굴을 찾지 못하면 트래킹하지 않기\", 대기 모션, 몸 움직임, 발 고정, 어깨 비틀기·기울기를 사용할 수 없습니다. 얼굴·팔·손은 그대로 움직입니다. 끄면 이전 설정으로 돌아갑니다.",
                "开启期间无法使用“找不到脸时不进行追踪”、待机动作、身体动作、固定脚部和肩部扭转/倾斜。面部、手臂和手仍会移动。关闭后会恢复原来的设置。",
                "開啟期間無法使用「找不到臉時不進行追蹤」、待機動作、身體動作、固定腳部和肩部扭轉／傾斜。臉部、手臂和手仍會移動。關閉後會恢復原來的設定。"));
            GuiControls.EndCard();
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
    }
}
