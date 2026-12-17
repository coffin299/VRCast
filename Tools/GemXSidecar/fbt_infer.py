"""GEM-X の Body Pose と Hand Pose を 1 フレームずつ推論する。

motion-video の動画ファイル入力は呼ばない。時間窓を直接渡せない間は pose のままにする。
"""

import numpy as np

# 制御点と指。SOMA の関節名は実行時の名前と完全一致したときだけ役割を付ける。
ROLES = {
    "hips": ("hips", "hip", "pelvis", "root"),
    "spine": ("spine", "spine1"),
    "chest": ("chest", "spine2"),
    "upper_chest": ("upperchest", "upper_chest", "spine3"),
    "neck": ("neck",),
    "head": ("head",),
    "left_shoulder": ("leftshoulder", "left_shoulder", "lshoulder"),
    "right_shoulder": ("rightshoulder", "right_shoulder", "rshoulder"),
    "left_upper_arm": ("leftupperarm", "left_upper_arm", "leftarm"),
    "right_upper_arm": ("rightupperarm", "right_upper_arm", "rightarm"),
    "left_lower_arm": ("leftlowerarm", "left_lower_arm", "leftforearm", "leftelbow"),
    "right_lower_arm": ("rightlowerarm", "right_lower_arm", "rightforearm", "rightelbow"),
    "left_hand": ("lefthand", "left_hand", "leftwrist", "left_wrist"),
    "right_hand": ("righthand", "right_hand", "rightwrist", "right_wrist"),
    "left_upper_leg": ("leftupperleg", "left_upper_leg", "leftupleg", "lefthip"),
    "right_upper_leg": ("rightupperleg", "right_upper_leg", "rightupleg", "righthip"),
    "left_lower_leg": ("leftlowerleg", "left_lower_leg", "leftleg", "leftknee"),
    "right_lower_leg": ("rightlowerleg", "right_lower_leg", "rightleg", "rightknee"),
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

    def __init__(self, model_root):
        self.model_root = model_root
        self.device = "cpu"
        self.motion = "unavailable_streaming"
        self._body = None
        self._hand = None
        self._detector = None
        self._names = None
        self._roles = None
        self.error = None

    def load(self):
        """Body Pose と、あれば Hand Pose を読み込む。失敗理由は error に残す。"""
        import torch
        from gem.inference.pose import load_predictor

        # CUDA が無ければ CPU と分かるようにする（動作した数値は測ってから出す）
        self.device = "cuda" if torch.cuda.is_available() else "cpu"
        weights = self.model_root / "weights"
        soma = self.model_root / "soma"
        self._body, _release = load_predictor(
            str(weights / "body_s240000.ckpt"),
            task="body",
            release="body",
            soma_assets=str(soma),
            device=self.device,
        )
        self._names = self._joint_names(self._body)
        self._roles = assign_roles(self._names) if self._names else {}
        if "hips" not in self._roles.values():
            self.error = "skeleton_mismatch"
        from gem.common.detectors import YOLOXONNX
        self._detector = YOLOXONNX(str(weights / "yolox_humanart.onnx"), device="cpu")
        hand_path = weights / "egohand_s060000.ckpt"
        if hand_path.exists() and (soma / "SOMAHand.npz").exists():
            self._hand, _hand_release = load_predictor(
                str(hand_path),
                task="hand",
                release="hand",
                soma_assets=str(soma),
                device=self.device,
            )
        # 公式の motion-video は動画ファイル向けなので、ライブでは使わない
        self.motion = "unavailable_streaming"
        return self.error is None

    @staticmethod
    def _joint_names(predictor):
        """ライブラリが公開している関節名。無ければ None（推測の番号では動かさない）。"""
        geometry = getattr(predictor, "geometry", None)
        for owner in (geometry, getattr(geometry, "model", None), predictor):
            if owner is None:
                continue
            for attribute in ("joint_names", "bone_names", "names"):
                value = getattr(owner, attribute, None)
                if value:
                    return [str(name) for name in value]
        return None

    def infer(self, bgr):
        """BGR の 1 フレームから関節配列を作る。人や手が無いときは状態を lost にする。"""
        import cv2
        from gem.common.detectors import detect_track
        from gem.inference.inputs import pose_intrinsics

        rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        height, width = rgb.shape[:2]
        tracks = detect_track([rgb], self._detector)
        boxes = getattr(tracks, "boxes_xys", None)
        if boxes is None or len(boxes) == 0:
            return [], False, []
        box = np.asarray(boxes[0], dtype=np.float32).reshape(1, 3)
        camera = np.asarray(pose_intrinsics(width, height, None), dtype=np.float32)
        prediction = self._body.predict(rgb, box, camera)
        joints, overlay, skeleton_ok = self._pack(prediction, "tracked", bind_names=True)
        if self._hand is not None:
            hand_joints, hand_overlay = self._hands(rgb, camera, joints)
            joints.extend(hand_joints)
            overlay.extend(hand_overlay)
        return joints, skeleton_ok and self.error != "skeleton_mismatch", overlay

    def _pack(self, prediction, state, bind_names):
        """カメラ座標の位置とローカル回転を JSON 向けの辞書にする。"""
        positions = prediction.joints_camera[0].detach().float().cpu().numpy()
        pixels = prediction.keypoints_2d[0].detach().float().cpu().numpy()
        rotations = self._rotations(prediction)
        count = len(positions)
        names_match = bind_names and self._names is not None and len(self._names) == count
        rotations_match = rotations is not None and len(rotations) == count
        if bind_names and (not names_match or not rotations_match):
            # 体の名前と回転の本数が違うときは、番号でボーンへ当てない
            self.error = "skeleton_mismatch"
            names = self._names or [f"joint_{index}" for index in range(count)]
            roles = {}
            skeleton_ok = False
        elif bind_names:
            names = self._names
            roles = self._roles
            skeleton_ok = "hips" in roles.values() and "left_upper_arm" in roles.values() and "right_upper_arm" in roles.values()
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

    def _hands(self, rgb, camera, body_joints):
        """体の手首の画像位置から手の矩形を作り、左右を別々に推論する。"""
        joints = []
        overlay = []
        height, width = rgb.shape[:2]
        for role, right in (("left_hand", False), ("right_hand", True)):
            pixel = next((item["pixel"] for item in body_joints if item["role"] == role), None)
            if pixel is None:
                continue
            size = float(max(width, height) * 0.25)
            box = np.array([[pixel[0], pixel[1], size]], dtype=np.float32)
            try:
                prediction = self._hand.predict(rgb, box, camera, right_hand=np.array([right]))
            except TypeError:
                prediction = self._hand.predict(rgb, box, camera)
            hand_names = self._joint_names(self._hand)
            packed, hand_overlay, _ok = self._pack(prediction, "tracked", bind_names=False)
            names = hand_names if hand_names is not None and len(hand_names) == len(packed) else None
            roles = assign_roles(names) if names is not None else {}
            prefix = "right" if right else "left"
            for index, joint in enumerate(packed):
                candidate = roles.get(index, "")
                # 反対の手の役割は捨て、こちら側の指だけ残す
                if candidate.startswith(prefix + "_") and "hand" not in candidate and "arm" not in candidate:
                    joint["role"] = candidate
                    joint["name"] = names[index]
                    joint["tracking_state"] = "tracked"
                else:
                    joint["role"] = ""
                    joint["tracking_state"] = "unknown"
            joints.extend(packed)
            for joint in packed:
                if joint["role"]:
                    overlay.append((joint["pixel"][0], joint["pixel"][1], joint["confidence"], joint["role"]))
        return joints, overlay
