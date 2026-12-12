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
        // ponytail: one extra reliable RPC per ally per spot; batch if big alliances flood the network.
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
                    if (ally != null && ally != __instance && FactionsDiplomacy.AreAllied(ally, __instance))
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
