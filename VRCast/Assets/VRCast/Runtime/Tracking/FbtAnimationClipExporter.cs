using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>Writes sampled full-body landmark poses as a Unity-importable text AnimationClip.</summary>
    public static class FbtAnimationClipExporter
    {
        private readonly struct Segment
        {
            public readonly HumanBodyBones Bone;
            public readonly HumanBodyBones Child;
            public readonly string Start;
            public readonly string End;

            public Segment(HumanBodyBones bone, HumanBodyBones child, string start, string end)
            {
                Bone = bone;
                Child = child;
                Start = start;
                End = end;
            }
        }

        private static readonly Segment[] Segments = CreateSegments();

        public static void Export(string path, Animator animator, IReadOnlyList<FbtFrame> frames, float userHeight,
            bool standWhenFeetHidden = true)
        {
            if (animator == null || !animator.isHuman || frames == null || frames.Count == 0)
                throw new InvalidOperationException("A Humanoid avatar and pose frames are required.");

            Transform root = animator.transform;
            int boneCount = (int)HumanBodyBones.LastBone;
            var bones = new Transform[boneCount];
            var restRotations = new Quaternion[boneCount];
            var restDirections = new Vector3[boneCount];
            for (int i = 0; i < boneCount; i++)
            {
                bones[i] = animator.GetBoneTransform((HumanBodyBones)i);
                restRotations[i] = bones[i] != null
                    ? Quaternion.Inverse(root.rotation) * bones[i].rotation
                    : Quaternion.identity;
            }
            foreach (Segment segment in Segments)
            {
                Transform start = bones[(int)segment.Bone];
                if (start == null)
                    continue;
                Transform end = segment.Child != HumanBodyBones.LastBone ? bones[(int)segment.Child] : null;
                Vector3 direction = end != null ? end.position - start.position : Vector3.zero;
                if (direction.sqrMagnitude < 1e-8f)
                {
                    int parent = HumanoidRetarget.Parent[(int)segment.Bone];
                    direction = parent >= 0 && bones[parent] != null
                        ? start.position - bones[parent].position
                        : start.forward;
                }

                restDirections[(int)segment.Bone] = root.InverseTransformDirection(direction.normalized);
            }

            Vector3 restHips = bones[(int)HumanBodyBones.Hips] != null
                ? root.InverseTransformPoint(bones[(int)HumanBodyBones.Hips].position) : Vector3.zero;
            Vector3 restLeftFoot = bones[(int)HumanBodyBones.LeftFoot] != null
                ? root.InverseTransformPoint(bones[(int)HumanBodyBones.LeftFoot].position) : restHips;
            Vector3 restRightFoot = bones[(int)HumanBodyBones.RightFoot] != null
                ? root.InverseTransformPoint(bones[(int)HumanBodyBones.RightFoot].position) : restHips;
            var plant = new MediaPipeFbtLocomotion.PlantState();
            Vector2 hipPixelAnchor = Vector2.zero;
            float hipZAnchor = 0f;
            bool hasHipPixelAnchor = false;
            Vector3 restHipsLocal = bones[(int)HumanBodyBones.Hips] != null
                ? bones[(int)HumanBodyBones.Hips].localPosition : Vector3.zero;

            var smoothed = new List<FbtFrame>(frames);
            new FbtLandmarkSmoother().ApplyInPlace(smoothed);

            var keys = new List<FramePose>();
            float firstTimestamp = -1f;
            for (int i = 0; i < smoothed.Count; i++)
            {
                FbtFrame frame = smoothed[i];
                if (frame == null || !frame.SkeletonOk || !FbtPacket.IsLandmarkModel(frame.Model))
                    continue;
                float timestamp = Math.Max(0, frame.TimestampNs) / 1_000_000_000f;
                if (firstTimestamp < 0f) firstTimestamp = timestamp;
                FramePose pose = BuildPose(frame, timestamp - firstTimestamp, root, bones, restRotations,
                    restDirections, userHeight, restHips, restLeftFoot, restRightFoot, restHipsLocal, ref plant,
                    ref hipPixelAnchor, ref hipZAnchor, ref hasHipPixelAnchor, standWhenFeetHidden);
                if (keys.Count > 0)
                {
                    Quaternion[] previous = keys[keys.Count - 1].Rotations;
                    for (int bone = 0; bone < pose.Rotations.Length; bone++)
                    {
                        if (QuaternionDot(previous[bone], pose.Rotations[bone]) < 0f)
                        {
                            Quaternion q = pose.Rotations[bone];
                            pose.Rotations[bone] = new Quaternion(-q.x, -q.y, -q.z, -q.w);
                        }
                    }
                }
                keys.Add(pose);
            }
            if (keys.Count == 0)
                throw new InvalidOperationException("The video did not contain a valid body pose.");

            WriteClip(path, keys, root, bones);
        }

        private static FramePose BuildPose(FbtFrame frame, float time, Transform root, Transform[] bones,
            Quaternion[] restRotations, Vector3[] restDirections, float userHeight, Vector3 restHips,
            Vector3 restLeftFoot, Vector3 restRightFoot, Vector3 restHipsLocal,
            ref MediaPipeFbtLocomotion.PlantState plant, ref Vector2 hipPixelAnchor, ref float hipZAnchor,
            ref bool hasHipPixelAnchor, bool standWhenFeetHidden)
        {
            var points = new Dictionary<string, Vector3>();
            var pixels = new Dictionary<string, Vector2>();
            foreach (FbtJoint joint in frame.Joints)
            {
                if (joint.Tracked && !string.IsNullOrEmpty(joint.Role))
                {
                    points[joint.Role] = joint.Position;
                    pixels[joint.Role] = joint.Pixel;
                }
            }

            Quaternion bodyYaw = Quaternion.identity;
            if (points.TryGetValue("left_shoulder", out Vector3 left) && points.TryGetValue("right_shoulder", out Vector3 right))
            {
                Vector3 lateral = left - right;
                lateral = new Vector3(-lateral.x, 0f, -lateral.z);
                if (lateral.sqrMagnitude > 0.0025f)
                    bodyYaw = Quaternion.FromToRotation(Vector3.forward, Vector3.Cross(Vector3.up, lateral.normalized).normalized);
            }

            bool head = pixels.TryGetValue("head", out Vector2 headPixel);
            bool hip = pixels.TryGetValue("hips", out Vector2 hipsPixel);
            bool leftFoot = pixels.TryGetValue("left_foot", out Vector2 leftFootPixel);
            bool rightFoot = pixels.TryGetValue("right_foot", out Vector2 rightFootPixel);
            bool feetUsable = MediaPipeFbtLocomotion.FeetUsable(hip, hipsPixel, head, headPixel, leftFoot, leftFootPixel,
                rightFoot, rightFootPixel, frame.InputHeight);
            float pixelHeight = MediaPipeFbtLocomotion.EstimateBodyPixelHeight(head, headPixel, hip, hipsPixel,
                leftFoot, leftFootPixel, rightFoot, rightFootPixel, frame.InputHeight);

            var targetWorld = new Quaternion[bones.Length];
            var driven = new bool[bones.Length];
            for (int i = 0; i < bones.Length; i++)
                targetWorld[i] = root.rotation * restRotations[i];

            bool standLegs = standWhenFeetHidden && !feetUsable;
            foreach (Segment segment in Segments)
            {
                int index = (int)segment.Bone;
                if (bones[index] == null)
                    continue;
                if (standLegs && MediaPipeFbtLocomotion.IsLegBone(segment.Bone))
                {
                    targetWorld[index] = root.rotation * restRotations[index];
                    driven[index] = true;
                    continue;
                }

                if (!points.TryGetValue(segment.Start, out Vector3 start)
                    || !points.TryGetValue(segment.End, out Vector3 end))
                    continue;
                Vector3 sourceDirection = end - start;
                Vector3 restDirection = restDirections[index];
                if (sourceDirection.sqrMagnitude < 1e-7f || restDirection.sqrMagnitude < 1e-7f)
                    continue;

                Vector3 targetDirection;
                if (pixelHeight > 8f && pixels.TryGetValue(segment.Start, out Vector2 startPixel)
                    && pixels.TryGetValue(segment.End, out Vector2 endPixel))
                {
                    float metresPerPixel = userHeight / pixelHeight;
                    targetDirection = new Vector3(-(endPixel.x - startPixel.x) * metresPerPixel,
                        -(endPixel.y - startPixel.y) * metresPerPixel, -sourceDirection.z).normalized;
                }
                else
                {
                    targetDirection = new Vector3(-sourceDirection.x, sourceDirection.y, -sourceDirection.z).normalized;
                }

                Quaternion torsoYaw = IsTorso(segment.Bone) ? bodyYaw : Quaternion.identity;
                targetWorld[index] = root.rotation * torsoYaw * Quaternion.FromToRotation(restDirection, targetDirection)
                    * restRotations[index];
                driven[index] = true;
            }

            var localRotations = ResolveLocalRotations(root, bones, targetWorld, driven);
            Vector3 hipsPosition = restHipsLocal;
            if (pixelHeight > 8f && hip && points.TryGetValue("hips", out Vector3 hipWorld))
            {
                float mpp = userHeight / pixelHeight;
                Vector3 offset = Vector3.zero;
                bool hasOffset = false;
                if (feetUsable)
                {
                    int support = MediaPipeFbtLocomotion.ChooseSupport(leftFoot, leftFootPixel, rightFoot, rightFootPixel,
                        plant.HasPlant ? plant.Side : MediaPipeFbtLocomotion.SideNone);
                    if (support != MediaPipeFbtLocomotion.SideNone)
                    {
                        string footRole = support == MediaPipeFbtLocomotion.SideLeft ? "left_foot" : "right_foot";
                        Vector2 footPixel = support == MediaPipeFbtLocomotion.SideLeft ? leftFootPixel : rightFootPixel;
                        if (points.TryGetValue(footRole, out Vector3 footWorld))
                        {
                            Vector3 footFromHip = MediaPipeFbtLocomotion.FootFromHip(hipsPixel, footPixel, hipWorld,
                                footWorld, mpp);
                            Vector3 restFoot = support == MediaPipeFbtLocomotion.SideLeft ? restLeftFoot : restRightFoot;
                            Vector3 hipsRoot = MediaPipeFbtLocomotion.ResolveHips(ref plant, support, footFromHip,
                                restFoot, restHips);
                            offset = hipsRoot - restHips;
                            hasOffset = true;
                        }
                    }
                }

                if (!hasOffset)
                {
                    // 書き出しでも、足が使えないフレームは腰画素の移動を使う
                    MediaPipeFbtLocomotion.Reset(ref plant);
                    if (!hasHipPixelAnchor)
                    {
                        hipPixelAnchor = hipsPixel;
                        hipZAnchor = hipWorld.z;
                        hasHipPixelAnchor = true;
                    }

                    offset = MediaPipeFbtLocomotion.HipPixelOffset(hipsPixel, hipPixelAnchor, hipWorld.z, hipZAnchor,
                        mpp);
                    hasOffset = true;
                }

                if (hasOffset)
                {
                    // ルート基準の差分をローカル位置へ（腰の親がルート直下なら一致）
                    hipsPosition = restHipsLocal + (bones[(int)HumanBodyBones.Hips].parent != null
                        ? bones[(int)HumanBodyBones.Hips].parent.InverseTransformVector(
                            root.TransformVector(offset))
                        : offset);
                }
            }
            return new FramePose(time, localRotations, hipsPosition);
        }

        private static Quaternion[] ResolveLocalRotations(Transform root, Transform[] bones,
            Quaternion[] targetWorld, bool[] driven)
        {
            var locals = new Quaternion[bones.Length];
            var worlds = new Quaternion[bones.Length];
            var hasWorld = new bool[bones.Length];
            var order = new List<int>();
            for (int i = 0; i < bones.Length; i++) if (bones[i] != null) order.Add(i);
            order.Sort((a, b) => Depth(bones[a], root).CompareTo(Depth(bones[b], root)));
            foreach (int i in order)
            {
                Transform bone = bones[i];
                Quaternion parentWorld = ResolveAncestorWorld(bone.parent, root, bones, worlds, hasWorld);
                if (driven[i])
                {
                    worlds[i] = targetWorld[i];
                    hasWorld[i] = true;
                    locals[i] = Quaternion.Inverse(parentWorld) * worlds[i];
                }
                else
                {
                    Quaternion restLocal = bone.localRotation;
                    worlds[i] = parentWorld * restLocal;
                    hasWorld[i] = true;
                    locals[i] = restLocal;
                }
            }
            return locals;
        }

        private static Quaternion ResolveAncestorWorld(Transform parent, Transform root, Transform[] bones,
            Quaternion[] worlds, bool[] hasWorld)
        {
            if (parent == null) return Quaternion.identity;
            Transform node = parent;
            Quaternion localTail = Quaternion.identity;
            while (node != null && node != root)
            {
                int index = FindBone(node, bones);
                if (index >= 0 && hasWorld[index]) return worlds[index] * localTail;
                localTail = node.localRotation * localTail;
                node = node.parent;
            }
            return root.rotation * localTail;
        }

        private static int FindBone(Transform transform, Transform[] bones)
        {
            for (int i = 0; i < bones.Length; i++) if (bones[i] == transform) return i;
            return -1;
        }

        private static int Depth(Transform transform, Transform root)
        {
            int depth = 0;
            for (Transform node = transform; node != null && node != root; node = node.parent) depth++;
            return depth;
        }

        private static bool IsTorso(HumanBodyBones bone) => bone == HumanBodyBones.Hips
            || bone == HumanBodyBones.Spine || bone == HumanBodyBones.Chest || bone == HumanBodyBones.UpperChest;

        private static Segment[] CreateSegments()
        {
            var segments = new List<Segment>
            {
                new Segment(HumanBodyBones.Hips, HumanBodyBones.Spine, "hips", "spine"),
                new Segment(HumanBodyBones.Spine, HumanBodyBones.Chest, "spine", "chest"),
                new Segment(HumanBodyBones.Chest, HumanBodyBones.UpperChest, "chest", "upper_chest"),
                new Segment(HumanBodyBones.UpperChest, HumanBodyBones.Neck, "upper_chest", "neck"),
                new Segment(HumanBodyBones.LeftShoulder, HumanBodyBones.LeftUpperArm, "upper_chest", "left_shoulder"),
                new Segment(HumanBodyBones.RightShoulder, HumanBodyBones.RightUpperArm, "upper_chest", "right_shoulder"),
                new Segment(HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, "left_shoulder", "left_upper_arm"),
                new Segment(HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, "right_shoulder", "right_upper_arm"),
                new Segment(HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand, "left_upper_arm", "left_lower_arm"),
                new Segment(HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand, "right_upper_arm", "right_lower_arm"),
                new Segment(HumanBodyBones.LeftHand, HumanBodyBones.LeftMiddleProximal, "left_lower_arm", "left_middle_proximal"),
                new Segment(HumanBodyBones.RightHand, HumanBodyBones.RightMiddleProximal, "right_lower_arm", "right_middle_proximal"),
                new Segment(HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, "left_upper_leg", "left_lower_leg"),
                new Segment(HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, "right_upper_leg", "right_lower_leg"),
                new Segment(HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot, "left_lower_leg", "left_foot"),
                new Segment(HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot, "right_lower_leg", "right_foot"),
                new Segment(HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes, "left_foot", "left_toes"),
                new Segment(HumanBodyBones.RightFoot, HumanBodyBones.RightToes, "right_foot", "right_toes"),
            };
            AddFingers(segments, "left", HumanBodyBones.LeftThumbProximal);
            AddFingers(segments, "right", HumanBodyBones.RightThumbProximal);
            return segments.ToArray();
        }

        private static void AddFingers(List<Segment> segments, string side, HumanBodyBones start)
        {
            string[] fingers = { "thumb", "index", "middle", "ring", "little" };
            int bone = (int)start;
            for (int finger = 0; finger < fingers.Length; finger++)
            {
                string prefix = side + "_" + fingers[finger];
                segments.Add(new Segment((HumanBodyBones)bone, (HumanBodyBones)(bone + 1),
                    prefix + "_proximal", prefix + "_intermediate"));
                segments.Add(new Segment((HumanBodyBones)(bone + 1), (HumanBodyBones)(bone + 2),
                    prefix + "_intermediate", prefix + "_distal"));
                segments.Add(new Segment((HumanBodyBones)(bone + 2), HumanBodyBones.LastBone,
                    prefix + "_distal", prefix + "_tip"));
                bone += 3;
            }
        }

        private static void WriteClip(string path, List<FramePose> poses, Transform root, Transform[] bones)
        {
            var builder = new StringBuilder(poses.Count * 5000);
            builder.AppendLine("%YAML 1.1").AppendLine("%TAG !u! tag:unity3d.com,2011:")
                .AppendLine("--- !u!74 &7400000").AppendLine("AnimationClip:")
                .AppendLine("  m_ObjectHideFlags: 0").AppendLine("  m_CorrespondingSourceObject: {fileID: 0}")
                .AppendLine("  m_PrefabInstance: {fileID: 0}").AppendLine("  m_PrefabAsset: {fileID: 0}")
                .AppendLine("  m_Name: " + YamlQuote(Path.GetFileNameWithoutExtension(path))).AppendLine("  serializedVersion: 7")
                .AppendLine("  m_Legacy: 0").AppendLine("  m_Compressed: 0").AppendLine("  m_UseHighQualityCurve: 1")
                .AppendLine("  m_RotationCurves: []").AppendLine("  m_CompressedRotationCurves: []")
                .AppendLine("  m_EulerCurves: []").AppendLine("  m_PositionCurves: []").AppendLine("  m_ScaleCurves: []")
                .AppendLine("  m_FloatCurves: []").AppendLine("  m_PPtrCurves: []").AppendLine("  m_SampleRate: 30")
                .AppendLine("  m_WrapMode: 0").AppendLine("  m_Bounds:").AppendLine("    m_Center: {x: 0, y: 0, z: 0}")
                .AppendLine("    m_Extent: {x: 0, y: 0, z: 0}").AppendLine("  m_ClipBindingConstant:")
                .AppendLine("    genericBindings: []").AppendLine("    pptrCurveMapping: []").AppendLine("  m_AnimationClipSettings:")
                .AppendLine("    serializedVersion: 2").AppendLine("    m_AdditiveReferencePoseClip: {fileID: 0}")
                .AppendLine("    m_AdditiveReferencePoseTime: 0").AppendLine("    m_StartTime: 0")
                .AppendLine("    m_StopTime: " + F(poses[poses.Count - 1].Time)).AppendLine("    m_OrientationOffsetY: 0")
                .AppendLine("    m_Level: 0").AppendLine("    m_CycleOffset: 0").AppendLine("    m_LoopTime: 0")
                .AppendLine("    m_LoopBlend: 0").AppendLine("    m_LoopBlendOrientation: 0")
                .AppendLine("    m_LoopBlendPositionY: 0").AppendLine("    m_LoopBlendPositionXZ: 0")
                .AppendLine("    m_KeepOriginalOrientation: 0").AppendLine("    m_KeepOriginalPositionY: 1")
                .AppendLine("    m_KeepOriginalPositionXZ: 0").AppendLine("    m_HeightFromFeet: 0")
                .AppendLine("    m_Mirror: 0").AppendLine("  m_EditorCurves:");

            for (int boneIndex = 0; boneIndex < bones.Length; boneIndex++)
            {
                Transform bone = bones[boneIndex];
                if (bone == null) continue;
                string bindingPath = RelativePath(root, bone);
                for (int component = 0; component < 4; component++)
                {
                    int captured = component;
                    AppendCurve(builder, bindingPath, "m_LocalRotation." + "xyzw"[component], poses,
                        pose => QuaternionComponent(pose.Rotations[boneIndex], captured));
                }
            }

            int hipsIndex = (int)HumanBodyBones.Hips;
            if (bones[hipsIndex] != null)
            {
                string hipsPath = RelativePath(root, bones[hipsIndex]);
                for (int component = 0; component < 3; component++)
                {
                    int captured = component;
                    AppendCurve(builder, hipsPath, "m_LocalPosition." + "xyz"[component], poses,
                        pose => VectorComponent(pose.HipsPosition, captured));
                }
            }

            builder.AppendLine("  m_EulerEditorCurves: []").AppendLine("  m_HasGenericRootTransform: 0")
                .AppendLine("  m_Has MotionCurves: 0").AppendLine("  m_Events: []");
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
        }

        private static void AppendCurve(StringBuilder builder, string path, string attribute, List<FramePose> poses,
            Func<FramePose, float> value)
        {
            builder.AppendLine("  - serializedVersion: 2").AppendLine("    curve:").AppendLine("      serializedVersion: 2")
                .AppendLine("      m_Curve:");
            for (int i = 0; i < poses.Count; i++)
            {
                float current = value(poses[i]);
                builder.AppendLine("      - serializedVersion: 3").AppendLine("        time: " + F(poses[i].Time))
                    .AppendLine("        value: " + F(current)).AppendLine("        inSlope: 0").AppendLine("        outSlope: 0")
                    .AppendLine("        tangentMode: 0").AppendLine("        weightedMode: 0")
                    .AppendLine("        inWeight: 0.33333334").AppendLine("        outWeight: 0.33333334");
            }
            builder.AppendLine("      m_PreInfinity: 2").AppendLine("      m_PostInfinity: 2").AppendLine("      m_RotationOrder: 4")
                .AppendLine("    attribute: " + attribute).AppendLine("    path: " + YamlQuote(path)).AppendLine("    classID: 4")
                .AppendLine("    script: {fileID: 0}").AppendLine("    flags: 0");
        }

        private static float QuaternionDot(Quaternion a, Quaternion b) => a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        private static float QuaternionComponent(Quaternion q, int index) => index == 0 ? q.x : index == 1 ? q.y : index == 2 ? q.z : q.w;
        private static float VectorComponent(Vector3 v, int index) => index == 0 ? v.x : index == 1 ? v.y : v.z;
        private static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string YamlQuote(string value) => "\"" + (value ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        private static string RelativePath(Transform root, Transform target)
        {
            var names = new List<string>();
            for (Transform node = target; node != null && node != root; node = node.parent) names.Add(node.name);
            names.Reverse();
            return string.Join("/", names.ToArray());
        }

        private sealed class FramePose
        {
            public readonly float Time;
            public readonly Quaternion[] Rotations;
            public readonly Vector3 HipsPosition;
            public FramePose(float time, Quaternion[] rotations, Vector3 hipsPosition)
            { Time = time; Rotations = rotations; HipsPosition = hipsPosition; }
        }
    }
}
