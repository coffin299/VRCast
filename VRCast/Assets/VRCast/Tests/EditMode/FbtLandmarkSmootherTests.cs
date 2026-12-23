using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    /// <summary>全身ランドマークの平滑化を検証する。</summary>
    public class FbtLandmarkSmootherTests
    {
        [Test]
        public void Apply_ReducesJumpOnSecondFrame()
        {
            var smoother = new FbtLandmarkSmoother();
            FbtFrame first = Frame(1, 1_000_000_000L, new Vector3(0f, 0f, 0f), new Vector2(100f, 100f));
            FbtFrame second = Frame(2, 1_033_000_000L, new Vector3(0.2f, 0f, 0f), new Vector2(140f, 100f));

            smoother.Apply(first);
            FbtFrame smoothed = smoother.Apply(second);

            // 2 フレーム目の飛びは、生の差分より小さく残る
            Assert.That(smoothed.Joints[0].Position.x, Is.GreaterThan(0f));
            Assert.That(smoothed.Joints[0].Position.x, Is.LessThan(0.2f));
            Assert.That(smoothed.Joints[0].Pixel.x, Is.GreaterThan(100f));
            Assert.That(smoothed.Joints[0].Pixel.x, Is.LessThan(140f));
        }

        [Test]
        public void Apply_ResetsAfterLostJoint()
        {
            var smoother = new FbtLandmarkSmoother();
            smoother.Apply(Frame(1, 1_000_000_000L, Vector3.zero, new Vector2(10f, 10f)));
            FbtFrame lost = Frame(2, 1_033_000_000L, Vector3.zero, new Vector2(10f, 10f));
            lost.Joints[0].Tracked = false;
            smoother.Apply(lost);

            FbtFrame again = smoother.Apply(Frame(3, 1_066_000_000L, new Vector3(1f, 0f, 0f), new Vector2(80f, 10f)));
            // 一度外れたあとは、戻った位置へすぐ合わせる
            Assert.That(again.Joints[0].Position.x, Is.EqualTo(1f).Within(1e-5f));
        }

        [Test]
        public void Apply_RecoveredFingerTracksTheFilteredMovingWristWithoutOldGesture()
        {
            var smoother = new FbtLandmarkSmoother();
            var first = Hand(1, 0f, -.03f);  // finger points to the left
            var hidden = Hand(2, .1f, 0f);  // wrist moves; fingers omitted
            hidden.Joints = new[] { hidden.Joints[1] };
            var recovered = Hand(3, .3f, .05f); // finger now points right
            smoother.Apply(first);
            smoother.Apply(hidden);
            FbtJoint[] joints = smoother.Apply(recovered).Joints;
            Assert.That(joints[1].Position.x, Is.LessThan(.3f));
            Assert.That(joints[0].Position.x - joints[1].Position.x, Is.EqualTo(.05f).Within(1e-5f));
            Assert.That(joints[0].Pixel.x - joints[1].Pixel.x, Is.EqualTo(5f).Within(1e-4f));
        }

        [Test]
        public void Apply_FingersWithoutWristAreNotDriven()
        {
            var hand = Hand(1, .2f, .03f);
            hand.Joints[1].Tracked = false;
            Assert.That(new FbtLandmarkSmoother().Apply(hand).Joints[0].Tracked, Is.False);
        }

        private static FbtFrame Hand(int id, float wrist, float fingerOffset)
        {
            var frame = Frame(id, 1_000_000_000L + id * 33_000_000L, Vector3.zero, Vector2.zero);
            frame.Joints = new[]
            {
                new FbtJoint { Role = "left_index_proximal", Tracked = true, Position = Vector3.right * (wrist + fingerOffset),
                    Pixel = new Vector2((wrist + fingerOffset) * 100f, 0f) },
                new FbtJoint { Role = "left_lower_arm", Tracked = true, Position = Vector3.right * wrist,
                    Pixel = new Vector2(wrist * 100f, 0f) }
            };
            return frame;
        }

        private static FbtFrame Frame(int id, long timestamp, Vector3 position, Vector2 pixel)
        {
            return new FbtFrame
            {
                Model = "rtmw3d",
                FrameId = id,
                TimestampNs = timestamp,
                SkeletonOk = true,
                Joints = new[]
                {
                    new FbtJoint
                    {
                        Role = "hips",
                        Position = position,
                        Pixel = pixel,
                        Tracked = true,
                        Confidence = 1f,
                    },
                },
            };
        }
    }
}
