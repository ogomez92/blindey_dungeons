using System.Text.RegularExpressions;
using DiceyA11y.Bridge;
using DiceyA11y.Core;
using DiceyA11y.Input;

namespace DiceyA11y.Screens;

/// <summary>
/// Battle. BattleNarrator says what happens (damage, statuses, turns, what the enemy plays);
/// this handler lets the player look at everything and act. It is one class in five files:
///
///   CombatHandler.cs    the poll and the keys; what the screen reading leaves out; F5, Ctrl+D/H/E
///   CombatBoard.cs      the board: rows for the enemy, its cards, your cards, your dice, you and
///                       your actions; holding a dice or a card and playing the pair
///   CombatCards.cs      reading a card, the card list, the HUD drawn over cards, character panels
///   CombatPanels.cs     prompts over the cards (limit break, flee), the enemy preview, the Witch's book
///   CombatDiceMode.cs   the game's own dice mode, still run by the game under tutorial boxes
///
/// The game's gamepad model, from states.Combat's statics (names verified against the
/// published elements/Equipment.hx, behaviour observed live):
///
///   gamepad_selectedequipment   the highlighted card; the d-pad moves between cards
///   A                           gamepad_dicemode = true: now choosing a dice for that card
///   gamepad_hoverdice           the highlighted dice while in dice mode
///   A again                     plays that dice on the card;  B backs out of dice mode
///   X                           ends the turn
///
/// The board writes the card cursor itself and plays a dice with the mouse's drop function, so
/// the game's dice mode is only entered when a key reaches the game. A card's name and rules
/// text are read off the stage from inside the card's rectangle, so they are in the player's
/// language and show live values; the dice slots are pictures, so those come from Equipment.slots.
/// </summary>
public sealed partial class CombatHandler : ScreenHandler
{
    private const string Combat = "{states.Combat}";
    private const string Selected = Combat + ".gamepad_selectedequipment";
    private const string Hover = Combat + ".gamepad_hoverdice";
    private const string LimitPrompt = "{displayobjects.LimitBreakPrompt}.showing";

    /// <summary>A number, or the counters of several status icons read as one line ("1 1 1").</summary>
    [GeneratedRegex(@"^[-+]?\d+(\s+[-+]?\d+)*$")]
    private static partial Regex BareNumber();

    /// <summary>
    /// The "(+1)" / "(-1)" after the HUD's dice count, which the narrator says with the count.
    /// (The count itself, "2 dice", is <see cref="StageCleaner.IsDiceCount"/>, in any language.)
    /// </summary>
    [GeneratedRegex(@"^\(\s*(?:[+\-−]|\p{L}+)?\s*\d+\s*\)$")]
    private static partial Regex DiceBonusText();

    [GeneratedRegex(@"^\d+\s*/\s*\d+\s")]
    private static partial Regex HealthLead();

    [GeneratedRegex(@"^\d+\s*/\s*\d+$")]
    private static partial Regex HealthFraction();

    private sealed record Card(string Name, double X, double Y, double Width, double Height, bool Ready,
                               bool Available, int Shocked, int CountdownLeft, int Countdown, int NeedsTotal, bool Weakened);

    private sealed record Rect(double X, double Y, double Width, double Height)
    {
        // Text is placed by its top left corner, and cards are stacked a few pixels apart:
        // any slack at the bottom edge lets in the title of the card below.
        public bool Contains(Paragraph p) => p.X >= X - 20 && p.X <= X + Width + 20 && p.Y >= Y - 20 && p.Y < Y + Height - 5;
    }

    private string _focusKey = "";
    private string _pendingKey = "";
    private bool _previewing, _previewSpoken;
    private bool _limitPrompt, _fleePrompt, _fleeing;
    private DateTime _previewSince;
    private readonly HashSet<string> _spokenThisBattle = new();
    private readonly BattleNarrator _narrator = new();
    private readonly VirtualPad _pad;

    public CombatHandler(VirtualPad pad) => _pad = pad;
    private string _phase = "";
    private List<Rect> _cardRects = new();

    public override bool Handles(string scene) => scene == "states.Combat";

