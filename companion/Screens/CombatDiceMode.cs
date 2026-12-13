using DiceyA11y.Bridge;
using DiceyA11y.Core;

namespace DiceyA11y.Screens;

/// <summary>
/// The game's own dice mode (A on a card, then the d-pad over the dice): what the hovered dice
/// would do on the chosen card. The board (CombatBoard.cs) never enters it, but the game's flow
/// still runs it under a tutorial box (Enter is the game's there) and when a key reaches the game.
/// </summary>
public sealed partial class CombatHandler
{
    // ------------------------------------------------------------------ dice

    /// <summary>
    /// While a dice is hovered the card shows what it would do with that dice ("Do 5
    /// damage"). That is the line a sighted player checks before committing.
    /// </summary>
    private static string DicePreview(ScreenContext ctx)
    {
        var Selected = CombatHandler.Selected;
        if (ctx.Bridge.Eval(Selected + ".skillcard").AsString() == "witch")
        {
            var dice = ctx.Bridge.Batch(Hover + ".basevalue", Hover + ".modifier", Hover + ".blind");
            return dice[2].AsBool() ? "" : ". " + SpellForDice(ctx, dice[0].AsInt() + dice[1].AsInt());
        }
        if (ShowsStolenCard(ctx.Bridge.Eval(Selected + ".skillcard").AsString()) && ctx.Bridge.Eval("{Game}.player.stolencard.name").Exists)
            Selected = "{Game}.player.stolencard";
        var v = ctx.Bridge.Batch(Selected + ".x", Selected + ".y", Selected + ".width", Selected + ".height");
        if (!v[0].Exists) return "";
        var rect = new Rect(v[0].AsDouble(), v[1].AsDouble(), v[2].AsDouble(), v[3].AsDouble());
        var card = new Card("", rect.X, rect.Y, rect.Width, rect.Height, true, true, 0, 0, 0, 0, false);
        var slotBoxes = SlotBoxes(ctx, Selected, card);
        var hud = HudKeys(ctx);
        var face = ctx.Stage.Current.Where(p => rect.Contains(p) && !slotBoxes.Any(b => b.Contains(p)) && !IsHud(hud, p))
                      .Select(p => p.Text).Skip(1).ToList();   // first is the card's name
        return face.Count == 0 ? "" : ". " + string.Join(". ", face);
    }

    /// <summary>
    /// The hovered dice and what it would do on the chosen card - or that the card will not
    /// take it, which the game shows by not lighting the slot up. <paramref name="fits"/> is
    /// false in that case.
    /// </summary>
    private static List<string> DiceParts(ScreenContext ctx, out bool fits)
    {
        fits = true;
        var dice = DescribeHoverDice(ctx);
        if (dice.Length == 0) return new List<string>();

        var card = Selected;
        if (ShowsStolenCard(ctx.Bridge.Eval(Selected + ".skillcard").AsString()) && ctx.Bridge.Eval("{Game}.player.stolencard.name").Exists)
            card = "{Game}.player.stolencard";
        var v = ctx.Bridge.Batch(Hover + ".basevalue", Hover + ".modifier", Hover + ".blind");
        // A blind dice hides its number, so whether it fits must stay hidden too.
        if (!v[2].AsBool() && !Fits(ctx, v[0].AsInt() + v[1].AsInt(), blind: false, locked: false, card))
        {
            fits = false;
            return new List<string> { Strings.T("dice.unfit", dice, CardText.Name(ctx, card)) };
        }
        var parts = new List<string> { dice };
        var preview = DicePreview(ctx).TrimStart('.', ' ');
        if (preview.Length > 0) parts.Add(preview);
        return parts;
    }

    private static string DescribeHoverDice(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch(Hover + ".basevalue", Hover + ".modifier", Hover + ".locked", Hover + ".frozen", Hover + ".burn", Hover + ".blind",
                                 Hover + ".priority", Hover + ".alternateburn", "{Rules}.burningdicecost");
        if (!v[0].Exists) return "";
        // A blind dice hides its face from the player; saying the number would be cheating.
        var parts = new List<string> { v[5].AsBool() ? Strings.T("dice.hidden")
                                     : Coins.On ? Coins.Face(v[0].AsInt() + v[1].AsInt()) : Strings.T("dice.one", v[0].AsInt() + v[1].AsInt()) };
        if (v[2].AsBool()) parts.Add(Strings.T("dice.locked"));
        if (v[6].AsBool()) parts.Add(Strings.T("dice.priority"));
        if (v[3].AsBool()) parts.Add(Strings.T("dice.frozen"));
        // "Cost 2 health" is drawn under a burning dice (Dice.hx).
        if (v[4].AsBool()) parts.Add(Strings.T("dice.burning_cost", v[8].AsInt(2)));
        if (v[7].AsBool()) parts.Add(Strings.T("dice.altburn"));
        return string.Join(", ", parts);
    }
}
