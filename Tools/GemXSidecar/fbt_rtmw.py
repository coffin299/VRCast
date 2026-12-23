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


def _bbox_center_scale(width, height, padding=1.25):
    center = np.array([width * 0.5, height * 0.5], dtype=np.float32)
    scale = np.array([width, height], dtype=np.float32) * padding
    aspect = _INPUT_SIZE[0] / _INPUT_SIZE[1]
    if scale[0] > scale[1] * aspect:
        scale[1] = scale[0] / aspect
    else:
        scale[0] = scale[1] * aspect
    return center, scale


def _simcc_maximum(simcc_x, simcc_y, simcc_z):
    count, keypoints, _ = simcc_x.shape
    flat_x = simcc_x.reshape(count * keypoints, -1)
    flat_y = simcc_y.reshape(count * keypoints, -1)
    flat_z = simcc_z.reshape(count * keypoints, -1)
    locations = np.stack(
        (np.argmax(flat_x, axis=1), np.argmax(flat_y, axis=1), np.argmax(flat_z, axis=1)),
        axis=-1,
    ).astype(np.float32)
    scores = np.minimum(np.amax(flat_x, axis=1), np.amax(flat_y, axis=1))
    locations[scores <= 0.0] = -1.0
    return locations.reshape(count, keypoints, 3), scores.reshape(count, keypoints)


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

    def infer(self, bgr):
        import cv2

        if self._session is None:
            return [], False, []
        if bgr.shape[1] > 1280:
            height = int(round(bgr.shape[0] * 1280 / bgr.shape[1]))
            bgr = cv2.resize(bgr, (1280, height), interpolation=cv2.INTER_AREA)
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        height, width = rgb.shape[:2]
        self.input_width = width
        self.input_height = height
        if self._first:
            self._report("First frame: running RTMW3D-X")
            self._first = False

        center, scale = _bbox_center_scale(width, height)
        warp = _warp_matrix(center, scale, _INPUT_SIZE)
        crop = cv2.warpAffine(rgb, warp, _INPUT_SIZE, flags=cv2.INTER_LINEAR)
        tensor = ((crop.astype(np.float32) - _MEAN) / _STD).transpose(2, 0, 1)[None]
        measure = self.initializing
        started = time.perf_counter()
        outputs = self._session.run(None, {self._input_name: tensor})
        pose_ms = (time.perf_counter() - started) * 1000.0
        if len(outputs) < 3:
            self.initializing = False
            return [], False, []

        locations, scores = _simcc_maximum(outputs[0], outputs[1], outputs[2])
        keypoints = locations[0] / _SIMCC_SPLIT
        keypoints[:, 2] = (keypoints[:, 2] / (_INPUT_SIZE[1] / 2.0) - 1.0) * _Z_RANGE
        pixels = keypoints[:, :2] / np.array(_INPUT_SIZE, dtype=np.float32) * scale + center - 0.5 * scale
        joints = self._joints(keypoints, scores[0], pixels)
        required = (scores[0][5], scores[0][6], scores[0][11], scores[0][12])
        skeleton_ok = min(float(value) for value in required) >= 0.25
        self.initializing = False
        if measure:
            self._report(f"First frame: RTMW3D-X finished ({pose_ms:.0f} ms)")
        return joints, skeleton_ok, []

    def _joints(self, keypoints, scores, pixels):
        hips_index = (11, 12)
        shoulders = (5, 6)
        hips = (keypoints[hips_index[0]] + keypoints[hips_index[1]]) * 0.5
        shoulder = (keypoints[shoulders[0]] + keypoints[shoulders[1]]) * 0.5
        hips_pixel = (pixels[hips_index[0]] + pixels[hips_index[1]]) * 0.5
        shoulder_pixel = (pixels[shoulders[0]] + pixels[shoulders[1]]) * 0.5
        ears = (keypoints[3] + keypoints[4]) * 0.5
        ears_pixel = (pixels[3] + pixels[4]) * 0.5
        torso = shoulder - hips
        body_px = abs(float(((pixels[15][1] + pixels[16][1]) * 0.5) - pixels[0][1]))
        metres_per_pixel = 1.7 / body_px if body_px > 8.0 else 0.01

        def metric(index):
            # 画像 XY をメートルにし、深さは RTMW の腰相対 Z を使う
            return np.array([
                (pixels[index][0] - hips_pixel[0]) * metres_per_pixel,
                (pixels[index][1] - hips_pixel[1]) * metres_per_pixel,
                float(keypoints[index][2]),
            ], dtype=np.float32)

        anchors = {
            "hips": (hips, min(scores[11], scores[12]), hips_pixel),
            "spine": (hips + torso * 0.33, min(scores[11], scores[12], scores[5], scores[6]),
                      hips_pixel * 0.67 + shoulder_pixel * 0.33),
            "chest": (hips + torso * 0.67, min(scores[11], scores[12], scores[5], scores[6]),
                      hips_pixel * 0.33 + shoulder_pixel * 0.67),
            "upper_chest": (shoulder, min(scores[5], scores[6]), shoulder_pixel),
            "neck": (shoulder + (ears - shoulder) * 0.35, min(scores[5], scores[6], scores[3], scores[4]),
                     shoulder_pixel * 0.65 + ears_pixel * 0.35),
        }
        output = []
        for role, (point, score, pixel) in anchors.items():
            position = np.array([
                (pixel[0] - hips_pixel[0]) * metres_per_pixel,
                (pixel[1] - hips_pixel[1]) * metres_per_pixel,
                float(point[2]),
            ], dtype=np.float32)
            output.append(self._joint(role, position, score, pixel))
        for role, index in _BODY.items():
            output.append(self._joint(role, metric(index), scores[index], pixels[index]))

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
                for part, offset in zip(("proximal", "intermediate", "distal", "tip"), indexes):
                    index = start + offset
                    # A fingertip by itself cannot orient the chain above a lost knuckle.
                    chain_score = min(chain_score, scores[index])
                    output.append(self._joint(
                        f"{side}_{finger}_{part}", metric(index) + correction,
                        chain_score, pixels[index] + pixel_correction))
        return output

    @staticmethod
    def _joint(role, position, confidence, pixel):
        confidence = float(np.clip(confidence, 0.0, 1.0))
        return {
            "name": role,
            "role": role,
            "position": [float(value) for value in position],
            "rotation": [0.0, 0.0, 0.0, 1.0],
            "confidence": confidence,
            "tracking_state": "tracked" if confidence >= 0.25 else "lost",
            "pixel": [float(pixel[0]), float(pixel[1])],
        }