    public override void OnEnter(ScreenContext ctx)
    {
        _focusKey = "";
        _pendingKey = "";
        _previewing = _previewSpoken = false;
        _limitPrompt = _fleePrompt = _fleeing = false;
        _reunionStolen = ctx.Bridge.Eval("{Reunion}.thiefcard_selected") is { Exists: true } kept ? kept.AsString() : "";
        _spellSlot = -2;
        _refused.Clear();
        _choicesSaid = "";
        _dialog = null;
        _paused = false;
        _pauseLabels.Clear();
        _pauseClosedAt = DateTime.MinValue;
        ResetBoard();
        _phase = "";
        _spokenThisBattle.Clear();
        _narrator.Reset();
        ctx.Buffers.ClearBattleBuffers();
        base.OnEnter(ctx);
    }

    public override void OnExit(ScreenContext ctx)
    {
        LowerDie(ctx);
        _hold = null;
        base.OnExit(ctx);
    }

    public override void OnPoll(ScreenContext ctx)
    {
        Coins.On = ctx.Bridge.Eval("{Rules}.reunioncoinmode").AsBool();
        _cardRects = ReadCardRects(ctx);
        var paused = PauseMenuOpen(ctx);
        if (_paused && !paused) _pauseClosedAt = DateTime.UtcNow;
        _paused = paused;
        base.OnPoll(ctx);
        _narrator.Poll(ctx);

        // The pause menu (F11) is a screen of its own laid over the battle. The card cursor is
        // frozen beneath it, and must stay silent while the player moves through the options.
        if (_paused)
        {
            foreach (var b in ctx.State.Buttons) _pauseLabels.Add(b.RawLabel);
            _focusKey = "";
            return;
        }

        AnnounceEnemyPreview(ctx);
        AnnounceChoices(ctx);
        AnnounceReunionSteal(ctx);
        if (AnnouncePrompts(ctx)) return;   // a prompt is up: the card cursor is frozen beneath it
        if (AnnounceSpellSlot(ctx)) return;
        if (AnnounceChooser(ctx)) return;

        // Identity uses where a card or dice is going (tx/ty, homex/homey), not where it is:
        // they glide into place, and a position that changes every frame is not a new focus.
        var v = ctx.Bridge.Batch(Combat + ".state", Combat + ".gamepad_dicemode",
                                 Selected + ".name", Selected + ".tx", Selected + ".ty",
                                 Hover + ".basevalue", Hover + ".modifier", Hover + ".homex", Hover + ".homey", Hover + ".id",
                                 Selected + ".skillcard");
        if (v[0].IsError) return;

        var phase = v[0].AsString();
        var playerActing = phase.StartsWith("playerturn", StringComparison.Ordinal) && !_narrator.Ended;
        _phase = phase;
        // The board's snapshot (CombatBoard.cs): read on every poll so a key can speak at once.
        // A new turn starts on the playing row last used; a turn's end puts back what was held.
        PollBoard(ctx, BoardOpen(ctx));
        if (!playerActing) { _focusKey = ""; _refused.Clear(); return; }

        var diceMode = v[1].AsBool();
        var key = diceMode
            ? $"dice:{v[5].Raw}:{v[6].Raw}:{v[7].AsDouble():0},{v[8].AsDouble():0}:{v[9].Raw}"
            : $"card:{v[2].Raw}:{v[3].AsDouble():0},{v[4].AsDouble():0}";

        // Described on every poll, not only when the cursor moves: a read made in one poll is
        // sent ahead with the next poll's (BridgeClient.OpenScope), so by the time the cursor
        // does move everything needed to speak is already here. This is what removed the
        // second of silence after each arrow key.
        var spoken = diceMode ? DiceParts(ctx, out _) : CardParts(ctx, Selected);
        var lines = diceMode ? spoken.Concat(CardParts(ctx, Selected)).ToList() : spoken;
        var (listed, listedAt) = diceMode ? (new List<ListCard>(), -1) : ListCards(ctx);
        if (key == _focusKey) return;

        // The game's cursor moving by itself (a new turn, a used card left behind) is news only
        // while the card row is the one in use and nothing is held; otherwise it is noted quietly.
        if (!diceMode && (_row != Row.Cards || _hold != null)) { _focusKey = key; return; }

        // A panel whose button has the game's focus (gadget, Calculate) was just read as a button.
        // On a plain card a focused button is either a choice laid over the battle or the state
        // of a moment ago (the cursor just left a panel): the card is still news once it is gone.
        if (ctx.State.Focus != null && !diceMode) { if (v[10].AsString().Length > 0) _focusKey = key; return; }

        // After a key press a card is spoken at once. A dice waits one more poll, because the
        // card's live text ("Do 5 damage") is redrawn a frame after the hover moves; anything
        // that moved on its own waits for the stage to settle.
        // E ends the turn, but the phase stays "allocatedice" for two more seconds (measured)
        // while the cards slide away; nothing under the cursor is news during that.
        if (DateTime.UtcNow < _quietUntil) { _pendingKey = key; return; }

        // Enter on a dice plays it, and the card then redraws itself over a few frames (both
        // the old and the new text were once read together): only arrows and Escape leave a
        // card at rest, and only they get the immediate echo in card mode.
        var fromKey = DateTime.UtcNow - _navKeyAt < TimeSpan.FromMilliseconds(700) && (diceMode || _navKey != NavKey.Confirm);
        var ready = fromKey && !diceMode || key == _pendingKey && (fromKey || ctx.Stage.Settled);
        if (!ready) { _pendingKey = key; return; }
        _focusKey = key;

        var text = string.Join(diceMode ? ". " : ", ", spoken);
        var core = text;
        var position = ListPosition(listed.Count, listedAt);
        if (position.Length > 0) text = text.TrimEnd('.', ' ') + ", " + position;
        // Cards are dealt again each turn and land in new places: the same card under a cursor
        // nobody moved is not news, however its position changed, nor once its place in the
        // list is known (heard at a turn's start: the card, then the card again with "1 of 3").
        var repeat = !fromKey && DateTime.UtcNow - _focusSaidAt < TimeSpan.FromSeconds(4)
                     && (string.Equals(text, _focusSaid, StringComparison.OrdinalIgnoreCase)
                         || _focusSaid.StartsWith(core.TrimEnd('.', ' '), StringComparison.OrdinalIgnoreCase));
        // One key press, one reading: a card that slides on after the cursor reached it (the
        // finale's chooser scrolls) changes its key again with the same text.
        if (fromKey && _focusSaidForKey == _navKeyAt && string.Equals(text, _focusSaid, StringComparison.OrdinalIgnoreCase)) repeat = true;
        if (text.Length > 0 && !repeat) ctx.Say(text, interrupt: fromKey);
        _focusSaid = text;
        _focusSaidAt = DateTime.UtcNow;
        _focusSaidForKey = fromKey ? _navKeyAt : default;
        // The card's details, then the rules behind the status icons in its text.
        ctx.FocusItem(diceMode ? lines : lines.Concat(CardText.Keywords(ctx, Selected)));
    }

