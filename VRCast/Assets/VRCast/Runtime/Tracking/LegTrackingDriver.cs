using UnityEngine;
using VRCast.Core;

namespace VRCast.Tracking
{
    /// <summary>
    /// MediaPipe の腰・膝・足首・足先・かかとをアバターの全身トラッキング(ベータ)へ適用する。
    /// 腰は yaw / roll / pitch、歩き回るときは画像位置と肩幅の実寸から部屋の 3 軸へ動かす。
    /// 腰 → 膝 → 足首の 2 関節 IK で脚を曲げ、接地中の足は滑らないよう水平位置を固定する。
    /// 上半身の傾き（FaceTrackingDriver）と足の固定（FootPlanter）の後、腕（HandTrackingDriver）の前に実行する。
    /// VMC の全身（FullBodyTrackingDriver）が動く入力元では適用しない。
    /// </summary>
    [DefaultExecutionOrder(-97)]
    public class LegTrackingDriver : MonoBehaviour
    {
        // 届いた値へ寄る目安の秒数（腕と同じ。トラッカーが体の推定を間引いても段差が見えないように）
        private const float MinSmoothTime = 0.03f;
        private const float MaxSmoothTime = 0.1f;
        private const float IntervalShare = 0.8f;

        // 映った・消えたときに待機ポーズとの間を切り替える秒数
        private const float FadeSeconds = 0.3f;

        // 見失い直後に最後の姿勢を保つ秒数（フェードの前段）
        private const float HoldLostSeconds = 0.4f;

        // 膝・足首の可視度が低いまま続いたら座りとみなす秒数
        private const float SitSeconds = 0.45f;

        // 本人の脚の長さ（腰→膝→足首、m）をなめらかに追う秒数と、体格の比に使う下限
        private const float LengthSmoothSeconds = 1f;
        private const float MinTrackedLegLength = 0.4f;

        // 平滑化する点（腰からの膝・腰からの足首・足首からの足先・足首からのかかと）
        private const int KneeSample = 0;
        private const int AnkleSample = 1;
        private const int FootSample = 2;
        private const int HeelSample = 3;
        private const int SampleCount = 4;

        // かかと→足先がこれより短いときは足の向きに使わない（m）
        private const float MinFootLength = 0.02f;

        // 歩き回りの安全上限（推定飛びで画面外へ行かないように。従来の 3 m より広く取る）
        private const float MaxWalkDistance = 8f;
        private const float MinHipY = -0.55f;
        private const float MaxHipY = 0.55f;
        private const float WalkSmoothSeconds = 0.08f;
        private const float MinForeshorten = 0.4f;
        private const float MaxWalkSpeed = 2.5f;

        private IBodyTrackingProvider _provider;
        private AppSettings _settings;
        private Transform _hips;
        private Transform _spine;
        private Transform _chest;
        private Transform _upperChest;
        private Quaternion _spineRest = Quaternion.identity;
        private Quaternion _chestRest = Quaternion.identity;
        private Quaternion _upperChestRest = Quaternion.identity;
        private Leg _left;
        private Leg _right;

        // 両腰の線（アバタールート基準）と、腰の向きを混ぜる割合
        private readonly PointSmoother _hipLine = new PointSmoother(1, MinSmoothTime, MaxSmoothTime, IntervalShare);
        private readonly Vector3[] _hipSample = new Vector3[1];
        private Vector3 _hipDirection;
        private bool _hasHipDirection;
        private float _hipWeight;

        // 正面（キャリブレーション）の腰の向きと、使い始めの腰の回転。毎フレームここから足す（積み増しにしない）
        private bool _hipCalibrated;
        private bool _pitchCalibrated;
        private bool _shoulderCalibrated;
        private Vector2 _shoulderNeutral;
        private float _hipNeutralYaw;
        private float _hipNeutralRoll;
        private float _hipNeutralPitch;
        private float _hipYawDegrees;
        private float _hipRollDegrees;
        private float _hipPitchDegrees;
        private Quaternion _hipRest = Quaternion.identity;
        private bool _hipRestTaken;
        private bool _hipMirror;

        // 部屋移動。最初に映った場所が開始位置
        private bool _walkCalibrated;
        private bool _rootMissing;
        private Vector3 _lastRootCamera;
        private bool _hasLastRootCamera;

        // 直前の部屋位置が腰原点だったか。切り替わっても歩いた距離は残す
        private bool _walkRootFromHips;

        // 部屋位置のなめらかな追従。なしのときは使わない
        private Vector3 _smoothCamera;
        private bool _hasSmoothCamera;

        // 上半身の向きのなめらかな追従
        private Quaternion _spineSmooth = Quaternion.identity;
        private bool _spineSmoothTaken;
        private bool _hipMoved;
        private bool _hipPositionTaken;
        private Vector3 _walkNeutral;
        private Vector3 _hipRestPosition;
        private Vector3 _walkOffset;
        private float _floorY;
        private bool _floorTaken;

        // 脚が映らないあいだの歩行アニメ。位相は進んだ距離で進める
        private float _gaitPhase;
        private float _gaitWeight;
        private float _gaitSpeed;
        private Vector3 _gaitMove;

        // 使い始めに記録した待機ポーズへ戻しているあいだ true（戻り切ったらボーンを触らない）
        private bool _engaged;

        private int _lastSequence;

        /// <summary>
        /// 脚を動かせるアバター（Humanoid で太もも・すね・足がそろっている）なら true。
        /// </summary>
        public bool IsAvailable => _left != null || _right != null;

