using UnityEngine;

namespace VRCast.Tracking
{
    // Analytic two-link IK. Upper/lower lengths and the hinge axis belong to the avatar;
    // observations and the outputs are in avatar-root space, independent of each bone's local axes.
    internal sealed class FbtLimbChain
    {
        internal enum Evidence { Missing, Held, Inferred, Measured }

        private readonly float _a, _b;
        private readonly Vector3 _u, _l, _normal, _restPole;
        private readonly bool _leg;
        private bool _hasSample, _pending, _hasTwist;
        private float _previousTwist;
        private double _time, _measuredAt, _pendingAt;
        private float _subjectLength;
        // Relative to the parent frame: a turn of the body must also turn a briefly obscured limb.
        private Vector3 _lastUpper, _lastLower, _lastPole, _pendingUpper, _pendingLower;

        internal FbtLimbChain(Vector3 restUpper, Vector3 restLower, Vector3 bodyForward, bool leg)
        {
            _a = restUpper.magnitude;
            _b = restLower.magnitude;
            _u = restUpper.normalized;
            _l = restLower.normalized;
            _leg = leg;
            _restPole = leg ? bodyForward : -bodyForward;
            Vector3 natural = Vector3.Cross(_u, _l);
            Vector3 expected = Vector3.Cross(_u, -_restPole);
            if (expected.sqrMagnitude < .01f) expected = Vector3.Cross(_u, Vector3.up);
            // Do not turn a small hyperextension in a nominal T-pose into a backwards knee.
            _normal = natural.sqrMagnitude > .04f && (!leg || Vector3.Dot(natural, expected) > 0f)
                ? natural.normalized : expected.normalized;
        }

        internal void Reset()
        {
            _hasSample = _pending = _hasTwist = false;
            _subjectLength = 0f;
            _previousTwist = 0f;
        }

        internal static bool PlausibleLength(Vector3 segment, float torso)
        {
            // Wide *human* bounds, not avatar proportions. Reject collapsed/exploded estimates,
            // not legitimate high knees: whether a foot is above the waist is not a visibility test.
            float n = segment.magnitude;
            return torso > .05f ? n > .14f * torso && n < 2.3f * torso : n > .025f && n < 1.8f;
        }

