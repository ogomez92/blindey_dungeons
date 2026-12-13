using System.Text;
using System.Text.RegularExpressions;
using DiceyA11y.Core;

namespace DiceyA11y.Screens;

/// <summary>
/// Developer check of <see cref="StageCleaner"/> against the game's own text, in every language
/// the game ships: <c>DiceyA11y.exe --textaudit "&lt;game folder&gt;" [--examples N]</c>. Every text
/// cell of data/text/locale/&lt;code&gt;/*.csv (English: their source column) is cleaned with
/// that language set, as the mod would speak it, and what looks wrong is counted:
///
///   markup        [ ] &lt; &gt; left in what is spoken
///   raw key       a mod key spoken as is ("damage.fire")
///   unit twice    the mod named a unit the game names too ("2 points de vie PV")
///   abbreviation  a unit abbreviation after a number, spelled out letter by letter ("2 PV");
///                 not counted in Japanese and Korean, which write and say HP
///   element lost  the English says "[fire]5 damage", the translation has the icon, and the
///                 spoken line never says fire
///   mod English   an English line of the mod in another language
///   placeholder   a &lt;placeholder&gt; with no spoken name of the mod (said as its raw name)
///   word twice    the same word twice in a row that the game's text does not have
///
/// Each cell is cleaned twice: as written (card text read from game state) and as the card
/// panel draws it, placeholders filled with a value ("Deal [fire]4[] damage").
/// <c>--show &lt;regex&gt;</c> also prints, per language, the lines whose game text matches.
/// </summary>
public static partial class TextAudit
{
    private sealed record Cell(string File, string Source, string Text);

    private static readonly string[] Kinds =
        { "markup", "raw key", "unit twice", "abbreviation", "element lost", "mod English", "placeholder", "word twice" };

    /// <summary>Dialogue portraits, not text: the game strips them.</summary>
    private static readonly HashSet<string> Emotions = new(StringComparer.OrdinalIgnoreCase)
        { "sly", "thinking", "normal", "angry", "confused", "happy", "sad", "shocked", "surprised" };

    /// <summary>The mod lines StageCleaner can speak: an English one in another language is a leak.</summary>
    private static readonly string[] CleanerKeys =
    {
        "dice.count", "dice.value", "icon.gold", "icon.star", "icon.heart",
        "damage.fire", "damage.ice", "damage.shock", "damage.poison",
        "key.A", "key.B", "key.X", "key.Y", "key.Start", "key.Back", "key.LeftShoulder", "key.RightShoulder", "key.arrows",
        "var.d6", "var.double", "var.triple", "var.quadruple", "var.quintuple", "var.myshield", "var.timesused", "var.gold", "var.charge",
    };

    [GeneratedRegex(@"\{([A-Za-z_0-9]+)\}|%[A-Za-z_]+%")]
    private static partial Regex RuntimeValue();

    [GeneratedRegex(@"^\s*[\p{L}_]+>")]
    private static partial Regex Speaker();

    [GeneratedRegex(@"<([A-Za-z_0-9:]+)>")]
    private static partial Regex AnyPlaceholder();

    [GeneratedRegex(@"(?<![\p{L}.])(?:key|var|damage|icon|unit|dice|card|battle|mod)\.[A-Za-z]")]
    private static partial Regex RawKey();

    [GeneratedRegex(@"\[(gold|heart|star)\]\s*(?:\[\])?\s*(\d+)(?!\d*\s*/)", RegexOptions.IgnoreCase)]
    private static partial Regex CountedIcon();

