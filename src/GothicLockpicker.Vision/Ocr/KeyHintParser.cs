using System.Globalization;
using System.Text;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Profile;

namespace GothicLockpicker.Vision.Ocr;

/// <summary>
/// Pure text parser turning OCR'd control hints into <see cref="KeyHints"/>.
/// Handles "W/S Select", "A / D Move", "[R] Reset", "Select: W S", "← → Move", keycap letters as separate words,
/// label-before-keys and keys-before-label styles, PL/EN/DE keywords (diacritics / single typo tolerant).
/// Pair roles: Select → (SelectUp, SelectDown), Move → (MoveLeft, MoveRight); arrow keys are mapped by their direction.
/// </summary>
public sealed class KeyHintParser
{
    private static readonly char[] Delimiters = ['/', '\\', '|', ',', ';', '[', ']', '(', ')', '{', '}', '<', '>', ':', '"', '\'', '=', '·', '•', '-', '–', '—', '+'];
    private static readonly char[] Arrows = ['←', '→', '↑', '↓'];
    private static readonly char[] TrimChars = ['.', '!', '?', '…', '*', '_', '~', '`'];

    private readonly IKeyNameResolver _resolver;
    private readonly Dictionary<string, HintRole> _phrases = new(StringComparer.Ordinal);
    private readonly List<(string Word, HintRole Role)> _fuzzyWords = [];
    private readonly int _maxPhraseWords;

    public KeyHintParser(IEnumerable<HintKeyword> keywords, IKeyNameResolver resolver)
    {
        _resolver = resolver;
        foreach (var kw in keywords)
        {
            foreach (var w in kw.Words ?? [])
            {
                // Same tokenisation as OCR text, so "w dół/górę" becomes "w dol gore".
                var norm = string.Join(' ', Tokenize(w).Select(t => t.Norm));
                if (norm.Length == 0)
                    continue;
                _phrases.TryAdd(norm, kw.Role);
                var count = norm.Count(c => c == ' ') + 1;
                _maxPhraseWords = Math.Max(_maxPhraseWords, count);
                if (count == 1 && norm.Length >= 5)
                    _fuzzyWords.Add((norm, kw.Role));
            }
        }
    }

    public KeyHintParser(VisionProfile profile, IKeyNameResolver resolver)
        : this(profile.Hints.Keywords, resolver)
    {
    }

    public KeyHints Parse(string text) => Parse(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Parses OCR lines. Each line is parsed on its own first; missing keys are then looked up in the joined text.</summary>
    public KeyHints Parse(IEnumerable<string> lines)
    {
        var list = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
        var raw = string.Join(" | ", list);
        var found = new Dictionary<GameKey, KeyBinding>();
        var conflicts = 0;

        foreach (var line in list)
            Merge(ParseLine(line), found, ref conflicts);

        if (list.Count > 1 && !IsFull(found))
        {
            var joined = ParseLine(string.Join(' ', list));
            foreach (var (k, v) in joined)
                found.TryAdd(k, v);
        }

        var confidence = ScoreKeys(found);
        if (conflicts > 0)
            confidence *= 0.8;
        return new KeyHints(found, Math.Round(confidence, 3), raw);
    }

    /// <summary>
    /// Confidence of a key set: 0.8 * (found movement keys / 4) + 0.2 if Reset was found;
    /// halved when one physical key is used for two actions.
    /// </summary>
    public static double ScoreKeys(IReadOnlyDictionary<GameKey, KeyBinding> keys)
    {
        var movement = new[] { GameKey.SelectUp, GameKey.SelectDown, GameKey.MoveLeft, GameKey.MoveRight }.Count(keys.ContainsKey);
        var confidence = movement / 4.0 * 0.8 + (keys.ContainsKey(GameKey.ResetLock) ? 0.2 : 0);
        // The same physical key for two different actions is suspicious.
        if (keys.Values.GroupBy(b => (b.ScanCode, b.Extended)).Any(g => g.Count() > 1))
            confidence *= 0.5;
        return confidence;
    }

    private static bool IsFull(Dictionary<GameKey, KeyBinding> d) => d.Count >= 5;

    private static void Merge(Dictionary<GameKey, KeyBinding> source, Dictionary<GameKey, KeyBinding> target, ref int conflicts)
    {
        foreach (var (k, v) in source)
        {
            if (target.TryGetValue(k, out var existing))
            {
                if (existing.ScanCode != v.ScanCode || existing.Extended != v.Extended)
                    conflicts++;
                continue;
            }

            target[k] = v;
        }
    }

    // ------------------------------------------------------------------ line parsing

    private sealed record Token(string Raw, string Norm);

    private abstract record Item;

    private sealed record KeyItem(List<(KeyBinding Binding, string Raw)> Keys) : Item;

    private sealed record LabelItem(HintRole Role) : Item;

    private Dictionary<GameKey, KeyBinding> ParseLine(string line)
    {
        var tokens = Tokenize(line);
        var items = Classify(tokens);
        var result = new Dictionary<GameKey, KeyBinding>();

        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not LabelItem label)
                continue;
            var need = label.Role is HintRole.Select or HintRole.Move ? 2 : 1;
            List<(KeyBinding Binding, string Raw)>? taken = null;
            if (i > 0 && items[i - 1] is KeyItem prev && prev.Keys.Count > 0)
            {
                var n = Math.Min(need, prev.Keys.Count);
                taken = prev.Keys.GetRange(prev.Keys.Count - n, n);
                prev.Keys.RemoveRange(prev.Keys.Count - n, n);
            }
            else if (i + 1 < items.Count && items[i + 1] is KeyItem next && next.Keys.Count > 0)
            {
                var n = Math.Min(need, next.Keys.Count);
                taken = next.Keys.GetRange(0, n);
                next.Keys.RemoveRange(0, n);
            }

            if (taken is null || taken.Count == 0)
                continue;
            Assign(label.Role, taken, result);
        }

