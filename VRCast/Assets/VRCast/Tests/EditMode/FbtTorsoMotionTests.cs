using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    public class FbtTorsoMotionTests
    {
        private static FbtTorsoMotion.Across Pair(Vector3 hips, Vector3 shoulders)
        {
            return new FbtTorsoMotion.Across { Pelvis = hips, Shoulders = shoulders };
        }

        [Test]
        public void PelvisCanRollWithoutRotatingShoulders()
        {
            var bind = Pair(Vector3.right, Vector3.right);
            Vector3 rolled = Quaternion.AngleAxis(24f, Vector3.forward) * Vector3.right;
            var obs = Pair(rolled, Vector3.right);
            Assert.That(FbtTorsoMotion.TrySolve(HumanBodyBones.Hips, bind, obs, Vector3.up, Vector3.up,
                out Quaternion hips), Is.True);
            Assert.That(Vector3.Angle(hips * Vector3.right, rolled), Is.LessThan(0.1f));
            Assert.That(FbtTorsoMotion.TrySolve(HumanBodyBones.UpperChest, bind, obs, Vector3.up, Vector3.up,
                out Quaternion chest), Is.True);
            Assert.That(Quaternion.Angle(chest, Quaternion.identity), Is.LessThan(0.1f));
        }

        [Test]
        public void MidSpineFollowsPartOfTwistAndKeepsTheLeanInCameraSpace()
        {
            Quaternion turn = Quaternion.AngleAxis(45f, Vector3.up);
            Quaternion lean = Quaternion.AngleAxis(20f, Vector3.right);
            var bind = Pair(Vector3.right, Vector3.right);
            var obs = Pair(lean * Vector3.right, lean * turn * Vector3.right);
            Assert.That(FbtTorsoMotion.TrySolve(HumanBodyBones.Spine, bind, obs, Vector3.up, lean * Vector3.up,
                out Quaternion spine), Is.True);
            Assert.That(Quaternion.Angle(lean, spine), Is.EqualTo(45f * 0.45f).Within(0.1f));
            Assert.That(Vector3.Angle(spine * Vector3.up, lean * Vector3.up), Is.LessThan(0.1f));
        }

        [Test]
        public void DegenerateAxesFallBackToSwingAndMissingPairUsesTheOther()
        {
            var bind = Pair(Vector3.right, Vector3.right);
            Assert.That(FbtTorsoMotion.TrySolve(HumanBodyBones.Hips, bind, Pair(Vector3.up, Vector3.zero),
                Vector3.up, Vector3.up, out _), Is.False);
            Assert.That(FbtTorsoMotion.TrySolve(HumanBodyBones.Hips, bind, Pair(Vector3.zero, Vector3.right),
                Vector3.up, Vector3.up, out Quaternion fallback), Is.True);
            Assert.That(Quaternion.Angle(fallback, Quaternion.identity), Is.LessThan(0.1f));
        }
    }
}
