using System.Globalization;
using DiceyA11y.Bridge;
using DiceyA11y.Core;
using DiceyA11y.Input;

namespace DiceyA11y.Screens;

/// <summary>
/// The battle board. A sighted player sees their dice and their cards at the same time and
/// starts a move from either side: a dice dragged onto a card, or (on a gamepad) the card first
/// and then the dice. Players asked for the same freedom (play-test, 2026-12): "I know my cards,
/// but my dice change every turn". The mod lays the board out as rows that Up and Down (and Tab,
/// which wraps) move between, and Left and Right move along:
///
///   enemy          name, health, dice, what it is strong or weak against, then its statuses
///   enemy cards    what it can do, from the card objects (never the stage: off the preview
///                  they are parked over the player's cards)
///   your cards     the game's own card cursor, written directly, with the game's click
///   your dice      the dice still free, in the order the game lays them out
///   you            your health, dice, limit break, level and gold, then your statuses
///   actions        limit break, skill panel, the Jester's discard, end turn, flee: Enter does each
///
/// Enter on a card or a dice holds it and moves to the other row; Enter on the other plays the
/// pair; Escape puts it back. While a pair is in view the dice is carried over the card, where a
/// mouse would hold it: the game then draws the card's own preview ("Do 6 damage", in the
/// player's language, with every modifier) and Combat.dropdiceonequipment, the function a mouse
/// drop ends in, plays it with every rule the game applies to a drop (verified: Sword, the
/// Thief's stolen card). That function does nothing unless the dice is over the card, and
/// nothing for a dice the card refuses (the dice then stays where it was put, so the mod takes
/// it home). The game's own dice mode (A on a card) is never entered, so the arrows stay the
/// mod's while something is held and every row can still be looked at.
///
/// Speed: the poll reads the whole board (every card, every dice, which dice fits which card) on
/// each pass while the player may act; those reads are sent ahead together (BridgeClient.OpenScope),
/// so a key speaks from a snapshot at most one poll old and then writes, all writes in one frame
/// (BridgeClient.RequestAll). A key's own state change (a hold, a drop) makes the snapshot stale.
///
/// Writes the mod must never make: gamepad_hoverdice and gamepad_selecteddice. Written by hand
/// they made the game copy one dice's face onto another (a 6 became a second 5, 2026-12-13).
/// </summary>
public sealed partial class CombatHandler
{
    private enum Row { Enemy, EnemyCards, Cards, Dice, You, Actions }
    private const int RowCount = 6;
    private const double DieHalf = 121;   // a dice is 242 wide (Dice.update's default size)

    private Row _row = Row.Cards;
    /// <summary>The last of the two playing rows used: where a new turn starts.</summary>
    private Row _playRow = Row.Cards;
    private readonly int[] _rowAt = new int[RowCount];

    /// <summary>A card or a dice picked with Enter, waiting for the other half of the move.</summary>
    private sealed record Hold(bool IsDie, int Die, int Card, Row Origin);
    private Hold? _hold;

    /// <summary>The dice the mod carried over a card, where it left it, and over what.</summary>
    private sealed record Raised(int Die, double X, double Y, string Over);
    private Raised? _raised;

    /// <summary>True while the player's dice are thrown and it is their move: the board then acts on the game.</summary>
    private bool _acting;

    private sealed record GroupItem(string Text, List<string> Lines);
    private sealed record DieItem(int Index, int Value, bool Blind, bool Locked, bool Frozen, bool Burning, bool AltBurn, bool Priority, double HomeX, double HomeY);

    /// <summary>A card of the row, with what holding and dropping on it needs.</summary>
    private sealed record BoardCard(ListCard Card, string Target, string Name, GroupItem Item, int Open, bool Witch, string Slots,
                                    double SpotX, double SpotY, int CountdownLeft, bool Shocked);
    /// <summary>A dice of the row, and for each card of the row whether that card takes it.</summary>
    private sealed record BoardDie(DieItem Die, string Text, List<string> Lines, bool[] Fits);
    private sealed record Board(List<BoardCard> Cards, int CardAt, List<BoardDie> Dice, int BurnCost, long Generation, DateTime At);

    private Board? _board;
    /// <summary>Bumped by every change the board itself makes; a snapshot from before it is stale.</summary>
    private long _boardGeneration;

    /// <summary>The other rows' items as the last poll read them, for the same reason: the first key on a row speaks at once.</summary>
    private readonly List<GroupItem>?[] _rowItems = new List<GroupItem>?[RowCount];
    private DateTime _rowItemsAt;
    private long _rowItemsGeneration;

    private void ResetBoard()
    {
        _row = _playRow = Row.Cards;
        Array.Clear(_rowAt);
        _hold = null;
        _raised = null;
        _acting = false;
        _board = null;
        _expect = null;
        Array.Clear(_rowItems);
    }

    private static string RowTitle(Row row) => Strings.T(row switch
    {
        Row.Enemy => "row.enemy",
        Row.EnemyCards => "group.enemy_cards",
        Row.Cards => "row.cards",
        Row.Dice => Coins.On ? "row.coins" : "row.dice",
        Row.You => "row.you",
        _ => "group.actions",
    });

    // ------------------------------------------------------------------ the snapshot

    /// <summary>Every read the board's keys need, and no write.</summary>
    private Board ReadBoard(ScreenContext ctx)
    {
        var generation = _boardGeneration;
        var (cards, at) = ListCards(ctx);
        var burnCost = BurnCost(ctx);
        var offsets = ctx.Bridge.Batch("{Game}.dicexoffset", "{Game}.diceyoffset", "{Game}.player.roll_jackpot");
        var jackpot = offsets[2].AsInt() > 0;
        var boardCards = new List<BoardCard>();
        foreach (var c in cards)
        {
            var expr = "{Game}.player.equipment[" + c.Index + "]";
            var target = TargetExpr(c, jackpot);
            var parts = CardParts(ctx, expr);
            var item = new GroupItem(string.Join(", ", parts), parts.Concat(CardText.Keywords(ctx, target)).ToList());
            var open = OpenSlots(ctx, target);
            var (sx, sy) = Spot(ctx, target, offsets[0].AsDouble(18), offsets[1].AsDouble(18));
            var cv = ctx.Bridge.Batch(target + ".skillcard", target + ".countdown", target + ".remainingcountdown", target + ".reducecountdownby",
                                      target + ".shockedsetting");
            // What a countdown card still needs (the number ticks down a step at a time after a dice lands).
            var left = cv[1].AsInt() > 0 ? Math.Max(0, cv[2].AsInt() - cv[3].AsInt()) : 0;
            // The book's one WITCH slot would read "takes witch": its pages say what it takes.
            var witch = cv[0].AsString() == "witch";
            boardCards.Add(new BoardCard(c, target, CardText.Name(ctx, target), item, open, witch,
                                         witch ? "" : CardText.Slots(ctx, target, withFilled: false), sx, sy, left, cv[4].AsInt() > 0));
        }
        var dice = new List<BoardDie>();
        foreach (var d in ListDice(ctx))
        {
            var fits = boardCards.Select(c => c.Open > 0 && Fits(ctx, d, c.Target)).ToArray();
            var text = DescribeDie(d, burnCost);
            var lines = new List<string> { text };
            if (!d.Blind && !d.Locked)
            {
                var yes = boardCards.Where((c, i) => c.Open > 0 && fits[i]).Select(c => c.Name).ToList();
                var no = boardCards.Where((c, i) => c.Open > 0 && !fits[i]).Select(c => c.Name).ToList();
                if (yes.Count > 0) lines.Add(Strings.T("dice.fits", string.Join(", ", yes)));
                if (no.Count > 0) lines.Add(Strings.T("dice.fits_not", string.Join(", ", no)));
            }
            dice.Add(new BoardDie(d, text, lines, fits));
        }
        return new Board(boardCards, at, dice, burnCost, generation, DateTime.UtcNow);
    }

