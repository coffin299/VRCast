using System;
using System.Collections.Generic;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// MediaPipe landmark to Humanoid retargeting, kept separate from the legacy VMC/quaternion path.
    /// Every segment is solved from its own direction in avatar-root space. MediaPipe shoulder yaw
    /// is applied to the torso chain so turns propagate through the chest and head.
    /// </summary>
    [DefaultExecutionOrder(-87)]
    public sealed class MediaPipeFbtRetargeter : MonoBehaviour
    {
        private const float FilterCutoff = 2.5f;
        private const float FilterBeta = 0.025f;
        private const float FadeSeconds = 0.2f;
        private const float PixelFilterCutoff = 2.0f;

        private static readonly Segment[] Segments =
        {
            new Segment(HumanBodyBones.Hips, "hips", "spine", HumanBodyBones.Spine),
            new Segment(HumanBodyBones.Spine, "spine", "chest", HumanBodyBones.Chest),
            new Segment(HumanBodyBones.Chest, "chest", "upper_chest", HumanBodyBones.UpperChest),
            new Segment(HumanBodyBones.UpperChest, "upper_chest", "neck", HumanBodyBones.Neck),
            new Segment(HumanBodyBones.LeftShoulder, "upper_chest", "left_shoulder", HumanBodyBones.LeftUpperArm),
            new Segment(HumanBodyBones.RightShoulder, "upper_chest", "right_shoulder", HumanBodyBones.RightUpperArm),
            new Segment(HumanBodyBones.LeftUpperArm, "left_shoulder", "left_upper_arm", HumanBodyBones.LeftLowerArm),
            new Segment(HumanBodyBones.RightUpperArm, "right_shoulder", "right_upper_arm", HumanBodyBones.RightLowerArm),
            new Segment(HumanBodyBones.LeftLowerArm, "left_upper_arm", "left_lower_arm", HumanBodyBones.LeftHand),
            new Segment(HumanBodyBones.RightLowerArm, "right_upper_arm", "right_lower_arm", HumanBodyBones.RightHand),
            new Segment(HumanBodyBones.LeftUpperLeg, "left_upper_leg", "left_lower_leg", HumanBodyBones.LeftLowerLeg),
            new Segment(HumanBodyBones.RightUpperLeg, "right_upper_leg", "right_lower_leg", HumanBodyBones.RightLowerLeg),
            new Segment(HumanBodyBones.LeftLowerLeg, "left_lower_leg", "left_foot", HumanBodyBones.LeftFoot),
            new Segment(HumanBodyBones.RightLowerLeg, "right_lower_leg", "right_foot", HumanBodyBones.RightFoot),
            new Segment(HumanBodyBones.LeftFoot, "left_foot", "left_toes", HumanBodyBones.LeftToes),
            new Segment(HumanBodyBones.RightFoot, "right_foot", "right_toes", HumanBodyBones.RightToes),
        };

        private readonly FbtRotationSmoother[] _filters = new FbtRotationSmoother[HumanoidPoseFrame.BoneCount];
        private readonly FbtVectorSmoother _hipFilter = new FbtVectorSmoother();
        private FbtSidecarProcess _source;
        private AppSettings _settings;
        private Transform _root;
        private Transform[] _bones;
        private int[] _order;
        private Quaternion[] _restRootRotations;
        private Vector3[] _restDirections;
        private Quaternion[] _targetRootRotations;
        private bool[] _drive;
        private Quaternion[] _baseRotations;
        private Quaternion[] _writtenRotations;
        private Vector3 _baseHipsPosition;
        private Vector3 _writtenHipsPosition;
        private Vector3 _targetHipOffset;
        private bool _hasHipOffset;
        private Quaternion _bodyYaw = Quaternion.identity;
        private int _lastFrame = -1;
        private bool _applied;
        private float _weight;

        public bool Suspended { get; set; }
        public bool IsTracking { get; private set; }

        public void Initialize(Animator animator, FbtSidecarProcess source, AppSettings settings)
        {
            _source = source;
            _settings = settings;
            _root = animator != null ? animator.transform : null;
            if (animator == null || !animator.isHuman || animator.avatar == null)
            {
                return;
            }

            int count = HumanoidPoseFrame.BoneCount;
            _bones = new Transform[count];
            _restRootRotations = new Quaternion[count];
            _restDirections = new Vector3[count];
            _targetRootRotations = new Quaternion[count];
            _drive = new bool[count];
            _baseRotations = new Quaternion[count];
            _writtenRotations = new Quaternion[count];
            for (int i = 0; i < count; i++)
            {
                _filters[i] = new FbtRotationSmoother();
                _bones[i] = HumanoidRetarget.IsExcluded(i) ? null : animator.GetBoneTransform((HumanBodyBones)i);
                _restRootRotations[i] = _bones[i] != null
                    ? Quaternion.Inverse(_root.rotation) * _bones[i].rotation
                    : Quaternion.identity;
            }

            _order = CreateOrder(_bones, _root);
            foreach (Segment segment in Segments)
            {
                int bone = (int)segment.Bone;
                Transform start = _bones[bone];
                Transform end = _bones[(int)segment.Child];
                if (start != null && end != null)
                {
                    _restDirections[bone] = _root.InverseTransformDirection(end.position - start.position).normalized;
                }
            }

            if (_bones[(int)HumanBodyBones.Hips] == null)
            {
                VRCastLog.Warning("Fbt", "MediaPipe retargeting requires a Humanoid avatar with Hips");
                _bones = null;
            }
        }

        private void Update()
        {
            if (!_applied || _bones == null)
            {
                return;
            }

            foreach (int bone in _order)
            {
                if (_bones[bone].localRotation == _writtenRotations[bone])
                {
                    _bones[bone].localRotation = _baseRotations[bone];
                }
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            if (hips.localPosition == _writtenHipsPosition)
            {
                hips.localPosition = _baseHipsPosition;
            }
            _applied = false;
        }

        private void LateUpdate()
        {
            if (_settings == null || _bones == null)
            {
                return;
            }

            bool allowed = !Suspended && _settings.experimentalFbtEnabled;
            FbtFrame frame = null;
            bool received = allowed && _source != null && _source.TryGetFrame(out frame)
                && frame.SkeletonOk && frame.Model == "mediapipe_blazepose";
            IsTracking = received;
            if (!allowed)
            {
                _lastFrame = -1;
            }
            else if (received && frame.FrameId != _lastFrame)
            {
                _lastFrame = frame.FrameId;
                UpdateTargets(frame);
            }

            bool bodyTracked = received && _drive[(int)HumanBodyBones.Hips];
            _weight = Mathf.MoveTowards(_weight, bodyTracked ? 1f : 0f, Time.deltaTime / FadeSeconds);
            if (_weight <= 0f)
            {
                return;
            }
            Apply();
        }

        private void UpdateTargets(FbtFrame frame)
        {
            var points = new Dictionary<string, Vector3>(frame.Joints.Length);
            var pixels = new Dictionary<string, Vector2>(frame.Joints.Length);
            foreach (FbtJoint joint in frame.Joints)
            {
                if (joint.Tracked && !string.IsNullOrEmpty(joint.Role))
                {
                    points[joint.Role] = joint.Position;
                    pixels[joint.Role] = joint.Pixel;
                }
            }

            Array.Clear(_drive, 0, _drive.Length);
            _bodyYaw = Quaternion.identity;
            if (points.TryGetValue("left_shoulder", out Vector3 leftShoulder)
                && points.TryGetValue("right_shoulder", out Vector3 rightShoulder))
            {
                Vector3 lateral = leftShoulder - rightShoulder;
                lateral = new Vector3(-lateral.x, 0f, -lateral.z);
                if (lateral.sqrMagnitude > 0.0025f)
                {
                    Vector3 forward = Vector3.Cross(Vector3.up, lateral.normalized).normalized;
                    _bodyYaw = Quaternion.FromToRotation(Vector3.forward, forward);
                }
            }

            float bodyPixelHeight = 0f;
            bool hasBodyHead = pixels.TryGetValue("head", out Vector2 bodyHead);
            bool hasBodyLeftFoot = pixels.TryGetValue("left_foot", out Vector2 bodyLeftFoot);
            bool hasBodyRightFoot = pixels.TryGetValue("right_foot", out Vector2 bodyRightFoot);
            if (hasBodyHead && (hasBodyLeftFoot || hasBodyRightFoot))
            {
                float footY = hasBodyLeftFoot && hasBodyRightFoot
                    ? (bodyLeftFoot.y + bodyRightFoot.y) * 0.5f
                    : hasBodyLeftFoot ? bodyLeftFoot.y : bodyRightFoot.y;
                bodyPixelHeight = Mathf.Abs(footY - bodyHead.y);
            }

            foreach (Segment segment in Segments)
            {
                int bone = (int)segment.Bone;
                if (_bones[bone] == null || !points.TryGetValue(segment.Start, out Vector3 start)
                    || !points.TryGetValue(segment.End, out Vector3 end))
                {
                    continue;
                }

                Vector3 sourceDirection = end - start;
                Vector3 restDirection = _restDirections[bone];
                if (sourceDirection.sqrMagnitude < 1e-7f || restDirection.sqrMagnitude < 1e-7f)
                {
                    continue;
                }

                Vector3 targetDirection;
                if (bodyPixelHeight > 8f && pixels.TryGetValue(segment.Start, out Vector2 startPixel)
                    && pixels.TryGetValue(segment.End, out Vector2 endPixel))
                {
                    // Match the camera projection first, with MediaPipe world depth supplying the third axis.
                    float metresPerPixel = _settings.experimentalFbtUserHeight / bodyPixelHeight;
                    targetDirection = new Vector3(
                        -(endPixel.x - startPixel.x) * metresPerPixel,
                        -(endPixel.y - startPixel.y) * metresPerPixel,
                        -sourceDirection.z).normalized;
                }
                else
                {
                    // MediaPipe world Z is negative toward camera; Unity avatar forward is +Z.
                    targetDirection = new Vector3(-sourceDirection.x, sourceDirection.y, -sourceDirection.z).normalized;
                }

                Quaternion swing = Quaternion.FromToRotation(restDirection, targetDirection);
                Quaternion torsoYaw = IsTorsoBone(segment.Bone) ? _bodyYaw : Quaternion.identity;
                _targetRootRotations[bone] = torsoYaw * swing * _restRootRotations[bone];
                _drive[bone] = true;
            }

            _hasHipOffset = false;
            if (_settings.experimentalFbtCalibrated && _settings.experimentalFbtCalibrationBodyPixels > 8f
                && frame.InputHeight > 0 && pixels.TryGetValue("hips", out Vector2 hipPixel)
                && pixels.TryGetValue("head", out Vector2 headPixel))
            {
                bool hasLeftFoot = pixels.TryGetValue("left_foot", out Vector2 leftFoot);
                bool hasRightFoot = pixels.TryGetValue("right_foot", out Vector2 rightFoot);
                if (hasLeftFoot || hasRightFoot)
                {
                    float footY = hasLeftFoot && hasRightFoot ? (leftFoot.y + rightFoot.y) * 0.5f
                        : hasLeftFoot ? leftFoot.y : rightFoot.y;
                    float currentBodyPixels = Mathf.Abs(footY - headPixel.y);
                    float metresPerPixel = _settings.experimentalFbtUserHeight
                        / _settings.experimentalFbtCalibrationBodyPixels;
                    Vector2 pixelDelta = hipPixel - _settings.experimentalFbtNeutralHipPixel;
                    _targetHipOffset = new Vector3(-pixelDelta.x, -pixelDelta.y, 0f) * metresPerPixel;
                    _targetHipOffset = Vector3.ClampMagnitude(_targetHipOffset, _settings.experimentalFbtUserHeight * 0.5f);
                    _targetHipOffset.z = 0f;
                    _hasHipOffset = currentBodyPixels > 8f;
                }
            }
        }

        private void Apply()
        {
            foreach (int bone in _order)
            {
                Transform targetBone = _bones[bone];
                if (targetBone == null || !_drive[bone])
                {
                    continue;
                }

                Quaternion filtered = _filters[bone].Filter(_targetRootRotations[bone], Time.deltaTime,
                    FilterCutoff, FilterBeta);
                Quaternion targetWorld = _root.rotation * Quaternion.Slerp(
                    _restRootRotations[bone], filtered, _weight);
                _baseRotations[bone] = targetBone.localRotation;
                targetBone.localRotation = targetBone.parent != null
                    ? Quaternion.Inverse(targetBone.parent.rotation) * targetWorld
                    : targetWorld;
                _writtenRotations[bone] = targetBone.localRotation;
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            _baseHipsPosition = hips.localPosition;
            if (_hasHipOffset)
            {
                Vector3 hipOffset = _hipFilter.Filter(_targetHipOffset, Time.deltaTime, PixelFilterCutoff, 0.05f);
                Vector3 worldOffset = _root.TransformVector(hipOffset);
                hips.localPosition += hips.parent != null
                    ? hips.parent.InverseTransformVector(worldOffset) * _weight
                    : hipOffset * _weight;
                _writtenHipsPosition = hips.localPosition;
            }
            else
            {
                _writtenHipsPosition = _baseHipsPosition;
            }
            _applied = true;
        }

        private static int[] CreateOrder(Transform[] bones, Transform root)
        {
            var order = new List<int>();
            var depths = new int[bones.Length];
            for (int bone = 0; bone < bones.Length; bone++)
            {
                if (bones[bone] == null)
                {
                    continue;
                }
                order.Add(bone);
                for (Transform node = bones[bone]; node != null && node != root; node = node.parent)
                {
                    depths[bone]++;
                }
            }
            order.Sort((a, b) => depths[a] != depths[b] ? depths[a].CompareTo(depths[b]) : a.CompareTo(b));
            return order.ToArray();
        }

        private static bool IsTorsoBone(HumanBodyBones bone)
        {
            return bone == HumanBodyBones.Hips || bone == HumanBodyBones.Spine
                || bone == HumanBodyBones.Chest || bone == HumanBodyBones.UpperChest;
        }

        private readonly struct Segment
        {
            public readonly HumanBodyBones Bone;
            public readonly string Start;
            public readonly string End;
            public readonly HumanBodyBones Child;

            public Segment(HumanBodyBones bone, string start, string end, HumanBodyBones child)
            {
                Bone = bone;
                Start = start;
                End = end;
                Child = child;
            }
        }
    }
}
