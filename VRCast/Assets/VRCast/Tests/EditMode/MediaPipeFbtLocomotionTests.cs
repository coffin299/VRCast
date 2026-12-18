using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    /// <summary>
    /// MediaPipe 全身の足接地ルート移動を検証する。
    /// </summary>
    public class MediaPipeFbtLocomotionTests
    {
        [Test]
        public void ChooseSupport_PrefersLowerFoot()
        {
            int side = MediaPipeFbtLocomotion.ChooseSupport(true, new Vector2(0f, 100f), true, new Vector2(0f, 140f),
                MediaPipeFbtLocomotion.SideNone);
            Assert.That(side, Is.EqualTo(MediaPipeFbtLocomotion.SideRight));
        }

        [Test]
        public void ChooseSupport_KeepsSideWithinHysteresis()
        {
            int side = MediaPipeFbtLocomotion.ChooseSupport(true, new Vector2(0f, 100f), true, new Vector2(0f, 105f),
                MediaPipeFbtLocomotion.SideLeft);
            Assert.That(side, Is.EqualTo(MediaPipeFbtLocomotion.SideLeft));
        }

        [Test]
        public void ResolveHips_AdvancesPlantOnSupportSwitch()
        {
            var plant = new MediaPipeFbtLocomotion.PlantState();
            Vector3 restHips = new Vector3(0f, 1f, 0f);
            Vector3 restLeft = new Vector3(-0.1f, 0f, 0f);
            Vector3 restRight = new Vector3(0.1f, 0f, 0f);

            // 左足接地で開始（腰は接地点の真上）
            Vector3 leftFromHip = new Vector3(-0.1f, -1f, 0f);
            Vector3 hips = MediaPipeFbtLocomotion.ResolveHips(ref plant, MediaPipeFbtLocomotion.SideLeft, leftFromHip,
                restLeft, restHips);
            Assert.That(hips.y, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(plant.Side, Is.EqualTo(MediaPipeFbtLocomotion.SideLeft));

            // 右足へ一歩（腰からの右足が右前）
            Vector3 rightFromHip = new Vector3(0.2f, -1f, 0.3f);
            Vector3 stepped = MediaPipeFbtLocomotion.ResolveHips(ref plant, MediaPipeFbtLocomotion.SideRight,
                rightFromHip, restRight, restHips);
            Assert.That(plant.Side, Is.EqualTo(MediaPipeFbtLocomotion.SideRight));
            Assert.That(stepped.z, Is.GreaterThan(hips.z));
        }

        [Test]
        public void FootFromHip_UsesImageAxes()
        {
            Vector3 delta = MediaPipeFbtLocomotion.FootFromHip(new Vector2(100f, 50f), new Vector2(120f, 150f),
                Vector3.zero, new Vector3(0.1f, -0.5f, -0.2f), 0.01f);
            Assert.That(delta.x, Is.EqualTo(-0.2f).Within(1e-5f));
            Assert.That(delta.y, Is.EqualTo(-1f).Within(1e-5f));
            Assert.That(delta.z, Is.EqualTo(0.2f).Within(1e-5f));
        }

        [Test]
        public void FeetUsable_RejectsFeetAtBottomWithoutLegs()
        {
            // 腰が画面下端付近で、足が腰のすぐ下しか無いときは支持足にしない
            bool usable = MediaPipeFbtLocomotion.FeetUsable(
                true, new Vector2(628f, 708f), true, new Vector2(640f, 220f),
                true, new Vector2(600f, 716f), true, new Vector2(656f, 718f), 720);
            Assert.That(usable, Is.False);
        }

        [Test]
        public void HipPixelOffset_MovesWithHipPixels()
        {
            Vector3 offset = MediaPipeFbtLocomotion.HipPixelOffset(
                new Vector2(140f, 80f), new Vector2(100f, 50f), 0.2f, 0.1f, 0.01f);
            Assert.That(offset.x, Is.EqualTo(-0.4f).Within(1e-5f));
            Assert.That(offset.y, Is.EqualTo(-0.3f).Within(1e-5f));
            Assert.That(offset.z, Is.EqualTo(0.1f).Within(1e-5f));
        }

        [Test]
        public void IsLegBone_MatchesLegsAndFeet()
        {
            Assert.That(MediaPipeFbtLocomotion.IsLegBone(HumanBodyBones.LeftUpperLeg), Is.True);
            Assert.That(MediaPipeFbtLocomotion.IsLegBone(HumanBodyBones.RightFoot), Is.True);
            Assert.That(MediaPipeFbtLocomotion.IsLegBone(HumanBodyBones.LeftHand), Is.False);
        }
    }
}
