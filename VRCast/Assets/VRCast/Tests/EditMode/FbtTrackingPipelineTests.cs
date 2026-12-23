using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using VRCast.Animations;
using VRCast.Tracking;

namespace VRCast.Tests
{
    // A real Transform hierarchy and an actual exported/read-back .anim, not just quaternion helpers.
    public class FbtTrackingPipelineTests
    {
        internal sealed class Rig : IDisposable
        {
            internal readonly Transform Root = new GameObject("Avatar").transform;
            internal readonly Transform[] Bones = new Transform[(int)HumanBodyBones.LastBone];

            internal Rig()
            {
                Root.rotation = Quaternion.AngleAxis(39f, Vector3.up);
                Add(HumanBodyBones.Hips, null, new Vector3(0, .95f, 0));
                Add(HumanBodyBones.Spine, HumanBodyBones.Hips, new Vector3(0, 1.12f, 0));
                Add(HumanBodyBones.Chest, HumanBodyBones.Spine, new Vector3(0, 1.28f, 0));
                Add(HumanBodyBones.UpperChest, HumanBodyBones.Chest, new Vector3(0, 1.45f, 0));
                for (int s = -1; s <= 1; s += 2)
                {
                    string side = s < 0 ? "Left" : "Right";
                    HumanBodyBones B(string suffix) => (HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), side + suffix);
                    Add(B("UpperLeg"), HumanBodyBones.Hips, new Vector3(s * .105f, .95f, 0));
                    Add(B("LowerLeg"), B("UpperLeg"), new Vector3(s * .105f, .49f, 0));
                    Add(B("Foot"), B("LowerLeg"), new Vector3(s * .105f, .05f, 0));
                    Add(B("Toes"), B("Foot"), new Vector3(s * .105f, .01f, .15f));
                    Add(B("UpperArm"), HumanBodyBones.UpperChest, new Vector3(s * .22f, 1.45f, 0));
                    Add(B("LowerArm"), B("UpperArm"), new Vector3(s * .50f, 1.45f, 0));
                    Add(B("Hand"), B("LowerArm"), new Vector3(s * .75f, 1.45f, 0));
                }
            }

            private void Add(HumanBodyBones id, HumanBodyBones? parent, Vector3 position)
            {
                var bone = new GameObject(id.ToString()).transform;
                bone.SetParent(parent.HasValue ? Bones[(int)parent.Value] : Root, false);
                bone.position = Root.TransformPoint(position);
                // Deliberately nontrivial import/bind axes.
                bone.rotation = Root.rotation * Quaternion.AngleAxis(13f + (int)id, Vector3.forward);
                Bones[(int)id] = bone;
            }

            internal Vector3 Point(HumanBodyBones bone) => Root.InverseTransformPoint(Bones[(int)bone].position);
            public void Dispose() => UnityEngine.Object.DestroyImmediate(Root.gameObject);
        }

        // Subject's left elbow rises. The left knee is deliberately predicted behind the leg.
        // Images are not mirrored; these are parsed-packet XYZ (X right, Y up, Z away).
        internal static FbtFrame Frame(int id = 1)
        {
            var joints = new List<FbtJoint>();
            void P(string name, float x, float y, float z = 0) => joints.Add(new FbtJoint { Role = name,
                Tracked = true, Confidence = 1f, Position = new Vector3(-x, y, -z),
                Pixel = new Vector2(320 - 300 * x, 640 - 300 * y) });
            P("hips", 0, .95f); P("spine", 0, 1.12f); P("chest", 0, 1.28f); P("upper_chest", 0, 1.45f);
            P("neck", 0, 1.54f); P("head", 0, 1.65f);
            P("left_upper_leg", -.105f, .95f); P("left_lower_leg", -.105f, .62f, -.32f);
            P("left_foot", -.105f, .25f); P("left_toes", -.105f, .21f, .15f);
            P("right_upper_leg", .105f, .95f); P("right_lower_leg", .105f, .49f); P("right_foot", .105f, .05f);
            P("right_toes", .105f, .01f, .15f);
            P("left_shoulder", -.22f, 1.45f); P("left_upper_arm", -.36f, 1.48f, .24f); P("left_lower_arm", -.45f, 1.69f, .30f);
            P("right_shoulder", .22f, 1.45f); P("right_upper_arm", .50f, 1.45f); P("right_lower_arm", .75f, 1.45f);
            return new FbtFrame { Model = "rtmw3d", FrameId = id, TimestampNs = id * 40_000_000L,
                SkeletonOk = true, InputWidth = 640, InputHeight = 720, Joints = joints.ToArray() };
        }

