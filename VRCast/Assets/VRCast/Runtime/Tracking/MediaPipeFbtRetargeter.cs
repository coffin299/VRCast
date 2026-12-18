using System;
using System.Collections.Generic;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// 全身ランドマーク（RTMW3D-X / MediaPipe）を Humanoid へ当てる。旧 VMC の回転パケットとは分けている。
    /// 各セグメントはアバタールート基準の向きから解き、肩のヨーは胴体へ伝える。手と指も同じ向きで解く。
    /// 平行移動は支持足接地。足が見えないときは設定に従い脚を直立させる。推論のあいだは到着時刻で回転と腰を補間する。
    /// </summary>
    [DefaultExecutionOrder(-87)]
    public sealed class MediaPipeFbtRetargeter : MonoBehaviour
    {
        private const float FilterCutoff = 3.5f;
        private const float FilterBeta = 0.04f;
        private const float FadeSeconds = 0.2f;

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
        private Vector3 _restHipsRoot;
        private Vector3 _restLeftFootRoot;
        private Vector3 _restRightFootRoot;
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
        private MediaPipeFbtLocomotion.PlantState _plant;
        private Vector2 _hipPixelAnchor;
        private float _hipZAnchor;
        private bool _hasHipPixelAnchor;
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
            _prevRotations = new Quaternion[count];
            _currRotations = new Quaternion[count];
            _displayRotations = new Quaternion[count];
            _prevDrive = new bool[count];
            _currDrive = new bool[count];
            _displayDrive = new bool[count];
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

            // 読込時の腰・足（アバタールート基準）を接地点の基準にする
            _restHipsRoot = _root.InverseTransformPoint(hips.position);
            Transform leftFoot = _bones[(int)HumanBodyBones.LeftFoot];
            Transform rightFoot = _bones[(int)HumanBodyBones.RightFoot];
            _restLeftFootRoot = leftFoot != null ? _root.InverseTransformPoint(leftFoot.position) : _restHipsRoot;
            _restRightFootRoot = rightFoot != null ? _root.InverseTransformPoint(rightFoot.position) : _restHipsRoot;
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
                && frame.SkeletonOk && FbtPacket.IsLandmarkModel(frame.Model);
            IsTracking = received;
            if (!allowed)
            {
                _lastFrame = -1;
                ClearSamples();
            }
            else if (received && frame.FrameId != _lastFrame)
            {
                _lastFrame = frame.FrameId;
                PushSample(frame);
            }

            bool bodyTracked = received && _hasCurrSample && _currDrive[(int)HumanBodyBones.Hips];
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
                CopySample(_currRotations, _currDrive, _currHipOffset, _currHasHip, _currArrival,
                    _prevRotations, _prevDrive, ref _prevHipOffset, ref _prevHasHip, ref _prevArrival);
                _hasPrevSample = true;
            }

            Array.Clear(_currDrive, 0, _currDrive.Length);
            SolvePose(frame, _currRotations, _currDrive, out _currHipOffset, out _currHasHip);
            _currArrival = Time.time;
            _hasCurrSample = true;
        }

        private void ClearSamples()
        {
            _hasPrevSample = false;
            _hasCurrSample = false;
            _prevHasHip = false;
            _currHasHip = false;
            MediaPipeFbtLocomotion.Reset(ref _plant);
            _hasHipPixelAnchor = false;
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
                float span = _currArrival - _prevArrival;
                alpha = span > 1e-4f
                    ? Mathf.Clamp01((Time.time - _prevArrival) / span)
                    : 1f;
            }

            for (int i = 0; i < _displayRotations.Length; i++)
            {
                bool prev = _hasPrevSample && _prevDrive[i];
                bool curr = _currDrive[i];
                _displayDrive[i] = prev || curr;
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
            else if (_hasPrevSample && _prevHasHip)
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

            bool hasBodyHead = pixels.TryGetValue("head", out Vector2 bodyHead);
            bool hasBodyHip = pixels.TryGetValue("hips", out Vector2 bodyHip);
            bool hasBodyLeftFoot = pixels.TryGetValue("left_foot", out Vector2 bodyLeftFoot);
            bool hasBodyRightFoot = pixels.TryGetValue("right_foot", out Vector2 bodyRightFoot);
            bool feetUsable = MediaPipeFbtLocomotion.FeetUsable(hasBodyHip, bodyHip, hasBodyHead, bodyHead,
                hasBodyLeftFoot, bodyLeftFoot, hasBodyRightFoot, bodyRightFoot, frame.InputHeight);
            float bodyPixelHeight = MediaPipeFbtLocomotion.EstimateBodyPixelHeight(
                hasBodyHead, bodyHead, hasBodyHip, bodyHip, hasBodyLeftFoot, bodyLeftFoot, hasBodyRightFoot,
                bodyRightFoot, frame.InputHeight);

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

                if (!points.TryGetValue(segment.Start, out Vector3 start)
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
                    float metresPerPixel = _settings.experimentalFbtUserHeight / bodyPixelHeight;
                    targetDirection = new Vector3(
                        -(endPixel.x - startPixel.x) * metresPerPixel,
                        -(endPixel.y - startPixel.y) * metresPerPixel,
                        -sourceDirection.z).normalized;
                }
                else
                {
                    targetDirection = new Vector3(-sourceDirection.x, sourceDirection.y, -sourceDirection.z).normalized;
                }

                Quaternion swing = Quaternion.FromToRotation(restDirection, targetDirection);
                Quaternion torsoYaw = IsTorsoBone(segment.Bone) ? _bodyYaw : Quaternion.identity;
                targetRotations[bone] = torsoYaw * swing * _restRootRotations[bone];
                drive[bone] = true;
            }

            if (bodyPixelHeight <= 8f || !hasBodyHip
                || !points.TryGetValue("hips", out Vector3 hipWorld))
            {
                return;
            }

            float mpp = _settings.experimentalFbtUserHeight / bodyPixelHeight;
            if (feetUsable)
            {
                int support = MediaPipeFbtLocomotion.ChooseSupport(hasBodyLeftFoot, bodyLeftFoot, hasBodyRightFoot,
                    bodyRightFoot, _plant.HasPlant ? _plant.Side : MediaPipeFbtLocomotion.SideNone);
                if (support != MediaPipeFbtLocomotion.SideNone)
                {
                    string footRole = support == MediaPipeFbtLocomotion.SideLeft ? "left_foot" : "right_foot";
                    Vector2 footPixel = support == MediaPipeFbtLocomotion.SideLeft ? bodyLeftFoot : bodyRightFoot;
                    if (points.TryGetValue(footRole, out Vector3 footWorld))
                    {
                        Vector3 footFromHip = MediaPipeFbtLocomotion.FootFromHip(bodyHip, footPixel, hipWorld,
                            footWorld, mpp);
                        Vector3 restFoot = support == MediaPipeFbtLocomotion.SideLeft
                            ? _restLeftFootRoot : _restRightFootRoot;
                        Vector3 hipsRoot = MediaPipeFbtLocomotion.ResolveHips(ref _plant, support, footFromHip,
                            restFoot, _restHipsRoot);
                        hipOffset = hipsRoot - _restHipsRoot;
                        hasHipOffset = true;
                        return;
                    }
                }
            }

            // 足が画面外のときは、腰の画像位置の移動で平行移動する
            MediaPipeFbtLocomotion.Reset(ref _plant);
            if (!_hasHipPixelAnchor)
            {
                _hipPixelAnchor = bodyHip;
                _hipZAnchor = hipWorld.z;
                _hasHipPixelAnchor = true;
            }

            hipOffset = MediaPipeFbtLocomotion.HipPixelOffset(bodyHip, _hipPixelAnchor, hipWorld.z, _hipZAnchor, mpp);
            hasHipOffset = true;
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

        private static bool IsTorsoBone(HumanBodyBones bone)
        {
            return bone == HumanBodyBones.Hips || bone == HumanBodyBones.Spine
                || bone == HumanBodyBones.Chest || bone == HumanBodyBones.UpperChest;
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
