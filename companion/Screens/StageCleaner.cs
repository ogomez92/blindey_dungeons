using System.Text.RegularExpressions;
using DiceyA11y.Core;

namespace DiceyA11y.Screens;

/// <summary>
/// Cleans text read from the game's stage for speech. This text is already localized and
/// written for the screen, so it carries the game's inline markup (observed in a live run):
///
///   [force_ltr] [rtl] [/rtl] [force_shaping]      layout directives
///   [yellow] [gray] [white] []                    colour on / colour off
///   [90%] [150%]                                  size
///   [sword] [dice] [d6] ...                       icons (data/text/symbols.csv)
///   [a_button] [x_button] ...                     gamepad glyphs in prompts
///   [lang/lang_ko] ...                            language names drawn as images
///
/// Icons are dropped rather than named: on screen they sit next to the word they
/// illustrate ("Hace [sword]5 de daño"), so naming them would say it twice.
/// Gamepad glyphs become the keyboard key the mod binds to that button, and tutorial lines
/// that teach the stick are reworded to the arrow keys - the player has no gamepad.
///
/// The rules that depend on the game's own wording (units, abbreviations, the damage word)
/// read it per language from <see cref="Wordings"/> (StageCleaner.Wording.cs).
/// </summary>
public static partial class StageCleaner
{
    /// <summary>What the game writes as an amount: a number, a placeholder of card text, the dice icon.</summary>
    private const string Amount = @"(?:\d+|<[a-z0-9_:]+>|\[d6\]|%\w+%)";

