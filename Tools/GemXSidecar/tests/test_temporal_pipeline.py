"""Confidence, observation/pose boundaries and finite offline look-ahead."""
import copy
import contextlib
import io
import json
import sys
import tempfile
import time
import unittest
from pathlib import Path
from types import SimpleNamespace as NS
from unittest.mock import patch

import cv2
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from fbt_pipeline import MAX_GAP, VideoLookahead
from fbt_rtmw import RtmwEngine, _simcc_maximum
import vrcast_fbt
from test_body_observations import by_role, marker_frame, MarkerSession, POSE, COLORS


def sample(t, z=0, xy=.9, depth=.9, include=True, width=320):
    return {"input_width": width, "input_height": 240, "timestamp_ns": str(int(t * 1e9)),
            "joints": [{"role": "left_lower_leg", "position": [t, -t, z], "pixel": [100*t, 1.],
                        "confidence": min(xy, depth), "confidence_xy": xy, "confidence_z": depth,
                        "tracking_state": "tracked" if min(xy, depth) >= .25 else "lost"}] if include else []}


def repaired(*records):
    q = VideoLookahead()
    out = []
    for record in records:
        out.extend(q.push(record))
    return out + list(q.finish())


class TemporalPipelineTests(unittest.TestCase):
    def test_axis_ambiguity_flat_twin_and_broad_modes_do_not_discard_xy(self):
        shape = (1, 5, 128)
        x, y, z = (np.zeros(shape, dtype=np.float32) for _ in range(3))
        for grid in (x, y, z):
            grid[:, :, 65] = .9
        z[0, 1, 85] = .89       # competing mode far from maximizer
        z[0, 2, :] = .9         # flat high pedestal
        z[0, 3, 64] = .88       # neighbour in the same narrow peak
        z[0, 4, 50:78] = .88    # wide nearly flat mode
        loc, xy, depth = _simcc_maximum(x, y, z)
        np.testing.assert_allclose(xy, .9)
        self.assertGreater(depth[0, 0], .85)
        self.assertGreater(depth[0, 3], .85)
        self.assertLess(max(depth[0, i] for i in (1, 2, 4)), .04)
        self.assertAlmostEqual(loc[0, 2, 2], 64)
        x[0, 2, 20] = np.nan
        self.assertEqual(_simcc_maximum(x, y, z)[1][0, 2], 0)

    def test_production_decoder_retains_knee_xy_with_unobserved_z(self):
        engine = RtmwEngine(None)
        engine._session = MarkerSession()
        engine._session.invalid = True
        joints, ok, _ = engine.infer(marker_frame())
        knee = by_role(joints)["right_lower_leg"]
        self.assertTrue(ok)
        self.assertGreater(knee["confidence_xy"], .8)
        self.assertEqual(knee["confidence_z"], 0)
        np.testing.assert_allclose(knee["pixel"], [596, 374], atol=4)
        self.assertLess(abs(knee["position"][2]), .01)

    def test_future_repairs_only_missing_component_without_rewriting_raw(self):
        old, missing, recovered = sample(0), sample(.04, -2.1, .85, 0), sample(.16, .24)
        missing["joints"][0]["position"][0] = .18  # XY was seen, not on an interpolated trajectory.
        before = copy.deepcopy(missing)
        raw, joints = repaired(old, missing, recovered)[1]
        self.assertEqual(raw, before)
        p = joints[0]
        np.testing.assert_allclose(p["position"], [.18, -.04, .06])
        self.assertEqual(p["confidence_xy"], .85)
        self.assertGreater(p["confidence_z"], .25)
        self.assertLess(p["confidence_z"], .9)

    def test_no_unbracketed_temporal_or_cross_cut_repairs(self):
        for records, idx in [
            ([sample(0, include=False), sample(.1)], 0),
            ([sample(0), sample(.1, include=False)], 1),
            ([sample(0), sample(.1, include=False), sample(MAX_GAP + .01)], 1),
            ([sample(0), sample(.1, include=False), sample(.2, width=800)], 1),
        ]:
            self.assertFalse(repaired(*records)[idx][1])
        records = [sample(0), sample(.1, z=0, depth=0), sample(.2, z=1.5)]
        self.assertEqual(repaired(*records)[1][1][0]["confidence_z"], 0)

    def test_live_entry_records_raw_locally_and_emits_compatible_small_packets(self):
        # Capture and inference run on the actual two-thread entry point.
        # Only weights and the final localhost socket are substituted.
        sent = []

        class Receiver:
            def sendto(self, data, target):
                self.target = target
                sent.append(data)

            def close(self):
                pass

        sock = Receiver()
        with tempfile.TemporaryDirectory() as temp:
            path, recording = Path(temp)/"capture.avi", Path(temp)/"poses.jsonl"
            w = cv2.VideoWriter(str(path), cv2.VideoWriter_fourcc(*"MJPG"), 10, (960, 540))
            self.assertTrue(w.isOpened())
            try:
                for i in range(8):
                    w.write(marker_frame(i*2))
            finally:
                w.release()
            args = NS(video=str(path), video_start_seconds=0, video_freeze=False, fps=10,
                      width=960, height=540, pose_port=39741, model_dir=temp,
                      backend="rtmw", delegate="cpu", parent_pid=0, record_observations=str(recording))
            def load(engine):
                engine._session = MarkerSession()
                return True
            deadline = time.monotonic() + 8
            with contextlib.redirect_stdout(io.StringIO()), patch.object(vrcast_fbt, "ensure_camera_packages"), \
                 patch.object(vrcast_fbt, "verify", return_value=(True, "ready")), \
                 patch.object(vrcast_fbt.socket, "socket", return_value=sock), \
                 patch.object(vrcast_fbt, "parent_alive", side_effect=lambda _: len(sent) < 4 and time.monotonic() < deadline), \
                 patch.object(RtmwEngine, "load", load):
                self.assertEqual(vrcast_fbt.run_camera(args), 0)
            self.assertEqual(sock.target, ("127.0.0.1", args.pose_port))
            self.assertEqual(len(sent), 4)
            wire = list(map(json.loads, sent))
            traces = list(map(json.loads, recording.read_text().splitlines()))
            stamps = [int(p["timestamp_ns"]) for p in wire]
            self.assertEqual(stamps, sorted(set(stamps)))
            for data, packet, trace in zip(sent, wire, traces):
                self.assertLess(len(data), 60000)
                self.assertEqual(packet["pose_solver"], "temporal_v1")
                self.assertEqual(packet["joints"], trace["joints"])
                self.assertIn("raw_joints", trace)
                self.assertNotIn("raw_joints", packet)
                self.assertTrue(packet["skeleton_ok"])

    def test_complete_offline_miss_uses_future_observations_and_preserves_raw(self):
        # Real MJPG container, source PTS, crop and preprocessing. Only replace ONNX
        # weights with a marker detector. Compare to running the identical raw
        # observations through the causal solver; missing decoder samples survive.
        from fbt_pose import TemporalPoseSolver
        with tempfile.TemporaryDirectory() as tmp:
            path, target = Path(tmp)/"move.avi", Path(tmp)/"out.jsonl"
            writer = cv2.VideoWriter(str(path), cv2.VideoWriter_fourcc(*"MJPG"), 20, (960, 540))
            self.assertTrue(writer.isOpened())
            try:
                for i in range(8):
                    f = marker_frame()
                    if i in (3, 4):
                        f[:] = 0
                    elif i >= 5:
                        # Shift only wrist/elbow between the real boundaries.
                        for idx in (7, 9):
                            x, y = POSE[idx]
                            cv2.circle(f, (x,y), 12, (0,0,0), -1)
                            cv2.circle(f, (x-38,y-25), 9, COLORS[idx][::-1].tolist(), -1)
                    writer.write(f)
            finally:
                writer.release()
            def load(engine):
                engine._session = MarkerSession()
                return True
            args = NS(video=str(path), export_jsonl=str(target), fps=20, sample_fps=20,
                      backend="rtmw", delegate="cpu", parent_pid=0, model_dir=tmp)
            with patch.object(vrcast_fbt, "ensure_camera_packages"), \
                 patch.object(vrcast_fbt, "verify", return_value=(True, "ready")), patch.object(RtmwEngine, "load", load):
                self.assertEqual(vrcast_fbt.export_video_poses(args), 0)
            packets = [json.loads(line) for line in target.read_text().splitlines()]
            self.assertEqual([int(p["timestamp_ns"]) for p in packets], list(range(0, 400000000, 50000000)))
            causal = TemporalPoseSolver()
            diffs = []
            for i, p in enumerate(packets):
                self.assertEqual(p["pose_solver"], "temporal_v1")
                self.assertIn("left_foot_contact", p)
                alternative = causal.update(p["raw_joints"], int(p["timestamp_ns"]) / 1e9)
                if i in (3, 4):
                    self.assertFalse(p["raw_skeleton_ok"])
                    self.assertTrue(p["skeleton_ok"])
                    self.assertEqual(by_role(p["joints"])["left_lower_arm"]["tracking_state"], "inferred")
                    wrist = lambda js: np.array(by_role(js)["left_lower_arm"]["position"])
                    diffs.append(np.linalg.norm(wrist(p["joints"]) - wrist(alternative)))
            self.assertGreater(max(diffs), .005)


if __name__ == "__main__":
    unittest.main()
