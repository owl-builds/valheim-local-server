using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Ручная передача открытых материалов, рецептов и станций через стол картографа (Улучшение №10).
    /// 0.00 мс в кадре (без Update): работает строго событийно при нажатии "Записать" / "Прочитать" на MapTable.
    /// Данные хранятся в отдельном ZDO-ключе (vrcb_shared_known_v1), ванильный ZDOVars.s_data не затрагивается.
    /// </summary>
    internal static class MapTableRecipeSharePatch
    {
        private const string SharedKnownKeyName = "vrcb_shared_known_v1";
        private const string RpcMergeKnownName = "VRCB_MergeKnown";
        private const int FormatVersion = 2;

        private static readonly int SharedKnownZdoHash = StringExtensionMethods.GetStableHashCode(SharedKnownKeyName);

        private static ManualLogSource _log;
        private static bool _patched;

        private static FieldInfo _mapTableNviewField;
        private static FieldInfo _playerKnownMaterialField;
        private static FieldInfo _playerKnownRecipesField;
        private static FieldInfo _playerKnownStationsField;
        private static FieldInfo _playerUniquesField;
        private static MethodInfo _playerUpdateAvailablePiecesMethod;
        private static MethodInfo _playerHaveRequirementsMethod;

        private sealed class KnownDataBundle
        {
            public readonly HashSet<string> Materials = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> Recipes = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Stations = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly HashSet<string> Uniques = new HashSet<string>(StringComparer.Ordinal);

            public bool MergeFrom(KnownDataBundle other)
            {
                if (other == null)
                {
                    return false;
                }

                bool changed = false;
                foreach (string m in other.Materials)
                {
                    if (!string.IsNullOrEmpty(m) && Materials.Add(m))
                    {
                        changed = true;
                    }
                }
                foreach (string r in other.Recipes)
                {
                    if (!string.IsNullOrEmpty(r) && Recipes.Add(r))
                    {
                        changed = true;
                    }
                }
                foreach (KeyValuePair<string, int> kv in other.Stations)
                {
                    if (string.IsNullOrEmpty(kv.Key))
                    {
                        continue;
                    }

                    int cur;
                    if (!Stations.TryGetValue(kv.Key, out cur) || kv.Value > cur)
                    {
                        Stations[kv.Key] = kv.Value;
                        changed = true;
                    }
                }
                foreach (string u in other.Uniques)
                {
                    if (!string.IsNullOrEmpty(u) && Uniques.Add(u))
                    {
                        changed = true;
                    }
                }

                return changed;
            }
        }

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _patched)
            {
                return;
            }

            try
            {
                _mapTableNviewField = AccessTools.Field(typeof(MapTable), "m_nview");
                _playerKnownMaterialField = AccessTools.Field(typeof(Player), "m_knownMaterial");
                _playerKnownRecipesField = AccessTools.Field(typeof(Player), "m_knownRecipes");
                _playerKnownStationsField = AccessTools.Field(typeof(Player), "m_knownStations");
                _playerUniquesField = AccessTools.Field(typeof(Player), "m_uniques");
                _playerUpdateAvailablePiecesMethod = AccessTools.Method(typeof(Player), "UpdateAvailablePiecesList");
                _playerHaveRequirementsMethod = AccessTools.Method(
                    typeof(Player),
                    "HaveRequirements",
                    new[] { typeof(Recipe), typeof(bool), typeof(int), typeof(int) });

                MethodInfo start = AccessTools.Method(typeof(MapTable), "Start");
                MethodInfo onWrite = AccessTools.Method(
                    typeof(MapTable),
                    "OnWrite",
                    new[] { typeof(Switch), typeof(Humanoid), typeof(ItemDrop.ItemData) });
                MethodInfo onRead = AccessTools.Method(
                    typeof(MapTable),
                    "OnRead",
                    new[] { typeof(Switch), typeof(Humanoid), typeof(ItemDrop.ItemData), typeof(bool) });

                if (start != null)
                {
                    harmony.Patch(start, postfix: new HarmonyMethod(typeof(MapTableRecipeSharePatch), nameof(PostfixMapTableStart)));
                }
                if (onWrite != null)
                {
                    var p = new HarmonyMethod(typeof(MapTableRecipeSharePatch), nameof(PostfixMapTableOnWrite));
                    p.priority = Priority.Last;
                    harmony.Patch(onWrite, postfix: p);
                }
                if (onRead != null)
                {
                    var p = new HarmonyMethod(typeof(MapTableRecipeSharePatch), nameof(PostfixMapTableOnRead));
                    p.priority = Priority.Last;
                    harmony.Patch(onRead, postfix: p);
                }

                _patched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked MapTableRecipeSharePatch (manual recipe sharing via MapTable).");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("MapTableRecipeSharePatch init skipped: " + ex.Message);
                }
            }
        }

        private static ZNetView GetNView(MapTable table)
        {
            if (table == null) return null;
            ZNetView nview = _mapTableNviewField != null ? _mapTableNviewField.GetValue(table) as ZNetView : null;
            if (nview == null)
            {
                nview = table.GetComponent<ZNetView>();
            }
            return nview;
        }

        private static void PostfixMapTableStart(MapTable __instance)
        {
            try
            {
                ZNetView nview = GetNView(__instance);
                if (nview == null || !nview.IsValid())
                {
                    return;
                }

                MapTable tableRef = __instance;
                nview.Register<ZPackage>(RpcMergeKnownName, (sender, pkg) => RpcMergeKnown(tableRef, sender, pkg));
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("MapTable RPC register warning: " + ex.Message);
                }
            }
        }

        private static void PostfixMapTableOnWrite(MapTable __instance, Switch caller, Humanoid user, ItemDrop.ItemData item)
        {
            try
            {
                Player player = user as Player;
                if (player == null || player != Player.m_localPlayer || __instance == null)
                {
                    return;
                }

                ZNetView nview = GetNView(__instance);
                if (nview == null || !nview.IsValid())
                {
                    return;
                }

                if (!PrivateArea.CheckAccess(__instance.transform.position, 0f, false, false))
                {
                    return;
                }

                KnownDataBundle bundle = CapturePlayerKnown(player);
                byte[] compressed = SerializeCompressed(bundle);
                if (compressed == null || compressed.Length == 0)
                {
                    return;
                }

                ZPackage pkg = new ZPackage();
                pkg.Write(compressed);
                nview.InvokeRPC(RpcMergeKnownName, pkg);

                player.Message(MessageHud.MessageType.Center, "Записаны рецепты на стол", 0, null, false);
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("MapTable OnWrite recipe share error: " + ex.Message);
                }
            }
        }

        private static void PostfixMapTableOnRead(MapTable __instance, Switch caller, Humanoid user, ItemDrop.ItemData item, bool showMessage)
        {
            if (!showMessage)
            {
                return;
            }

            try
            {
                Player player = user as Player;
                if (player == null || player != Player.m_localPlayer || __instance == null)
                {
                    return;
                }

                ZNetView nview = GetNView(__instance);
                if (nview == null || !nview.IsValid())
                {
                    return;
                }

                ZDO zdo = nview.GetZDO();
                if (zdo == null)
                {
                    return;
                }

                byte[] compressed = zdo.GetByteArray(SharedKnownZdoHash, null);
                if (compressed == null || compressed.Length == 0)
                {
                    return;
                }

                KnownDataBundle shared = DeserializeCompressed(compressed);
                if (shared == null)
                {
                    return;
                }

                int addedMaterials;
                int addedRecipes;
                int addedStations;
                int addedUniques;
                ApplyBundleToPlayer(player, shared, out addedMaterials, out addedRecipes, out addedStations, out addedUniques);

                int derivedRecipes = 0;
                if (addedMaterials > 0 || addedRecipes > 0 || addedStations > 0 || addedUniques > 0)
                {
                    derivedRecipes = RefreshDerivedRecipesSilently(player);
                    if (_playerUpdateAvailablePiecesMethod != null)
                    {
                        _playerUpdateAvailablePiecesMethod.Invoke(player, null);
                    }
                }

                // Принудительно обновляем кэш и UI VNEI сразу после чтения стола картографа
                VneiKnownPatch.ForceRefreshVnei();

                int totalNewRecipes = addedRecipes + derivedRecipes;
                if (totalNewRecipes > 0)
                {
                    player.Message(MessageHud.MessageType.Center, "Изучено рецептов: +" + totalNewRecipes, 0, null, false);
                }
                else if (addedMaterials + addedStations + addedUniques > 0)
                {
                    player.Message(MessageHud.MessageType.Center, "Изучено открытий: +" + (addedMaterials + addedStations + addedUniques), 0, null, false);
                }
                else
                {
                    player.Message(MessageHud.MessageType.Center, "Новых рецептов нет", 0, null, false);
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("MapTable OnRead recipe share error: " + ex.Message);
                }
            }
        }

        private static void RpcMergeKnown(MapTable table, long sender, ZPackage pkg)
        {
            if (table == null || pkg == null)
            {
                return;
            }

            try
            {
                ZNetView nview = GetNView(table);
                if (nview == null || !nview.IsValid() || !nview.IsOwner())
                {
                    return;
                }

                ZDO zdo = nview.GetZDO();
                if (zdo == null)
                {
                    return;
                }

                byte[] incomingCompressed = pkg.ReadByteArray();
                KnownDataBundle incoming = DeserializeCompressed(incomingCompressed);
                if (incoming == null)
                {
                    return;
                }

                byte[] existingCompressed = zdo.GetByteArray(SharedKnownZdoHash, null);
                KnownDataBundle merged = existingCompressed != null && existingCompressed.Length > 0
                    ? (DeserializeCompressed(existingCompressed) ?? new KnownDataBundle())
                    : new KnownDataBundle();

                bool changed = merged.MergeFrom(incoming);
                if (changed || existingCompressed == null || existingCompressed.Length == 0)
                {
                    byte[] updated = SerializeCompressed(merged);
                    if (updated != null && updated.Length > 0)
                    {
                        zdo.Set(SharedKnownZdoHash, updated);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("MapTable RPC merge error: " + ex.Message);
                }
            }
        }

        private static KnownDataBundle CapturePlayerKnown(Player player)
        {
            KnownDataBundle bundle = new KnownDataBundle();
            HashSet<string> mats = _playerKnownMaterialField != null ? _playerKnownMaterialField.GetValue(player) as HashSet<string> : null;
            HashSet<string> recs = _playerKnownRecipesField != null ? _playerKnownRecipesField.GetValue(player) as HashSet<string> : null;
            Dictionary<string, int> stas = _playerKnownStationsField != null ? _playerKnownStationsField.GetValue(player) as Dictionary<string, int> : null;
            HashSet<string> uniques = _playerUniquesField != null ? _playerUniquesField.GetValue(player) as HashSet<string> : null;

            if (mats != null)
            {
                foreach (string m in mats)
                {
                    if (!string.IsNullOrEmpty(m)) bundle.Materials.Add(m);
                }
            }
            if (recs != null)
            {
                foreach (string r in recs)
                {
                    if (!string.IsNullOrEmpty(r)) bundle.Recipes.Add(r);
                }
            }
            if (stas != null)
            {
                foreach (KeyValuePair<string, int> kv in stas)
                {
                    if (!string.IsNullOrEmpty(kv.Key)) bundle.Stations[kv.Key] = kv.Value;
                }
            }
            if (uniques != null)
            {
                foreach (string u in uniques)
                {
                    if (!string.IsNullOrEmpty(u)) bundle.Uniques.Add(u);
                }
            }

            return bundle;
        }

        private static void ApplyBundleToPlayer(
            Player player,
            KnownDataBundle shared,
            out int addedMaterials,
            out int addedRecipes,
            out int addedStations,
            out int addedUniques)
        {
            addedMaterials = 0;
            addedRecipes = 0;
            addedStations = 0;
            addedUniques = 0;

            HashSet<string> mats = _playerKnownMaterialField != null ? _playerKnownMaterialField.GetValue(player) as HashSet<string> : null;
            HashSet<string> recs = _playerKnownRecipesField != null ? _playerKnownRecipesField.GetValue(player) as HashSet<string> : null;
            Dictionary<string, int> stas = _playerKnownStationsField != null ? _playerKnownStationsField.GetValue(player) as Dictionary<string, int> : null;
            HashSet<string> uniques = _playerUniquesField != null ? _playerUniquesField.GetValue(player) as HashSet<string> : null;

            if (mats != null)
            {
                foreach (string m in shared.Materials)
                {
                    if (!string.IsNullOrEmpty(m) && mats.Add(m))
                    {
                        addedMaterials++;
                    }
                }
            }
            if (recs != null)
            {
                foreach (string r in shared.Recipes)
                {
                    if (!string.IsNullOrEmpty(r) && recs.Add(r))
                    {
                        addedRecipes++;
                    }
                }
            }
            if (stas != null)
            {
                foreach (KeyValuePair<string, int> kv in shared.Stations)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    int cur;
                    if (!stas.TryGetValue(kv.Key, out cur) || kv.Value > cur)
                    {
                        stas[kv.Key] = kv.Value;
                        addedStations++;
                    }
                }
            }
            if (uniques != null)
            {
                foreach (string u in shared.Uniques)
                {
                    if (!string.IsNullOrEmpty(u) && uniques.Add(u))
                    {
                        addedUniques++;
                    }
                }
            }
        }

        private static int RefreshDerivedRecipesSilently(Player player)
        {
            if (ObjectDB.instance == null || ObjectDB.instance.m_recipes == null || _playerKnownRecipesField == null || _playerHaveRequirementsMethod == null)
            {
                return 0;
            }

            HashSet<string> knownRecipes = _playerKnownRecipesField.GetValue(player) as HashSet<string>;
            if (knownRecipes == null)
            {
                return 0;
            }

            int added = 0;
            List<Recipe> recipes = ObjectDB.instance.m_recipes;
            for (int i = 0; i < recipes.Count; i++)
            {
                Recipe recipe = recipes[i];
                if (recipe == null || !recipe.m_enabled || recipe.m_item == null || recipe.m_item.m_itemData == null || recipe.m_item.m_itemData.m_shared == null)
                {
                    continue;
                }

                string name = recipe.m_item.m_itemData.m_shared.m_name;
                if (string.IsNullOrEmpty(name) || knownRecipes.Contains(name))
                {
                    continue;
                }

                try
                {
                    bool canLearn = (bool)_playerHaveRequirementsMethod.Invoke(player, new object[] { recipe, true, 0, 1 });
                    if (canLearn && knownRecipes.Add(name))
                    {
                        added++;
                    }
                }
                catch
                {
                    // Пропускаем нестандартный рецепт
                }
            }

            return added;
        }

        private static byte[] SerializeCompressed(KnownDataBundle bundle)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                bw.Write(FormatVersion);

                bw.Write(bundle.Materials.Count);
                foreach (string m in bundle.Materials) bw.Write(m);

                bw.Write(bundle.Recipes.Count);
                foreach (string r in bundle.Recipes) bw.Write(r);

                bw.Write(bundle.Stations.Count);
                foreach (KeyValuePair<string, int> kv in bundle.Stations)
                {
                    bw.Write(kv.Key);
                    bw.Write(kv.Value);
                }

                bw.Write(bundle.Uniques.Count);
                foreach (string u in bundle.Uniques) bw.Write(u);

                bw.Flush();
                return Utils.Compress(ms.ToArray());
            }
        }

        private static KnownDataBundle DeserializeCompressed(byte[] compressed)
        {
            if (compressed == null || compressed.Length == 0)
            {
                return null;
            }

            byte[] raw = Utils.Decompress(compressed);
            if (raw == null || raw.Length < 4)
            {
                return null;
            }

            KnownDataBundle bundle = new KnownDataBundle();
            using (MemoryStream ms = new MemoryStream(raw))
            using (BinaryReader br = new BinaryReader(ms))
            {
                int ver = br.ReadInt32();
                if (ver != 1 && ver != FormatVersion)
                {
                    return null;
                }

                int matCount = br.ReadInt32();
                for (int i = 0; i < matCount; i++) bundle.Materials.Add(br.ReadString());

                int recCount = br.ReadInt32();
                for (int i = 0; i < recCount; i++) bundle.Recipes.Add(br.ReadString());

                int staCount = br.ReadInt32();
                for (int i = 0; i < staCount; i++)
                {
                    string key = br.ReadString();
                    int lvl = br.ReadInt32();
                    bundle.Stations[key] = lvl;
                }

                if (ver >= 2 && ms.Position < ms.Length)
                {
                    int uniqCount = br.ReadInt32();
                    for (int i = 0; i < uniqCount; i++) bundle.Uniques.Add(br.ReadString());
                }
            }

            return bundle;
        }
    }
}
