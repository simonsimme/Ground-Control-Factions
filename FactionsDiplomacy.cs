using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mirage;
using Mirage.Serialization;
using NuclearOption.Chat;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace GroundControlFactions;

/// <summary>
/// Diplomacy between factions, made of treaties: a <b>Treaty of Alliance</b> (allies do not fight,
/// capture each other's bases, and win together), a <b>Non-Aggression Pact</b> for some minutes (no
/// fighting, no capturing; it cannot be broken before it runs out) and a <b>Declaration of War</b>
/// (ends an alliance, at once, one-sided). A treaty is a document: its kind and clauses, the
/// sender's words and ink and signature; the other side signs it or tears it up. A faction with no
/// players answers at once. Chat commands do the same without the document.
/// </summary>
/// <remarks>
/// Off unless the mission tag <c>GC Diplomacy 1</c> is set; <c>GC Team Name N</c> (one per faction,
/// picked on the settings page) puts the factions of each team N into a starting alliance whether or not diplomacy is on (off: the teams are fixed). The host
/// keeps the state: the pairs in a small text message resent every few seconds, each treaty in a
/// message of its own when it changes. Guests with the mod get both; a guest without it plays by the
/// host's rules but sees an allied win as a defeat. Friends (allied or under a pact) never enter each
/// other's tracking database, which is the list every AI weapon, turret and pilot picks targets from.
/// Ink is opaque here except for the AI's signature: strokes of 0xFF, a colour index, then x,y byte
/// pairs (0-254) across the drawing.
/// </remarks>
internal static class FactionsDiplomacy
{
    internal const string DiplomacyTagPrefix = "GC Diplomacy ";

    internal const int MaxTeams = 5;

    internal const int MaxTextLength = 600;

    internal const int MaxInkBytes = 16000;

    private const float LapseSeconds = 180f;

    private const float ResyncSeconds = 5f;

    private const float PactWarnSeconds = 60f;

    /// <summary>How long an alliance holds after one side declares war, so both can get ready.</summary>
    private const float WarNoticeSeconds = 300f;

    private const string Help = "Diplomacy: !ally <faction> offers or signs an alliance, !pact <faction> [minutes] a non-aggression pact, !decline <faction> tears up their offer, !war <faction> declares war on an ally (or withdraws your offer), !give <faction> <millions> hands them funds, !overflow <millions|off> sends your allies whatever you hold over that, !diplo lists yours.";

    /// <summary>Allied pairs, by faction name, the lower name first.</summary>
    /// <summary>Test only: launched with <c>-gcfAutoAlly</c>, the AI signs every treaty.</summary>
    private static readonly bool AutoAlly = Array.IndexOf(Environment.GetCommandLineArgs(), "-gcfAutoAlly") >= 0;

    /// <summary>Test only: <c>-gcfAiOffer seconds</c>, an AI faction offers the local player an alliance that many seconds in.</summary>
    private static readonly float AiOfferAt = ReadAiOfferAt();

    private static readonly HashSet<(string, string)> Alliances = new();

    /// <summary>Pacts, by pair, with when they run out (local time).</summary>
    private static readonly Dictionary<(string, string), float> Pacts = new();

    /// <summary>Pacts already warned that they run out within <see cref="PactWarnSeconds"/>.</summary>
    private static readonly HashSet<(string, string)> PactsWarned = new();

    /// <summary>Declared wars whose alliance still holds, by pair, with when it ends (local time; guests hear it from the host).</summary>
    private static readonly Dictionary<(string, string), float> WarsAt = new();

    private static readonly SortedDictionary<int, Treaty> Treaties = new();

    /// <summary>Per faction: funds over this (thousands) go to its poorest allies. Missing = off.</summary>
    private static readonly Dictionary<string, int> Overflows = new();

    private static readonly char[] Space = { ' ' };

    private static MessageHandler? boundClient;

    private static MessageHandler? boundServer;

    private static bool teamsApplied;
    private static string drawnAlliances = string.Empty;

    private static float nextSyncAt;

    private static int nextId = 1;

    private static bool aiOfferSent;

    private static bool registered;

    internal enum Kind
    {
        Alliance = 0,
        Pact = 1,
        War = 2,

        /// <summary>Not a treaty: the tribute is handed over at once and nothing is kept.</summary>
        Gift = 3,

        /// <summary>Not a treaty: the sender's overflow threshold (tribute, thousands; 0 off).</summary>
        Overflow = 4,
    }

    internal enum Status
    {
        Pending = 0,
        Signed = 1,
        Declined = 2,
        Lapsed = 3,
        Withdrawn = 4,
    }

    /// <summary>Diplomacy is on this match (the host's tag; a guest hears it from the host).</summary>
    internal static bool Enabled { get; private set; }

    /// <summary>Any alliance or pact at all: the patches' quick way out.</summary>
    internal static bool Any => Alliances.Count > 0 || Pacts.Count > 0;

    /// <summary>Counts every change, so a window redraws its lists only when something moved.</summary>
    internal static int Version { get; private set; }

    internal static void Initialize()
    {
        registered = Register<DiplomacyState>(
            static (writer, message) => writer.WriteString(message.Text),
            static reader => new DiplomacyState { Text = reader.ReadString() })
            && Register<TreatyMessage>(WriteTreaty, ReadTreaty);
    }

    internal static void Reset()
    {
        Alliances.Clear();
        Pacts.Clear();
        PactsWarned.Clear();
        WarsAt.Clear();
        Overflows.Clear();
        Treaties.Clear();
        teamsApplied = false;
        aiOfferSent = false;
        drawnAlliances = string.Empty;
        Enabled = false;
        Version++;
    }

    internal static bool IsOn(Mission? mission)
    {
        return FactionsUnitCapPatches.ReadTag(mission, DiplomacyTagPrefix, 1) == 1;
    }

    internal static string TeamTagPrefix(string faction)
    {
        return "GC Team " + faction + " ";
    }

