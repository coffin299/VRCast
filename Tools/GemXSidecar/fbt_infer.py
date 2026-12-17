"""GEM-X の Body Pose と Hand Pose を 1 フレームずつ推論する。

motion-video の動画ファイル入力は呼ばない。時間窓を直接渡せない間は pose のままにする。
"""

import time

import numpy as np

# 制御点と指。SOMA の関節名は実行時の名前と完全一致したときだけ役割を付ける。
ROLES = {
    "hips": ("hips", "hip", "pelvis", "root"),
    "spine": ("spine", "spine1"),
    "chest": ("chest", "spine2"),
    "upper_chest": ("upperchest", "upper_chest", "spine3"),
    "neck": ("neck", "neck1", "neck2"),
    "head": ("head",),
    "left_shoulder": ("leftshoulder", "left_shoulder", "lshoulder"),
    "right_shoulder": ("rightshoulder", "right_shoulder", "rshoulder"),
    "left_upper_arm": ("leftupperarm", "left_upper_arm", "leftarm"),
    "right_upper_arm": ("rightupperarm", "right_upper_arm", "rightarm"),
    "left_lower_arm": ("leftlowerarm", "left_lower_arm", "leftforearm", "leftelbow"),
    "right_lower_arm": ("rightlowerarm", "right_lower_arm", "rightforearm", "rightelbow"),
    "left_hand": ("lefthand", "left_hand", "leftwrist", "left_wrist"),
    "right_hand": ("righthand", "right_hand", "rightwrist", "right_wrist"),
    "left_upper_leg": ("leftupperleg", "left_upper_leg", "leftupleg", "leftleg", "lefthip"),
    "right_upper_leg": ("rightupperleg", "right_upper_leg", "rightupleg", "rightleg", "righthip"),
    "left_lower_leg": ("leftlowerleg", "left_lower_leg", "leftshin", "leftknee"),
    "right_lower_leg": ("rightlowerleg", "right_lower_leg", "rightshin", "rightknee"),
    "left_foot": ("leftfoot", "left_foot", "leftankle", "left_ankle"),
    "right_foot": ("rightfoot", "right_foot", "rightankle", "right_ankle"),
}

# Humanoid の指 15 関節 × 左右。番号の違う呼び方を同じ役割へ寄せる。
FINGERS = ("thumb", "index", "middle", "ring", "little")
FINGER_PARTS = (
    ("proximal", ("1", "proximal", "metacarpal")),
    ("intermediate", ("2", "intermediate")),
    ("distal", ("3", "distal")),
)


def normalize(name):
    """比較用に記号を除いて小文字にする。"""
    return "".join(character for character in name.lower() if character.isalnum())


def finger_role(normalized):
    """指の関節名なら left_thumb_proximal のような役割を返す。"""
    side = None
    if normalized.startswith("left") or normalized.startswith("l"):
        side = "left"
    elif normalized.startswith("right") or normalized.startswith("r"):
        side = "right"
    if side is None:
        return None
    for finger in FINGERS:
        if finger not in normalized:
            continue
        for part, tokens in FINGER_PARTS:
            if any(token in normalized for token in tokens):
                return f"{side}_{finger}_{part}"
    return None


def assign_roles(names):
    """関節名を役割へ 1 対 1 で割り当てる。一致しなかった名前は役割なし。"""
    roles = {}
    used = set()
    normalized = [normalize(name) for name in names]
    for role, aliases in ROLES.items():
        for alias in aliases:
            key = normalize(alias)
            for index, value in enumerate(normalized):
                if index in used or value != key:
                    continue
                roles[index] = role
                used.add(index)
                break
            if role in roles.values():
                break
    for index, value in enumerate(normalized):
        if index in used:
            continue
        finger = finger_role(value)
        if finger is not None and finger not in roles.values():
            roles[index] = finger
            used.add(index)
    return roles


