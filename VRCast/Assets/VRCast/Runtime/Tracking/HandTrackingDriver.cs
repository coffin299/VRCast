using System;
using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// 腕・手（指）のトラッキングをアバターへ適用する。
    /// 腕は設定 trackingArmMatchAvatar（既定 ON）なら、手首の位置を本人の体格からアバターの体格へ写して 2 関節 IK で届かせる
    /// （手首が顔に近いほど顔を基準にし、本人の手が顔の前ならアバターの手も顔の前に来る。ArmIk）。OFF なら上腕・前腕の向きを合わせる。
    /// 手首・指は各ボーンを「子ボーンへの向き」がトラッキングの点の向きに一致するよう回す。
    /// 腕・手が映っていない間は待機ポーズへ戻し、全く使っていない間はボーンを触らない（待機ポーズの変更を妨げない）。
    /// 設定 trackingIdleWithoutFingertips（既定 ON）のとき、指先が画面の端で切れている手は手が映っていないものとして
    /// 指と手首の向きだけ待機ポーズへ戻す（腕の位置は肩・肘・手首が映っていれば続ける）。
    /// 上半身の傾き（FaceTrackingDriver）の後、揺れもの（PhysBoneSimulator）の前に実行する。
    /// </summary>
    [DefaultExecutionOrder(-90)]
    public class HandTrackingDriver : MonoBehaviour
    {
        // 届いた値へ寄る目安の秒数。値が変わる間隔 × 割合を下限〜上限に収める
        // （トラッカーの動作で腕・手の更新間隔が変わるため。毎フレーム届くなら短く、間引いて届くなら段差が見えないよう長く）
        private const float ArmMinSmoothTime = 0.03f;
        private const float ArmMaxSmoothTime = 0.1f;
        private const float HandMinSmoothTime = 0.025f;
        private const float HandMaxSmoothTime = 0.08f;
        private const float ArmIntervalShare = 0.8f;
        private const float HandIntervalShare = 0.7f;

        // 映った・消えたときに待機ポーズとの間を切り替える秒数
        private const float FadeSeconds = 0.3f;

        // 本人の腕の長さ（肩→肘→手首、m）をなめらかに追う秒数と、体格の比に使う下限（推定が潰れたときに手が飛ばないように）
        private const float ArmLengthSmoothSeconds = 1f;
        private const float MinTrackedArmLength = 0.3f;

        // 手首の可動域（前腕に沿って伸ばした向きからの角度）。曲げ・反らし・横振りと、前腕まわりのひねり
        // 腕の交差などで手の推定が崩れたときに、手首が人には無理な向きへ折れるのを防ぐ
        private const float MaxWristBend = 80f;
        private const float MaxWristTwist = 100f;

        // 手の点の番号（MediaPipe Hand Landmarker）: 手首・人差し指・中指・小指の付け根
        private const int WristPoint = 0;
        private const int IndexBasePoint = 5;
        private const int MiddleBasePoint = 9;
        private const int LittleBasePoint = 17;

        // 指ごとの点の番号（付け根側から 4 点。親指は CMC から）
        private static readonly int[][] FingerPoints =
        {
            new[] { 1, 2, 3, 4 },
            new[] { 5, 6, 7, 8 },
            new[] { 9, 10, 11, 12 },
            new[] { 13, 14, 15, 16 },
            new[] { 17, 18, 19, 20 },
        };

        // 片腕のボーン（上腕・前腕・手、続いて指 5 本 × 3 節を親指から順に）
        private static readonly HumanBodyBones[] LeftBones =
        {
            HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand,
            HumanBodyBones.LeftThumbProximal, HumanBodyBones.LeftThumbIntermediate, HumanBodyBones.LeftThumbDistal,
            HumanBodyBones.LeftIndexProximal, HumanBodyBones.LeftIndexIntermediate, HumanBodyBones.LeftIndexDistal,
            HumanBodyBones.LeftMiddleProximal, HumanBodyBones.LeftMiddleIntermediate, HumanBodyBones.LeftMiddleDistal,
            HumanBodyBones.LeftRingProximal, HumanBodyBones.LeftRingIntermediate, HumanBodyBones.LeftRingDistal,
            HumanBodyBones.LeftLittleProximal, HumanBodyBones.LeftLittleIntermediate, HumanBodyBones.LeftLittleDistal,
        };

        private static readonly HumanBodyBones[] RightBones =
        {
            HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand,
            HumanBodyBones.RightThumbProximal, HumanBodyBones.RightThumbIntermediate, HumanBodyBones.RightThumbDistal,
            HumanBodyBones.RightIndexProximal, HumanBodyBones.RightIndexIntermediate, HumanBodyBones.RightIndexDistal,
            HumanBodyBones.RightMiddleProximal, HumanBodyBones.RightMiddleIntermediate, HumanBodyBones.RightMiddleDistal,
            HumanBodyBones.RightRingProximal, HumanBodyBones.RightRingIntermediate, HumanBodyBones.RightRingDistal,
            HumanBodyBones.RightLittleProximal, HumanBodyBones.RightLittleIntermediate, HumanBodyBones.RightLittleDistal,
        };

        // ボーン配列内の位置（上腕・前腕・手・最初の指の節、指 1 本あたりの節数）
        private const int UpperArm = 0;
        private const int LowerArm = 1;
        private const int Hand = 2;
        private const int FirstFinger = 3;
        private const int JointsPerFinger = 3;

        // 指の付け根（手の向きの計算用）の位置
        private const int IndexProximal = FirstFinger + JointsPerFinger;
        private const int MiddleProximal = FirstFinger + JointsPerFinger * 2;
        private const int LittleProximal = FirstFinger + JointsPerFinger * 4;

        /// <summary>
        /// 片腕分のボーンと追従状態。
        /// </summary>
        private sealed class ArmRig
        {
            public Transform[] Bones;

            // 各ボーンのローカル空間での「子ボーンへの向き」（求められなければ zero）
            public Vector3[] Axes;

            // 待機ポーズのローカル回転と、前フレームに適用したローカル回転（待機ポーズの変更の検出用）
            public Quaternion[] Snapshot;
            public Quaternion[] Applied;

            // 平滑化済みの肩→肘・肩→手首・顔→手首（アバタールート基準、本人の m）と手の 21 点（アバタールート基準）
            public Vector3 ElbowFromShoulder;
            public Vector3 WristFromShoulder;
            public Vector3 WristFromFace;
            public Vector3[] HandPoints = new Vector3[MediaPipePacket.HandPointCount];

            // なめらかに追った本人の腕の長さ（m。0 = まだ無い）
            public float TrackedLength;

            // 届いた値（肩→肘・肩→手首・顔→手首、手の 21 点）へ描画の毎フレームなめらかに寄せる
            public readonly PointSmoother ArmPath = new PointSmoother(ArmSampleCount, ArmMinSmoothTime, ArmMaxSmoothTime,
                ArmIntervalShare);
            public readonly PointSmoother HandPath = new PointSmoother(MediaPipePacket.HandPointCount, HandMinSmoothTime,
                HandMaxSmoothTime, HandIntervalShare);

            // 届いた値をアバタールート基準へ直す作業領域（毎回の確保を避ける。顔→手首は顔が映らない間は前の値のまま）
            public readonly Vector3[] ArmSample = new Vector3[ArmSampleCount];
            public readonly Vector3[] HandSample = new Vector3[MediaPipePacket.HandPointCount];

            // 待機ポーズ（0）とトラッキング（1）の混ぜ具合と、顔を基準にした位置合わせを使う割合（顔が映っているか）
            public float ArmWeight;
            public float HandWeight;
            public float FaceWeight;
        }

        // 腕の値の並び（肩→肘・肩→手首・顔→手首）
        private const int ArmSampleCount = 3;
        private const int ElbowSample = 0;
        private const int WristSample = 1;
        private const int FaceSample = 2;

        private IBodyTrackingProvider _provider;
        private AppSettings _settings;
        private ArmRig _left;
        private ArmRig _right;

        // アバターの顔の位置の基準（両目のボーン、無ければ頭のボーンと、その座標系での目の高さの点）
        private Transform _leftEye;
        private Transform _rightEye;
        private Transform _head;
        private Vector3 _headFaceOffset;

        // 待機ポーズを記録してボーンを操作中なら true
        private bool _engaged;

        // 最後に使った受信の番号（新しい値が届いたかの判定用）
        private int _lastSequence;

        /// <summary>
        /// 腕または手のトラッキング値を受信して適用中なら true。
        /// </summary>
        public bool IsTracking { get; private set; }

        /// <summary>
        /// 指先が画面の端で切れていて、その手を待機ポーズへ戻しているなら true。
        /// </summary>
        public bool FingertipsHidden { get; private set; }

        /// <summary>
        /// true の間は受信していないものとして扱い、腕・手を待機ポーズへ戻す（パーフェクトシンク化の編集中など）。
        /// </summary>
        public bool Suspended { get; set; }

        /// <summary>
        /// true の間は受信していないものとして扱い、腕・手を待機ポーズへ戻す（顔が見つからないあいだ止めるとき用）。
        /// </summary>
        public bool HoldInput { get; set; }

        public void Initialize(Animator animator, IBodyTrackingProvider provider, AppSettings settings)
        {
            _provider = provider;
            _settings = settings;

            // Humanoid のみ（腕のボーンが無ければ何もしない）
            if (animator == null || !animator.isHuman)
            {
                return;
            }

            _left = CreateRig(animator, LeftBones);
            _right = CreateRig(animator, RightBones);

            // 顔の位置の基準。目のボーンが無ければ、頭のボーンから首→頭の長さほど上（目の高さの目安）を頭と一緒に動かす
            _leftEye = animator.GetBoneTransform(HumanBodyBones.LeftEye);
            _rightEye = animator.GetBoneTransform(HumanBodyBones.RightEye);
            _head = animator.GetBoneTransform(HumanBodyBones.Head);
            Transform neck = animator.GetBoneTransform(HumanBodyBones.Neck);
            if (_head != null)
            {
                float rise = neck != null ? Vector3.Distance(neck.position, _head.position) : 0.1f;
                _headFaceOffset = _head.InverseTransformPoint(_head.position + transform.up * rise);
            }
        }

        private bool TryGetFaceAnchor(out Vector3 anchor)
        {
            // 両目があればその中点（頭の向き・体の傾きを反映した今の位置）
            if (_leftEye != null && _rightEye != null)
            {
                anchor = (_leftEye.position + _rightEye.position) * 0.5f;
                return true;
            }

            // 無ければ頭のボーンと一緒に動く目の高さの点
            if (_head != null)
            {
                anchor = _head.TransformPoint(_headFaceOffset);
                return true;
            }

            anchor = default;
            return false;
        }

        private static ArmRig CreateRig(Animator animator, HumanBodyBones[] ids)
        {
            // 上腕・前腕が無いアバターは対象外
            var bones = new Transform[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                bones[i] = animator.GetBoneTransform(ids[i]);
            }

            if (bones[UpperArm] == null || bones[LowerArm] == null)
            {
                return null;
            }

            // 各ボーンの向き（腕は次のボーン、指は同じ指の次の節、手は使わない）
            var axes = new Vector3[ids.Length];
            axes[UpperArm] = AxisTo(bones[UpperArm], bones[LowerArm]);
            axes[LowerArm] = AxisTo(bones[LowerArm], bones[Hand]);
            for (int i = FirstFinger; i < ids.Length; i++)
            {
                axes[i] = FingerAxis(bones, i);
            }

            return new ArmRig
            {
                Bones = bones,
                Axes = axes,
                Snapshot = new Quaternion[ids.Length],
                Applied = new Quaternion[ids.Length],
            };
        }

        private static Vector3 FingerAxis(Transform[] bones, int index)
        {
            Transform bone = bones[index];

            // 未割り当ての節は対象外
            if (bone == null)
            {
                return Vector3.zero;
            }

            // 最後の節以外は次の節への向き
            bool last = (index - FirstFinger) % JointsPerFinger == JointsPerFinger - 1;
            if (!last)
            {
                return AxisTo(bone, bones[index + 1]);
            }

            // 最後の節は指先のボーンがあればそれへ、無ければ前の節からの延長方向
            if (bone.childCount > 0)
            {
                return AxisTo(bone, bone.GetChild(0));
            }

            Transform parent = bones[index - 1];
            return parent != null ? LocalDirection(bone, bone.position - parent.position) : Vector3.zero;
        }

        private static Vector3 AxisTo(Transform bone, Transform child)
        {
            // どちらかが無ければ求められない
            return bone != null && child != null ? LocalDirection(bone, child.position - bone.position) : Vector3.zero;
        }

        private static Vector3 LocalDirection(Transform bone, Vector3 worldDirection)
        {
            // 長さ 0（ボーンが重なっている）なら求められない
            if (worldDirection.sqrMagnitude < 1e-10f)
            {
                return Vector3.zero;
            }

            return Quaternion.Inverse(bone.rotation) * worldDirection.normalized;
        }

        private void LateUpdate()
        {
            // 未初期化・非 Humanoid なら何もしない
            if (_settings == null || (_left == null && _right == null))
            {
                return;
            }

            // 有効（腕・手を受信できる入力元で腕・手が ON、一時停止中でない）かつ受信中のときだけ値を使う
            bool enabled = !Suspended && !HoldInput && _settings.trackingEnabled && _settings.trackingHands
                && TrackingSourceInfo.HasArms(_settings.trackingSource);
            BodyTrackingFrame frame = default;
            bool received = enabled && _provider != null && _provider.TryGetBody(out frame);
            bool fresh = received && frame.Sequence != _lastSequence;
            if (received)
            {
                _lastSequence = frame.Sequence;
            }

            // 身体の鏡像（ミラー XOR 身体の左右入れ替え）。頭・顔は別設定のまま
            bool mirror = _settings.BodyMirror;
            float now = Time.unscaledTime;
            FingertipsHidden = received && (TipsHidden(frame.Left) || TipsHidden(frame.Right));
            UpdateTargets(_left, mirror ? frame.Right : frame.Left, frame, received, fresh, now);
            UpdateTargets(_right, mirror ? frame.Left : frame.Right, frame, received, fresh, now);
            IsTracking = received && (HasWeight(_left) || HasWeight(_right));

            // 操作中に待機ポーズが変更されていたら記録し直す
            if (_engaged)
            {
                RefreshSnapshotIfChanged(_left);
                RefreshSnapshotIfChanged(_right);
            }

            // 両腕とも待機ポーズに戻り切ったら、待機ポーズへ戻してボーンを触るのをやめる
            if (!HasWeight(_left) && !HasWeight(_right))
            {
                if (_engaged)
                {
                    RestoreSnapshot(_left);
                    RestoreSnapshot(_right);
                    _engaged = false;
                }

                return;
            }

            // 使い始めに現在の姿勢（待機ポーズ）を記録
            if (!_engaged)
            {
                TakeSnapshot(_left);
                TakeSnapshot(_right);
                _engaged = true;
            }

            Apply(_left);
            Apply(_right);
            RecordApplied(_left);
            RecordApplied(_right);
        }

        private static bool HasWeight(ArmRig rig)
        {
            // 対象外の腕は常に 0
            return rig != null && (rig.ArmWeight > 0f || rig.HandWeight > 0f);
        }

        private void UpdateTargets(ArmRig rig, ArmTrackingData data, BodyTrackingFrame frame, bool received, bool fresh,
            float now)
        {
            // 対象外の腕は何もしない
            if (rig == null)
            {
                return;
            }

            float fade = Time.deltaTime / FadeSeconds;
            // 動きのなめらかさが高いほど寄る秒数を長くする（揺れ・段差を抑える代わりに遅れる）
            rig.ArmPath.SmoothTimeFloor = MotionSmoothingLevels.ArmSmoothTimeFloor(_settings.trackingSmoothing);
            rig.HandPath.SmoothTimeFloor = MotionSmoothingLevels.HandSmoothTimeFloor(_settings.trackingSmoothing);

            // 腕: 新しい値が届いたら目標にし、毎フレームなめらかに寄せた位置を使う（映り始めは寄せずに合わせる）
            bool hasArm = received && data.HasArm;
            bool hasFace = hasArm && frame.HasFace;
            if (hasArm)
            {
                if (fresh || !rig.ArmPath.HasValue)
                {
                    rig.ArmSample[ElbowSample] = ToAvatar(data.Elbow - data.Shoulder);
                    rig.ArmSample[WristSample] = ToAvatar(data.Wrist - data.Shoulder);

                    // 顔が映っていなければ顔→手首は前の値のまま（顔を基準にする割合を下げていく）
                    if (hasFace)
                    {
                        rig.ArmSample[FaceSample] = ToAvatar(data.Wrist - frame.Face);
                    }

                    rig.ArmPath.Push(rig.ArmSample, now);
                }

                rig.ArmPath.Update(now);
                rig.ElbowFromShoulder = rig.ArmPath.Current[ElbowSample];
                rig.WristFromShoulder = rig.ArmPath.Current[WristSample];
                rig.WristFromFace = rig.ArmPath.Current[FaceSample];

                // 本人の腕の長さ（上腕 + 前腕）をなめらかに追う（体格の比に使う。推定の奥行きの揺れで手が伸び縮みしないように）
                float length = rig.ElbowFromShoulder.magnitude + (rig.WristFromShoulder - rig.ElbowFromShoulder).magnitude;
                rig.TrackedLength = rig.TrackedLength > 0f
                    ? Mathf.Lerp(rig.TrackedLength, length, 1f - Mathf.Exp(-Time.deltaTime / ArmLengthSmoothSeconds))
                    : length;
            }
            else
            {
                // 見失ったら、次に映ったときは補間せずに合わせる
                rig.ArmPath.Reset();
            }

            // 手: 同様に 21 点をなめらかに寄せる（指先が切れていれば映っていないものとして待機ポーズへ）
            bool hasHand = received && UseHand(data);
            if (hasHand)
            {
                if (fresh || !rig.HandPath.HasValue)
                {
                    for (int i = 0; i < rig.HandSample.Length; i++)
                    {
                        rig.HandSample[i] = ToAvatar(data.Hand[i]);
                    }

                    rig.HandPath.Push(rig.HandSample, now);
                }

                rig.HandPath.Update(now);
                Array.Copy(rig.HandPath.Current, rig.HandPoints, rig.HandPoints.Length);
            }
            else
            {
                rig.HandPath.Reset();
            }

            // 映っている間はトラッキングへ、消えたら待機ポーズへ徐々に切り替える（最後の値を保持したまま）
            rig.ArmWeight = Mathf.MoveTowards(rig.ArmWeight, hasArm ? 1f : 0f, fade);
            rig.HandWeight = Mathf.MoveTowards(rig.HandWeight, hasHand ? 1f : 0f, fade);
            rig.FaceWeight = Mathf.MoveTowards(rig.FaceWeight, hasFace ? 1f : 0f, fade);
        }

        // 指と手首の向きにこの手を使うか（指先が画面外のときは設定 ON で使わない）
        private bool UseHand(ArmTrackingData data)
        {
            if (!data.HasHand)
            {
                return false;
            }

            // 判定を送らないトラッカー（VMC 以外の古い同梱版）は今まで通り使う
            if (!_settings.trackingIdleWithoutFingertips || !data.HasFingertipInfo)
            {
                return true;
            }

            return data.FingertipsVisible;
        }

        // 指先が切れていて、この手を待機ポーズへ戻す対象なら true
        private bool TipsHidden(ArmTrackingData data)
        {
            return _settings.trackingIdleWithoutFingertips && data.HasHand && data.HasFingertipInfo
                && !data.FingertipsVisible;
        }

        private Vector3 ToAvatar(Vector3 cameraVector)
        {
            // カメラ基準 → 傾き補正 → アバタールート基準（鏡像設定に従う。補正未使用なら従来どおり）
            return TrackingMath.ToAvatar(cameraVector, _settings.BodyMirror, _settings.TrackingTiltCorrection);
        }

        private void Apply(ArmRig rig)
        {
            // 対象外の腕・両方とも待機ポーズの腕は待機ポーズのまま
            if (rig == null)
            {
                return;
            }

            RestoreSnapshot(rig);

            // 腕: 手首の位置を合わせる（できなければ上腕 → 前腕の順に向きを合わせる）
            if (rig.ArmWeight > 0f)
            {
                ApplyArm(rig);
            }

            // 手: 手首の向きを合わせてから、各指を付け根側から順に合わせる
            if (rig.HandWeight > 0f)
            {
                AlignHand(rig);
                for (int finger = 0; finger < FingerPoints.Length; finger++)
                {
                    int[] points = FingerPoints[finger];
                    for (int joint = 0; joint < JointsPerFinger; joint++)
                    {
                        Vector3 segment = rig.HandPoints[points[joint + 1]] - rig.HandPoints[points[joint]];
                        Aim(rig, FirstFinger + finger * JointsPerFinger + joint, segment, rig.HandWeight);
                    }
                }
            }
        }

        private void ApplyArm(ArmRig rig)
        {
            Transform upper = rig.Bones[UpperArm];
            Transform lower = rig.Bones[LowerArm];
            Transform hand = rig.Bones[Hand];
            Vector3 upperDirection = rig.ElbowFromShoulder;
            Vector3 lowerDirection = rig.WristFromShoulder - rig.ElbowFromShoulder;

            // アバターの上腕・前腕の長さ（手のボーンが無い・潰れていれば位置は合わせられない）
            float upperLength = Vector3.Distance(upper.position, lower.position);
            float lowerLength = hand != null ? Vector3.Distance(lower.position, hand.position) : 0f;
            bool matchPosition = _settings.trackingArmMatchAvatar && upperLength > 1e-4f && lowerLength > 1e-4f
                && rig.TrackedLength > 0f;

            // 位置を合わせない（設定 OFF・合わせられない）ときは、上腕 → 前腕の順に向きを合わせる（親を回してから子の向きを求める）
            if (!matchPosition)
            {
                Aim(rig, UpperArm, upperDirection, rig.ArmWeight);
                Aim(rig, LowerArm, lowerDirection, rig.ArmWeight);
                return;
            }

            // 本人の腕の長さに対するアバターの腕の長さの比で、本人の m をアバターの大きさへ直す
            Quaternion root = transform.rotation;
            float scale = (upperLength + lowerLength) / Mathf.Max(rig.TrackedLength, MinTrackedArmLength);

            // 肩を基準にした手首の目標（腕の届き方は本人と同じ割合）
            Vector3 target = upper.position + root * (rig.WristFromShoulder * scale);

            // 手首が顔に近いほど、アバターの顔を基準にした目標へ寄せる（顔の正面の手はめり込まない手前に置く）
            if (rig.FaceWeight > 0f && TryGetFaceAnchor(out Vector3 face))
            {
                float near = ArmIk.FaceWeight(rig.WristFromFace.magnitude) * rig.FaceWeight;
                if (near > 0f)
                {
                    Vector3 fromFace = WristInFrontOfFace(rig) * scale;
                    target = Vector3.Lerp(target, face + root * fromFace, near);
                }
            }

            // 本人の肘の曲げ方の向きで、届く肘の位置を求める
            Vector3 bend = root * ArmIk.BendDirection(rig.ElbowFromShoulder, rig.WristFromShoulder);
            Vector3 elbow = ArmIk.SolveElbow(upper.position, upperLength, lowerLength, target, bend,
                root * upperDirection, out _);

            // 上腕を肘へ、前腕を手首の目標へ向ける（アバタールート基準の向きにして渡す）
            Quaternion toRoot = Quaternion.Inverse(root);
            Aim(rig, UpperArm, toRoot * (elbow - upper.position), rig.ArmWeight);
            Aim(rig, LowerArm, toRoot * (target - lower.position), rig.ArmWeight);
        }

        // 顔の正面の手首をめり込まない手前に置く。設定 ON で手が映っているときは、顔に重なる指も手前に残す
        private Vector3 WristInFrontOfFace(ArmRig rig)
        {
            if (_settings.trackingKeepHandsInFront && rig.HandWeight > 0f)
            {
                return ArmIk.KeepHandInFrontOfFace(rig.WristFromFace, rig.HandPoints, WristPoint);
            }

            return ArmIk.KeepInFrontOfFace(rig.WristFromFace);
        }

        private void Aim(ArmRig rig, int index, Vector3 avatarDirection, float weight)
        {
            Transform bone = rig.Bones[index];
            Vector3 axis = rig.Axes[index];

            // ボーン・向きが無い、または目標の向きが潰れていれば何もしない
            if (bone == null || axis == Vector3.zero || avatarDirection.sqrMagnitude < 1e-10f)
            {
                return;
            }

            // 現在の子への向きを目標の向き（アバタールート基準 → ワールド）へ回す回転を、混ぜ具合だけ加える
            Vector3 current = bone.rotation * axis;
            Vector3 target = transform.rotation * avatarDirection;
            Quaternion delta = Quaternion.FromToRotation(current, target);
            bone.rotation = Quaternion.Slerp(Quaternion.identity, delta, weight) * bone.rotation;
        }

        private void AlignHand(ArmRig rig)
        {
            Transform hand = rig.Bones[Hand];
            Transform index = rig.Bones[IndexProximal];
            Transform middle = rig.Bones[MiddleProximal];
            Transform little = rig.Bones[LittleProximal];

            // 手の向きを決めるボーンが足りなければ手首は前腕に任せる
            if (hand == null || index == null || middle == null || little == null)
            {
                return;
            }

            // 現在の手の向き（手首 → 中指の付け根、小指 → 人差し指の付け根）と目標の手の向き。潰れた向きは使わない
            bool currentValid = TryHandFrame(
                middle.position - hand.position, index.position - little.position, out Quaternion current);
            bool targetValid = TryHandFrame(
                transform.rotation * (rig.HandPoints[MiddleBasePoint] - rig.HandPoints[WristPoint]),
                transform.rotation * (rig.HandPoints[IndexBasePoint] - rig.HandPoints[LittleBasePoint]),
                out Quaternion target);
            if (!currentValid || !targetValid)
            {
                return;
            }

            // 現在の向き（前腕に沿って伸ばした手首）を目標の向きへ回す回転を可動域に収め、混ぜ具合だけ加える
            Quaternion delta = LimitWrist(target * Quaternion.Inverse(current), ForearmAxis(rig, hand, middle));
            hand.rotation = Quaternion.Slerp(Quaternion.identity, delta, rig.HandWeight) * hand.rotation;
        }

        private static Vector3 ForearmAxis(ArmRig rig, Transform hand, Transform middle)
        {
            // 前腕の向き（前腕 → 手首、ワールド）。求められなければ手首 → 中指の付け根で代用
            Transform lower = rig.Bones[LowerArm];
            Vector3 axis = lower != null && rig.Axes[LowerArm] != Vector3.zero
                ? lower.rotation * rig.Axes[LowerArm]
                : middle.position - hand.position;
            return axis.normalized;
        }

        private static Quaternion LimitWrist(Quaternion delta, Vector3 forearm)
        {
            // 向きが求められなければ角度だけ制限
            if (forearm == Vector3.zero)
            {
                return Quaternion.RotateTowards(Quaternion.identity, delta, MaxWristBend);
            }

            // 前腕まわりのひねりと、それ以外の曲げに分ける（スイング・ツイスト分解）
            Vector3 vector = new Vector3(delta.x, delta.y, delta.z);
            Vector3 projected = Vector3.Project(vector, forearm);
            var twist = new Quaternion(projected.x, projected.y, projected.z, delta.w);
            float length = Mathf.Sqrt(twist.x * twist.x + twist.y * twist.y + twist.z * twist.z + twist.w * twist.w);

            // ちょうど 180° 曲げた回転はひねりが定まらないため、ひねり無しとみなす
            twist = length > 1e-6f ? Quaternion.Normalize(twist) : Quaternion.identity;
            Quaternion bend = delta * Quaternion.Inverse(twist);

            // それぞれを可動域に収めて組み直す
            twist = Quaternion.RotateTowards(Quaternion.identity, twist, MaxWristTwist);
            bend = Quaternion.RotateTowards(Quaternion.identity, bend, MaxWristBend);
            return bend * twist;
        }

        private static bool TryHandFrame(Vector3 forward, Vector3 side, out Quaternion frame)
        {
            // 指先方向を前、手のひらの法線を上とする回転（左右の手で同じ式を使うので鏡像の手にもそのまま使える）
            Vector3 normal = Vector3.Cross(forward, side);
            bool valid = forward.sqrMagnitude > 1e-10f && normal.sqrMagnitude > 1e-10f;
            frame = valid ? Quaternion.LookRotation(forward, normal) : Quaternion.identity;
            return valid;
        }

        private static void TakeSnapshot(ArmRig rig)
        {
            // 対象外の腕は何もしない
            if (rig == null)
            {
                return;
            }

            for (int i = 0; i < rig.Bones.Length; i++)
            {
                // 割り当てのあるボーンだけ記録
                if (rig.Bones[i] != null)
                {
                    rig.Snapshot[i] = rig.Bones[i].localRotation;
                }
            }
        }

        private static void RestoreSnapshot(ArmRig rig)
        {
            // 対象外の腕は何もしない
            if (rig == null)
            {
                return;
            }

            for (int i = 0; i < rig.Bones.Length; i++)
            {
                // 割り当てのあるボーンだけ戻す
                if (rig.Bones[i] != null)
                {
                    rig.Bones[i].localRotation = rig.Snapshot[i];
                }
            }
        }

        private static void RecordApplied(ArmRig rig)
        {
            // 対象外の腕は何もしない
            if (rig == null)
            {
                return;
            }

            for (int i = 0; i < rig.Bones.Length; i++)
            {
                // 割り当てのあるボーンだけ記録
                if (rig.Bones[i] != null)
                {
                    rig.Applied[i] = rig.Bones[i].localRotation;
                }
            }
        }

        private static void RefreshSnapshotIfChanged(ArmRig rig)
        {
            // 対象外の腕は何もしない
            if (rig == null)
            {
                return;
            }

            for (int i = 0; i < rig.Bones.Length; i++)
            {
                // 前フレームに適用した回転から変わっていれば、他（待機ポーズの変更）が姿勢を設定し直したので記録し直す
                if (rig.Bones[i] != null && rig.Bones[i].localRotation != rig.Applied[i])
                {
                    TakeSnapshot(rig);
                    return;
                }
            }
        }
    }
}