    /// <summary>
    /// Whether the game has a speech or tutorial box up. Boxes are displayobjects.Textbox
    /// (field "dismissed"): the tutorial keeps its own as TextboxCommand in Tutorial.textboxes
    /// (actualtextbox), everything else lives in the Art.textboxmap string map. Both were
    /// found empty in a battle without speech (so labels such as a burning dice's "Costs 2
    /// health" do not count). HYPOTHESIS: not yet observed while a box was actually open.
    /// </summary>
    private static bool TextboxOpen(ScreenContext ctx)
    {
        var tutorial = ctx.Bridge.Pluck("{Tutorial}.textboxes", "actualtextbox.dismissed");
        if (tutorial != null && tutorial.Any(r => r[0].Exists && !r[0].AsBool())) return true;
        var keys = ctx.Bridge.Request("iter", "{Art}.textboxmap.keys()");
        return keys.Length > 0 && !keys.StartsWith('!');
    }

    private bool _paused;
    private Paragraph? _dialog;
    private DateTime _navKeyAt, _focusSaidAt, _quietUntil, _focusSaidForKey;
    private NavKey _navKey;
    private string _focusSaid = "";

    public override bool OnKey(ScreenContext ctx, NavKey key)
    {
        // Only keys that move the cursor earn an immediate echo. E (end turn) sends the cards
        // sliding away, and each frame of that would otherwise count as a new focus.
        if (key is NavKey.Up or NavKey.Down or NavKey.Left or NavKey.Right or NavKey.Confirm or NavKey.Back) { _navKeyAt = DateTime.UtcNow; _navKey = key; }
        if (key == NavKey.X && ctx.State.Focus == null && !_limitPrompt && !_fleePrompt) _quietUntil = DateTime.UtcNow.AddSeconds(2.5);
        // The board (CombatBoard.cs): rows, the card and dice cursors, holding and playing. In
        // the game's own dice mode, on a panel's buttons and under prompts the keys reach the game.
        if (OnBoardKey(ctx, key)) return true;
        // The finale's chooser has no way back once open (B does nothing there): say what it wants.
        if (key == NavKey.Back && ChoosingFighter(ctx))
            ctx.Say(TextCleanup.JoinSentences(Strings.T("finale.choose"), ChooserText(ctx)), interrupt: true);
        return base.OnKey(ctx, key);
    }

