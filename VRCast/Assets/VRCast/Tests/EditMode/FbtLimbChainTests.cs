using NUnit.Framework;
using UnityEngine;
using VRCast.Tracking;

namespace VRCast.Tests
{
    public class FbtLimbChainTests
    {
        private static readonly Vector3 Down = Vector3.down * .44f;
        private static FbtLimbChain Leg() => new FbtLimbChain(Down, Down, Vector3.forward, true);
        private static FbtLimbChain.Evidence Solve(FbtLimbChain chain, Vector3 upper, Vector3 lower,
            double time, Quaternion parent, out Quaternion u, out Quaternion l)
        {
            return chain.Solve(upper, lower, upper + lower, .50f, time, parent, out u, out l);
        }

        [TestCase(0f)]
        [TestCase(90f)]
        [TestCase(-115f)]
        public void BackwardsKnee_BendsTowardsPelvicHeading_PreservingAnkle(float yaw)
        {
            Quaternion body = Quaternion.AngleAxis(yaw, Vector3.up);
            Vector3 upper = body * new Vector3(0f, -.34f, -.23f);
            Vector3 lower = body * new Vector3(0f, -.34f, .23f);
            Assert.That(Solve(Leg(), upper, lower, 1, body, out Quaternion u, out Quaternion l),
                Is.EqualTo(FbtLimbChain.Evidence.Measured));
            Vector3 knee = u * Down, foot = knee + l * Down;
            Assert.That(Vector3.Dot(knee, body * Vector3.forward), Is.GreaterThan(.20f));
            Assert.That(Vector3.Distance(foot, .44f * (upper.normalized + lower.normalized)), Is.LessThan(.001f));
            Assert.That(Vector3.Angle(u * Vector3.right, body * Vector3.right), Is.LessThan(.15f));
            Assert.That(Vector3.Angle(l * Vector3.right, body * Vector3.right), Is.LessThan(.15f));
        }

        [TestCase(-1f)]
        [TestCase(1f)]
        public void ElbowSharesHingeRoll_WithParentTurn_AndUnequalAvatarProportions(float side)
        {
            Vector3 rest = side * Vector3.right;
            var chain = new FbtLimbChain(.36f * rest, .24f * rest, Vector3.forward, false);
            Quaternion body = Quaternion.AngleAxis(-48f, Vector3.up);
            Quaternion roll = Quaternion.AngleAxis(68f, rest);
            Vector3 upper = body * (.28f * rest);
            Vector3 lower = body * roll * (.08f * rest + .27f * Vector3.forward);
            Assert.That(Solve(chain, upper, lower, 1, body, out Quaternion u, out Quaternion l),
                Is.EqualTo(FbtLimbChain.Evidence.Measured));
            Assert.That(Quaternion.Angle(u, body * roll), Is.LessThan(.2f));
            Assert.That(Vector3.Angle(l * rest, lower), Is.LessThan(.15f));
            Vector3 wrist = .36f * (u * rest) + .24f * (l * rest);
            Assert.That(Vector3.Distance(wrist, .36f * upper.normalized + .24f * lower.normalized), Is.LessThan(.001f));
        }

        [Test]
        public void UprightToHighKick_OneReversedObservationHeld_TwoAgreeingFramesCanKickAboveWaist()
        {
            var chain = Leg();
            Solve(chain, Down, Down, 1, Quaternion.identity, out _, out _);
            Vector3 kick = new Vector3(0f, .20f, .40f);
            Assert.That(Solve(chain, kick, kick, 1.033, Quaternion.identity, out Quaternion u, out Quaternion l),
                Is.EqualTo(FbtLimbChain.Evidence.Held));
            Assert.That((u * Down + l * Down).y, Is.LessThan(-.87f));
            Assert.That(Solve(chain, kick, kick, 1.067, Quaternion.identity, out u, out l),
                Is.EqualTo(FbtLimbChain.Evidence.Measured));
            Assert.That((u * Down + l * Down).y, Is.GreaterThan(.30f));
        }

