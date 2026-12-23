using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>骨盤と肩の左右軸を別々に測る。対象はすべてアバタールート基準。</summary>
    public static class FbtTorsoMotion
    {
        public struct Across
        {
            public Vector3 Pelvis;
            public Vector3 Shoulders;
        }

        public static Across Bind(Transform root, Transform[] bones)
        {
            return new Across
            {
                Pelvis = RestAcross(root, bones, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg),
                Shoulders = RestAcross(root, bones, HumanBodyBones.LeftUpperArm, HumanBodyBones.RightUpperArm)
            };
        }

        private static Vector3 RestAcross(Transform root, Transform[] bones, HumanBodyBones left, HumanBodyBones right)
        {
            Transform l = bones[(int)left], r = bones[(int)right];
            return l != null && r != null ? root.InverseTransformDirection(r.position - l.position) : Vector3.zero;
        }

        public static Across Measure(Dictionary<string, Vector3> points, Dictionary<string, Vector2> pixels, float mpp)
        {
            return new Across
            {
                Pelvis = Axis("left_upper_leg", "right_upper_leg", points, pixels, mpp),
                Shoulders = Axis("left_shoulder", "right_shoulder", points, pixels, mpp)
            };
        }

        private static Vector3 Axis(string left, string right, Dictionary<string, Vector3> points,
            Dictionary<string, Vector2> pixels, float mpp)
        {
            FbtAxes.TryLandmarkOffset(left, right, points, pixels, mpp, out Vector3 offset);
            return offset;
        }

        public static bool TrySolve(HumanBodyBones bone, Across rest, Across observed, Vector3 restUp,
            Vector3 targetUp, out Quaternion delta)
        {
            delta = Quaternion.identity;
            float blend;
            switch (bone)
            {
                case HumanBodyBones.Hips: blend = 0f; break;
                case HumanBodyBones.Spine: blend = 0.45f; break;
                case HumanBodyBones.Chest: blend = 0.85f; break;
                case HumanBodyBones.UpperChest: blend = 1f; break;
                default: return false;
            }
            bool hasPelvis = TryDelta(rest.Pelvis, observed.Pelvis, restUp, targetUp, out Quaternion pelvis);
            bool hasChest = TryDelta(rest.Shoulders, observed.Shoulders, restUp, targetUp, out Quaternion chest);
            if (!hasPelvis && !hasChest) return false;
            delta = hasPelvis && hasChest ? Quaternion.Slerp(pelvis, chest, blend) : hasPelvis ? pelvis : chest;
            return true;
        }

        private static bool TryDelta(Vector3 restAcross, Vector3 across, Vector3 restUp, Vector3 up,
            out Quaternion delta)
        {
            delta = Quaternion.identity;
            if (across.sqrMagnitude < 0.0025f || restAcross.sqrMagnitude < 1e-8f) return false;
            Vector3 targetForward = Vector3.Cross(across.normalized, up.normalized);
            Vector3 restForward = Vector3.Cross(restAcross.normalized, restUp.normalized);
            if (targetForward.sqrMagnitude < 0.04f || restForward.sqrMagnitude < 0.04f) return false;
            // Keep the measured lateral axis (including pelvic roll); project up onto its perpendicular plane.
            Quaternion target = Quaternion.LookRotation(targetForward, Vector3.Cross(targetForward, across));
            Quaternion bind = Quaternion.LookRotation(restForward, Vector3.Cross(restForward, restAcross));
            delta = target * Quaternion.Inverse(bind);
            return true;
        }
    }
}
