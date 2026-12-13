using System.Globalization;
using DiceyA11y.Core;

namespace DiceyA11y.Screens;

/// <summary>
/// The Reunion Robot plays with coins instead of dice (Rules.reunioncoinmode, seen 2026-12-13).
/// A coin is a dice underneath: tails is odd and heads is even, silver is 1-2 and gold is 5-6
/// (Equipment.hx: the slot messages in coin mode say "Tails only!" for ODD, "Heads only!" for
/// EVEN, "Silver coins only!" for MAX2, REQUIRE1 and REQUIRE2, "Gold coins only!" for MIN5,
/// REQUIRE5 and REQUIRE6). Flips give silver coins; the Jackpot card turns a silver coin gold.
/// Only the player's dice are coins: the enemy still rolls dice (it rolled 5, 4, 6, 4), and only
/// cards whose name carries "@coin" (Plasma Blaster@coin, Jackpot@coin) have coin slots.
/// </summary>
internal static class Coins
{
    /// <summary>Rules.reunioncoinmode, read by the battle on every poll.</summary>
    public static bool On { get; set; }

    public static bool IsCoinCard(string rawName) => rawName.Contains("@coin", StringComparison.Ordinal);

    /// <summary>"silver heads", "gold tails"; a value no coin shows stays a number.</summary>
    public static string Face(int value) => value is 1 or 2 or 5 or 6
        ? Strings.T("coin." + value.ToString(CultureInfo.InvariantCulture))
        : value.ToString(CultureInfo.InvariantCulture);

    /// <summary>One of the player's dice, as a coin while coin mode is on.</summary>
    public static string Value(int value) => On ? Face(value) : value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// What a combination card still wants, from elements.Combination.getstring: "_" is a filled
    /// place; in coin mode "7" is any coin, and once one is placed the rest must match it ("77"
    /// became "_t" after a tails coin); "t" and "h" are tails and heads; digits are dice values.
    /// "h" is assumed by symmetry with "t": seen only "t" so far.
    /// </summary>
    public static string CombinationWords(string wanted, bool coin)
    {
        var left = wanted.Where(c => c != '_' && c != '|').ToList();
        if (left.Count == 0) return "";
        if (coin)
        {
            if (left.All(c => c == '7'))
                return left.Count == 1 ? Strings.T("slot.coin.NORMAL") : Strings.T("slot.coin.match", left.Count);
            return string.Join(", ", left.Select(c => c switch
            {
                't' => Strings.T("slot.coin.ODD"),
                'h' => Strings.T("slot.coin.EVEN"),
                '7' => Strings.T("slot.coin.NORMAL"),
                >= '1' and <= '6' => Face(c - '0'),
                _ => c.ToString(),
            }));
        }
        return wanted.All(c => char.IsDigit(c) || c == '_')
            ? string.Join(", ", left)
            : wanted.Replace("_", "").Replace("|", ", ");
    }

    /// <summary>How many places of a combination are still open ("_t": one).</summary>
    public static int CombinationLeft(string wanted) => wanted.Count(c => c != '_' && c != '|');
}
