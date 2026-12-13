using DiceyA11y.Bridge;
using DiceyA11y.Core;

namespace DiceyA11y.Screens;

/// <summary>
/// Reading cards: the player's card list as the cursor walks it, a card piece by piece (its
/// face as drawn, what it takes, the state it is in), the HUD text drawn over cards, and the
/// character panels that are cards too (Reunion's skill panels, the Jester's deck).
/// </summary>
public sealed partial class CombatHandler
{
    // ------------------------------------------------------------------ the card list

    private sealed record ListCard(int Index, string Name, double X, double Y, int Row, string Skill);

    /// <summary>
    /// What the cursor can land on, in list order, and where the cursor is in it (-1: nowhere
    /// known). Cards still in play and on screen: a used card is not ready, and the Jester's
    /// played cards stay in Fighter.equipment parked off screen. The Jester's deck panel is not
    /// in equipment at all (the game's own arrows wrap past it).
    /// Reunion's skill panels ARE in the list (an earlier note said the cursor never lands on
    /// them, and a first version left them out): the Thief's holds a playable enemy card, the
    /// Witch's takes a dice ("requires 5: 10 damage"), and the raw d-pad lands on both. The
    /// Warrior's refuses the cursor while his Sword is in play, and takes it by itself once the
    /// Sword is used: what the game refuses is learned by trying (SelectCard, _refused).
    /// </summary>
    private (List<ListCard> Cards, int At) ListCards(ScreenContext ctx)
    {
        var rows = ctx.Bridge.Pluck("{Game}.player.equipment", "name", "tx", "ty", "ready", "show", "skillcard", "displayrow");
        var v = ctx.Bridge.Batch(Selected + ".name", Selected + ".tx", Selected + ".ty");
        if (rows == null || !v[0].Exists) return (new List<ListCard>(), -1);
        var cards = rows.Select((r, i) => (Row: r, Index: i))
                        .Where(c => c.Row[0].Exists && c.Row[3].AsBool(true) && c.Row[4].AsBool(true)
                                    && c.Row[1].AsDouble() > -200 && c.Row[1].AsDouble() < 3840 && c.Row[2].AsDouble() > -200 && c.Row[2].AsDouble() < 2100)
                        .Select(c => new ListCard(c.Index, c.Row[0].AsString(), c.Row[1].AsDouble(), c.Row[2].AsDouble(), c.Row[6].AsInt(), c.Row[5].AsString()))
                        .OrderBy(c => Math.Round(c.X)).ThenBy(c => c.Y).ToList();
        bool Selected_(ListCard c) => c.Name == v[0].AsString() && Math.Abs(c.X - v[1].AsDouble()) < 1 && Math.Abs(c.Y - v[2].AsDouble()) < 1;
        // Known to refuse (so the count is right from the first key); anything else is learned.
        // Either way a card the game itself put the cursor on is in the list.
        cards.RemoveAll(c => (_refused.Contains(c.Index) || c.Skill == "warriorreunion") && !Selected_(c));
        return (cards, cards.FindIndex(Selected_));
    }

    /// <summary>Panels that only show Fighter.stolencard: the Thief's third card, and his Reunion panel.</summary>
    private static bool ShowsStolenCard(string skillcard) => skillcard is "stolencard" or "thiefreunion";

    /// <summary>"2 of 5": tells two copies of a card apart and says when the list has ended.</summary>
    private static string ListPosition(int count, int at) => at >= 0 && count > 1 ? Strings.T("of", at + 1, count) : "";

    /// <summary>Equipment indexes the game refused to move the cursor to this turn.</summary>
    private readonly HashSet<int> _refused = new();

    private string DescribeSelectedCard(ScreenContext ctx, bool brief) => DescribeCard(ctx, Selected, brief);

    private static string DescribeCard(ScreenContext ctx, string Selected, bool brief)
        => string.Join(brief ? ", " : ". ", CardParts(ctx, Selected));