        /// <summary>
        /// 脚を受信してアバターに適用中なら true。
        /// </summary>
        public bool IsTracking { get; private set; }

        /// <summary>
        /// 両脚の少なくとも一方が、ヒステリシス後も見えているなら true。
        /// </summary>
        public bool LegsVisible { get; private set; }

        /// <summary>
        /// true のあいだは受信を使わず待機ポーズへ戻す（パーフェクトシンク化の編集中・離席中）。
        /// </summary>
        public bool Suspended { get; set; }

        /// <summary>
        /// true のあいだは受信を使わず待機ポーズへ戻す（顔が見つからないあいだ）。
        /// </summary>
        public bool HoldInput { get; set; }

        /// <summary>
        /// 今の入力元で全身トラッキング（MediaPipe）のスイッチが ON なら true。
        /// このあいだは、顔が無いときの停止・待機モーション・頭の位置による体の動き・足の固定・肩の胴回転を使わない。
        /// トラッキング自体が OFF でも true（体タブの待機モーションも触れなくするため）。
        /// </summary>
        public static bool BlocksOtherMotion(AppSettings settings)
        {
            return settings != null && settings.trackingLegs
                && TrackingSourceInfo.HasArms(settings.trackingSource)
                && !TrackingSourceInfo.HasFullBody(settings.trackingSource);
        }

        /// <summary>
        /// 今の腰の向きと部屋位置を正面にする（顔の向きのリセットと一緒に呼ぶ）。
        /// </summary>
        public void Calibrate()
        {
            _hipCalibrated = false;
            _pitchCalibrated = false;
            _shoulderCalibrated = false;
            _walkCalibrated = false;
            _rootMissing = false;
            _hasSmoothCamera = false;
            _spineSmoothTaken = false;
            _floorTaken = false;
            if (_engaged)
            {
                // 正面リセット時の立位で床の高さを取り直す
                TakeFloor();
            }
        }

        /// <summary>
        /// この入力元で脚トラッキングがアバターを動かすなら true（足の固定はここが true のあいだ止める）。
        /// </summary>
        public static bool Drives(AppSettings settings)
        {
            return settings != null && settings.trackingEnabled && BlocksOtherMotion(settings);
        }

        /// <summary>
        /// 1 本の脚のボーンと、使い始めたときの回転、平滑化した腰からの点。
        /// </summary>
        private sealed class Leg
        {
            public Transform Upper;
            public Transform Lower;
            public Transform Foot;
            public Transform Toes;
            public Quaternion UpperRest;
            public Quaternion LowerRest;
            public Quaternion FootRest;

            // 待機ポーズの足の、つま先方向と甲の方向（足ボーンのローカル）
            public Vector3 ToeLocal;
            public Vector3 UpLocal;
            public bool HasFootAxes;
            public readonly PointSmoother Path = new PointSmoother(SampleCount, MinSmoothTime, MaxSmoothTime, IntervalShare);
            public readonly Vector3[] Sample = new Vector3[SampleCount];
            public float TrackedLength;
            public float Weight;
            public float FootWeight;
            public Vector3 KneeFromHip;
            public Vector3 AnkleFromHip;
            public Vector3 FootFromAnkle;
            public Vector3 HeelFromAnkle;

            // ヒステリシスと見失い保持・座り判定
            public bool HipVisible;
            public bool KneeVisible;
            public bool AnkleVisible;
            public bool FootVisible;
            public bool HeelVisible;
            public bool HeldVisible;
            public float LostSeconds;
            public float HiddenSeconds;

            // 接地
            public bool Planted;
            public Vector3 PlantedPosition;
            public Vector3 LastAnkle;
            public bool HasLastAnkle;
        }

        public void Initialize(Animator animator, IBodyTrackingProvider provider, AppSettings settings)
        {
            _provider = provider;
            _settings = settings;
            if (animator == null || !animator.isHuman)
            {
                return;
            }

            _hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            _spine = animator.GetBoneTransform(HumanBodyBones.Spine);
            _chest = animator.GetBoneTransform(HumanBodyBones.Chest);
            _upperChest = animator.GetBoneTransform(HumanBodyBones.UpperChest);
            _spineRest = RestOf(_spine);
            _chestRest = RestOf(_chest);
            _upperChestRest = RestOf(_upperChest);
            _left = Create(animator, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg,
                HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes);
            _right = Create(animator, HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg,
                HumanBodyBones.RightFoot, HumanBodyBones.RightToes);
        }

        private static Quaternion RestOf(Transform bone)
        {
            // 無いボーンは回さない
            return bone != null ? bone.localRotation : Quaternion.identity;
        }

        private static Leg Create(
            Animator animator, HumanBodyBones upper, HumanBodyBones lower, HumanBodyBones foot, HumanBodyBones toes)
        {
            var leg = new Leg
            {
                Upper = animator.GetBoneTransform(upper),
                Lower = animator.GetBoneTransform(lower),
                Foot = animator.GetBoneTransform(foot),
                Toes = animator.GetBoneTransform(toes),
            };
            if (leg.Upper == null || leg.Lower == null || leg.Foot == null)
            {
                return null;
            }

            return leg;
        }