    /// <summary>"[fire]5 damage" in the English source, the phrase whose element only the icon states.</summary>
    [GeneratedRegex(@"\[(fire|ice|shock|poison)\](?:\[\])?\s*(?:\d+|<[A-Za-z_0-9:]+>|\[d6\]|%\w+%|\{\w+\})\s*(?:\[\])?\s*(?:damage|dmg)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EnglishElementDamage();

    /// <summary>The unit abbreviations the game's text uses (HP, PS, PV, PZ, PO), after an amount.</summary>
    [GeneratedRegex(@"\d\s*(?:de\s+)?(?:HP|PV|PS|PZ|PO|hp|pv|ps|pz)(?![\p{L}'’])")]
    private static partial Regex AbbreviationAfterNumber();

    [GeneratedRegex(@"^(?:HP|PV|PS|PZ|PO|hp|pv|ps|pz)$")]
    private static partial Regex Abbreviation();

    /// <summary>Markup: a tag, a placeholder, a cutscene speaker ("WARRIOR>"); not the "&gt;=" of "If [mana]&gt;=6".</summary>
    [GeneratedRegex(@"[\[\]]|<[\p{L}_]|[\p{L}\d_]>")]
    private static partial Regex Markup();

    [GeneratedRegex(@"(?<!\p{L})(\p{L}{2,})\s+\1(?!\p{L})", RegexOptions.IgnoreCase)]
    private static partial Regex WordTwice();

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"[\p{L}\p{M}'’\-]+")]
    private static partial Regex Word();

    public static int Run(string gameDirectory, int examples, string? show = null)
    {
        var shown = show == null ? null : new Regex(show, RegexOptions.IgnoreCase);
        var showLines = new List<string>();
        Console.OutputEncoding = Encoding.UTF8;
        var root = Path.Combine(gameDirectory, "data", "text", "locale");
        if (!Directory.Exists(root))
        {
            Console.WriteLine("No data/text/locale in " + gameDirectory);
            return 2;
        }

        var cells = new Dictionary<string, List<Cell>>();
        foreach (var folder in Directory.GetDirectories(root).OrderBy(f => f, StringComparer.Ordinal))
        {
            var code = Path.GetFileName(folder);
            var loaded = Load(folder, code);
            if (loaded.Count > 0) cells[code] = loaded;
        }
        if (cells.Count == 0) { Console.WriteLine("No translated text found under " + root); return 2; }
        // English is the source column of every language's files.
        cells["en"] = cells.Values.First().Select(c => new Cell(c.File, c.Source, c.Source)).Where(c => c.Text.Trim().Length > 0).ToList();

        Strings.SetLanguage("en");
        var english = CleanerKeys.ToDictionary(k => k, k => Strings.T(k));

        var languages = cells.Keys.OrderBy(c => c == "en" ? "" : c, StringComparer.Ordinal).ToList();
        var counts = new Dictionary<string, int[]>();
        var samples = new Dictionary<string, List<string>[]>();
        var checkedLines = new Dictionary<string, int>();
        foreach (var code in languages)
        {
            Strings.SetLanguage(code);
            StageCleaner.Language = code;
            var leaks = Leaks(code, english);
            var vocabulary = UnitVocabulary(cells[code]);
            var count = counts[code] = new int[Kinds.Length];
            var sample = samples[code] = Kinds.Select(_ => new List<string>()).ToArray();
            var seen = new HashSet<string>();
            var shownHere = 0;
            foreach (var cell in cells[code])
            {
                if (!seen.Add(cell.Text)) continue;
                foreach (var (input, drawn) in Variants(cell.Text))
                {
                    checkedLines[code] = checkedLines.GetValueOrDefault(code) + 1;
                    var output = StageCleaner.Clean(input);
                    if (shown != null && shownHere < examples && shown.IsMatch(input) && ++shownHere > 0)
                        showLines.Add($"{code} show: {input}  =>  {output}");
                    var found = new HashSet<int>();
                    foreach (var kind in Check(code, cell, input, drawn, output, vocabulary, leaks)) found.Add(kind);
                    foreach (var kind in found)
                    {
                        count[kind]++;
                        if (sample[kind].Count < examples) sample[kind].Add($"{input}  =>  {output}");
                    }
                }
            }
        }
        Strings.SetLanguage("en");
        StageCleaner.Language = "en";

        Console.WriteLine($"{"lang",-5}{"lines",7}" + string.Concat(Kinds.Select(k => $"{k,14}")));
        foreach (var code in languages)
            Console.WriteLine($"{code,-5}{checkedLines.GetValueOrDefault(code),7}" + string.Concat(counts[code].Select(n => $"{n,14}")));
        Console.WriteLine($"{"all",-5}{checkedLines.Values.Sum(),7}" + string.Concat(Kinds.Select((_, i) => $"{counts.Values.Sum(c => c[i]),14}")));

        if (examples > 0)
            foreach (var code in languages)
                for (var k = 0; k < Kinds.Length; k++)
                    foreach (var line in samples[code][k])
                        Console.WriteLine($"{code} {Kinds[k]}: {line}");
        foreach (var line in showLines) Console.WriteLine(line);
        return 0;
    }

