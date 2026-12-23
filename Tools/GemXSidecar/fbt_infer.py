"""MediaPipe BlazePose GHUM 3D Heavy と Hand Landmarker のライブ推論。"""

from itertools import product
import time

import numpy as np


class PoseEngine:
    """Heavy Pose と MediaPipe Hands を実行し、VRCast 用の関節点へ変換する。"""

    MODEL_NAME = "mediapipe_blazepose"

    FINGERS = {
        "thumb": (1, 2, 3, 4),
        "index": (5, 6, 7, 8),
        "middle": (9, 10, 11, 12),
        "ring": (13, 14, 15, 16),
        "little": (17, 18, 19, 20),
    }

    def __init__(self, model_root, progress=None, delegate="gpu"):
        self.model_root = model_root
        self.progress = progress
        self.preferred_delegate = "gpu" if str(delegate).lower() == "gpu" else "cpu"
        self.device = "initializing"
        self.pose_device = "cpu"
        self.hand_device = "cpu"
        self.motion = "none"
        self._mp = None
        self._pose = None
        self._hand = None
        self._pose_timestamp = 0
        self._hand_timestamp = 0
        self._first_pose = True
        self._first_hand = True
        self.initializing = True
        self.error = None
        self.input_width = 0
        self.input_height = 0

    @property
    def status_device(self):
        return f"pose {self.pose_device}, hands {self.hand_device}"

    def _report(self, message):
        if self.progress is not None:
            self.progress(message)

    @staticmethod
    def _options(mp_python, mp_vision, model_path, task, delegate):
        base = mp_python.BaseOptions(model_asset_path=str(model_path), delegate=delegate)
        if task == "pose":
            return mp_vision.PoseLandmarkerOptions(
                base_options=base,
                running_mode=mp_vision.RunningMode.VIDEO,
                num_poses=1,
                min_pose_detection_confidence=0.45,
                min_pose_presence_confidence=0.4,
                min_tracking_confidence=0.45,
                output_segmentation_masks=False,
            )
        return mp_vision.HandLandmarkerOptions(
            base_options=base,
            running_mode=mp_vision.RunningMode.VIDEO,
            num_hands=2,
            min_hand_detection_confidence=0.45,
            min_hand_presence_confidence=0.4,
            min_tracking_confidence=0.45,
        )

    def load(self):
        """GPU（Windows WebGPU）を優先し、初期化できなければCPUへ切り替える。"""
        self._report("Python: importing MediaPipe Tasks")
        import mediapipe as mp
        from mediapipe.tasks import python as mp_python
        from mediapipe.tasks.python import vision as mp_vision

        self._mp = mp
        delegate_type = mp_python.BaseOptions.Delegate
        pose_path = self.model_root / "models" / "pose_landmarker_heavy.task"
        hand_path = self.model_root / "models" / "hand_landmarker.task"
        if not pose_path.exists():
            self.error = "pose_model_missing"
            return False
        if not hand_path.exists():
            self.error = "hand_model_missing"
            return False

        pose_delegate = delegate_type.GPU if self.preferred_delegate == "gpu" else delegate_type.CPU
        self._report(f"MediaPipe: initializing BlazePose GHUM Heavy on {self.preferred_delegate.upper()}")
        try:
            self._pose = mp_vision.PoseLandmarker.create_from_options(
                self._options(mp_python, mp_vision, pose_path, "pose", pose_delegate))
            self.pose_device = self.preferred_delegate.upper()
        except (RuntimeError, ValueError) as error:
            if self.preferred_delegate != "gpu":
                raise
            self._report(f"BlazePose GPU unavailable; retrying on CPU ({error})")
            self._pose = mp_vision.PoseLandmarker.create_from_options(
                self._options(mp_python, mp_vision, pose_path, "pose", delegate_type.CPU))
            self.pose_device = "CPU"

        hand_delegate = delegate_type.GPU if self.preferred_delegate == "gpu" else delegate_type.CPU
        self._report(f"MediaPipe: initializing Hand Landmarker on {self.preferred_delegate.upper()}")
        try:
            self._hand = mp_vision.HandLandmarker.create_from_options(
                self._options(mp_python, mp_vision, hand_path, "hand", hand_delegate))
            self.hand_device = self.preferred_delegate.upper()
        except (RuntimeError, ValueError) as error:
            if self.preferred_delegate != "gpu":
                raise
            self._report(f"Hand Landmarker GPU unavailable; retrying on CPU ({error})")
            self._hand = mp_vision.HandLandmarker.create_from_options(
                self._options(mp_python, mp_vision, hand_path, "hand", delegate_type.CPU))
            self.hand_device = "CPU"

        self.device = "GPU" if self.pose_device == "GPU" else "CPU"
        self._report(f"MediaPipe models ready ({self.status_device})")
        return True

    @staticmethod
    def _camera_point(landmark):
        # Keep MediaPipe world coordinates intact; the Unity packet reader applies its dedicated basis transform.
        return np.asarray([landmark.x, landmark.y, landmark.z], dtype=np.float32)

    @staticmethod
    def _visibility(landmark):
        try:
            scores = [value for value in (getattr(landmark, "visibility", None),
                                          getattr(landmark, "presence", None)) if value is not None]
            return float(np.clip(min(scores), 0.0, 1.0)) if scores and np.all(np.isfinite(scores)) else 0.0
        except (TypeError, ValueError):
            return 0.0

    @staticmethod
    def _midpoint(points, first, second):
        return (points[first] + points[second]) * 0.5

    def _body_joints(self, pose_world, pose_image, width, height):
        points = np.array([self._camera_point(landmark) for landmark in pose_world])
        pixels = np.array([(landmark.x * width, landmark.y * height) for landmark in pose_image], dtype=np.float32)
        confidence = np.array([self._visibility(landmark) for landmark in pose_image])
        # BlazePose can return plausible world coordinates for ankles outside
        # the camera. Predictions there must not drive or plant an avatar foot.
        finite = np.isfinite(points).all(axis=1) & np.isfinite(pixels).all(axis=1)
        inside = np.all((pixels >= 0) & (pixels < (width, height)), axis=1)
        confidence[~(finite & inside)] = 0.0
        points[~finite] = 0.0
        pixels[~finite] = 0.0  # even lost observations must serialize as ordinary JSON

        hips = self._midpoint(points, 23, 24)
        shoulders = self._midpoint(points, 11, 12)
        ears = self._midpoint(points, 7, 8)
        head_point = points[0]
        hips_pixel = self._midpoint(pixels, 23, 24)
        shoulders_pixel = self._midpoint(pixels, 11, 12)
        ears_pixel = self._midpoint(pixels, 7, 8)
        torso = shoulders - hips
        anchors = {
            "hips": (hips, min(confidence[23], confidence[24])),
            "spine": (hips + torso * 0.33, min(confidence[23], confidence[24], confidence[11], confidence[12])),
            "chest": (hips + torso * 0.67, min(confidence[23], confidence[24], confidence[11], confidence[12])),
            "upper_chest": (shoulders, min(confidence[11], confidence[12])),
            "neck": (shoulders + (ears - shoulders) * 0.35, min(confidence[11], confidence[12], confidence[7], confidence[8])),
            "head": (head_point, confidence[0]),
            "left_shoulder": (points[11], confidence[11]),
            "right_shoulder": (points[12], confidence[12]),
            "left_upper_arm": (points[13], confidence[13]),
            "right_upper_arm": (points[14], confidence[14]),
            "left_lower_arm": (points[15], confidence[15]),
            "right_lower_arm": (points[16], confidence[16]),
            "left_hand": (points[15], confidence[15]),
            "right_hand": (points[16], confidence[16]),
            "left_upper_leg": (points[23], confidence[23]),
            "right_upper_leg": (points[24], confidence[24]),
            "left_lower_leg": (points[25], confidence[25]),
            "right_lower_leg": (points[26], confidence[26]),
            "left_foot": (points[27], confidence[27]),
            "right_foot": (points[28], confidence[28]),
            "left_toes": (points[31], confidence[31]),
            "right_toes": (points[32], confidence[32]),
        }
        source_pixels = {
            "hips": hips_pixel,
            "spine": hips_pixel * 0.67 + shoulders_pixel * 0.33,
            "chest": hips_pixel * 0.33 + shoulders_pixel * 0.67,
            "upper_chest": shoulders_pixel,
            "neck": shoulders_pixel * 0.65 + ears_pixel * 0.35,
            "head": pixels[0],
            "left_shoulder": pixels[11], "right_shoulder": pixels[12],
            "left_upper_arm": pixels[13], "right_upper_arm": pixels[14],
            "left_lower_arm": pixels[15], "right_lower_arm": pixels[16],
            "left_hand": pixels[15], "right_hand": pixels[16],
            "left_upper_leg": pixels[23], "right_upper_leg": pixels[24],
            "left_lower_leg": pixels[25], "right_lower_leg": pixels[26],
            "left_foot": pixels[27], "right_foot": pixels[28],
            "left_toes": pixels[31], "right_toes": pixels[32],
        }
        output = []
        for role, (position, score) in anchors.items():
            output.append(self._joint(role, position, score, source_pixels[role]))
        return output, points, pixels, confidence

    def _hands(self, hand_result, pose_points, pose_pixels, pose_confidence, width, height):
        # Match only complete detections, using anatomical body wrists (not selfie labels).
        hands = [(image, world) for image, world in zip(hand_result.hand_landmarks or [],
                                                       hand_result.hand_world_landmarks or [])
                 if len(image) >= 21 and len(world) >= 21][:2]
        if not hands:
            return []

        def pixel(landmark):
            return np.array([landmark.x * width, landmark.y * height], dtype=np.float32)

        hand_pixels = [pixel(image[0]) for image, _ in hands]
        wrists = {side: pose_pixels[index] for side, index in (("left", 15), ("right", 16))
                  if pose_confidence[index] >= 0.25}
        # A side-on subject can have a narrow shoulder span; use torso length as well.
        torso = (pose_pixels[11] + pose_pixels[12] - pose_pixels[23] - pose_pixels[24]) * 0.5
        radius = max(10.0, 0.45 * max(np.linalg.norm(pose_pixels[11] - pose_pixels[12]),
                                      np.linalg.norm(torso)))
        sides = self._assign_hand_sides(hand_pixels, wrists, radius)
        output = []
        for (image, world), hand_pixel, side in zip(hands, hand_pixels, sides):
            if side is None:
                continue
            index = 15 if side == "left" else 16
            # Hand world points use the hand centre as origin, not the wrist. Align
            # both world and pixel offsets at the *same* pose wrist used by the arm.
            world_wrist = self._camera_point(world[0])
            for finger, indexes in self.FINGERS.items():
                chain_visible = True
                for part, j in zip(("proximal", "intermediate", "distal", "tip"), indexes):
                    point = pose_points[index] + (self._camera_point(world[j]) - world_wrist)
                    aligned_pixel = pose_pixels[index] + (pixel(image[j]) - hand_pixel)
                    chain_visible = (chain_visible and 0 <= image[j].x < 1 and 0 <= image[j].y < 1
                                     and 0 <= aligned_pixel[0] < width and 0 <= aligned_pixel[1] < height
                                     and np.all(np.isfinite(point)))
                    if chain_visible:
                        output.append(self._joint(f"{side}_{finger}_{part}", point,
                                                  pose_confidence[index], aligned_pixel))
        return output

    @staticmethod
    def _assign_hand_sides(hand_pixels, wrists, radius):
        """Prefer the most valid pairs, then the closest. Withhold unresolved crossings."""
        costs = [{side: float(np.linalg.norm(point - wrist)) for side, wrist in wrists.items()}
                 for point in hand_pixels]
        choices = [[None] + [side for side, d in distances.items() if d <= radius] for distances in costs]
        options = []
        for sides in product(*choices):
            matches = [side for side in sides if side is not None]
            if len(set(matches)) != len(matches):
                continue
            cost = sum(distances[side] for side, distances in zip(sides, costs) if side is not None)
            options.append((-len(matches), cost, sides))
        options.sort(key=lambda option: option[:2])
        count, cost, best = options[0]
        near = [sides for n, d, sides in options if n == count and d <= cost + radius * 0.15]
        return [side if all(sides[i] == side for sides in near) else None for i, side in enumerate(best)]

    @staticmethod
    def _joint(role, position, confidence, pixel):
        return {
            "name": role,
            "role": role,
            "position": [float(value) for value in position],
            "rotation": [0.0, 0.0, 0.0, 1.0],
            "confidence": float(np.clip(confidence, 0.0, 1.0)),
            "confidence_xy": float(np.clip(confidence, 0.0, 1.0)),
            # Unlike SimCC, this backend exposes no independent depth evidence.
            "confidence_z": float(np.clip(confidence, 0.0, 1.0)) * 0.65,
            "tracking_state": "tracked" if confidence >= 0.25 else "lost",
            "pixel": [float(pixel[0]), float(pixel[1])],
        }

    def infer(self, bgr, capture_seconds=None):
        """最新フレームから姿勢と手を検出し、3Dランドマークを関節点として返す。"""
        import cv2

        if bgr.shape[1] > 1280:
            height = int(round(bgr.shape[0] * 1280 / bgr.shape[1]))
            bgr = cv2.resize(bgr, (1280, height), interpolation=cv2.INTER_AREA)
        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        rgb = np.ascontiguousarray(rgb)
        height, width = rgb.shape[:2]
        # Landmark pixel coordinates are measured after this resize. Publish the
        # same dimensions so Unity maps them back to metres consistently.
        self.input_width = width
        self.input_height = height
        stamp = int((time.monotonic() if capture_seconds is None else capture_seconds) * 1000)
        self._pose_timestamp = max(self._pose_timestamp + 1, stamp)
        measure_pose = self._first_pose
        if measure_pose:
            self._report("First frame: running BlazePose GHUM Heavy")
            self._first_pose = False
        started = time.perf_counter()
        pose_result = self._pose.detect_for_video(
            self._mp.Image(image_format=self._mp.ImageFormat.SRGB, data=rgb), self._pose_timestamp)
        pose_ms = (time.perf_counter() - started) * 1000.0
        if (not pose_result.pose_world_landmarks or not pose_result.pose_landmarks
                or len(pose_result.pose_world_landmarks[0]) != 33 or len(pose_result.pose_landmarks[0]) != 33):
            self.initializing = False
            return [], False, []

        joints, pose_points, pose_pixels, confidence = self._body_joints(
            pose_result.pose_world_landmarks[0], pose_result.pose_landmarks[0], width, height)
        if self._hand is not None:
            self._hand_timestamp = max(self._hand_timestamp + 1, stamp)
            if self._first_hand:
                self._report("First frame: running MediaPipe Hand Landmarker")
                self._first_hand = False
            hand_result = self._hand.detect_for_video(
                self._mp.Image(image_format=self._mp.ImageFormat.SRGB, data=rgb), self._hand_timestamp)
            joints.extend(self._hands(hand_result, pose_points, pose_pixels, confidence, width, height))

        required = (confidence[11], confidence[12], confidence[23], confidence[24])
        skeleton_ok = bool(min(required) >= 0.25)
        self.initializing = False
        if measure_pose:
            self._report(f"First frame: BlazePose + hands finished ({pose_ms:.0f} ms Pose)")
        return joints, skeleton_ok, []