        private void LateUpdate()
        {
            if (_settings == null || (_left == null && _right == null))
            {
                return;
            }

            // 有効（MediaPipe の体で脚が ON、VMC の全身ではない、一時停止中でない）かつ受信中のときだけ値を使う
            bool enabled = !Suspended && !HoldInput && Drives(_settings);
            BodyTrackingFrame frame = default;
            bool received = enabled && _provider != null && _provider.TryGetBody(out frame);
            bool fresh = received && frame.Sequence != _lastSequence;
            if (received)
            {
                _lastSequence = frame.Sequence;
            }

            bool mirror = _settings.BodyMirror;
            if (_hipMirror != mirror)
            {
                _hipMirror = mirror;
                _hipCalibrated = false;
                _walkCalibrated = false;
            }

            float now = Time.unscaledTime;
            LegTrackingData leftData = mirror ? frame.RightLeg : frame.LeftLeg;
            LegTrackingData rightData = mirror ? frame.LeftLeg : frame.RightLeg;
            UpdateLeg(_left, leftData, received, fresh, now);
            UpdateLeg(_right, rightData, received, fresh, now);
            UpdateHips(leftData, rightData, frame, received, fresh, now);
            LegsVisible = (_left != null && _left.HeldVisible) || (_right != null && _right.HeldVisible);
            bool rootAlive = received && frame.HasRoot;
            IsTracking = received && (HasWeight(_left) || HasWeight(_right) || rootAlive || _hipMoved);

            // 脚が消えても、腰の位置が取れていれば歩き回りと歩行アニメを続ける
            if (!HasWeight(_left) && !HasWeight(_right) && _hipWeight <= 0f && !rootAlive && !_hipMoved
                && _gaitWeight <= 0f)
            {
                if (_engaged)
                {
                    Restore(_left);
                    Restore(_right);
                    RestoreSpine();
                    if (_hips != null && _hipRestTaken)
                    {
                        _hips.localRotation = _hipRest;
                    }

                    if (_hips != null && _hipPositionTaken)
                    {
                        _hips.localPosition = _hipRestPosition;
                    }

                    _engaged = false;
                    _hasHipDirection = false;
                    _hasSmoothCamera = false;
                    _spineSmoothTaken = false;
                    _hipMoved = false;
                    _gaitPhase = 0f;
                    _gaitWeight = 0f;
                    _gaitSpeed = 0f;
                    _gaitMove = Vector3.zero;
                }

                return;
            }

            if (!_engaged)
            {
                Take(_left);
                Take(_right);
                TakeFloor();
                _engaged = true;
            }

            // 腰の向きと位置を合わせてから胴と脚を合わせる（後から腰を動かすと、合わせた足がずれる）
            UpdatePitch(frame, received);
            ApplyHipPose(frame);
            Vector3 previousWalk = _walkOffset;
            ApplyWalk(frame, received);
            UpdateGait(previousWalk);
            ApplySpine(frame, received, mirror);
            Apply(_left);
            Apply(_right);
            ApplyGait(_left, true);
            ApplyGait(_right, false);

            // 脚も歩行アニメも止まっていれば待機ポーズへ戻す
            if (!HasWeight(_left) && !HasWeight(_right) && _gaitWeight <= 0f)
            {
                Restore(_left);
                Restore(_right);
            }
        }

        private static bool HasWeight(Leg leg)
        {
            return leg != null && leg.Weight > 0f;
        }

