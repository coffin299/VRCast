"""RTMW3D-X ONNX の全身推論。前処理と SimCC 復号は rtmlib の手順に合わせる。"""

import time

import numpy as np

# COCO-WholeBody 133 点。体・足・手だけを VRCast の役割名へ写す
_BODY = {
    "head": 0,
    "left_shoulder": 5,
    "right_shoulder": 6,
    "left_upper_arm": 7,
    "right_upper_arm": 8,
    "left_lower_arm": 9,
    "right_lower_arm": 10,
    "left_hand": 9,
    "right_hand": 10,
    "left_upper_leg": 11,
    "right_upper_leg": 12,
    "left_lower_leg": 13,
    "right_lower_leg": 14,
    "left_foot": 15,
    "right_foot": 16,
    "left_toes": 17,
    "right_toes": 20,
}

_FINGERS = {
    "thumb": (1, 2, 3, 4),
    "index": (5, 6, 7, 8),
    "middle": (9, 10, 11, 12),
    "ring": (13, 14, 15, 16),
    "little": (17, 18, 19, 20),
}

_INPUT_SIZE = (288, 384)
_MEAN = np.array([123.675, 116.28, 103.53], dtype=np.float32)
_STD = np.array([58.395, 57.12, 57.375], dtype=np.float32)
_Z_RANGE = 2.1744869
_SIMCC_SPLIT = 2.0


def _rotate_point(point, angle_rad):
    sine, cosine = np.sin(angle_rad), np.cos(angle_rad)
    return np.array([[cosine, -sine], [sine, cosine]], dtype=np.float32) @ point


def _third_point(first, second):
    direction = first - second
    return second + np.array([-direction[1], direction[0]], dtype=np.float32)


def _warp_matrix(center, scale, output_size):
    import cv2

    source_width = float(scale[0])
    dest_width, dest_height = output_size
    source_dir = _rotate_point(np.array([0.0, source_width * -0.5], dtype=np.float32), 0.0)
    dest_dir = np.array([0.0, dest_width * -0.5], dtype=np.float32)
    source = np.zeros((3, 2), dtype=np.float32)
    source[0] = center
    source[1] = center + source_dir
    source[2] = _third_point(source[0], source[1])
    dest = np.zeros((3, 2), dtype=np.float32)
    dest[0] = [dest_width * 0.5, dest_height * 0.5]
    dest[1] = dest[0] + dest_dir
    dest[2] = _third_point(dest[0], dest[1])
    return cv2.getAffineTransform(source, dest)


def _padded_scale(width, height, padding):
    scale = np.array([width, height], dtype=np.float32) * padding
    aspect = _INPUT_SIZE[0] / _INPUT_SIZE[1]
    if scale[0] > scale[1] * aspect:
        scale[1] = scale[0] / aspect
    else:
        scale[0] = scale[1] * aspect
    return scale


def _bbox_center_scale(width, height):
    return np.array([width, height], dtype=np.float32) * 0.5, _padded_scale(width, height, 1.25)


def _upper_body_visible(pixels, scores):
    """Two separated shoulders and an independent head/elbow, not an isolated peak."""
    if min(scores[5], scores[6]) < .25:
        return False
    width = np.linalg.norm(pixels[5] - pixels[6])
    center = (pixels[5] + pixels[6]) * .5
    return width >= 10 and any(scores[i] >= .28 and
                               .15 * width < np.linalg.norm(pixels[i] - center) < 2.6 * width
                               for i in (0, 7, 8))


