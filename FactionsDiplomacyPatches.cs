using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mirage;
using NuclearOption.Chat;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using NuclearOption.SavedMission.Objectives;
using NuclearOption.SavedMission.Outcomes;

namespace GroundControlFactions;

/// <summary>Harmony patches for <see cref="FactionsDiplomacy"/>.</summary>
internal static class FactionsDiplomacyPatches
{
    /// <summary>The local map and HUD (display only, every modded peer): an ally's units, and what
    /// its datalink tracks, show as friendly. AI targeting never reads <see cref="DynamicMap.GetFactionMode"/>.</summary>
    internal static void ShowAllies(DynamicMap map, FactionHQ? mine)
    {
        if (mine == null || !FactionsDiplomacy.Any)
        {
            return;
        }

        foreach (FactionHQ ally in FactionRegistry.GetAllHQs())
        {
            if (ally != null && ally != mine && FactionsDiplomacy.AreAllied(ally, mine))
            {
                ally.factionUnits.ToList().ForEach(map.AddIcon);
                if (FactionsDiplomacy.AreSharing(ally, mine))
                {
                    ally.trackingDatabase.Keys.ToList().ForEach(map.AddIcon);
                }
            }
        }
    }

    /// <summary>The game's faction checks for spawning (<c>a != b</c> on two HQs), with a starting
    /// teammate counting as the same faction.</summary>
    internal static bool NotTeam(UnityEngine.Object a, UnityEngine.Object b)
    {
        return a != b && !(a is FactionHQ x && b is FactionHQ y && FactionsDiplomacy.AreTeammates(x, y));
    }

    /// <summary>The host's chat: a diplomacy command (<see cref="FactionsDiplomacy"/>) is handled and swallowed.</summary>
    [HarmonyPatch]
    private static class ChatPatch
    {
        [HarmonyTargetMethod]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static MethodInfo ChatTarget()
        {
            // The generated name carries a Mirage hash, hence the prefix match (as GC RTS does it).
            return AccessTools.GetDeclaredMethods(typeof(ChatManager)).First(m => m.Name.StartsWith("UserCode_CmdSendChatMessage", StringComparison.Ordinal));
        }

        [HarmonyPrefix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static bool ChatPrefix(string message, INetworkPlayer sender)
        {
            return message == null || sender == null || !sender.TryGetPlayer(out Player player) || !FactionsDiplomacy.TryHandleChat(player, message);
        }
    }