        private void UpdateLeg(Leg leg, LegTrackingData data, bool received, bool fresh, float now)
        {
            if (leg == null)
            {
                return;
            }

            // 全身のスムージングが高いほど、脚の点を遅く寄せる
            leg.Path.SmoothTimeFloor = Mathf.Max(
                MotionSmoothingLevels.ArmSmoothTimeFloor(_settings.trackingSmoothing), BodySmoothSeconds());

            // 脚の可視度は取得と解放で閾値を分ける（腕の判定は変えない）
            bool rawVisible = false;
            if (received)
            {
                leg.HipVisible = VisibilityHysteresis.Next(leg.HipVisible, data.HipVisibility);
                leg.KneeVisible = VisibilityHysteresis.Next(leg.KneeVisible, data.KneeVisibility);
                leg.AnkleVisible = VisibilityHysteresis.Next(leg.AnkleVisible, data.AnkleVisibility);
                leg.FootVisible = VisibilityHysteresis.Next(leg.FootVisible, data.FootVisibility);
                leg.HeelVisible = VisibilityHysteresis.Next(leg.HeelVisible, data.HeelVisibility);
                rawVisible = leg.HipVisible && leg.KneeVisible && leg.AnkleVisible;
            }
            else
            {
                leg.HipVisible = false;
                leg.KneeVisible = false;
                leg.AnkleVisible = false;
                leg.FootVisible = false;
                leg.HeelVisible = false;
            }

            // 座り配信では膝・足首が隠れ続けるので、暴れた推定を出さない
            bool sitting = received && (!leg.KneeVisible || !leg.AnkleVisible);
            if (sitting)
            {
                leg.HiddenSeconds += Time.deltaTime;
            }
            else
            {
                leg.HiddenSeconds = 0f;
            }

            bool visible = rawVisible && leg.HiddenSeconds < SitSeconds;
            if (visible)
            {
                leg.HeldVisible = true;
                leg.LostSeconds = 0f;
            }
            else if (leg.HeldVisible)
            {
                // 見失い直後は最後の姿勢を短時間残す
                leg.LostSeconds += Time.deltaTime;
                if (leg.LostSeconds >= HoldLostSeconds)
                {
                    leg.HeldVisible = false;
                }
            }

            bool hasLeg = leg.HeldVisible;
            bool hasRawFoot = hasLeg && visible && leg.FootVisible && leg.HeelVisible;
            if (visible)
            {
                if (fresh || !leg.Path.HasValue)
                {
                    leg.Sample[KneeSample] = ToAvatar(data.Knee - data.Hip);
                    leg.Sample[AnkleSample] = ToAvatar(data.Ankle - data.Hip);

                    // かかとや足先が隠れたフレームは、最後の足の方向を維持する（ゼロへ寄せて回さない）
                    if (hasRawFoot)
                    {
                        leg.Sample[FootSample] = ToAvatar(data.Foot - data.Ankle);
                        leg.Sample[HeelSample] = ToAvatar(data.Heel - data.Ankle);
                    }
                    else if (leg.Path.HasValue)
                    {
                        leg.Sample[FootSample] = leg.Path.Current[FootSample];
                        leg.Sample[HeelSample] = leg.Path.Current[HeelSample];
                    }

                    leg.Path.Push(leg.Sample, now);
                }

                leg.Path.Update(now);
                leg.KneeFromHip = leg.Path.Current[KneeSample];
                leg.AnkleFromHip = leg.Path.Current[AnkleSample];
                leg.FootFromAnkle = leg.Path.Current[FootSample];
                leg.HeelFromAnkle = leg.Path.Current[HeelSample];
                Vector3 knee = leg.KneeFromHip;
                Vector3 ankle = leg.AnkleFromHip;
                float length = knee.magnitude + (ankle - knee).magnitude;
                leg.TrackedLength = leg.TrackedLength > 0f
                    ? Mathf.Lerp(leg.TrackedLength, length, 1f - Mathf.Exp(-Time.deltaTime / LengthSmoothSeconds))
                    : length;
            }
            else if (!hasLeg)
            {
                // 保持が終わったら平滑化を捨てる（消えるまでのフェードで脚を畳まない）
                leg.Path.Reset();
            }
            else if (leg.Path.HasValue)
            {
                // 保持中は最後の平滑値を使い続ける
                leg.Path.Update(now);
                leg.KneeFromHip = leg.Path.Current[KneeSample];
                leg.AnkleFromHip = leg.Path.Current[AnkleSample];
                leg.FootFromAnkle = leg.Path.Current[FootSample];
                leg.HeelFromAnkle = leg.Path.Current[HeelSample];
            }

            float fade = Time.deltaTime / FadeSeconds;
            leg.Weight = Mathf.MoveTowards(leg.Weight, hasLeg ? 1f : 0f, fade);
            leg.FootWeight = Mathf.MoveTowards(leg.FootWeight, hasRawFoot || (hasLeg && !visible) ? 1f : 0f, fade);
            if (!hasLeg)
            {
                leg.Planted = false;
                leg.HasLastAnkle = false;
            }
        }

        private void UpdateHips(
            LegTrackingData left, LegTrackingData right, BodyTrackingFrame frame, bool received, bool fresh, float now)
        {
            // 全身のスムージングが高いほど、腰の線を遅く寄せる
            _hipLine.SmoothTimeFloor = Mathf.Max(
                MotionSmoothingLevels.ArmSmoothTimeFloor(_settings.trackingSmoothing), BodySmoothSeconds());
            // 脚が隠れていても、両腰が見えていれば向きは取る
            bool both = received && _left != null && _right != null && _left.HipVisible && _right.HipVisible;
            if (both)
            {
                if (fresh || !_hipLine.HasValue)
                {
                    _hipSample[0] = ToAvatar(right.Hip - left.Hip);
                    _hipLine.Push(_hipSample, now);
                }

                _hipLine.Update(now);
                _hipDirection = _hipLine.Current[0];
                _hasHipDirection = true;
            }
            else
            {
                _hipLine.Reset();
            }

            _hipWeight = Mathf.MoveTowards(_hipWeight, both ? 1f : 0f, Time.deltaTime / FadeSeconds);

            // 肩が無いときは pitch を 0 に戻す
            if (!both || !frame.Left.HasShoulder || !frame.Right.HasShoulder)
            {
                _hipPitchDegrees = Mathf.MoveTowards(_hipPitchDegrees, 0f, 90f * Time.deltaTime);
            }
        }

        private Vector3 ToAvatar(Vector3 cameraVector)
        {
            return TrackingMath.ToAvatar(cameraVector, _settings.BodyMirror, _settings.TrackingTiltCorrection);
        }

        private void Take(Leg leg)
        {
            if (leg == null)
            {
                return;
            }

            leg.UpperRest = leg.Upper.localRotation;
            leg.LowerRest = leg.Lower.localRotation;
            leg.FootRest = leg.Foot.localRotation;
            CaptureFootAxes(leg);
        }

        private void TakeFloor()
        {
            // 立位の足の低い方を床とする
            float left = _left != null ? _left.Foot.position.y : float.PositiveInfinity;
            float right = _right != null ? _right.Foot.position.y : float.PositiveInfinity;
            _floorY = Mathf.Min(left, right);
            _floorTaken = true;
        }

        private void CaptureFootAxes(Leg leg)
        {
            // つま先ボーン、無ければ足の子のうち一番遠い点、それも無ければアバターの前方
            Vector3 toeWorld = leg.Toes != null ? leg.Toes.position - leg.Foot.position : Vector3.zero;
            if (toeWorld.sqrMagnitude < 1e-8f)
            {
                toeWorld = FurthestChildOffset(leg.Foot);
            }

            if (toeWorld.sqrMagnitude < 1e-8f)
            {
                toeWorld = transform.forward;
            }

            // 待機ポーズで足の甲が向いている方向（アバターの上を、つま先方向に垂直な成分だけ残す）
            Vector3 upWorld = Vector3.ProjectOnPlane(transform.up, toeWorld);
            if (upWorld.sqrMagnitude < 1e-8f)
            {
                leg.HasFootAxes = false;
                return;
            }

            leg.ToeLocal = leg.Foot.InverseTransformDirection(toeWorld.normalized);
            leg.UpLocal = leg.Foot.InverseTransformDirection(upWorld.normalized);
            leg.HasFootAxes = true;
        }

