namespace DiceyA11y.Screens;

public static partial class StageCleaner
{
    /// <summary>
    /// How the game's own text words a few things, per language. Every entry was read from
    /// data/text/locale/&lt;code&gt;/*.csv (game 2026-12): the words that follow "[heart]5",
    /// "[gold]5" and the damage amount after "[fire]", across all of each language's cells.
    /// `--textaudit` re-checks them against the game's text.
    /// </summary>
    private sealed record Wording
    {
        /// <summary>
        /// Text right after (or right before) "[heart]5" that already names the unit, so the
        /// mod adds none: lower case, matched as a prefix ("здоровь" covers здоровья and
        /// здоровье). The mod's own unit words (icon.heart) count too.
        /// </summary>
        public string[] Health { get; init; } = [];
        public string[] Gold { get; init; } = [];
        public string[] Star { get; init; } = [];

        /// <summary>
        /// Abbreviations a screen reader spells out letter by letter, as the game writes them
        /// after an amount ("[heart]2 PV", "8 PS", "[gold]12 PO"): regex alternatives, matched
        /// whatever the case, and said as the mod's own "2 points de vie". Japanese and Korean
        /// write HP themselves and a reader says it as they do, so they have none.
        /// </summary>
        public string HealthShort { get; init; } = "";
        public string GoldShort { get; init; } = "";

        /// <summary>
        /// The word for damage after an element icon's amount: "[fire]5 dégâts", "[fire][]5ダメージ".
        /// A regex; the mod's damage.&lt;element&gt; line is put in its place, with the game's word as {0}.
        /// </summary>
        public string Damage { get; init; } = "";

        /// <summary>The same, where the language puts it before the icon: "Zadaj obrażenia [fire]5".</summary>
        public string DamageFirst { get; init; } = "";

        /// <summary>Damage abbreviations and the word said for them ("[fire]6 dmg"), matched whole and case-sensitively.</summary>
        public (string Short, string Word)[] Shorthand { get; init; } = [];

        /// <summary>The battle HUD's "TURN" (strings.csv "TURN"), drawn as "TURN 4".</summary>
        public string Turn { get; init; } = "TURN";
    }

