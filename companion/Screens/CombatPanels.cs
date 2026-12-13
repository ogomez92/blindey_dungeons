using DiceyA11y.Bridge;
using DiceyA11y.Core;
using DiceyA11y.Input;

namespace DiceyA11y.Screens;

/// <summary>
/// What opens over the cards and takes the keys for itself: the limit break and flee prompts,
/// the enemy's cards shown with the right stick, and the Witch's spellbook and spell slots.
/// </summary>
public sealed partial class CombatHandler
{
    // ------------------------------------------------------------------ prompts

    /// <summary>
    /// Two small panels open over the cards and take A / B for themselves: the limit break
    /// (right shoulder, once the bar is full - displayobjects.LimitBreakPrompt.showing) and
    /// fleeing (states.Combat.flee_showprompt). Their text sits inside a card's rectangle, so
    /// the automatic reading would drop it; they are announced from game state instead.
    /// </summary>
    private bool AnnouncePrompts(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch(LimitPrompt, Combat + ".flee_showprompt");
        var limit = v[0].AsBool();
        var flee = v[1].AsBool();

        // A flee attempt stops twice on a message ("X tries to flee!", "X fled...") until A is pressed.
        var fleeing = ctx.Bridge.Eval(Combat + ".attempttoflee").AsBool();
        if (fleeing && !_fleeing) ctx.SayEvent(Strings.T("flee.trying"));
        _fleeing = fleeing;

        if (limit && !_limitPrompt) ctx.Say(DescribeLimitPrompt(ctx), interrupt: true);
        if (flee && !_fleePrompt) ctx.Say(Strings.T("flee.prompt"), interrupt: true);
        if ((!limit && _limitPrompt) || (!flee && _fleePrompt))
        {
            // Cancelled: say where the player is again (on the card row the poll does, from the cursor).
            _focusKey = "";
            if (_row != Row.Cards && _navKey == NavKey.Back && DateTime.UtcNow - _navKeyAt < TimeSpan.FromSeconds(1.5))
                SpeakRow(ctx, Acting(ctx), withTitle: false);
        }

        _limitPrompt = limit;
        _fleePrompt = flee;
        return limit || flee;
    }

    /// <summary>The flee panel's own two lines; the announcement above already covers them.</summary>
    private bool InFleePanel(ScreenContext ctx, Paragraph p)
    {
        if (!_fleePrompt && !ctx.Bridge.Eval(Combat + ".flee_showprompt").AsBool()) return false;
        var v = ctx.Bridge.Batch(Combat + ".flee_backing.x", Combat + ".flee_backing.y", Combat + ".flee_backing.width", Combat + ".flee_backing.height");
        return v[0].Exists && new Rect(v[0].AsDouble(), v[1].AsDouble(), v[2].AsDouble(), v[3].AsDouble()).Contains(p);
    }

    /// <summary>
    /// The limit break panel's own lines (title, rule, ACTIVATE); the announcement covers them.
    /// Over a card they were muted with it, but over an empty place (the Reunion Jester's played
    /// card had gone) "cards" and "ACTIVATE" were read on their own.
    /// </summary>
    private bool InLimitPanel(ScreenContext ctx, Paragraph p)
    {
        if (!_limitPrompt && !ctx.Bridge.Eval(LimitPrompt).AsBool()) return false;
        const string b = "{displayobjects.LimitBreakPrompt}.backing";
        var v = ctx.Bridge.Batch(b + ".x", b + ".y", b + ".width", b + ".height");
        return v[0].Exists && new Rect(v[0].AsDouble(), v[1].AsDouble(), v[2].AsDouble(), v[3].AsDouble()).Contains(p);
    }

    /// <summary>The prompt also opens while the bar is still filling; then it only informs ("ready in 8 HP").</summary>
    private static string DescribeLimitPrompt(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch("{Game}.player.limitvalue", "{Game}.player.limitmax");
        var missing = v[1].AsInt() - v[0].AsInt();
        return missing > 0
            ? Strings.T("limit.prompt_charging", DescribeLimitBreak(ctx), missing)
            : Strings.T("limit.prompt", DescribeLimitBreak(ctx));
    }

