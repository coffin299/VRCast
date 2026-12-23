using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    public class FbtAvatarLandmarksTests
    {
        [TestCase(false, "left_lower_leg", 1f, 180f)]
        [TestCase(true, "right_lower_leg", -1f, 459f)]
        public void MirrorMapsAnatomicalSideAndLateralCoordinateTogether(bool mirror, string role, float sign, float x)
        {
            var q = new FbtJoint { Role = "left_lower_leg", Position = new Vector3(.2f, -.3f, -.4f),
                Pixel = new Vector2(180, 275), Tracked = true };
            var frame = new FbtFrame { InputWidth = 640, Joints = new[] { q } };
            var landmarks = new FbtAvatarLandmarks();
            landmarks.Read(frame, !mirror);
            landmarks.Read(frame, mirror);
            Assert.That(landmarks.Points.Count, Is.EqualTo(1));
            Assert.That(landmarks.Points[role], Is.EqualTo(new Vector3(.2f * sign, -.3f, -.4f)));
            Assert.That(landmarks.Pixels[role], Is.EqualTo(new Vector2(x, 275)));
            Assert.That(frame.Joints[0].Role, Is.EqualTo("left_lower_leg"));
            Assert.That(frame.Joints[0].Pixel, Is.EqualTo(q.Pixel), "Raw overlay/OSC observation must not be modified.");
        }

        [TestCase(639.8f, true)]
        [TestCase(-.2f, false)]
        [TestCase(640f, false)]
        public void ReflectionPreservesWhetherSubpixelIsInsideCamera(float u, bool inside)
        {
            var f = new FbtFrame { InputWidth = 640, Joints = new[]
                { new FbtJoint { Role = "hips", Tracked = true, Pixel = new Vector2(u, 0) } } };
            var map = new FbtAvatarLandmarks();
            map.Read(f, true);
            float x = map.Pixels["hips"].x;
            Assert.That(x >= 0 && x < 640, Is.EqualTo(inside));
        }

        [Test]
        public void MissingPixelsRemainAbsentRatherThanTopLeftThroughPacketSmootherAndMirror()
        {
            const string json = "{\"version\":1,\"model\":\"rtmw3d\",\"skeleton_ok\":true,\"input_width\":640,"
                + "\"joints\":[{\"role\":\"left_foot\",\"position\":[1,2,3],\"confidence\":0.8,\"tracking_state\":\"tracked\"},"
                + "{\"role\":\"right_foot\",\"pixel\":[0,0],\"confidence\":1,\"tracking_state\":\"tracked\"}]}";
            Assert.That(FbtPacket.TryParseFrame(json, out var raw), Is.True);
            var landmarks = new FbtAvatarLandmarks();
            landmarks.Read(new FbtLandmarkSmoother().Apply(raw), true);
            Assert.That(landmarks.Points["right_foot"], Is.EqualTo(new Vector3(-1, -2, 3)));
            Assert.That(landmarks.Pixels, Is.Empty);
            Assert.That(landmarks.Points.ContainsKey("left_foot"), Is.False, "Missing 3D must not drive a foot to the origin.");
        }

        [Test]
        public void SmootherDoesNotBlendAcrossGapOrRewind()
        {
            var s = new FbtLandmarkSmoother();
            FbtFrame At(int id, long time, float x) => new FbtFrame
            {
                FrameId = id, TimestampNs = time, SkeletonOk = true, Model = "rtmw3d",
                Joints = new[] { new FbtJoint { Role = "hips", Tracked = true, Position = Vector3.right * x } }
            };
            s.Apply(At(1, 1_000_000_000L, 0));
            var afterGap = s.Apply(At(20, 5_000_000_000L, .8f));
            Assert.That(afterGap.Joints[0].Position.x, Is.EqualTo(.8f));
            var rewind = s.Apply(At(1, 1_000_000_000L, -.6f));
            Assert.That(rewind.Joints[0].Position.x, Is.EqualTo(-.6f));
        }
    }
}
