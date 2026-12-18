using System.Collections.Generic;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Animations
{
    /// <summary>
    /// 読み込んだ全身 .anim を、表示中のアバターへ毎フレーム当ててプレビューする。
    /// トラッキング・待機モーションより後、Constraint・揺れものより前に書き、再生中は体を動かす処理を止める。
    /// 停止時は開始前のローカル姿勢へ戻す。
    /// </summary>
    [DefaultExecutionOrder(-60)]
    public sealed class BodyAnimationPreview : MonoBehaviour
    {
        private struct BoundBone
        {
            public Transform Target;
            public BodyAnimationClip.BoneTrack Track;
            public Vector3 RestPosition;
            public Quaternion RestRotation;
        }

        private readonly List<BoundBone> _bones = new List<BoundBone>();
        private BodyAnimationClip _clip;
        private float _time;
        private bool _loop;
        private bool _playing;
        private bool _motionSuspended;

        /// <summary>再生中なら true。</summary>
        public bool IsPlaying => _playing;

        /// <summary>今の再生時刻（秒）。</summary>
        public float Time => _time;

        /// <summary>クリップの長さ（秒）。未読込は 0。</summary>
        public float Length => _clip != null ? _clip.Length : 0f;

        /// <summary>ループ再生するか。</summary>
        public bool Loop
        {
            get => _loop;
            set => _loop = value;
        }

        /// <summary>
        /// クリップをバインドして再生を始める。バインドできたボーンが無ければ false。
        /// </summary>
        public bool Play(Transform root, BodyAnimationClip clip, bool loop)
        {
            Stop();
            if (root == null || clip == null || clip.Tracks.Count == 0) return false;

            _bones.Clear();
            foreach (BodyAnimationClip.BoneTrack track in clip.Tracks)
            {
                Transform target = string.IsNullOrEmpty(track.Path) ? root : root.Find(track.Path);
                if (target == null) continue;
                _bones.Add(new BoundBone
                {
                    Target = target,
                    Track = track,
                    RestPosition = target.localPosition,
                    RestRotation = target.localRotation,
                });
            }

            if (_bones.Count == 0) return false;

            _clip = clip;
            _loop = loop;
            _time = 0f;
            _playing = true;
            SetMotionSuspended(true);
            Apply(_time);
            return true;
        }

        /// <summary>再生を止め、開始前の姿勢へ戻す。</summary>
        public void Stop()
        {
            if (!_playing && _bones.Count == 0)
            {
                SetMotionSuspended(false);
                _clip = null;
                return;
            }

            RestoreRest();
            _bones.Clear();
            _clip = null;
            _time = 0f;
            _playing = false;
            SetMotionSuspended(false);
        }

        private void LateUpdate()
        {
            if (!_playing || _clip == null) return;

            // 体トラッキング側が毎フレーム Suspended を戻すことがあるので、再生中は止め直す
            SetMotionSuspended(true);

            _time += UnityEngine.Time.deltaTime;
            float length = Mathf.Max(_clip.Length, 0.0001f);
            if (_time >= length)
            {
                if (_loop)
                {
                    _time %= length;
                }
                else
                {
                    Apply(length);
                    Stop();
                    return;
                }
            }

            Apply(_time);
        }

        private void OnDisable()
        {
            if (_playing) Stop();
        }

        private void OnDestroy()
        {
            if (_playing) Stop();
            else SetMotionSuspended(false);
        }

        private void Apply(float time)
        {
            for (int i = 0; i < _bones.Count; i++)
            {
                BoundBone bone = _bones[i];
                if (bone.Target == null) continue;
                if (bone.Track.HasRotation)
                    bone.Target.localRotation = bone.Track.SampleRotation(time);
                if (bone.Track.HasPosition)
                    bone.Target.localPosition = bone.Track.SamplePosition(time, bone.RestPosition);
            }
        }

        private void RestoreRest()
        {
            for (int i = 0; i < _bones.Count; i++)
            {
                BoundBone bone = _bones[i];
                if (bone.Target == null) continue;
                bone.Target.localPosition = bone.RestPosition;
                bone.Target.localRotation = bone.RestRotation;
            }
        }

        private void SetMotionSuspended(bool suspended)
        {
            // 再生中は毎フレーム true を書き直す（MainPanel 等が Suspended を戻しても体が動かないように）
            if (!suspended && !_motionSuspended) return;
            _motionSuspended = suspended;

            // 体を動かす処理だけ止める（顔・まばたき・口パクは残す）
            var idle = GetComponent<IdleMotionController>();
            if (idle != null) idle.Suspended = suspended;

            var hands = GetComponent<HandTrackingDriver>();
            if (hands != null) hands.Suspended = suspended;

            var fullBody = GetComponent<FullBodyTrackingDriver>();
            if (fullBody != null) fullBody.Suspended = suspended;

            var experimental = GetComponent<MediaPipeFbtRetargeter>();
            if (experimental != null) experimental.Suspended = suspended;

            var fbt = GetComponent<FbtDriver>();
            if (fbt != null) fbt.Suspended = suspended;
        }
    }
}