    private static readonly Dictionary<string, Wording> Wordings = new()
    {
        ["en"] = new() { Health = ["health", "hp", "max health", "max hp"], Gold = ["gold"], Star = ["xp", "exp", "experience"],
                         HealthShort = "hp", Damage = @"damage\b", Shorthand = [("dmg", "damage")], Turn = "TURN" },
        // "PS" is the Spanish game's abbreviation of "puntos de salud", its HP.
        ["es"] = new() { Health = ["ps", "de salud", "salud", "de vida", "vida"], Gold = ["de oro", "oro"], Star = ["exp", "de experiencia", "experiencia"],
                         HealthShort = "ps", Damage = @"daño\b", Turn = "TURNO" },
        ["ar"] = new() { Health = ["صحة", "الصحة", "من الصحة", "من صحة", "من أقصى", "أقصى صحة"], Gold = ["ذهب", "من الذهب"], Star = ["خبرة", "من الخبرة"],
                         Damage = @"(?:ضرر|أذى)(?!\p{L})", Turn = "الدور" },
        ["br"] = new() { Health = ["pv", "de pv", "de vida", "vida"], Gold = ["peça", "de ouro", "ouro"], Star = ["exp", "de experiência", "experiência"],
                         HealthShort = "pv", Damage = @"dano\b", Shorthand = [("dan", "dano")], Turn = "RODADA" },
        ["ca"] = new() { Health = ["pv", "de vida", "vida"], Gold = ["d'or"], Star = ["exp", "d'experiència", "experiència"],
                         HealthShort = "pv", Damage = @"mal\b", Turn = "TORN" },
        ["cy"] = new() { Health = ["hp", "iechyd"], Gold = ["aur"], Star = ["exp", "profiad"],
                         HealthShort = "hp", Damage = @"niwed\b", Shorthand = [("dmg", "niwed")], Turn = "TRO" },
        ["de"] = new() { Health = ["gesundheit", "hp", "maximale gesundheit", "maximale hp"], Gold = ["gold"], Star = ["xp", "ep", "erfahrung"],
                         HealthShort = "hp", Damage = @"schaden\b", Turn = "RUNDE" },
        // PV = points de vie, PO = pièces d'or.
        ["fr"] = new() { Health = ["pv", "santé", "max santé", "points de santé", "points de vie"], Gold = ["po", "pièce"], Star = ["xp", "exp", "expérience", "points d'expérience"],
                         HealthShort = "pv", GoldShort = "po", Damage = @"dégâts?\b", Turn = "TOUR" },
        // The Irish text keeps one English "health" and the English "dmg".
        ["ie"] = new() { Health = ["hp", "sláinte", "shláinte", "den tsláinte", "den hp", "ón uas", "health"], Gold = ["ór"], Star = ["exp", "taithí"],
                         HealthShort = "hp", Damage = @"damáiste\b", Shorthand = [("dmg", "damáiste")], Turn = "SEAL" },
        ["it"] = new() { Health = ["pv", "salute", "di salute"], Gold = ["oro", "monet"], Star = ["esp", "exp", "punti esperienza", "esperienza"],
                         HealthShort = "pv", Damage = @"dann[io]\b", Turn = "TURNO" },
        ["ja"] = new() { Health = ["hp"], Gold = ["ゴールド"], Star = ["経験値"], Damage = "ダメージ", Turn = "ターン" },
        // 공격 (attack) is the damage word of the short cards: "[fire]4 공격[;] +[fire]2 발화".
        ["ko"] = new() { Health = ["hp", "체력", "최대 체력"], Gold = ["골드"], Star = ["경험치"], Damage = "피해|공격", Turn = "턴" },
        ["nl"] = new() { Health = ["hp", "energie", "max energie", "max hp"], Gold = ["goud"], Star = ["exp", "ervaring"],
                         HealthShort = "hp", Damage = @"schade\b", Shorthand = [("sch", "schade")], Turn = "BEURT" },
        // PZ = punkty zdrowia. Polish names the damage before the amount: "Zadaj obrażenia [fire]5", "Obr. [fire]6"
        // (and after it in short cards: "[ice]4 obr[;]"). Silesian borrows that "obr" too.
        ["pl"] = new() { Health = ["pz", "zdrow", "maksymaln"], Gold = ["złot"], Star = ["pd", "doświadcz"],
                         HealthShort = "pz|hp", Damage = @"obraże(?:ń|nia)\b", DamageFirst = @"obrażenia\b",
                         Shorthand = [("Obr.", "Obrażenia"), ("obr.", "obrażenia"), ("obr", "obrażenia")], Turn = "TURA" },
        ["pt"] = new() { Health = ["hp", "de vida", "vida"], Gold = ["peça", "de ouro", "ouro"], Star = ["exp", "de experiência", "experiência"],
                         HealthShort = "hp", Damage = @"dano\b", Turn = "TURNO" },
        ["ru"] = new() { Health = ["здоровь", "макс", "от запаса здоровья"], Gold = ["золот"], Star = ["опыт"], Damage = @"урона?\b", Turn = "ХОД" },
        // 点 is the counter ("5点生命", "5点最大生命", "5点伤害"): with it the game names what is counted.
        ["sc"] = new() { Health = ["点", "生命"], Gold = ["金币"], Star = ["经验"], Damage = "伤害", Turn = "回合" },
        ["sz"] = new() { Health = ["pz", "hp", "zdrowi", "maksimum"], Gold = ["złot", "złociŏk", "goldu"], Star = ["pd", "doświadcz"],
                         HealthShort = "pz|hp", Damage = @"krziwd[ya]?\b", DamageFirst = @"krziwdy\b",
                         Shorthand = [("krz.", "krziwd"), ("Krziw.", "Krziwdy"), ("krziw.", "krziwdy"), ("obr", "krziwdy")], Turn = "TURA" },
        ["tc"] = new() { Health = ["點", "生命", "的最大血量"], Gold = ["金幣"], Star = ["經驗"], Damage = "傷害", Turn = "回合" },
        // "hp'yi" keeps its suffix: the abbreviation is only said in full when nothing is attached.
        ["tr"] = new() { Health = ["hp", "sağlık", "sağlığ", "maks"], Gold = ["altın"], Star = ["dp", "deneyim"],
                         HealthShort = "hp", Damage = @"hasar\b", Turn = "TUR" },
    };
}
