"""Synthetic model outputs; no model, camera, or Unity installation required."""
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace as NS

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from fbt_infer import PoseEngine
from fbt_rtmw import RtmwEngine


class LandmarkTests(unittest.TestCase):
    @staticmethod
    def mediapipe_hands(hand_wrist_x=106, confidence=0.72):
        # Detection and pose do not agree on the wrist.  Hand world points have
        # an arbitrary centre offset unrelated to the body world's origin.
        pixels = np.zeros((33, 2))
        pixels[[11, 12, 23, 24, 15, 16]] = [[100, 100], [200, 100], [105, 215],
                                             [195, 215], [100, 135], [200, 135]]
        body = np.zeros((33, 3))
        body[15] = [0.22, -0.1, 0.3]
        scores = np.ones(33)
        scores[15] = confidence
        world = [NS(x=.15, y=.23, z=.31)] * 21
        world[9] = NS(x=.15, y=.29, z=.33)
        image = [NS(x=hand_wrist_x / 320, y=130 / 240)] * 21
        image[9] = NS(x=(hand_wrist_x + 5) / 320, y=140 / 240)
        result = NS(hand_landmarks=[image], hand_world_landmarks=[world])
        return {joint['role']: joint for joint in PoseEngine(None)._hands(
            result, body, pixels, scores, 320, 240)}

    def test_mediapipe_matches_offsets_not_centres(self):
        joints = self.mediapipe_hands()
        self.assertEqual(len(joints), 20)
        middle = joints["left_middle_proximal"]
        np.testing.assert_allclose(middle["position"], [.22, -.04, .32], atol=1e-6)
        np.testing.assert_allclose(middle["pixel"], [105, 145], atol=1e-5)
        self.assertAlmostEqual(middle["confidence"], .72)

    def test_mediapipe_rejects_hidden_wrist_or_unrelated_hand(self):
        self.assertEqual(self.mediapipe_hands(confidence=.1), {})
        self.assertEqual(self.mediapipe_hands(hand_wrist_x=290), {})

    def test_pairing_is_anatomical_not_screen_side_or_detection_order(self):
        for reflect in [1, -1]:
            pt = lambda x: np.array([x * reflect, 0])
            wrists = {"left": pt(10), "right": pt(-10)}
            self.assertEqual(PoseEngine._assign_hand_sides([pt(-11), pt(8)], wrists, 20), ["right", "left"])
            self.assertEqual(PoseEngine._assign_hand_sides([pt(70), pt(-11)], wrists, 20), [None, "right"])

    def test_crossing_indistinguishable_wrists_does_not_swap_fingers(self):
        pt = lambda x: np.array([x, 0])
        wrists = {"left": pt(50), "right": pt(51)}
        self.assertEqual(PoseEngine._assign_hand_sides([pt(50), pt(51)], wrists, 20), [None, None])

    @staticmethod
    def rtmw_hands(hand_wrist_x=106, body_score=.8, hand_score=.6, finger_score=.9):
        points = np.zeros((133, 3))
        pixels = np.zeros((133, 2))
        scores = np.ones(133)
        pixels[[0, 5, 6, 9, 10, 11, 12, 15, 16]] = [[150, 80], [100, 120], [200, 120],
                                                       [100, 145], [200, 145], [105, 200], [195, 200],
                                                       [110, 330], [190, 330]]
        pixels[91] = [hand_wrist_x, 140]
        pixels[100] = pixels[91] + [5, 10]   # left middle proximal
        points[9, 2], points[91, 2], points[100, 2] = .3, .75, .77
        scores[9], scores[91], scores[100] = body_score, hand_score, finger_score
        pixels[112] = pixels[10]
        return {joint['role']: joint for joint in RtmwEngine(None)._joints(points, scores, pixels)}

    def test_rtmw_uses_body_wrist_origin_and_preserves_offsets(self):
        roles = self.rtmw_hands()
        middle = roles['left_middle_proximal']
        diff = np.array(middle['position']) - roles['left_lower_arm']['position']
        # Calibrate from the torso, not the nose/ankle height.
        m_per_pixel = .50 / np.hypot(5, 80)
        np.testing.assert_allclose(diff, [5 * m_per_pixel, 10 * m_per_pixel, .02], atol=1e-6)
        np.testing.assert_allclose(middle['pixel'], [105, 155], atol=1e-6)
        self.assertAlmostEqual(middle['confidence'], .6)
        hidden = self.rtmw_hands(finger_score=.1)
        self.assertEqual(hidden['left_middle_proximal']['tracking_state'], 'lost')
        self.assertEqual(hidden['left_middle_tip']['tracking_state'], 'lost')
        self.assertEqual(hidden['left_index_tip']['tracking_state'], 'tracked')

    def test_rtmw_rejects_unreliable_or_remote_hand_only(self):
        for roles in (self.rtmw_hands(body_score=.1), self.rtmw_hands(hand_score=.22),
                      self.rtmw_hands(hand_wrist_x=300)):
            self.assertNotIn('left_middle_proximal', roles)
            self.assertIn('right_middle_proximal', roles)
            self.assertIn('left_upper_arm', roles)


if __name__ == '__main__':
    unittest.main()