    /// <summary>The poll's snapshot when it is fresh and nothing has changed since; otherwise a new one.</summary>
    private Board CurrentBoard(ScreenContext ctx)
    {
        if (_board is { } b && b.Generation == _boardGeneration && DateTime.UtcNow - b.At < TimeSpan.FromMilliseconds(400)) return b;
        // The poll's reads, sent ahead together: a fresh snapshot then costs a frame or two, not one per read.
        ctx.Bridge.WarmFrom("poll:" + ctx.State.Scene);
        return _board = ReadBoard(ctx);
    }

    /// <summary>Where a dice is held over the card: its first open slot, as the game draws a dice on it; else the middle.</summary>
    private static (double X, double Y) Spot(ScreenContext ctx, string target, double offsetX, double offsetY)
    {
        var v = ctx.Bridge.Batch(target + ".x", target + ".y", target + ".width", target + ".height");
        double cx = v[0].AsDouble(), cy = v[1].AsDouble(), w = v[2].AsDouble(), h = v[3].AsDouble();
        var filled = ctx.Bridge.Dump(target + ".assigneddice").Select(d => d.Value.Exists).ToList();
        var spots = ctx.Bridge.Pluck(target + ".slotpositions", "x", "y") ?? new();
        for (var i = 0; i < spots.Count; i++)
        {
            if (!spots[i][0].Exists || (i < filled.Count && filled[i])) continue;
            var sx = cx + spots[i][0].AsDouble() + offsetX;
            var sy = cy + spots[i][1].AsDouble() + offsetY;
            // Dice.istargetting: the dice's centre inside the card. A slot drawn elsewhere would not light it.
            if (sx + DieHalf > cx && sx + DieHalf < cx + w && sy + DieHalf > cy && sy + DieHalf < cy + h) return (sx, sy);
            break;
        }
        return (cx + w / 2 - DieHalf, cy + h / 2 - DieHalf);
    }

    // ------------------------------------------------------------------ turn edges

    /// <summary>Whether the player may act now; at the start of a turn the playing row last used comes back, at its end what was held is put back.</summary>
    private void TrackActing(ScreenContext ctx, bool acting)
    {
        if (acting == _acting) return;
        _acting = acting;
        LowerDie(ctx);
        _hold = null;
        _board = null;
        if (acting)
        {
            _rowAt[(int)Row.Dice] = 0;
            if (_row is not (Row.Cards or Row.Dice)) _row = _playRow;
        }
    }

    /// <summary>The player's dice are on the table and it is their move.</summary>
    private bool Acting(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch(Combat + ".state", Combat + ".turn");
        var acting = v[1].AsString() == "player" && v[0].AsString().EndsWith("allocatedice", StringComparison.Ordinal) && !_narrator.Ended;
        TrackActing(ctx, acting);
        return acting;
    }

    /// <summary>The poll's part: keep the snapshot warm, and catch a card the game would not give the cursor to.</summary>
    private void PollBoard(ScreenContext ctx, bool open)
    {
        var acting = Acting(ctx);
        if (!open) { _board = null; Array.Clear(_rowItems); return; }
        foreach (var row in new[] { Row.Enemy, Row.EnemyCards, Row.You, Row.Actions })
            _rowItems[(int)row] = RowItems(ctx, row, acting);
        _rowItemsAt = DateTime.UtcNow;
        _rowItemsGeneration = _boardGeneration;
        if (!acting) { _board = null; return; }
        _board = ReadBoard(ctx);
        if (_expect is { } e && DateTime.UtcNow - e.At > TimeSpan.FromMilliseconds(120))
        {
            _expect = null;
            // Refused: the game put the cursor back where it was. Anywhere else, the game moved it
            // itself (a new turn puts it on the first card) and the card was not refused.
            var now = _board.CardAt < 0 ? -1 : _board.Cards[_board.CardAt].Card.Index;
            if (now != e.Index && now == e.From)
            {
                _refused.Add(e.Index);
                ctx.Log($"Card list: the game kept the cursor off {e.Name}; left out of the list this turn.");
                _board = ReadBoard(ctx);
                if (_row == Row.Cards) SpeakCard(ctx, _board);
            }
        }
    }

    /// <summary>A card the cursor was just written to, checked by the next poll (the game puts a refused card's cursor back within a frame).</summary>
    private sealed record Expect(int Index, int From, string Name, DateTime At);
    private Expect? _expect;

    // ------------------------------------------------------------------ keys

    /// <summary>
    /// The board's keys. False leaves the key to the game: a prompt, the pause menu, the Witch's
    /// slot choice, a tutorial box, a panel's own buttons.
    /// </summary>
    private bool OnBoardKey(ScreenContext ctx, NavKey key)
    {
        if (key is not (NavKey.Up or NavKey.Down or NavKey.Left or NavKey.Right or NavKey.GroupNext or NavKey.GroupPrevious
                        or NavKey.ItemNext or NavKey.ItemPrevious or NavKey.Confirm or NavKey.Back
                        or NavKey.X or NavKey.Y or NavKey.LeftShoulder or NavKey.RightShoulder or NavKey.Select or NavKey.Start)) return false;
        if (!BoardOpen(ctx)) return false;
        // A tutorial or speech box takes Enter (to go on) and Escape; the arrows still browse the
        // board. The tutorial waits for its own steps, so nothing is held or played under it.
        if (key is NavKey.Confirm or NavKey.Back && _hold == null && TextboxOpen(ctx)) return false;
        var acting = Acting(ctx);
        switch (key)
        {
            case NavKey.Up: MoveRow(ctx, -1, wrap: false, acting); return true;
            case NavKey.Down: MoveRow(ctx, +1, wrap: false, acting); return true;
            case NavKey.GroupPrevious: MoveRow(ctx, -1, wrap: true, acting); return true;
            case NavKey.GroupNext: MoveRow(ctx, +1, wrap: true, acting); return true;
            case NavKey.Left or NavKey.ItemPrevious: MoveInRow(ctx, -1, acting); return true;
            case NavKey.Right or NavKey.ItemNext: MoveInRow(ctx, +1, acting); return true;
            case NavKey.Confirm: return acting && Activate(ctx);
            case NavKey.Back:
                if (_hold == null) return false;
                CancelHold(ctx);
                return true;
            default:
                // End turn, a skill, the limit break, fleeing, the pause menu: whatever was held is put back first.
                if (_hold != null || _raised != null) { LowerDie(ctx); _hold = null; _boardGeneration++; }
                return false;
        }
    }

    /// <summary>
    /// The finale (Backstage, Rules.monstermode): the switch card (skillcard "switchfighter") opens
    /// a chooser in place of the cards, one card per party member (elements.Monstermode.cardlist)
    /// with a Select button and its health, while Monstermode.mode is "selection" (else "monster").
    /// The game keeps the keys there (BoardOpen).
    /// With one member ("LAST FIGHTER") or the turn's switch spent (switchesthisturn against
    /// maxswitches, 1) the game's cursor will not go to the switch card.
    /// </summary>
    private static bool ChoosingFighter(ScreenContext ctx)
        => ctx.Bridge.Batch("{Rules}.monstermode", "{elements.Monstermode}.mode") is var v && v[0].AsBool() && v[1].AsString() == "selection";

