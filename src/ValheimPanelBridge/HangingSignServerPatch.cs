using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValheimPanelBridge
{
    /// <summary>
    /// Серверная регистрация префаба подвесной таблички vrcb_hanging_sign (парный к ValheimRuCloudBridge.HangingSignPatch).
    /// Обеспечивает корректное сохранение ZDO и синхронизацию между клиентами без добавления сторонних модов.
    /// </summary>
    [HarmonyPatch(typeof(ZNetScene), "Awake")]
    internal static class HangingSignServerPatch
    {
        public const string PrefabName = "vrcb_hanging_sign";
        private const string SignPrefabName = "sign";
        private const float HangDropY = -0.55f;

        private static GameObject _holder;
        private static GameObject _cachedPrefab;

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(ZNetScene __instance)
        {
            if (__instance == null)
            {
                return;
            }

            try
            {
                GameObject existing = __instance.GetPrefab(PrefabName);
                if (existing != null)
                {
                    _cachedPrefab = existing;
                    EnsureRequirements(existing, __instance);
                    return;
                }

                GameObject signPrefab = __instance.GetPrefab(SignPrefabName);
                if (signPrefab == null)
                {
                    return;
                }

                if (_cachedPrefab == null)
                {
                    if (_holder == null)
                    {
                        _holder = new GameObject("VRCB_SrvPrefabHolder");
                        _holder.SetActive(false);
                        UnityEngine.Object.DontDestroyOnLoad(_holder);
                    }

                    GameObject clone = UnityEngine.Object.Instantiate(signPrefab, _holder.transform, false);
                    clone.name = PrefabName;

                    Transform root = clone.transform;
                    for (int i = 0; i < root.childCount; i++)
                    {
                        Transform child = root.GetChild(i);
                        if (child != null)
                        {
                            Vector3 pos = child.localPosition;
                            pos.y += HangDropY;
                            child.localPosition = pos;
                        }
                    }

                    Piece piece = clone.GetComponent<Piece>();
                    if (piece != null)
                    {
                        piece.m_name = "$piece_hanging_sign";
                        piece.m_description = "$piece_hanging_sign_description";
                        piece.m_category = Piece.PieceCategory.Furniture;
                        piece.m_groundOnly = false;
                        piece.m_groundPiece = false;
                        piece.m_clipEverything = false;
                        piece.m_allowedInDungeons = true;
                        piece.m_canBeRemoved = true;
                    }

                    Sign signComp = clone.GetComponent<Sign>();
                    if (signComp != null)
                    {
                        signComp.m_name = "$piece_hanging_sign";
                    }

                    WearNTear wnt = clone.GetComponent<WearNTear>();
                    if (wnt != null)
                    {
                        wnt.m_noSupportWear = false;
                    }

                    _cachedPrefab = clone;
                }

                RegisterInZNetScene(__instance, _cachedPrefab);
                EnsureRequirements(_cachedPrefab, __instance);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ValheimPanelBridge] HangingSignServerPatch skipped: " + ex.Message);
            }
        }

        private static void RegisterInZNetScene(ZNetScene scene, GameObject prefab)
        {
            if (scene.m_prefabs != null && !scene.m_prefabs.Contains(prefab))
            {
                scene.m_prefabs.Add(prefab);
            }

            FieldInfo namedField = AccessTools.Field(typeof(ZNetScene), "m_namedPrefabs");
            if (namedField != null)
            {
                Dictionary<int, GameObject> dict = namedField.GetValue(scene) as Dictionary<int, GameObject>;
                if (dict != null)
                {
                    dict[prefab.name.GetStableHashCode()] = prefab;
                }
            }
        }

        private static void EnsureRequirements(GameObject prefab, ZNetScene scene)
        {
            Piece piece = prefab.GetComponent<Piece>();
            if (piece == null)
            {
                return;
            }

            GameObject woodGo = scene.GetPrefab("Wood");
            GameObject coalGo = scene.GetPrefab("Coal");
            GameObject nailsGo = scene.GetPrefab("BronzeNails");
            ItemDrop woodDrop = woodGo != null ? woodGo.GetComponent<ItemDrop>() : null;
            ItemDrop coalDrop = coalGo != null ? coalGo.GetComponent<ItemDrop>() : null;
            ItemDrop nailsDrop = nailsGo != null ? nailsGo.GetComponent<ItemDrop>() : null;

            if (woodDrop != null && coalDrop != null && nailsDrop != null)
            {
                piece.m_resources = new[]
                {
                    new Piece.Requirement
                    {
                        m_resItem = woodDrop,
                        m_amount = 3,
                        m_recover = true
                    },
                    new Piece.Requirement
                    {
                        m_resItem = coalDrop,
                        m_amount = 1,
                        m_recover = true
                    },
                    new Piece.Requirement
                    {
                        m_resItem = nailsDrop,
                        m_amount = 2,
                        m_recover = true
                    }
                };
            }

            if (piece.m_craftingStation == null)
            {
                GameObject wbGo = scene.GetPrefab("piece_workbench");
                if (wbGo != null)
                {
                    piece.m_craftingStation = wbGo.GetComponent<CraftingStation>();
                }
            }
        }
    }
}