def _person_crop(pixels, scores, width, height, span, upper_visible, previous):
    """A top-down model needs a person-sized crop. None means search the full image."""
    shoulder = (pixels[5] + pixels[6]) * 0.5
    if np.min(scores[[5, 6, 11, 12]]) >= .35:
        hip = (pixels[11] + pixels[12]) * .5
    elif upper_visible and min(scores[5], scores[6]) >= .35:
        # Frame the visible upper body with room below for returning hips/legs.
        # This is a window extent, never a measured hip.
        span = 1.3 * np.linalg.norm(pixels[5] - pixels[6])
        hip = shoulder + (0, span)
    else:
        return None
    # Never tighten the crop onto just the head/trunk when feet or wrists vanish.
    # Leave room for returning limbs, and include visible extended limbs and toes.
    body = pixels[:23][scores[:23] >= 0.35]
    lo = np.minimum(body.min(axis=0), shoulder - np.array([1.55, 0.82]) * span)
    hi = np.maximum(body.max(axis=0), hip + np.array([1.55, 1.95]) * span)
    # On a partial body, don't spend resolution on guessed legs beyond the
    # image edge. Don't let a tiny, tentative person lock a postage-stamp ROI.
    lo, hi = np.maximum(lo, (0, 0)), np.minimum(hi, (width, height))
    center = ((lo + hi) * 0.5).astype(np.float32)
    size = _padded_scale(hi[0] - lo[0], max(hi[1] - lo[1], height * 0.22), 1.18)
    if previous is not None:
        # Dampen small window jitters, but expand immediately on a reach. Keep
        # the entire proposed window inside the new, smoothed window.
        old_center, old_size = previous
        lag = 0.35 * (old_center - center)
        center += lag
        needed = np.maximum(size + 2 * np.abs(lag), size + 0.45 * (old_size - size))
        size = _padded_scale(*needed, 1.0)
    if size[0] >= _padded_scale(width, height, 1.25)[0]:
        return None
    return center, size