    /// <summary>A card piece by piece: name and rules text, what it takes, the state it is in.</summary>
    private static List<string> CardParts(ScreenContext ctx, string Selected)
    {
        if (ctx.Bridge.Eval(Selected + ".skillcard").AsString() == "witch") return new List<string> { DescribeSpellbook(ctx) };

        // The Thief's third card is a placeholder (skillcard "stolencard"); what it shows and
        // plays is Fighter.stolencard, this turn's copy of one of the enemy's cards.
        var stolen = false;
        var holder = ctx.Bridge.Eval(Selected + ".skillcard").AsString();
        if (ShowsStolenCard(holder))
        {
            if (!ctx.Bridge.Eval("{Game}.player.stolencard.name").Exists) return new List<string> { Strings.T("card.stolen_none") };
            Selected = "{Game}.player.stolencard";
            stolen = true;
        }

        var v = ctx.Bridge.Batch(Selected + ".name", Selected + ".x", Selected + ".y", Selected + ".width", Selected + ".height",
                                 Selected + ".ready", Selected + ".availablethisturn", Selected + ".shockedsetting",
                                 Selected + ".remainingcountdown", Selected + ".countdown", Selected + ".needstotal", Selected + ".weakened");
        if (!v[0].Exists) return new List<string>();
        var card = new Card(v[0].AsString(), v[1].AsDouble(), v[2].AsDouble(), v[3].AsDouble(), v[4].AsDouble(),
                            v[5].AsBool(true), v[6].AsBool(true), v[7].AsInt(), v[8].AsInt(), v[9].AsInt(), v[10].AsInt(), v[11].AsBool());

        // A shocked or silenced card is covered by its shock panel: the title and what the panel
        // asks for are all there is to read (the caption "Place a dice to release shock" says less).
        // The rust counter is not drawn over the panel either (Equipment.hx: completerender).
        if (card.Shocked > 0)
        {
            var covered = new List<string> { CardText.Name(ctx, Selected).TrimEnd('-', ' '), CardText.ShockText(ctx, Selected) };
            if (card.Weakened) covered.Add(Strings.T("card.weakened"));
            if (!card.Available || !card.Ready) covered.Add(Strings.T("card.unavailable"));
            return covered.Where(p => p.Length > 0).ToList();
        }

        // Name and rules text as drawn, from inside the card.
        var rect = new Rect(card.X, card.Y, card.Width, card.Height);
        var slots = CardText.Slots(ctx, Selected);
        var slotBoxes = slots.Length == 0 ? new List<Rect>() : SlotBoxes(ctx, Selected, card);
        var hud = HudKeys(ctx);
        var face = ctx.Stage.Current.Where(p => rect.Contains(p) && !slotBoxes.Any(b => b.Contains(p)) && !IsHud(hud, p)).Select(p => p.Text).ToList();
        var parts = new List<string>();
        if (stolen) parts.Add(Strings.T(holder == "thiefreunion" ? "card.enemy_loan" : "card.stolen"));
        // A weakened card prints its name as "SWORD-"; "weakened" is said with its state below.
        if (face.Count > 0) { face[0] = face[0].TrimEnd('-', ' '); parts.AddRange(face); }
        else
        {
            // Not drawn yet (cards are still sliding in) or covered: the same text, from the card itself.
            parts.Add(CardText.Name(ctx, Selected));
            var description = CardText.Description(ctx, Selected);
            if (description.Length > 0) parts.Add(description);
        }

        // A Reunion skill panel has no name of its own on its face: say what it is first.
        if (holder.EndsWith("reunion", StringComparison.Ordinal) && holder != "thiefreunion" && parts.Count > 0)
        {
            var face_ = string.Join(", ", parts);
            parts.Clear();
            parts.Add(Strings.T("skill.panel", face_));
        }

        if (slots.Length > 0) parts.Add(slots);

        // A panel card (the Robot's Calculate / jackpot) is operated through buttons inside it.
        if (ctx.State.Focus == null && ctx.State.Buttons.Count >= 2 && ctx.Bridge.Eval(Selected + ".skillcard").AsString().Length > 0)
            parts.Add(Strings.T("battle.panel_hint"));

        // Reunion's Warrior: a dice put on a card stays there until the card is fired with a second A ("PLAY").
        var loaded = ctx.Bridge.Dump(Selected + ".assigneddice").Select(d => d.Value.Exists).ToList();
        if (card.Ready && loaded.Count > 0 && loaded.All(f => f)) parts.Add(Strings.T("card.loaded"));

        // Reunion's Thief: R keeps the borrowed card for good, once per battle.
        if (holder == "thiefreunion" && ctx.Bridge.Eval("{Reunion}.thiefcard_created").AsBool()
            && ctx.Bridge.Eval("{Reunion}.thiefcard_selected").AsString().Length == 0) parts.Add(Strings.T("card.enemy_loan_steal"));

        var locked = CardText.LockedText(ctx, Selected);
        if (locked.Length > 0) parts.Add(locked);
        var rust = CardText.RustText(ctx, Selected);
        if (rust.Length > 0) parts.Add(rust);
        if (card.Weakened) parts.Add(Strings.T("card.weakened"));
        if (!card.Available || !card.Ready) parts.Add(Strings.T("card.unavailable"));

        return parts;
    }

