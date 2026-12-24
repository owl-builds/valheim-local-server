using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Маркер на дочерней точке привязки, добавленной ValheimRuCloudBridge, для идемпотентности при перезаходе в мир.
    /// </summary>
    internal sealed class VrcbChestSnapMarker : MonoBehaviour
    {
    }

    /// <summary>
    /// Добавляет 10 строго отвесных точек привязки (snappoint) на 4 ванильных сундука:
    /// верхние и нижние углы имеют одинаковые (X, Z) по основанию, поэтому вертикальная стопка стоит ровно без лесенки.
    /// </summary>
    internal static class ChestSnapPatch
    {
        private struct ChestSpec
        {
            public readonly string PrefabName;
            public readonly float HalfW;
            public readonly float HalfD;
            public readonly float MinY;
            public readonly float MaxY;

            public ChestSpec(string prefabName, float halfW, float halfD, float minY, float maxY)
            {
                PrefabName = prefabName;
                HalfW = halfW;
                HalfD = halfD;
                MinY = minY;
                MaxY = maxY;
            }
        }

        private const string SnapPointTag = "snappoint";
        private const float TopClearance = 0.002f;
        private const float MaxColliderHeadroom = 0.35f;

        private static readonly ChestSpec[] ChestSpecs = new[]
        {
            new ChestSpec("piece_chest_wood",       0.80f, 0.37f, -0.025f, 0.802f),
            new ChestSpec("piece_chest",            0.90f, 0.47f, -0.010f, 0.992f),
            new ChestSpec("piece_chest_blackmetal", 1.00f, 0.50f,  0.000f, 1.002f),
            new ChestSpec("piece_chest_private",    0.45f, 0.25f, -0.010f, 0.552f)
        };

        private static readonly string[] ExpectedNames = new[]
        {
            "$hud_snappoint_bottom $hud_snappoint_center",
            "$hud_snappoint_top $hud_snappoint_center",
            "$hud_snappoint_bottom $hud_snappoint_corner 1",
            "$hud_snappoint_bottom $hud_snappoint_corner 2",
            "$hud_snappoint_bottom $hud_snappoint_corner 3",
            "$hud_snappoint_bottom $hud_snappoint_corner 4",
            "$hud_snappoint_top $hud_snappoint_corner 1",
            "$hud_snappoint_top $hud_snappoint_corner 2",
            "$hud_snappoint_top $hud_snappoint_corner 3",
            "$hud_snappoint_top $hud_snappoint_corner 4"
        };

        private static ManualLogSource _log;
        private static bool _patched;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _patched)
            {
                return;
            }

            try
            {
                var awake = AccessTools.Method(typeof(ZNetScene), "Awake");
                if (awake != null)
                {
                    var postfix = new HarmonyMethod(typeof(ChestSnapPatch), nameof(PostfixZNetSceneAwake));
                    postfix.priority = Priority.Last;
                    harmony.Patch(awake, postfix: postfix);
                    _patched = true;
                }

                if (ZNetScene.instance != null)
                {
                    ApplyChestSnapPoints(ZNetScene.instance);
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ChestSnapPatch init skipped: " + ex.Message);
                }
            }
        }

        private static void PostfixZNetSceneAwake(ZNetScene __instance)
        {
            ApplyChestSnapPoints(__instance);
        }

        private static void ApplyChestSnapPoints(ZNetScene scene)
        {
            if (scene == null)
            {
                return;
            }

            int updated = 0;
            for (int i = 0; i < ChestSpecs.Length; i++)
            {
                ChestSpec spec = ChestSpecs[i];
                try
                {
                    GameObject prefab = scene.GetPrefab(spec.PrefabName);
                    if (prefab == null)
                    {
                        continue;
                    }

                    if (EnsurePrefabSnapPoints(prefab, spec))
                    {
                        updated++;
                    }
                }
                catch (Exception ex)
                {
                    if (_log != null)
                    {
                        _log.LogWarning("ChestSnapPatch failed for " + spec.PrefabName + ": " + ex.Message);
                    }
                }
            }

            if (updated > 0 && _log != null)
            {
                _log.LogInfo("ChestSnapPatch: installed 10 plumb snappoints on " + updated + " chest prefab(s).");
            }
        }

        private static bool EnsurePrefabSnapPoints(GameObject prefab, ChestSpec spec)
        {
            Transform root = prefab.transform;
            if (HasExistingMarkerOrFullSet(root))
            {
                return false;
            }

            float topY = ComputeSafeTopY(prefab, spec);

            // Удаляем возможные остаточные дубли с нашими точными именами, если набор был неполным
            var toRemove = new List<GameObject>();
            var expectedSet = new HashSet<string>(ExpectedNames, StringComparer.Ordinal);
            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child != null && child.CompareTag(SnapPointTag) && expectedSet.Contains(child.name))
                {
                    toRemove.Add(child.gameObject);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                UnityEngine.Object.DestroyImmediate(toRemove[i]);
            }

            // 10 чистых отвесных точек: одинаковые (X, Z) для низа и верха
            Vector3[] positions = new[]
            {
                new Vector3(0f, spec.MinY, 0f),
                new Vector3(0f, topY, 0f),
                new Vector3( spec.HalfW, spec.MinY,  spec.HalfD),
                new Vector3( spec.HalfW, spec.MinY, -spec.HalfD),
                new Vector3(-spec.HalfW, spec.MinY,  spec.HalfD),
                new Vector3(-spec.HalfW, spec.MinY, -spec.HalfD),
                new Vector3( spec.HalfW, topY,  spec.HalfD),
                new Vector3( spec.HalfW, topY, -spec.HalfD),
                new Vector3(-spec.HalfW, topY,  spec.HalfD),
                new Vector3(-spec.HalfW, topY, -spec.HalfD)
            };

            for (int i = 0; i < ExpectedNames.Length; i++)
            {
                GameObject snap = new GameObject(ExpectedNames[i]);
                snap.tag = SnapPointTag;
                Transform t = snap.transform;
                t.SetParent(root, false);
                t.localPosition = positions[i];
                t.localRotation = Quaternion.identity;
                t.localScale = Vector3.one;
                if (i == 0)
                {
                    snap.AddComponent<VrcbChestSnapMarker>();
                }
                snap.SetActive(false);
            }

            return true;
        }

        private static bool HasExistingMarkerOrFullSet(Transform root)
        {
            var expectedSet = new HashSet<string>(ExpectedNames, StringComparer.Ordinal);
            int matchedCount = 0;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (child == null)
                {
                    continue;
                }

                if (child.GetComponent<VrcbChestSnapMarker>() != null)
                {
                    return true;
                }

                if (child.CompareTag(SnapPointTag) && expectedSet.Contains(child.name))
                {
                    matchedCount++;
                }
            }

            return matchedCount >= ExpectedNames.Length;
        }

        private static float ComputeSafeTopY(GameObject prefab, ChestSpec spec)
        {
            float measuredTopY = 0f;
            try
            {
                BoxCollider[] colliders = prefab.GetComponentsInChildren<BoxCollider>(true);
                Transform root = prefab.transform;
                for (int i = 0; i < colliders.Length; i++)
                {
                    BoxCollider col = colliders[i];
                    if (col == null || col.isTrigger)
                    {
                        continue;
                    }

                    // Проверяем все 4 верхних угла OBB, чтобы учесть возможный поворот дочернего коллайдера
                    float hx = col.size.x * 0.5f;
                    float hy = col.size.y * 0.5f;
                    float hz = col.size.z * 0.5f;
                    Vector3 c = col.center;
                    float localMax = float.MinValue;

                    for (int sx = -1; sx <= 1; sx += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 worldCorner = col.transform.TransformPoint(new Vector3(c.x + sx * hx, c.y + hy, c.z + sz * hz));
                            float rootY = root.InverseTransformPoint(worldCorner).y;
                            if (rootY > localMax)
                            {
                                localMax = rootY;
                            }
                        }
                    }

                    if (localMax > 0.1f && localMax <= spec.MaxY + MaxColliderHeadroom && localMax > measuredTopY)
                    {
                        measuredTopY = localMax;
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ChestSnapPatch collider measure warning (" + spec.PrefabName + "): " + ex.Message);
                }
            }

            if (measuredTopY > 0.1f)
            {
                return Mathf.Max(spec.MaxY, measuredTopY + TopClearance);
            }

            return spec.MaxY;
        }
    }
}