def _simcc_maximum(simcc_x, simcc_y, simcc_z):
    """Keep the trained XY peak scores; judge missing/ambiguous depth separately."""
    def maximum(distribution):
        loc = np.argmax(distribution, axis=-1)
        peak = np.take_along_axis(distribution, loc[..., None], axis=-1)[..., 0]
        usable = np.isfinite(distribution).all(axis=-1) & (loc > 0) & (loc < distribution.shape[-1] - 1)
        return loc, np.where(usable, np.maximum(0, peak), 0)

    x, cx = maximum(simcc_x)
    y, cy = maximum(simcc_y)
    cx, cy = np.minimum(cx, 1), np.minimum(cy, 1)
    z, peak = maximum(simcc_z)
    # A wide *single* hill is typical for real Z. Its flank at a fixed bin
    # distance is not a second hypothesis. Look beyond the connected half-
    # height hill for a rival, and reject flat or nearly level distributions.
    n = simcc_z.shape[-1]
    bins = np.arange(n, dtype=np.int32)
    values = np.where(peak[..., None] > 0, simcc_z, 0)
    base = np.maximum(0, values.min(axis=-1))
    contrast = peak - base
    low = values < (base + .5 * contrast)[..., None]
    left = np.where(low & (bins < z[..., None]), bins, -1).max(axis=-1)
    right = np.where(low & (bins > z[..., None]), bins, n).min(axis=-1)
    outside = (bins < left[..., None]) | (bins > right[..., None])
    rival = np.maximum(base, np.max(values, where=outside, initial=0., axis=-1))
    margin = np.clip((peak - rival) / np.maximum(.30 * peak, 1e-6), 0, 1)
    top_width = np.count_nonzero(values >= (peak - .03 * contrast)[..., None], axis=-1)
    cz = np.where(top_width <= max(3, n // 10), np.minimum(peak, 1) * margin, 0)
    z = np.where(cz > 0, z, n * .5)
    return np.stack((x, y, z), axis=-1).astype(np.float32), np.minimum(cx, cy), cz


class RtmwEngine:
    """RTMW3D-X を ONNX Runtime で動かし、VRCast 用の関節点を返す。"""

    MODEL_NAME = "rtmw3d"

    def __init__(self, model_root, progress=None, delegate="gpu"):
        self.model_root = model_root
        self.progress = progress
        self.preferred_delegate = "gpu" if str(delegate).lower() == "gpu" else "cpu"
        self.device = "initializing"
        self.motion = "none"
        self.initializing = True
        self.error = None
        self.input_width = 0
        self.input_height = 0
        self._session = None
        self._input_name = "input"
        self._first = True
        self._crop = None
        self._metres_per_pixel = None
        self._last_anchor = None
        self._root_offsets = {}  # observed image offsets to pelvis, never avatar dimensions

    @property
    def status_device(self):
        return f"rtmw {self.device}"

    def _report(self, message):
        if self.progress is not None:
            self.progress(message)

    def _model_path(self):
        primary = self.model_root / "models" / "rtmw3d-x.onnx"
        secondary = self.model_root / "models" / "rtmw3d-x-fp16w.onnx"
        # CPU では読み込みの軽い FP16 重みを優先し、無ければ FP32 を使う
        if self.preferred_delegate == "cpu" and secondary.exists():
            return secondary
        if primary.exists():
            return primary
        if secondary.exists():
            return secondary
        return None

    def load(self):
        self._report("Python: importing ONNX Runtime")
        try:
            import onnxruntime as ort
        except ImportError:
            self.error = "runtime_missing"
            self._report("RTMW3D-X: ONNX Runtime is not installed")
            return False

        path = self._model_path()
        if path is None:
            self.error = "pose_model_missing"
            return False

        options = ort.SessionOptions()
        options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        providers = ["CPUExecutionProvider"]
        if self.preferred_delegate == "gpu":
            available = set(ort.get_available_providers())
            if "DmlExecutionProvider" in available:
                # DirectML は逐次実行とメモリパターン無効が前提
                options.enable_mem_pattern = False
                options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
                providers = ["DmlExecutionProvider", "CPUExecutionProvider"]
            elif "CUDAExecutionProvider" in available:
                providers = ["CUDAExecutionProvider", "CPUExecutionProvider"]

        self._report(f"RTMW3D-X: initializing on {self.preferred_delegate.upper()}")
        try:
            self._session = ort.InferenceSession(str(path), sess_options=options, providers=providers)
        except Exception as error:  # noqa: BLE001 - GPU が使えなければ CPU へ落とす
            if self.preferred_delegate != "gpu":
                self.error = "model_load_failed"
                self._report(f"RTMW3D-X load failed ({error})")
                return False
            self._report(f"RTMW3D-X GPU unavailable; retrying on CPU ({error})")
            options = ort.SessionOptions()
            self._session = ort.InferenceSession(
                str(path), sess_options=options, providers=["CPUExecutionProvider"])

        used = self._session.get_providers()
        self.device = "GPU" if used and used[0] != "CPUExecutionProvider" else "CPU"
        self._input_name = self._session.get_inputs()[0].name
        self._report(f"RTMW3D-X ready ({self.status_device})")
        return True

    def infer(self, bgr, capture_seconds=None):
        import cv2

        if self._session is None:
            return [], False, []
        if bgr.shape[1] > 1280:
            height = int(round(bgr.shape[0] * 1280 / bgr.shape[1]))
            bgr = cv2.resize(bgr, (1280, height), interpolation=cv2.INTER_AREA)
        height, width = bgr.shape[:2]
        now = time.monotonic() if capture_seconds is None else capture_seconds
        if ((width, height) != (self.input_width, self.input_height) or
                (self._last_anchor is not None and not 0 <= now - self._last_anchor <= .75)):
            self._crop = self._metres_per_pixel = self._last_anchor = None
            self._root_offsets.clear()
        self.input_width = width
        self.input_height = height
        if self._first:
            self._report("First frame: running RTMW3D-X")
            self._first = False

        center, scale = self._crop if self._crop is not None else _bbox_center_scale(width, height)
        warp = _warp_matrix(center, scale, _INPUT_SIZE)
        crop = cv2.warpAffine(bgr, warp, _INPUT_SIZE, flags=cv2.INTER_LINEAR)
        rgb = cv2.cvtColor(crop, cv2.COLOR_BGR2RGB)
        tensor = np.ascontiguousarray(((rgb.astype(np.float32) - _MEAN) / _STD).transpose(2, 0, 1)[None])
        measure = self.initializing
        started = time.perf_counter()
        outputs = self._session.run(None, {self._input_name: tensor})
        pose_ms = (time.perf_counter() - started) * 1000.0
        if len(outputs) < 3:
            self._crop = self._metres_per_pixel = None
            self.initializing = False
            return [], False, []

        locations, scores, depth_scores = _simcc_maximum(outputs[0], outputs[1], outputs[2])
        keypoints = locations[0] / _SIMCC_SPLIT
        # SimCC3D encodes Z against its own grid, not the image height. E.g.
        # (288,384,288) at split=2 has 576 Z bins; its zero-depth bin is 288.
        keypoints[:, 2] = (locations[0, :, 2] / (outputs[2].shape[-1] * 0.5) - 1.0) * _Z_RANGE
        pixels = keypoints[:, :2] / np.array(_INPUT_SIZE, dtype=np.float32) * scale + center - 0.5 * scale
        # Peaks on the model boundary or its black padding aren't observed
        # anatomy, even with a high SimCC score. Keep pixels in the image frame.
        inside = (np.all((pixels >= 0) & (pixels < (width, height)), axis=1)
                  & np.all((keypoints[:, :2] >= 1) & (keypoints[:, :2] < np.array(_INPUT_SIZE) - 1), axis=1))
        scores = np.where(inside, scores[0], 0.0)
        full = np.min(scores[[5, 6, 11, 12]]) >= .25
        torso_span = 0.
        if full:
            torso_span = max(np.linalg.norm((pixels[5] + pixels[6] - pixels[11] - pixels[12]) * .5),
                             np.linalg.norm(pixels[5] - pixels[6]))
        if full and torso_span < 10.0:
            # Several high scores on effectively one spot cannot anchor a 3D
            # body (or a crop); look again rather than drive a collapsed rig.
            scores[[5, 6, 11, 12]] = 0
            full = False
        upper = _upper_body_visible(pixels, scores)
        if upper or (max(scores[5], scores[6]) >= .25 and max(scores[11], scores[12]) >= .25):
            self._last_anchor = now
        depth_scores = np.minimum(depth_scores[0], scores)
        joints = self._joints(keypoints, scores, pixels, depth_scores)
        skeleton_ok = bool(full or upper)
        # One forward pass per camera frame. No supported torso restores full-frame
        # search on the next frame instead of perpetuating an empty crop.
        self._crop = _person_crop(pixels, scores, width, height, torso_span, upper, self._crop)
        self.initializing = False
        if measure:
            self._report(f"First frame: RTMW3D-X finished ({pose_ms:.0f} ms)")
        return joints, skeleton_ok, []

    def _torso_scale(self, pixels, keypoints, scores, depth_scores):
        # Weak-perspective XY scale inferred from a relatively rigid torso,
        # not standing height (which collapses when crouching or off camera).
        # Compensate for depth foreshortening. Ignore nearly axial segments,
        # whose projected length cannot constrain scale. Prefer the two torso
        # sides; use torso breadth when those are unavailable.
        for segments in (((5, 11, 0.50), (6, 12, 0.50)), ((5, 6, 0.38), (11, 12, 0.28))):
            candidates = []
            for a, b, length in segments:
                span = np.linalg.norm(pixels[a] - pixels[b])
                dz = float(keypoints[a, 2] - keypoints[b, 2])
                evidence = min(scores[a], scores[b], depth_scores[a], depth_scores[b])
                if evidence < .25 or span < 8.0 or abs(dz) >= length * 0.9:
                    continue
                candidates.append(float(np.sqrt(length * length - dz * dz) / span))
            if candidates:
                measured = float(np.median(candidates))
                # Smooth scale only; do not low-pass the performer's motion.
                old = self._metres_per_pixel
                self._metres_per_pixel = measured if old is None else old + 0.25 * (measured - old)
                break
        if self._metres_per_pixel is not None:
            return self._metres_per_pixel
        # No trustworthy Z or previous metric scale: a planar shoulder-width
        # approximation is enough to place visible limbs, even in a wide shot.
        width = np.linalg.norm(pixels[5] - pixels[6])
        if min(scores[5], scores[6]) >= .25 and width >= 10:
            return .38 / width
        return 1.7 / max(self.input_height, 170)

    def _joints(self, keypoints, scores, pixels, depth_scores=None):
        if depth_scores is None:
            depth_scores = scores
        hips_index = (11, 12)
        shoulders = (5, 6)
        hips = (keypoints[hips_index[0]] + keypoints[hips_index[1]]) * 0.5
        shoulder = (keypoints[shoulders[0]] + keypoints[shoulders[1]]) * 0.5
        hips_pixel = (pixels[hips_index[0]] + pixels[hips_index[1]]) * 0.5
        shoulder_pixel = (pixels[shoulders[0]] + pixels[shoulders[1]]) * 0.5
        ears = (keypoints[3] + keypoints[4]) * 0.5
        ears_pixel = (pixels[3] + pixels[4]) * 0.5
        metres_per_pixel = self._torso_scale(pixels, keypoints, scores, depth_scores)
        if min(scores[11], scores[12]) >= .25:
            self._root_offsets = {i: hips_pixel - pixels[i] for i in (11, 12, 5, 6) if scores[i] >= .25}
        else:
            # A missing hip maps to an arbitrary argmax, not a metric origin.
            # Recover the origin from the remaining hips/shoulders when possible.
            candidates = [pixels[i] + offset for i, offset in self._root_offsets.items() if scores[i] >= .25]
            if candidates:
                hips_pixel = np.median(candidates, axis=0)
            elif max(scores[11], scores[12]) >= .25:
                i = 11 if scores[11] >= .25 else 12
                hips_pixel = pixels[i]
                if min(scores[5], scores[6]) >= .25:
                    hips_pixel = hips_pixel + (pixels[6] - pixels[5]) * (.355 if i == 11 else -.355)
            elif min(scores[5], scores[6]) >= .25:
                # A coordinate origin, not a hip measurement. Never promote
                # its score or trust a missing hip's arbitrary argmax.
                hips_pixel = shoulder_pixel + (0, .50 / metres_per_pixel)
            else:
                # Keep isolated raw image observations; the pose solver still
                # requires coherent torso geometry to acquire a skeleton.
                hips_pixel = np.array((self.input_width, self.input_height)) * .5
        # A zero-weight bin for one hip must not shift every healthy Z. RTMW's
        # Z is already root-relative; when neither hip is observed use zero.
        valid_hips = [i for i in (11, 12) if depth_scores[i] >= .25]
        hips[2] = np.mean(keypoints[valid_hips, 2]) if valid_hips else 0
        torso = shoulder - hips

        def metric(index):
            # 画像 XY をメートルにし、深さは RTMW の腰相対 Z を使う
            return np.array([
                (pixels[index][0] - hips_pixel[0]) * metres_per_pixel,
                (pixels[index][1] - hips_pixel[1]) * metres_per_pixel,
                float(keypoints[index][2] - hips[2]),
            ], dtype=np.float32)

        anchors = {
            "hips": (hips, (11, 12), hips_pixel),
            "spine": (hips + torso * 0.33, (11, 12, 5, 6), hips_pixel * 0.67 + shoulder_pixel * 0.33),
            "chest": (hips + torso * 0.67, (11, 12, 5, 6), hips_pixel * 0.33 + shoulder_pixel * 0.67),
            "upper_chest": (shoulder, (5, 6), shoulder_pixel),
            "neck": (shoulder + (ears - shoulder) * 0.35, (5, 6, 3, 4), shoulder_pixel * 0.65 + ears_pixel * 0.35),
        }
        output = []
        for role, (point, indexes, pixel) in anchors.items():
            position = np.array([
                (pixel[0] - hips_pixel[0]) * metres_per_pixel,
                (pixel[1] - hips_pixel[1]) * metres_per_pixel,
                float(point[2] - hips[2]),
            ], dtype=np.float32)
            output.append(self._joint(role, position, min(scores[i] for i in indexes), pixel,
                                      min(depth_scores[i] for i in indexes)))
        for role, index in _BODY.items():
            output.append(self._joint(role, metric(index), scores[index], pixels[index], depth_scores[index]))

        # WholeBody has two wrist estimates per side (body and hand). Do not
        # use a hand-head offset or depth origin as an actual wrist bend.
        wrist_radius = max(10.0, 0.45 * max(np.linalg.norm(pixels[5] - pixels[6]),
                                             np.linalg.norm(shoulder_pixel - hips_pixel)))
        for side, start, body_wrist in (("left", 91, 9), ("right", 112, 10)):
            wrist_score = min(scores[start], scores[body_wrist])
            if wrist_score < 0.25 or np.linalg.norm(pixels[start] - pixels[body_wrist]) > wrist_radius:
                continue
            correction = metric(body_wrist) - metric(start)
            pixel_correction = pixels[body_wrist] - pixels[start]
            for finger, indexes in _FINGERS.items():
                chain_score = wrist_score
                depth_score = min(depth_scores[start], depth_scores[body_wrist])
                for part, offset in zip(("proximal", "intermediate", "distal", "tip"), indexes):
                    index = start + offset
                    # A fingertip by itself cannot orient the chain above a lost knuckle.
                    chain_score = min(chain_score, scores[index])
                    depth_score = min(depth_score, depth_scores[index])
                    output.append(self._joint(
                        f"{side}_{finger}_{part}", metric(index) + correction,
                        chain_score, pixels[index] + pixel_correction, depth_score))
        return output

    @staticmethod
    def _joint(role, position, xy, pixel, depth):
        xy, depth = float(np.clip(xy, 0, 1)), float(np.clip(depth, 0, 1))
        confidence = min(xy, depth)
        return {
            "name": role,
            "role": role,
            "position": [float(value) for value in position],
            "rotation": [0.0, 0.0, 0.0, 1.0],
            "confidence": confidence,
            "confidence_xy": xy,
            "confidence_z": depth,
            "tracking_state": "tracked" if confidence >= 0.25 else "lost",
            "pixel": [float(pixel[0]), float(pixel[1])],
        }