    private static bool CanSwitchFighter(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch("{elements.Monstermode}.cardlist.length", "{elements.Monstermode}.switchesthisturn", "{elements.Monstermode}.maxswitches");
        return v[0].AsInt() > 1 && v[1].AsInt() < v[2].AsInt(1);
    }

    /// <summary>Whether the arrows browse the board now (on anyone's turn); false while the game needs them.</summary>
    private bool BoardOpen(ScreenContext ctx)
    {
        if (_paused || _limitPrompt || _fleePrompt || _previewing || _spellSlot != -2 || _narrator.Ended) return false;
        // The finale's fighter chooser scrolls its own cursor (a written one is put back within a
        // second): its arrows and A are the game's, and the focused fighter is read as focus.
        if (ChoosingFighter(ctx)) return false;
        var v = ctx.Bridge.Batch(Combat + ".gamepad_dicemode", Combat + ".gamepad_buttonmode", Selected + ".skillcard",
                                 "{ButtonGamepadNavigation}.activebutton.label", Combat + ".turn");
        if (v[0].AsBool() || v[1].AsBool()) return false;
        // A panel under the cursor focuses its button before A is pressed (seen: the Robot's
        // Calculate): one button is the panel's face and the board goes on. Several buttons
        // (jackpot prizes, the six request dice) or a button over a plain card (a choice laid
        // over the battle) are the game's. Only on the player's turn: the cursor means nothing
        // on the enemy's.
        if (v[4].AsString() == "player" && v[3].Kind == GameValueKind.String
            && (v[2].AsString().Length == 0 || v[3].AsString() == "dicebutton" || ctx.State.Buttons.Select(b => b.RawLabel).Distinct().Count() > 1)) return false;
        return true;
    }

    private void MoveRow(ScreenContext ctx, int step, bool wrap, bool acting)
    {
        var to = (int)_row + step;
        if (wrap) to = (to + RowCount) % RowCount;
        if (to >= 0 && to < RowCount)
        {
            _row = (Row)to;
            if (_row is Row.Cards or Row.Dice) _playRow = _row;
        }
        // At the top or bottom the row is said again: an edge is never silent.
        SpeakRow(ctx, acting, withTitle: true);
    }

    private void MoveInRow(ScreenContext ctx, int step, bool acting)
    {
        if (acting && _row == Row.Cards) { MoveCard(ctx, step); return; }
        if (acting && _row == Row.Dice) { MoveDie(ctx, step); return; }
        var items = CurrentRowItems(ctx, _row, acting);
        if (items.Count > 0) _rowAt[(int)_row] = Math.Clamp(_rowAt[(int)_row] + step, 0, items.Count - 1);
        SpeakRow(ctx, acting, withTitle: false, items);
    }

    /// <summary>The current item of the current row, spoken and put in the review list. The ends do not wrap: the last item is said again with its place.</summary>
    private void SpeakRow(ScreenContext ctx, bool acting, bool withTitle, List<GroupItem>? items = null)
    {
        var title = withTitle ? RowTitle(_row) : null;
        if (acting && _row == Row.Cards) { SpeakCard(ctx, CurrentBoard(ctx), title); return; }
        if (acting && _row == Row.Dice) { SpeakDie(ctx, CurrentBoard(ctx), title); return; }
        items ??= CurrentRowItems(ctx, _row, acting);
        if (items.Count == 0) { SayNone(ctx); return; }
        var at = _rowAt[(int)_row] = Math.Clamp(_rowAt[(int)_row], 0, items.Count - 1);
        var text = WithPosition(items[at].Text, at, items.Count);
        ctx.Say(title == null ? text : title + ": " + text, interrupt: true);
        ctx.FocusItem(items[at].Lines);
    }

    private void SayNone(ScreenContext ctx)
    {
        // A line of its own for each row that can be empty: "{0}: none" cannot agree with the row's
        // noun ("Vos pièces : aucun", "Tus cartas: ninguno").
        var none = _row switch
        {
            Row.Dice => Strings.T(Coins.On ? "coins.none" : "dice.none"),
            Row.Cards => Strings.T("cards.none"),
            Row.EnemyCards => Strings.T("cards.enemy_none"),
            _ => Strings.T("group.none", RowTitle(_row)),
        };
        ctx.Say(none, interrupt: true);
        ctx.FocusItem(new[] { none });
    }

    private static string WithPosition(string text, int at, int count)
        => count > 1 ? TextCleanup.Join(text.TrimEnd('.', ' '), Strings.T("of", at + 1, count)) : text;

    private static string Prefixed(string? prefix, string text)
        => prefix == null ? text : prefix.EndsWith(':') ? prefix + " " + text : TextCleanup.JoinSentences(prefix, text);

    // ------------------------------------------------------------------ the rows' items

    /// <summary>A row's items: the poll's when they are fresh and nothing has changed since.</summary>
    private List<GroupItem> CurrentRowItems(ScreenContext ctx, Row row, bool acting)
        => _rowItems[(int)row] is { } cached && _rowItemsGeneration == _boardGeneration && DateTime.UtcNow - _rowItemsAt < TimeSpan.FromMilliseconds(400)
            ? cached : RowItems(ctx, row, acting);

    private List<GroupItem> RowItems(ScreenContext ctx, Row row, bool acting) => row switch
    {
        Row.Enemy => FighterItems(ctx, player: false),
        Row.EnemyCards => EnemyCardItems(ctx),
        // Not your move: your cards are off screen, the narrator's last reading of them is what there is
        // (the finale's switch card left out while it cannot be used, as on your turn: ListCards).
        Row.Cards => _narrator.PlayerCards.Where(c => c.Skill != "switchfighter" || CanSwitchFighter(ctx))
                                          .Select(c => new GroupItem(c.Text, new List<string> { c.Text, c.Detail })).ToList(),
        Row.Dice => ListDice(ctx).Select(d => new GroupItem(DescribeDie(d, BurnCost(ctx)), new List<string> { DescribeDie(d, BurnCost(ctx)) })).ToList(),
        Row.You => FighterItems(ctx, player: true),
        _ => ActionItems(ctx),
    };

    private List<GroupItem> FighterItems(ScreenContext ctx, bool player)
    {
        var items = new List<GroupItem>();
        var lines = _narrator.FighterLines(player);
        if (lines != null)
        {
            // The enemy's innate abilities, drawn under its name at the start ("INNATE: Slime is
            // strong against poison"): elements.Innate.description gives the English line, which
            // the game translates.
            if (!player)
            {
                var name = ctx.Translate(ctx.Bridge.Eval("{Game}.monster.name").AsString());
                foreach (var innate in ctx.Bridge.Dump("{Game}.monster.innate").Select(e => e.Value.AsString()).Where(k => k.Length > 0))
                {
                    var english = ctx.Bridge.Eval("{elements.Innate}.description(" + GameValue.Quote(innate) + ")");
                    if (english.Exists && english.AsString().Length > 0) lines.Add(name + " " + ctx.Translate(english.AsString()));
                }
            }
            // The finale's party, drawn on the switch card ("LAST FIGHTER") and at the turn's start
            // ("2 FIGHTERS REMAINING"); the card itself is out of the list while it cannot be used.
            if (player && ctx.Bridge.Eval("{Rules}.monstermode").AsBool())
            {
                var f = ctx.Bridge.Batch("{elements.Monstermode}.cardlist.length", "{elements.Monstermode}.switchesthisturn", "{elements.Monstermode}.maxswitches");
                var party = f[0].AsInt() <= 1 ? Strings.T("finale.last") : Strings.T("finale.fighters", f[0].AsInt());
                if (f[0].AsInt() > 1 && f[1].AsInt() >= f[2].AsInt(1)) party = TextCleanup.Join(party, Strings.T("finale.switched"));
                lines[0] = TextCleanup.Join(lines[0], party);
            }
            items.Add(new GroupItem(lines[0], lines));
        }
        items.AddRange(StatusItems(player ? _narrator.PlayerStatuses : _narrator.EnemyStatuses));
        return items;
    }

