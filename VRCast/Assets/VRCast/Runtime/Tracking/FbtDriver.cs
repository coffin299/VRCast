using System;
using System.Collections.Generic;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// 全身トラッキングの姿勢で Humanoid のボーンを動かす。
    /// 回転データは T ポーズへ適用し、MediaPipe の位置データは骨格間の向きから回転を再構成する。
    /// VMC の全身トラッキングとは同時に書かない（呼び出し側がそちらを止める）。
    /// </summary>
    [DefaultExecutionOrder(-88)]
    public sealed class FbtDriver : MonoBehaviour
    {
        private const float FadeSeconds = 0.3f;
        private const float LostSeconds = 0.5f;
        private const float MinCutoff = 1.2f;
        private const float Beta = 0.4f;
        private const float LandmarkMinCutoff = 0.65f;
        private const float LandmarkBeta = 0.12f;

        private static readonly Dictionary<string, HumanBodyBones> Roles = CreateRoles();
        private static readonly (HumanBodyBones Bone, string Start, string End, HumanBodyBones Child)[] LandmarkSegments =
        {
            (HumanBodyBones.Hips, "hips", "spine", HumanBodyBones.Spine),
            (HumanBodyBones.Spine, "spine", "chest", HumanBodyBones.Chest),
            (HumanBodyBones.Chest, "chest", "upper_chest", HumanBodyBones.UpperChest),
            (HumanBodyBones.UpperChest, "upper_chest", "neck", HumanBodyBones.Neck),
            (HumanBodyBones.Neck, "neck", "head", HumanBodyBones.Head),
            (HumanBodyBones.LeftShoulder, "upper_chest", "left_shoulder", HumanBodyBones.LeftUpperArm),
            (HumanBodyBones.RightShoulder, "upper_chest", "right_shoulder", HumanBodyBones.RightUpperArm),
            (HumanBodyBones.LeftUpperArm, "left_shoulder", "left_upper_arm", HumanBodyBones.LeftLowerArm),
            (HumanBodyBones.RightUpperArm, "right_shoulder", "right_upper_arm", HumanBodyBones.RightLowerArm),
            (HumanBodyBones.LeftLowerArm, "left_upper_arm", "left_lower_arm", HumanBodyBones.LeftHand),
            (HumanBodyBones.RightLowerArm, "right_upper_arm", "right_lower_arm", HumanBodyBones.RightHand),
            (HumanBodyBones.LeftHand, "left_lower_arm", "left_middle_proximal", HumanBodyBones.LeftMiddleProximal),
            (HumanBodyBones.RightHand, "right_lower_arm", "right_middle_proximal", HumanBodyBones.RightMiddleProximal),
            (HumanBodyBones.LeftUpperLeg, "left_upper_leg", "left_lower_leg", HumanBodyBones.LeftLowerLeg),
            (HumanBodyBones.RightUpperLeg, "right_upper_leg", "right_lower_leg", HumanBodyBones.RightLowerLeg),
            (HumanBodyBones.LeftLowerLeg, "left_lower_leg", "left_foot", HumanBodyBones.LeftFoot),
            (HumanBodyBones.RightLowerLeg, "right_lower_leg", "right_foot", HumanBodyBones.RightFoot),
            (HumanBodyBones.LeftFoot, "left_foot", "left_toes", HumanBodyBones.LeftToes),
            (HumanBodyBones.RightFoot, "right_foot", "right_toes", HumanBodyBones.RightToes),
            (HumanBodyBones.LeftThumbProximal, "left_thumb_proximal", "left_thumb_intermediate", HumanBodyBones.LeftThumbIntermediate),
            (HumanBodyBones.LeftThumbIntermediate, "left_thumb_intermediate", "left_thumb_distal", HumanBodyBones.LeftThumbDistal),
            (HumanBodyBones.LeftThumbDistal, "left_thumb_distal", "left_thumb_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.LeftIndexProximal, "left_index_proximal", "left_index_intermediate", HumanBodyBones.LeftIndexIntermediate),
            (HumanBodyBones.LeftIndexIntermediate, "left_index_intermediate", "left_index_distal", HumanBodyBones.LeftIndexDistal),
            (HumanBodyBones.LeftIndexDistal, "left_index_distal", "left_index_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.LeftMiddleProximal, "left_middle_proximal", "left_middle_intermediate", HumanBodyBones.LeftMiddleIntermediate),
            (HumanBodyBones.LeftMiddleIntermediate, "left_middle_intermediate", "left_middle_distal", HumanBodyBones.LeftMiddleDistal),
            (HumanBodyBones.LeftMiddleDistal, "left_middle_distal", "left_middle_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.LeftRingProximal, "left_ring_proximal", "left_ring_intermediate", HumanBodyBones.LeftRingIntermediate),
            (HumanBodyBones.LeftRingIntermediate, "left_ring_intermediate", "left_ring_distal", HumanBodyBones.LeftRingDistal),
            (HumanBodyBones.LeftRingDistal, "left_ring_distal", "left_ring_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.LeftLittleProximal, "left_little_proximal", "left_little_intermediate", HumanBodyBones.LeftLittleIntermediate),
            (HumanBodyBones.LeftLittleIntermediate, "left_little_intermediate", "left_little_distal", HumanBodyBones.LeftLittleDistal),
            (HumanBodyBones.LeftLittleDistal, "left_little_distal", "left_little_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.RightThumbProximal, "right_thumb_proximal", "right_thumb_intermediate", HumanBodyBones.RightThumbIntermediate),
            (HumanBodyBones.RightThumbIntermediate, "right_thumb_intermediate", "right_thumb_distal", HumanBodyBones.RightThumbDistal),
            (HumanBodyBones.RightThumbDistal, "right_thumb_distal", "right_thumb_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.RightIndexProximal, "right_index_proximal", "right_index_intermediate", HumanBodyBones.RightIndexIntermediate),
            (HumanBodyBones.RightIndexIntermediate, "right_index_intermediate", "right_index_distal", HumanBodyBones.RightIndexDistal),
            (HumanBodyBones.RightIndexDistal, "right_index_distal", "right_index_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.RightMiddleProximal, "right_middle_proximal", "right_middle_intermediate", HumanBodyBones.RightMiddleIntermediate),
            (HumanBodyBones.RightMiddleIntermediate, "right_middle_intermediate", "right_middle_distal", HumanBodyBones.RightMiddleDistal),
            (HumanBodyBones.RightMiddleDistal, "right_middle_distal", "right_middle_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.RightRingProximal, "right_ring_proximal", "right_ring_intermediate", HumanBodyBones.RightRingIntermediate),
            (HumanBodyBones.RightRingIntermediate, "right_ring_intermediate", "right_ring_distal", HumanBodyBones.RightRingDistal),
            (HumanBodyBones.RightRingDistal, "right_ring_distal", "right_ring_tip", HumanBodyBones.LastBone),
            (HumanBodyBones.RightLittleProximal, "right_little_proximal", "right_little_intermediate", HumanBodyBones.RightLittleIntermediate),
            (HumanBodyBones.RightLittleIntermediate, "right_little_intermediate", "right_little_distal", HumanBodyBones.RightLittleDistal),
            (HumanBodyBones.RightLittleDistal, "right_little_distal", "right_little_tip", HumanBodyBones.LastBone),
        };

        private FbtSidecarProcess _source;
        private AppSettings _settings;
        private Transform[] _bones;
        private Quaternion[] _tPose;
        private int[] _order;
        private Quaternion[] _target;
        private bool[] _drive;
        private bool[] _seen;
        private float[] _lostAt;
        private Vector3 _hipDelta;
        private readonly FbtRotationSmoother[] _rotationFilters = new FbtRotationSmoother[HumanoidPoseFrame.BoneCount];
        private Quaternion[] _base;
        private Quaternion[] _written;
        private Vector3[] _restDirections;
        private Vector3 _restLateralDirection;
        private Vector3 _hipsBase;
        private Vector3 _hipsWritten;
        private bool _applied;
        private float _weight;
        private int _lastFrame = -1;
        private long _lastLandmarkTimestampNs;
        private bool _landmarkFrame;
        private readonly FbtVectorSmoother _hipFilter = new FbtVectorSmoother();

        /// <summary>
        /// 役割名を Humanoid のボーンにする。一致しなければ false。
        /// </summary>
        public static bool TryBone(string role, out HumanBodyBones bone)
        {
            bone = HumanBodyBones.Hips;
            return !string.IsNullOrEmpty(role) && Roles.TryGetValue(role, out bone);
        }

        /// <summary>
        /// true の間は待機の姿勢へ戻す（離席・配信外）。
        /// </summary>
        public bool Suspended { get; set; }

        /// <summary>
        /// いま全身の姿勢を書けていれば true。
        /// </summary>
        public bool IsTracking { get; private set; }

        public void Initialize(Animator animator, FbtSidecarProcess source, AppSettings settings)
        {
            _source = source;
            _settings = settings;
            if (animator == null || !animator.isHuman || animator.avatar == null)
            {
                return;
            }

            var bones = new Transform[HumanoidPoseFrame.BoneCount];
            for (int bone = 0; bone < bones.Length; bone++)
            {
                // 目と顎は顔のトラッキングに残す
                bones[bone] = HumanoidRetarget.IsExcluded(bone) ? null : animator.GetBoneTransform((HumanBodyBones)bone);
            }

            var tPose = new Quaternion[bones.Length];
            if (bones[(int)HumanBodyBones.Hips] == null || !TryGetTPose(animator, bones, tPose))
            {
                VRCastLog.Warning("Fbt", "Experimental full-body tracking needs a Humanoid avatar with a T-pose");
                return;
            }

            _bones = bones;
            _tPose = tPose;
            _order = CreateOrder(bones, transform);
            _target = new Quaternion[bones.Length];
            _drive = new bool[bones.Length];
            _seen = new bool[bones.Length];
            _lostAt = new float[bones.Length];
            _base = new Quaternion[bones.Length];
            _written = new Quaternion[bones.Length];
            _restDirections = new Vector3[bones.Length];
            for (int bone = 0; bone < bones.Length; bone++)
            {
                _rotationFilters[bone] = new FbtRotationSmoother();
            }

            foreach (var segment in LandmarkSegments)
            {
                int bone = (int)segment.Bone;
                Transform start = _bones[bone];
                Transform end = segment.Child != HumanBodyBones.LastBone ? _bones[(int)segment.Child] : null;
                if (start == null)
                {
                    continue;
                }

                Vector3 direction = end != null ? end.position - start.position : Vector3.zero;
                if (direction.sqrMagnitude < 1e-8f)
                {
                    int parent = HumanoidRetarget.Parent[bone];
                    direction = parent >= 0 && _bones[parent] != null
                        ? start.position - _bones[parent].position
                        : start.forward;
                }

                _restDirections[bone] = transform.InverseTransformDirection(direction.normalized);
            }

            Transform leftLeg = _bones[(int)HumanBodyBones.LeftUpperLeg];
            Transform rightLeg = _bones[(int)HumanBodyBones.RightUpperLeg];
            if (leftLeg != null && rightLeg != null)
            {
                _restLateralDirection = transform.InverseTransformDirection((rightLeg.position - leftLeg.position).normalized);
            }
        }

        private void Update()
        {
            // 前フレームに書いた回転を、他が書き換えていなければ戻す
            if (!_applied || _bones == null)
            {
                return;
            }

            foreach (int bone in _order)
            {
                if (_bones[bone].localRotation == _written[bone])
                {
                    _bones[bone].localRotation = _base[bone];
                }
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            if (hips.localPosition == _hipsWritten)
            {
                hips.localPosition = _hipsBase;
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
            bool received = allowed && _source != null && _source.TryGetFrame(out frame) && frame.SkeletonOk;
            IsTracking = received;
            if (!allowed)
            {
                _lastFrame = -1;
            }

            if (received && frame.FrameId != _lastFrame)
            {
                _lastFrame = frame.FrameId;
                UpdateTargets(frame);
            }

            bool hipsTracked = received && _drive[(int)HumanBodyBones.Hips];
            _weight = Mathf.MoveTowards(_weight, hipsTracked ? 1f : 0f, Time.deltaTime / FadeSeconds);
            if (_weight <= 0f)
            {
                return;
            }

            Apply();
        }

        private void UpdateTargets(FbtFrame frame)
        {
            _landmarkFrame = FbtPacket.IsLandmarkModel(frame.Model);
            if (_landmarkFrame)
            {
                UpdateLandmarkTargets(frame);
                return;
            }

            float now = Time.unscaledTime;
            for (int bone = 0; bone < _drive.Length; bone++)
            {
                _drive[bone] = false;
            }

            Vector3 hip = Vector3.zero;
            bool hasHip = false;
            foreach (FbtJoint joint in frame.Joints)
            {
                if (!Roles.TryGetValue(joint.Role, out HumanBodyBones id))
                {
                    continue;
                }

                int bone = (int)id;
                if (_bones[bone] == null)
                {
                    continue;
                }

                // 短い欠損は前の回転を保ち、それ以上ロストしたらその関節だけ止める
                if (!joint.Tracked)
                {
                    if (_lostAt[bone] <= 0f)
                    {
                        _lostAt[bone] = now;
                    }

                    _drive[bone] = _seen[bone] && now - _lostAt[bone] < LostSeconds;
                    continue;
                }

                _lostAt[bone] = 0f;
                _seen[bone] = true;
                _drive[bone] = true;
                _target[bone] = id == HumanBodyBones.Hips
                    ? KeepRootUpright(joint.Rotation)
                    : joint.Rotation;
                if (id == HumanBodyBones.Hips)
                {
                    hip = joint.Position;
                    hasHip = true;
                }
            }

            if (hasHip && _settings.experimentalFbtCalibrated)
            {
                Vector3 delta = hip - _settings.experimentalFbtNeutralHip;
                delta = Quaternion.Euler(0f, -_settings.experimentalFbtYaw, 0f) * delta;
                _hipDelta = _hipFilter.Filter(delta * Mathf.Max(0.25f, _settings.experimentalFbtScale),
                    Time.deltaTime, MinCutoff, Beta);
            }
        }

        private void UpdateLandmarkTargets(FbtFrame frame)
        {
            float sampleDt = Time.deltaTime;
            if (_lastLandmarkTimestampNs > 0 && frame.TimestampNs > _lastLandmarkTimestampNs)
            {
                sampleDt = Mathf.Clamp((frame.TimestampNs - _lastLandmarkTimestampNs) / 1_000_000_000f, 1f / 120f, 0.5f);
            }

            _lastLandmarkTimestampNs = frame.TimestampNs;
            for (int bone = 0; bone < _drive.Length; bone++)
            {
                _drive[bone] = false;
            }

            bool mirror = _settings.BodyMirror;
            var points = new Dictionary<string, Vector3>(frame.Joints.Length);
            foreach (FbtJoint joint in frame.Joints)
            {
                if (!joint.Tracked || string.IsNullOrEmpty(joint.Role))
                {
                    continue;
                }

                string role = mirror ? SwapSide(joint.Role) : joint.Role;
                Vector3 point = joint.Position;
                if (!mirror)
                {
                    point.x = -point.x;
                }

                points[role] = point;
            }

            if (_settings.experimentalFbtCalibrated && points.TryGetValue("hips", out Vector3 hip))
            {
                Vector3 neutralHip = _settings.experimentalFbtNeutralHip;
                if (!mirror)
                {
                    neutralHip.x = -neutralHip.x;
                }

                Vector3 delta = hip - neutralHip;
                delta = Quaternion.Euler(0f, -_settings.experimentalFbtYaw, 0f) * delta;
                _hipDelta = _hipFilter.Filter(delta * Mathf.Max(0.25f, _settings.experimentalFbtScale),
                    sampleDt, LandmarkMinCutoff, LandmarkBeta);
            }

            var desiredWorld = new Quaternion[_bones.Length];
            for (int bone = 0; bone < desiredWorld.Length; bone++)
            {
                desiredWorld[bone] = Quaternion.identity;
            }

            foreach (var segment in LandmarkSegments)
            {
                int bone = (int)segment.Bone;
                if (_bones[bone] == null || !points.TryGetValue(segment.Start, out Vector3 start)
                    || !points.TryGetValue(segment.End, out Vector3 end))
                {
                    continue;
                }

                Vector3 direction = end - start;
                if (direction.sqrMagnitude < 1e-8f || _restDirections[bone].sqrMagnitude < 1e-8f)
                {
                    continue;
                }

                desiredWorld[bone] = IsLegBone(segment.Bone)
                    && points.TryGetValue("left_upper_leg", out Vector3 leftHip)
                    && points.TryGetValue("right_upper_leg", out Vector3 rightHip)
                    ? AlignDirectionAndPole(_restDirections[bone], direction.normalized,
                        _restLateralDirection, rightHip - leftHip)
                    : Quaternion.FromToRotation(_restDirections[bone], direction.normalized);
                _drive[bone] = true;
                _seen[bone] = true;
                _lostAt[bone] = 0f;
            }

            foreach (int bone in _order)
            {
                int parent = HumanoidRetarget.Parent[bone];
                Quaternion parentDelta = parent >= 0 ? desiredWorld[parent] : Quaternion.identity;
                if (_drive[bone])
                {
                    _target[bone] = Quaternion.Inverse(parentDelta) * desiredWorld[bone];
                }
                else if (parent >= 0)
                {
                    desiredWorld[bone] = parentDelta;
                }
            }
        }

        private static string SwapSide(string role)
        {
            if (role.StartsWith("left_", StringComparison.Ordinal))
            {
                return "right_" + role.Substring(5);
            }

            return role.StartsWith("right_", StringComparison.Ordinal)
                ? "left_" + role.Substring(6)
                : role;
        }

        private static bool IsLegBone(HumanBodyBones bone)
        {
            return bone == HumanBodyBones.LeftUpperLeg || bone == HumanBodyBones.RightUpperLeg
                || bone == HumanBodyBones.LeftLowerLeg || bone == HumanBodyBones.RightLowerLeg
                || bone == HumanBodyBones.LeftFoot || bone == HumanBodyBones.RightFoot
                || bone == HumanBodyBones.LeftToes || bone == HumanBodyBones.RightToes;
        }

        private static Quaternion AlignDirectionAndPole(
            Vector3 restDirection, Vector3 trackedDirection, Vector3 restPole, Vector3 trackedPole)
        {
            Quaternion swing = Quaternion.FromToRotation(restDirection, trackedDirection);
            Vector3 restPlane = Vector3.ProjectOnPlane(restPole, restDirection);
            Vector3 trackedPlane = Vector3.ProjectOnPlane(trackedPole, trackedDirection);
            if (restPlane.sqrMagnitude < 1e-6f || trackedPlane.sqrMagnitude < 1e-6f)
            {
                return swing;
            }

            Vector3 rotatedRestPole = Vector3.ProjectOnPlane(swing * restPlane, trackedDirection).normalized;
            trackedPlane.Normalize();
            float twist = Vector3.SignedAngle(rotatedRestPole, trackedPlane, trackedDirection);
            return Quaternion.AngleAxis(twist, trackedDirection) * swing;
        }

        private static Quaternion KeepRootUpright(Quaternion rotation)
        {
            Vector3 up = rotation * Vector3.up;
            if (up.y >= 0f)
            {
                return rotation;
            }

            // 旧モデルのカメラ根回転が上下反転した場合だけ補正し、ヨーは維持する。
            return Quaternion.FromToRotation(up, Vector3.up) * rotation;
        }

        private void Apply()
        {
            var world = new Quaternion[_bones.Length];
            foreach (int bone in _order)
            {
                int parent = HumanoidRetarget.Parent[bone];
                Quaternion parentWorld = Quaternion.Euler(0f, _settings.avatarYaw, 0f);
                // 途中のボーンが無いアバターでは、ある祖先の回転を親にする
                while (parent >= 0)
                {
                    if (_bones[parent] != null)
                    {
                        parentWorld = world[parent];
                        break;
                    }

                    parent = HumanoidRetarget.Parent[parent];
                }

                Quaternion local = Quaternion.identity;
                if (_drive[bone])
                {
                    Quaternion tracked = _rotationFilters[bone].Filter(_target[bone], Time.deltaTime,
                        _landmarkFrame ? LandmarkMinCutoff : MinCutoff,
                        _landmarkFrame ? LandmarkBeta : Beta);
                    local = Quaternion.Slerp(Quaternion.identity, tracked, _weight);
                }

                world[bone] = parentWorld * local;
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            _hipsBase = hips.localPosition;
            foreach (int bone in _order)
            {
                if (!_drive[bone] || _bones[bone] == null)
                {
                    continue;
                }

                _base[bone] = _bones[bone].localRotation;
                // T ポーズの向きに、受信した局所回転（親から合成済み）を掛ける
                Quaternion parentWorld = Quaternion.Inverse(transform.rotation) * _bones[bone].parent.rotation;
                _bones[bone].localRotation = Quaternion.Inverse(parentWorld) * (world[bone] * _tPose[bone]);
                _written[bone] = _bones[bone].localRotation;
            }

            if (_settings.experimentalFbtCalibrated && _drive[(int)HumanBodyBones.Hips])
            {
                hips.localPosition = _hipsBase + transform.InverseTransformVector(_hipDelta) * _weight;
                _hipsWritten = hips.localPosition;
            }

            _applied = true;
        }

        /// <summary>
        /// 今の姿勢を、身長と正面の基準として設定へ書く。フレームが無ければ false。
        /// </summary>
        public bool CaptureCalibration()
        {
            bool calibrated = _source != null && _source.CaptureCalibration();
            if (calibrated)
            {
                _hipFilter.Reset();
            }

            return calibrated;
        }

        private static Dictionary<string, HumanBodyBones> CreateRoles()
        {
            var roles = new Dictionary<string, HumanBodyBones>
            {
                { "hips", HumanBodyBones.Hips },
                { "spine", HumanBodyBones.Spine },
                { "chest", HumanBodyBones.Chest },
                { "upper_chest", HumanBodyBones.UpperChest },
                { "neck", HumanBodyBones.Neck },
                { "head", HumanBodyBones.Head },
                { "left_shoulder", HumanBodyBones.LeftShoulder },
                { "right_shoulder", HumanBodyBones.RightShoulder },
                { "left_upper_arm", HumanBodyBones.LeftUpperArm },
                { "right_upper_arm", HumanBodyBones.RightUpperArm },
                { "left_lower_arm", HumanBodyBones.LeftLowerArm },
                { "right_lower_arm", HumanBodyBones.RightLowerArm },
                { "left_hand", HumanBodyBones.LeftHand },
                { "right_hand", HumanBodyBones.RightHand },
                { "left_upper_leg", HumanBodyBones.LeftUpperLeg },
                { "right_upper_leg", HumanBodyBones.RightUpperLeg },
                { "left_lower_leg", HumanBodyBones.LeftLowerLeg },
                { "right_lower_leg", HumanBodyBones.RightLowerLeg },
                { "left_foot", HumanBodyBones.LeftFoot },
                { "right_foot", HumanBodyBones.RightFoot },
            };
            AddFingers(roles, "left", HumanBodyBones.LeftThumbProximal);
            AddFingers(roles, "right", HumanBodyBones.RightThumbProximal);
            roles["left_toes"] = HumanBodyBones.LeftToes;
            roles["right_toes"] = HumanBodyBones.RightToes;
            return roles;
        }

        private static void AddFingers(Dictionary<string, HumanBodyBones> roles, string side, HumanBodyBones start)
        {
            string[] fingers = { "thumb", "index", "middle", "ring", "little" };
            string[] parts = { "proximal", "intermediate", "distal" };
            int bone = (int)start;
            for (int finger = 0; finger < fingers.Length; finger++)
            {
                for (int part = 0; part < parts.Length; part++)
                {
                    roles[$"{side}_{fingers[finger]}_{parts[part]}"] = (HumanBodyBones)bone;
                    bone++;
                }
            }
        }

        private static bool TryGetTPose(Animator animator, Transform[] bones, Quaternion[] result)
        {
            SkeletonBone[] skeleton = animator.avatar.humanDescription.skeleton;
            if (skeleton == null || skeleton.Length == 0)
            {
                return false;
            }

            var rest = new Dictionary<string, Quaternion>(skeleton.Length);
            foreach (SkeletonBone bone in skeleton)
            {
                rest[bone.name] = bone.rotation;
            }

            Transform root = animator.transform;
            for (int bone = 0; bone < bones.Length; bone++)
            {
                Quaternion rotation = Quaternion.identity;
                for (Transform node = bones[bone]; node != null && node != root; node = node.parent)
                {
                    rotation = (rest.TryGetValue(node.name, out Quaternion local) ? local : node.localRotation) * rotation;
                }

                result[bone] = rotation;
            }

            return true;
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
    }
}
