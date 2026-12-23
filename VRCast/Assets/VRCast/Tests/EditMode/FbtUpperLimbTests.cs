using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    public class FbtUpperLimbTests
    {
        [TestCase(-1f)]
        [TestCase(1f)]
        public void PalmRoll_IsPreservedEvenWhenHandAimIsUnchanged(float side)
        {
            Vector3 rest = side * Vector3.right;
            Vector3 span = .07f * Vector3.forward;
            Quaternion turn = Quaternion.AngleAxis(65f, rest);
            Quaternion result = FbtUpperLimb.AlignPalm(rest, span, rest, turn * span, Quaternion.identity);
            Assert.That(Quaternion.Angle(result, turn), Is.LessThan(.1f));
        }

        [Test]
        public void PalmWithCollapsedKnuckles_KeepsFallbackRoll()
        {
            Quaternion fallback = Quaternion.AngleAxis(28f, Vector3.forward);
            Quaternion result = FbtUpperLimb.AlignPalm(Vector3.right, Vector3.up, Vector3.forward,
                .05f * Vector3.forward + .00001f * Vector3.right, fallback);
            Assert.That(Quaternion.Angle(result, fallback), Is.LessThan(.1f));
        }

        [Test]
        public void ElbowBendPlane_RollsUpperArmOnlyWhenObservable()
        {
            Quaternion turn = Quaternion.AngleAxis(60f, Vector3.left);
            Quaternion bent = FbtUpperLimb.AlignElbow(Quaternion.identity, Vector3.left,
                Vector3.forward, turn * Vector3.forward);
            Assert.That(Quaternion.Angle(bent, turn), Is.LessThan(.1f));
            Quaternion straight = FbtUpperLimb.AlignElbow(Quaternion.identity, Vector3.left,
                Vector3.forward, Vector3.left + .02f * Vector3.up);
            Assert.That(Quaternion.Angle(straight, Quaternion.identity), Is.LessThan(.1f));
        }

        [TestCase(-1f)]
        [TestCase(1f)]
        public void PixelAndWorldArmOffsets_UseSameAvatarAxes(float side)
        {
            var points = new Dictionary<string, Vector3>
            {
                ["elbow"] = Vector3.zero, ["wrist"] = new Vector3(.2f * side, .1f, -.3f),
            };
            var pixels = new Dictionary<string, Vector2>
            {
                ["elbow"] = new Vector2(80f, 60f), ["wrist"] = new Vector2(80f + 20f * side, 50f),
            };
            Assert.That(FbtAxes.TryLandmarkOffset("elbow", "wrist", points, pixels, .01f, out Vector3 fromPixels));
            Assert.That(FbtAxes.TryLandmarkOffset("elbow", "wrist", points, pixels, 0f, out Vector3 fromWorld));
            Assert.That(Vector3.Distance(fromPixels, fromWorld), Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(fromPixels, new Vector3(-.2f * side, .1f, .3f)), Is.LessThan(1e-5f));
        }

        [TestCase(0f)]
        [TestCase(37f)]
        public void FingerInheritsParentRoll_InLiveOrExportSpace(float rootYaw)
        {
            int n = (int)HumanBodyBones.LastBone;
            var solver = new FbtUpperLimb(null, new Transform[n]); // missing optional bind landmarks
            var driven = new bool[n];
            var targets = new Quaternion[n];
            var binds = new Quaternion[n];
            int hand = (int)HumanBodyBones.RightHand;
            int finger = (int)HumanBodyBones.RightIndexProximal;
            Quaternion basis = Quaternion.AngleAxis(rootYaw, Vector3.up);
            Quaternion roll = Quaternion.AngleAxis(62f, Vector3.right);
            driven[hand] = true;
            binds[hand] = Quaternion.AngleAxis(12f, Vector3.up); // arbitrary bone-local axes
            binds[finger] = Quaternion.AngleAxis(15f, Vector3.forward);
            targets[hand] = basis * roll * binds[hand];
            bool ok = solver.TrySolve((HumanBodyBones)finger, Vector3.right, Vector3.right, basis,
                targets, driven, binds, new Dictionary<string, Vector3>(), new Dictionary<string, Vector2>(),
                0f, out Quaternion actual);
            Assert.That(ok, Is.True);
            Assert.That(Quaternion.Angle(actual, basis * roll * binds[finger]), Is.LessThan(.1f));
        }
    }
}