        private static Vector3 FurthestChildOffset(Transform bone)
        {
            Vector3 best = Vector3.zero;
            float bestDistance = 0f;
            for (int i = 0; i < bone.childCount; i++)
            {
                Vector3 offset = bone.GetChild(i).position - bone.position;
                float distance = offset.sqrMagnitude;
                if (distance > bestDistance)
                {
                    bestDistance = distance;
                    best = offset;
                }
            }

            return best;
        }

        private static void Restore(Leg leg)
        {
            if (leg == null)
            {
                return;
            }

            leg.Upper.localRotation = leg.UpperRest;
            leg.Lower.localRotation = leg.LowerRest;
            leg.Foot.localRotation = leg.FootRest;
        }

        private void RestoreSpine()
        {
            RestoreBone(_spine, _spineRest);
            RestoreBone(_chest, _chestRest);
            RestoreBone(_upperChest, _upperChestRest);
        }

        private static void RestoreBone(Transform bone, Quaternion rest)
        {
            if (bone != null)
            {
                bone.localRotation = rest;
            }
        }

        private void Apply(Leg leg)
        {
            if (leg == null || leg.Weight <= 0f)
            {
                return;
            }

            Restore(leg);
            Vector3 knee = leg.KneeFromHip;
            Vector3 ankle = leg.AnkleFromHip;
            float upperLength = Vector3.Distance(leg.Upper.position, leg.Lower.position);
            float lowerLength = Vector3.Distance(leg.Lower.position, leg.Foot.position);
            if (upperLength < 1e-4f || lowerLength < 1e-4f || leg.TrackedLength <= 0f)
            {
                return;
            }

            // 本人の脚の長さに対するアバターの脚の長さの比で、足首の目標を置く
            Quaternion root = transform.rotation;
            float scale = (upperLength + lowerLength) / Mathf.Max(leg.TrackedLength, MinTrackedLegLength);
            Vector3 target = leg.Upper.position + root * (ankle * scale);

            // 床より下へは出さない
            if (_floorTaken)
            {
                target = FootGrounding.ClampAboveFloor(target, _floorY);
            }

            // 接地中は水平位置を固定して滑りを止める
            float speed = 0f;
            if (leg.HasLastAnkle && Time.deltaTime > 1e-5f)
            {
                speed = Vector3.Distance(target, leg.LastAnkle) / Time.deltaTime;
            }

            float height = _floorTaken ? target.y - _floorY : 0f;
            bool planted = FootGrounding.IsPlanted(leg.Planted, speed, height);
            if (planted)
            {
                if (!leg.Planted)
                {
                    leg.PlantedPosition = target;
                }

                target = FootGrounding.LockHorizontal(target, leg.PlantedPosition);
                target = FootGrounding.ClampAboveFloor(target, _floorY);
            }

            leg.Planted = planted;
            leg.LastAnkle = target;
            leg.HasLastAnkle = true;

            Vector3 bend = root * ArmIk.BendDirection(knee, ankle);
            Quaternion upperRest = leg.Upper.localRotation;
            Quaternion lowerRest = leg.Lower.localRotation;
            Quaternion footRest = leg.Foot.localRotation;

            // かかとが無いときは、膝を曲げる前の足の向き（待機ポーズ）を残す
            Quaternion plantedRot = leg.Foot.rotation;
            FootPlanter.Solve(leg.Upper, leg.Lower, leg.Foot, target, bend);
            Quaternion result = plantedRot;
            if (leg.FootWeight > 0f && leg.HasFootAxes && TryAimFoot(leg, root, plantedRot, out Quaternion aimed))
            {
                result = Quaternion.Slerp(plantedRot, aimed, leg.FootWeight);
            }

            // かかと・足先が床下なら、足の向きを少し起こして沈みを抑える
            if (_floorTaken && leg.Foot.position.y < _floorY)
            {
                result = Quaternion.FromToRotation(leg.Foot.up, Vector3.up) * result;
            }

            leg.Foot.rotation = result;

            // 映り始め・消え際は待機ポーズとの間を混ぜる
            leg.Upper.localRotation = Quaternion.Slerp(upperRest, leg.Upper.localRotation, leg.Weight);
            leg.Lower.localRotation = Quaternion.Slerp(lowerRest, leg.Lower.localRotation, leg.Weight);
            leg.Foot.localRotation = Quaternion.Slerp(footRest, leg.Foot.localRotation, leg.Weight);
        }

        private static bool TryAimFoot(Leg leg, Quaternion root, Quaternion planted, out Quaternion aimed)
        {
            // 足首を原点にした生データの足先・かかと。かかと→足先が前後、足首側が甲
            Vector3 heel = root * leg.HeelFromAnkle;
            Vector3 toe = root * leg.FootFromAnkle;
            Vector3 along = toe - heel;
            Vector3 soleUp = Vector3.ProjectOnPlane(-heel, along);
            Vector3 restToe = planted * leg.ToeLocal;
            Vector3 restUp = planted * leg.UpLocal;
            aimed = planted;
            if (!TryFootFrame(along, soleUp, out Quaternion target) || !TryFootFrame(restToe, restUp, out Quaternion rest))
            {
                return false;
            }

            aimed = target * Quaternion.Inverse(rest) * planted;
            return true;
        }

