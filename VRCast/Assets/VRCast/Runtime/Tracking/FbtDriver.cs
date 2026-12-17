using System.Collections.Generic;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// GEM-X の姿勢で Humanoid のボーンを動かす。
    /// 受信した局所回転を、アバターの T ポーズへ掛けて書く。指は役割名が付いた関節だけ。
    /// VMC の全身や MediaPipe の腕・脚とは同時に書かない（呼び出し側がそちらを止める）。
    /// </summary>
    [DefaultExecutionOrder(-88)]
    public sealed class FbtDriver : MonoBehaviour
    {
        private const float FadeSeconds = 0.3f;
        private const float LostSeconds = 0.5f;
        private const float MinCutoff = 1.2f;
        private const float Beta = 0.4f;

        private static readonly Dictionary<string, HumanBodyBones> Roles = CreateRoles();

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
        private Vector3 _hipsBase;
        private Vector3 _hipsWritten;
        private bool _applied;
        private float _weight;
        private int _lastFrame = -1;
        private readonly FbtVectorSmoother _hipFilter = new FbtVectorSmoother();
        private readonly FbtOscSender _osc = new FbtOscSender();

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
            for (int bone = 0; bone < bones.Length; bone++)
            {
                _rotationFilters[bone] = new FbtRotationSmoother();
            }
        }

        private void OnDestroy()
        {
            _osc.Dispose();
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
            if (_settings.experimentalFbtOscEnabled && hipsTracked)
            {
                _osc.Ensure(_settings.experimentalFbtOscHost, _settings.experimentalFbtOscPort);
                _osc.SendBody(_bones);
                if (_source.ConsumeHeadAlignment())
                {
                    _osc.SendHeadAlignment(_bones[(int)HumanBodyBones.Head]);
                }
            }
        }

        private void UpdateTargets(FbtFrame frame)
        {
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
                _target[bone] = joint.Rotation;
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

                Quaternion local = _drive[bone]
                    ? _rotationFilters[bone].Filter(_target[bone], Time.deltaTime, MinCutoff, Beta)
                    : Quaternion.identity;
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
            if (_source == null || !_source.TryGetFrame(out FbtFrame frame) || !frame.SkeletonOk)
            {
                return false;
            }

            Vector3 hip = Vector3.zero;
            Vector3 head = Vector3.zero;
            bool hasHip = false;
            bool hasHead = false;
            foreach (FbtJoint joint in frame.Joints)
            {
                if (joint.Role == "hips" && joint.Tracked)
                {
                    hip = joint.Position;
                    hasHip = true;
                }

                if (joint.Role == "head" && joint.Tracked)
                {
                    head = joint.Position;
                    hasHead = true;
                }
            }

            if (!hasHip)
            {
                return false;
            }

            _settings.experimentalFbtNeutralHip = hip;
            _settings.experimentalFbtYaw = Mathf.Atan2(hip.x, hip.z) * Mathf.Rad2Deg;
            float body = hasHead ? Mathf.Abs(head.y - hip.y) : 0f;
            _settings.experimentalFbtScale = body > 0.2f ? _settings.experimentalFbtUserHeight / (body * 1.15f) : 1f;
            _settings.experimentalFbtCalibrated = true;
            _source.RequestHeadAlignment();
            _hipFilter.Reset();
            return true;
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
