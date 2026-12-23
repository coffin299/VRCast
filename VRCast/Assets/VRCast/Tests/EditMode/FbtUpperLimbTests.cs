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

        [TestCase(-1f)]
        [TestCase(1f)]
        public void ModelOffsets_UseAvatarAxesExactlyOnce(float side)
        {
            var points = new Dictionary<string, Vector3>
            {
                ["elbow"] = Vector3.zero, ["wrist"] = new Vector3(.2f * side, .1f, -.3f),
            };
            Assert.That(FbtAxes.TryLandmarkOffset("elbow", "wrist", points, out Vector3 fromWorld));
            Assert.That(Vector3.Distance(fromWorld, new Vector3(-.2f * side, .1f, .3f)), Is.LessThan(1e-5f));
        }

        [TestCase(0f)]
        [TestCase(37f)]
        public void FingerInheritsParentRoll_WithArbitraryRootRelativeHeading(float rootYaw)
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
            bool ok = solver.TrySolve((HumanBodyBones)finger, Vector3.right, basis * Vector3.right,
                targets, driven, binds, new Dictionary<string, Vector3>(), out Quaternion actual);
            Assert.That(ok, Is.True);
            Assert.That(Quaternion.Angle(actual, basis * roll * binds[finger]), Is.LessThan(.1f));
        }
    }
}