        [Test]
        public void RecoveredCameraFrame_DoesNotFollowPhantomKick()
        {
            var chain = Leg();
            Solve(chain, Down, Down, 1, Quaternion.identity, out _, out _);
            Solve(chain, Vector3.up * .42f, Vector3.forward * .32f, 1.033, Quaternion.identity, out _, out _);
            Assert.That(Solve(chain, Down, Down, 1.067, Quaternion.identity, out Quaternion u, out Quaternion l),
                Is.EqualTo(FbtLimbChain.Evidence.Measured));
            Assert.That(Vector3.Distance(u * Down + l * Down, 2f * Down), Is.LessThan(.001f));
        }

        [Test]
        public void MissingOnlyKnee_UsesObservedAnkleBriefly_ThenReleases()
        {
            var chain = Leg();
            Solve(chain, Down, Down, 1, Quaternion.identity, out _, out _);
            Vector3 ankle = new Vector3(0f, -.72f, .12f);
            Assert.That(chain.Solve(Vector3.zero, Vector3.zero, ankle, .5f, 1.08, Quaternion.identity,
                out Quaternion u, out Quaternion l), Is.EqualTo(FbtLimbChain.Evidence.Inferred));
            Assert.That(Vector3.Distance(u * Down + l * Down, ankle), Is.LessThan(.001f));
            Assert.That(chain.Solve(Vector3.zero, Vector3.zero, ankle, .5f, 1.40, Quaternion.identity,
                out _, out _), Is.EqualTo(FbtLimbChain.Evidence.Missing));
            chain.Reset();
            Assert.That(chain.Solve(Vector3.zero, Vector3.zero, ankle, .5f, 1.45, Quaternion.identity,
                out _, out _), Is.EqualTo(FbtLimbChain.Evidence.Missing));
        }

        [Test]
        public void DegenerateAndExplodedMeasurements_AreNotPromotedToPose()
        {
            var chain = Leg();
            Assert.That(Solve(chain, .003f * Vector3.up, .9f * Vector3.up, 1, Quaternion.identity, out _, out _),
                Is.EqualTo(FbtLimbChain.Evidence.Missing));
            Assert.That(Solve(chain, 5f * Vector3.up, 4f * Vector3.up, 1.1, Quaternion.identity, out _, out _),
                Is.EqualTo(FbtLimbChain.Evidence.Missing));
            Assert.That(Solve(chain, .4f * Vector3.forward, -.4f * Vector3.forward, 1.3, Quaternion.identity,
                out Quaternion u, out Quaternion l), Is.EqualTo(FbtLimbChain.Evidence.Measured));
            Assert.That(Vector3.Angle(u * Down, l * Down), Is.EqualTo(155f).Within(.15f));
            Assert.That((u * Down + l * Down).magnitude, Is.GreaterThan(.15f));
        }

        [Test]
        public void NearlyStraightElbow_DoesNotRollAcrossStraightArmSingularity()
        {
            var chain = new FbtLimbChain(.3f * Vector3.left, .3f * Vector3.left, Vector3.forward, false);
            Vector3 upper = Vector3.left * .3f;
            for (int i = 0; i < 10; i++)
            {
                Vector3 lower = upper + Vector3.up * (i % 2 == 0 ? .002f : -.002f);
                Solve(chain, upper, lower, 1 + i / 30.0, Quaternion.identity, out Quaternion u, out _);
                Assert.That(Quaternion.Angle(u, Quaternion.identity), Is.LessThan(1.5f));
            }
        }

        [Test]
        public void SparseSamples_FollowAValidFastKickWithoutFrameRateDependentFreeze()
        {
            var chain = Leg();
            Solve(chain, Down, Down, 1, Quaternion.identity, out _, out _);
            Vector3 kick = new Vector3(0f, .12f, .40f);
            Assert.That(Solve(chain, kick, kick, 1.5, Quaternion.identity, out Quaternion u, out Quaternion l),
                Is.EqualTo(FbtLimbChain.Evidence.Measured));
            Assert.That(Vector3.Angle(u * Down, kick), Is.LessThan(.15f));
            Assert.That(Vector3.Angle(l * Down, kick), Is.LessThan(.15f));
        }

        [Test]
        public void SideKickAtHingeSingularity_VisibleBendSurvivesCrossingInEitherDirection()
        {
            var chain = Leg();
            Vector3 knee = .22f * Vector3.forward;
            Vector3 previous = Vector3.zero;
            for (int i = -5; i <= 5; i++)
            {
                Vector3 halfReach = new Vector3(.34f, .003f * i, 0f);
                Solve(chain, halfReach + knee, halfReach - knee, 1 + (i + 5) / 30.0,
                    Quaternion.identity, out Quaternion u, out Quaternion l);
                Assert.That((u * Down).z, Is.GreaterThan(.15f));
                Assert.That((l * Down).z, Is.LessThan(-.15f));
                if (i > -5) Assert.That(Vector3.Angle(u * Down, previous), Is.LessThan(2f));
                previous = u * Down;
            }
        }