    private static List<GroupItem> EnemyCardItems(ScreenContext ctx)
    {
        var rows = ctx.Bridge.Pluck("{Game}.monster.equipment", "name", "ready", "availablethisturn", "remainingcountdown", "countdown") ?? new();
        var items = new List<GroupItem>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!r[0].Exists) continue;
            var card = $"{{Game}}.monster.equipment[{i}]";
            var lines = new List<string> { CardText.Name(ctx, card) };
            var description = CardText.Description(ctx, card);
            if (description.Length > 0) lines.Add(description);
            var slots = CardText.Slots(ctx, card, withFilled: false);
            if (slots.Length > 0) lines.Add(slots);
            // The slots already say "countdown, 11 left"; a countdown run down says it is ready.
            if (r[4].AsInt() > 0 && r[3].AsInt() <= 0) lines.Add(Strings.T("card.ready"));
            if (!r[1].AsBool(true) || !r[2].AsBool(true)) lines.Add(Strings.T("card.unavailable"));
            var text = TextCleanup.JoinSentences(lines.ToArray());
            lines.AddRange(CardText.Keywords(ctx, card));
            items.Add(new GroupItem(text, lines));
        }
        return items;
    }

    private static List<GroupItem> StatusItems(IReadOnlyList<BattleNarrator.StatusInfo> statuses)
        => statuses.Select(s => new GroupItem(BattleNarrator.DescribeStatus(s, withRule: true),
                                              new List<string> { BattleNarrator.DescribeStatus(s, withRule: false), s.Description }))
                   .ToList();

    /// <summary>What Enter does on each action: the game button it presses.</summary>
    private sealed record ActionItem(GroupItem Item, PadButton Button);

    private List<GroupItem> ActionItems(ScreenContext ctx) => Actions(ctx).Select(a => a.Item).ToList();

    private List<ActionItem> Actions(ScreenContext ctx)
    {
        var items = new List<ActionItem>();
        var v = ctx.Bridge.Batch("{Game}.player.limitvalue", "{Game}.player.limitmax", "{Game}.player.limitbreak.name", "{Game}.player.limitbreak.description");
        if (v[1].AsInt() > 0 && v[2].Exists)
        {
            var name = ctx.Translate(v[2].AsString());
            var rule = ctx.Translate(v[3].AsString());
            var ready = v[0].AsInt() >= v[1].AsInt();
            var text = ready ? Strings.T("action.limit_ready", name, rule) : Strings.T("action.limit_charging", name, v[0].AsInt(), v[1].AsInt(), rule);
            var lines = new List<string> { name + ", " + Strings.T("battle.limit", v[0].AsInt(), v[1].AsInt()), rule };
            // The rule as the game translated it, icons and all, for the keyword lookup.
            var raw = ctx.Bridge.Eval("{MyLocale}.translate(" + GameValue.Quote(v[3].AsString()) + ")");
            lines.AddRange(StatusKeywords.Lines(ctx, new[] { raw.Exists ? raw.AsString() : v[3].AsString() }));
            items.Add(new ActionItem(new GroupItem(text, lines), PadButton.RightShoulder));
        }
        var skill = DescribeSkillPanel(ctx);
        if (skill.Length > 0) items.Add(new ActionItem(new GroupItem(skill, new List<string> { skill }), PadButton.Y));
        // The Jester's discard exists only while her hand has a match and the game has the button.
        if (_narrator.PlayerHasDeck && CanDiscard(ctx))
            items.Add(new ActionItem(new GroupItem(Strings.T("action.jester"), new List<string> { Strings.T("action.jester") }), PadButton.Y));
        var witch = (ctx.Bridge.Pluck("{Game}.player.equipment", "skillcard") ?? new()).Any(r => r[0].AsString() == "witch");
        if (witch && CanThrowDice(ctx)) items.Add(new ActionItem(new GroupItem(Strings.T("action.witch_throw"), new List<string> { Strings.T("action.witch_throw") }), PadButton.Y));
        items.Add(new ActionItem(new GroupItem(Strings.T("action.end_turn"), new List<string> { Strings.T("action.end_turn") }), PadButton.X));
        items.Add(new ActionItem(new GroupItem(Strings.T("action.flee"), new List<string> { Strings.T("action.flee") }), PadButton.Back));
        return items;
    }

    // ------------------------------------------------------------------ dice

    private static string DieExpr(int index) => "{Game}.player.dicepool[" + index + "]";

    /// <summary>
    /// The dice still to be played (Dice.availableorlocked: not on a card, not spent), in the order
    /// the game lays them out, which is also the order of its own dice cursor (measured: left to
    /// right, no wrap). Dice fading out (dicealpha) are leaving the table.
    /// </summary>
    private static List<DieItem> ListDice(ScreenContext ctx)
    {
        var rows = ctx.Bridge.Pluck("{Game}.player.dicepool", "basevalue", "modifier", "assigned.name", "consumed", "homex", "homey",
                                    "locked", "frozen", "burn", "blind", "priority", "alternateburn", "dicealpha");
        if (rows == null) return new();
        return rows.Select((r, i) => (r, i))
                   .Where(x => x.r[0].Exists && !x.r[2].Exists && !x.r[3].AsBool() && x.r[12].AsDouble(1) > 0.2)
                   .Select(x => new DieItem(x.i, x.r[0].AsInt() + x.r[1].AsInt(), x.r[9].AsBool(), x.r[6].AsBool(), x.r[7].AsBool(),
                                            x.r[8].AsBool(), x.r[11].AsBool(), x.r[10].AsBool(), x.r[4].AsDouble(), x.r[5].AsDouble()))
                   .OrderBy(d => Math.Round(d.HomeY / 100)).ThenBy(d => d.HomeX).ToList();
    }

    private static int BurnCost(ScreenContext ctx) => ctx.Bridge.Eval("{Rules}.burningdicecost").AsInt(2);

    /// <summary>"5", "4, locked", "hidden dice": a blind dice's number is hidden from a sighted player too.</summary>
    private static string DescribeDie(DieItem d, int burnCost)
    {
        var parts = new List<string> { d.Blind ? Strings.T("dice.hidden") : Coins.Value(d.Value) };
        if (d.Locked) parts.Add(Strings.T("dice.locked"));
        if (d.Priority) parts.Add(Strings.T("dice.priority"));
        if (d.Frozen) parts.Add(Strings.T("dice.frozen"));
        if (d.Burning) parts.Add(Strings.T("dice.burning_cost", burnCost));
        if (d.AltBurn) parts.Add(Strings.T("dice.altburn"));
        return string.Join(", ", parts);
    }

    private void MoveDie(ScreenContext ctx, int step)
    {
        var board = CurrentBoard(ctx);
        if (board.Dice.Count == 0) { SayNone(ctx); return; }
        var at = Math.Clamp(_rowAt[(int)Row.Dice], 0, board.Dice.Count - 1);
        var moved = at + step >= 0 && at + step < board.Dice.Count;
        if (moved) at += step;
        _rowAt[(int)Row.Dice] = at;
        // Nothing held: the move is the mod's alone and is spoken before the game's click is asked for.
        if (_hold is not { IsDie: false })
        {
            SpeakDie(ctx, board, null);
            if (moved) Post(ctx, Sound("gamepad_dice_move"));
            return;
        }
        SpeakDie(ctx, board, null, moved ? new[] { Sound("gamepad_dice_move") } : null);
    }

    /// <summary>The dice under the dice cursor; with a card held it is carried over that card and the card's own preview follows.</summary>
    private void SpeakDie(ScreenContext ctx, Board board, string? prefix, IEnumerable<(string, string)>? with = null)
    {
        if (board.Dice.Count == 0) { SayNone(ctx); return; }
        var at = _rowAt[(int)Row.Dice] = Math.Clamp(_rowAt[(int)Row.Dice], 0, board.Dice.Count - 1);
        var die = board.Dice[at];
        var text = die.Text;
        var lines = die.Lines;
        var held = _hold is { IsDie: false } h ? board.Cards.FindIndex(c => c.Card.Index == h.Card) : -1;
        if (held >= 0)
        {
            var (pair, pairLines) = DescribePair(ctx, board, die, held, dieFirst: false, with);
            text = pair;
            lines = pairLines.Concat(lines).ToList();
        }
        else if (with != null) Post(ctx, with.ToArray());
        ctx.Say(Prefixed(prefix, WithPosition(text, at, board.Dice.Count)), interrupt: true);
        ctx.FocusItem(lines);
    }

    // ------------------------------------------------------------------ cards

    /// <summary>
    /// The card a dice is really dropped on: the Thief's panels, the Witch's Reunion panel
    /// (whose "NEEDS 2: Do 10 damage" is Fighter.stolencard, Mastermind, drawn by
    /// Reunion.witchcard_showstunlock) and the Reunion Robot's flip panel once it shows the
    /// Jackpot card (Fighter.roll_jackpot > 0; the card, Jackpot@coin, is Fighter.stolencard, and a
    /// mouse drag put a coin on it) stand for Fighter.stolencard.
    /// </summary>
    private static string TargetExpr(ListCard card, bool jackpot)
        => ShowsStolenCard(card.Skill) || card.Skill == "witchreunion" || (card.Skill == "robot_flip" && jackpot)
            ? "{Game}.player.stolencard" : "{Game}.player.equipment[" + card.Index + "]";

    /// <summary>
    /// One step of the card cursor. The cursor is the game's (gamepad_selectedequipment), written
    /// directly: one frame instead of a d-pad press and a wait, with no stacked-card rows to steer
    /// through, and no second press that can land late (the cause suspected behind cards skipped
    /// in play-tests). The game's own click is played with it. A card the game will not give the
    /// cursor to puts its old card back within a frame: the next poll notices (PollBoard).
    /// </summary>
    private void MoveCard(ScreenContext ctx, int step)
    {
        var board = CurrentBoard(ctx);
        if (board.Cards.Count == 0) { SayNone(ctx); return; }
        var at = board.CardAt;
        var to = at < 0 ? (step > 0 ? 0 : board.Cards.Count - 1) : at + step;
        if (to < 0 || to >= board.Cards.Count) { SpeakCard(ctx, board); return; }
        var card = board.Cards[to].Card;
        var writes = new List<(string, string)>();
        if (!ctx.State.GamepadMode) writes.Add(("eval", "{ControlMode}.notifyGamepadInput()"));
        writes.AddRange(CursorWrites(board, to));
        writes.Add(Sound("gamepad_equipment_move"));
        _expect = new Expect(card.Index, at < 0 ? -1 : board.Cards[at].Card.Index, card.Name, DateTime.UtcNow);
        ctx.Log($"Card list: {card.Name}.");
        board = board with { CardAt = to };
        _board = board;
        SpeakCard(ctx, board, null, writes);
    }

    /// <summary>
    /// The writes that put the game's card cursor on the list's card <paramref name="at"/>. The
    /// Jester's hand keeps a cursor of its own, Combat.gamepad_deckcolumn (her place in the hand,
    /// left to right, the list's order), and puts gamepad_selectedequipment back to it every
    /// frame: written alone, her cards were refused one after another (2026-12-13).
    /// </summary>
    private IEnumerable<(string, string)> CursorWrites(Board board, int at)
    {
        if (_narrator.PlayerHasDeck) yield return BridgeClient.SetRequest(Combat, "gamepad_deckcolumn", at.ToString(CultureInfo.InvariantCulture));
        yield return BridgeClient.SetRequest(Combat, "gamepad_selectedequipment", "{Game}.player.equipment[" + board.Cards[at].Card.Index + "]");
    }

    /// <summary>The card under the cursor; with a dice held, the dice is carried over it first.</summary>
    private void SpeakCard(ScreenContext ctx, Board board, string? prefix = null, IEnumerable<(string, string)>? with = null)
    {
        if (board.CardAt < 0)
        {
            if (with != null) Post(ctx, with.ToArray());
            var brief = DescribeFocusBrief(ctx);
            if (brief.Length > 0) ctx.Say(Prefixed(prefix, brief), interrupt: true);
            return;
        }
        var card = board.Cards[board.CardAt];
        string text;
        List<string> lines;
        var held = _hold is { IsDie: true } h ? board.Dice.FirstOrDefault(d => d.Die.Index == h.Die) : null;
        if (held != null) (text, lines) = DescribePair(ctx, board, held, board.CardAt, dieFirst: true, with);
        else
        {
            text = card.Item.Text;
            lines = card.Item.Lines;
        }
        text = WithPosition(text, board.CardAt, board.Cards.Count);
        ctx.Say(Prefixed(prefix, text), interrupt: true);
        ctx.FocusItem(lines);
        if (held == null && with != null) Post(ctx, with.ToArray());
        // The poll must not say again the card a key has just spoken.
        _focusKey = $"card:s:{card.Card.Name}:{card.Card.X:0},{card.Card.Y:0}";
        _focusSaid = text;
        _focusSaidAt = DateTime.UtcNow;
    }

    // ------------------------------------------------------------------ a dice over a card

    /// <summary>
    /// The pair as the player hears it: the card's name and what it would do with this dice, as
    /// the game draws it with the dice over it; or that the card will not take it and what it
    /// takes. <paramref name="with"/> (a cursor write, a click) goes out in the same frame as the
    /// dice's move.
    /// </summary>
    private (string Text, List<string> Lines) DescribePair(ScreenContext ctx, Board board, BoardDie die, int cardAt, bool dieFirst,
                                                          IEnumerable<(string, string)>? with)
    {
        var card = board.Cards[cardAt];
        var writes = with?.ToList() ?? new List<(string, string)>();
        if (card.Open == 0 || !die.Fits[cardAt])
        {
            writes.AddRange(LowerRequests(ctx));
            if (writes.Count > 0) Post(ctx, writes.ToArray());
            var unfit = card.Open == 0 ? Strings.T(Coins.On ? "hold.takes_none_coin" : "hold.takes_none", card.Name)
                      : TextCleanup.Join(Strings.T("dice.unfit", die.Text, card.Name), WhatItTakes(ctx, card, die));
            return (unfit, new List<string> { unfit });
        }
        writes.AddRange(RaiseRequests(ctx, die.Die.Index, card));
        if (writes.Count > 0) Post(ctx, writes.ToArray());
        // A shocked card is covered by its shock panel: the dice releases it, it does not play the card.
        var preview = card.Shocked ? CardText.ShockText(ctx, card.Target)
                    : card.Witch ? (die.Die.Blind ? "" : SpellForDice(ctx, die.Die.Value)) : PanelText(ctx, card.Target);
        if (card.CountdownLeft > 0 && !die.Die.Blind)
        {
            // The preview of a countdown card is what it does when it fires; what this dice does is bring it down.
            var after = card.CountdownLeft - die.Die.Value;
            preview = TextCleanup.Join(preview, Strings.T("slot.COUNTDOWN", card.CountdownLeft),
                                       after > 0 ? Strings.T("hold.countdown_after", after) : Strings.T("hold.countdown_fires"));
        }
        var text = dieFirst ? TextCleanup.Join(card.Name, preview) : TextCleanup.Join(die.Text, preview);
        return (text, new List<string> { text, TextCleanup.Join(card.Name, card.Slots) });
    }

    /// <summary>Why a card refuses a dice: its slots ("takes 3 or less"); for the Witch's book, what the page says.</summary>
    private static string WhatItTakes(ScreenContext ctx, BoardCard card, BoardDie die)
        => card.Witch ? (die.Die.Blind ? "" : SpellForDice(ctx, die.Die.Value)) : card.Slots;

    /// <summary>The card's rules text as its panel draws it this frame: with a dice over the card, the preview ("Do 6 damage").</summary>
    private static string PanelText(ScreenContext ctx, string card)
    {
        var rows = ctx.Bridge.Pluck(card + ".equipmentpanel.description", "textfield._text");
        var lines = rows?.Where(r => r[0].Exists).Select(r => StageCleaner.Clean(r[0].AsString())).Where(t => t.Length > 0).ToList();
        if (lines == null || lines.Count == 0) return CardText.Description(ctx, card);
        return TextCleanup.JoinLines(lines);   // one sentence often runs over two lines ("Bash with shield, | do 3 damage")
    }

    /// <summary>
    /// Whether the card takes this dice, by the game's own rule for a slot, Combat.dicematchesslot,
    /// on each open slot (no to 1 on EVEN, no to 4 on MAX3, measured). Combat.isdicevalidonequipment
    /// is not that test, whatever it is: it said yes to a 1 on an even-only card and no to any dice
    /// on the Witch's spellbook, which takes them all.
    /// Countdowns, combinations, doubles and the Witch's book decide on the drop itself. A blind
    /// dice is never judged: its number is hidden from a sighted player too.
    /// </summary>
    private static bool Fits(ScreenContext ctx, DieItem die, string target) => Fits(ctx, die.Value, die.Blind, die.Locked, target);

    private static bool Fits(ScreenContext ctx, int value, bool blind, bool locked, string target)
    {
        if (locked) return false;
        if (blind) return true;
        var v = ctx.Bridge.Batch(target + ".shockedsetting", target + ".skillcard", target + ".remainingcountdown");
        if (v[0].AsInt() > 0) return CardText.ShockAccepts(ctx, target, value);
        if (v[1].AsString() == "witch")
        {
            var pages = SpellPageStates(ctx);
            // Only the numbers of written pages: throwing a dice is Y, an action of its own.
            var page = value >= 1 && value <= pages.Count ? pages[value - 1] : null;
            return page != null && page.Name.Length > 0 && page.Available;
        }
        var slots = ctx.Bridge.Dump(target + ".slots").Select(s => s.Value.TypeName).ToList();
        var filled = ctx.Bridge.Dump(target + ".assigneddice").Select(d => d.Value.Exists).ToList();
        // "Needs doubles" (Equipment.needsdoubles): once one dice is on it, only the same number goes with it.
        if (slots.Contains("DOUBLES") && filled.Any(f => f))
        {
            var placed = (ctx.Bridge.Pluck(target + ".assigneddice", "basevalue", "modifier") ?? new())
                         .Where(r => r[0].Exists).Select(r => r[0].AsInt() + r[1].AsInt()).ToList();
            return placed.Count == 0 || placed.All(p => p == value);
        }
        var checks = new List<string>();
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (IsDeadSlot(slot)) continue;
            if (slot == "COUNTDOWN") { if (v[2].AsInt() > 0) return true; continue; }
            if (i < filled.Count && filled[i]) continue;
            // A combination says itself which values it still takes (Combination.acceptsdicevalue:
            // the place the value would fill, -1 for none; "_t" took 1, 3, 5 and refused 2, 4, 6).
            if (slot == "COMBINATION") return ctx.Bridge.Eval("{elements.Combination}.acceptsdicevalue(" + value + ", " + target + ")").AsInt(-1) >= 0;
            if (slot is "DOUBLES" or "WITCH") return true;
            checks.Add(Combat + ".dicematchesslot(" + value + ", " + target + ".slots[" + i + "])");
        }
        if (checks.Count == 0) return false;
        return ctx.Bridge.Batch(checks).Any(r => r.AsBool());
    }

    private static bool IsDeadSlot(string slot)
        => slot.Length == 0 || slot.StartsWith("FREE", StringComparison.Ordinal) || slot.StartsWith("LOCKED", StringComparison.Ordinal)
           || slot.StartsWith("SPARE", StringComparison.Ordinal) || slot == "SKILL";

    /// <summary>How many dice the card still waits for: a shock to clear, or slots still open. Zero for a used card.</summary>
    private static int OpenSlots(ScreenContext ctx, string target)
    {
        var v = ctx.Bridge.Batch(target + ".ready", target + ".availablethisturn", target + ".shockedsetting", target + ".skillcard", target + ".remainingcountdown");
        if (!v[0].AsBool(true) || !v[1].AsBool(true)) return 0;
        if (v[2].AsInt() > 0) return 1;
        if (v[3].AsString() == "witch") return 1;
        var slots = ctx.Bridge.Dump(target + ".slots").Select(s => s.Value.TypeName).ToList();
        var filled = ctx.Bridge.Dump(target + ".assigneddice").Select(d => d.Value.Exists).ToList();
        var open = 0;
        for (var i = 0; i < slots.Count; i++)
        {
            if (IsDeadSlot(slots[i])) continue;
            if (slots[i] == "COUNTDOWN") { if (v[4].AsInt() > 0) open++; continue; }
            // One COMBINATION slot takes several dice: its string says how many places are left.
            if (slots[i] == "COMBINATION") { open += Coins.CombinationLeft(ctx.Bridge.Eval("{elements.Combination}.getstring(" + target + ")").AsString()); continue; }
            if (i >= filled.Count || !filled[i]) open++;
        }
        return open;
    }

    /// <summary>
    /// The writes that carry the dice over the card, onto its first open slot, as a mouse drag
    /// would hold it: the game then lights the card and draws its preview with this dice
    /// (Dice.istargetting: the dice's centre inside the card). The dice stays there until put back;
    /// a dice carried before goes home in the same frame.
    /// </summary>
    private List<(string, string)> RaiseRequests(ScreenContext ctx, int die, BoardCard card)
    {
        if (_raised is { } r && r.Die == die && r.Over == card.Target) return new();
        var writes = LowerRequests(ctx);
        var ix = CultureInfo.InvariantCulture;
        writes.Add(BridgeClient.SetRequest(DieExpr(die), "x", card.SpotX.ToString("0.##", ix)));
        writes.Add(BridgeClient.SetRequest(DieExpr(die), "y", card.SpotY.ToString("0.##", ix)));
        _raised = new Raised(die, card.SpotX, card.SpotY, card.Target);
        return writes;
    }

    /// <summary>The writes that take the carried dice home, unless the game has taken it or moved it since.</summary>
    private List<(string, string)> LowerRequests(ScreenContext ctx)
    {
        if (_raised is not { } r) return new();
        _raised = null;
        var d = DieExpr(r.Die);
        var v = ctx.Bridge.Batch(d + ".assigned.name", d + ".consumed", d + ".x", d + ".y", d + ".homex", d + ".homey");
        if (v[0].Exists || v[1].AsBool() || !v[2].Exists) return new();
        if (Math.Abs(v[2].AsDouble() - r.X) > 2 || Math.Abs(v[3].AsDouble() - r.Y) > 2) return new();
        var ix = CultureInfo.InvariantCulture;
        return new List<(string, string)>
        {
            BridgeClient.SetRequest(d, "x", v[4].AsDouble().ToString("0.##", ix)),
            BridgeClient.SetRequest(d, "y", v[5].AsDouble().ToString("0.##", ix)),
        };
    }

    private void LowerDie(ScreenContext ctx)
    {
        var writes = LowerRequests(ctx);
        if (writes.Count > 0) Post(ctx, writes.ToArray());
    }

    // ------------------------------------------------------------------ Enter and Escape

    private bool Activate(ScreenContext ctx)
    {
        switch (_row)
        {
            case Row.Cards: return ActivateCard(ctx);
            case Row.Dice: ActivateDie(ctx); return true;
            case Row.Actions:
            {
                var actions = Actions(ctx);
                if (actions.Count == 0) return true;
                var action = actions[Math.Clamp(_rowAt[(int)Row.Actions], 0, actions.Count - 1)];
                LowerDie(ctx);
                _hold = null;
                _boardGeneration++;
                Tap(ctx, action.Button);
                return true;
            }
            default:
                SpeakRow(ctx, acting: true, withTitle: false);
                return true;
        }
    }

    /// <summary>Enter on a card: plays the held dice on it, or holds the card and goes to the dice.</summary>
    private bool ActivateCard(ScreenContext ctx)
    {
        var board = CurrentBoard(ctx);
        if (board.CardAt < 0) return false;   // the cursor is on something the list does not know: the game's A
        var card = board.Cards[board.CardAt];
        if (_hold is { IsDie: true } h)
        {
            var die = board.Dice.FirstOrDefault(d => d.Die.Index == h.Die);
            if (die == null) { _hold = null; SpeakCard(ctx, board); return true; }
            Place(ctx, board, die, board.CardAt);
            return true;
        }
        // A panel with a button of its own (the Robot's Calculate, the Inventor's gadget), a card
        // loaded and waiting to fire, the finale's switch: A is the game's.
        if (ctx.State.Focus != null && card.Card.Skill.Length > 0 || card.Open == 0) return false;
        if (board.Dice.Count == 0) { ctx.Say(TextCleanup.JoinSentences(card.Name, Strings.T(Coins.On ? "coins.none" : "dice.none")), interrupt: true); return true; }
        _hold = new Hold(IsDie: false, Die: -1, Card: card.Card.Index, Origin: Row.Cards);
        _row = Row.Dice;
        _boardGeneration++;
        // Start on the first dice the card takes, as the game's own dice cursor would light it.
        var start = Math.Clamp(_rowAt[(int)Row.Dice], 0, board.Dice.Count - 1);
        if (!board.Dice[start].Fits[board.CardAt])
        {
            var first = board.Dice.FindIndex(d => d.Fits[board.CardAt]);
            if (first >= 0) start = first;
        }
        _rowAt[(int)Row.Dice] = start;
        SpeakDie(ctx, board, Strings.T(Coins.On ? "hold.card_coin" : "hold.card", card.Name), new[] { Sound("gamepad_equipment_select") });
        return true;
    }

    /// <summary>Enter on a dice: plays it on the held card, or holds it and goes to the cards.</summary>
    private void ActivateDie(ScreenContext ctx)
    {
        var board = CurrentBoard(ctx);
        if (board.Dice.Count == 0) { SayNone(ctx); return; }
        var die = board.Dice[Math.Clamp(_rowAt[(int)Row.Dice], 0, board.Dice.Count - 1)];
        if (die.Die.Locked) { ctx.Say(TextCleanup.Join(die.Text, Strings.T("hold.locked")), interrupt: true); return; }
        if (_hold is { IsDie: false } h)
        {
            var held = board.Cards.FindIndex(c => c.Card.Index == h.Card);
            if (held >= 0) { Place(ctx, board, die, held); return; }
            _hold = null;
        }
        _hold = new Hold(IsDie: true, Die: die.Die.Index, Card: -1, Origin: Row.Dice);
        _row = Row.Cards;
        _boardGeneration++;
        var writes = new List<(string, string)> { Sound("gamepad_equipment_select") };
        // Start on a card that takes it: the one under the cursor if it does.
        var at = board.CardAt;
        if (at < 0 || !die.Fits[at])
        {
            var first = Array.IndexOf(die.Fits, true);
            if (first < 0)
            {
                Post(ctx, writes.ToArray());
                ctx.Say(TextCleanup.JoinSentences(Strings.T(Coins.On ? "hold.coin" : "hold.die", die.Text), Strings.T("hold.no_card")), interrupt: true);
                return;
            }
            at = first;
            writes.AddRange(CursorWrites(board, at));
            writes.Add(Sound("gamepad_equipment_move"));
            _expect = new Expect(board.Cards[at].Card.Index, board.CardAt < 0 ? -1 : board.Cards[board.CardAt].Card.Index,
                                 board.Cards[at].Card.Name, DateTime.UtcNow);
            board = board with { CardAt = at };
        }
        SpeakCard(ctx, board, Strings.T(Coins.On ? "hold.coin" : "hold.die", die.Text), writes);
    }

    private void CancelHold(ScreenContext ctx)
    {
        var origin = _hold?.Origin ?? _row;
        _hold = null;
        _row = origin;
        _boardGeneration++;
        var writes = LowerRequests(ctx);
        writes.Add(Sound("gamepad_equipment_cancel"));
        Post(ctx, writes.ToArray());
        // The snapshot still holds; only the card the dice was over showed a preview, and its
        // panel has redrawn itself without the dice by the time this read is answered.
        var board = _board ?? CurrentBoard(ctx);
        var prefix = Strings.T("hold.cancel");
        if (_row == Row.Dice) SpeakDie(ctx, board, prefix);
        else if (_row == Row.Cards && board.CardAt >= 0)
        {
            var card = board.Cards[board.CardAt];
            // Read again: the snapshot may hold the preview drawn while the dice was over the card.
            // The Witch's book is described from her pages, never from its panel ("(special)").
            var text = card.Witch ? card.Item.Text : TextCleanup.Join(card.Name, PanelText(ctx, card.Target), card.Slots);
            text = WithPosition(text, board.CardAt, board.Cards.Count);
            ctx.Say(Prefixed(prefix, text), interrupt: true);
            ctx.FocusItem(card.Item.Lines);
        }
        else ctx.Say(prefix, interrupt: true);
    }

    /// <summary>
    /// Plays the dice on the card through the game's mouse-drop function, the dice over the card.
    /// A drop the game refused leaves everything as it was; the dice is taken home and the move
    /// stays held. A card still waiting for dice after the drop keeps its place (card first) or is
    /// named (dice first).
    /// </summary>
    private void Place(ScreenContext ctx, Board board, BoardDie die, int cardAt)
    {
        var card = board.Cards[cardAt];
        if (card.Open == 0) { ctx.Say(Strings.T(Coins.On ? "hold.takes_none_coin" : "hold.takes_none", card.Name), interrupt: true); return; }
        if (!die.Fits[cardAt])
        {
            ctx.Say(TextCleanup.Join(Strings.T("dice.unfit", die.Text, card.Name), WhatItTakes(ctx, card, die)), interrupt: true);
            return;
        }
        var raise = RaiseRequests(ctx, die.Die.Index, card);
        if (raise.Count > 0) Post(ctx, raise.ToArray());
        var d = DieExpr(die.Die.Index);
        var target = card.Target;
        string[] Snapshot() => ctx.Bridge.Batch(d + ".assigned.name", d + ".consumed", d + ".basevalue", d + ".x", d + ".y",
                                                target + ".timesused", target + ".ready", target + ".remainingcountdown",
                                                target + ".reducecountdownby", target + ".shockedsetting").Select(x => x.Raw).ToArray();
        var before = Snapshot();
        var drop = new List<(string, string)>();
        // A burning dice costs health the moment it is picked up (Dice.applyburntoowner, called by
        // the game when a dice is grabbed). The drop alone put the fire out for free (2026-12-13).
        if (die.Die.Burning) drop.Add(("eval", d + ".applyburntoowner()"));
        drop.Add(("eval", Combat + ".dropdiceonequipment(" + d + ", " + target + ")"));
        var after = Post(ctx, drop.ToArray()).Length > 0 ? Snapshot() : before;
        _boardGeneration++;
        if (before.SequenceEqual(after))
        {
            ctx.Log($"Drop: {die.Die.Value} on {card.Card.Name} changed nothing; the game refused it.");
            LowerDie(ctx);
            ctx.Say(Strings.T("hold.refused", card.Name), interrupt: true);
            return;
        }
        ctx.Log($"Drop: {die.Die.Value} on {card.Card.Name}.");
        _raised = null;   // the game's now
        // A used card slides away over its neighbours: where the game's cursor goes next is said
        // once the stage is still (heard: "Dagger, ..., LOCKPICK", the leaving card's caption).
        _quietUntil = DateTime.UtcNow.AddMilliseconds(450);
        var origin = _hold?.Origin ?? Row.Dice;
        var cardFirst = _hold is { IsDie: false };
        _hold = null;
        _row = origin;
        // A shocked card the dice set free: nothing else says so (the cursor stays where it was).
        // The game clears the shock a few frames later, so the setting from before the drop
        // decides: 1 takes one dice; 2 (Silence) takes two.
        if (card.Shocked && ShockSetting(before) == 1)
        {
            ctx.SayAfterEvents(Strings.T("hold.released", card.Name));
            return;
        }

        // Reunion's Warrior: a full card waits to be fired with a second A ("PLAY"), which the game
        // says through Combat.canmanualfire (true for his loaded Sword, 2026-12-13). Said, and the
        // card row is where Enter now fires it.
        if (ctx.Bridge.Eval(Combat + ".canmanualfire(" + target + ")").AsBool())
        {
            _row = _playRow = Row.Cards;
            ctx.SayAfterEvents(TextCleanup.Join(card.Name, Strings.T("card.loaded")));
            return;
        }

        // A card with two slots and one dice on it waits for more. (A reusable card, Combat Roll,
        // has its slot open again once used: that is not waiting. Countdowns say so themselves.)
        var more = OpenSlots(ctx, target);
        var onIt = ctx.Bridge.Dump(target + ".assigneddice").Count(x => x.Value.Exists);
        // A combination keeps its dice in the combination, not in assigneddice (its one entry stays
        // null): a filled place is a "_" in its string ("_t" after a first coin).
        if (ctx.Bridge.Dump(target + ".slots").Any(x => x.Value.TypeName == "COMBINATION"))
            onIt += ctx.Bridge.Eval("{elements.Combination}.getstring(" + target + ")").AsString().Count(c => c == '_');
        // A countdown card brought down but not to zero says what is left (at zero the narrator says it is ready).
        if (card.CountdownLeft > 0)
        {
            var cv = ctx.Bridge.Batch(target + ".remainingcountdown", target + ".reducecountdownby");
            var left = Math.Max(0, card.CountdownLeft - die.Die.Value);
            if (left > 0 && cv[0].AsInt() > 0) ctx.SayAfterEvents(TextCleanup.Join(card.Name, Strings.T("slot.COUNTDOWN", left)));
        }
        if (more > 0 && onIt > 0 && !card.Witch && ctx.Bridge.Eval(target + ".shockedsetting").AsInt() == 0)
        {
            var waiting = Strings.T(Coins.On ? "hold.more_coin" : "hold.more", card.Name, more);
            ctx.Bridge.WarmFrom("poll:" + ctx.State.Scene);
            var fresh = _board = ReadBoard(ctx);
            if (cardFirst && fresh.Dice.Count > 0 && fresh.Cards.FindIndex(c => c.Card.Index == card.Card.Index) is >= 0 and var again)
            {
                _hold = new Hold(IsDie: false, Die: -1, Card: card.Card.Index, Origin: Row.Cards);
                _row = Row.Dice;
                var first = fresh.Dice.FindIndex(x => x.Fits[again]);
                _rowAt[(int)Row.Dice] = first >= 0 ? first : 0;
                SpeakDie(ctx, fresh, waiting);
                return;
            }
            ctx.SayAfterEvents(waiting);
        }
        // The game's own sound and the narrator's events say what happened next; the cursor the
        // game moves off a used card is spoken by the poll when the card row is the current one.
    }

    /// <summary>The shockedsetting in a Place snapshot (its last read).</summary>
    private static int ShockSetting(string[] snapshot)
        => snapshot.Length > 0 && snapshot[^1].StartsWith("i:", StringComparison.Ordinal) && int.TryParse(snapshot[^1][2..], out var n) ? n : 0;

    // ------------------------------------------------------------------ the game's own sounds and buttons

    private static (string, string) Sound(string sound) => ("eval", "{audio.AudioControl}.play(" + GameValue.Quote(sound) + ")");

    /// <summary>Writes and calls, all in one frame.</summary>
    private static string[] Post(ScreenContext ctx, params (string Command, string Argument)[] requests)
    {
        var replies = ctx.Bridge.RequestAll(requests);
        for (var i = 0; i < replies.Length; i++)
            if (replies[i].StartsWith('!')) ctx.Log($"Board request failed: {requests[i].Command} {requests[i].Argument} -> {replies[i]}");
        return replies;
    }

    /// <summary>One press of a game button, released on a thread of its own (held past ~300 ms the game repeats it).</summary>
    private void Tap(ScreenContext ctx, PadButton button)
    {
        if (!ctx.State.GamepadMode) ctx.Bridge.Eval("{ControlMode}.notifyGamepadInput()");
        _pad.Down(button);
        new Thread(() => { Thread.Sleep(60); _pad.Up(button); }) { IsBackground = true, Name = "DiceyA11y tap" }.Start();
    }
}