    /// <summary>
    /// Text cells of one language: column X_code beside column X. The game splits on the
    /// separator alone (a literal comma is written [comma] or [;], and quotes are text: the
    /// Silesian „…" leaves them unbalanced), so this does too.
    /// </summary>
    private static List<Cell> Load(string folder, string code)
    {
        var cells = new List<Cell>();
        foreach (var path in Directory.GetFiles(folder, "*.csv").OrderBy(p => p, StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            if (lines.Length == 0) continue;
            var separator = lines[0].Contains(';') ? ';' : ',';
            var header = lines[0].Split(separator);
            var pairs = new List<(int Source, int Text)>();
            for (var i = 0; i < header.Length; i++)
            {
                var j = Array.IndexOf(header, header[i] + "_" + code);
                if (j >= 0) pairs.Add((i, j));
            }
            foreach (var line in lines.Skip(1))
            {
                var columns = line.Split(separator);
                foreach (var (source, text) in pairs)
                    if (text < columns.Length && columns[text].Trim().Length > 0)
                        cells.Add(new Cell(Path.GetFileName(path), source < columns.Length ? columns[source] : "", columns[text]));
            }
        }
        return cells;
    }

    /// <summary>The cell as card text read from state, and as the panel draws it, values filled in.</summary>
    private static IEnumerable<(string Input, bool Drawn)> Variants(string text)
    {
        // What the game fills in before anything is drawn: {cost}, %VAR%; portraits are dropped,
        // and so is a cutscene line's speaker ("WARRIOR>...well.").
        var written = RuntimeValue().Replace(Speaker().Replace(text, ""), m => m.Groups[1].Success && Emotions.Contains(m.Groups[1].Value) ? "" : "7");
        yield return (written, false);
        if (AnyPlaceholder().IsMatch(written)) yield return (AnyPlaceholder().Replace(written, "4[]"), true);
    }

    private static IEnumerable<int> Check(string code, Cell cell, string input, bool drawn, string output,
                                          List<string> vocabulary, List<Regex> leaks)
    {
        if (Markup().IsMatch(output)) yield return 0;
        if (RawKey().IsMatch(output)) yield return 1;

        foreach (Match m in CountedIcon().Matches(input))
        {
            // Did the mod add its unit here? Then the line differs from one without this icon.
            if (StageCleaner.Clean(input.Remove(m.Index, m.Groups[1].Length + 2)) == output) continue;
            var spoken = Strings.T("icon." + m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value);
            var at = output.IndexOf(spoken, StringComparison.Ordinal);
            if (at < 0) continue;
            if (NamesUnit(output[(at + spoken.Length)..], vocabulary, after: true) || NamesUnit(output[..at], vocabulary, after: false))
            {
                yield return 2;
                break;
            }
        }

        // Japanese and Korean write HP themselves, and a reader says it as they do.
        if (code is not ("ja" or "ko") && AbbreviationAfterNumber().IsMatch(output)) yield return 3;

        foreach (var element in EnglishElementDamage().Matches(cell.Source).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct())
        {
            if (!input.Contains("[" + element + "]", StringComparison.OrdinalIgnoreCase)) continue;   // the translation has no icon
            // What the mod adds to the game's damage word: "de feu" of "{0} de feu".
            var word = Strings.T("damage." + element).Split("{0}").Select(p => p.Trim()).MaxBy(p => p.Length)!;
            if (!output.Contains(word, StringComparison.OrdinalIgnoreCase)) { yield return 4; break; }
        }

        var lowerInput = input.ToLowerInvariant();
        if (leaks.Any(l => l.IsMatch(output) && !l.IsMatch(lowerInput))) yield return 5;

        if (!drawn && AnyPlaceholder().Matches(input).Any(m => !Strings.Has("var." + m.Groups[1].Value.ToLowerInvariant()))) yield return 6;

        var plain = AnyTag().Replace(input.Replace('|', ' ').Replace('_', ' '), " ");
        foreach (Match m in WordTwice().Matches(output))
            if (!Regex.IsMatch(plain, @"(?<!\p{L})" + Regex.Escape(m.Groups[1].Value) + @"\s+" + Regex.Escape(m.Groups[1].Value) + @"(?!\p{L})", RegexOptions.IgnoreCase))
            {
                yield return 7;
                break;
            }
    }

    /// <summary>
    /// Whether the text right after (or right before) the mod's "2 points de vie" names the unit
    /// again: an abbreviation (PV, PO, hp), or a word sharing its first five letters (two in Chinese,
    /// Japanese, Korean) with the game's own word
    /// for health or experience or with the mod's unit words. A short word in between ("de") is skipped.
    /// </summary>
    private static bool NamesUnit(string text, List<string> vocabulary, bool after)
    {
        var words = Word().Matches(text).Select(m => m.Value).ToList();
        if (!after) words.Reverse();
        foreach (var word in words.Take(2))
        {
            if (Abbreviation().IsMatch(word)) return true;
            var latin = word.All(c => c < 0x2E80);
            // Before the number only a word of its own counts: Chinese and Japanese run on without spaces.
            if (!after && !latin) break;
            foreach (var v in vocabulary)
            {
                var stem = v[..Math.Min(v.All(c => c < 0x2E80) ? 5 : 2, v.Length)];
                if (word.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (word.Length > 2 || !latin || !after) break;   // only a short word ("de", "à") is looked past
        }
        return false;
    }

    /// <summary>Words that name a unit in this language: the game's own "Health" and "EXP", and the mod's units.</summary>
    private static List<string> UnitVocabulary(List<Cell> cells)
    {
        var phrases = cells.Where(c => c.Source is "Health" or "EXP").Select(c => c.Text).ToList();
        foreach (var icon in new[] { "gold", "heart", "star" }) phrases.Add(Strings.T("icon." + icon, ""));
        return phrases.SelectMany(p => Word().Matches(p).Select(m => m.Value.Trim('\'', '’')))
                      .Where(w => w.All(c => c < 0x2E80) ? w.Length >= 3 : w.Length >= 2)
                      .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// English words of the mod's lines that this language says otherwise, or does not say at
    /// all (a line missing from Locale/&lt;code&gt;.json falls back to English).
    /// </summary>
    private static List<Regex> Leaks(string code, Dictionary<string, string> english)
    {
        var leaks = new List<Regex>();
        if (code == "en") return leaks;
        Dictionary<string, string>? table = null;
        using (var stream = typeof(Strings).Assembly.GetManifestResourceStream("Locale." + code + ".json"))
            if (stream != null) table = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        foreach (var (key, en) in english)
        {
            var missing = table != null && !table.ContainsKey(key);   // Spanish lives in Strings.cs and is complete
            var local = missing ? "" : Strings.T(key);
            if (local == en) continue;
            foreach (var part in Regex.Split(en, @"\{\d+\}").Select(p => p.Trim()).Where(p => p.Length >= 3))
                if (!local.Contains(part, StringComparison.OrdinalIgnoreCase))
                    leaks.Add(new Regex(@"(?<!\p{L})" + Regex.Escape(part.ToLowerInvariant()) + @"(?!\p{L})", RegexOptions.IgnoreCase));
        }
        return leaks;
    }
}