        private static bool TryFootFrame(Vector3 forward, Vector3 up, out Quaternion frame)
        {
            // 前後が潰れている・甲の方向が前後と重なるときは足の向きを決めない
            Vector3 flatUp = Vector3.ProjectOnPlane(up, forward);
            if (forward.sqrMagnitude < MinFootLength * MinFootLength || flatUp.sqrMagnitude < 1e-8f)
            {
                frame = Quaternion.identity;
                return false;
            }

            frame = Quaternion.LookRotation(forward, flatUp);
            return true;
        }

        private void ApplyHipPose(BodyTrackingFrame frame)
        {
            if (_hips == null)
            {
                return;
            }

            // 待機ポーズの腰を一度だけ覚える（毎フレームここに戻してから向きを足す）
            if (!_hipRestTaken)
            {
                _hipRest = _hips.localRotation;
                _hipRestTaken = true;
            }

            _hips.localRotation = _hipRest;
            if (_hipWeight <= 0f || !_hasHipDirection)
            {
                _hipYawDegrees = 0f;
                _hipRollDegrees = 0f;
                return;
            }

            if (!HipPose.TryGetYawRoll(_hipDirection, out float rawYaw, out float rawRoll))
            {
                _hipYawDegrees = 0f;
                _hipRollDegrees = 0f;
                return;
            }

            // 画面端では、カメラを向いていても視線の分だけ横を向いて見える
            if (frame.HasRoot)
            {
                rawYaw = LensCorrection.CorrectYaw(
                    rawYaw, frame.RootImageX, _settings.trackingLensFov, _settings.BodyMirror);
            }

            if (!_hipCalibrated)
            {
                _hipNeutralYaw = rawYaw;
                _hipNeutralRoll = rawRoll;
                _hipCalibrated = true;
            }

            float strength = Mathf.Clamp01(_settings.trackingHipTilt);
            float targetYaw = Mathf.DeltaAngle(_hipNeutralYaw, rawYaw) * _hipWeight;
            float targetRoll = Mathf.DeltaAngle(_hipNeutralRoll, rawRoll) * _hipWeight;
            float seconds = BodySmoothSeconds();
            if (seconds <= 0f)
            {
                // なしのときは届いた向きへすぐ合わせる
                _hipYawDegrees = targetYaw;
                _hipRollDegrees = targetRoll;
            }
            else
            {
                // 高いほど腰の向きを遅く寄せて揺れを抑える
                float blend = 1f - Mathf.Exp(-Time.deltaTime / seconds);
                _hipYawDegrees = Mathf.LerpAngle(_hipYawDegrees, targetYaw, blend);
                _hipRollDegrees = Mathf.LerpAngle(_hipRollDegrees, targetRoll, blend);
            }
            Quaternion pose = HipPose.ToRotation(_hipYawDegrees, _hipRollDegrees, _hipPitchDegrees, strength);
            Quaternion root = transform.rotation;
            _hips.rotation = root * pose * Quaternion.Inverse(root) * _hips.rotation;
        }

        private void ApplyWalk(BodyTrackingFrame frame, bool received)
        {
            if (_hips == null)
            {
                return;
            }

            // 待機ポーズの腰の位置を一度だけ覚える
            if (!_hipPositionTaken)
            {
                _hipRestPosition = _hips.localPosition;
                _hipPositionTaken = true;
            }

            Vector3 camera = Vector3.zero;
            bool canMove = received && frame.HasRoot
                && RoomRoot.TryCameraPosition(
                    frame.RootImageX, frame.RootImageY, frame.RootImageWidth, frame.RootWorldWidth,
                    frame.ImageAspect, _settings.trackingLensFov, out camera);
            if (!canMove)
            {
                // 受信が止まったら歩き位置を戻す。root が一瞬欠けただけなら直前の位置を残す
                _rootMissing = true;
                if (!received)
                {
                    _walkOffset = Vector3.zero;
                    _hasLastRootCamera = false;
                    _hasSmoothCamera = false;
                    _rootMissing = false;
                    if (_hipMoved)
                    {
                        _hips.localPosition = _hipRestPosition;
                        _hipMoved = false;
                    }
                }

                return;
            }

            // 高いほど部屋位置を遅く寄せる。なしのときは届いた位置のまま
            camera = SmoothCamera(camera);

            // 最初に映った場所を開始位置にする（顔の向きのリセットで取り直す）
            if (!_walkCalibrated)
            {
                _walkNeutral = camera;
                _walkRootFromHips = frame.RootFromHips;
                _walkCalibrated = true;
            }
            else if (!_rootMissing && _hasLastRootCamera && frame.RootFromHips != _walkRootFromHips)
            {
                // 腰と肩と胸で原点が切り替わった分だけ開始位置をずらし、歩いた距離は残す
                _walkNeutral += camera - _lastRootCamera;
                _walkRootFromHips = frame.RootFromHips;
            }

            _rootMissing = false;
            _lastRootCamera = camera;
            _hasLastRootCamera = true;

            // 体を横に向けると肩幅が縮んで見える。その分は奥へ下がったことにしない
            float foreshorten = Mathf.Max(Mathf.Abs(Mathf.Cos(_hipYawDegrees * Mathf.Deg2Rad)), MinForeshorten);
            camera.z = _walkNeutral.z + (camera.z - _walkNeutral.z) / foreshorten;

            Vector3 delta = camera - _walkNeutral;
            Vector3 avatar = TrackingMath.ToAvatar(delta, _settings.BodyMirror, _settings.TrackingTiltCorrection);
            float move = Mathf.Clamp01(_settings.trackingHipMove);
            avatar *= move;

            // OFF のあいだは水平を固定し、しゃがみなどの上下だけ残す
            if (!_settings.trackingLegsWalk)
            {
                avatar.x = 0f;
                avatar.z = 0f;
            }

            avatar = RoomRoot.ClampOffset(avatar, MaxWalkDistance, MinHipY, MaxHipY);
            float blend = 1f - Mathf.Exp(-Time.deltaTime / WalkSmoothTime());
            Vector3 step = Vector3.Lerp(_walkOffset, avatar, blend) - _walkOffset;
            float maxStep = MaxWalkSpeed * Time.deltaTime;
            if (step.magnitude > maxStep)
            {
                step = step.normalized * maxStep;
            }

            _walkOffset += step;
            _hips.localPosition = _hipRestPosition;
            _hips.position += transform.rotation * _walkOffset;
            _hipMoved = _walkOffset.sqrMagnitude > 1e-8f;
        }