    /// <summary>
    /// Automatic reading skips what the cursor and the narrator already cover: card faces,
    /// floating damage numbers and the health readouts. Dialogue and tutorial prompts stay.
    /// </summary>
    protected override bool ShouldSpeak(ScreenContext ctx, Paragraph p)
    {
        if (_paused) return true;
        if (_narrator.IsStatusLabel(p.Text)) return false;   // "Burn 1" floating over a fighter: the narrator said it
        if (BareNumber().IsMatch(p.Text) || HealthFraction().IsMatch(p.Text)) return false;
        if (HealthLead().IsMatch(p.Text)) return false;   // "15/24 FURY": the health bar and its label
        if (_cardRects.Any(r => r.Contains(p))) return false;
        if (InFleePanel(ctx, p) || InLimitPanel(ctx, p)) return false;
        if (_narrator.FighterNames.Any(n => StageCleaner.Key(n) == p.Key)) return false;
        if (StageCleaner.IsDiceCount(p.Text) || DiceBonusText().IsMatch(p.Text)) return false;

        // The rest of the HUD (fighter names, dice counts, the end-turn and enemy-moves
        // prompts) is redrawn every turn. Once per battle is orientation; every turn is noise.
        if (!_spokenThisBattle.Add(p.Key)) return false;
        // Speech and tutorial lines are sentences; the HUD's own labels are all capitals.
        if (p.Text.Any(char.IsLower)) _dialog = p;
        return true;
    }

    protected override string CursorState(ScreenContext ctx)
    {
        var v = ctx.Bridge.Batch(Combat + ".gamepad_dicemode", Selected + ".name", Selected + ".tx", Selected + ".ty",
                                 Hover + ".basevalue", Hover + ".x", Combat + ".state", Combat + ".gamepad_selectedslot");
        return ctx.State.FocusKey + "|" + string.Join("|", v.Select(x => x.Raw));
    }

    protected override int DeadKeyDelayMs => 300;

    // With a dice or a card held, Enter on a panel plays the pair: "Press Enter to heat ray" would be wrong.
    // In the finale's fighter chooser the card under the cursor already names the fighter and its
    // health; its Select button said it all a second time.
    protected override bool QuietFocus(ScreenContext ctx) => _hold != null || ChoosingFighter(ctx);

    protected override bool ReadColumnAboveTwins => false;

    protected override string DescribeFocusBrief(ScreenContext ctx)
    {
        if (ChoosingFighter(ctx)) return ChooserText(ctx);
        // A menu or panel with the game's focus answers for itself, never the card under it.
        if (ctx.State.Focus != null || _paused) return DescribeFocus(ctx);
        // While somebody is talking the arrows move nothing: say the line again, not a card.
        // (Before the dice are thrown there is no card to act on, so a line on screen is the answer.)
        if (_dialog != null && ctx.Stage.Current.Any(p => p.Key == _dialog.Key)
            && (!_phase.EndsWith("allocatedice", StringComparison.Ordinal) || TextboxOpen(ctx))) return _dialog.Text;
        if (!_phase.StartsWith("playerturn", StringComparison.Ordinal)) return "";
        if (_limitPrompt || _fleePrompt) return DescribeFocus(ctx);
        return ctx.Bridge.Eval(Combat + ".gamepad_dicemode").AsBool() ? string.Join(". ", DiceParts(ctx, out _)) : DescribeSelectedCard(ctx, brief: true);
    }

    /// <summary>
    /// Battle panels with real buttons (the Robot's Calculate and jackpot prizes, the Witch's
    /// spell slots...) print what a button does right under its caption, inside the area of
    /// a card, where the automatic reading is muted. Read it with the button.
    /// </summary>
    private static string ButtonDetail(ScreenContext ctx, NavButton focus)
    {
        var labels = new HashSet<string>(ctx.State.Buttons.Select(b => StageCleaner.Key(b.Label)));
        var next = ctx.State.Buttons.Where(b => b.Y > focus.Y + 60 && Math.Abs(b.X - focus.X) < 500).Select(b => b.Y).DefaultIfEmpty(focus.Y + 330).Min();
        var lines = ctx.Stage.Current.Where(p => p.Y > focus.Y + 20 && p.Y < next - 60 && Math.Abs(p.X - focus.X) < 500 && !labels.Contains(p.Key))
                       .Select(p => p.Text);
        return string.Join(". ", lines);
    }

