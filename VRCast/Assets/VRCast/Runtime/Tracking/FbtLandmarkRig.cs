using System;
using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    // One landmark -> avatar pose path for both the live view and generated .anim files.
    // All outputs are root-relative; only the consumer converts to actual transform/world space.
    internal sealed class FbtLandmarkRig
    {
        private readonly Transform[] _bones;
        internal Quaternion[] RestRotations { get; }
        private readonly Vector3[] _directions;
        private readonly FbtAvatarLandmarks _landmarks = new FbtAvatarLandmarks();
        private readonly FbtUpperLimb _hands;
        private readonly FbtTorsoMotion.Across _bindAcross;
        private readonly Vector3 _forward;
        private readonly Limb _leftArm, _rightArm, _leftLeg, _rightLeg;
        private MediaPipeFbtLocomotion.RootState _motion;
        private string _model;
        private bool _mirror, _solved;
        private Vector3 _lockOffset, _rootEstimate;
        private bool _hasRootEstimate;
        private int _frameId;
        private long _timestamp;
        private float _height;

        private readonly struct Segment
        {
            internal readonly HumanBodyBones Bone, Child;
            internal readonly string A, B;
            internal Segment(HumanBodyBones bone, HumanBodyBones child, string a, string b)
            { Bone = bone; Child = child; A = a; B = b; }
        }

        private static readonly Segment[] Torso =
        {
            new Segment(HumanBodyBones.Hips, HumanBodyBones.Spine, "hips", "spine"),
            new Segment(HumanBodyBones.Spine, HumanBodyBones.Chest, "spine", "chest"),
            new Segment(HumanBodyBones.Chest, HumanBodyBones.UpperChest, "chest", "upper_chest"),
            new Segment(HumanBodyBones.UpperChest, HumanBodyBones.Neck, "upper_chest", "neck"),
            new Segment(HumanBodyBones.LeftShoulder, HumanBodyBones.LeftUpperArm, "upper_chest", "left_shoulder"),
            new Segment(HumanBodyBones.RightShoulder, HumanBodyBones.RightUpperArm, "upper_chest", "right_shoulder")
        };
        private static readonly Segment[] LeftHand = HandSegments(true), RightHand = HandSegments(false);

        private static Segment[] HandSegments(bool left)
        {
            string s = left ? "left_" : "right_";
            var hand = new List<Segment> { new Segment(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand,
                left ? HumanBodyBones.LeftMiddleProximal : HumanBodyBones.RightMiddleProximal, s + "lower_arm", s + "middle_proximal") };
            int i = (int)(left ? HumanBodyBones.LeftThumbProximal : HumanBodyBones.RightThumbProximal);
            foreach (string digit in new[] { "thumb", "index", "middle", "ring", "little" })
            {
                string p = s + digit;
                hand.Add(new Segment((HumanBodyBones)i, (HumanBodyBones)(i + 1), p + "_proximal", p + "_intermediate"));
                hand.Add(new Segment((HumanBodyBones)(i + 1), (HumanBodyBones)(i + 2), p + "_intermediate", p + "_distal"));
                hand.Add(new Segment((HumanBodyBones)(i + 2), HumanBodyBones.LastBone, p + "_distal", p + "_tip"));
                i += 3;
            }
            return hand.ToArray();
        }

        private sealed class Limb
        {
            internal readonly int Upper, Lower, End;
            internal readonly string A, B, C, Toe;
            internal readonly bool Leg;
            internal readonly Vector3 BindUpper, BindFoot, HipToUpper, UpperToLower, LowerToEnd;
            internal readonly float MinReach, MaxReach;
            internal Vector3 Plant;
            internal bool Planted;
            internal readonly FbtLimbChain Chain;
            internal Quaternion LastFoot;
            internal double ToeAt = double.NegativeInfinity;

            internal void Reset()
            {
                Chain.Reset();
                Planted = false;
                ToeAt = double.NegativeInfinity;
            }

            internal Limb(Transform root, Transform[] bones, Vector3 forward, bool left, bool leg)
            {
                string s = left ? "left_" : "right_";
                Leg = leg;
                Upper = (int)(leg ? (left ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg)
                    : (left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm));
                Lower = (int)(leg ? (left ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg)
                    : (left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm));
                End = (int)(leg ? (left ? HumanBodyBones.LeftFoot : HumanBodyBones.RightFoot)
                    : (left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand));
                A = s + (leg ? "upper_leg" : "shoulder");
                B = s + (leg ? "lower_leg" : "upper_arm");
                C = s + (leg ? "foot" : "lower_arm");
                Toe = s + "toes";
                Vector3 u = Offset(root, bones[Upper], bones[Lower]);
                Vector3 l = Offset(root, bones[Lower], bones[End]);
                BindUpper = u.normalized;
                HipToUpper = bones[Upper] != null && bones[(int)HumanBodyBones.Hips] != null
                    ? root.InverseTransformVector(bones[Upper].position - bones[(int)HumanBodyBones.Hips].position) : Vector3.zero;
                UpperToLower = bones[Upper] != null && bones[Lower] != null
                    ? root.InverseTransformVector(bones[Lower].position - bones[Upper].position) : Vector3.zero;
                LowerToEnd = bones[Lower] != null && bones[End] != null
                    ? root.InverseTransformVector(bones[End].position - bones[Lower].position) : Vector3.zero;
                float a = UpperToLower.magnitude, b = LowerToEnd.magnitude;
                MinReach = Mathf.Sqrt(Mathf.Max(0f, a*a+b*b+2f*a*b*Mathf.Cos(155f*Mathf.Deg2Rad)));
                MaxReach = a+b;
                Chain = new FbtLimbChain(u, l, forward, leg);
                if (leg)
                {
                    Vector3 foot = Offset(root, bones[End], bones[(int)(left ? HumanBodyBones.LeftToes : HumanBodyBones.RightToes)]);
                    // No optional toe bone: don't use knee -> ankle (down) as the bind toe direction.
                    BindFoot = foot.sqrMagnitude > 1e-8f ? foot.normalized : (forward - .30f * Vector3.up).normalized;
                }
            }
        }

        internal FbtLandmarkRig(Transform root, Transform[] bones)
        {
            _bones = bones;
            RestRotations = new Quaternion[bones.Length];
            _directions = new Vector3[bones.Length];
            for (int i = 0; i < bones.Length; ++i)
                RestRotations[i] = bones[i] != null ? Quaternion.Inverse(root.rotation) * bones[i].rotation : Quaternion.identity;
            BindDirections(root, Torso);
            BindDirections(root, LeftHand);
            BindDirections(root, RightHand);
            _bindAcross = FbtTorsoMotion.Bind(root, bones);
            Vector3 forward = Vector3.Cross(_bindAcross.Pelvis, Vector3.up);
            _forward = forward.sqrMagnitude > 1e-8f ? forward.normalized : Vector3.forward;
            _hands = new FbtUpperLimb(root, bones);
            _leftArm = new Limb(root, bones, _forward, true, false);
            _rightArm = new Limb(root, bones, _forward, false, false);
            _leftLeg = new Limb(root, bones, _forward, true, true);
            _rightLeg = new Limb(root, bones, _forward, false, true);
        }

        private static Vector3 Offset(Transform root, Transform a, Transform b)
        {
            return a != null && b != null ? root.InverseTransformDirection(b.position - a.position) : Vector3.zero;
        }

        private void BindDirections(Transform root, Segment[] segments)
        {
            foreach (Segment s in segments)
            {
                int i = (int)s.Bone;
                Transform start = _bones[i];
                if (start == null) continue;
                Vector3 d = s.Child == HumanBodyBones.LastBone ? Vector3.zero : Offset(root, start, _bones[(int)s.Child]);
                if (d.sqrMagnitude < 1e-8f)
                {
                    int p = HumanoidRetarget.Parent[i];
                    while (p >= 0 && _bones[p] == null) p = HumanoidRetarget.Parent[p];
                    d = p >= 0 ? Offset(root, _bones[p], start) : Vector3.up;
                }
                _directions[i] = d.normalized;
            }
        }

        internal void Reset()
        {
            _leftArm.Reset(); _rightArm.Reset(); _leftLeg.Reset(); _rightLeg.Reset();
            _motion = default;
            _lockOffset = Vector3.zero;
            _hasRootEstimate = false;
            _model = null;
        }

        internal void Solve(FbtFrame frame, bool bodyMirror, float userHeight, bool standWhenFeetHidden,
            Quaternion[] rootRotations, bool[] driven, out Vector3 hipOffset, out bool hasHipOffset)
        {
            Array.Clear(driven, 0, driven.Length);
            hipOffset = Vector3.zero; hasHipOffset = false;
            if (frame == null || !frame.SkeletonOk || !FbtPacket.IsLandmarkModel(frame.Model)) { Reset(); return; }
            if (_model != frame.Model || _solved != frame.HumanPoseSolved || _mirror != bodyMirror || _frameId > frame.FrameId ||
                frame.TimestampNs < _timestamp || frame.TimestampNs - _timestamp > 3000000000L || _height != userHeight) Reset();
            float dt = _model == null ? 0f : Mathf.Clamp((frame.TimestampNs - _timestamp) * 1e-9f, 0f, .5f);
            _solved = frame.HumanPoseSolved; _model = frame.Model; _mirror = bodyMirror; _frameId = frame.FrameId; _timestamp = frame.TimestampNs; _height = userHeight;
            _landmarks.Read(frame, bodyMirror);
            var points = _landmarks.Points;
            var pixels = _landmarks.Pixels;
            var across = FbtTorsoMotion.Measure(points);
            double time = frame.TimestampNs > 0 ? frame.TimestampNs * 1e-9 : frame.FrameId / 30.0;
            float torso = FbtAxes.TryLandmarkOffset("hips", "upper_chest", points, out Vector3 trunk) ? trunk.magnitude : 0f;

            SolveSegments(Torso, across, rootRotations, driven);
            bool leftHand = SolveLimb(_leftArm, frame, time, torso, false, rootRotations, driven);
            bool rightHand = SolveLimb(_rightArm, frame, time, torso, false, rootRotations, driven);
            bool leftFoot = SolveLimb(_leftLeg, frame, time, torso, standWhenFeetHidden, rootRotations, driven);
            bool rightFoot = SolveLimb(_rightLeg, frame, time, torso, standWhenFeetHidden, rootRotations, driven);
            if (leftHand) SolveSegments(LeftHand, across, rootRotations, driven);
            if (rightHand) SolveSegments(RightHand, across, rootRotations, driven);

            // Only a credible ankle can be a support/depth anchor. Raw frame/overlay are never edited.
            if (!leftFoot || (_solved && !(bodyMirror ? frame.RightFootContact : frame.LeftFootContact))) pixels.Remove(_leftLeg.C);
            if (!rightFoot || (_solved && !(bodyMirror ? frame.LeftFootContact : frame.RightFootContact))) pixels.Remove(_rightLeg.C);
            bool head = pixels.TryGetValue("head", out Vector2 headPixel);
            bool hip = pixels.TryGetValue("hips", out Vector2 hipPixel);
            bool left = pixels.TryGetValue(_leftLeg.C, out Vector2 l);
            bool right = pixels.TryGetValue(_rightLeg.C, out Vector2 r);
            float h = MediaPipeFbtLocomotion.EstimateBodyPixelHeight(head, headPixel, hip, hipPixel, left, l, right, r, frame.InputHeight);
            hasHipOffset = MediaPipeFbtLocomotion.TryOffset(ref _motion, points, pixels, frame.InputHeight, h, userHeight, out hipOffset);
            if (!_solved) return;
            // Loss of pelvis UV is not a teleport to bind position.
            hasHipOffset |= _motion.MetresPerPixel > 0f;
            if (!hasHipOffset) return;
            // Root translation is derived from raw image pixels, not the filtered hip-relative
            // actor skeleton. Filter this ONE observable translation before the support solve.
            if (!_hasRootEstimate) _rootEstimate = hipOffset;
            else
            {
                float rate = Mathf.Lerp(6f, 75f, Mathf.InverseLerp(.002f, .07f, (hipOffset - _rootEstimate).magnitude));
                _rootEstimate = Vector3.Lerp(_rootEstimate, hipOffset, 1f - Mathf.Exp(-dt * rate));
            }
            _hasRootEstimate = true;
            hipOffset = _rootEstimate;
            Vector3 sum = Vector3.zero;
            int count = 0;
            Plant(_leftLeg, leftFoot && (bodyMirror ? frame.RightFootContact : frame.LeftFootContact),
                hipOffset, rootRotations, driven, ref sum, ref count);
            Plant(_rightLeg, rightFoot && (bodyMirror ? frame.LeftFootContact : frame.RightFootContact),
                hipOffset, rootRotations, driven, ref sum, ref count);
            // Average any support-leg reach deficits instead of shifting for every foot wobble. Limit translation
            // for an implausibly proportioned avatar or a monocular contact misclassification.
            Vector3 target = count > 0 ? Vector3.ClampMagnitude(sum / count, .25f) : Vector3.zero;
            _lockOffset = Vector3.Lerp(_lockOffset, target, 1f - Mathf.Exp(-(count == 0 ? 8f : 11f) * dt));
            hipOffset += _lockOffset;
            // A root-only correction cannot simultaneously pin two differently proportioned
            // avatar legs. Solve the remaining error on each planted chain in its bend plane.
            PinAnkle(_leftLeg, hipOffset, rootRotations, driven);
            PinAnkle(_rightLeg, hipOffset, rootRotations, driven);
        }

        private void Plant(Limb leg, bool contact, Vector3 rootOffset, Quaternion[] rotations, bool[] driven,
            ref Vector3 sum, ref int count)
        {
            if (!contact || !driven[leg.Upper] || !driven[leg.Lower]) { leg.Planted = false; return; }
            int hip = (int)HumanBodyBones.Hips;
            Quaternion delta = driven[hip] ? rotations[hip] * Quaternion.Inverse(RestRotations[hip]) : Quaternion.identity;
            Vector3 ankle = rootOffset + delta * leg.HipToUpper
                + (rotations[leg.Upper] * Quaternion.Inverse(RestRotations[leg.Upper])) * leg.UpperToLower
                + (rotations[leg.Lower] * Quaternion.Inverse(RestRotations[leg.Lower])) * leg.LowerToEnd;
            if (!leg.Planted) { leg.Plant = ankle + _lockOffset; leg.Planted = true; }
            // Preserve measured pelvis movement when IK can reach the planted foot. Only
            // infeasible reach should translate the whole avatar (which would also shake
            // an otherwise stationary hand while the camera estimates a knee).
            Vector3 reach = leg.Plant - (rootOffset + delta * leg.HipToUpper);
            float length = reach.magnitude;
            if (length > leg.MaxReach || length < leg.MinReach)
            {
                sum += (length - Mathf.Clamp(length,leg.MinReach,leg.MaxReach)) * reach.normalized;
                count++;
            }
        }

        private void PinAnkle(Limb leg, Vector3 rootOffset, Quaternion[] rotations, bool[] driven)
        {
            if (!leg.Planted) return;
            int hip = (int)HumanBodyBones.Hips;
            Quaternion pelvis = driven[hip] ? rotations[hip] * Quaternion.Inverse(RestRotations[hip]) : Quaternion.identity;
            Quaternion upper = rotations[leg.Upper] * Quaternion.Inverse(RestRotations[leg.Upper]);
            Quaternion lower = rotations[leg.Lower] * Quaternion.Inverse(RestRotations[leg.Lower]);
            Vector3 u = upper * leg.UpperToLower, l = lower * leg.LowerToEnd;
            Vector3 target = leg.Plant - rootOffset - pelvis * leg.HipToUpper;
            float a = u.magnitude, b = l.magnitude;
            if (a < .001f || b < .001f || target.sqrMagnitude < 1e-6f) return;
            Vector3 axis = target.normalized;
            float reach = Mathf.Clamp(target.magnitude, Mathf.Max(.001f, leg.MinReach), leg.MaxReach);
            float along = Mathf.Clamp((a*a-b*b+reach*reach)/(2f*reach),-a,a);
            Vector3 pole = Vector3.ProjectOnPlane(u, axis);
            // A noisy almost-straight knee is not a new bend-plane observation.
            Vector3 forward = Vector3.ProjectOnPlane(pelvis * _forward, axis);
            if (pole.sqrMagnitude < .0004f && forward.sqrMagnitude > .01f) pole = forward;
            if (pole.sqrMagnitude < 1e-8f) return;
            Vector3 knee = axis * along + pole.normalized * Mathf.Sqrt(Mathf.Max(0f, a*a-along*along));
            rotations[leg.Upper] = Quaternion.FromToRotation(u,knee) * rotations[leg.Upper];
            rotations[leg.Lower] = Quaternion.FromToRotation(l,axis*reach-knee) * rotations[leg.Lower];
        }

        private void SolveSegments(Segment[] segments, FbtTorsoMotion.Across across, Quaternion[] rotations, bool[] driven)
        {
            foreach (Segment s in segments)
            {
                int i = (int)s.Bone;
                Vector3 rest = _directions[i];
                if (rest.sqrMagnitude < 1e-8f || !FbtAxes.TryLandmarkOffset(s.A, s.B, _landmarks.Points, out Vector3 d)) continue;
                if (!_hands.TrySolve(s.Bone, rest, d.normalized, rotations, driven,
                    RestRotations, _landmarks.Points, out rotations[i]))
                {
                    rotations[i] = (FbtTorsoMotion.TrySolve(s.Bone, _bindAcross, across, rest, d.normalized, out Quaternion delta)
                        ? delta : Quaternion.FromToRotation(rest, d)) * RestRotations[i];
                }
                driven[i] = true;
            }
        }

        private bool InFrame(string role, FbtFrame frame)
        {
            // A legacy pose may have valid metric positions but no UV. It can orient a
            // segment, not anchor root motion. An explicitly off-image UV is not evidence.
            if (!_landmarks.Pixels.TryGetValue(role, out Vector2 p)) return _landmarks.Points.ContainsKey(role);
            return (frame.InputWidth <= 0 || (p.x >= 0 && p.x < frame.InputWidth))
                && (frame.InputHeight <= 0 || (p.y >= 0 && p.y < frame.InputHeight));
        }

        private Quaternion ParentDelta(int bone, Quaternion[] targets, bool[] driven)
        {
            int p = HumanoidRetarget.Parent[bone];
            while (p >= 0 && !driven[p]) p = HumanoidRetarget.Parent[p];
            return p >= 0 ? targets[p] * Quaternion.Inverse(RestRotations[p]) : Quaternion.identity;
        }

        private bool SolveLimb(Limb limb, FbtFrame frame, double time, float torso, bool stand,
            Quaternion[] rotations, bool[] driven)
        {
            if (_bones[limb.Upper] == null || _bones[limb.Lower] == null || _bones[limb.End] == null) return false;
            bool a = InFrame(limb.A, frame), b = InFrame(limb.B, frame), c = InFrame(limb.C, frame);
            Vector3 u = Vector3.zero, l = Vector3.zero, end = Vector3.zero;
            if (a && b) FbtAxes.TryLandmarkOffset(limb.A, limb.B, _landmarks.Points, out u);
            if (b && c) FbtAxes.TryLandmarkOffset(limb.B, limb.C, _landmarks.Points, out l);
            if (a && c) FbtAxes.TryLandmarkOffset(limb.A, limb.C, _landmarks.Points, out end);
            Quaternion body = ParentDelta(limb.Upper, rotations, driven);
            // Do not force the avatar's hidden leg into the solver's neutral fallback when
            // the user chose idle/animation instead. Keep following a knee still in view.
            if (frame.HumanPoseSolved && limb.Leg && !stand && _landmarks.Fallback.Contains(limb.C))
            {
                if (a && b && !_landmarks.Fallback.Contains(limb.B) && u.sqrMagnitude > 1e-8f)
                    Set(limb.Upper, FbtLimbChain.Aim(body, limb.BindUpper, u.normalized, Vector3.up), rotations, driven);
                return false;
            }
            Quaternion upper, lower;
            var evidence = frame.HumanPoseSolved
                ? (limb.Chain.OrientSolved(u, l, body, out upper, out lower)
                    ? FbtLimbChain.Evidence.Measured : FbtLimbChain.Evidence.Missing)
                : limb.Chain.Solve(u, l, end, torso, time, body, out upper, out lower);
            Quaternion yaw = body;
            if (limb.Leg)
            {
                Vector3 heading = Vector3.ProjectOnPlane(body * _forward, Vector3.up);
                yaw = heading.sqrMagnitude > 1e-6f
                    ? Quaternion.AngleAxis(Vector3.SignedAngle(_forward, heading, Vector3.up), Vector3.up) : Quaternion.identity;
            }
            if (evidence == FbtLimbChain.Evidence.Missing)
            {
                if (limb.Leg && stand)
                {
                    // Stand just the unavailable leg, upright but still facing with the pelvis.
                    Set(limb.Upper, yaw, rotations, driven); Set(limb.Lower, yaw, rotations, driven);
                    Set(limb.End, yaw, rotations, driven);
                }
                else if (FbtLimbChain.PlausibleLength(u, torso))
                    Set(limb.Upper, FbtLimbChain.Aim(body, limb.BindUpper, u.normalized, Vector3.up), rotations, driven);
                return false;
            }
            Set(limb.Upper, upper, rotations, driven);
            Set(limb.Lower, lower, rotations, driven);
            bool current = evidence != FbtLimbChain.Evidence.Held;
            if (limb.Leg)
            {
                Quaternion foot = yaw;
                if (current && c && InFrame(limb.Toe, frame)
                    && FbtAxes.TryLandmarkOffset(limb.C, limb.Toe, _landmarks.Points, out Vector3 toe)
                    && toe.magnitude > .02f && toe.magnitude < Mathf.Max(.18f, torso * .95f))
                {
                    Vector3 forward = yaw * _forward;
                    Vector3 aim = toe.normalized;
                    // A single toe supplies pitch/yaw, never sole roll or a 180-degree ankle reversal.
                    aim -= 2f * Mathf.Min(0f, Vector3.Dot(aim, forward)) * forward;
                    foot = FbtLimbChain.Aim(yaw, limb.BindFoot, aim, Vector3.right);
                    limb.LastFoot = Quaternion.Inverse(yaw) * foot;
                    limb.ToeAt = time;
                }
                else if (time - limb.ToeAt >= 0 && time - limb.ToeAt < .24)
                {
                    float retain = Mathf.Clamp01((.24f - (float)(time - limb.ToeAt)) / .16f);
                    foot = yaw * Quaternion.Slerp(Quaternion.identity, limb.LastFoot, retain);
                }
                Set(limb.End, foot, rotations, driven);
            }
            return current;
        }

        private void Set(int i, Quaternion delta, Quaternion[] targets, bool[] driven)
        {
            targets[i] = delta * RestRotations[i];
            driven[i] = true;
        }
    }
}