def matrix_to_quaternion(matrix):
    """3x3 回転行列を xyzw の四元数にする。"""
    trace = matrix[0, 0] + matrix[1, 1] + matrix[2, 2]
    if trace > 0.0:
        scale = np.sqrt(trace + 1.0) * 2.0
        return [
            float((matrix[2, 1] - matrix[1, 2]) / scale),
            float((matrix[0, 2] - matrix[2, 0]) / scale),
            float((matrix[1, 0] - matrix[0, 1]) / scale),
            float(0.25 * scale),
        ]
    if matrix[0, 0] > matrix[1, 1] and matrix[0, 0] > matrix[2, 2]:
        scale = np.sqrt(1.0 + matrix[0, 0] - matrix[1, 1] - matrix[2, 2]) * 2.0
        return [
            float(0.25 * scale),
            float((matrix[0, 1] + matrix[1, 0]) / scale),
            float((matrix[0, 2] + matrix[2, 0]) / scale),
            float((matrix[2, 1] - matrix[1, 2]) / scale),
        ]
    if matrix[1, 1] > matrix[2, 2]:
        scale = np.sqrt(1.0 + matrix[1, 1] - matrix[0, 0] - matrix[2, 2]) * 2.0
        return [
            float((matrix[0, 1] + matrix[1, 0]) / scale),
            float(0.25 * scale),
            float((matrix[1, 2] + matrix[2, 1]) / scale),
            float((matrix[0, 2] - matrix[2, 0]) / scale),
        ]
    scale = np.sqrt(1.0 + matrix[2, 2] - matrix[0, 0] - matrix[1, 1]) * 2.0
    return [
        float((matrix[0, 2] + matrix[2, 0]) / scale),
        float((matrix[1, 2] + matrix[2, 1]) / scale),
        float(0.25 * scale),
        float((matrix[1, 0] - matrix[0, 1]) / scale),
    ]


