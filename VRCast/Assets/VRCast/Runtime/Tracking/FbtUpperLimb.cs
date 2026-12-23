using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>Parent-relative swing, elbow roll and palm-facing cues for landmark FBT (live and clips).</summary>
    internal sealed class FbtUpperLimb
    {
        private readonly Vector3 _leftPalmSpan;
        private readonly Vector3 _rightPalmSpan;
        private readonly Vector3 _leftElbowHint;
        private readonly Vector3 _rightElbowHint;

        public FbtUpperLimb(Transform root, Transform[] bones)
        {
            _leftPalmSpan = Offset(root, bones, HumanBodyBones.LeftLittleProximal, HumanBodyBones.LeftIndexProximal);
            _rightPalmSpan = Offset(root, bones, HumanBodyBones.RightLittleProximal, HumanBodyBones.RightIndexProximal);
            _leftElbowHint = ElbowHint(Offset(root, bones, HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm),
                Offset(root, bones, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand));
            _rightElbowHint = ElbowHint(Offset(root, bones, HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm),
                Offset(root, bones, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand));
        }

        private static Vector3 Offset(Transform root, Transform[] bones, HumanBodyBones from, HumanBodyBones to)
        {
            Transform a = bones[(int)from], b = bones[(int)to];
            return a != null && b != null ? root.InverseTransformDirection(b.position - a.position) : Vector3.zero;
        }

        private static Vector3 ElbowHint(Vector3 upper, Vector3 lower)
        {
            Vector3 bend = Vector3.ProjectOnPlane(lower.normalized, upper.normalized);
            // Straight bind pose has no bend plane; Humanoid avatars face root +Z.
            return bend.sqrMagnitude > 0.04f ? bend.normalized : Vector3.ProjectOnPlane(Vector3.forward, upper.normalized).normalized;
        }

        // Targets are root-relative for live tracking, world-space for export.
        public bool TrySolve(HumanBodyBones bone, Vector3 rest, Vector3 aim, Quaternion basis,
            Quaternion[] targets, bool[] driven, Quaternion[] restRotations, Dictionary<string, Vector3> points,
            Dictionary<string, Vector2> pixels, float metresPerPixel, out Quaternion target)
        {
            target = Quaternion.identity;
            int i = (int)bone;
            bool finger = i >= (int)HumanBodyBones.LeftThumbProximal && i <= (int)HumanBodyBones.RightLittleDistal;
            bool wrist = bone == HumanBodyBones.LeftHand || bone == HumanBodyBones.RightHand;
            bool upper = bone == HumanBodyBones.LeftUpperArm || bone == HumanBodyBones.RightUpperArm;
            bool lower = bone == HumanBodyBones.LeftLowerArm || bone == HumanBodyBones.RightLowerArm;
            if (!upper && !lower && !wrist && !finger && bone != HumanBodyBones.LeftShoulder
                && bone != HumanBodyBones.RightShoulder)
                return false;

            int p = HumanoidRetarget.Parent[i];
            while (p >= 0 && !driven[p]) p = HumanoidRetarget.Parent[p];
            Quaternion parent = p >= 0
                ? Quaternion.Inverse(basis) * targets[p] * Quaternion.Inverse(restRotations[p]) : Quaternion.identity;
            // The arm/finger already moved with its parent. Swing from that pose, not
            // the bind pose: e.g. rolling the palm must not unwind a straight finger.
            Quaternion swing = Quaternion.FromToRotation(parent * rest, aim);
            if (finger || lower)
                swing = Quaternion.RotateTowards(Quaternion.identity, swing, finger ? 100f : 160f);
            Quaternion delta = swing * parent;

            if (upper)
            {
                bool left = bone == HumanBodyBones.LeftUpperArm;
                if (FbtAxes.TryLandmarkOffset(left ? "left_upper_arm" : "right_upper_arm", left ? "left_lower_arm" : "right_lower_arm",
                    points, pixels, metresPerPixel, out Vector3 forearm))
                    delta = AlignElbow(delta, aim, left ? _leftElbowHint : _rightElbowHint, forearm);
            }
            else if (wrist)
            {
                bool left = bone == HumanBodyBones.LeftHand;
                if (FbtAxes.TryLandmarkOffset(left ? "left_little_proximal" : "right_little_proximal",
                    left ? "left_index_proximal" : "right_index_proximal", points, pixels, metresPerPixel, out Vector3 span))
                    delta = AlignPalm(rest, left ? _leftPalmSpan : _rightPalmSpan, aim, span, delta);
                // Unreliable palm or missing knuckles: retain forearm roll and only aim.
                Vector3 axis = FbtAxes.TryLandmarkOffset(left ? "left_upper_arm" : "right_upper_arm", left ? "left_lower_arm" : "right_lower_arm",
                    points, pixels, metresPerPixel, out Vector3 forearm) ? forearm : parent * rest;
                delta = ArmIk.LimitWrist(delta * Quaternion.Inverse(parent), axis.normalized) * parent;
            }
            target = basis * delta * restRotations[i];
            return true;
        }

        internal static Quaternion AlignElbow(Quaternion swing, Vector3 aim, Vector3 restHint, Vector3 forearm)
        {
            Vector3 expected = Vector3.ProjectOnPlane(swing * restHint, aim);
            Vector3 observed = Vector3.ProjectOnPlane(forearm.normalized, aim);
            if (expected.sqrMagnitude < 1e-5f || observed.sqrMagnitude < 1e-5f) return swing;
            // A nearly straight elbow cannot identify upper-arm roll: fade that cue out.
            float weight = Mathf.InverseLerp(0.15f, 0.55f, observed.magnitude);
            float twist = Vector3.SignedAngle(expected, observed, aim);
            // Where the projected cues oppose, either sense of rotation fits equally well.
            weight *= Mathf.InverseLerp(180f, 150f, Mathf.Abs(twist));
            return Quaternion.AngleAxis(Mathf.Clamp(twist, -85f, 85f) * weight, aim) * swing;
        }

        internal static Quaternion AlignPalm(Vector3 rest, Vector3 restSpan, Vector3 aim, Vector3 span,
            Quaternion fallback)
        {
            Vector3 restNormal = Vector3.Cross(rest.normalized, restSpan.normalized);
            Vector3 normal = Vector3.Cross(aim.normalized, span.normalized);
            // Reject collapsed or near-collinear knuckle detections rather than flipping the wrist.
            if (restNormal.sqrMagnitude < 0.04f || normal.sqrMagnitude < 0.04f || span.sqrMagnitude < 0.0001f)
                return fallback;
            return Quaternion.LookRotation(aim, normal) * Quaternion.Inverse(Quaternion.LookRotation(rest, restNormal));
        }

    }
}