    /// <summary>The faction's starting team: 0 for none, else 1 to <see cref="MaxTeams"/>.</summary>
    internal static int TeamOf(Mission? mission, string faction)
    {
        return FactionsUnitCapPatches.ReadTag(mission, TeamTagPrefix(faction), MaxTeams);
    }

    internal static bool AreAllied(FactionHQ? a, FactionHQ? b)
    {
        return Alliances.Count > 0 && TryKey(a, b, out (string, string) key) && Alliances.Contains(key);
    }

    /// <summary>Allied with no war declared: they share radar. Under a declared war the units stay
    /// friendly until it starts, but nothing more is shared.</summary>
    internal static bool AreSharing(FactionHQ? a, FactionHQ? b)
    {
        return AreAllied(a, b) && WarSecondsLeft(a, b) <= 0f;
    }

    /// <summary>Sharing, and on the same starting team: an alliance made in play shares no bases.</summary>
    internal static bool AreTeammates(FactionHQ? a, FactionHQ? b)
    {
        if (a == null || b == null || !AreSharing(a, b))
        {
            return false;
        }

        int team = TeamOf(MissionManager.CurrentMission, a.faction.factionName);
        return team > 0 && team == TeamOf(MissionManager.CurrentMission, b.faction.factionName);
    }

    internal static bool HasPact(FactionHQ? a, FactionHQ? b)
    {
        return PactSecondsLeft(a, b) > 0f;
    }

    internal static float PactSecondsLeft(FactionHQ? a, FactionHQ? b)
    {
        return Pacts.Count > 0 && TryKey(a, b, out (string, string) key) && Pacts.TryGetValue(key, out float ends)
            ? Mathf.Max(0f, ends - Time.time)
            : 0f;
    }

    /// <summary>Seconds until a declared war ends the two factions' alliance, 0 with none.</summary>
    internal static float WarSecondsLeft(FactionHQ? a, FactionHQ? b)
    {
        return WarsAt.Count > 0 && TryKey(a, b, out (string, string) key) && WarsAt.TryGetValue(key, out float ends)
            ? Mathf.Max(0f, ends - Time.time)
            : 0f;
    }

    /// <summary>Allied or under a pact: neither side's units fight or capture the other's.</summary>
    internal static bool AreFriendly(FactionHQ? a, FactionHQ? b)
    {
        return AreAllied(a, b) || HasPact(a, b);
    }

    internal static bool HasOffered(FactionHQ? from, FactionHQ? to)
    {
        return Pending(from, to, Kind.Alliance) != null;
    }