        private void UpdatePitch(BodyTrackingFrame frame, bool received)
        {
            // pitch は肩が取れたときだけ更新する
            if (!received || !frame.Left.HasShoulder || !frame.Right.HasShoulder)
            {
                return;
            }

            Vector3 hipCenter = (frame.LeftLeg.Hip + frame.RightLeg.Hip) * 0.5f;
            Vector3 shoulderCenter = (frame.Left.Shoulder + frame.Right.Shoulder) * 0.5f;
            Vector3 torso = ToAvatar(shoulderCenter - hipCenter);
            if (!HipPose.TryGetPitch(torso, out float rawPitch))
            {
                return;
            }

            // 最初の正面で pitch の基準を取る
            if (!_pitchCalibrated)
            {
                _hipNeutralPitch = rawPitch;
                _pitchCalibrated = true;
            }

            float target = Mathf.DeltaAngle(_hipNeutralPitch, rawPitch) * Mathf.Max(_hipWeight, 0f);
            // なしでも前傾は少し寄せる。高いほどさらに遅くする
            float pitchSeconds = Mathf.Max(0.08f, BodySmoothSeconds());
            _hipPitchDegrees = Mathf.Lerp(_hipPitchDegrees, target, 1f - Mathf.Exp(-Time.deltaTime / pitchSeconds));
        }

        private void ApplySpine(BodyTrackingFrame frame, bool received, bool mirror)
        {
            RestoreSpine();
            int count = SpineDistribute.Count(_spine, _chest, _upperChest);
            if (count <= 0)
            {
                return;
            }

            // 両肩が無ければ上半身の向きは求めない（足が無くても肩があれば続ける）
            if (!received || !TorsoPose.TryGetAngles(frame, mirror, _settings.TrackingTiltCorrection, out Vector2 shoulder))
            {
                return;
            }

            // 上半身も、画面端でカメラを向いた分の横向きを打ち消す
            if (frame.HasRoot)
            {
                shoulder.x = LensCorrection.CorrectYaw(
                    shoulder.x, frame.RootImageX, _settings.trackingLensFov, mirror);
            }

            Quaternion delta;
            if (_hipWeight > 0f)
            {
                // 腰が見えていれば、腰を基準にした肩との差を脊柱へ分ける
                Quaternion hip = HipPose.ToRotation(_hipYawDegrees, _hipRollDegrees, _hipPitchDegrees, 1f);
                Quaternion chest = TorsoPose.ToRotation(shoulder) * Quaternion.Euler(_hipPitchDegrees, 0f, 0f);
                delta = chest * Quaternion.Inverse(hip);
            }
            else
            {
                // 腰が無くても、最初に映った肩の向きを正面にして上半身を追う
                if (!_shoulderCalibrated)
                {
                    _shoulderNeutral = shoulder;
                    _shoulderCalibrated = true;
                }

                var relative = new Vector2(
                    Mathf.DeltaAngle(_shoulderNeutral.x, shoulder.x),
                    Mathf.DeltaAngle(_shoulderNeutral.y, shoulder.y));
                delta = TorsoPose.ToRotation(relative);
            }

            delta = SmoothSpine(delta);
            ApplySpineShare(_spine, delta, 0, count);
            ApplySpineShare(_chest, delta, _spine != null ? 1 : 0, count);
            int upperIndex = (_spine != null ? 1 : 0) + (_chest != null ? 1 : 0);
            ApplySpineShare(_upperChest, delta, upperIndex, count);
        }

        private float BodySmoothSeconds()
        {
            // なしは 0。高いほど表示が遅れてよいので、寄せる秒数を大きくする
            switch (_settings.trackingFullBodySmoothing)
            {
                case FullBodySmoothing.Low:
                    return 0.12f;
                case FullBodySmoothing.Medium:
                    return 0.22f;
                case FullBodySmoothing.High:
                    return 0.38f;
                case FullBodySmoothing.Highest:
                    return 0.60f;
                default:
                    return 0f;
            }
        }

        private float WalkSmoothTime()
        {
            // なしのときはこれまでの移動の寄せ方を残す
            float seconds = BodySmoothSeconds();
            return seconds > 0f ? Mathf.Max(WalkSmoothSeconds, seconds) : WalkSmoothSeconds;
        }