    /// <summary>
    /// The HUD's fighter name and "3 dice" are drawn at the bottom left, inside the rectangle
    /// of a card in a low slot (seen: the Witch's third spell slot read "Infliction, Do 3
    /// damage, Witch, 3 dice"). They are not part of any card.
    /// </summary>
    private static HashSet<string> HudKeys(ScreenContext ctx)
        => ctx.Bridge.Batch("{Game}.player.name", "{Game}.monster.name").Where(n => n.Exists)
              .Select(n => StageCleaner.Key(ctx.Translate(n.AsString()))).ToHashSet();

    /// <summary>The HUD: a fighter's name, "3 dice", and "TURN 1" at the top left, inside the rectangle of a card in the first column (seen on the Robot's Ruby Weapon).</summary>
    private static bool IsHud(HashSet<string> names, Paragraph p) => names.Contains(p.Key) || StageCleaner.IsDiceCount(p.Text) || StageCleaner.IsTurnLabel(p.Text);

    /// <summary>
    /// Where the card draws its dice slots. The words printed inside one ("max 3", "even", a
    /// countdown) repeat what the slot description already says.
    /// </summary>
    private static List<Rect> SlotBoxes(ScreenContext ctx, string Selected, Card card)
    {
        const int SlotSize = 264;   // a card is 792 wide: three slot widths
        var rows = ctx.Bridge.Pluck(Selected + ".slotpositions", "x", "y");
        if (rows == null) return new List<Rect>();
        return rows.Where(r => r[0].Exists)
                   .Select(r => new Rect(card.X + r[0].AsDouble(), card.Y + r[1].AsDouble(), SlotSize - 20, SlotSize)).ToList();
    }

    // ------------------------------------------------------------------ Reunion skill panels

    private string _reunionStolen = "";

    /// <summary>
    /// Reunion's Thief: Y on his panel keeps the enemy card shown there ("Steal - keep this
    /// card", once per battle). The game only hides the button; Reunion.thiefcard_selected
    /// then names the card.
    /// </summary>
    private void AnnounceReunionSteal(ScreenContext ctx)
    {
        var selected = ctx.Bridge.Eval("{Reunion}.thiefcard_selected");
        var name = selected.Exists ? selected.AsString() : "";
        if (name == _reunionStolen) return;
        _reunionStolen = name;
        if (name.Length > 0) ctx.SayEvent(Strings.T("reunion.stolen", ctx.Translate(name)));
    }

    /// <summary>
    /// In the Reunion episodes the Warrior, Thief and Witch carry a skill panel (skillcard
    /// "warriorreunion", "thiefreunion", "witchreunion") fired with Y. The Thief's is also a card the
    /// cursor lands on (see CursorSkips). What it does is
    /// fired with Y. What it does is only drawn on it, so it is read from inside its rectangle.
    /// </summary>
    private static string DescribeSkillPanel(ScreenContext ctx)
    {
        var rows = ctx.Bridge.Pluck("{Game}.player.equipment", "skillcard", "x", "y", "width", "height") ?? new();
        var panel = rows.FirstOrDefault(r => r[0].AsString().EndsWith("reunion", StringComparison.Ordinal));
        if (panel == null) return "";
        var rect = new Rect(panel[1].AsDouble(), panel[2].AsDouble(), panel[3].AsDouble(), panel[4].AsDouble());
        var text = string.Join(", ", ctx.Stage.Current.Where(rect.Contains).Select(p => p.Text));
        if (panel[0].AsString() == "thiefreunion")
            return text.Length == 0 ? "" : Strings.T(ctx.Bridge.Eval("{Reunion}.thiefcard_created").AsBool() ? "reunion.thief_panel" : "reunion.thief_panel_used", text);
        return text.Length == 0 ? "" : Strings.T("skill.panel", text);
    }

    // ------------------------------------------------------------------ the Jester

    /// <summary>
    /// The deck panel: "Next" lists the cards about to be drawn (the end of
    /// elements.Deck.drawpile comes first, observed) and the count left; Y discards every
    /// group of identical cards in the hand and draws replacements.
    /// </summary>
    private static string DescribeDeck(ScreenContext ctx, List<string> hand)
    {
        var pile = (ctx.Bridge.Pluck("{elements.Deck}.drawpile", "equipment.name") ?? new()).Where(r => r[0].Exists).Select(r => r[0].AsString()).ToList();
        var next = pile.AsEnumerable().Reverse().Take(3).Select(ctx.Translate).ToList();
        var pair = hand.GroupBy(n => n).FirstOrDefault(g => g.Count() > 1)?.Key;
        return TextCleanup.JoinSentences(
            next.Count > 0 ? Strings.T("jester.next", string.Join(", ", next), pile.Count) : Strings.T("jester.empty"),
            pair != null ? Strings.T("jester.pair", ctx.Translate(pair)) : null);
    }
}
