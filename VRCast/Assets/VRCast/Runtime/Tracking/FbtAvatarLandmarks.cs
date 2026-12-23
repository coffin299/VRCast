using System;
using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    // Avatar-only view of a packet. The camera overlay and OSC keep the original anatomical roles.
    internal sealed class FbtAvatarLandmarks
    {
        public readonly Dictionary<string, Vector3> Points = new Dictionary<string, Vector3>();
        public readonly Dictionary<string, Vector2> Pixels = new Dictionary<string, Vector2>();
        public readonly HashSet<string> Fallback = new HashSet<string>();
        private readonly Dictionary<string, string> _mirrorRoles = new Dictionary<string, string>();

        public void Read(FbtFrame frame, bool bodyMirror)
        {
            Points.Clear();
            Pixels.Clear();
            Fallback.Clear();
            if (frame?.Joints == null) return;
            foreach (FbtJoint joint in frame.Joints)
            {
                if (!joint.Tracked || string.IsNullOrEmpty(joint.Role)) continue;
                string role = bodyMirror ? MirrorRole(joint.Role) : joint.Role;
                Vector3 p = joint.Position;
                Vector2 uv = joint.Pixel;
                if (!Finite(p.x) || !Finite(p.y) || !Finite(p.z)) continue;
                bool hasPixel = !joint.PixelMissing && Finite(uv.x) && Finite(uv.y);
                // An inferred limb can orient the avatar, but cannot provide an image anchor.
                if (frame.HumanPoseSolved && (joint.Inferred || (frame.InputWidth > 0 && (uv.x < 0 || uv.x >= frame.InputWidth))
                    || (frame.InputHeight > 0 && (uv.y < 0 || uv.y >= frame.InputHeight)))) hasPixel = false;
                if (bodyMirror)
                {
                    // The ordinary avatar conversion already negates camera X. Reflect both observations
                    // AND exchange anatomical sides, as HandTrackingDriver does for BodyMirror.
                    p.x = -p.x;
                    int w = frame.InputWidth;
                    // Fractional edge coordinates (e.g. 639.8 in a 640px frame) must not
                    // become lost only because the user enabled the mirror, or vice versa.
                    if (w > 0) uv.x = uv.x < 0 ? w : uv.x >= w ? -1 : Mathf.Max(0f, w - 1f - uv.x);
                    else uv.x = -uv.x;
                }
                if (joint.PoseFallback) Fallback.Add(role);
                Points[role] = p;
                if (hasPixel) Pixels[role] = uv;
            }
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private string MirrorRole(string role)
        {
            if (_mirrorRoles.TryGetValue(role, out string other)) return other;
            other = role.StartsWith("left_", StringComparison.Ordinal) ? "right_" + role.Substring(5)
                : role.StartsWith("right_", StringComparison.Ordinal) ? "left_" + role.Substring(6) : role;
            if (_mirrorRoles.Count < 256) _mirrorRoles[role] = other;
            return other;
        }
    }
}
