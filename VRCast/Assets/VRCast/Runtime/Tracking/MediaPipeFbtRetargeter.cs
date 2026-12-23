using System;
using System.Collections.Generic;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// 全身ランドマーク（RTMW3D-X / MediaPipe）を Humanoid へ当てる。旧 VMC の回転パケットとは分けている。
    /// 各セグメントはアバタールート基準で解き、骨盤と肩の向きを胴体に分配する。腕と指は親の回転を引き継ぎ、手首は手のひらの面に合わせる。
    /// 平行移動は腰の画像位置と支持足の相対深度から求める。足が見えないときは設定に従い脚を直立させる。推論のあいだは撮影時刻を基準に回転と腰を短く補間する。
    /// </summary>
    [DefaultExecutionOrder(-87)]
    public sealed class MediaPipeFbtRetargeter : MonoBehaviour
    {
        private const float FilterCutoff = 3.5f;
        private const float FilterBeta = 0.04f;
        private const float FadeSeconds = 0.2f;

        private FbtLandmarkRig _rig;
        private bool _lastBodyMirror;
        private bool _resetOnValid;
        private string _lastModel;
        private long _lastTimestamp;
        private bool _solved;
        private MediaPipeFbtLocomotion.CaptureClock _clock;
        private float _blendWindow;

        private readonly FbtRotationSmoother[] _filters = new FbtRotationSmoother[HumanoidPoseFrame.BoneCount];
        private readonly FbtVectorSmoother _hipFilter = new FbtVectorSmoother();
        private FbtSidecarProcess _source;
        private AppSettings _settings;
        private Transform _root;
        private Transform[] _bones;
        private int[] _order;
        private int[] _mappedParent;
        private int[] _filterAnchor;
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
            }
            _order = CreateOrder(_bones, _root);
            _mappedParent = CreateMappedParents(_bones, _root);
            _filterAnchor = new int[count];
            Transform hips = _bones[(int)HumanBodyBones.Hips];
            if (hips == null)
            {
                VRCastLog.Warning("Fbt", "MediaPipe retargeting requires a Humanoid avatar with Hips");
                _bones = null;
                return;
            }

            _rig = new FbtLandmarkRig(_root, _bones);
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
            bool hasPacket = allowed && _source != null && _source.TryGetFrame(out frame) && frame != null;
            bool received = hasPacket && frame.SkeletonOk && FbtPacket.IsLandmarkModel(frame.Model);
            if (!allowed)
            {
                _lastFrame = -1;
                _resetOnValid = false;
                ClearSamples();
            }
            else if (!received)
            {
                // Keep displaying/fading the prior pose while lost. A positive loss packet
                // (or an emptied buffer during restart) invalidates the pose history for
                // the *next* sample, even when the interruption is shorter than the fade.
                if (hasPacket || _hasCurrSample) _resetOnValid = true;
            }
            else if (frame.FrameId != _lastFrame || _resetOnValid || frame.Model != _lastModel
                || frame.HumanPoseSolved != _solved || _lastBodyMirror != _settings.BodyMirror)
            {
                bool timelineBreak = frame.FrameId < _lastFrame || (_lastTimestamp > 0 && frame.TimestampNs > 0
                    && (frame.TimestampNs < _lastTimestamp || frame.TimestampNs - _lastTimestamp > 3000000000L));
                if (_resetOnValid || timelineBreak || frame.HumanPoseSolved != _solved || _lastModel != frame.Model || _lastBodyMirror != _settings.BodyMirror
                    || (_hasCurrSample && Time.unscaledTime - _currArrival > _staleAfter)) ClearSamples();
                _resetOnValid = false;
                _lastBodyMirror = _settings.BodyMirror;
                _lastModel = frame.Model;
                _solved = frame.HumanPoseSolved;
                _lastTimestamp = frame.TimestampNs;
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
                CopySample(_displayRotations, _displayDrive, _displayHipOffset, _displayHasHip, _currArrival,
                    _prevRotations, _prevDrive, ref _prevHipOffset, ref _prevHasHip, ref _prevArrival);
                _hasPrevSample = true;
            }

            _rig.Solve(frame, _settings.BodyMirror, _settings.experimentalFbtUserHeight,
                _settings.experimentalFbtStandWhenFeetHidden, _currRotations, _currDrive, out _currHipOffset, out _currHasHip);
            // A slow CPU backend may legitimately take more than one second between samples.
            float samplePeriod = _hasCurrSample ? Time.unscaledTime - _currArrival : 0f;
            _blendWindow = _solved ? _clock.BlendWindow(frame.TimestampNs, Time.unscaledTime) : 0f;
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
            _rig?.Reset();
            _clock = default;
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
                alpha = _solved
                    ? (_blendWindow > 1e-4f ? Mathf.Clamp01((Time.unscaledTime - _currArrival) / _blendWindow) : 1f)
                    : MediaPipeFbtLocomotion.InterpolationAlpha(Time.unscaledTime, _prevArrival, _currArrival);
            }

            foreach (int i in _order)
            {
                bool prev = _hasPrevSample && _prevDrive[i];
                bool curr = _currDrive[i];
                _displayDrive[i] = curr || (prev && alpha < 1f);
                if (prev && curr)
                {
                    int p = Anchor(i, _prevDrive, _currDrive);
                    _displayRotations[i] = p < 0 ? Quaternion.Slerp(_prevRotations[i], _currRotations[i], alpha)
                        : BlendRelative(_displayRotations[p], _prevRotations[p], _prevRotations[i],
                            _currRotations[p], _currRotations[i], alpha);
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

        private void Apply()
        {
            foreach (int bone in _order)
            {
                Transform targetBone = _bones[bone];
                if (targetBone == null) continue;
                if (!_displayDrive[bone])
                {
                    _filters[bone].Reset(); // do not ease in from an unrelated pre-occlusion pose
                    continue;
                }

                // Filter joint motion in its tracked parent's frame, not the same global turn
                // separately at hip, thigh and shin. Thus different cutoffs cannot twist a knee.
                int p = Anchor(bone, _displayDrive);
                if (_filterAnchor[bone] != p) _filters[bone].Reset();
                _filterAnchor[bone] = p;
                Quaternion relative = p < 0 ? _displayRotations[bone]
                    : Quaternion.Inverse(_displayRotations[p]) * _displayRotations[bone];
                Quaternion filtered = _solved ? relative
                    : _filters[bone].Filter(relative, Time.deltaTime, FilterCutoff, FilterBeta);
                Quaternion targetWorld = (p < 0 ? _root.rotation : _bones[p].rotation) * filtered;
                _baseRotations[bone] = targetBone.localRotation;
                Quaternion local = targetBone.parent != null
                    ? Quaternion.Inverse(targetBone.parent.rotation) * targetWorld : targetWorld;
                // Fade to/from what the animator actually authored this frame, not a cached bind pose.
                targetBone.localRotation = Quaternion.Slerp(_baseRotations[bone], local, _weight);
                _writtenRotations[bone] = targetBone.localRotation;
                _wasWritten[bone] = true;
            }

            Transform hips = _bones[(int)HumanBodyBones.Hips];
            _baseHipsPosition = hips.localPosition;
            if (_displayHasHip)
            {
                Vector3 smoothed = _solved ? _displayHipOffset : _hipFilter.Filter(_displayHipOffset, Time.deltaTime, FilterCutoff, FilterBeta);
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

        internal static Quaternion BlendRelative(Quaternion displayedParent, Quaternion oldParent, Quaternion oldBone,
            Quaternion newParent, Quaternion newBone, float alpha)
        {
            return displayedParent * Quaternion.Slerp(Quaternion.Inverse(oldParent) * oldBone,
                Quaternion.Inverse(newParent) * newBone, alpha);
        }

        private int Anchor(int i, bool[] visible, bool[] alsoVisible = null)
        {
            int p = _mappedParent[i];
            while (p >= 0 && (!visible[p] || (alsoVisible != null && !alsoVisible[p]))) p = _mappedParent[p];
            return p;
        }

        private static int[] CreateMappedParents(Transform[] bones, Transform root)
        {
            // Actual ancestry, not just the Humanoid enum: optional chest/shoulder bones may
            // be absent, and real avatars often insert unmapped twist and offset transforms.
            var ids = new Dictionary<Transform, int>();
            for (int i = 0; i < bones.Length; ++i) if (bones[i] != null) ids[bones[i]] = i;
            var result = new int[bones.Length];
            for (int i = 0; i < bones.Length; ++i)
            {
                result[i] = -1;
                for (Transform t = bones[i] != null ? bones[i].parent : null; t != null && t != root; t = t.parent)
                    if (ids.TryGetValue(t, out int p)) { result[i] = p; break; }
            }
            return result;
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