    /// <summary>The pause menu (F11) is a layer over the battle with buttons of its own.</summary>
    private static bool PauseMenuOpen(ScreenContext ctx) => ctx.Bridge.Eval("{states.Settings}.screens.length").AsInt() > 0;

    private string _choicesSaid = "";
    private readonly HashSet<string> _pauseLabels = new();
    private DateTime _pauseClosedAt = DateTime.MinValue;

    /// <summary>
    /// A set of buttons appearing mid-battle is a choice the player has to notice: the Robot's
    /// jackpot. Not the pause menu's own buttons, which the game keeps registered for a
    /// moment after Continue closes it (heard as "Choose a prize: Continue, Options...").
    /// </summary>
    private void AnnounceChoices(ScreenContext ctx)
    {
        if (PauseMenuOpen(ctx) || DateTime.UtcNow - _pauseClosedAt < TimeSpan.FromSeconds(1.5)) return;
        var choices = ctx.State.Buttons.Where(b => b.RawLabel != "Calculate" && !_pauseLabels.Contains(b.RawLabel)).GroupBy(b => b.RawLabel).Select(g => g.First()).ToList();
        var key = string.Join("|", choices.Select(b => b.RawLabel));
        if (key == _choicesSaid) return;
        _choicesSaid = key;
        if (choices.Count >= 2)
            ctx.SayEvent(Strings.T("battle.choices", string.Join(", ", choices.Select(b => b.Label))));
    }

    public override string DescribeFocus(ScreenContext ctx)
    {
        // The Robot's "request" panel (episode You Choose, You Lose): six buttons showing dice
        // faces, all labelled "dicebutton", laid out 1 2 / 3 4 / 5 6 (observed).
        if (ctx.State.Focus is { RawLabel: "dicebutton" } wanted)
        {
            var faces = ctx.State.Buttons.Where(b => b.RawLabel == "dicebutton").ToList();
            var value = faces.FindIndex(b => Math.Abs(b.X - wanted.X) < 1 && Math.Abs(b.Y - wanted.Y) < 1) + 1;
            return Strings.T("robot.request", value);
        }

        // The finale's fighter chooser: a "Choose" button under each contestant's name and health.
        // (Only the focused one is registered as a button; the caption is drawn under every fighter.)
        if (ctx.State.Focus is { } choose && !PauseMenuOpen(ctx)
            && ctx.Stage.Current.Count(p => p.Key == StageCleaner.Key(choose.Label)) > 1)
        {
            var labels = new HashSet<string>(ctx.State.Buttons.Select(b => StageCleaner.Key(b.Label)));
            var column = ctx.Stage.Current.Where(p => Math.Abs(p.X - choose.X) < 330 && p.Y > 500 && p.Y < 1500 && !labels.Contains(p.Key)).Select(p => p.Text);
            return TextCleanup.JoinSentences(string.Join(", ", column), base.DescribeFocus(ctx));
        }

        if (ctx.State.Focus != null)
        {
            if (PauseMenuOpen(ctx)) return base.DescribeFocus(ctx);
            var button = TextCleanup.JoinSentences(base.DescribeFocus(ctx), ButtonDetail(ctx, ctx.State.Focus));
            // "Shocked?" puts an Unshock button on the card: which card it frees is not in its caption.
            var shock = ctx.Bridge.Batch(Selected + ".shockedsetting", Selected + ".shockedtype");
            return shock[0].AsInt() > 0 && shock[1].AsString() == "SKILL" ? CardText.Name(ctx, Selected) + ". " + button : button;
        }
        if (_limitPrompt) return DescribeLimitPrompt(ctx);
        if (_spellSlot != -2) return Strings.T("witch.choose_slot", DescribeSpellSlot(ctx, _spellSlot));
        if (_fleePrompt) return Strings.T("flee.prompt");
        var diceMode = ctx.Bridge.Eval(Combat + ".gamepad_dicemode").AsBool();
        var text = diceMode
            ? string.Join(". ", DiceParts(ctx, out _)) + ". " + DescribeSelectedCard(ctx, brief: false)
            : DescribeSelectedCard(ctx, brief: false);
        return text.Trim(' ', '.').Length == 0 ? Strings.T("nothing.focus") : text;
    }