        return result;
    }

    private static void Assign(HintRole role, List<(KeyBinding Binding, string Raw)> keys, Dictionary<GameKey, KeyBinding> result)
    {
        switch (role)
        {
            case HintRole.Select:
                AssignPair(keys, GameKey.SelectUp, GameKey.SelectDown, Dir.Up, Dir.Down, result);
                break;
            case HintRole.Move:
                AssignPair(keys, GameKey.MoveLeft, GameKey.MoveRight, Dir.Left, Dir.Right, result);
                break;
            case HintRole.Reset:
                result.TryAdd(GameKey.ResetLock, keys[0].Binding);
                break;
            case HintRole.Up:
                result.TryAdd(GameKey.SelectUp, keys[0].Binding);
                break;
            case HintRole.Down:
                result.TryAdd(GameKey.SelectDown, keys[0].Binding);
                break;
            case HintRole.Left:
                result.TryAdd(GameKey.MoveLeft, keys[0].Binding);
                break;
            case HintRole.Right:
                result.TryAdd(GameKey.MoveRight, keys[0].Binding);
                break;
            case HintRole.Ignore:
            default:
                break;
        }
    }

    private enum Dir
    {
        None,
        Up,
        Down,
        Left,
        Right,
    }

    private static void AssignPair(List<(KeyBinding Binding, string Raw)> keys, GameKey first, GameKey second, Dir firstDir, Dir secondDir,
        Dictionary<GameKey, KeyBinding> result)
    {
        var dirs = keys.Select(k => DirectionOf(k.Binding, k.Raw)).ToList();
        if (keys.Count >= 2)
        {
            if (dirs[0] == secondDir && dirs[1] == firstDir)
            {
                result.TryAdd(first, keys[1].Binding);
                result.TryAdd(second, keys[0].Binding);
            }
            else
            {
                result.TryAdd(first, keys[0].Binding);
                result.TryAdd(second, keys[1].Binding);
            }

            return;
        }

        // Single key of a pair: only usable when its direction is evident (arrow keys).
        if (dirs[0] == firstDir)
            result.TryAdd(first, keys[0].Binding);
        else if (dirs[0] == secondDir)
            result.TryAdd(second, keys[0].Binding);
    }

    private static Dir DirectionOf(KeyBinding binding, string raw)
    {
        foreach (var s in new[] { raw, binding.DisplayName })
        {
            if (string.IsNullOrEmpty(s))
                continue;
            if (s.Contains('↑'))
                return Dir.Up;
            if (s.Contains('↓'))
                return Dir.Down;
            if (s.Contains('←'))
                return Dir.Left;
            if (s.Contains('→'))
                return Dir.Right;
            if (s.Length <= 1)
                continue;
            var n = Normalize(s);
            if (n.Contains("up") || n.Contains("gor"))
                return Dir.Up;
            if (n.Contains("down") || n.Contains("dol"))
                return Dir.Down;
            if (n.Contains("left") || n.Contains("lew"))
                return Dir.Left;
            if (n.Contains("right") || n.Contains("praw"))
                return Dir.Right;
        }

        // Arrow scan codes (E0-extended): Up 0x48, Down 0x50, Left 0x4B, Right 0x4D.
        if (binding.Extended)
        {
            return binding.ScanCode switch
            {
                0x48 => Dir.Up,
                0x50 => Dir.Down,
                0x4B => Dir.Left,
                0x4D => Dir.Right,
                _ => Dir.None,
            };
        }

        return Dir.None;
    }

    private static List<Token> Tokenize(string line)
    {
        var sb = new StringBuilder(line.Length * 2);
        foreach (var c in line)
        {
            if (Array.IndexOf(Delimiters, c) >= 0)
                sb.Append(' ');
            else if (Array.IndexOf(Arrows, c) >= 0)
                sb.Append(' ').Append(c).Append(' ');
            else
                sb.Append(c);
        }

        var tokens = new List<Token>();
        foreach (var part in sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var raw = part.Trim(TrimChars);
            if (raw.Length == 0)
                continue;
            tokens.Add(new Token(raw, Normalize(raw)));
        }

        return tokens;
    }

    private List<Item> Classify(List<Token> tokens)
    {
        var items = new List<Item>();
        var i = 0;
        while (i < tokens.Count)
        {
            // Keyword phrases, longest first.
            var matched = false;
            for (var len = Math.Min(_maxPhraseWords, tokens.Count - i); len >= 1; len--)
            {
                var phrase = string.Join(' ', tokens.Skip(i).Take(len).Select(t => t.Norm));
                if (TryMatchKeyword(phrase, len == 1, out var role))
                {
                    items.Add(new LabelItem(role));
                    i += len;
                    matched = true;
                    break;
                }
            }

            if (matched)
            {
                MergeLabels(items);
                continue;
            }

            var keys = TryKeys(tokens[i].Raw);
            if (keys is not null)
            {
                if (items.Count > 0 && items[^1] is KeyItem run)
                    run.Keys.AddRange(keys);
                else
                    items.Add(new KeyItem(keys));
            }

            // Anything else is filler and ignored.
            i++;
        }

        return items;
    }

    /// <summary>
    /// Merges the label just added with the previous label of the same axis:
    /// Left+Right → Move, Up+Down → Select, Move+Left/Right → Move, Select+Up/Down → Select, duplicates collapse.
    /// </summary>
    private static void MergeLabels(List<Item> items)
    {
        if (items.Count < 2 || items[^1] is not LabelItem last || items[^2] is not LabelItem prev)
            return;
        var merged = (Axis(prev.Role), Axis(last.Role)) switch
        {
            (HintRole.Move, HintRole.Move) => HintRole.Move,
            (HintRole.Select, HintRole.Select) => HintRole.Select,
            _ => prev.Role == last.Role ? prev.Role : (HintRole?)null,
        };
        if (merged is null)
            return;
        items.RemoveAt(items.Count - 1);
        items[^1] = new LabelItem(merged.Value);
    }

    private static HintRole? Axis(HintRole role) => role switch
    {
        HintRole.Move or HintRole.Left or HintRole.Right => HintRole.Move,
        HintRole.Select or HintRole.Up or HintRole.Down => HintRole.Select,
        _ => null,
    };

    private bool TryMatchKeyword(string norm, bool allowFuzzy, out HintRole role)
    {
        if (_phrases.TryGetValue(norm, out role))
            return true;
        if (allowFuzzy && norm.Length >= 5)
        {
            foreach (var (word, r) in _fuzzyWords)
            {
                if (Math.Abs(word.Length - norm.Length) <= 1 && Levenshtein(word, norm) <= 1)
                {
                    role = r;
                    return true;
                }
            }
        }

        role = default;
        return false;
    }

    private List<(KeyBinding, string)>? TryKeys(string raw)
    {
        if (raw.Length == 1)
        {
            var c = raw[0];
            // Lower-case single letters are words ("a", "w", "z"), not keycaps.
            if (char.IsLetter(c) && !char.IsUpper(c))
                return null;
            return _resolver.TryResolve(raw, out var b) ? [(b, raw)] : null;
        }

        if (_resolver.TryResolve(raw, out var binding))
            return [(binding, raw)];

        // OCR sometimes glues two keycaps: "WS", "AD".
        if (raw.Length == 2 && char.IsUpper(raw[0]) && char.IsUpper(raw[1])
            && _resolver.TryResolve(raw[..1], out var b1) && _resolver.TryResolve(raw[1..], out var b2))
            return [(b1, raw[..1]), (b2, raw[1..])];

        // ... or misreads the slash between them: "AID", "A|D", "Al D", "A1D".
        if (raw.Length == 3 && char.IsUpper(raw[0]) && char.IsUpper(raw[2]) && "Il|1!".Contains(raw[1])
            && _resolver.TryResolve(raw[..1], out var c1) && _resolver.TryResolve(raw[2..], out var c2))
            return [(c1, raw[..1]), (c2, raw[2..])];

        return null;
    }

    /// <summary>Lower-case, without diacritics (ł→l, ß→ss), trimmed.</summary>
    public static string Normalize(string s)
    {
        var lower = s.Trim().ToLowerInvariant().Replace("ł", "l").Replace("ß", "ss");
        var decomposed = lower.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }
}
