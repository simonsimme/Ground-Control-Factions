using System;
using UnityEngine;

namespace GroundControlFactions;

/// <summary>
/// For other mods (Ground Control RTS): set the hooks once at load. Everything works without them;
/// they only hand a mod with its own rules the decisions it already makes.
/// </summary>
public static class FactionsApi
{
    /// <summary>True while more than the stock two factions are in play.</summary>
    public static bool IsMultiFaction => FactionRegistry.HQLookup.Count > FactionsService.MinFactions;

    /// <summary>Set by a mod that decides itself when a faction is beaten and calls
    /// <see cref="Eliminate"/>: the built-in rule (no base held for a while) then stays off.</summary>
    public static bool ExternalVictory { get; set; }

    /// <summary>The base deal waits while this returns true (another mod is still dealing the map).</summary>
    public static Func<bool>? HoldDeal { get; set; }

    /// <summary>Called on the host for each faction with no vehicle depot after the deal, with its
    /// first land base: a mod that builds bases gives it one there.</summary>
    public static Action<FactionHQ, Airbase>? GiveStartingKit { get; set; }

    /// <summary>A faction this returns true for is not a contender (a spectator side).</summary>
    public static Func<FactionHQ, bool>? IsBystander { get; set; }

    /// <summary>Shows a line to the players; the log only when unset.</summary>
    public static Action<string>? Announce { get; set; }

    /// <summary>Diplomacy is on this match (the GC Diplomacy setting); on a guest, as the host said.
    /// Players act on it with chat commands: <c>!ally Name</c>, <c>!decline Name</c>,
    /// <c>!break Name</c>, <c>!diplo</c>.</summary>
    public static bool DiplomacyEnabled => FactionsDiplomacy.Enabled;

    /// <summary>The size of a whole army in a stock two-faction match, shared by the factions in
    /// play: what one faction may field when <paramref name="perSide"/> is what one side of two
    /// may. Never under a tenth of it.</summary>
    /// <param name="perSide">The per-side figure of a two-faction match.</param>
    /// <returns>The figure for one faction of this match.</returns>
    public static int ShareOf(int perSide)
    {
        int factions = Mathf.Max(FactionsService.MinFactions, FactionRegistry.HQLookup.Count);
        return Mathf.Max(Mathf.CeilToInt(perSide / 10f), Mathf.CeilToInt(perSide * (float)FactionsService.MinFactions / factions));
    }

    /// <summary>True for a faction knocked out of a multi-faction match that is still going.</summary>
    /// <param name="hq">The faction.</param>
    /// <returns>Whether it is out.</returns>
    public static bool IsEliminated(FactionHQ hq)
    {
        return FactionsService.IsEliminated(hq);
    }

    /// <summary>Host: knocks a faction out. When one faction is left it wins.</summary>
    /// <param name="hq">The beaten faction.</param>
    /// <param name="reason">Why, for the log.</param>
    /// <returns>True once the match is decided.</returns>
    public static bool Eliminate(FactionHQ hq, string reason)
    {
        return FactionsService.Eliminate(hq, reason);
    }

    /// <summary>True when two factions are allies: they do not fight and win together.</summary>
    /// <param name="a">One faction.</param>
    /// <param name="b">The other.</param>
    /// <returns>Whether they are allied.</returns>
    public static bool AreAllied(FactionHQ? a, FactionHQ? b)
    {
        return FactionsDiplomacy.AreAllied(a, b);
    }

    /// <summary>True when two factions started the match on the same team (<c>GC Team</c> tags) and
    /// are still allied: they share airbases and pings.</summary>
    /// <param name="a">One faction.</param>
    /// <param name="b">The other.</param>
    /// <returns>Whether they are teammates.</returns>
    public static bool AreTeammates(FactionHQ? a, FactionHQ? b)
    {
        return FactionsDiplomacy.AreTeammates(a, b);
    }

    /// <summary>True while <paramref name="from"/> has an offer of alliance open to <paramref name="to"/>.</summary>
    /// <param name="from">The faction offering.</param>
    /// <param name="to">The faction offered.</param>
    /// <returns>Whether the offer stands.</returns>
    public static bool HasOffered(FactionHQ? from, FactionHQ? to)
    {
        return FactionsDiplomacy.HasOffered(from, to);
    }