    private static List<Rect> ReadCardRects(ScreenContext ctx)
    {
        var rects = new List<Rect>();
        foreach (var owner in new[] { "{Game}.player.equipment", "{Game}.monster.equipment" })
        {
            var rows = ctx.Bridge.Pluck(owner, "x", "y", "width", "height");
            if (rows == null) continue;
            rects.AddRange(rows.Where(r => r[0].Exists).Select(r => new Rect(r[0].AsDouble(), r[1].AsDouble(), r[2].AsDouble(), r[3].AsDouble())));
        }
        // A dice draws its own labels ("Cost 2 health" on a burning one, Dice.draw): the dice row says them.
        var dice = ctx.Bridge.Pluck("{Game}.player.dicepool", "x", "y");
        if (dice != null) rects.AddRange(dice.Where(r => r[0].Exists).Select(r => new Rect(r[0].AsDouble(), r[1].AsDouble(), 242, 262)));
        return rects;
    }

    /// <summary>F5: every dice you hold and every card on both sides.</summary>
    public override string DescribeContext(ScreenContext ctx)
    {
        var parts = new List<string>();
        var both = _narrator.DescribeBoth();
        if (both.Length > 0) parts.Add(both.TrimEnd('.'));
        var dice = ctx.Bridge.Pluck("{Game}.player.dicepool", "basevalue", "modifier", "assigned.name");
        if (dice != null)
        {
            var free = dice.Where(d => d[0].Exists && !d[2].Exists).Select(d => Coins.Value(d[0].AsInt() + d[1].AsInt())).ToList();
            parts.Add(free.Count == 0 ? Strings.T(Coins.On ? "coins.none" : "dice.none")
                                      : Strings.T(Coins.On ? "coins.list" : "dice.list", string.Join(", ", free)));
        }
        var skill = DescribeSkillPanel(ctx);
        if (skill.Length > 0) parts.Add(skill);
        foreach (var (owner, label) in new[] { ("{Game}.player.equipment", "cards.yours"), ("{Game}.monster.equipment", "cards.enemy") })
        {
            var rows = ctx.Bridge.Pluck(owner, "name", "ready", "availablethisturn", "skillcard", "ty", "show");
            if (rows == null || rows.Count == 0) continue;
            if (owner.Contains("player") && ctx.Bridge.Eval("{Game}.player.layout").TypeName == "DECK")
            {
                // The Jester: only the hand, then what the deck panel shows.
                rows = rows.Where(r => r[1].AsBool(true) && r[5].AsBool(true) && r[4].AsDouble() > -200 && r[4].AsDouble() < 2100).ToList();
                parts.Add(DescribeDeck(ctx, rows.Where(r => r[3].AsString().Length == 0).Select(r => r[0].AsString()).ToList()));
            }
            var stolenName = ctx.Bridge.Eval("{Game}.player.stolencard.name");
            var names = rows.Where(r => r[0].Exists).Select(r => (r[3].AsString() == "stolencard"
                    ? Strings.T("card.stolen") + (stolenName.Exists ? " " + ctx.Translate(stolenName.AsString()) : "")
                    : r[3].AsString() == "switchfighter" ? Strings.T("panel.switch") : CardText.DecorateName(ctx, r[0].AsString(), ""))
                + (r[1].AsBool(true) && r[2].AsBool(true) ? "" : " (" + Strings.T("card.unavailable") + ")"));
            parts.Add(Strings.T(label, string.Join(", ", names)));
        }
        return parts.Count == 0 ? base.DescribeContext(ctx) : string.Join(". ", parts);
    }

    public override string DescribeStatus(ScreenContext ctx, StatusKind kind) => kind switch
    {
        StatusKind.Dice => _narrator.DescribeDice(),
        StatusKind.Enemies => _narrator.DescribeEnemyHealth(),
        _ => _narrator.DescribeHealth() is { Length: > 0 } health ? health : base.DescribeStatus(ctx, kind),
    };

    public override IEnumerable<string> Help => new[] { Strings.T("help.combat.play"), Strings.T("help.combat"), Strings.T("help.combat.special") }.Concat(base.Help);
}
