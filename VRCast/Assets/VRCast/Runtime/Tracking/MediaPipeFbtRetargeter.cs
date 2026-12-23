using System;
using System.Collections.Generic;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// 全身ランドマーク（RTMW3D-X / MediaPipe）を Humanoid へ当てる。旧 VMC の回転パケットとは分けている。
    /// 各セグメントはアバタールート基準で解き、骨盤と肩の向きを胴体に分配する。腕と指は親の回転を引き継ぎ、手首は手のひらの面に合わせる。
    /// 平行移動は腰の画像位置と支持足の相対深度から求める。足が見えないときは設定に従い脚を直立させる。推論のあいだは到着時刻で回転と腰を補間する。
    /// </summary>
    [DefaultExecutionOrder(-87)]
    public sealed class MediaPipeFbtRetargeter : MonoBehaviour
    {
        private const float FilterCutoff = 3.5f;
        private const float FilterBeta = 0.04f;
        private const float FadeSeconds = 0.2f;

        private FbtUpperLimb _upperLimb;
        private static readonly Segment[] Segments = CreateSegments();

        private readonly FbtRotationSmoother[] _filters = new FbtRotationSmoother[HumanoidPoseFrame.BoneCount];
        private readonly FbtVectorSmoother _hipFilter = new FbtVectorSmoother();
        private FbtSidecarProcess _source;
        private AppSettings _settings;
        private Transform _root;
        private Transform[] _bones;
        private int[] _order;
        private Quaternion[] _restRootRotations;
        private Vector3[] _restDirections;
        private Quaternion[] _prevRotations;
        private Quaternion[] _currRotations;
        private Quaternion[] _displayRotations;
        private bool[] _prevDrive;
        private bool[] _currDrive;
        private bool[] _displayDrive;
        private Quaternion[] _baseRotations;
        private Quaternion[] _writtenRotations;
        private Vector3 _baseHipsPosition;
        private Vector3 _writtenHipsPosition;
        private Vector3 _prevHipOffset;
        private Vector3 _currHipOffset;
        private Vector3 _displayHipOffset;
        private bool _prevHasHip;
        private bool _currHasHip;
        private bool _displayHasHip;
        private bool _hasPrevSample;
        private bool _hasCurrSample;
        private float _prevArrival;
        private float _currArrival;
        private float _staleAfter = 1f;
        private MediaPipeFbtLocomotion.RootState _rootMotion;
        private FbtTorsoMotion.Across _bindAcross;
        private bool[] _wasWritten;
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
            _prevRotations = new Quaternion[count];
            _currRotations = new Quaternion[count];
            _displayRotations = new Quaternion[count];
            _prevDrive = new bool[count];
            _currDrive = new bool[count];
            _displayDrive = new bool[count];
            _baseRotations = new Quaternion[count];
            _writtenRotations = new Quaternion[count];
            _wasWritten = new bool[count];
            for (int i = 0; i < count; i++)
            {
                _filters[i] = new FbtRotationSmoother();
                _bones[i] = HumanoidRetarget.IsExcluded(i) ? null : animator.GetBoneTransform((HumanBodyBones)i);
                _restRootRotations[i] = _bones[i] != null
                    ? Quaternion.Inverse(_root.rotation) * _bones[i].rotation
                    : Quaternion.identity;
            }

            _upperLimb = new FbtUpperLimb(_root, _bones);
            _order = CreateOrder(_bones, _root);
            foreach (Segment segment in Segments)
            {
                int bone = (int)segment.Bone;
                Transform start = _bones[bone];
                if (start == null)
                {
                    continue;
                }

                // 指先は子ボーンが無いので、親からこのボーンへの向きを使う
                Transform end = segment.Child != HumanBodyBones.LastBone ? _bones[(int)segment.Child] : null;
                Vector3 direction = end != null ? end.position - start.position : Vector3.zero;
                if (direction.sqrMagnitude < 1e-8f)
                {
                    int parent = HumanoidRetarget.Parent[bone];
                    direction = parent >= 0 && _bones[parent] != null
                        ? start.position - _bones[parent].position
                        : start.forward;
                }

                _restDirections[bone] = _root.InverseTransformDirection(direction.normalized);
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            if (hips == null)
            {
                VRCastLog.Warning("Fbt", "MediaPipe retargeting requires a Humanoid avatar with Hips");
                _bones = null;
                return;
            }

            _bindAcross = FbtTorsoMotion.Bind(_root, _bones);
        }

        private void Update()
        {
            if (!_applied || _bones == null)
            {
                return;
            }

            foreach (int bone in _order)
            {
                if (!_wasWritten[bone]) continue;
                _wasWritten[bone] = false;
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
                && frame.SkeletonOk && FbtPacket.IsLandmarkModel(frame.Model);
            if (!allowed)
            {
                _lastFrame = -1;
                ClearSamples();
            }
            else if (received && frame.FrameId != _lastFrame)
            {
                if (_hasCurrSample && Time.unscaledTime - _currArrival > _staleAfter) ClearSamples();
                _lastFrame = frame.FrameId;
                PushSample(frame);
            }

            // TryGetFrame returns the last buffered frame even after the sidecar stops sending.
            IsTracking = received && _hasCurrSample && Time.unscaledTime - _currArrival <= _staleAfter;
            bool bodyTracked = IsTracking && _currDrive[(int)HumanBodyBones.Hips];
            _weight = Mathf.MoveTowards(_weight, bodyTracked ? 1f : 0f, Time.deltaTime / FadeSeconds);
            if (_weight <= 0f)
            {
                if (!bodyTracked)
                {
                    ClearSamples();
                }
                return;
            }

            BlendSamples();
            Apply();
        }

        private void PushSample(FbtFrame frame)
        {
            // 直前サンプルを 1 つ遅らせて残し、到着時刻で補間する
            if (_hasCurrSample)
            {
                // An early packet may interrupt the blend: start at what is on screen now, not its old endpoint.
                BlendSamples();
                CopySample(_displayRotations, _currDrive, _displayHipOffset, _currHasHip, _currArrival,
                    _prevRotations, _prevDrive, ref _prevHipOffset, ref _prevHasHip, ref _prevArrival);
                _hasPrevSample = true;
            }

            Array.Clear(_currDrive, 0, _currDrive.Length);
            SolvePose(frame, _currRotations, _currDrive, out _currHipOffset, out _currHasHip);
            // A slow CPU backend may legitimately take more than one second between samples.
            float samplePeriod = _hasCurrSample ? Time.unscaledTime - _currArrival : 0f;
            _staleAfter = Mathf.Clamp(3f * Mathf.Max(samplePeriod, frame.InferenceMilliseconds * 0.001f), 1f, 8f);
            _currArrival = Time.unscaledTime;
            _hasCurrSample = true;
        }

        private void ClearSamples()
        {
            _hasPrevSample = false;
            _hasCurrSample = false;
            _prevHasHip = false;
            _currHasHip = false;
            _rootMotion = default;
            _hipFilter.Reset();
            for (int i = 0; i < _filters.Length; i++)
            {
                _filters[i].Reset();
            }
        }

        private void BlendSamples()
        {
            if (!_hasCurrSample)
            {
                return;
            }

            float alpha = 1f;
            if (_hasPrevSample)
            {
                alpha = MediaPipeFbtLocomotion.InterpolationAlpha(Time.unscaledTime, _prevArrival, _currArrival);
            }

            for (int i = 0; i < _displayRotations.Length; i++)
            {
                bool prev = _hasPrevSample && _prevDrive[i];
                bool curr = _currDrive[i];
                _displayDrive[i] = curr || (prev && alpha < 1f);
                if (prev && curr)
                {
                    _displayRotations[i] = Quaternion.Slerp(_prevRotations[i], _currRotations[i], alpha);
                }
                else if (curr)
                {
                    _displayRotations[i] = _currRotations[i];
                }
                else if (prev)
                {
                    _displayRotations[i] = _prevRotations[i];
                }
            }

            if (_hasPrevSample && _prevHasHip && _currHasHip)
            {
                _displayHipOffset = Vector3.Lerp(_prevHipOffset, _currHipOffset, alpha);
                _displayHasHip = true;
            }
            else if (_currHasHip)
            {
                _displayHipOffset = _currHipOffset;
                _displayHasHip = true;
            }
            else if (_hasPrevSample && _prevHasHip && alpha < 1f)
            {
                _displayHipOffset = _prevHipOffset;
                _displayHasHip = true;
            }
            else
            {
                _displayHasHip = false;
            }
        }

        private void SolvePose(FbtFrame frame, Quaternion[] targetRotations, bool[] drive,
            out Vector3 hipOffset, out bool hasHipOffset)
        {
            hipOffset = Vector3.zero;
            hasHipOffset = false;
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

            bool hasBodyHead = pixels.TryGetValue("head", out Vector2 bodyHead);
            bool hasBodyHip = pixels.TryGetValue("hips", out Vector2 bodyHip);
            bool hasBodyLeftFoot = pixels.TryGetValue("left_foot", out Vector2 bodyLeftFoot);
            bool hasBodyRightFoot = pixels.TryGetValue("right_foot", out Vector2 bodyRightFoot);
            bool feetUsable = MediaPipeFbtLocomotion.FeetUsable(hasBodyHip, bodyHip, hasBodyHead, bodyHead,
                hasBodyLeftFoot, bodyLeftFoot, hasBodyRightFoot, bodyRightFoot, frame.InputHeight);
            float bodyPixelHeight = MediaPipeFbtLocomotion.EstimateBodyPixelHeight(
                hasBodyHead, bodyHead, hasBodyHip, bodyHip, hasBodyLeftFoot, bodyLeftFoot, hasBodyRightFoot,
                bodyRightFoot, frame.InputHeight);

            float mpp = bodyPixelHeight > 8f ? _settings.experimentalFbtUserHeight / bodyPixelHeight : 0f;
            var observedAcross = FbtTorsoMotion.Measure(points, pixels, mpp);
            bool standLegs = _settings.experimentalFbtStandWhenFeetHidden && !feetUsable;
            foreach (Segment segment in Segments)
            {
                int bone = (int)segment.Bone;
                if (_bones[bone] == null)
                {
                    continue;
                }

                // 足が見えないときは、脚だけ読込時の直立へ戻す
                if (standLegs && MediaPipeFbtLocomotion.IsLegBone(segment.Bone))
                {
                    targetRotations[bone] = _restRootRotations[bone];
                    drive[bone] = true;
                    continue;
                }

                Vector3 restDirection = _restDirections[bone];
                if (restDirection.sqrMagnitude < 1e-7f
                    || !FbtAxes.TryLandmarkOffset(segment.Start, segment.End, points, pixels, mpp, out Vector3 offset))
                    continue;

                Vector3 targetDirection = offset.normalized;
                if (_upperLimb.TrySolve(segment.Bone, restDirection, targetDirection, Quaternion.identity,
                    targetRotations, drive, _restRootRotations, points, pixels, mpp, out Quaternion arm))
                {
                    targetRotations[bone] = arm;
                    drive[bone] = true;
                    continue;
                }
                Quaternion swing = Quaternion.FromToRotation(restDirection, targetDirection);
                if (FbtTorsoMotion.TrySolve(segment.Bone, _bindAcross, observedAcross, restDirection,
                    targetDirection, out Quaternion torso)) swing = torso;
                targetRotations[bone] = swing * _restRootRotations[bone];
                drive[bone] = true;
            }

            hasHipOffset = MediaPipeFbtLocomotion.TryOffset(ref _rootMotion, points, pixels, frame.InputHeight,
                bodyPixelHeight, _settings.experimentalFbtUserHeight, out hipOffset);
        }

        private void Apply()
        {
            foreach (int bone in _order)
            {
                Transform targetBone = _bones[bone];
                if (targetBone == null || !_displayDrive[bone])
                {
                    continue;
                }

                Quaternion filtered = _filters[bone].Filter(_displayRotations[bone], Time.deltaTime,
                    FilterCutoff, FilterBeta);
                Quaternion targetWorld = _root.rotation * Quaternion.Slerp(
                    _restRootRotations[bone], filtered, _weight);
                _baseRotations[bone] = targetBone.localRotation;
                targetBone.localRotation = targetBone.parent != null
                    ? Quaternion.Inverse(targetBone.parent.rotation) * targetWorld
                    : targetWorld;
                _writtenRotations[bone] = targetBone.localRotation;
                _wasWritten[bone] = true;
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            _baseHipsPosition = hips.localPosition;
            if (_displayHasHip)
            {
                Vector3 smoothed = _hipFilter.Filter(_displayHipOffset, Time.deltaTime, FilterCutoff, FilterBeta);
                Vector3 worldOffset = _root.TransformVector(smoothed);
                hips.localPosition += hips.parent != null
                    ? hips.parent.InverseTransformVector(worldOffset) * _weight
                    : smoothed * _weight;
                _writtenHipsPosition = hips.localPosition;
            }
            else
            {
                _writtenHipsPosition = _baseHipsPosition;
            }
            _applied = true;
        }

        private static void CopySample(Quaternion[] srcRot, bool[] srcDrive, Vector3 srcHip, bool srcHasHip,
            float srcArrival, Quaternion[] dstRot, bool[] dstDrive, ref Vector3 dstHip, ref bool dstHasHip,
            ref float dstArrival)
        {
            Array.Copy(srcRot, dstRot, srcRot.Length);
            Array.Copy(srcDrive, dstDrive, srcDrive.Length);
            dstHip = srcHip;
            dstHasHip = srcHasHip;
            dstArrival = srcArrival;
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

        /// <summary>体・手・指のセグメント。手は手首から中指の付け根、指先は子ボーン無し。</summary>
        private static Segment[] CreateSegments()
        {
            var segments = new List<Segment>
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
                new Segment(HumanBodyBones.LeftHand, "left_lower_arm", "left_middle_proximal", HumanBodyBones.LeftMiddleProximal),
                new Segment(HumanBodyBones.RightHand, "right_lower_arm", "right_middle_proximal", HumanBodyBones.RightMiddleProximal),
                new Segment(HumanBodyBones.LeftUpperLeg, "left_upper_leg", "left_lower_leg", HumanBodyBones.LeftLowerLeg),
                new Segment(HumanBodyBones.RightUpperLeg, "right_upper_leg", "right_lower_leg", HumanBodyBones.RightLowerLeg),
                new Segment(HumanBodyBones.LeftLowerLeg, "left_lower_leg", "left_foot", HumanBodyBones.LeftFoot),
                new Segment(HumanBodyBones.RightLowerLeg, "right_lower_leg", "right_foot", HumanBodyBones.RightFoot),
                new Segment(HumanBodyBones.LeftFoot, "left_foot", "left_toes", HumanBodyBones.LeftToes),
                new Segment(HumanBodyBones.RightFoot, "right_foot", "right_toes", HumanBodyBones.RightToes),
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
                segments.Add(new Segment((HumanBodyBones)bone, prefix + "_proximal", prefix + "_intermediate",
                    (HumanBodyBones)(bone + 1)));
                segments.Add(new Segment((HumanBodyBones)(bone + 1), prefix + "_intermediate", prefix + "_distal",
                    (HumanBodyBones)(bone + 2)));
                segments.Add(new Segment((HumanBodyBones)(bone + 2), prefix + "_distal", prefix + "_tip",
                    HumanBodyBones.LastBone));
                bone += 3;
            }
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