        internal Evidence Solve(Vector3 upper, Vector3 lower, Vector3 end, float torso, double now,
            Quaternion parent, out Quaternion upperDelta, out Quaternion lowerDelta)
        {
            upperDelta = lowerDelta = parent;
            if (_a < 1e-5f || _b < 1e-5f) return Evidence.Missing;
            double age = now - _time;
            if (_hasSample && (age < 0 || age > 1.0)) Reset();

            Vector3 goal, measuredPole = Vector3.zero;
            float ratio = upper.magnitude / Mathf.Max(.0001f, lower.magnitude);
            bool measured = PlausibleLength(upper, torso) && PlausibleLength(lower, torso)
                && ratio > .40f && ratio < 2.45f;
            if (measured)
            {
                // Preserve each observed segment's direction for differently proportioned avatars.
                // This gives an avatar-sized end target without translating/stretching any bones.
                Vector3 scaledUpper = _a * upper.normalized;
                goal = scaledUpper + _b * lower.normalized;
                measuredPole = Vector3.ProjectOnPlane(upper.normalized, goal.normalized);
            }
            else if (_hasSample && now - _measuredAt <= .22 && _subjectLength > 0f
                && upper == Vector3.zero && lower == Vector3.zero && end.sqrMagnitude > 1e-6f
                && end.magnitude < _subjectLength * 1.15f)
            {
                // Only the middle joint is hidden: reuse the last observed bend plane briefly
                // while the visible ankle/wrist continues to move. Never infer from a lone foot.
                goal = end * ((_a + _b) / _subjectLength);
            }
            else
            {
                _pending = false;
                if (!_hasSample || age > .10) return Evidence.Missing;
                Orient(parent * _lastUpper, parent * _lastLower, parent * _lastPole, parent,
                    out upperDelta, out lowerDelta);
                return Evidence.Held;
            }

            Vector3 axis = goal.sqrMagnitude > 1e-9f ? goal.normalized :
                _hasSample ? (parent * _lastUpper).normalized : parent * _u;
            // Rotate the clinical hinge axis with the pelvis/shoulder before forming the pole.
            // Unlike projecting +Z, this stays well-defined when the knee lifts straight forward.
            Vector3 clinical = Vector3.Cross(axis, parent * _normal);
            float hingeStrength = clinical.magnitude;
            Vector3 prior = _hasSample ? Vector3.ProjectOnPlane(parent * _lastPole, axis) : Vector3.zero;
            Vector3 alternative = prior.sqrMagnitude > .01f ? prior : Vector3.ProjectOnPlane(parent * _restPole, axis);
            if (alternative.sqrMagnitude < 1e-6f) alternative = Vector3.ProjectOnPlane(parent * _u, axis);
            alternative.Normalize();
            // A sideways kick can align the reach axis with the hip's lateral axis. The
            // forward/backward prior then says nothing; keep visible bend or the last stable pole
            // rather than switching to the opposite knee plane as the two axes cross.
            float hingeWeight = Mathf.InverseLerp(.10f, .45f, hingeStrength);
            Vector3 anatomical = hingeStrength > .0001f ? clinical / hingeStrength : alternative;
            if (prior.sqrMagnitude < .01f) prior = hingeWeight > .5f ? anatomical : alternative;
            prior.Normalize();
            Vector3 pole = prior;
            if (measuredPole.sqrMagnitude > .0001f)
            {
                Vector3 observed = measuredPole.normalized;
                if (_leg) observed = ForwardHemisphere(observed, anatomical, axis, hingeWeight);
                // At extension the bend plane is not observable. Let fresh measurements take over
                // only once enough bend is present; do not give a nearly straight arm an axial flip.
                float w = Mathf.InverseLerp(.05f, .22f, measuredPole.magnitude);
                // Rotate *in* the plane. A linear blend of opposite poles passes through
                // zero and can abruptly exchange the two elbow configurations at w=0.5.
                float turn = Vector3.SignedAngle(prior, observed, axis);
                pole = w >= 1f ? observed : Quaternion.AngleAxis(turn * w, axis) * prior;
            }
            if (_leg) pole = ForwardHemisphere(pole, anatomical, axis, hingeWeight);
            if (pole.sqrMagnitude < 1e-6f) pole = anatomical;
            float maxFlex = (_leg ? 155f : 160f) * Mathf.Deg2Rad;
            float minDistance = Mathf.Sqrt(Mathf.Max(0f, _a * _a + _b * _b + 2f * _a * _b * Mathf.Cos(maxFlex)));
            float d = Mathf.Clamp(goal.magnitude, minDistance, _a + _b);
            float along = Mathf.Clamp((_a * _a + d * d - _b * _b) / (2f * d), -_a, _a);
            Vector3 joint = axis * along + pole * Mathf.Sqrt(Mathf.Max(0f, _a * _a - along * along));
            Vector3 u = joint.normalized, l = (axis * d - joint).normalized;
            Quaternion inverse = Quaternion.Inverse(parent);
            Vector3 localU = inverse * u, localL = inverse * l;
            // At camera rates reject one gross frame (e.g. an ankle exchanged with a hip).
            // Two agreeing observations can still establish a real, fast kick. Slow backends
            // do not mistake a sparse but legitimate step for an instantaneous reversal.
            if (_hasSample && age >= 0 && age < .15)
            {
                float allowed = Mathf.Max(65f, 25f + 600f * (float)age);
                bool jump = Mathf.Max(Vector3.Angle(localU, _lastUpper), Vector3.Angle(localL, _lastLower)) > allowed;
                if (jump && !(_pending && now - _pendingAt < .18 && Vector3.Angle(localU, _pendingUpper) < 50f
                    && Vector3.Angle(localL, _pendingLower) < 50f))
                {
                    _pending = true; _pendingAt = now; _pendingUpper = localU; _pendingLower = localL;
                    Orient(parent * _lastUpper, parent * _lastLower, parent * _lastPole, parent,
                        out upperDelta, out lowerDelta);
                    return Evidence.Held;
                }
            }
            _pending = false;
            _hasSample = true; _time = now;
            _lastUpper = localU; _lastLower = localL; _lastPole = inverse * pole;
            if (measured)
            {
                _measuredAt = now;
                float length = upper.magnitude + lower.magnitude;
                _subjectLength = _subjectLength > 0f ? Mathf.Lerp(_subjectLength, length, .20f) : length;
            }
            Orient(u, l, pole, parent, out upperDelta, out lowerDelta);
            return measured ? Evidence.Measured : Evidence.Inferred;
        }

