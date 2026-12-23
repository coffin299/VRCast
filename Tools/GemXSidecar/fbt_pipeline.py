"""Packet boundary between camera observations, human pose and avatar retargeting.

Offline look-ahead operates on original observations, not a smoothed output.
The queue is limited in time (and count), independent of movie duration.
"""
from collections import deque
import math

AXES = {"confidence_xy": (0, 1), "confidence_z": (2,)}
MIN_EVIDENCE = .32
MAX_GAP = .36  # seconds between BOTH real endpoints, not time per side


def observation(engine, frame, frame_id, stamp_ns):
    joints, ok, _ = engine.infer(frame, capture_seconds=stamp_ns / 1e9)
    return {"version": 1, "model": engine.MODEL_NAME, "frame_id": frame_id,
            "timestamp_ns": str(stamp_ns), "input_width": engine.input_width,
            "input_height": engine.input_height, "skeleton_ok": ok, "joints": joints}


def estimate(solver, packet, inputs=None):
    # Never overwrite a raw record (including on a complete detection miss).
    t = int(packet["timestamp_ns"]) / 1e9
    joints = solver.update(packet["joints"] if inputs is None else inputs, t)
    if inputs is not None:
        # A future frame can constrain the actor, not manufacture an image measurement for
        # calibration or avatar root motion. Depth-only repair leaves measured XY intact.
        filled_xy = {j["role"] for j in inputs if j.get("repaired_xy")}
        if filled_xy:
            joints = [dict(j, tracking_state="inferred") if j["role"] in filled_xy else j for j in joints]
    return {**packet, "joints": joints, "skeleton_ok": bool(solver.has_pose),
            "pose_solver": "temporal_v1",
            "left_foot_contact": bool(solver.contacts["left"]),
            "right_foot_contact": bool(solver.contacts["right"])}


def diagnostic(raw, solved):
    return {**solved, "raw_skeleton_ok": raw["skeleton_ok"], "raw_joints": raw["joints"]}


def _quality(joint, key):
    return 0 if joint is None else joint.get(key, joint.get("confidence", 0))


def _body(joint):
    return not joint["role"].endswith(("_proximal", "_intermediate", "_distal", "_tip"))


class VideoLookahead:
    """Bracket missing body components independently with genuine past/future evidence.

    Never fill open-ended gaps or invent finger curls. The causal solver still
    handles anatomy, motion, outliers and fades. No future context is used live.
    """
    def __init__(self):
        self.pending = deque()
        self.previous = {}
        self.size = None

    def push(self, packet):
        ready = []
        now = int(packet["timestamp_ns"]) / 1e9
        size = (packet["input_width"], packet["input_height"])
        if size != self.size or (self.pending and now <= self.pending[-1][0]):
            ready.extend(self.finish())
            self.previous.clear()
            self.size = size
        roles = {j["role"]: j for j in packet["joints"] if _body(j)}
        self.pending.append((now, packet, roles))
        while len(self.pending) > 64 or now - self.pending[0][0] >= MAX_GAP:
            ready.append(self._take())
        return ready

    def finish(self):
        while self.pending:
            yield self._take()

    def _take(self):
        now, raw, roles = self.pending.popleft()
        output = {j["role"]: j for j in raw["joints"]}
        for (role, key), (past, before) in list(self.previous.items()):
            if now - past >= MAX_GAP:
                del self.previous[role, key]
                continue
            if _quality(roles.get(role), key) >= MIN_EVIDENCE:
                continue
            for future, _, next_roles in self.pending:
                if future - past > MAX_GAP:
                    break
                after = next_roles.get(role)
                if _quality(after, key) < MIN_EVIDENCE:
                    continue
                axes = AXES[key]
                span = future - past
                delta = [after["position"][i] - before["position"][i] for i in axes]
                # A cut, body switch or extreme outlier is not evidence for a path.
                if math.sqrt(sum(v*v for v in delta)) > .1 + 4.0 * span:
                    break
                alpha = (now - past) / span
                old = output.get(role)
                item = dict(old or before)
                if old is None:
                    item.update(confidence_xy=0., confidence_z=0., confidence=0.)
                    item.pop("pixel", None)
                item["position"] = list(item["position"])
                for i, diff in zip(axes, delta):
                    item["position"][i] = before["position"][i] + alpha * diff
                if key == "confidence_xy":
                    item["repaired_xy"] = True
                if key == "confidence_xy" and "pixel" in before and "pixel" in after:
                    item["pixel"] = [a + alpha*(b-a) for a, b in zip(before["pixel"], after["pixel"])]
                item[key] = .64 * min(_quality(before, key), _quality(after, key))
                item["tracking_state"] = "inferred"
                item["confidence"] = min(_quality(item, k) for k in AXES)
                output[role] = item
                break
        # A repair cannot become a new endpoint for a still longer repair.
        for role, joint in roles.items():
            for key in AXES:
                if _quality(joint, key) >= MIN_EVIDENCE:
                    self.previous[role, key] = (now, joint)
        return raw, list(output.values())