class PoseEngine:
    """重みが揃っているときだけ GEM を読み、最新フレームを 1 枚推論する。"""

    def __init__(self, model_root, progress=None):
        self.model_root = model_root
        self.progress = progress
        self._torch = None
        self.device = "cpu"
        self.motion = "unavailable_streaming"
        self._body = None
        self._hand = None
        self._detector = None
        self._names = None
        self._roles = None
        self._last_hand_timestamp = 0
        self.detector_device = "cpu"
        self.hand_device = "cpu"
        self.initializing = True
        self._first_inference = True
        self._first_detector = True
        self._first_body_pose = True
        self._first_hand_pose = True
        self.error = None

    def load(self):
        """Body Pose と軽量な MediaPipe Hand Landmarker を読み込む。"""
        self._report("Python: importing PyTorch")
        import torch
        self._torch = torch
        self._report("Python: importing MediaPipe")
        import mediapipe as mp
        from mediapipe.tasks import python as mp_python
        from mediapipe.tasks.python import vision as mp_vision
        self._report("Python: importing GEM-X model runtime")
        from gem.inference.pose import load_predictor

        # CUDA が無ければ CPU と分かるようにする（動作した数値は測ってから出す）
        self.device = "cuda" if torch.cuda.is_available() else "cpu"
        weights = self.model_root / "weights"
        soma = self.model_root / "soma"
        self._report(f"GEM-X: loading Body Pose weights on {self.device} (first load can take a while)")
        load_started = time.perf_counter()
        self._body, _release = load_predictor(
            str(weights / "body_s240000.ckpt"),
            task="body",
            release="body",
            soma_assets=str(soma),
            device=self.device,
        )
        self._report(
            f"GEM-X: Body Pose weights loaded in {time.perf_counter() - load_started:.1f}s; preparing person detector")
        # SOMA の geometry/runtime は初回 predict まで遅延初期化のため、
        # ここでは触らず、関節位置が生成された後に名前を取得する。
        self._names = None
        self._roles = {}
        from gem.common.detectors import YOLOXONNX
        try:
            self._detector = YOLOXONNX(
                str(weights / "yolox_humanart.onnx"), score_thr=0.3, device=self.device)
            self.detector_device = self.device
        except Exception as error:  # noqa: BLE001 - CUDA EP unavailable: preserve CPU tracking
            self._report(f"CUDA person detector unavailable; using CPU ({error})")
            self._detector = YOLOXONNX(
                str(weights / "yolox_humanart.onnx"), score_thr=0.3, device="cpu")
            self.detector_device = "cpu"
        self._report(f"Person detector ready on {self.detector_device}")
        hand_path = self.model_root / "models" / "hand_landmarker.task"
        if hand_path.exists():
            self._report("Loading MediaPipe Hand Landmarker")
            self._mp = mp
            hand_options = dict(
                running_mode=mp_vision.RunningMode.VIDEO,
                num_hands=2,
                min_hand_detection_confidence=0.5,
                min_hand_presence_confidence=0.4,
                min_tracking_confidence=0.5,
            )

            def create_hand(delegate):
                return mp_vision.HandLandmarker.create_from_options(
                    mp_vision.HandLandmarkerOptions(
                        base_options=mp_python.BaseOptions(
                            model_asset_path=str(hand_path), delegate=delegate),
                        **hand_options,
                    )
                )

            gpu_delegate = getattr(getattr(mp_python.BaseOptions, "Delegate", None), "GPU", None)
            if self.device == "cuda" and gpu_delegate is not None:
                try:
                    self._hand = create_hand(gpu_delegate)
                    self.hand_device = "gpu"
                except (RuntimeError, ValueError) as error:
                    self._report(f"MediaPipe GPU unavailable; using CPU ({error})")
                    self._hand = create_hand(mp_python.BaseOptions.Delegate.CPU)
            else:
                self._hand = create_hand(mp_python.BaseOptions.Delegate.CPU)
            self._report(f"MediaPipe Hand Landmarker ready on {self.hand_device}")
        else:
            self._mp = None
            self.error = self.error or "hand_model_missing"
        # 公式の motion-video は動画ファイル向けなので、ライブでは使わない
        self.motion = "unavailable_streaming"
        self._report("Inference models loaded")
        return self.error is None

    @property
    def status_device(self):
        """現在選択されている各推論デバイスを短く表示する。"""
        return f"body {self.device}, det {self.detector_device}, hands {self.hand_device}"

    def _report(self, message):
        """長いモデル初期化の現在位置を Sidecar のログへ送る。"""
        if self.progress is not None:
            self.progress(message)

    @staticmethod
    def _joint_names(predictor, expected_count=None):
        """遅延初期化した SOMA ランタイムから出力順の関節名を探す。"""
        queue = [predictor]
        visited = set()
        child_attributes = (
            "geometry", "body_model", "runtime", "soma", "layer", "skeleton", "rig", "model", "template",
        )
        while queue and len(visited) < 64:
            owner = queue.pop(0)
            if owner is None or id(owner) in visited:
                continue
            visited.add(id(owner))
            for attribute in (
                "_public_joint_names", "public_joint_names", "joint_names", "bone_names", "names",
            ):
                try:
                    value = getattr(owner, attribute, None)
                    names = list(value) if value is not None and not isinstance(value, (str, bytes)) else []
                except (AttributeError, RuntimeError, TypeError, ValueError):
                    names = []
                if names:
                    names = [str(name) for name in names]
                    # SOMA は Root を含む78名を公開する一方、BodyGeometryの
                    # joints_camera は Root を除く77点（Hipsが先頭）を返す。
                    if (expected_count is not None and len(names) == expected_count + 1
                            and normalize(names[0]) == "root"):
                        names = names[1:]
                    if expected_count is None or len(names) == expected_count:
                        return names
            for attribute in child_attributes:
                try:
                    child = getattr(owner, attribute, None)
                except (AttributeError, RuntimeError, TypeError, ValueError):
                    child = None
                if child is not None and id(child) not in visited:
                    queue.append(child)
        return None

    def infer(self, bgr):
        """BGR の 1 フレームから関節配列を作る。人や手が無いときは状態を lost にする。"""
        import cv2
        from gem.inference.inputs import pose_intrinsics

        if self._first_inference:
            self._report("First frame: converting camera image")
            self._first_inference = False
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        height, width = rgb.shape[:2]
        measure_detector = self._first_detector
        if measure_detector:
            self._report(f"First frame: running person detector on {self.detector_device}")
            self._first_detector = False
        detector_started = time.perf_counter()
        boxes_xyxy, scores = self._detector.detect(bgr)
        if measure_detector:
            self._report(f"First frame: person detector finished in {time.perf_counter() - detector_started:.1f}s")
        boxes_xyxy = np.asarray(boxes_xyxy, dtype=np.float32).reshape(-1, 4)
        scores = np.asarray(scores, dtype=np.float32).reshape(-1)
        if len(boxes_xyxy) == 0 or len(scores) == 0:
            return [], False, []

        # ライブでは動画用 detect_track を1フレームごとに作り直さず、
        # 検出枠からGEM-Xが受け取る正方形crop [中心X, 中心Y, サイズ] を作る。
        box_width = np.maximum(0.0, boxes_xyxy[:, 2] - boxes_xyxy[:, 0])
        box_height = np.maximum(0.0, boxes_xyxy[:, 3] - boxes_xyxy[:, 1])
        areas = box_width * box_height
        valid = np.isfinite(boxes_xyxy).all(axis=1) & np.isfinite(scores) & (areas > 0.0)
        if not np.any(valid):
            return [], False, []
        candidate_indices = np.flatnonzero(valid)
        # 複数人が映る場合は、信頼度と大きさから画面の主対象を選ぶ。
        selected = candidate_indices[np.argmax(scores[valid] * np.sqrt(areas[valid]))]
        x1, y1, x2, y2 = boxes_xyxy[selected]
        center_x = (x1 + x2) * 0.5
        center_y = (y1 + y2) * 0.5
        crop_size = max(box_height[selected], box_width[selected] / 0.75) * 1.2
        box = np.asarray([[center_x, center_y, crop_size]], dtype=np.float32)
        camera = np.asarray(pose_intrinsics(width, height, None), dtype=np.float32)
        measure_body = self._first_body_pose
        if measure_body:
            self._report("First frame: running GEM-X Body Pose and initializing skeleton geometry")
            self._first_body_pose = False
        # GEM-X は推論サービス側の autocast をサポートし、SOMA geometry は
        # predictor 内で FP32 に戻る。Tensor Core を使ってBody Poseを高速化する。
        body_started = time.perf_counter()
        with self._torch.inference_mode(), self._torch.autocast(
            device_type="cuda", dtype=self._torch.float16, enabled=self.device == "cuda"):
            prediction = self._body.predict(rgb, box, camera)
        if measure_body:
            self._report(f"First frame: Body Pose finished in {time.perf_counter() - body_started:.1f}s; packing skeleton")
        pack_started = time.perf_counter()
        joints, overlay, skeleton_ok = self._pack(prediction, "tracked", bind_names=True)
        if measure_body:
            self._report(f"First frame: skeleton ready in {time.perf_counter() - pack_started:.1f}s")
        if self._hand is not None:
            measure_hands = self._first_hand_pose
            if measure_hands:
                self._report(f"First frame: running MediaPipe Hands on {self.hand_device}")
                self._first_hand_pose = False
            hands_started = time.perf_counter()
            hand_joints = self._hands(rgb, joints)
            if measure_hands:
                self._report(f"First frame: hand landmarks finished in {time.perf_counter() - hands_started:.1f}s ({len(hand_joints)} finger joints)")
            joints.extend(hand_joints)
        self.initializing = False
        return joints, skeleton_ok and not str(self.error or "").startswith("skeleton_mismatch"), overlay

    def _hands(self, rgb, body_joints):
        """MediaPipe の 21 点から、指の曲げとスケルトン表示用の点を作る。"""
        self._last_hand_timestamp = max(self._last_hand_timestamp + 1, int(time.monotonic() * 1000))
        image = self._mp.Image(image_format=self._mp.ImageFormat.SRGB, data=np.ascontiguousarray(rgb))
        result = self._hand.detect_for_video(image, self._last_hand_timestamp)
        if not result.hand_world_landmarks:
            return []

        height, width = rgb.shape[:2]
        body_wrists = {}
        for joint in body_joints:
            if joint["role"] in ("left_hand", "right_hand"):
                pixel = joint.get("pixel", [0.0, 0.0])
                body_wrists[joint["role"]] = (joint, np.asarray(pixel, dtype=np.float32))

        hand_pixels = []
        for landmarks in result.hand_landmarks:
            wrist = landmarks[0]
            hand_pixels.append(np.asarray([wrist.x * width, wrist.y * height], dtype=np.float32))
        sides = self._assign_hand_sides(result, hand_pixels, body_wrists)
        output = []
        fingers = {
            "thumb": (1, 2, 3, 4),
            "index": (5, 6, 7, 8),
            "middle": (9, 10, 11, 12),
            "ring": (13, 14, 15, 16),
            "little": (17, 18, 19, 20),
        }
        for index, side in enumerate(sides):
            if side not in ("left", "right") or index >= len(result.hand_world_landmarks):
                continue
            landmarks = result.hand_world_landmarks[index]
            if len(landmarks) < 21:
                continue
            wrist_joint = body_wrists.get(side + "_hand", (None, None))[0]
            wrist_position = np.asarray(wrist_joint["position"], dtype=np.float32) if wrist_joint else np.zeros(3)
            values = np.asarray([[point.x, point.y, point.z] for point in landmarks], dtype=np.float32)
            for finger, (base, middle, distal, tip) in fingers.items():
                roles = ("proximal", "intermediate", "distal")
                joints = (base, middle, distal)
                previous = (0, base, middle)
                following = (middle, distal, tip)
                for role, point_index, before, after in zip(roles, joints, previous, following):
                    bend = self._bend_quaternion(values[before], values[point_index], values[after])
                    output.append(self._hand_joint(
                        f"{side}_{finger}_{role}", values[point_index], values[0], wrist_position, bend))
                output.append(self._hand_joint(
                    f"{side}_{finger}_tip", values[tip], values[0], wrist_position, [0.0, 0.0, 0.0, 1.0]))
        return output

    @staticmethod
    def _assign_hand_sides(result, hand_pixels, body_wrists):
        """両手首があれば距離で左右を決め、無ければ MediaPipe のラベルを使う。"""
        count = len(hand_pixels)
        if count >= 2 and "left_hand" in body_wrists and "right_hand" in body_wrists:
            left = body_wrists["left_hand"][1]
            right = body_wrists["right_hand"][1]
            straight = np.linalg.norm(hand_pixels[0] - left) + np.linalg.norm(hand_pixels[1] - right)
            crossed = np.linalg.norm(hand_pixels[0] - right) + np.linalg.norm(hand_pixels[1] - left)
            return ["left", "right"] if straight <= crossed else ["right", "left"]
        if count == 1 and "left_hand" in body_wrists and "right_hand" in body_wrists:
            left = np.linalg.norm(hand_pixels[0] - body_wrists["left_hand"][1])
            right = np.linalg.norm(hand_pixels[0] - body_wrists["right_hand"][1])
            return ["left" if left <= right else "right"]
        sides = []
        for categories in result.handedness:
            label = categories[0].category_name.lower() if categories else ""
            sides.append(label if label in ("left", "right") else "")
        return sides

    @staticmethod
    def _bend_quaternion(previous, current, following):
        """隣接する指の点から曲げ角を見積もる。真っすぐなら identity。"""
        toward_previous = previous - current
        toward_next = following - current
        a = toward_previous / max(float(np.linalg.norm(toward_previous)), 1e-6)
        b = toward_next / max(float(np.linalg.norm(toward_next)), 1e-6)
        angle = float(np.degrees(np.arccos(np.clip(np.dot(a, b), -1.0, 1.0))))
        bend = np.radians(min(120.0, max(0.0, 180.0 - angle)))
        return [float(np.sin(bend * 0.5)), 0.0, 0.0, float(np.cos(bend * 0.5))]

    @staticmethod
    def _hand_joint(role, point, wrist, wrist_position, rotation):
        """MediaPipe の手首相対座標を GEM のカメラ座標へ寄せる。"""
        position = wrist_position + (point - wrist)
        return {
            "name": role,
            "role": role,
            "position": [float(value) for value in position],
            "rotation": rotation,
            "confidence": 1.0,
            "tracking_state": "tracked",
            "pixel": [0.0, 0.0],
        }

    def _pack(self, prediction, state, bind_names):
        """カメラ座標の位置とローカル回転を JSON 向けの辞書にする。"""
        positions = prediction.joints_camera[0].detach().float().cpu().numpy()
        pixels = prediction.keypoints_2d[0].detach().float().cpu().numpy()
        rotations = self._rotations(prediction)
        count = len(positions)
        # GEM-X/SOMA は geometry.runtime を初回 predict 時に作るため、load 時に
        # 見つからなかった関節名をここで再取得する。
        if bind_names and self._names is None:
            self._names = self._joint_names(self._body, expected_count=count)
            self._roles = assign_roles(self._names) if self._names else {}
        names_match = bind_names and self._names is not None and len(self._names) == count
        rotations_match = rotations is not None and len(rotations) == count
        if bind_names and (not names_match or not rotations_match):
            # 体の名前と回転の本数が違うときは、番号でボーンへ当てない。
            name_count = "missing" if self._names is None else str(len(self._names))
            rotation_count = "missing" if rotations is None else str(len(rotations))
            self.error = f"skeleton_mismatch (positions={count}, names={name_count}, rotations={rotation_count})"
            names = self._names or [f"joint_{index}" for index in range(count)]
            roles = {}
            skeleton_ok = False
        elif bind_names:
            names = self._names
            roles = self._roles
            skeleton_ok = "hips" in roles.values() and "left_upper_arm" in roles.values() and "right_upper_arm" in roles.values()
            if not skeleton_ok:
                self.error = "skeleton_mismatch (required hips/upper arms not found in SOMA joint names)"
        else:
            names = [f"hand_joint_{index}" for index in range(count)]
            roles = {}
            skeleton_ok = False
        joints = []
        overlay = []
        for index in range(count):
            role = roles.get(index, "")
            confidence = 1.0 if state == "tracked" else 0.0
            pixel = [float(pixels[index, 0]), float(pixels[index, 1])] if index < len(pixels) else [0.0, 0.0]
            joints.append({
                "name": names[index] if index < len(names) else f"joint_{index}",
                "role": role,
                "position": [float(value) for value in positions[index, :3]],
                "rotation": rotations[index] if rotations is not None and index < len(rotations) else [0, 0, 0, 1],
                "confidence": confidence,
                "tracking_state": state if role else "unknown",
                "pixel": pixel,
            })
            if role:
                overlay.append((pixel[0], pixel[1], confidence, role))
        return joints, overlay, skeleton_ok

    @staticmethod
    def _rotations(prediction):
        """global_orient と body_pose を関節順の四元数にする。本数が違えば None。"""
        parameters = prediction.parameters
        orient = parameters.get("global_orient")
        body = parameters.get("body_pose")
        if orient is None or body is None:
            return None
        orient = orient.detach().float().cpu().numpy()
        body = body.detach().float().cpu().numpy()
        rotations = [matrix_to_quaternion(orient.reshape(-1, 3, 3)[0])]
        for matrix in body.reshape(-1, 3, 3):
            rotations.append(matrix_to_quaternion(matrix))
        return rotations