        // The human solver already enforced reach, bend plane and anatomical limits at capture
        // time. Map its *directions*, not its lengths, to bind axes. At extension the forearm
        // provides no axial roll; transport the last observable roll in the parent's frame.
        internal bool OrientSolved(Vector3 upper, Vector3 lower, Quaternion parent,
            out Quaternion upperDelta, out Quaternion lowerDelta)
        {
            upperDelta = lowerDelta = parent;
            if (_a < 1e-5f || _b < 1e-5f || upper.sqrMagnitude < 1e-8f || lower.sqrMagnitude < 1e-8f) return false;
            Vector3 u = upper.normalized, l = lower.normalized;
            Quaternion swing = Aim(parent, _u, u, _normal);
            Vector3 n = Vector3.Cross(u, l);
            float w = Mathf.InverseLerp(6f, 24f, Vector3.Angle(u, l));
            if (w > 0f && n.sqrMagnitude > 1e-6f)
            {
                float measured = Vector3.SignedAngle(swing * _normal, n, u);
                _previousTwist += w * Mathf.DeltaAngle(_previousTwist, measured);
            }
            upperDelta = Quaternion.AngleAxis(_previousTwist, u) * swing;
            lowerDelta = Aim(upperDelta, _l, l, _normal);
            return true;
        }

        private static Vector3 ForwardHemisphere(Vector3 pole, Vector3 forward, Vector3 axis, float certainty)
        {
            // Reflect only a reliably reversed component. Keep lateral bend for crossed legs,
            // a wide squat or a turned person; never force world-space forward.
            float opposition = Vector3.Dot(pole, forward);
            if (opposition >= 0f || certainty <= 0f) return pole;
            Vector3 corrected = pole - 2f * opposition * forward;
            if (certainty >= 1f) return corrected;
            return Quaternion.AngleAxis(certainty * Vector3.SignedAngle(pole, corrected, axis), axis) * pole;
        }

        private void Orient(Vector3 u, Vector3 l, Vector3 pole, Quaternion parent,
            out Quaternion upperDelta, out Quaternion lowerDelta)
        {
            Quaternion swing = Aim(parent, _u, u, _normal);
            Vector3 normal = Vector3.Cross(u, l);
            float flex = Vector3.Angle(u, l);
            if (normal.sqrMagnitude < 1e-7f) normal = Vector3.Cross(u, -pole);
            float twist = Vector3.SignedAngle(swing * _normal, normal, u);
            float w = Mathf.InverseLerp(6f, 24f, flex);
            // A roll of +179 and -179 degrees is almost the same measurement. Before
            // weighting a weak cue, unwrap it so a tiny change cannot become +90 -> -90.
            if (_hasTwist && w > 0f && w < 1f) twist = _previousTwist + Mathf.DeltaAngle(_previousTwist, twist);
            _hasTwist = w > 0f;
            _previousTwist = twist;
            upperDelta = Quaternion.AngleAxis(twist * w, u) * swing;
            // Inherit the solved upper-bone roll before swinging the lower link. Both segments
            // now share a hinge plane, instead of each independently unwinding to avatar bind.
            lowerDelta = Aim(upperDelta, _l, l, _normal);
        }

        internal static Quaternion Aim(Quaternion parent, Vector3 rest, Vector3 target, Vector3 normal)
        {
            Vector3 baseAim = parent * rest;
            float dot = Vector3.Dot(baseAim, target);
            Quaternion shortest = Quaternion.FromToRotation(baseAim, target) * parent;
            if (dot < -.80f)
            {
                Vector3 axis = Vector3.ProjectOnPlane(parent * normal, baseAim);
                if (axis.sqrMagnitude > 1e-7f)
                {
                    Quaternion half = Quaternion.AngleAxis(180f, axis);
                    Quaternion aroundHinge = Quaternion.FromToRotation(half * baseAim, target) * half * parent;
                    // At antiparallel, a minimal swing has infinitely many roll solutions.
                    // Both candidates aim exactly at the target; the blend affects roll only.
                    return Quaternion.Slerp(shortest, aroundHinge, Mathf.InverseLerp(-.80f, -.98f, dot));
                }
            }
            return shortest;
        }
    }
}
