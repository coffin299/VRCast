using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    /// <summary>
    /// 全身トラッキング(ベータ)の純粋関数（ヒステリシス・腰・部屋位置・接地・脊柱分配）を検証する。
    /// </summary>
    public class FullBodyBetaMathTests
    {
        [Test]
        public void VisibilityHysteresis_HoldsUntilRelease()
        {
            // 未検出は 0.6 以上で見え始め、見えたあとは 0.4 未満まで残る
            Assert.That(VisibilityHysteresis.Next(false, 0.59f), Is.False);
            Assert.That(VisibilityHysteresis.Next(false, 0.6f), Is.True);
            Assert.That(VisibilityHysteresis.Next(true, 0.4f), Is.True);
            Assert.That(VisibilityHysteresis.Next(true, 0.39f), Is.False);
        }

        [Test]
        public void HipPose_YawAndRoll_FromHipLine()
        {
            // 水平な右向きの腰線は yaw 0、右腰が上がると roll が正
            Assert.That(HipPose.TryGetYawRoll(new Vector3(0.3f, 0f, 0f), out float yaw, out float roll), Is.True);
            Assert.That(yaw, Is.EqualTo(0f).Within(0.01f));
            Assert.That(roll, Is.EqualTo(0f).Within(0.01f));

            Assert.That(HipPose.TryGetYawRoll(new Vector3(0.3f, 0.1f, 0f), out _, out float tilted), Is.True);
            Assert.That(tilted, Is.GreaterThan(10f));
        }

        [Test]
        public void HipPose_Pitch_ForwardLeanIsPositive()
        {
            // 肩がアバター前方（-Z）へ出ると前傾
            Assert.That(HipPose.TryGetPitch(new Vector3(0f, 0.4f, -0.15f), out float pitch), Is.True);
            Assert.That(pitch, Is.GreaterThan(10f));
        }

        [Test]
        public void RoomRoot_CenterIsNearOriginAndYFlips()
        {
            // 画面中央・肩幅から位置を復元し、画像 y が小さい（上）ほどカメラ y が大きい
            Assert.That(RoomRoot.TryCameraPosition(0.5f, 0.5f, 0.2f, 0.35f, 16f / 9f, out Vector3 center), Is.True);
            Assert.That(center.x, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(center.y, Is.EqualTo(0f).Within(1e-4f));

            Assert.That(RoomRoot.TryCameraPosition(0.5f, 0.4f, 0.2f, 0.35f, 16f / 9f, out Vector3 higher), Is.True);
            Assert.That(higher.y, Is.GreaterThan(center.y));

            // 16:9 では同じ正規化量でも縦の移動は横より短い
            Assert.That(RoomRoot.TryCameraPosition(0.6f, 0.5f, 0.2f, 0.35f, 16f / 9f, out Vector3 right), Is.True);
            Assert.That(Mathf.Abs(right.x), Is.GreaterThan(Mathf.Abs(higher.y)));
        }

        [Test]
        public void LensCorrection_EdgeFacingCamera_RemovesViewYaw()
        {
            // 画面右端でカメラを向いた分を引き、中央では変えない
            Assert.That(LensCorrection.ViewYawDegrees(0.5f, 90f), Is.EqualTo(0f).Within(0.01f));
            float edge = LensCorrection.ViewYawDegrees(1f, 90f);
            Assert.That(edge, Is.EqualTo(45f).Within(0.01f));
            Assert.That(LensCorrection.CorrectYaw(edge, 1f, 90f, false), Is.EqualTo(0f).Within(0.01f));
            Assert.That(LensCorrection.CorrectYaw(-edge, 1f, 90f, true), Is.EqualTo(0f).Within(0.01f));
            Assert.That(LensCorrection.CorrectYaw(12f, 0.8f, 0f, false), Is.EqualTo(12f).Within(0.01f));
        }

        [Test]
        public void VrchatOscPose_CameraRightBecomesVrchatLeft()
        {
            // カメラの右（映像の右）は、カメラを向いた人の左なので VRChat では -X
            Vector3 converted = VrchatOscPose.ToVrchat(new Vector3(0.2f, 1.1f, 0.4f), Quaternion.identity);
            Assert.That(converted.x, Is.EqualTo(-0.2f).Within(1e-4f));
            Assert.That(converted.y, Is.EqualTo(1.1f).Within(1e-4f));
            Assert.That(converted.z, Is.EqualTo(-0.4f).Within(1e-4f));
        }

        [Test]
        public void VrchatOscPose_BuildsHipAndFeetFromBody()
        {
            // 腰と両足が見えるフレームから、腰と足のトラッカーを作る
            var body = new BodyTrackingFrame
            {
                HasPose = true,
                RootFromHips = true,
                Left = new ArmTrackingData
                {
                    HasShoulder = true,
                    HasElbow = true,
                    Shoulder = new Vector3(0.15f, 0.45f, 0f),
                    Elbow = new Vector3(0.28f, 0.2f, 0f),
                },
                Right = new ArmTrackingData
                {
                    HasShoulder = true,
                    HasElbow = true,
                    Shoulder = new Vector3(-0.15f, 0.45f, 0f),
                    Elbow = new Vector3(-0.28f, 0.2f, 0f),
                },
                LeftLeg = new LegTrackingData
                {
                    HasLeg = true,
                    HasFoot = true,
                    Hip = new Vector3(0.1f, 0f, 0f),
                    Knee = new Vector3(0.1f, -0.4f, 0f),
                    Ankle = new Vector3(0.1f, -0.8f, 0f),
                    Foot = new Vector3(0.1f, -0.82f, -0.08f),
                    Heel = new Vector3(0.1f, -0.84f, 0.02f),
                    HipVisibility = 1f,
                    KneeVisibility = 1f,
                    AnkleVisibility = 1f,
                    FootVisibility = 1f,
                    HeelVisibility = 1f,
                },
                RightLeg = new LegTrackingData
                {
                    HasLeg = true,
                    HasFoot = true,
                    Hip = new Vector3(-0.1f, 0f, 0f),
                    Knee = new Vector3(-0.1f, -0.4f, 0f),
                    Ankle = new Vector3(-0.1f, -0.8f, 0f),
                    Foot = new Vector3(-0.1f, -0.82f, -0.08f),
                    Heel = new Vector3(-0.1f, -0.84f, 0.02f),
                    HipVisibility = 1f,
                    KneeVisibility = 1f,
                    AnkleVisibility = 1f,
                    FootVisibility = 1f,
                    HeelVisibility = 1f,
                },
            };
            var trackers = new VrchatOscTracker[VrchatOscPose.Count];
            Assert.That(VrchatOscPose.TryBuild(
                body, false, Quaternion.identity, Quaternion.identity, Quaternion.identity, 0f, trackers), Is.True);
            Assert.That(trackers[VrchatOscPose.Hip].Valid, Is.True);
            Assert.That(trackers[VrchatOscPose.LeftFoot].Valid, Is.True);
            Assert.That(trackers[VrchatOscPose.RightFoot].Valid, Is.True);
            // 部屋位置が無いときは腰の中点が原点。左足はカメラ右なので VRChat では左（-X）
            Assert.That(trackers[VrchatOscPose.Hip].Position.y, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(trackers[VrchatOscPose.LeftFoot].Position.x, Is.LessThan(0f));
            Assert.That(trackers[VrchatOscPose.RightFoot].Position.x, Is.GreaterThan(0f));
        }

        [Test]
        public void RoomRoot_WideFov_KeepsCenterAndCurvesLessThanLinear()
        {
            // 画角ありでも中央は原点付近。端へ寄ったときの横位置は、直線近似より視線角に沿う
            Assert.That(RoomRoot.TryCameraPosition(0.5f, 0.5f, 0.2f, 0.35f, 16f / 9f, 90f, out Vector3 center), Is.True);
            Assert.That(center.x, Is.EqualTo(0f).Within(1e-3f));
            Assert.That(RoomRoot.TryCameraPosition(0.8f, 0.5f, 0.2f, 0.35f, 16f / 9f, 90f, out Vector3 wide), Is.True);
            Assert.That(wide.x, Is.GreaterThan(0.1f));
            Assert.That(wide.z, Is.GreaterThan(0.2f));
        }

        [Test]
        public void RoomRoot_ClampOffset_StopsBelowFloor()
        {
            Vector3 clamped = RoomRoot.ClampOffset(new Vector3(10f, -2f, 0f), 8f, -0.55f, 0.55f);
            Assert.That(clamped.x, Is.EqualTo(8f).Within(1e-4f));
            Assert.That(clamped.y, Is.EqualTo(-0.55f).Within(1e-4f));
        }

        [Test]
        public void FootGrounding_PlantAndClamp()
        {
            Vector3 below = FootGrounding.ClampAboveFloor(new Vector3(0.1f, -0.2f, 0.3f), 0f);
            Assert.That(below.y, Is.EqualTo(0f).Within(1e-5f));

            Assert.That(FootGrounding.IsPlanted(false, 0.05f, 0.02f), Is.True);
            Assert.That(FootGrounding.IsPlanted(false, 0.5f, 0.02f), Is.False);
            Assert.That(FootGrounding.IsPlanted(true, 0.1f, 0.06f), Is.True);

            Vector3 locked = FootGrounding.LockHorizontal(new Vector3(1f, 0.2f, 2f), new Vector3(0.3f, 0f, 0.4f));
            Assert.That(locked, Is.EqualTo(new Vector3(0.3f, 0.2f, 0.4f)));
        }

        [Test]
        public void SpineDistribute_SplitsAcrossAvailableBones()
        {
            // 2 本なら 1 本目は半分、2 本目で全部に届く
            Quaternion delta = Quaternion.Euler(0f, 40f, 0f);
            Quaternion first = SpineDistribute.Share(delta, 0, 2);
            Quaternion second = SpineDistribute.Share(delta, 1, 2);
            Quaternion combined = first * second;
            Assert.That(Quaternion.Angle(combined, delta), Is.LessThan(0.1f));
            Assert.That(SpineDistribute.Share(delta, 0, 0), Is.EqualTo(Quaternion.identity));
        }

        [Test]
        public void WalkCycle_OppositeFeetAndAdvancesWithDistance()
        {
            // 半周期ずらすと左右の上げ下げが逆になる
            WalkCycle.Foot(0.25f, true, 0.6f, 0.1f, out _, out float leftLift);
            WalkCycle.Foot(0.25f, false, 0.6f, 0.1f, out _, out float rightLift);
            Assert.That(leftLift, Is.GreaterThan(0.05f));
            Assert.That(rightLift, Is.EqualTo(0f).Within(1e-4f));

            // 歩幅ぶん進むと位相が 1 周する
            Assert.That(WalkCycle.Advance(0f, 0.6f, 0.6f), Is.EqualTo(0f).Within(1e-4f));
            Assert.That(WalkCycle.Advance(0.1f, 0.15f, 0.6f), Is.EqualTo(0.35f).Within(1e-4f));
        }

        [Test]
        public void BodyPoseHold_KeepsUpperBodyAndUsesNewHands()
        {
            // 直前の肩と腰を残し、手だけ新しいフレームを使う
            var held = new BodyTrackingFrame
            {
                HasPose = true,
                Left = new ArmTrackingData
                {
                    HasArm = true,
                    HasShoulder = true,
                    HasElbow = true,
                    HasWrist = true,
                    Shoulder = new Vector3(0.1f, 0.2f, 0.3f),
                },
                HasRoot = true,
                RootImageX = 0.4f,
                RootFromHips = true,
            };
            var latest = new BodyTrackingFrame
            {
                Left = new ArmTrackingData { Hand = new Vector3[1] },
            };

            BodyTrackingFrame kept = BodyPoseHold.KeepPose(held, latest);
            Assert.That(kept.HasPose, Is.True);
            Assert.That(kept.Left.HasShoulder, Is.True);
            Assert.That(kept.Left.Shoulder, Is.EqualTo(new Vector3(0.1f, 0.2f, 0.3f)));
            Assert.That(kept.HasRoot, Is.True);
            Assert.That(kept.RootImageX, Is.EqualTo(0.4f).Within(1e-5f));
            Assert.That(kept.RootFromHips, Is.True);
            Assert.That(kept.Left.HasHand, Is.True);
        }
    }
}
