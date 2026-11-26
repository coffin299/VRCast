using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace VRCast.Converter.Editor
{
    /// <summary>
    /// Prefab 化の前に、ディスク上のアセットになっていないメッシュ・マテリアル・テクスチャを一時フォルダへ保存する。
    /// NDMF / VRCFury 等がメモリ上だけに作った参照は、SaveAsPrefabAsset のとき欠けて
    /// アプリでマテリアル欠落（マゼンタ）や BlendShape 無しになることがある。
    /// </summary>
    public static class ExportAssetPersister
    {
        // 一時アセットのファイル名の接頭辞
        private const string MeshPrefix = "persist_mesh_";
        private const string MaterialPrefix = "persist_mat_";
        private const string TexturePrefix = "persist_tex_";

        /// <summary>
        /// 保存した件数（メッシュ・マテリアル・テクスチャの合計）。
        /// </summary>
        public struct Result
        {
            public int Meshes;
            public int Materials;
            public int Textures;

            public int Total => Meshes + Materials + Textures;
        }

        /// <summary>
        /// root 以下が参照する非永続アセットを folder へ保存し、件数を返す。
        /// </summary>
        public static Result Apply(GameObject root, string folder)
        {
            var result = new Result();
            if (root == null || string.IsNullOrEmpty(folder))
            {
                return result;
            }

            string dir = folder.TrimEnd('/', '\\');
            // 同じオブジェクトを複数箇所が参照していても 1 回だけ保存する
            var meshes = new HashSet<Mesh>();
            var materials = new HashSet<Material>();
            var textures = new HashSet<Texture>();

            CollectFromRenderers(root, meshes, materials);
            CollectFromMeshFilters(root, meshes);
            CollectTextures(materials, textures);
            // Prefab 保存時に依存として拾われるものも漏れなく（パーティクル等）
            CollectFromDependencies(root, meshes, materials, textures);

            // テクスチャ → マテリアル → メッシュの順（参照先を先にアセット化しないとシリアライズ時に欠ける）
            foreach (Texture texture in textures)
            {
                // RenderTexture は CreateAsset できないので対象外（書き出しアバターでは通常使わない）
                if (texture is RenderTexture)
                {
                    continue;
                }

                if (Persist(texture, dir, TexturePrefix, result.Textures))
                {
                    result.Textures++;
                }
            }

            foreach (Material material in materials)
            {
                if (Persist(material, dir, MaterialPrefix, result.Materials))
                {
                    result.Materials++;
                }
            }

            foreach (Mesh mesh in meshes)
            {
                if (Persist(mesh, dir, MeshPrefix, result.Meshes))
                {
                    result.Meshes++;
                }
            }

            return result;
        }

        private static void CollectFromRenderers(
            GameObject root, HashSet<Mesh> meshes, HashSet<Material> materials)
        {
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer is SkinnedMeshRenderer skinned && skinned.sharedMesh != null)
                {
                    meshes.Add(skinned.sharedMesh);
                }

                Material[] shared = renderer.sharedMaterials;
                if (shared == null)
                {
                    continue;
                }

                foreach (Material material in shared)
                {
                    if (material != null)
                    {
                        materials.Add(material);
                    }
                }
            }
        }

        private static void CollectFromMeshFilters(GameObject root, HashSet<Mesh> meshes)
        {
            foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh != null)
                {
                    meshes.Add(filter.sharedMesh);
                }
            }
        }

        private static void CollectTextures(HashSet<Material> materials, HashSet<Texture> textures)
        {
            foreach (Material material in materials)
            {
                string[] names = material.GetTexturePropertyNames();
                if (names == null)
                {
                    continue;
                }

                foreach (string name in names)
                {
                    Texture texture = material.GetTexture(name);
                    if (texture != null)
                    {
                        textures.Add(texture);
                    }
                }
            }
        }

        private static void CollectFromDependencies(
            GameObject root, HashSet<Mesh> meshes, HashSet<Material> materials, HashSet<Texture> textures)
        {
            foreach (Object dependency in EditorUtility.CollectDependencies(new Object[] { root }))
            {
                switch (dependency)
                {
                    case Mesh mesh:
                        meshes.Add(mesh);
                        break;
                    case Material material:
                        materials.Add(material);
                        break;
                    case Texture texture:
                        textures.Add(texture);
                        break;
                }
            }
        }

        private static bool Persist(Object asset, string folder, string prefix, int number)
        {
            // すでにディスク上のアセットならそのまま Prefab から参照できる
            if (asset == null || EditorUtility.IsPersistent(asset))
            {
                return false;
            }

            // HideFlags.DontSave だと CreateAsset が失敗するため、保存できるよう外す
            asset.hideFlags &= ~(HideFlags.DontSave | HideFlags.HideAndDontSave);

            string path = $"{folder}/{prefix}{number}.asset";
            AssetDatabase.CreateAsset(asset, path);
            return true;
        }
    }
}