        private Vector3 SmoothCamera(Vector3 camera)
        {
            float seconds = BodySmoothSeconds();
            if (seconds <= 0f || !_hasSmoothCamera)
            {
                // なし、または取り直し直後は届いた位置から始める
                _smoothCamera = camera;
                _hasSmoothCamera = true;
                return camera;
            }

            // 高いほど部屋位置を遅く追う
            float blend = 1f - Mathf.Exp(-Time.deltaTime / seconds);
            _smoothCamera = Vector3.Lerp(_smoothCamera, camera, blend);
            return _smoothCamera;
        }

        private Quaternion SmoothSpine(Quaternion delta)
        {
            float seconds = BodySmoothSeconds();
            if (seconds <= 0f || !_spineSmoothTaken)
            {
                // なし、または最初の向きはそのまま使う
                _spineSmooth = delta;
                _spineSmoothTaken = true;
                return delta;
            }

            // 高いほど上半身の向きを遅く寄せる
            float blend = 1f - Mathf.Exp(-Time.deltaTime / seconds);
            _spineSmooth = Quaternion.Slerp(_spineSmooth, delta, blend);
            return _spineSmooth;
        }

        private void UpdateGait(Vector3 previousWalk)
        {
            // 水平に動いた速さで、脚が見えないときの歩行アニメの強さを決める
            float dt = Mathf.Max(Time.deltaTime, 1e-5f);
            Vector3 delta = _walkOffset - previousWalk;
            Vector3 flat = new Vector3(delta.x, 0f, delta.z);
            float speed = flat.magnitude / dt;
            _gaitSpeed = Mathf.Lerp(_gaitSpeed, speed, 1f - Mathf.Exp(-dt / 0.08f));
            if (flat.sqrMagnitude > 1e-8f)
            {
                // 足を振る向きは、今動いている方向に合わせる
                _gaitMove = Vector3.Lerp(_gaitMove, flat.normalized, 1f - Mathf.Exp(-dt / 0.08f));
            }

            bool stepping = _settings.trackingLegsWalk && !LegsVisible && _gaitSpeed >= WalkCycle.MinSpeed;
            _gaitWeight = Mathf.MoveTowards(_gaitWeight, stepping ? 1f : 0f, dt / FadeSeconds);
            if (_gaitWeight <= 0f)
            {
                return;
            }

            float legLength = AverageLegLength();
            float stride = Mathf.Max(legLength * WalkCycle.StridePerLeg, 0.25f);
            _gaitPhase = WalkCycle.Advance(_gaitPhase, _gaitSpeed * dt * _gaitWeight, stride);
        }

        private float AverageLegLength()
        {
            // 取れた脚の長さの平均。無ければ標準的な長さ
            float sum = 0f;
            int count = 0;
            if (_left != null)
            {
                sum += Vector3.Distance(_left.Upper.position, _left.Lower.position)
                    + Vector3.Distance(_left.Lower.position, _left.Foot.position);
                count++;
            }

            if (_right != null)
            {
                sum += Vector3.Distance(_right.Upper.position, _right.Lower.position)
                    + Vector3.Distance(_right.Lower.position, _right.Foot.position);
                count++;
            }

            return count > 0 ? sum / count : 0.8f;
        }

        private void ApplyGait(Leg leg, bool left)
        {
            // 脚が追従中、または歩行アニメが止まっているときは触らない
            if (leg == null || leg.Weight > 0f || _gaitWeight <= 0f)
            {
                return;
            }

            Restore(leg);
            float legLength = Vector3.Distance(leg.Upper.position, leg.Lower.position)
                + Vector3.Distance(leg.Lower.position, leg.Foot.position);
            float stride = Mathf.Max(legLength * WalkCycle.StridePerLeg, 0.25f);
            float lift = Mathf.Max(legLength * WalkCycle.LiftPerLeg, 0.04f);
            WalkCycle.Foot(_gaitPhase, left, stride, lift, out float forward, out float height);

            Vector3 direction = transform.rotation * _gaitMove;
            if (direction.sqrMagnitude < 1e-6f)
            {
                direction = transform.forward;
            }
            else
            {
                direction.Normalize();
            }

            Vector3 target = leg.Foot.position + direction * forward + Vector3.up * height;
            if (_floorTaken)
            {
                target = FootGrounding.ClampAboveFloor(target, _floorY);
            }

            Vector3 bend = direction;
            Quaternion upperRest = leg.Upper.localRotation;
            Quaternion lowerRest = leg.Lower.localRotation;
            Quaternion footRest = leg.Foot.localRotation;
            FootPlanter.Solve(leg.Upper, leg.Lower, leg.Foot, target, bend);

            // 映っていない脚は歩行アニメと待機ポーズを混ぜる
            leg.Upper.localRotation = Quaternion.Slerp(upperRest, leg.Upper.localRotation, _gaitWeight);
            leg.Lower.localRotation = Quaternion.Slerp(lowerRest, leg.Lower.localRotation, _gaitWeight);
            leg.Foot.localRotation = Quaternion.Slerp(footRest, leg.Foot.localRotation, _gaitWeight);
        }

        private void ApplySpineShare(Transform bone, Quaternion delta, int index, int count)
        {
            if (bone == null)
            {
                return;
            }

            Quaternion share = SpineDistribute.Share(delta, index, count);
            Quaternion root = transform.rotation;
            bone.rotation = root * share * Quaternion.Inverse(root) * bone.rotation;
        }
    }
}