    /// <summary>True while a non-aggression pact binds the two factions.</summary>
    /// <param name="a">One faction.</param>
    /// <param name="b">The other.</param>
    /// <returns>Whether a pact runs.</returns>
    public static bool HasPact(FactionHQ? a, FactionHQ? b)
    {
        return FactionsDiplomacy.HasPact(a, b);
    }

    /// <summary>Seconds left on the two factions' pact, 0 with none.</summary>
    /// <param name="a">One faction.</param>
    /// <param name="b">The other.</param>
    /// <returns>The seconds left.</returns>
    public static float PactSecondsLeft(FactionHQ? a, FactionHQ? b)
    {
        return FactionsDiplomacy.PactSecondsLeft(a, b);
    }

    /// <summary>Seconds until a declared war ends the two factions' alliance, 0 with none.</summary>
    /// <param name="a">One faction.</param>
    /// <param name="b">The other.</param>
    /// <returns>The seconds left.</returns>
    public static float WarSecondsLeft(FactionHQ? a, FactionHQ? b)
    {
        return FactionsDiplomacy.WarSecondsLeft(a, b);
    }

    /// <summary>Goes up on every diplomatic change: read the treaties again when it moves.</summary>
    /// <returns>The change count.</returns>
    public static int DiplomacyVersion()
    {
        return FactionsDiplomacy.Version;
    }

    /// <summary>This match's treaties, oldest first.</summary>
    /// <returns>Their ids.</returns>
    public static int[] TreatyIds()
    {
        return FactionsDiplomacy.TreatyIds();
    }

    /// <summary>One field of a treaty: Kind (int: 0 alliance, 1 pact, 2 war), From, To (faction
    /// names), Minutes (int), Tribute (int, thousands of dollars), Text, Ink, FromSignature,
    /// ToSignature (byte[]: strokes of 0xFF, a colour index, then x,y byte pairs 0-254 across the
    /// drawing), Status (int: 0 pending, 1 signed, 2 declined, 3 lapsed, 4 withdrawn), SecondsLeft
    /// (float, until a pending one lapses).</summary>
    /// <param name="id">The treaty.</param>
    /// <param name="field">The field's name.</param>
    /// <returns>Its value, or null.</returns>
    public static object? TreatyField(int id, string field)
    {
        return FactionsDiplomacy.TreatyField(id, field);
    }

    /// <summary>The faction's overflow threshold: funds over it go to its allies.</summary>
    /// <param name="hq">The faction.</param>
    /// <returns>Thousands of dollars; 0 when off.</returns>
    public static int OverflowOf(FactionHQ? hq)
    {
        return FactionsDiplomacy.OverflowOf(hq);
    }

    /// <summary>The local player's faction sends a treaty (kind as in <see cref="TreatyField"/>).</summary>
    /// <param name="kind">0 alliance, 1 pact, 2 declaration of war, 3 a gift: the tribute is paid at once and no treaty is kept; 4 overflow: the sender's funds over the tribute (0 off) go to its poorest allies from now on.</param>
    /// <param name="to">The faction it is addressed to.</param>
    /// <param name="minutes">A pact's length.</param>
    /// <param name="tribute">Paid to the signer when signed, in thousands of dollars.</param>
    /// <param name="text">The sender's words.</param>
    /// <param name="ink">Drawing over the document.</param>
    /// <param name="signature">The sender's signature.</param>
    /// <returns>Null when sent, else why not.</returns>
    public static string? SendTreaty(int kind, FactionHQ? to, int minutes, int tribute, string? text, byte[]? ink, byte[]? signature)
    {
        return FactionsDiplomacy.SendTreaty(kind, to, minutes, tribute, text, ink, signature);
    }

    /// <summary>The local player's faction signs treaty <paramref name="id"/>, or tears it up when
    /// <paramref name="signature"/> is null; its sender withdraws it.</summary>
    /// <param name="id">The treaty.</param>
    /// <param name="signature">The signature, or null.</param>
    /// <returns>Null when done, else why not.</returns>
    public static string? AnswerTreaty(int id, byte[]? signature)
    {
        return FactionsDiplomacy.AnswerTreaty(id, signature);
    }

    /// <summary>True for one of the eight factions this mod adds.</summary>
    /// <param name="faction">The faction.</param>
    /// <returns>Whether it is an added one.</returns>
    public static bool IsAddedFaction(Faction? faction)
    {
        return FactionsService.IsExtra(faction);
    }
}
