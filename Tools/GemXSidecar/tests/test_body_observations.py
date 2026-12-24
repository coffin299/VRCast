"""Exercise the production crop, SimCC decode and packet writer without licensed weights."""
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace as NS
from unittest.mock import patch

import cv2
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import vrcast_fbt
from fbt_infer import PoseEngine
from fbt_rtmw import RtmwEngine


# Asymmetric, front-facing person at the right of a landscape image.
POSE = {0: (642, 84), 5: (694, 152), 6: (587, 151), 7: (745, 207),
        8: (561, 217), 9: (785, 151), 10: (548, 258), 11: (675, 281),
        12: (609, 280), 13: (712, 340), 14: (596, 374), 15: (722, 418),
        16: (577, 467), 17: (734, 429), 20: (559, 478)}
COLORS = {i: np.array([224, 40 + 56 * (n // 4), 40 + 56 * (n % 4)])
          for n, i in enumerate(POSE)}


def marker_frame(shift=0, hidden=()):
    frame = np.zeros((540, 960, 3), dtype=np.uint8)
    for i, (x, y) in POSE.items():
        if i not in hidden:
            cv2.circle(frame, (x + shift, y), 9, COLORS[i][::-1].tolist(), -1)
    return frame


class MarkerSession:
    """ONNX substitute only: localize painted keypoints IN the warped RGB input.

    It does not know the camera image size, crop transform or expected pixels.
    Returns SimCC peaks using an independently specified camera depth per knee.
    """
    def __init__(self, z_bins=576):
        self.z_bins = z_bins
        self.shoulder_spans = []
        self.invalid = False
        self.collapsed_torso = False

    def run(self, _, inputs):
        tensor = inputs['input']
        assert tensor.shape == (1, 3, 384, 288)
        rgb = (tensor[0].transpose(1, 2, 0) * [58.395, 57.12, 57.375] + [123.675, 116.28, 103.53])
        maps = [np.zeros((1, 133, n), dtype=np.float32) for n in (576, 768, self.z_bins)]
        observed = {}
        for i, color in COLORS.items():
            y, x = np.where(np.max(np.abs(rgb - color), axis=2) < 22)
            if not x.size:
                continue
            observed[i] = x.mean()
            z = self.z_bins // 2
            if i == 13:  # left knee toward camera, right knee away
                z -= self.z_bins // 16
            if i == 14:
                z += self.z_bins // 16
            for grid, peak in zip(maps, (round(2 * x.mean()), round(2 * y.mean()), z)):
                grid[0, i, peak] = .85
        if self.invalid:
            maps[1][0, 15] = 0
            maps[1][0, 15, 30] = .99  # in padded region, not on the camera image
            maps[2][0, 14] = .9       # no depth evidence despite strong XY
            maps[0][0, 7, 100] = np.inf
        if self.collapsed_torso:
            # All four anchor peaks are strong but coincide in the image.
            for grid, peak in zip(maps[:2], (288, 384)):
                grid[0, [5, 6, 11, 12], :] = 0
                grid[0, [5, 6, 11, 12], peak] = .98
        self.shoulder_spans.append(abs(observed.get(5, 0) - observed.get(6, 0)))
        return maps


def by_role(joints):
    return {j['role']: j for j in joints}


class BodyObservationTests(unittest.TestCase):
    def test_tracking_crop_keeps_source_pixels_and_reacquires_outside_last_crop(self):
        engine = RtmwEngine(None)
        session = engine._session = MarkerSession()
        for number, frame in enumerate((marker_frame(), marker_frame(), np.zeros((540, 960, 3), np.uint8),
                                        marker_frame(-465))):
            joints, ok, _ = engine.infer(frame)
            self.assertEqual(ok, number != 2)
            if ok:
                p = by_role(joints)['left_lower_leg']
                shift = -465 if number == 3 else 0
                np.testing.assert_allclose(p['pixel'], (POSE[13][0] + shift, POSE[13][1]), atol=3.5)
                self.assertEqual(p['tracking_state'], 'tracked')
        first, cropped, missed, wide = session.shoulder_spans
        self.assertGreater(cropped, first * 1.8)  # more actual model pixels, not a moving output origin
        self.assertEqual(missed, 0)
        self.assertAlmostEqual(wide, first, delta=2)

    def test_inverse_depth_scale_depends_on_depth_bins_not_image_height(self):
        for z_bins in (576, 768):
            with self.subTest(z_bins=z_bins):
                engine = RtmwEngine(None)
                engine._session = MarkerSession(z_bins)
                joints, ok, _ = engine.infer(marker_frame())
                self.assertTrue(ok)
                roles = by_role(joints)
                self.assertAlmostEqual(roles['hips']['position'][2], 0, places=6)
                for side, sign in (('left', -1), ('right', 1)):
                    self.assertAlmostEqual(roles[f'{side}_lower_leg']['position'][2],
                                           sign * 2.1744869 / 8, places=5)

    def test_one_missing_foot_does_not_disable_opposite_leg_or_crop_out_a_returning_foot(self):
        engine = RtmwEngine(None)
        engine._session = MarkerSession()
        for missing, states in (((13, 15, 17), ('lost', 'tracked')),
                                ((14, 16, 20), ('tracked', 'lost')),
                                ((), ('tracked', 'tracked'))):
            joints, ok, _ = engine.infer(marker_frame(hidden=missing))
            self.assertTrue(ok)
            feet = [by_role(joints)[side + '_foot'] for side in ('left', 'right')]
            self.assertEqual(tuple(p['tracking_state'] for p in feet), states)
            for p, i in zip(feet, (15, 16)):
                if i not in missing:
                    np.testing.assert_allclose(p['pixel'], POSE[i], atol=3.5)

    def test_isolated_or_collapsed_torso_is_not_used_or_followed(self):
        engine = RtmwEngine(None)
        session = engine._session = MarkerSession()
        engine.infer(marker_frame())
        # Two shoulders alone are not enough evidence for an upper-body ROI.
        _, ok, _ = engine.infer(marker_frame(hidden=set(POSE) - {5, 6}))
        self.assertFalse(ok)
        self.assertTrue(engine.infer(marker_frame(-465))[1])
        session.collapsed_torso = True
        joints, ok, _ = engine.infer(marker_frame(-465))
        self.assertFalse(ok)
        self.assertEqual(by_role(joints)['hips']['tracking_state'], 'lost')
        session.collapsed_torso = False
        self.assertTrue(engine.infer(marker_frame())[1])
        self.assertAlmostEqual(session.shoulder_spans[-1], session.shoulder_spans[0], delta=2)

    def test_invalid_depth_nonfinite_logit_and_image_padding_only_lose_affected_joints(self):
        engine = RtmwEngine(None)
        engine._session = MarkerSession()
        engine._session.invalid = True
        joints, ok, _ = engine.infer(marker_frame())
        self.assertTrue(ok)
        json.dumps(joints, allow_nan=False)
        roles = by_role(joints)
        for role in ('left_foot', 'right_lower_leg', 'left_upper_arm'):
            self.assertEqual(roles[role]['tracking_state'], 'lost')
        for role in ('right_foot', 'left_lower_leg', 'hips'):
            self.assertEqual(roles[role]['tracking_state'], 'tracked')

    def test_changing_ankles_and_nose_cannot_recalibrate_arms_or_lower_leg_depth(self):
        pixels = np.zeros((133, 2))
        points = np.zeros((133, 3))
        scores = np.zeros(133)
        for i, pixel in POSE.items():
            pixels[i], scores[i] = pixel, .9
        # Foreshortened 0.5 m torso: 0.40 m in image, 0.30 m in depth.
        pixels[[5, 6, 11, 12]] = [[680, 110], [600, 110], [680, 210], [600, 210]]
        points[[5, 6], 2], points[[11, 12], 2] = .4, .1
        pixels[9] = [750, 210]
        engine = RtmwEngine(None)
        for ankle_y, nose_y, score in ((470, 80, .9), (305, 135, .9), (82, 80, 0)):
            pixels[[15, 16], 1], scores[[15, 16]], pixels[0, 1] = ankle_y, score, nose_y
            roles = by_role(engine._joints(points, scores, pixels))
            self.assertAlmostEqual(roles['left_hand']['position'][0], 110 * .004, places=6)
            self.assertAlmostEqual(roles['upper_chest']['position'][2], .30, places=6)
            self.assertAlmostEqual(roles['hips']['position'][2], 0, places=6)

    def test_mediapipe_marks_off_camera_absent_and_invalid_landmarks_lost(self):
        world = [NS(x=.1, y=.3, z=-.2) for _ in range(33)]
        image = [NS(x=.4, y=.7, visibility=.95, presence=.91) for _ in range(33)]
        world[13].x = np.nan
        image[27].y = 1.03
        image[28].presence = .12
        del image[25].presence  # older API with visibility only
        joints, _, _, conf = PoseEngine(None)._body_joints(world, image, 640, 480)
        json.dumps(joints, allow_nan=False)
        self.assertAlmostEqual(conf[25], .95)
        roles = by_role(joints)
        for name in ('left_foot', 'right_foot', 'left_upper_arm'):
            self.assertEqual(roles[name]['tracking_state'], 'lost')
        self.assertEqual(roles['left_lower_leg']['tracking_state'], 'tracked')
        self.assertAlmostEqual(roles['right_hand']['confidence'], .91)

    def test_offline_video_export_writes_native_v1_packets(self):
        with tempfile.TemporaryDirectory() as tmp:
            video = str(Path(tmp) / 'markers.avi')
            target = Path(tmp) / 'out.jsonl'
            w = cv2.VideoWriter(video, cv2.VideoWriter_fourcc(*'MJPG'), 10, (960, 540))
            self.assertTrue(w.isOpened())
            try:
                for move in (0, 12, 25):
                    w.write(marker_frame(move))
            finally:
                w.release()
            def load(engine):
                engine._session = MarkerSession()
                return True
            args = NS(video=video, export_jsonl=str(target), fps=10, sample_fps=10,
                      backend='rtmw', delegate='cpu', parent_pid=0, model_dir=tmp)
            with patch.object(vrcast_fbt, 'ensure_camera_packages'), \
                 patch.object(vrcast_fbt, 'verify', return_value=(True, 'ready')), patch.object(RtmwEngine, 'load', load):
                self.assertEqual(vrcast_fbt.export_video_poses(args), 0)
            packets = [json.loads(line) for line in target.read_text().splitlines()]
            self.assertEqual([p['frame_id'] for p in packets], [1, 2, 3])
            for i, p in enumerate(packets):
                self.assertEqual((p['version'], p['model'], p['input_width'], p['input_height'], p['skeleton_ok']),
                                 (1, 'rtmw3d', 960, 540, True))
                np.testing.assert_allclose(by_role(p['joints'])['left_foot']['pixel'],
                                           (POSE[15][0] + (0, 12, 25)[i], POSE[15][1]), atol=4)


if __name__ == '__main__':
    unittest.main()
