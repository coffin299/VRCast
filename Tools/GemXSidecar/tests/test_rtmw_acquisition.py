"""Production RTMW observation -> temporal packet, including non-impulse SimCC heads.

The four XY amplitudes and old flank penalties below come from the review;
the Gaussian *shapes*, Z amplitudes and marker images are synthetic, not a
recording of the review model. No model download required.
"""
import unittest

import cv2
import numpy as np

from test_body_observations import COLORS, POSE, MarkerSession, by_role, marker_frame
from fbt_pipeline import estimate, observation
from fbt_pose import TemporalPoseSolver
from fbt_rtmw import RtmwEngine, _simcc_maximum


# (trained peak, drop at the first bin outside the previous n//32 window)
REVIEW = {5: (.742, .296), 6: (.776, .397), 11: (.596, .137), 12: (.518, .070)}
LEGS = {11, 12, 13, 14, 15, 16, 17, 20}


def bell(size, center, peak, drop):
    sigma = (size // 32 + 1) / np.sqrt(-2 * np.log1p(-drop / peak))
    return peak * np.exp(-.5 * ((np.arange(size) - center) / sigma) ** 2)


class SoftSession(MarkerSession):
    def __init__(self, sharp=False, flat_z=False):
        super().__init__()
        self.sharp = sharp
        self.flat_z = flat_z

    def run(self, *args):
        maps = super().run(*args)
        for axis, grid in enumerate(maps):
            for i in np.flatnonzero(grid[0].max(axis=-1)):
                peak, drop = REVIEW.get(i, (.70, .15))
                if axis == 2:
                    peak, drop = .61, .045
                row = grid[0, i]
                row[:] = (np.full(row.size, peak) if axis == 2 and self.flat_z else
                          bell(row.size, row.argmax(), peak, peak * .99 if self.sharp else drop))
        return maps


def small_frame():
    frame = np.zeros((540, 960, 3), dtype=np.uint8)
    for i, (x, y) in POSE.items():
        cv2.circle(frame, (round(725 + .45 * (x - 640)), round(230 + .45 * (y - 250))),
                   6, COLORS[i][::-1].tolist(), -1)
    return frame


class RtmwAcquisitionTests(unittest.TestCase):
    def test_model_scale_peaks_and_independent_ambiguous_depth(self):
        maps = [np.zeros((1, 4, size), np.float32) for size in (576, 768, 576)]
        for k, (peak, drop) in enumerate(REVIEW.values()):
            for grid in maps[:2]:
                n = grid.shape[-1]
                grid[0, k] = bell(n, n // 2, peak, drop)
            maps[2][0, k] = bell(576, 275, .61, .045)
        z = maps[2][0]
        # Same maximum height as a plausible Z, but a separate second mode,
        # a flat pedestal, and a bad edge maximum respectively.
        z[1] = np.maximum(bell(576, 140, .61, .045), bell(576, 435, .61, .045))
        z[2] = .61
        z[3] = bell(576, 0, .61, .045)
        loc, xy, depth = _simcc_maximum(*maps)
        np.testing.assert_allclose(xy[0], [p for p, _ in REVIEW.values()], atol=.001)
        self.assertGreater(depth[0, 0], .55)
        np.testing.assert_allclose(depth[0, 1:], 0, atol=.001)
        np.testing.assert_allclose(loc[0, 1:, 2], 288)

    def test_five_frame_reacquisition_matrix_and_packet_quality(self):
        for case, frame, session, hipless in (
            ('close full body', marker_frame(), SoftSession(sharp=True), False),
            ('upper crop, weak but visible hips', marker_frame(hidden=LEGS - {11, 12}), SoftSession(), False),
            ('small subject in landscape', small_frame(), SoftSession(), False),
            ('upper only from first frame', marker_frame(hidden=LEGS), SoftSession(), True),
            ('upper only, no depth evidence', marker_frame(hidden=LEGS), SoftSession(flat_z=True), True),
        ):
            with self.subTest(case=case):
                engine, solver = RtmwEngine(None), TemporalPoseSolver()
                engine._session = session
                for i in range(5):
                    raw = observation(engine, frame, i + 1, 40_000_000 * i)
                    solved = estimate(solver, raw)
                    self.assertTrue(raw['skeleton_ok'], i)
                    self.assertTrue(solved['skeleton_ok'], i)
                    obs, pose = by_role(raw['joints']), by_role(solved['joints'])
                    for role in ('head', 'left_shoulder', 'right_shoulder', 'left_hand', 'right_hand'):
                        self.assertGreater(obs[role]['confidence_xy'], .5)
                        self.assertEqual(pose[role]['tracking_state'], 'tracked')
                    if hipless:
                        self.assertEqual(obs['hips']['confidence_xy'], 0)
                        self.assertEqual(pose['hips']['tracking_state'], 'inferred')
                        self.assertNotIn('pixel', pose['hips'])
                        self.assertFalse(solved['left_foot_contact'] or solved['right_foot_contact'])
                        np.testing.assert_allclose(obs['left_hand']['pixel'], POSE[9], atol=4)
                    else:
                        self.assertEqual(pose['hips']['tracking_state'], 'tracked')
                    if session.flat_z:
                        self.assertEqual(obs['left_hand']['confidence_z'], 0)
                # The second inference actually sees a magnified person, also
                # when there has never been a valid pelvis.
                self.assertGreater(session.shoulder_spans[1], session.shoulder_spans[0] * 1.2)

    def test_partial_crop_lost_then_full_frame_finds_person_elsewhere(self):
        engine, solver = RtmwEngine(None), TemporalPoseSolver()
        engine._session = SoftSession()
        image = marker_frame(hidden=LEGS)
        for i in range(2):
            self.assertTrue(estimate(solver, observation(engine, image, i, i * 40_000_000))['skeleton_ok'])
        blank = np.zeros_like(image)
        for i in range(2, 16):
            raw = observation(engine, blank, i, i * 40_000_000)
            self.assertFalse(raw['skeleton_ok'])
            self.assertIsNone(engine._crop)
            solved = estimate(solver, raw)
        self.assertFalse(solved['skeleton_ok'])
        other = observation(engine, marker_frame(-465), 16, 640_000_000)
        self.assertTrue(estimate(solver, other)['skeleton_ok'])
        np.testing.assert_allclose(by_role(other['joints'])['left_hand']['pixel'], (POSE[9][0]-465, POSE[9][1]), atol=4)

    def test_low_weight_wrong_shoulder_z_cannot_veto_waist_up_xy(self):
        engine = RtmwEngine(None)
        engine._session = SoftSession()
        raw = observation(engine, marker_frame(hidden=LEGS), 1, 0)
        shoulder = by_role(raw['joints'])['left_shoulder']
        shoulder['position'][2], shoulder['confidence_z'] = 1.8, .06
        self.assertTrue(estimate(TemporalPoseSolver(), raw)['skeleton_ok'])


if __name__ == '__main__':
    unittest.main()