    [GeneratedRegex(@"\[dice\]\s*x\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DiceCount();

    /// <summary>Icons that stand in for a word: "[gold]12" is how the game writes "12 gold".</summary>
    [GeneratedRegex(@"\[(gold|star|heart)\]\s*(?:\[\])?\s*(\d+)(?!\d*\s*/)", RegexOptions.IgnoreCase)]
    private static partial Regex CountedIcon();

    [GeneratedRegex(@"\[([a-z])_button\]", RegexOptions.IgnoreCase)]
    private static partial Regex FaceButton();

    /// <summary>
    /// The title's "(Esc) Options" hint, the one keyboard key the game names. The mod makes
    /// Escape the B button, so the key that opens the options is the one bound to Start.
    /// Seen across the locales: (Esc), (ESC), (esc), (Échap.), （Esc）, (Esc键), （Esc鍵）.
    /// </summary>
    [GeneratedRegex(@"[(（]\s*(?:esc|échap)[^()（）]{0,4}[)）]", RegexOptions.IgnoreCase)]
    private static partial Regex EscapeHint();

    [GeneratedRegex(@"\[lang/lang_([a-z]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageImage();

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex AnyTag();

    /// <summary>A tag the text never closes ("...passage.[quote" in the French data).</summary>
    [GeneratedRegex(@"\[[a-z_]+$", RegexOptions.IgnoreCase)]
    private static partial Regex OpenTag();

    /// <summary>Card text's placeholders: &lt;d6&gt;, &lt;double&gt;, and the scripted &lt;var:bopcount&gt;.</summary>
    [GeneratedRegex(@"<([a-z0-9_:]+)>", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    /// <summary>The word before an icon, past a sign: "Max Health +[heart]5", "生命≤[heart]6".</summary>
    [GeneratedRegex(@"\p{L}+(?=[\s+\-−≤≥<>=:]*$)")]
    private static partial Regex LastWord();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\s+([,.;:!?])")]
    private static partial Regex SpaceBeforePunctuation();

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ko"] = "한국어", ["sc"] = "简体中文", ["tc"] = "繁體中文", ["ja"] = "日本語", ["ar"] = "العربية",
    };

    /// <summary>Glyph names other than the face buttons, as they appear in prompts.</summary>
    private static readonly Dictionary<string, string> OtherGlyphs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["start_button"] = "key.Start", ["back_button"] = "key.Back", ["select_button"] = "key.Back",
        ["lb_button"] = "key.LeftShoulder", ["rb_button"] = "key.RightShoulder",
        ["l_button"] = "key.LeftShoulder", ["r_button"] = "key.RightShoulder",
        ["left_stick"] = "key.arrows", ["dpad"] = "key.arrows",
    };

    /// <summary>
    /// Per-language rewording of instructions that name gamepad hardware, for keyboard players
    /// (on a controller the game's own words are right). Besides en and es, the phrase is the
    /// one the game's tutorial wraps in [yellow] in data/text/locale/*/cutscenes.csv ("Use the
    /// [yellow]Left Stick[] to walk to the chest!"), where the article is outside the tag.
    /// </summary>
    private static readonly (string Language, Regex Pattern, string KeyString)[] HardwareWording =
        new (string, string)[]
        {
            ("es", @"\bla\s+palanca\s+izquierda\b"), ("es", @"\bel\s+stick\s+izquierdo\b"),
            ("en", @"\bthe\s+left\s+stick\b"), ("en", @"\bleft\s+stick\b"),
            ("ar", "العصا اليسرى"), ("br", @"\bcontrole\s+esquerdo\b"), ("ca", @"\bpalanca\s+esquerra\b"),
            ("cy", @"\bFfon\s+Chwith\b"), ("de", @"\blinke[nrm]?\s+Stick\b"), ("fr", @"\bstick\s+gauche\b"),
            ("ie", @"\bMaide\s+Clé\b"), ("it", @"\bstick\s+sinistro\b"), ("ja", "Lスティック"), ("ko", "L 스틱"),
            ("nl", @"\blinkerstick\b"), ("pl", @"\blew(?:ego|y|ym)\s+drążk(?:a|iem|u)?\b"), ("sz", @"\blew(?:ego|y|ym)\s+drążk(?:a|iem|u)?\b"),
            ("pt", @"\bmanípulo\s+esquerdo\b"), ("ru", @"Левы[йм][\s_]+мини-джойстик(?:ом)?"),
            ("sc", "L摇杆"), ("tc", "L操控搖桿"), ("tr", @"\bSol\s+Çubuğu?\b"),
        }.Select(w => (w.Item1, new Regex(w.Item2, RegexOptions.IgnoreCase), "key.arrows")).ToArray();

    public static string Language { get; set; } = "en";

    public static string Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Replace('\n', ' ').Replace('\r', ' ').Replace('|', ' ');
        var rules = RulesFor(Language);

        foreach (var (pattern, word) in rules.Shorthand) s = pattern.Replace(s, word);
        // "[heart]2 PV", "8 PS", "[gold]12 PO": the mod's own "2 points de vie" instead of letters.
        if (rules.UnitShort != null)
            s = rules.UnitShort.Replace(s, m => " " + Strings.T(m.Groups["gold"].Success ? "icon.gold" : "icon.heart", m.Groups["n"].Value) + " ");
        s = DiceCount().Replace(s, m => " " + Strings.T("dice.count", m.Groups[1].Value) + " ");
        s = CountedIcon().Replace(s, m =>
        {
            // "Cost: [gold]2 gold" names the unit itself, and so does "Ukradnij złoto [gold]1";
            // "[gold]61" on its own does not.
            var icon = m.Groups[1].Value.ToLowerInvariant();
            var after = AnyTag().Replace(s.Substring(m.Index + m.Length, Math.Min(40, s.Length - m.Index - m.Length)), "").TrimStart().ToLowerInvariant();
            var before = LastWord().Match(AnyTag().Replace(s[..m.Index], "").ToLowerInvariant()).Value;
            return " " + (rules.NamesUnit(icon, after, before) ? m.Groups[2].Value : Strings.T("icon." + icon, m.Groups[2].Value)) + " ";
        });
        // [l_button] and [r_button] are the shoulders, not face buttons (the tutorial's
        // "Press [r_button] to use Fury" once came out as "key.R").
        s = FaceButton().Replace(s, m => m.Groups[1].Value.ToUpperInvariant() switch
        {
            "L" => " " + Strings.T("key.LeftShoulder") + " ",
            "R" => " " + Strings.T("key.RightShoulder") + " ",
            var face => Strings.Has("key." + face) ? " " + Strings.T("key." + face) + " " : m.Value,
        });
        s = EscapeHint().Replace(s, " " + Strings.T("key.Start") + " ");
        s = LanguageImage().Replace(s, m => LanguageNames.TryGetValue(m.Groups[1].Value, out var n) ? n : m.Groups[1].Value);
        // An element icon by a damage amount is the only place the element is stated: "Deal
        // [fire]5 damage", "[fire]5 dégâts", "Zadaj obrażenia [fire]5". Elsewhere the icon repeats
        // a word ("Burn [fire]1 dice"). damage.<element> is said in place of the game's own damage
        // word, which it gets as {0}, so its case and number stay the game's ("5 урона огнём").
        if (rules.DamageFirst != null)
            s = rules.DamageFirst.Replace(s, m => Strings.T("damage." + m.Groups["e"].Value.ToLowerInvariant(), m.Groups["w"].Value) + " ");
        if (rules.DamageAfter != null)
            s = rules.DamageAfter.Replace(s, m =>
            {
                var said = Strings.T("damage." + m.Groups["e"].Value.ToLowerInvariant(), m.Groups["w"].Value);
                // "Déan [fire]8 damáiste tine" already says it: only the icon goes.
                var named = s.AsSpan(m.Groups["w"].Index).StartsWith(said, StringComparison.OrdinalIgnoreCase);
                return m.Groups["pre"].Value + m.Groups["gap"].Value + (named ? m.Groups["w"].Value : said);
            });
        s = s.Replace("[comma]", ",", StringComparison.OrdinalIgnoreCase).Replace("[;]", ",");   // the game's escape for a literal comma
        s = s.Replace("[d6]", " " + Strings.T("dice.value") + " ", StringComparison.OrdinalIgnoreCase);
        // Card text read from game state still has its placeholders: <d6>, <double>, <myshield>...
        // A scripted one names its value after the colon: <var:bopcount>.
        s = Placeholder().Replace(s, m =>
        {
            var name = m.Groups[1].Value.ToLowerInvariant();
            name = name[(name.LastIndexOf(':') + 1)..];
            return " " + (Strings.Has("var." + name) ? Strings.T("var." + name) : name) + " ";
        });

        s = AnyTag().Replace(s, m =>
        {
            var key = m.Value[1..^1];
            return OtherGlyphs.TryGetValue(key, out var k) ? " " + Strings.T(k) + " " : " ";
        });
        s = OpenTag().Replace(s, "");

        if (!Strings.PadMode)
            foreach (var (language, pattern, keyString) in HardwareWording)
                if (Language.StartsWith(language, StringComparison.OrdinalIgnoreCase))
                    s = pattern.Replace(s, Strings.T(keyString));

        // The language list writes "(Chino_simplificado)": underscores are layout glue.
        s = s.Replace('_', ' ');
        s = Spaces().Replace(s, " ");
        s = SpaceBeforePunctuation().Replace(s, "$1");
        while (s.Contains(",,")) s = s.Replace(",,", ",");
        s = s.Replace(".,", ",");   // "máx.[;]" -> "máx.," reads as a stumble
        return s.Trim();
    }

    /// <summary>Comparison key: what two pieces of text have in common regardless of case and markup.</summary>
    public static string Key(string cleaned) => cleaned.Trim().ToUpperInvariant();

    /// <summary>
    /// The battle HUD's "3 dice" beside a fighter's name, once cleaned: the game draws "[dice]x3"
    /// and <see cref="Clean"/> says it with the mod's own dice.count, in any language.
    /// </summary>
    public static bool IsDiceCount(string cleaned)
    {
        var line = Strings.T("dice.count", "\u0001");
        Regex? pattern;
        lock (DiceCountPatterns)
            if (!DiceCountPatterns.TryGetValue(line, out pattern))
                DiceCountPatterns[line] = pattern = new Regex(
                    "^" + Regex.Escape(line).Replace("\u0001", @"\d+").Replace(@"\ ", @"\s*") + "$", RegexOptions.IgnoreCase);
        return pattern.IsMatch(cleaned.Trim());
    }

    /// <summary>The HUD's "TURN 4" at the top left of a battle, in the game's language (or English).</summary>
    public static bool IsTurnLabel(string cleaned) => RulesFor(Language).Turn.IsMatch(cleaned.Trim());

    private static readonly Dictionary<string, Regex> DiceCountPatterns = new();

    /// <summary>A language's <see cref="Wording"/> made into the regexes <see cref="Clean"/> runs.</summary>
    private sealed class Rules
    {
        public required Wording Words { get; init; }
        public required (Regex Pattern, string Word)[] Shorthand { get; init; }
        public Regex? UnitShort { get; init; }
        public Regex? DamageAfter { get; init; }
        public Regex? DamageFirst { get; init; }
        public required Regex Turn { get; init; }

        /// <summary>Whether the game's text names the unit of "[heart]5" itself, right after it or right before.</summary>
        public bool NamesUnit(string icon, string after, string before)
        {
            var words = icon switch { "gold" => Words.Gold, "star" => Words.Star, _ => Words.Health };
            // The mod's own unit words count too: "points de vie" from "{0} points de vie".
            var own = Strings.T("icon." + icon, "").Trim().ToLowerInvariant();
            return words.Append(own).Any(w => w.Length > 0 &&
                (after.StartsWith(w, StringComparison.Ordinal) || (!w.Contains(' ') && before.Length > 0 && before.StartsWith(w, StringComparison.Ordinal))));
        }
    }

    private static readonly Dictionary<string, Rules> CompiledRules = new();

    private static Rules RulesFor(string language)
    {
        var code = language.Length >= 2 ? language[..2].ToLowerInvariant() : "en";
        lock (CompiledRules)
        {
            if (CompiledRules.TryGetValue(code, out var known)) return known;
            var w = Wordings.TryGetValue(code, out var found) ? found : Wordings["en"];
            const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            const string Element = @"\[(?<e>fire|ice|shock|poison)\]";

            var units = new List<string>();
            if (w.HealthShort.Length > 0) units.Add($"(?<heart>{w.HealthShort})");
            if (w.GoldShort.Length > 0) units.Add($"(?<gold>{w.GoldShort})");
            var turn = Regex.Escape(w.Turn) + "|turn";
            return CompiledRules[code] = new Rules
            {
                Words = w,
                Shorthand = w.Shorthand.Select(x => (new Regex(@"(?<!\p{L})" + Regex.Escape(x.Short) + (char.IsLetter(x.Short[^1]) ? @"(?!\p{L})" : "")), x.Word)).ToArray(),
                // "de": the Portuguese "[heart]2 de pv"; the icon may follow the amount: "-5[heart] PV".
                UnitShort = units.Count == 0 ? null : new Regex(
                    $@"(?:\[(?:heart|heal|gold)\]\s*(?:\[\])?\s*)?(?<n>{Amount})\s*(?:\[(?:heart|heal|gold)?\]\s*)*(?:de\s+)?(?:{string.Join("|", units)})(?![\p{{L}}'’])", Options),
                // The amount may be missing ("[fire]niwed o 4", Welsh) or come before the icon
                // ("Incasseer 7[fire] schade", Dutch); the glue between amount and word is the "de"
                // of "5 de daño", the 点 of "5点伤害", the 与 of "6与ダメージ".
                DamageAfter = w.Damage.Length == 0 ? null : new Regex(
                    $@"(?:{Element}(?<pre>(?:\[\]\s*)*(?:{Amount}\s*(?:\[\]\s*)*)?(?:de\s+|点|點|与)?)|(?<pre>{Amount}\s*){Element}(?<gap>\s*))(?<w>{w.Damage})", Options),
                DamageFirst = w.DamageFirst.Length == 0 ? null : new Regex($@"(?<w>{w.DamageFirst})\s*{Element}", Options),
                Turn = new Regex($@"^(?:(?:{turn})\s*\d+|\d+\s*(?:{turn}))$", Options),
            };
        }
    }
}