    public static string DescribeLimitBreak(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch("{Game}.player.limitbreak.name", "{Game}.player.limitbreak.description");
        if (!v[0].Exists) return "";
        return TextCleanup.Join(ctx.Translate(v[0].AsString()), ctx.Translate(v[1].AsString()));
    }

    // ------------------------------------------------------------------ the enemy's cards (right stick)

    /// <summary>
    /// The Y button swaps the view to the enemy's cards (states.Combat.previewingequipment).
    /// Card faces are normally left to the cursor, but here there is no cursor: reading them
    /// is the whole point of the view.
    /// </summary>
    private void AnnounceEnemyPreview(ScreenContext ctx)
    {
        var previewing = ctx.Bridge.Eval(Combat + ".previewingequipment").AsBool();
        if (!previewing) { if (_previewing) _focusKey = ""; _previewing = false; _previewSpoken = false; return; }
        if (!_previewing) { _previewing = true; _previewSince = DateTime.UtcNow; }
        if (_previewSpoken) return;

        // The enemy's cards slide in over the player's. Until the first one's own name is
        // inside its rectangle, the text found there still belongs to the player's cards.
        var rows = ctx.Bridge.Pluck("{Game}.monster.equipment", "name", "x", "y", "width", "height");
        if (rows == null) return;
        var timedOut = DateTime.UtcNow - _previewSince > TimeSpan.FromSeconds(2);
        if (rows.Count > 0 && !timedOut)
        {
            var first = rows[0];
            var rect = new Rect(first[1].AsDouble(), first[2].AsDouble(), first[3].AsDouble(), first[4].AsDouble());
            var name = StageCleaner.Key(ctx.Translate(first[0].AsString()));
            if (!ctx.Stage.Current.Any(p => rect.Contains(p) && p.Key.StartsWith(name, StringComparison.Ordinal))) return;
        }

        _previewSpoken = true;
        var cards = Enumerable.Range(0, rows.Count).Select(i => DescribeCard(ctx, $"{{Game}}.monster.equipment[{i}]", brief: false))
                              .Where(t => t.Length > 0).ToList();
        ctx.Say(cards.Count == 0 ? Strings.T("cards.enemy_none") : Strings.T("cards.enemy", string.Join(". ", cards)), interrupt: true);
    }

    // ------------------------------------------------------------------ the Witch

    // The Witch's panel (skillcard "witch") takes any dice. A dice whose number is a written
    // page of elements.Spellbook.spells summons that spell as a card; any other number is
    // simply thrown at the enemy for 1 damage. The panel lists the pages as pictures of dice.

    /// <summary>
    /// A page as drawn (Spell.draw): a double spell (requirements of length 2) shows two tiny
    /// dice of its number and the first one fades once a dice is placed; a page made
    /// unavailable this turn (Spellbook.spells_availablethisturn, after a "Burn?" dice) is
    /// greyed out as "Unavailable" and takes no dice. A blind dice placed on a page is
    /// drawn as if the page were still empty, so it is not counted either.
    /// </summary>
    private sealed record SpellPage(string Name, bool Double, bool FirstPlaced, bool Available);

    private static List<SpellPage> SpellPageStates(ScreenContext ctx)
    {
        const string Book = "{elements.Spellbook}";
        var count = ctx.Bridge.Eval(Book + ".spells.length").AsInt();
        if (count <= 0) return new();
        var reads = new List<string>();
        for (var i = 0; i < count; i++)
            reads.AddRange(new[] { $"{Book}.spells[{i}].name", $"{Book}.spells[{i}].requirements.length", $"{Book}.spells[{i}].requirementsmatched[0]",
                                   $"{Book}.spells[{i}].requirementsmatched_usedblinddice[0]", $"{Book}.spells_availablethisturn[{i}]" });
        var v = ctx.Bridge.Batch(reads);
        return Enumerable.Range(0, count).Select(i => new SpellPage(v[i * 5].AsString(), v[i * 5 + 1].AsInt() == 2,
                                                                     v[i * 5 + 2].AsBool() && !v[i * 5 + 3].AsBool(), v[i * 5 + 4].AsBool(true))).ToList();
    }

