using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    public class MediaPipeFbtLocomotionTests
    {
        private MediaPipeFbtLocomotion.RootState _state;
        private Dictionary<string, Vector3> _world;
        private Dictionary<string, Vector2> _pixels;

        [SetUp]
        public void Stand()
        {
            _state = default;
            _world = new Dictionary<string, Vector3> { ["hips"] = Vector3.zero,
                ["left_foot"] = Vector3.zero, ["right_foot"] = Vector3.zero };
            _pixels = new Dictionary<string, Vector2> { ["hips"] = new Vector2(200f, 200f),
                ["head"] = new Vector2(200f, 100f), ["left_foot"] = new Vector2(210f, 300f),
                ["right_foot"] = new Vector2(190f, 300f) };
        }

        private Vector3 Sample(float pixelHeight = 200f)
        {
            Assert.That(MediaPipeFbtLocomotion.TryOffset(ref _state, _world, _pixels, 400, pixelHeight, 2f,
                out Vector3 offset), Is.True);
            return offset;
        }

        [Test]
        public void ImageTranslationIsNotCancelledByEqualFootTranslation()
        {
            Assert.That(Sample(), Is.EqualTo(Vector3.zero));
            _pixels["hips"] += new Vector2(20f, 0f);
            _pixels["left_foot"] += new Vector2(20f, 0f);
            _pixels["right_foot"] += new Vector2(20f, 0f);
            Assert.That(Sample().x, Is.EqualTo(-0.2f).Within(0.0001f));
        }

        [Test]
        public void CrouchKeepsInitialScaleEvenWithHeadOrFeetUnavailable()
        {
            Sample();
            _pixels.Remove("left_foot");
            _pixels.Remove("right_foot");
            _pixels["hips"] += new Vector2(0f, 25f);
            Assert.That(Sample(170f).y, Is.EqualTo(-0.25f).Within(0.0001f));
            _pixels.Remove("head");
            Assert.That(Sample(0f).y, Is.EqualTo(-0.25f).Within(0.0001f));
        }

        [Test]
        public void SupportSwitchLossAndReacquisitionDoNotResetDepth()
        {
            Sample();
            _world["left_foot"] = new Vector3(0f, 0f, 0.12f);
            Assert.That(Sample().z, Is.EqualTo(0.12f).Within(0.0001f));
            _pixels["left_foot"] = new Vector2(210f, 240f); // Right takes support.
            _world["right_foot"] = new Vector3(0f, 0f, -0.4f);
            Assert.That(Sample().z, Is.EqualTo(0.12f).Within(0.0001f));
            _pixels.Remove("left_foot");
            _pixels.Remove("right_foot");
            _world["hips"] = Vector3.forward;
            Assert.That(Sample().z, Is.EqualTo(0.12f).Within(0.0001f));
            _pixels["right_foot"] = new Vector2(190f, 300f);
            Assert.That(Sample().z, Is.EqualTo(0.12f).Within(0.0001f));
        }

        [Test]
        public void ImageSpikeIsBoundedAndNewSessionReanchors()
        {
            Sample();
            _pixels["hips"] = new Vector2(10000f, 200f);
            Assert.That(Sample().magnitude, Is.EqualTo(MediaPipeFbtLocomotion.MaxStepPerFrame).Within(0.0001f));
            for (int i = 0; i < 20; i++) Sample();
            Assert.That(Sample().magnitude, Is.EqualTo(MediaPipeFbtLocomotion.MaxTravel).Within(0.0001f));
            _state = default;
            Assert.That(Sample(), Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void FootQualityIsCheckedSeparately()
        {
            float height = MediaPipeFbtLocomotion.EstimateBodyPixelHeight(true, new Vector2(0, 100),
                true, new Vector2(0, 200), true, new Vector2(0, 300), true, new Vector2(0, 499), 400);
            Assert.That(height, Is.EqualTo(200f));
            Assert.That(MediaPipeFbtLocomotion.FeetUsable(true, new Vector2(0f, 708f), true, new Vector2(0f, 220f),
                true, new Vector2(0f, 716f), true, new Vector2(0f, 718f), 720), Is.False);
        }

        [Test]
        public void ChooseSupportKeepsFootUntilHysteresisIsExceeded()
        {
            Assert.That(MediaPipeFbtLocomotion.ChooseSupport(true, new Vector2(0, 100), true, new Vector2(0, 105),
                MediaPipeFbtLocomotion.SideLeft), Is.EqualTo(MediaPipeFbtLocomotion.SideLeft));
            Assert.That(MediaPipeFbtLocomotion.ChooseSupport(true, new Vector2(0, 100), true, new Vector2(0, 140),
                MediaPipeFbtLocomotion.SideLeft), Is.EqualTo(MediaPipeFbtLocomotion.SideRight));
        }

        [Test]
        public void IsLegBone_MatchesLegsAndFeet()
        {
            Assert.That(MediaPipeFbtLocomotion.IsLegBone(HumanBodyBones.LeftUpperLeg), Is.True);
            Assert.That(MediaPipeFbtLocomotion.IsLegBone(HumanBodyBones.RightFoot), Is.True);
            Assert.That(MediaPipeFbtLocomotion.IsLegBone(HumanBodyBones.LeftHand), Is.False);
        }

        [Test]
        public void InterpolationBeginsAtArrivalAndProgressesDuringTheNextInterval()
        {
            Assert.That(MediaPipeFbtLocomotion.InterpolationAlpha(1.1f, 1f, 1.1f), Is.EqualTo(0f));
            Assert.That(MediaPipeFbtLocomotion.InterpolationAlpha(1.15f, 1f, 1.1f), Is.EqualTo(0.5f).Within(0.0001f));
            Assert.That(MediaPipeFbtLocomotion.InterpolationAlpha(1.25f, 1f, 1.1f), Is.EqualTo(1f));
            Assert.That(MediaPipeFbtLocomotion.InterpolationAlpha(2f, 2f, 2f), Is.EqualTo(1f));
        }
    }
}
