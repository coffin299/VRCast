using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>Parent-relative clavicle, wrist and finger orientation; the elbow hinge is solved with the complete chain.</summary>
    internal sealed class FbtUpperLimb
    {
        private readonly Vector3 _leftPalmSpan;
        private readonly Vector3 _rightPalmSpan;
        public FbtUpperLimb(Transform root, Transform[] bones)
        {
            _leftPalmSpan = Offset(root, bones, HumanBodyBones.LeftLittleProximal, HumanBodyBones.LeftIndexProximal);
            _rightPalmSpan = Offset(root, bones, HumanBodyBones.RightLittleProximal, HumanBodyBones.RightIndexProximal);
        }

        private static Vector3 Offset(Transform root, Transform[] bones, HumanBodyBones from, HumanBodyBones to)
        {
            Transform a = bones[(int)from], b = bones[(int)to];
            return a != null && b != null ? root.InverseTransformDirection(b.position - a.position) : Vector3.zero;
        }

        // The shared rig uses root-relative rotations in both live tracking and export.
        public bool TrySolve(HumanBodyBones bone, Vector3 rest, Vector3 aim,
            Quaternion[] targets, bool[] driven, Quaternion[] restRotations, Dictionary<string, Vector3> points,
            out Quaternion target)
        {
            target = Quaternion.identity;
            int i = (int)bone;
            bool finger = i >= (int)HumanBodyBones.LeftThumbProximal && i <= (int)HumanBodyBones.RightLittleDistal;
            bool wrist = bone == HumanBodyBones.LeftHand || bone == HumanBodyBones.RightHand;
            if (!wrist && !finger && bone != HumanBodyBones.LeftShoulder
                && bone != HumanBodyBones.RightShoulder)
                return false;

            int p = HumanoidRetarget.Parent[i];
            while (p >= 0 && !driven[p]) p = HumanoidRetarget.Parent[p];
            Quaternion parent = p >= 0
                ? targets[p] * Quaternion.Inverse(restRotations[p]) : Quaternion.identity;
            // The arm/finger already moved with its parent. Swing from that pose, not
            // the bind pose: e.g. rolling the palm must not unwind a straight finger.
            Quaternion swing = Quaternion.FromToRotation(parent * rest, aim);
            if (finger)
                swing = Quaternion.RotateTowards(Quaternion.identity, swing, 100f);
            Quaternion delta = swing * parent;

            if (wrist)
            {
                bool left = bone == HumanBodyBones.LeftHand;
                if (FbtAxes.TryLandmarkOffset(left ? "left_little_proximal" : "right_little_proximal",
                    left ? "left_index_proximal" : "right_index_proximal", points, out Vector3 span))
                    delta = AlignPalm(rest, left ? _leftPalmSpan : _rightPalmSpan, aim, span, delta);
                // Unreliable palm or missing knuckles: retain forearm roll and only aim.
                Vector3 axis = FbtAxes.TryLandmarkOffset(left ? "left_upper_arm" : "right_upper_arm", left ? "left_lower_arm" : "right_lower_arm",
                    points, out Vector3 forearm) ? forearm : parent * rest;
                delta = ArmIk.LimitWrist(delta * Quaternion.Inverse(parent), axis.normalized) * parent;
            }
            target = delta * restRotations[i];
            return true;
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