    /// <summary>The tracking database, the patches that keep allies apart: units only aim at what
    /// their HQ tracks, so an ally or pact partner is never reported to it.</summary>
    [HarmonyPatch]
    private static class AlliancePatch
    {
        private static bool sharing;

        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.RpcUpdateTrackingInfo))]
        [HarmonyPrefix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static bool TrackingPrefix(FactionHQ __instance, PersistentID id)
        {
            return !FactionsDiplomacy.Any || !id.TryGetUnit(out Unit unit) || !FactionsDiplomacy.AreFriendly(__instance, unit.NetworkHQ);
        }

        // Shared vision: what one ally spots, every ally tracks (pacts share nothing). Every spot runs
        // through this RPC on the host, so re-calling it per ally reaches guests too.
        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.RpcUpdateTrackingInfo))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void SharePostfix(FactionHQ __instance, PersistentID id, bool __runOriginal)
        {
            if (!__runOriginal || sharing || !FactionsDiplomacy.Any)
            {
                return;
            }

            sharing = true;
            try
            {
                foreach (FactionHQ ally in FactionRegistry.GetAllHQs())
                {
                    if (ally != null && ally != __instance && FactionsDiplomacy.AreSharing(ally, __instance))
                    {
                        ally.RpcUpdateTrackingInfo(id);
                    }
                }
            }
            finally
            {
                sharing = false;
            }
        }

        // A unit that changes sides (a captured base's buildings, Random Bases) stays in every HQ's
        // tracking database: the game forgets it only for its new owner, not for that owner's friends,
        // and turrets aim at whatever is tracked with no faction check of their own.
        [HarmonyPatch(typeof(Unit), nameof(Unit.HQChanged))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void ChangedPostfix(Unit __instance, FactionHQ newHQ)
        {
            if (!FactionsDiplomacy.Any || newHQ == null)
            {
                return;
            }

            foreach (FactionHQ hq in FactionRegistry.GetAllHQs())
            {
                if (hq != null && FactionsDiplomacy.AreFriendly(hq, newHQ))
                {
                    hq.DeregisterTrackedUnit(__instance);
                }
            }
        }

        // Ballistic launchers and ship fire control nuke the strategic target list, kept apart from
        // the tracking database: the game's own forget on a side change drops the tracking entry before
        // looking it up here, so a captured or dealt building stays a target for its new owner.
        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.TryGetStrategicTargets))]
        [HarmonyPrefix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void StrategicPrefix(FactionHQ __instance, List<TrackingInfo> ___strategicTargets)
        {
            ___strategicTargets.RemoveAll(t => !t.TryGetUnit(out Unit unit) || unit.disabled || unit.NetworkHQ == null
                || unit.NetworkHQ == __instance || FactionsDiplomacy.AreFriendly(__instance, unit.NetworkHQ));
        }

        // An ally's units neither capture a base nor hold it for its owner: they are left out of the count.
        [HarmonyPatch(typeof(Capture), "GetInRangeUnits")]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void CapturePostfix(ICapturable ___target, object ___capturingFactions)
        {
            if (!FactionsDiplomacy.Any || ___target?.CurrentHQ == null || ___capturingFactions is not IDictionary factions)
            {
                return;
            }

            List<FactionHQ> allied = factions.Keys.Cast<FactionHQ>().Where(hq => FactionsDiplomacy.AreFriendly(hq, ___target.CurrentHQ)).ToList();
            allied.ForEach(factions.Remove);
        }

        // An ally's base is as good as held: the AI does not march on it.
        [HarmonyPatch(typeof(CaptureAirbaseObjective), "CheckComplete")]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void ObjectivePostfix(CaptureAirbaseObjective __instance, SavedAirbase item, ref bool __result)
        {
            if (!__result && FactionsDiplomacy.Any && FactionRegistry.airbaseLookup.TryGetValue(item.UniqueName, out Airbase airbase))
            {
                __result = FactionsDiplomacy.AreFriendly(airbase.CurrentHQ, __instance.FactionHQ);
            }
        }
    }

    /// <summary>A capturable building's own control loop (ground vehicles within twice its radius)
    /// flips it to whoever is not its owner: a friend's vehicles no longer take it.</summary>
    [HarmonyPatch]
    private static class BuildingCapturePatch
    {
        internal static void CaptureBuilding(Unit building, FactionHQ capturing)
        {
            if (building.NetworkHQ == null || !FactionsDiplomacy.AreFriendly(building.NetworkHQ, capturing))
            {
                building.NetworkHQ = capturing;
            }
        }

        [HarmonyTargetMethod]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static MethodInfo Target()
        {
            // The async method's body is its state machine's MoveNext.
            System.Type machine = AccessTools.Method(typeof(Building), "CheckForCapture").GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>().StateMachineType;
            return AccessTools.Method(machine, "MoveNext");
        }

        [HarmonyTranspiler]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> code)
        {
            MethodInfo setter = AccessTools.PropertySetter(typeof(Unit), nameof(Unit.NetworkHQ));
            MethodInfo guarded = AccessTools.Method(typeof(BuildingCapturePatch), nameof(CaptureBuilding));
            foreach (CodeInstruction instruction in code)
            {
                if (instruction.Calls(setter))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = guarded;
                }

                yield return instruction;
            }
        }
    }

    /// <summary>A pilot spawns at a starting teammate's airbases too: they show on the map, the
    /// spawn checks let them through, and the aircraft keeps the pilot's own faction.</summary>
    [HarmonyPatch]
    private static class TeamSpawnPatch
    {
        [HarmonyTargetMethods]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static IEnumerable<MethodBase> Targets()
        {
            yield return AccessTools.Method(typeof(Spawner), "AllowedToSpawn");
            yield return AccessTools.Method(typeof(GameplayUI), nameof(GameplayUI.SelectAircraft));
            yield return AccessTools.Method(typeof(AircraftSelectionMenu), "Update");
        }

        [HarmonyTranspiler]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> code)
        {
            MethodInfo inequality = AccessTools.Method(typeof(UnityEngine.Object), "op_Inequality");
            MethodInfo team = AccessTools.Method(typeof(FactionsDiplomacyPatches), nameof(NotTeam));
            return code.MethodReplacer(inequality, team);
        }
    }

    [HarmonyPatch]
    private static class TeamAirbasePatch
    {
        [HarmonyPatch(typeof(Spawner), nameof(Spawner.SpawnAircraft))]
        [HarmonyPrefix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void SpawnPrefix(Player player, ref FactionHQ HQ)
        {
            if (player != null && player.HQ != null && FactionsDiplomacy.AreTeammates(player.HQ, HQ))
            {
                HQ = player.HQ;
            }
        }

        [HarmonyPatch(typeof(DynamicMap), nameof(DynamicMap.RefreshAirbases))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void RefreshPostfix(DynamicMap __instance)
        {
            AddTeamAirbases(__instance, __instance.HQ);
        }

        [HarmonyPatch(typeof(DynamicMap), nameof(DynamicMap.GenerateMap))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void GeneratePostfix(DynamicMap __instance, FactionHQ HQ, bool showAirbases)
        {
            if (showAirbases)
            {
                AddTeamAirbases(__instance, HQ);
            }
        }

        private static void AddTeamAirbases(DynamicMap map, FactionHQ? mine)
        {
            if (mine == null || !FactionsDiplomacy.Any)
            {
                return;
            }

            foreach (FactionHQ mate in FactionRegistry.GetAllHQs())
            {
                if (FactionsDiplomacy.AreTeammates(mine, mate))
                {
                    mate.GetAirbases().ToList().ForEach(map.AddIcon);
                }
            }
        }
    }

    [HarmonyPatch]
    private static class AllyMapPatch
    {
        // Friendly is what makes the game draw an HQ's new units and new spots on this map
        // (DisplayFactionUnit, RpcUpdateTrackingInfo) and colour them blue on map and HUD.
        [HarmonyPatch(typeof(DynamicMap), nameof(DynamicMap.GetFactionMode))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void ModePostfix(FactionHQ hq, ref FactionMode __result)
        {
            if (__result == FactionMode.Enemy && FactionsDiplomacy.AreAllied(SceneSingleton<DynamicMap>.i.HQ, hq))
            {
                __result = FactionMode.Friendly;
            }
        }

        [HarmonyPatch(typeof(DynamicMap), nameof(DynamicMap.GenerateMap))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void GeneratePostfix(DynamicMap __instance, FactionHQ HQ)
        {
            ShowAllies(__instance, HQ);
        }

        // An ally's unit is where it is, as one's own (HUD markers ask this).
        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.GetKnownPosition))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void KnownPostfix(FactionHQ __instance, Unit unit, ref GlobalPosition? __result)
        {
            if (__result == null && unit != null && FactionsDiplomacy.AreAllied(__instance, unit.NetworkHQ))
            {
                __result = unit.GlobalPosition();
            }
        }

        // An ally's unit is on the datalink, as one's own: tooltips and HUD read SPD/ALT/HDG
        // through these, and allies are kept out of the tracking database they otherwise check.
        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.IsTargetPositionAccurate))]
        [HarmonyPostfix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static void AccuratePostfix(FactionHQ __instance, Unit target, ref bool __result)
        {
            TrackedPostfix(__instance, target, ref __result);
        }

        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.IsTargetBeingTracked))]
        [HarmonyPostfix]
        private static void TrackedPostfix(FactionHQ __instance, Unit target, ref bool __result)
        {
            if (!__result && target != null && FactionsDiplomacy.AreAllied(__instance, target.NetworkHQ))
            {
                __result = true;
            }
        }
    }

    [HarmonyPatch]
    private static class EndGamePatch
    {
        [HarmonyTargetMethod]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static MethodInfo EndGameTarget()
        {
            return AccessTools.GetDeclaredMethods(typeof(FactionHQ)).First(m => m.Name.StartsWith("UserCode_RpcDeclareEndGame", StringComparison.Ordinal));
        }

        // The end-game RPC wins only for the HQ it is called on: an ally of the winner wins too.
        [HarmonyPrefix]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("CodeQuality", "IDE0051:Remove unused private members", Justification = "Harmony calls it.")]
        private static bool EndGamePrefix(FactionHQ __instance, EndType endType)
        {
            if (endType != EndType.Victory || GameManager.gameResolution != GameResolution.Ongoing
                || !GameManager.GetLocalHQ(out FactionHQ local) || !FactionsDiplomacy.AreAllied(local, __instance))
            {
                return true;
            }

            GameManager.FinishGame(GameResolution.Victory);
            MusicManager.i.PlayMusic(GameAssets.i.missionSuccessMusic, repeat: false);
            SceneSingleton<GameplayUI>.i.PauseGame();
            return false;
        }
    }
}