    private static string DescribeSpellbook(ScreenContext ctx)
    {
        var pages = SpellPageStates(ctx).Select((p, i) => p.Name.Length == 0 ? null
            : Strings.T("spellbook.page", i + 1, TextCleanup.Join(ctx.Translate(p.Name),
                  !p.Available ? Strings.T("witch.page_unavailable_short")
                  : p.Double ? (p.FirstPlaced ? Strings.T("witch.double_half", i + 1) : Strings.T("witch.double", i + 1)) : null)))
            .Where(p => p != null);
        return Strings.T("witch.book", string.Join(", ", pages));
    }

    /// <summary>
    /// Whether the Witch can throw a dice (SpellbookPublic.canthrowdice): a strip of its own under
    /// the book, "THROW DICE (Y): Do 1 damage", fired with Y (Game.throwdice). The book itself
    /// takes only the numbers of its written pages: a 5 on it was refused with "Dice doesn't fit!",
    /// and a dice held over the strip and dropped did nothing. Y threw the lowest dice twice out of
    /// two (3 of 3, 6, 4, then 4): HYPOTHESIS that it always takes the lowest.
    /// </summary>
    private static bool CanThrowDice(ScreenContext ctx) => ctx.Bridge.Eval("{elements.SpellbookPublic}.canthrowdice").AsBool(true);

    private static string SpellForDice(ScreenContext ctx, int value)
    {
        var pages = SpellPageStates(ctx);
        var page = value >= 1 && value <= pages.Count ? pages[value - 1] : null;
        if (page == null || page.Name.Length == 0) return Strings.T("witch.throw");
        var name = ctx.Translate(page.Name);
        if (!page.Available) return Strings.T("witch.page_unavailable", value, name);
        var summons = Strings.T("witch.summons", name, CardText.DescriptionByName(ctx, page.Name));
        if (!page.Double) return summons;
        return page.FirstPlaced ? Strings.T("witch.double_completes", summons) : Strings.T("witch.double_first", value, name);
    }

    private int _spellSlot = -2;

    /// <summary>
    /// After a dice summons a spell the Witch chooses which of her four spell slots it goes
    /// in (states.Combat.selectspellslotmode, cursor gamepad_selectedslot, contents
    /// elements.Spellbook.equipmentslots). A taken slot is replaced. B cancels.
    /// </summary>
    private bool AnnounceSpellSlot(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch(Combat + ".selectspellslotmode", Combat + ".gamepad_selectedslot");
        if (!v[0].AsBool()) { if (_spellSlot != -2) _focusKey = ""; _spellSlot = -2; return false; }
        var slot = v[1].AsInt();
        if (slot == _spellSlot) return true;
        var first = _spellSlot == -2;
        _spellSlot = slot;
        var text = DescribeSpellSlot(ctx, slot);
        ctx.Say(first ? Strings.T("witch.choose_slot", text) : text, interrupt: true);
        return true;
    }

    private static string DescribeSpellSlot(ScreenContext ctx, int slot)
    {
        var slots = ctx.Bridge.Pluck("{elements.Spellbook}.equipmentslots", "name") ?? new();
        var name = slot >= 0 && slot < slots.Count && slots[slot][0].Exists ? slots[slot][0].AsString() : "";
        // An upgraded slot says "upgraded" on it and upgrades the spell summoned into it (Spellbook.drawslot, summon).
        var upgraded = ctx.Bridge.Eval("{elements.Spellbook}.upgradedslots[" + Math.Max(slot, 0) + "]").AsBool();
        var contents = name.Length > 0 ? Strings.T("witch.slot_taken", ctx.Translate(name)) : Strings.T("spellbook.empty");
        return Strings.T("witch.slot", slot + 1, Math.Max(slots.Count, 1), upgraded ? TextCleanup.Join(Strings.T("witch.slot_upgraded"), contents) : contents);
    }
}
