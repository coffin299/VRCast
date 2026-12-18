using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using VRCast.Animations;

namespace VRCast.Tests
{
    /// <summary>
    /// 全身プレビュー用 .anim（Transform のローカル回転・位置）の読み取りを検証する。
    /// </summary>
    public class BodyAnimationClipTests
    {
        // .anim生成が書き出す形に近い（Hips の回転 4 成分 + 位置 Y、UpperChest の回転）
        private const string BodyClip = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!74 &7400000
AnimationClip:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_Name: Dance
  serializedVersion: 7
  m_Legacy: 0
  m_Compressed: 0
  m_UseHighQualityCurve: 1
  m_RotationCurves: []
  m_CompressedRotationCurves: []
  m_EulerCurves: []
  m_PositionCurves: []
  m_ScaleCurves: []
  m_FloatCurves: []
  m_PPtrCurves: []
  m_SampleRate: 30
  m_WrapMode: 0
  m_Bounds:
    m_Center: {x: 0, y: 0, z: 0}
    m_Extent: {x: 0, y: 0, z: 0}
  m_ClipBindingConstant:
    genericBindings: []
    pptrCurveMapping: []
  m_AnimationClipSettings:
    serializedVersion: 2
    m_AdditiveReferencePoseClip: {fileID: 0}
    m_AdditiveReferencePoseTime: 0
    m_StartTime: 0
    m_StopTime: 1
    m_OrientationOffsetY: 0
    m_Level: 0
    m_CycleOffset: 0
    m_LoopTime: 0
    m_LoopBlend: 0
    m_LoopBlendOrientation: 0
    m_LoopBlendPositionY: 0
    m_LoopBlendPositionXZ: 0
    m_KeepOriginalOrientation: 0
    m_KeepOriginalPositionY: 1
    m_KeepOriginalPositionXZ: 0
    m_HeightFromFeet: 0
    m_Mirror: 0
  m_EditorCurves:
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      - serializedVersion: 3
        time: 1
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.x
    path: Armature/Hips
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      - serializedVersion: 3
        time: 1
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.y
    path: Armature/Hips
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      - serializedVersion: 3
        time: 1
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.z
    path: Armature/Hips
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 1
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      - serializedVersion: 3
        time: 1
        value: 1
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.w
    path: Armature/Hips
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0.9
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      - serializedVersion: 3
        time: 1
        value: 1.1
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalPosition.y
    path: Armature/Hips
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.x
    path: Armature/Hips/Spine/Chest/UpperChest
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.y
    path: Armature/Hips/Spine/Chest/UpperChest
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 0
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.z
    path: Armature/Hips/Spine/Chest/UpperChest
    classID: 4
    script: {fileID: 0}
    flags: 0
  - serializedVersion: 2
    curve:
      serializedVersion: 2
      m_Curve:
      - serializedVersion: 3
        time: 0
        value: 1
        inSlope: 0
        outSlope: 0
        tangentMode: 0
        weightedMode: 0
        inWeight: 0.33333334
        outWeight: 0.33333334
      m_PreInfinity: 2
      m_PostInfinity: 2
      m_RotationOrder: 4
    attribute: m_LocalRotation.w
    path: Armature/Hips/Spine/Chest/UpperChest
    classID: 4
    script: {fileID: 0}
    flags: 0
  m_EulerEditorCurves: []
  m_HasGenericRootTransform: 0
  m_HasMotionFloatCurves: 0
  m_Events: []
";

        [Test]
        public void TryParse_ReadsTransformCurves()
        {
            Assert.That(BodyAnimationClip.TryParse(BodyClip, out BodyAnimationClip clip, out BodyAnimationError error),
                Is.True, error.ToString());
            Assert.That(clip.Tracks.Count, Is.EqualTo(2));
            Assert.That(clip.Length, Is.EqualTo(1f).Within(1e-5f));

            BodyAnimationClip.BoneTrack hips = clip.Tracks.First(track => track.Path == "Armature/Hips");
            Assert.That(hips.HasRotation, Is.True);
            Assert.That(hips.HasPosition, Is.True);
            Assert.That(hips.SamplePosition(0f, Vector3.zero).y, Is.EqualTo(0.9f).Within(1e-4f));
            Assert.That(hips.SamplePosition(1f, Vector3.zero).y, Is.EqualTo(1.1f).Within(1e-4f));
            Assert.That(Quaternion.Angle(hips.SampleRotation(0f), Quaternion.identity), Is.LessThan(0.01f));
            Assert.That(clip.Tracks.Any(track => track.Path == "Armature/Hips/Spine/Chest/UpperChest"), Is.True);
        }

        [Test]
        public void TryParse_WithoutTransformCurves_IsRejected()
        {
            string blendOnly = BodyClip.Replace("classID: 4", "classID: 137")
                .Replace("m_LocalRotation.x", "blendShape.blink")
                .Replace("m_LocalRotation.y", "blendShape.blink")
                .Replace("m_LocalRotation.z", "blendShape.blink")
                .Replace("m_LocalRotation.w", "blendShape.blink")
                .Replace("m_LocalPosition.y", "blendShape.blink");
            Assert.That(BodyAnimationClip.TryParse(blendOnly, out _, out BodyAnimationError error), Is.False);
            Assert.That(error, Is.EqualTo(BodyAnimationError.NoTransformCurves));
        }

        [TestCase("", BodyAnimationError.Malformed)]
        [TestCase("format: VRCastPreset\n", BodyAnimationError.NotAnimationClip)]
        public void TryParse_InvalidText_IsRejected(string text, BodyAnimationError expected)
        {
            Assert.That(BodyAnimationClip.TryParse(text, out BodyAnimationClip clip, out BodyAnimationError error), Is.False);
            Assert.That(clip, Is.Null);
            Assert.That(error, Is.EqualTo(expected));
        }

        [Test]
        public void TryLoad_RejectsBinaryFiles()
        {
            string path = Path.Combine(Application.temporaryCachePath, "binary-body.anim");
            File.WriteAllBytes(path, new byte[] { 0x00, 0x00, 0x00, 0x16, 0x00, 0x01 });
            try
            {
                Assert.That(BodyAnimationClip.TryLoad(path, out _, out BodyAnimationError error), Is.False);
                Assert.That(error, Is.EqualTo(BodyAnimationError.NotText));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
