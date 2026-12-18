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