        [Test]
        public void AntiparallelAim_DoesNotAcquireArbitraryAxialRollAtTheTopOfAKick()
        {
            Quaternion last = Quaternion.identity;
            for (int i = -6; i <= 6; i++)
            {
                Vector3 aim = new Vector3(.003f * i, 1f, -.002f * i).normalized;
                Quaternion q = FbtLimbChain.Aim(Quaternion.identity, Vector3.down, aim, Vector3.right);
                Assert.That(Vector3.Angle(q * Vector3.down, aim), Is.LessThan(.1f));
                if (i > -6) Assert.That(Quaternion.Angle(last, q), Is.LessThan(1f));
                last = q;
            }
        }

        [Test]
        public void WeakElbowCueAcrossSignedAngleBoundary_DoesNotFlipUpperArmRoll()
        {
            var chain = new FbtLimbChain(.3f * Vector3.left, .3f * Vector3.left, Vector3.forward, false);
            Vector3 upper = .3f * Vector3.left;
            Quaternion last = Quaternion.identity;
            for (int i = 0; i < 20; i++)
            {
                float angle = i % 2 == 0 ? 179.5f : -179.5f;
                Vector3 lower = Quaternion.AngleAxis(angle, Vector3.left) * (.288f * Vector3.left + .083f * Vector3.forward);
                Solve(chain, upper, lower, 1 + i / 30.0, Quaternion.identity, out Quaternion u, out _);
                // Permit initial convergence on a weak bend plane, but never exchange +90 and -90.
                if (i > 0) Assert.That(Quaternion.Angle(last, u), Is.LessThan(55f));
                last = u;
            }
        }

        [Test]
        public void LiveInterpolation_ChangingPelvisHeadingAndKneeFlexionDoesNotMakeASidewaysHinge()
        {
            Quaternion p0 = Quaternion.AngleAxis(-20f, Vector3.up), p1 = Quaternion.AngleAxis(90f, Vector3.up);
            Quaternion boneAxes = Quaternion.Euler(23f, 14f, -33f);
            Quaternion c0 = p0 * Quaternion.AngleAxis(10f, Vector3.right) * boneAxes;
            Quaternion c1 = p1 * Quaternion.AngleAxis(95f, Vector3.right) * boneAxes;
            Quaternion pm = Quaternion.Slerp(p0, p1, .5f);
            Quaternion desired = pm * Quaternion.AngleAxis(52.5f, Vector3.right) * boneAxes;
            Assert.That(Quaternion.Angle(Quaternion.Slerp(c0, c1, .5f), desired), Is.GreaterThan(5f),
                "the prior independent world interpolator leaves the hinge plane during this motion");
            Quaternion mid = MediaPipeFbtRetargeter.BlendRelative(pm, p0, c0, p1, c1, .5f);
            Assert.That(Quaternion.Angle(mid, desired), Is.LessThan(.15f));
        }

        [Test]
        public void CleanTurnedCrouches_PreserveBothSegmentDirections_OverRangeOfActorAndAvatarProportions()
        {
            for (int i = 0; i < 60; i++)
            {
                Quaternion body = Quaternion.AngleAxis(5f * i - 145f, Vector3.up);
                Vector3 upper = body * Quaternion.AngleAxis(-12f - i, Vector3.right) * Vector3.down * (.32f + i * .002f);
                Vector3 lower = body * Quaternion.AngleAxis(7f + i * .65f, Vector3.right) * Vector3.down * .43f;
                var chain = new FbtLimbChain(Down, .36f * Vector3.down, Vector3.forward, true);
                Assert.That(Solve(chain, upper, lower, 1, body, out Quaternion u, out Quaternion l),
                    Is.EqualTo(FbtLimbChain.Evidence.Measured));
                Assert.That(Vector3.Angle(u * Down, upper), Is.LessThan(.15f));
                Assert.That(Vector3.Angle(l * Down, lower), Is.LessThan(.15f));
            }
        }
    }
}