    /// <summary>True when every faction listed is allied with every other: they win together.</summary>
    internal static bool AllAllied(List<FactionHQ> hqs)
    {
        for (int i = 0; i < hqs.Count; i++)
        {
            for (int j = i + 1; j < hqs.Count; j++)
            {
                if (!AreAllied(hqs[i], hqs[j]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    internal static int OverflowOf(FactionHQ? hq)
    {
        return hq != null && hq.faction != null && Overflows.TryGetValue(hq.faction.factionName, out int thousands) ? thousands : 0;
    }

    internal static int[] TreatyIds()
    {
        return Treaties.Keys.ToArray();
    }

    /// <summary>One field of a treaty, by name, for a mod that reads them by reflection.</summary>
    internal static object? TreatyField(int id, string field)
    {
        if (!Treaties.TryGetValue(id, out Treaty treaty))
        {
            return null;
        }

        return field switch
        {
            "Kind" => (int)treaty.Kind,
            "From" => treaty.From,
            "To" => treaty.To,
            "Minutes" => treaty.Minutes,
            "Tribute" => treaty.Tribute,
            "Text" => treaty.Text,
            "Ink" => treaty.Ink,
            "FromSignature" => treaty.FromSignature,
            "ToSignature" => treaty.ToSignature,
            "Status" => (int)treaty.Status,
            "SecondsLeft" => Mathf.Max(0f, treaty.LapsesAt - Time.time),
            _ => null,
        };
    }

    /// <summary>The local player's faction sends a treaty. Null when sent, else why not (on a guest
    /// the host may still refuse it, in chat).</summary>
    internal static string? SendTreaty(int kind, FactionHQ? to, int minutes, int tribute, string? text, byte[]? ink, byte[]? signature)
    {
        if (!GameManager.GetLocalPlayer(out Player player) || player.HQ == null || to == null || to.faction == null)
        {
            return "Join a faction first.";
        }

        Treaty treaty = new()
        {
            Kind = (Kind)Mathf.Clamp(kind, 0, 4),
            From = player.HQ.faction.factionName,
            To = to.faction.factionName,
            Minutes = minutes,
            Tribute = tribute,
            Text = Clip(text),
            Ink = Clip(ink),
            FromSignature = Clip(signature),
        };
        if (IsHost())
        {
            return Propose(player.HQ, treaty);
        }

        if (!Enabled)
        {
            return "Diplomacy is off in this match.";
        }

        NetworkManagerNuclearOption.i.Client.Send(ToMessage(treaty));
        return null;
    }

    /// <summary>The local player's faction answers treaty <paramref name="id"/>: signs it with
    /// <paramref name="signature"/>, or tears it up when that is null; the sender withdraws it.</summary>
    internal static string? AnswerTreaty(int id, byte[]? signature)
    {
        if (!GameManager.GetLocalPlayer(out Player player) || player.HQ == null)
        {
            return "Join a faction first.";
        }

        if (IsHost())
        {
            return Answer(player.HQ, id, signature);
        }

        NetworkManagerNuclearOption.i.Client.Send(new TreatyMessage { Id = id, Status = (byte)(signature == null ? Status.Declined : Status.Signed), ToSignature = Clip(signature) });
        return null;
    }

    internal static void Tick()
    {
        NetworkManagerNuclearOption? manager = NetworkManagerNuclearOption.IsLoaded ? NetworkManagerNuclearOption.i : null;
        if (manager == null || !registered)
        {
            return;
        }

        if (manager.Server == null || !manager.Server.Active)
        {
            NetworkClient? client = manager.Client;
            if (client != null && client.Active && !ReferenceEquals(boundClient, client.MessageHandler))
            {
                boundClient = client.MessageHandler;
                boundClient.RegisterHandler<DiplomacyState>(OnState, allowUnauthenticated: false);
                boundClient.RegisterHandler<TreatyMessage>(OnTreatyFromHost, allowUnauthenticated: false);
            }

            return;
        }

        if (!ReferenceEquals(boundServer, manager.Server.MessageHandler))
        {
            boundServer = manager.Server.MessageHandler;
            boundServer.RegisterHandler<TreatyMessage>(OnTreatyFromGuest, allowUnauthenticated: false);
        }

        if (!MissionManager.IsRunning || GameManager.gameState == GameState.Editor)
        {
            return;
        }

        if (!teamsApplied)
        {
            teamsApplied = true;
            Enabled = IsOn(MissionManager.CurrentMission);
            DealTeams(MissionManager.CurrentMission);
            Changed();
        }

        float now = Time.time;
        if (now >= nextSyncAt)
        {
            nextSyncAt = now + ResyncSeconds;
            foreach (INetworkPlayer guest in FactionsPlayers.ModdedGuestList)
            {
                SendState(guest);
            }

            ApplyOverflows();
        }

        TestAiOffer();

        foreach (Treaty treaty in Treaties.Values.Where(t => t.Status == Status.Pending && t.LapsesAt < now).ToList())
        {
            treaty.Status = Status.Lapsed;
            Say($"{treaty.From}'s {Title(treaty.Kind)} to {treaty.To} lapsed unsigned.");
            Publish(treaty);
        }

        foreach (KeyValuePair<(string, string), float> pact in Pacts.Where(p => p.Value - now < PactWarnSeconds && p.Value >= now && !PactsWarned.Contains(p.Key)).ToList())
        {
            PactsWarned.Add(pact.Key);
            Say($"The non-aggression pact between {pact.Key.Item1} and {pact.Key.Item2} runs out in {Clock(pact.Value - now)}. Renew it or get ready.");
        }

        foreach (KeyValuePair<(string, string), float> pact in Pacts.Where(p => p.Value < now).ToList())
        {
            Pacts.Remove(pact.Key);
            PactsWarned.Remove(pact.Key);
            Say($"The non-aggression pact between {pact.Key.Item1} and {pact.Key.Item2} has run out.");
            Changed();
        }

        foreach (KeyValuePair<(string, string), float> war in WarsAt.Where(w => w.Value < now).ToList())
        {
            WarsAt.Remove(war.Key);
            Alliances.Remove(war.Key);
            Say($"The alliance between {war.Key.Item1} and {war.Key.Item2} is over: they are at war.");
            FactionsApi.Announce?.Invoke($"WAR: {war.Key.Item1.ToUpperInvariant()} AND {war.Key.Item2.ToUpperInvariant()}");
            Changed();
        }
    }

    /// <summary>Host: a guest with the mod said hello; tell it where things stand.</summary>
    internal static void SendState(INetworkPlayer guest)
    {
        if (guest.IsConnected)
        {
            guest.Send(new DiplomacyState { Text = Serialize() });
        }
    }

    /// <summary>Host: a guest with the mod said hello: every treaty of this match too.</summary>
    internal static void SendAll(INetworkPlayer guest)
    {
        SendState(guest);
        foreach (Treaty treaty in Treaties.Values)
        {
            guest.Send(ToMessage(treaty));
        }
    }

    /// <summary>Host: a chat line. True when it was a diplomacy command, which is swallowed.</summary>
    internal static bool TryHandleChat(Player player, string message)
    {
        if (message.Length < 2 || message[0] != '!')
        {
            return false;
        }

        string[] words = message[1..].Trim().Split(Space, StringSplitOptions.RemoveEmptyEntries);
        string command = words.Length > 0 ? words[0].ToUpperInvariant() : string.Empty;
        string argument = words.Length > 1 ? words[1] : string.Empty;
        int minutes = words.Length > 2 && int.TryParse(words[2], out int m) ? m : 10;
        switch (command)
        {
            case "ALLY":
            case "ACCEPT":
                Run(player, argument, (mine, other) => SignOrPropose(mine, other, Kind.Alliance, minutes));
                return true;
            case "PACT":
                Run(player, argument, (mine, other) => SignOrPropose(mine, other, Kind.Pact, minutes));
                return true;
            case "DECLINE":
            case "REJECT":
                Run(player, argument, (mine, other) =>
                {
                    Treaty? offer = Treaties.Values.LastOrDefault(t => t.Status == Status.Pending && t.From == other.faction.factionName && t.To == mine.faction.factionName);
                    return offer == null ? $"{other.faction.factionName} has sent you nothing to tear up." : Answer(mine, offer.Id, null);
                });
                return true;
            case "BREAK":
            case "UNALLY":
            case "WAR":
                Run(player, argument, (mine, other) =>
                {
                    Treaty? mineOut = Treaties.Values.LastOrDefault(t => t.Status == Status.Pending && t.From == mine.faction.factionName && t.To == other.faction.factionName);
                    return mineOut != null
                        ? Answer(mine, mineOut.Id, null)
                        : Propose(mine, new Treaty { Kind = Kind.War, From = mine.faction.factionName, To = other.faction.factionName });
                });
                return true;
            case "GIVE":
            case "PAY":
                int thousands = words.Length > 2 && float.TryParse(words[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float millions) ? Mathf.RoundToInt(millions * 1000f) : 0;
                Run(player, argument, (mine, other) => Propose(mine, new Treaty { Kind = Kind.Gift, To = other.faction.factionName, Tribute = thousands }));
                return true;
            case "OVERFLOW":
                int over = float.TryParse(argument, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float overMillions) ? Mathf.RoundToInt(overMillions * 1000f) : 0;
                string? overRefusal = player.HQ == null ? "Join a faction first." : SetOverflow(player.HQ, over);
                if (overRefusal != null)
                {
                    Tell(player, overRefusal);
                }

                return true;
            case "DIPLO":
            case "DIPLOMACY":
                Tell(player, Describe(player.HQ));
                return true;
            default:
                return false;
        }
    }

    /// <summary>Round trips of the sync text and of a treaty message, and the pair key reads both
    /// ways. Run at plugin load.</summary>
    internal static bool SelfCheck()
    {
        Reset();
        Enabled = true;
        Alliances.Add(Key("Primeva", "Boscali"));
        Pacts[Key("Kharrow", "Cindral")] = Time.time + 600f;
        Overflows["Cindral"] = 50000;
        string text = Serialize();
        Reset();
        Parse(text);
        bool ok = Enabled && Alliances.Contains(Key("Boscali", "Primeva")) && Alliances.Count == 1
            && Pacts.TryGetValue(Key("Cindral", "Kharrow"), out float ends) && ends - Time.time > 590f
            && Overflows.TryGetValue("Cindral", out int overflowBack) && overflowBack == 50000;

        NetworkWriter writer = new(4096, false);
        TreatyMessage sent = new() { Id = 7, Kind = 1, From = "Cindral", To = "Kharrow", Minutes = 10, Tribute = 500, Text = "Peace", Ink = new byte[] { 255, 0, 1, 2 }, FromSignature = new byte[] { 255, 1 }, ToSignature = Array.Empty<byte>(), Status = 1, SecondsLeft = 90 };
        WriteTreaty(writer, sent);
        using NetworkReader reader = new();
        reader.Reset(writer.ToArraySegment());
        TreatyMessage back = ReadTreaty(reader);
        ok &= back.Id == 7 && back.Kind == 1 && back.To == "Kharrow" && back.Tribute == 500 && back.Text == "Peace"
            && back.Ink.Length == 4 && back.FromSignature.Length == 2 && back.ToSignature.Length == 0 && back.SecondsLeft == 90;
        Reset();
        return ok;
    }

    private static bool Register<T>(Action<NetworkWriter, T> write, Func<NetworkReader, T> read)
    {
        Writer<T>.Write = write;
        Reader<T>.Read = read;
        int id = MessagePacker.GetId<T>();
        if (MessagePacker.MessageTypes.TryGetValue(id, out Type existing) && existing != typeof(T))
        {
            FactionsPlugin.Log.LogError($"Diplomacy sync is off: message id {id} already belongs to {existing.FullName}.");
            return false;
        }

        MessagePacker.RegisterMessage<T>();
        return true;
    }

    private static bool IsHost()
    {
        return NetworkManagerNuclearOption.IsLoaded && NetworkManagerNuclearOption.i.Server != null && NetworkManagerNuclearOption.i.Server.Active;
    }

    private static string? SignOrPropose(FactionHQ mine, FactionHQ other, Kind kind, int minutes)
    {
        Treaty? offer = Pending(other, mine, kind);
        return offer != null
            ? Answer(mine, offer.Id, Array.Empty<byte>())
            : Propose(mine, new Treaty { Kind = kind, From = mine.faction.factionName, To = other.faction.factionName, Minutes = minutes });
    }

    /// <summary>Host: <paramref name="from"/> sends <paramref name="treaty"/>. Null when it went out.</summary>
    private static string? Propose(FactionHQ from, Treaty treaty)
    {
        if (treaty.Kind == Kind.Overflow)
        {
            return SetOverflow(from, treaty.Tribute);
        }

        FactionHQ? to = FactionRegistry.HqFromName(treaty.To);
        string? refusal = CheckParties(from, to);
        if (refusal != null)
        {
            return refusal;
        }

        string me = from.faction.factionName;
        string them = to!.faction.factionName;
        if (treaty.Kind == Kind.Gift)
        {
            return Give(from, to, treaty.Tribute);
        }

        treaty.From = me;
        treaty.Minutes = treaty.Kind == Kind.Pact ? Mathf.Clamp(treaty.Minutes, 1, 60) : 0;
        treaty.Tribute = treaty.Kind == Kind.War ? 0 : Mathf.Clamp(treaty.Tribute, 0, 1000000);
        refusal = treaty.Kind switch
        {
            Kind.Alliance when AreAllied(from, to) => $"{me} and {them} are already allies.",
            Kind.Pact when AreAllied(from, to) => $"{me} and {them} are allies already; a pact adds nothing.",
            Kind.Pact when HasPact(from, to) => $"A pact with {them} already runs for {Clock(PactSecondsLeft(from, to))}.",
            Kind.War when !AreAllied(from, to) => $"{me} is not allied with {them}: there is no peace to declare war on.",
            Kind.War when WarsAt.TryGetValue(Key(me, them), out float warAt) => $"War on {them} is declared already: the alliance ends in {Clock(warAt - Time.time)}.",
            Kind.War when HasPact(from, to) => $"The non-aggression pact with {them} cannot be broken: it runs for {Clock(PactSecondsLeft(from, to))} more.",
            _ when treaty.Kind != Kind.War && Pending(from, to, treaty.Kind) != null => $"{them} has your {Title(treaty.Kind)} on its desk already.",
            _ when Pending(to, from, treaty.Kind) != null => $"{them} has already sent you a {Title(treaty.Kind)}: sign that one.",
            _ when treaty.Tribute > 0 && from.factionFunds * 1000f < treaty.Tribute => $"{me} cannot pay that tribute.",
            _ => null,
        };
        if (refusal != null)
        {
            return refusal;
        }

        treaty.Id = nextId++;
        treaty.LapsesAt = Time.time + LapseSeconds;
        Treaties[treaty.Id] = treaty;
        if (treaty.Kind == Kind.War)
        {
            WarsAt[Key(me, them)] = Time.time + WarNoticeSeconds;
            treaty.Status = Status.Signed;
            Say($"{me.ToUpperInvariant()} DECLARES WAR ON {them.ToUpperInvariant()}! The alliance holds {Clock(WarNoticeSeconds)} more, then they are at war.");
            FactionsApi.Announce?.Invoke($"{me.ToUpperInvariant()} DECLARES WAR ON {them.ToUpperInvariant()}");
            Publish(treaty);
            return null;
        }

        Say($"{me} sends {them} a {Title(treaty.Kind)}{Clauses(treaty)}.{(to.GetPlayers(sortByScore: false).Count > 0 ? $" {them}: sign it in the DIPLOMACY window, or type !{(treaty.Kind == Kind.Pact ? "pact" : "ally")} {me}." : string.Empty)}");
        Publish(treaty);
        if (to.GetPlayers(sortByScore: false).Count == 0)
        {
            AiAnswer(to, treaty);
        }

        return null;
    }

    /// <summary>Host: <paramref name="hq"/>'s funds over <paramref name="thousands"/> go to its allies from now on; 0 stops it.</summary>
    private static string? SetOverflow(FactionHQ hq, int thousands)
    {
        if (hq.faction == null || IsOut(hq))
        {
            return "Join a faction first.";
        }

        string name = hq.faction.factionName;
        if (thousands <= 0)
        {
            Overflows.Remove(name);
            Say($"{name} keeps its own funds again.");
        }
        else
        {
            Overflows[name] = Mathf.Min(thousands, 1000000000);
            Say($"{name} hands its allies whatever it holds over ${thousands / 1000f:0.###}m.");
        }

        Changed();
        return null;
    }

    /// <summary>Host, every few seconds: each faction over its threshold tops up its allies, poorest
    /// first, to that same figure (so two rich allies never pass money back and forth). What no ally
    /// has room for stays.</summary>
    private static void ApplyOverflows()
    {
        if (Overflows.Count == 0 || Alliances.Count == 0)
        {
            return;
        }

        List<FactionHQ> hqs = Contenders();
        foreach (FactionHQ from in hqs)
        {
            float threshold = OverflowOf(from) / 1000f;
            if (threshold <= 0f)
            {
                continue;
            }

            foreach (FactionHQ to in hqs.Where(h => h != from && AreAllied(from, h)).OrderBy(h => h.factionFunds))
            {
                float give = Mathf.Min(from.factionFunds - threshold, threshold - to.factionFunds);
                if (give <= 0f)
                {
                    break;
                }

                from.AddFunds(-give);
                to.AddFunds(give);
            }
        }
    }

    /// <summary>Host: <paramref name="from"/> hands <paramref name="to"/> <paramref name="thousands"/> thousand dollars, at once.</summary>
    private static string? Give(FactionHQ from, FactionHQ to, int thousands)
    {
        if (thousands <= 0)
        {
            return "Give how much? !give <faction> <millions>";
        }

        if (from.factionFunds * 1000f < thousands)
        {
            return $"{from.faction.factionName} holds only ${from.factionFunds:0.###}m.";
        }

        from.AddFunds(-thousands / 1000f);
        to.AddFunds(thousands / 1000f);
        Say($"{from.faction.factionName} gives {to.faction.factionName} ${thousands / 1000f:0.###}m.");
        return null;
    }

    private static float ReadAiOfferAt()
    {
        string[] args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "-gcfAiOffer");
        return at < 0 ? -1f
            : at + 1 < args.Length && float.TryParse(args[at + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float s) ? s : 30f;
    }

    /// <summary>Test only: the first other faction offers the local player's an alliance, once.</summary>
    private static void TestAiOffer()
    {
        if (aiOfferSent || AiOfferAt < 0f || !Enabled || Time.timeSinceLevelLoad < AiOfferAt
            || !GameManager.GetLocalHQ(out FactionHQ local) || local.faction == null)
        {
            return;
        }

        FactionHQ? ai = Contenders().FirstOrDefault(h => h != local && !AreAllied(h, local));
        if (ai == null)
        {
            return;
        }

        aiOfferSent = true;
        string? refusal = Propose(ai, new Treaty
        {
            Kind = Kind.Alliance,
            To = local.faction.factionName,
            Text = $"{ai.faction.factionName} offers {local.faction.factionName} an alliance against the rest. Our guns will not turn on yours.",
            FromSignature = Squiggle(nextId),
        });
        FactionsPlugin.Log.LogInfo(refusal ?? $"-gcfAiOffer: {ai.faction.factionName} offered {local.faction.factionName} an alliance.");
    }

    /// <summary>An AI faction signs a pact, and an alliance that does not end the war there and then.</summary>
    private static void AiAnswer(FactionHQ ai, Treaty treaty)
    {
        bool sign = true;
        if (treaty.Kind == Kind.Alliance && !AutoAlly)
        {
            (string, string) key = Key(treaty.From, treaty.To);
            Alliances.Add(key);
            sign = !AllAllied(Contenders());
            Alliances.Remove(key);
        }

        Answer(ai, treaty.Id, sign ? Squiggle(treaty.Id) : null);
    }

    /// <summary>Host: <paramref name="hq"/> signs, tears up (null <paramref name="signature"/>) or,
    /// as the sender, withdraws treaty <paramref name="id"/>.</summary>
    private static string? Answer(FactionHQ hq, int id, byte[]? signature)
    {
        if (!Treaties.TryGetValue(id, out Treaty treaty) || treaty.Status != Status.Pending || hq.faction == null)
        {
            return "That treaty is no longer on the table.";
        }

        string name = hq.faction.factionName;
        if (treaty.From == name)
        {
            treaty.Status = Status.Withdrawn;
            Say($"{name} withdraws its {Title(treaty.Kind)} to {treaty.To}.");
            Publish(treaty);
            return null;
        }

        if (treaty.To != name)
        {
            return "That treaty is not addressed to you.";
        }

        if (signature == null)
        {
            treaty.Status = Status.Declined;
            Say($"{name} tears up {treaty.From}'s {Title(treaty.Kind)}.");
            Publish(treaty);
            return null;
        }

        FactionHQ? from = FactionRegistry.HqFromName(treaty.From);
        string? refusal = CheckParties(from, hq)
            ?? (treaty.Kind == Kind.Alliance && AreAllied(from, hq) ? "You are allies already." : null)
            ?? (treaty.Kind == Kind.Pact && (AreAllied(from, hq) || HasPact(from, hq)) ? "A pact or alliance binds you already." : null)
            ?? (treaty.Tribute > 0 && from!.factionFunds * 1000f < treaty.Tribute ? $"{treaty.From} can no longer pay the tribute." : null);
        if (refusal != null)
        {
            return refusal;
        }

        treaty.ToSignature = signature;
        treaty.Status = Status.Signed;
        if (treaty.Tribute > 0)
        {
            from!.AddFunds(-treaty.Tribute / 1000f);
            hq.AddFunds(treaty.Tribute / 1000f);
        }

        if (treaty.Kind == Kind.Alliance)
        {
            Alliances.Add(Key(treaty.From, name));
            Say($"{treaty.From} and {name} sign a Treaty of Alliance{Clauses(treaty)}. They are allies.");
        }
        else
        {
            Pacts[Key(treaty.From, name)] = Time.time + (treaty.Minutes * 60f);
            Say($"{treaty.From} and {name} sign a Non-Aggression Pact{Clauses(treaty)}. Neither may attack the other until it runs out.");
        }

        Publish(treaty);
        if (treaty.Kind == Kind.Alliance)
        {
            FactionsService.CheckVictory();
        }

        return null;
    }

    private static string? CheckParties(FactionHQ? a, FactionHQ? b)
    {
        if (!Enabled)
        {
            return "Diplomacy is off in this match (GC Factions Settings).";
        }

        if (a == null || b == null || a.faction == null || b.faction == null || a == b)
        {
            return "No such faction.";
        }

        return IsOut(a) || IsOut(b) ? "That faction is not in the war." : null;
    }

    private static bool IsOut(FactionHQ hq)
    {
        return FactionsService.IsEliminated(hq) || FactionsApi.IsBystander?.Invoke(hq) == true;
    }

    private static Treaty? Pending(FactionHQ? from, FactionHQ? to, Kind kind)
    {
        if (Treaties.Count == 0 || from == null || to == null || from.faction == null || to.faction == null)
        {
            return null;
        }

        foreach (Treaty treaty in Treaties.Values)
        {
            if (treaty.Status == Status.Pending && treaty.Kind == kind && treaty.From == from.faction.factionName && treaty.To == to.faction.factionName)
            {
                return treaty;
            }
        }

        return null;
    }

    private static void Run(Player player, string argument, Func<FactionHQ, FactionHQ, string?> action)
    {
        FactionHQ? mine = player.HQ;
        if (mine == null || mine.faction == null || FactionsService.IsEliminated(mine))
        {
            Tell(player, "Join a faction first.");
            return;
        }

        FactionHQ? other = Find(argument);
        if (other == null || other == mine)
        {
            Tell(player, $"No such faction \"{argument}\". Factions: {string.Join(", ", Others(mine).Select(h => h.faction.factionName))}.");
            return;
        }

        string? refusal = action(mine, other);
        if (refusal != null)
        {
            Tell(player, refusal);
        }
    }

    /// <summary>Every faction picked for the same team on the settings page starts allied with the rest of it.</summary>
    private static void DealTeams(Mission? mission)
    {
        for (int team = 1; team <= MaxTeams; team++)
        {
            List<string> names = new();
            foreach (FactionHQ hq in FactionRegistry.GetSortedHQs())
            {
                string? name = hq == null || hq.faction == null ? null : hq.faction.factionName;
                if (name != null && TeamOf(mission, name) == team)
                {
                    names.ForEach(n => Alliances.Add(Key(n, name)));
                    names.Add(name);
                }
            }

            if (names.Count > 1)
            {
                Say($"Alliance: {string.Join(" + ", names)}.");
            }
        }
    }

    private static string Describe(FactionHQ? mine)
    {
        if (!Enabled && Alliances.Count == 0)
        {
            return "Diplomacy is off in this match (GC Factions Settings).";
        }

        if (mine == null || mine.faction == null)
        {
            return Help;
        }

        List<string> lines = new();
        foreach (FactionHQ other in Others(mine))
        {
            string name = other.faction.factionName;
            if (AreAllied(mine, other))
            {
                lines.Add(WarsAt.TryGetValue(Key(mine.faction.factionName, name), out float warAt)
                    ? $"{name}: allied, war in {Clock(warAt - Time.time)}"
                    : $"{name}: allied");
            }
            else if (HasPact(mine, other))
            {
                lines.Add($"{name}: pact, {Clock(PactSecondsLeft(mine, other))} left");
            }

            foreach (Treaty treaty in Treaties.Values.Where(t => t.Status == Status.Pending && t.From == name && t.To == mine.faction.factionName))
            {
                lines.Add($"{name} offers a {Title(treaty.Kind)}{Clauses(treaty)}");
            }
        }

        return $"{mine.faction.factionName}: {(lines.Count == 0 ? "at war with everyone" : string.Join("; ", lines))}. {(Enabled ? Help : "The teams are fixed this match.")}";
    }

    private static List<FactionHQ> Contenders()
    {
        return FactionRegistry.GetAllHQs().Where(h => h != null && h.faction != null && !IsOut(h)).ToList();
    }

    private static IEnumerable<FactionHQ> Others(FactionHQ mine)
    {
        return FactionRegistry.GetSortedHQs().Where(h => h != null && h != mine && h.faction != null && !FactionsService.IsEliminated(h));
    }

    /// <summary>A faction by its name, tag or the start of its name, any case.</summary>
    private static FactionHQ? Find(string name)
    {
        if (name.Length == 0)
        {
            return null;
        }

        FactionHQ? prefix = null;
        foreach (FactionHQ hq in FactionRegistry.GetAllHQs())
        {
            if (hq == null || hq.faction == null)
            {
                continue;
            }

            if (string.Equals(hq.faction.factionName, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(hq.faction.factionTag, name, StringComparison.OrdinalIgnoreCase))
            {
                return hq;
            }

            if (hq.faction.factionName.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                prefix = hq;
            }
        }

        return prefix;
    }

    private static string Title(Kind kind)
    {
        return kind switch
        {
            Kind.Alliance => "Treaty of Alliance",
            Kind.Pact => "Non-Aggression Pact",
            _ => "Declaration of War",
        };
    }

    private static string Clauses(Treaty treaty)
    {
        string minutes = treaty.Kind == Kind.Pact ? $" for {treaty.Minutes} min" : string.Empty;
        string tribute = treaty.Tribute > 0 ? $", with a tribute of ${treaty.Tribute / 1000f:0.###}m" : string.Empty;
        return minutes + tribute;
    }

    private static string Clock(float seconds)
    {
        int whole = Mathf.CeilToInt(seconds);
        return $"{whole / 60}:{whole % 60:00}";
    }

    /// <summary>The AI's signature: a looping scrawl across the box, different per treaty.</summary>
    private static byte[] Squiggle(int seed)
    {
        System.Random random = new(seed);
        List<byte> ink = new() { 255, 0 };
        for (int i = 0; i <= 40; i++)
        {
            float t = i / 40f;
            float x = 0.1f + (0.8f * t) + (0.05f * Mathf.Sin(t * 30f));
            float wobble = 14f + ((float)random.NextDouble() * 6f);
            float y = 0.5f + (0.25f * Mathf.Sin((t * wobble) + seed) * (1f - t));
            ink.Add((byte)Mathf.Clamp(Mathf.RoundToInt(x * 254f), 0, 254));
            ink.Add((byte)Mathf.Clamp(Mathf.RoundToInt(y * 254f), 0, 254));
        }

        return ink.ToArray();
    }

    private static bool TryKey(FactionHQ? a, FactionHQ? b, out (string First, string Second) key)
    {
        key = default;
        if (a == null || b == null || a == b || a.faction == null || b.faction == null)
        {
            return false;
        }

        key = Key(a.faction.factionName, b.faction.factionName);
        return true;
    }

    private static (string First, string Second) Key(string a, string b)
    {
        return string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
    }

    private static string Clip(string? text)
    {
        return text == null ? string.Empty : text.Length > MaxTextLength ? text[..MaxTextLength] : text;
    }

    private static byte[] Clip(byte[]? ink)
    {
        return ink == null ? Array.Empty<byte>() : ink.Length > MaxInkBytes ? ink.Take(MaxInkBytes).ToArray() : ink;
    }

    /// <summary>"1" or "0" for diplomacy on, then "+A|B" per alliance and "~A|B|seconds" per pact, "!A|B|seconds" per declared war.</summary>
    private static string Serialize()
    {
        StringBuilder text = new(Enabled ? "1" : "0");
        foreach ((string a, string b) in Alliances)
        {
            text.Append(";+").Append(a).Append('|').Append(b);
        }

        float now = Time.time;
        foreach (KeyValuePair<(string, string), float> pact in Pacts)
        {
            text.Append(";~").Append(pact.Key.Item1).Append('|').Append(pact.Key.Item2).Append('|').Append(Mathf.CeilToInt(pact.Value - now));
        }

        foreach (KeyValuePair<(string, string), float> war in WarsAt)
        {
            text.Append(";!").Append(war.Key.Item1).Append('|').Append(war.Key.Item2).Append('|').Append(Mathf.CeilToInt(war.Value - now));
        }

        foreach (KeyValuePair<string, int> overflow in Overflows)
        {
            text.Append(";$").Append(overflow.Key).Append('|').Append(overflow.Value);
        }

        return text.ToString();
    }

    private static void Parse(string text)
    {
        Alliances.Clear();
        Pacts.Clear();
        WarsAt.Clear();
        Overflows.Clear();
        string[] parts = text.Split(';');
        Enabled = parts[0] == "1";
        for (int i = 1; i < parts.Length; i++)
        {
            string[] names = parts[i][1..].Split('|');
            if (parts[i][0] == '+' && names.Length == 2)
            {
                Alliances.Add(Key(names[0], names[1]));
            }
            else if (parts[i][0] == '~' && names.Length == 3 && int.TryParse(names[2], out int seconds))
            {
                Pacts[Key(names[0], names[1])] = Time.time + seconds;
            }
            else if (parts[i][0] == '!' && names.Length == 3 && int.TryParse(names[2], out int warSeconds))
            {
                WarsAt[Key(names[0], names[1])] = Time.time + warSeconds;
            }
            else if (parts[i][0] == '$' && names.Length == 2 && int.TryParse(names[1], out int overflow))
            {
                Overflows[names[0]] = overflow;
            }
        }
    }

    /// <summary>Host: the pairs changed. Sends them on and drops friends' units from each other's
    /// tracking database, so nothing already aimed at a friend stays on it.</summary>
    private static void Changed()
    {
        Version++;
        Forget();
        foreach (INetworkPlayer guest in FactionsPlayers.ModdedGuestList)
        {
            SendState(guest);
        }
    }

    /// <summary>Host: a treaty is new or changed (and with it, maybe, the pairs).</summary>
    private static void Publish(Treaty treaty)
    {
        Changed();
        TreatyMessage message = ToMessage(treaty);
        foreach (INetworkPlayer guest in FactionsPlayers.ModdedGuestList)
        {
            if (guest.IsConnected)
            {
                guest.Send(message);
            }
        }
    }

    private static void OnState(INetworkPlayer host, DiplomacyState state)
    {
        Parse(state.Text ?? "0");
        Version++;
        Forget();
    }

    private static void OnTreatyFromHost(INetworkPlayer host, TreatyMessage message)
    {
        Treaties[message.Id] = new Treaty
        {
            Id = message.Id,
            Kind = (Kind)message.Kind,
            From = message.From,
            To = message.To,
            Minutes = message.Minutes,
            Tribute = message.Tribute,
            Text = message.Text,
            Ink = message.Ink,
            FromSignature = message.FromSignature,
            ToSignature = message.ToSignature,
            Status = (Status)message.Status,
            LapsesAt = Time.time + message.SecondsLeft,
        };
        Version++;
    }

    /// <summary>Host: a guest's player sends a treaty (id 0) or answers one.</summary>
    private static void OnTreatyFromGuest(INetworkPlayer guest, TreatyMessage message)
    {
        if (!guest.TryGetPlayer(out Player player) || player.HQ == null || player.HQ.faction == null)
        {
            return;
        }

        string? refusal = message.Id == 0
            ? Propose(player.HQ, new Treaty
            {
                Kind = (Kind)Mathf.Clamp(message.Kind, 0, 4),
                To = message.To ?? string.Empty,
                Minutes = message.Minutes,
                Tribute = message.Tribute,
                Text = Clip(message.Text),
                Ink = Clip(message.Ink),
                FromSignature = Clip(message.FromSignature),
            })
            : Answer(player.HQ, message.Id, message.Status == (byte)Status.Signed ? Clip(message.ToSignature) : null);
        if (refusal != null)
        {
            Tell(player, refusal);
        }
    }

    private static TreatyMessage ToMessage(Treaty treaty)
    {
        return new TreatyMessage
        {
            Id = treaty.Id,
            Kind = (byte)treaty.Kind,
            From = treaty.From,
            To = treaty.To,
            Minutes = treaty.Minutes,
            Tribute = treaty.Tribute,
            Text = treaty.Text,
            Ink = treaty.Ink,
            FromSignature = treaty.FromSignature,
            ToSignature = treaty.ToSignature,
            Status = (byte)treaty.Status,
            SecondsLeft = Mathf.CeilToInt(Mathf.Max(0f, treaty.LapsesAt - Time.time)),
        };
    }

    private static void WriteTreaty(NetworkWriter writer, TreatyMessage message)
    {
        writer.WriteInt32(message.Id);
        writer.WriteByte(message.Kind);
        writer.WriteString(message.From ?? string.Empty);
        writer.WriteString(message.To ?? string.Empty);
        writer.WriteInt32(message.Minutes);
        writer.WriteInt32(message.Tribute);
        writer.WriteString(message.Text ?? string.Empty);
        writer.WriteBytesAndSize(message.Ink ?? Array.Empty<byte>());
        writer.WriteBytesAndSize(message.FromSignature ?? Array.Empty<byte>());
        writer.WriteBytesAndSize(message.ToSignature ?? Array.Empty<byte>());
        writer.WriteByte(message.Status);
        writer.WriteInt32(message.SecondsLeft);
    }

    private static TreatyMessage ReadTreaty(NetworkReader reader)
    {
        return new TreatyMessage
        {
            Id = reader.ReadInt32(),
            Kind = reader.ReadByte(),
            From = reader.ReadString(),
            To = reader.ReadString(),
            Minutes = reader.ReadInt32(),
            Tribute = reader.ReadInt32(),
            Text = reader.ReadString(),
            Ink = reader.ReadBytesAndSize() ?? Array.Empty<byte>(),
            FromSignature = reader.ReadBytesAndSize() ?? Array.Empty<byte>(),
            ToSignature = reader.ReadBytesAndSize() ?? Array.Empty<byte>(),
            Status = reader.ReadByte(),
            SecondsLeft = reader.ReadInt32(),
        };
    }

    private static void Forget()
    {
        RedrawMap();
        if (!Any)
        {
            return;
        }

        List<FactionHQ> hqs = new(FactionRegistry.GetAllHQs());
        foreach (FactionHQ hq in hqs)
        {
            foreach (FactionHQ other in hqs)
            {
                if (!AreFriendly(hq, other))
                {
                    continue;
                }

                foreach (PersistentID id in other.factionUnits.ToList())
                {
                    if (id.TryGetUnit(out Unit unit))
                    {
                        hq.DeregisterTrackedUnit(unit);
                    }
                }
            }
        }
    }

    /// <summary>Allies show as friends on the local map: when the alliances change, recolour every
    /// icon by redrawing the map.</summary>
    private static void RedrawMap()
    {
        // Declared wars are in the key too: a teammate's airbases leave the map when war is declared.
        string now = string.Join(";", Alliances.Select(p => p.Item1 + "+" + p.Item2).Concat(WarsAt.Keys.Select(p => p.Item1 + "!" + p.Item2)).OrderBy(s => s, StringComparer.Ordinal));
        DynamicMap? map = SceneSingleton<DynamicMap>.i;
        if (now == drawnAlliances || map == null)
        {
            return;
        }

        drawnAlliances = now;
        foreach (Unit unit in UnitRegistry.allUnits.ToList())
        {
            map.UpdateUnitFaction(unit);
        }

        FactionsDiplomacyPatches.ShowAllies(map, map.HQ);
        if (map.HQ != null)
        {
            map.RefreshAirbases();
        }
    }

    private static void Say(string text)
    {
        FactionsPlugin.Log.LogInfo(text);
        NetworkSceneSingleton<ChatManager>.i?.RpcServerMessage(text, false);
    }

    private static void Tell(Player player, string text)
    {
        if (player.Owner != null)
        {
            NetworkSceneSingleton<ChatManager>.i?.RpcTargetServerMessage(player.Owner, text, false);
        }
    }

    /// <summary>Host to a guest with the mod: the pairs and whether diplomacy is on.</summary>
    internal struct DiplomacyState
    {
        public string Text;
    }

    /// <summary>One treaty, whole: host to guests when it changes; a guest to the host to send one
    /// (id 0) or to answer one (its id, signed or not).</summary>
    internal struct TreatyMessage
    {
        public int Id;
        public byte Kind;
        public string From;
        public string To;
        public int Minutes;

        /// <summary>Paid by the sender to the signer when signed, in thousands of dollars.</summary>
        public int Tribute;
        public string Text;
        public byte[] Ink;
        public byte[] FromSignature;
        public byte[] ToSignature;
        public byte Status;
        public int SecondsLeft;
    }

    private sealed class Treaty
    {
        internal int Id { get; set; }

        internal Kind Kind { get; set; }

        internal string From { get; set; } = string.Empty;

        internal string To { get; set; } = string.Empty;

        internal int Minutes { get; set; }

        internal int Tribute { get; set; }

        internal string Text { get; set; } = string.Empty;

        internal byte[] Ink { get; set; } = Array.Empty<byte>();

        internal byte[] FromSignature { get; set; } = Array.Empty<byte>();

        internal byte[] ToSignature { get; set; } = Array.Empty<byte>();

        internal Status Status { get; set; }

        internal float LapsesAt { get; set; }
    }
}