        internal static void CheckPose(Rig rig, bool mirror)
        {
            Vector3 knee = rig.Point(mirror ? HumanBodyBones.RightLowerLeg : HumanBodyBones.LeftLowerLeg);
            Vector3 straight = rig.Point(mirror ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg);
            Vector3 hand = rig.Point(mirror ? HumanBodyBones.RightHand : HumanBodyBones.LeftHand);
            Vector3 ankle = rig.Point(mirror ? HumanBodyBones.RightFoot : HumanBodyBones.LeftFoot);
            Assert.That(knee.z, Is.GreaterThan(.20f), "Bending knee must be in front of the pelvis, even on a rotated rig.");
            Assert.That(Mathf.Abs(straight.z), Is.LessThan(.025f), "The other side stays straight.");
            Assert.That(ankle.y, Is.LessThan(knee.y));
            Assert.That(hand.y, Is.GreaterThan(1.60f), "The raised wrist and knee must map to the same anatomical side.");
        }

        [TestCase(false, true)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(true, false)]
        public void OcclusionOnlyReleasesTheMissingSideAndItReacquires(bool mirror, bool stand)
        {
            using (var rig = new Rig())
            {
                var solver = new FbtLandmarkRig(rig.Root, rig.Bones);
                var rotations = new Quaternion[rig.Bones.Length];
                var driven = new bool[rig.Bones.Length];
                void Solve(int id, bool hide)
                {
                    var f = Frame(id);
                    for (int i = 0; i < f.Joints.Length; i++)
                    {
                        ref FbtJoint j = ref f.Joints[i];
                        if (j.Role == "right_lower_leg")
                        {
                            j.Position.y = .62f; j.Position.z = .32f; j.Pixel.y = 454;
                            j.Tracked = !hide;
                        }
                        if (j.Role == "right_foot")
                        {
                            j.Position.y = .25f; j.Pixel.y = 565;
                            if (hide) j.Pixel.x = -15; // A high-score ankle outside the actual image.
                        }
                    }
                    solver.Solve(f, mirror, 1.7f, stand, rotations, driven, out _, out _);
                }
                int lost = (int)(mirror ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg);
                int visible = (int)(mirror ? HumanBodyBones.RightUpperLeg : HumanBodyBones.LeftUpperLeg);
                int ankle = (int)(mirror ? HumanBodyBones.LeftFoot : HumanBodyBones.RightFoot);
                float Forward(int b) => (rotations[b] * Quaternion.Inverse(solver.RestRotations[b]) * Vector3.down).z;
                Solve(1, false);
                Assert.That(driven[lost] && Forward(lost) > .4f, Is.True);
                Solve(12, true); // Longer than the occlusion hold.
                Assert.That(driven[visible] && Forward(visible) > .4f, Is.True);
                Assert.That(driven[ankle], Is.EqualTo(stand));
                if (stand) Assert.That(Forward(lost), Is.EqualTo(0f).Within(.02f));
                Solve(13, false);
                Assert.That(driven[lost] && Forward(lost) > .4f, Is.True);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExportAndPreview_PreserveRaisedSideAndForwardKnee(bool mirror)
        {
            using (var rig = new Rig())
            {
                string file = Path.Combine(Path.GetTempPath(), "vrcast-fbt-" + Guid.NewGuid().ToString("N") + ".anim");
                try
                {
                    FbtAnimationClipExporter.ExportBound(file, rig.Root, rig.Bones, new[] { Frame(), Frame(2) }, 1.7f, true, mirror);
                    Assert.That(BodyAnimationClip.TryLoad(file, out var clip, out var error), Is.True, error.ToString());
                    Assert.That(clip.Length, Is.EqualTo(.04f).Within(.001f));
                    foreach (var track in clip.Tracks)
                    {
                        Transform bone = rig.Root.Find(track.Path);
                        Assert.That(bone, Is.Not.Null, track.Path);
                        if (track.HasRotation) bone.localRotation = track.SampleRotation(clip.Length);
                        if (track.HasPosition) bone.localPosition = track.SamplePosition(clip.Length, bone.localPosition);
                    }
                    CheckPose(rig, mirror);
                }
                finally { if (File.Exists(file)) File.Delete(file); }
            }
        }
    }
}
