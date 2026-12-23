using System.Collections.Generic;
using UnityEngine;

namespace VRCast.Tracking
{
    /// <summary>Camera-relative XY from the observed pelvis, relative depth from a visible support foot.</summary>
    public static class MediaPipeFbtLocomotion
    {
        public const int SideNone = -1;
        public const int SideLeft = 0;
        public const int SideRight = 1;
        public const float SupportHysteresisPixels = 12f;
        public const float MaxStepPerFrame = 0.45f;
        public const float MaxTravel = 3f;

        public struct RootState
        {
            internal Vector2 PixelOrigin;
            internal float MetresPerPixel;
            internal float DepthOrigin;
            internal float FootDepthAtPlant;
            internal int Support;
            internal Vector3 LastOffset;
        }

        public static int ChooseSupport(bool hasLeft, Vector2 leftPixel, bool hasRight, Vector2 rightPixel, int previous)
        {
            if (!hasLeft) return hasRight ? SideRight : SideNone;
            if (!hasRight) return SideLeft;
            if (previous == SideLeft && rightPixel.y < leftPixel.y + SupportHysteresisPixels) return SideLeft;
            if (previous == SideRight && leftPixel.y < rightPixel.y + SupportHysteresisPixels) return SideRight;
            return leftPixel.y >= rightPixel.y ? SideLeft : SideRight;
        }

        private static bool UsableFoot(bool hasHip, Vector2 hip, bool hasHead, Vector2 head, Vector2 foot, int height)
        {
            if (height > 0 && (foot.y < 0f || foot.y > height + 12f)) return false;
            if (!hasHip) return true;
            float belowHip = foot.y - hip.y;
            return belowHip >= 8f && (!hasHead || belowHip >= Mathf.Abs(hip.y - head.y) * 0.35f);
        }

        public static bool FeetUsable(bool hasHip, Vector2 hipPixel, bool hasHead, Vector2 headPixel,
            bool hasLeft, Vector2 leftPixel, bool hasRight, Vector2 rightPixel, int inputHeight)
        {
            return (hasLeft && UsableFoot(hasHip, hipPixel, hasHead, headPixel, leftPixel, inputHeight))
                || (hasRight && UsableFoot(hasHip, hipPixel, hasHead, headPixel, rightPixel, inputHeight));
        }

        public static float EstimateBodyPixelHeight(bool hasHead, Vector2 headPixel, bool hasHip, Vector2 hipPixel,
            bool hasLeft, Vector2 leftPixel, bool hasRight, Vector2 rightPixel, int inputHeight)
        {
            if (!hasHead) return 0f;
            hasLeft &= UsableFoot(hasHip, hipPixel, true, headPixel, leftPixel, inputHeight);
            hasRight &= UsableFoot(hasHip, hipPixel, true, headPixel, rightPixel, inputHeight);
            if (hasLeft || hasRight)
            {
                float footY = hasLeft && hasRight ? (leftPixel.y + rightPixel.y) * 0.5f
                    : hasLeft ? leftPixel.y : rightPixel.y;
                return Mathf.Abs(footY - headPixel.y);
            }
            return hasHip ? Mathf.Abs(hipPixel.y - headPixel.y) * 2f : 0f;
        }

        public static bool TryOffset(ref RootState state, Dictionary<string, Vector3> points,
            Dictionary<string, Vector2> pixels, int inputHeight, float pixelHeight, float userHeight, out Vector3 offset)
        {
            offset = state.LastOffset;
            if (!pixels.TryGetValue("hips", out Vector2 hip) || !points.TryGetValue("hips", out Vector3 hipWorld))
                return false;
            if (state.MetresPerPixel <= 0f)
            {
                if (pixelHeight <= 8f || userHeight <= 0f) return false;
                // Keep the camera scale through crouches and foot occlusions; do not scale the motion away.
                state.MetresPerPixel = userHeight / pixelHeight;
                state.PixelOrigin = hip;
                state.Support = SideNone;
            }

            bool hasHead = pixels.TryGetValue("head", out Vector2 head);
            bool left = pixels.TryGetValue("left_foot", out Vector2 l)
                && UsableFoot(true, hip, hasHead, head, l, inputHeight) && points.ContainsKey("left_foot");
            bool right = pixels.TryGetValue("right_foot", out Vector2 r)
                && UsableFoot(true, hip, hasHead, head, r, inputHeight) && points.ContainsKey("right_foot");
            int support = ChooseSupport(left, l, right, r, state.Support);
            float z = state.LastOffset.z;
            if (support != SideNone)
            {
                float footDepth = points[support == SideLeft ? "left_foot" : "right_foot"].z - hipWorld.z;
                if (support != state.Support)
                {
                    state.DepthOrigin = z;
                    state.FootDepthAtPlant = footDepth;
                }
                z = state.DepthOrigin + footDepth - state.FootDepthAtPlant;
            }
            // Neither backend supplies absolute camera depth; don't invent a Z displacement while feet are missing.
            state.Support = support;
            Vector2 xy = (state.PixelOrigin - hip) * state.MetresPerPixel;
            Vector3 target = Vector3.ClampMagnitude(new Vector3(xy.x, xy.y, z), MaxTravel);
            offset = state.LastOffset + Vector3.ClampMagnitude(target - state.LastOffset, MaxStepPerFrame);
            state.LastOffset = offset;
            return true;
        }

        public static float InterpolationAlpha(float now, float previousArrival, float currentArrival)
        {
            // At arrival, show the prior sample; finish within one inference interval (cap slow-camera latency).
            float span = Mathf.Min(currentArrival - previousArrival, 0.12f);
            return span > 1e-4f ? Mathf.Clamp01((now - currentArrival) / span) : 1f;
        }

        // A local/capture clock mapping, not the gap between UDP arrivals. Late packets consume
        // their blend budget in transit; a burst cannot schedule another whole frame of delay.
        internal struct CaptureClock
        {
            private bool _started;
            private long _origin, _last;
            private double _offset;
            public float BlendWindow(long captureNs, double arrival)
            {
                if (!_started || captureNs <= _last || captureNs - _last > 3000000000L)
                {
                    _started = true; _origin = _last = captureNs; _offset = arrival;
                    return 0f;
                }
                double t = (captureNs - _origin) * 1e-9;
                float dt = (float)((captureNs - _last) * 1e-9);
                _last = captureNs;
                double measured = arrival - t;
                // Minimum recent transit time, with a slow drift allowance.
                _offset = System.Math.Min(measured, _offset + .02 * dt);
                double deadline = t + _offset + Mathf.Min(.035f, .75f * dt);
                return Mathf.Clamp((float)(deadline - arrival), 0f, .035f);
            }
        }

        public static bool IsLegBone(HumanBodyBones bone)
        {
            return bone == HumanBodyBones.LeftUpperLeg || bone == HumanBodyBones.RightUpperLeg
                || bone == HumanBodyBones.LeftLowerLeg || bone == HumanBodyBones.RightLowerLeg
                || bone == HumanBodyBones.LeftFoot || bone == HumanBodyBones.RightFoot
                || bone == HumanBodyBones.LeftToes || bone == HumanBodyBones.RightToes;
        }
    }
}
