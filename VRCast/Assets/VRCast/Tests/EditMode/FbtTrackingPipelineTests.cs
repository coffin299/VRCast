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

        [Test]
        public void SolvedPacketsKeepInferred3dWithoutInventingPixelEvidence()
        {
            const string packet = "{\"version\":1,\"model\":\"rtmw3d\",\"skeleton_ok\":true,"
                + "\"pose_solver\":\"temporal_v1\",\"left_foot_contact\":true,\"joints\":[{\"role\":\"left_foot\","
                + "\"position\":[0,1,0],\"pixel\":[81,112],\"confidence\":0.5,\"tracking_state\":\"inferred\"}]}";
            Assert.That(FbtPacket.TryParseFrame(packet, out var frame));
            Assert.That(frame.LeftFootContact && !frame.RightFootContact && frame.Joints[0].Tracked);
            Assert.That(new FbtLandmarkSmoother().Apply(frame), Is.SameAs(frame));
            var landmarks = new FbtAvatarLandmarks();
            landmarks.Read(frame, true);
            Assert.That(landmarks.Points.ContainsKey("right_foot"));
            Assert.That(landmarks.Pixels.ContainsKey("right_foot"), Is.False);
            Assert.That(FbtPacket.TryParseFrame(packet.Replace("temporal_v1", "unknown"), out var legacy));
            Assert.That(legacy.HumanPoseSolved || legacy.Joints[0].Tracked || legacy.LeftFootContact, Is.False);
        }

        [Test]
        public void CaptureClockChargesLateTransitAgainstTheRenderBudget()
        {
            var c = new MediaPipeFbtLocomotion.CaptureClock();
            Assert.That(c.BlendWindow(0, 1000.0), Is.Zero);
            Assert.That(c.BlendWindow(40_000_000, 1000.04), Is.EqualTo(.030).Within(.001));
            Assert.That(c.BlendWindow(80_000_000, 1000.13), Is.Zero);
            Assert.That(c.BlendWindow(120_000_000, 1000.132), Is.InRange(.015f, .025f));
            Assert.That(c.BlendWindow(10_000, 1003.0), Is.Zero);
        }

        [Test]
        public void ExtendedSolvedArmKeepsItsLastAxialRoll()
        {
            var chain = new FbtLimbChain(Vector3.right, Vector3.right, Vector3.forward, false);
            Assert.That(chain.OrientSolved(Vector3.right, new Vector3(1,1,0),
                Quaternion.identity, out var bent, out _));
            Assert.That(chain.OrientSolved(Vector3.right, Vector3.right, Quaternion.identity, out var straight, out _));
            Assert.That(Vector3.Angle(bent * Vector3.up, straight * Vector3.up), Is.LessThan(.01f));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SolvedAvatarFootStaysPlantedAsPelvisMovesAndReleases(bool mirror)
        {
            using (var rig = new Rig())
            {
                var r = new FbtLandmarkRig(rig.Root,rig.Bones);
                var rot = new Quaternion[rig.Bones.Length]; var drive = new bool[rot.Length];
                Vector3 Solve(int i, bool contact, bool stand = true)
                {
                    var f = Frame(i); f.HumanPoseSolved = true; f.RightFootContact = contact;
                    for (int j=0;j<f.Joints.Length;j++)
                    {
                        f.Joints[j].Pixel.x += i > 1 ? 28f : 0;
                        if (!stand && f.Joints[j].Role == "right_foot") f.Joints[j].PoseFallback = true;
                    }
                    r.Solve(f,mirror,1.7f,stand,rot,drive,out var hip,out bool hasHip);
                    Assert.That(hasHip); return hip;
                }
                Vector3 Ankle(Vector3 hip)
                {
                    var thigh = mirror ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg;
                    var shin = mirror ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg;
                    var end = mirror ? HumanBodyBones.LeftFoot : HumanBodyBones.RightFoot;
                    Vector3 Segment(HumanBodyBones parent, HumanBodyBones child) =>
                        (rot[(int)parent] * Quaternion.Inverse(r.RestRotations[(int)parent]))
                        * (rig.Point(child) - rig.Point(parent));
                    return hip + Segment(HumanBodyBones.Hips,thigh) + Segment(thigh,shin) + Segment(shin,end);
                }
                var hip1 = Solve(1,true);
                var planted = Ankle(hip1);
                var hip2 = Solve(2,true);
                Assert.That(Vector3.Distance(hip1,hip2), Is.GreaterThan(.015f));
                // This initially straight test leg can miss the anchor by its small reach deficit.
                Assert.That(Vector3.Distance(planted,Ankle(hip2)), Is.LessThan(.004f));
                var released = Solve(6,false,false);
                Assert.That(Mathf.Abs(released.x-hip1.x), Is.GreaterThan(.025f));
                Assert.That(drive[(int)(mirror ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg)], Is.False);
                Assert.That(drive[(int)(mirror ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg)]);
            }
        }

        [Test]
        public void ExportExplicitLongLossReturnsToRestAndKeepsTheCaptureTimeline()
        {
            using (var rig = new Rig())
            {
                var frames = new List<FbtFrame>();
                for (int i = 0; i < 61; ++i)
                {
                    var f = Frame(i); f.TimestampNs = i * 40_000_000L;
                    f.HumanPoseSolved = true;
                    f.SkeletonOk = (i >= 4 && i < 18) || i >= 49;
                    frames.Add(f);
                }
                var file = Path.Combine(Path.GetTempPath(), "vrcast-gap-" + Guid.NewGuid().ToString("N") + ".anim");
                try
                {
                    FbtAnimationClipExporter.ExportBound(file,rig.Root,rig.Bones,frames,1.7f,true,false);
                    Assert.That(BodyAnimationClip.TryLoad(file,out var clip,out var error), Is.True,error.ToString());
                    Assert.That(clip.Length,Is.EqualTo(2.4f).Within(.001f));
                    Vector3 handAt(float t)
                    {
                        foreach (var track in clip.Tracks)
                        {
                            var bone = rig.Root.Find(track.Path);
                            if (track.HasRotation) bone.localRotation = track.SampleRotation(t);
                            if (track.HasPosition) bone.localPosition = track.SamplePosition(t,bone.localPosition);
                        }
                        return rig.Point(HumanBodyBones.LeftHand);
                    }
                    Assert.That(handAt(.56f).y,Is.GreaterThan(1.55f));
                    Assert.That(handAt(1.5f).y,Is.EqualTo(1.45f).Within(.01f));
                    Assert.That(handAt(2.36f).y,Is.GreaterThan(1.55f));
                }
                finally { if (File.Exists(file)) File.Delete(file); }
            }
        }

        // Optional reproducible A/B on exactly the same actor observations. Run explicitly in
        // EditMode with VRCAST_POSE_REPLAY_DIR set to replay.py's output directory. No camera,
        // avatar download, screenshot or network access. Emits FK positions after public clip readback.
        [Test, Explicit("Set VRCAST_POSE_REPLAY_DIR to the directory made by Tools/PoseReplay/replay.py")]
        public void ExportReplayAvatarTraces()
        {
            var dir = Environment.GetEnvironmentVariable("VRCAST_POSE_REPLAY_DIR");
            Assert.That(Directory.Exists(dir), Is.True, "Set VRCAST_POSE_REPLAY_DIR first.");
            foreach (var stage in new[] {"baseline", "live", "offline"})
            {
                using (var rig = new Rig())
                {
                    var frames = new List<FbtFrame>();
                    foreach (var line in File.ReadLines(Path.Combine(dir, stage + ".jsonl")))
                    {
                        Assert.That(FbtPacket.TryParseFrame(line, out var f));
                        frames.Add(f);
                    }
                    var clipPath = Path.Combine(dir, stage + ".anim");
                    FbtAnimationClipExporter.ExportBound(clipPath, rig.Root, rig.Bones, frames, 1.7f, true, false);
                    Assert.That(BodyAnimationClip.TryLoad(clipPath, out var clip, out var error), Is.True, error.ToString());
                    int first = frames.FindIndex(f => f.SkeletonOk);
                    Assert.That(first, Is.GreaterThanOrEqualTo(0));
                    using (var trace = new StreamWriter(Path.Combine(dir, stage + ".avatar.csv")))
                    {
                        trace.WriteLine("frame_id,timestamp_ns,hand_x,hand_y,hand_z,foot_x,foot_y,foot_z,elbow_deg,upper_arm_delta_deg,hip_x,hip_y,hip_z,shoulder_x,shoulder_y,shoulder_z");
                        Quaternion previous = Quaternion.identity;
                        int start = frames[0].HumanPoseSolved ? 0 : first;
                        for (int i = start; i < frames.Count; i++)
                        {
                            float t = (frames[i].TimestampNs - frames[start].TimestampNs) * 1e-9f;
                            foreach (var tr in clip.Tracks)
                            {
                                var b = rig.Root.Find(tr.Path);
                                if (tr.HasRotation) b.localRotation = tr.SampleRotation(t);
                                if (tr.HasPosition) b.localPosition = tr.SamplePosition(t,b.localPosition);
                            }
                            var hip = rig.Point(HumanBodyBones.Hips);
                            var shoulder = rig.Point(HumanBodyBones.LeftUpperArm);
                            var hand = rig.Point(HumanBodyBones.LeftHand);
                            var elbow = rig.Point(HumanBodyBones.LeftLowerArm);
                            var foot = rig.Point(HumanBodyBones.RightFoot);
                            float bend = Vector3.Angle(elbow - rig.Point(HumanBodyBones.LeftUpperArm), hand - elbow);
                            var arm = rig.Bones[(int)HumanBodyBones.LeftUpperArm].localRotation;
                            float delta = i == start ? 0 : Quaternion.Angle(previous, arm);
                            previous = arm;
                            trace.WriteLine(FormattableString.Invariant($"{frames[i].FrameId},{frames[i].TimestampNs},{hand.x:R},{hand.y:R},{hand.z:R},{foot.x:R},{foot.y:R},{foot.z:R},{bend:R},{delta:R},{hip.x:R},{hip.y:R},{hip.z:R},{shoulder.x:R},{shoulder.y:R},{shoulder.z:R}"));
                        }
                    }
                }
            }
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
