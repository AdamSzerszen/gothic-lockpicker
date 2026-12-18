using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Input.Native;

namespace GothicLockpicker.Input;

/// <summary>
/// Maps key names (as printed on screen by the game, typed in settings, or produced by OCR) to physical keys,
/// and converts between Win32 virtual-key codes and <see cref="KeyBinding"/> / <see cref="HotkeyBinding"/>.
/// </summary>
/// <remarks>
/// <para>Name matching is case-insensitive, ignores whitespace and underscores, folds diacritics
/// ("Strzalka w gore" == "Strzałka w górę") and applies Unicode compatibility normalisation (full-width "Ｗ" == "W").
/// Surrounding OCR noise such as brackets, quotes and trailing colons is stripped ("[W]", "(A)", "W:").</para>
/// <para>OCR confusions between characters are deliberately NOT corrected: "0" is never treated as "O",
/// "1" never as "I"/"l", "5" never as "S", "8" never as "B" - all of these are valid, different keys,
/// so guessing would silently press the wrong key. Callers should treat a failed lookup as "unknown".</para>
/// <para>Scan codes in the table are the US (QWERTY) physical positions. With
/// <c>useActiveKeyboardLayout: true</c>, single-character names (letters, digits, punctuation) are resolved
/// through the active keyboard layout instead (e.g. "Z" on a German QWERTZ layout becomes scan code 0x15),
/// which matches how Unreal Engine names keys (by virtual key).</para>
/// </remarks>
public sealed class KeyNameMap : IKeyNameResolver
{
    private readonly bool _useActiveKeyboardLayout;

    /// <summary>Shared instance using the static US-position table.</summary>
    public static KeyNameMap Default { get; } = new();

    /// <param name="useActiveKeyboardLayout">Resolve single-character key names through the calling thread's keyboard layout.</param>
    public KeyNameMap(bool useActiveKeyboardLayout = false)
    {
        _useActiveKeyboardLayout = useActiveKeyboardLayout;
    }

    /// <summary>Canonical display names of all known keys.</summary>
    public static IReadOnlyList<string> CanonicalNames { get; } = Table.Entries.Select(e => e.Canonical).ToArray();

    // ------------------------------------------------------------------------------------------
    // Name -> KeyBinding
    // ------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public bool TryResolve(string name, out KeyBinding binding)
    {
        binding = null!;
        if (!TryFindEntry(name, out var entry))
            return false;

        var scan = entry.Scan;
        var ext = entry.Extended;
        if (_useActiveKeyboardLayout && entry.LayoutDependent && TryGetLayoutVirtualKey(entry, out var vk))
        {
            var sc = NativeMethods.MapVirtualKeyEx(vk, NativeMethods.MAPVK_VK_TO_VSC_EX, CurrentLayout);
            if (sc != 0 && (sc >> 8) is 0 or 0xE0)
            {
                scan = (ushort)(sc & 0xFF);
                ext = (sc >> 8) == 0xE0;
            }
        }

        binding = new KeyBinding(entry.Canonical, scan, ext);
        return true;
    }

    /// <summary>Like <see cref="TryResolve"/> but throws <see cref="ArgumentException"/> for unknown names.</summary>
    public KeyBinding Resolve(string name) =>
        TryResolve(name, out var b) ? b : throw new ArgumentException($"Unknown key name '{name}'.", nameof(name));

    internal static bool TryFindEntry(string? name, out KeyEntry entry)
    {
        entry = null!;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        foreach (var candidate in Candidates(name))
        {
            var key = Normalize(candidate);
            if (key.Length == 0)
                continue;
            if (Table.ByName.TryGetValue(key, out entry!))
                return true;
            // "Left-Arrow", "Page-Up": hyphen used as a word separator.
            if (key.Length > 2 && key.Contains('-'))
            {
                var dehyphen = key.Replace("-", "", StringComparison.Ordinal);
                if (dehyphen.Length > 0 && Table.ByName.TryGetValue(dehyphen, out entry!))
                    return true;
            }
        }

        return false;
    }

    /// <summary>The raw token followed by progressively unwrapped variants ("[W]:" -> "[W]" -> "W").</summary>
    private static IEnumerable<string> Candidates(string raw)
    {
        var t = raw.Normalize(NormalizationForm.FormKC).Trim();
        yield return t;

        for (var guard = 0; guard < 8 && t.Length >= 2; guard++)
        {
            string next;
            if (t.Length == 2 && IsBracketPair(t[0], t[1]))
                yield break; // "[]", "()": empty brackets, not a key
            if (t.Length >= 3 && IsBracketPair(t[0], t[^1]))
                next = t[1..^1];
            else if (TrailingNoise.Contains(t[^1]))
                next = t[..^1];
            else if (Openers.Contains(t[0]))
                next = t[1..];
            else if (Closers.Contains(t[^1]))
                next = t[..^1];
            else
                yield break;

            t = next.Trim();
            if (t.Length == 0)
                yield break;
            yield return t;
        }
    }

    private const string Openers = "[(<{\"'«‹「【〈";
    private const string Closers = "])>}\"'»›」】〉";
    private const string TrailingNoise = ":.,;!?|";

    private static bool IsBracketPair(char open, char close)
    {
        var i = Openers.IndexOf(open);
        return i >= 0 && Closers[i] == close;
    }

    /// <summary>
    /// Lookup key: NFKC, lower-case, whitespace and underscores removed, diacritics folded for multi-character
    /// names. Single characters are never folded: "Ö" is its own key on German layouts, not "O".
    /// </summary>
    internal static string Normalize(string s)
    {
        var compat = s.Normalize(NormalizationForm.FormKC).Trim();
        if (compat.Length == 1)
            return compat.ToLowerInvariant();

        var decomposed = compat.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsWhiteSpace(ch) || ch == '_' || ch == '​' || ch == '﻿')
                continue;
            var c = ch switch
            {
                'ł' or 'Ł' => 'l',
                'đ' or 'Đ' => 'd',
                'ø' or 'Ø' => 'o',
                _ => char.ToLowerInvariant(ch),
            };
            sb.Append(c);
        }

        // A lone whitespace/underscore token: keep it so "_" does not collapse to "".
        return sb.Length == 0 && s.Trim().Length > 0 ? s.Trim().ToLowerInvariant() : sb.ToString();
    }

    // ------------------------------------------------------------------------------------------
    // Virtual keys
    // ------------------------------------------------------------------------------------------

    private static nint CurrentLayout => NativeMethods.GetKeyboardLayout(0);

    /// <summary>VKs that are always E0-extended even if MapVirtualKeyEx does not report the prefix.</summary>
    private static readonly FrozenSet<uint> ExtendedVirtualKeys = new uint[]
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // PgUp PgDn End Home Left Up Right Down
        0x2C, 0x2D, 0x2E, // PrintScreen Insert Delete
        0x5B, 0x5C, 0x5D, // LWin RWin Apps
        0x6F, // Numpad divide
        0x90, // NumLock
        0xA3, 0xA5, // RCtrl RAlt
    }.ToFrozenSet();

    private static readonly FrozenSet<uint> TableOverridesVirtualKeys = new uint[] { 0x2C }.ToFrozenSet();

    /// <summary>
    /// Converts a virtual-key code (e.g. captured by the WPF settings UI via KeyInterop.VirtualKeyFromKey)
    /// into a physical key using the calling thread's keyboard layout.
    /// </summary>
    public bool TryFromVirtualKey(uint vk, out KeyBinding binding)
    {
        binding = null!;
        if (vk is 0 or > 0xFE)
            return false;

        // MapVirtualKey reports VK_SNAPSHOT as 0x54 (Alt+SysRq); use the table for such quirky keys.
        var sc = TableOverridesVirtualKeys.Contains(vk)
            ? 0
            : NativeMethods.MapVirtualKeyEx(vk, NativeMethods.MAPVK_VK_TO_VSC_EX, CurrentLayout);
        ushort scan;
        bool ext;
        if (sc != 0 && (sc >> 8) is 0 or 0xE0)
        {
            scan = (ushort)(sc & 0xFF);
            ext = (sc >> 8) == 0xE0 || ExtendedVirtualKeys.Contains(vk);
        }
        else if (sc == 0 && Table.ByVirtualKey.TryGetValue(vk, out var fallback))
        {
            scan = fallback.Scan;
            ext = fallback.Extended;
        }
        else
        {
            // 0xE1-prefixed keys (Pause) cannot be injected as a single scan code; unmapped VKs (mouse buttons...).
            return false;
        }

        if (scan == 0)
            return false;

        binding = new KeyBinding(GetDisplayName(vk, scan, ext), scan, ext);
        return true;
    }

    /// <summary>See <see cref="TryFromVirtualKey"/>; throws <see cref="ArgumentException"/> for keys that cannot be bound.</summary>
    public KeyBinding FromVirtualKey(uint vk) =>
        TryFromVirtualKey(vk, out var b) ? b : throw new ArgumentException($"Virtual key 0x{vk:X2} cannot be mapped to a scan code.", nameof(vk));

    /// <summary>Virtual-key code of a physical key in the calling thread's keyboard layout, or 0 if unknown.</summary>
    public uint ToVirtualKey(KeyBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var code = binding.ScanCode | (binding.Extended ? 0xE000u : 0u);
        var vk = NativeMethods.MapVirtualKeyEx(code, NativeMethods.MAPVK_VSC_TO_VK_EX, CurrentLayout);
        if (vk != 0)
            return vk;
        return Table.ByScan.TryGetValue((binding.ScanCode, binding.Extended), out var e) ? e.Vk : 0;
    }

    /// <summary>Human-readable name of a virtual key ("F8", "W", "Left Arrow", "Num 4", layout-specific "ß"...).</summary>
    public string GetVirtualKeyName(uint vk)
    {
        switch (vk)
        {
            case 0x10: return "Shift";
            case 0x11: return "Ctrl";
            case 0x12: return "Alt";
        }

        var sc = NativeMethods.MapVirtualKeyEx(vk, NativeMethods.MAPVK_VK_TO_VSC_EX, CurrentLayout);
        var scan = (ushort)(sc & 0xFF);
        var ext = (sc >> 8) == 0xE0 || ExtendedVirtualKeys.Contains(vk);
        return GetDisplayName(vk, scan, ext);
    }

    private static string GetDisplayName(uint vk, ushort scan, bool ext)
    {
        if (vk is >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39)
            return ((char)vk).ToString();

        // Layout-independent keys: stable English names from the table.
        if (Table.ByVirtualKey.TryGetValue(vk, out var byVk) && !byVk.LayoutDependent)
        {
            // VK_RETURN is shared by Enter and Num Enter; prefer the one matching the scan code.
            if (scan != 0 && Table.ByScan.TryGetValue((scan, ext), out var byScan) && !byScan.LayoutDependent)
                return byScan.Canonical;
            return byVk.Canonical;
        }

        if (scan != 0 && Table.ByScan.TryGetValue((scan, ext), out var nonChar) && !nonChar.LayoutDependent)
            return nonChar.Canonical;

        // Punctuation etc.: ask Windows for the layout-specific label.
        if (scan != 0)
        {
            var text = GetKeyNameText(scan, ext);
            if (!string.IsNullOrWhiteSpace(text))
                return text.Length == 1 ? text.ToUpperInvariant() : text;
        }

        if (byVk is not null)
            return byVk.Canonical;
        if (scan != 0 && Table.ByScan.TryGetValue((scan, ext), out var e))
            return e.Canonical;
        return $"VK 0x{vk:X2}";
    }

    /// <summary>Windows' localized key name for a scan code (GetKeyNameText), or null.</summary>
    public static unsafe string? GetKeyNameText(ushort scanCode, bool extended)
    {
        var lParam = (scanCode << 16) | (extended ? 1 << 24 : 0);
        var buffer = stackalloc char[64];
        var len = NativeMethods.GetKeyNameText(lParam, buffer, 64);
        return len > 0 ? new string(buffer, 0, len) : null;
    }

    private static bool TryGetLayoutVirtualKey(KeyEntry entry, out uint vk)
    {
        vk = 0;
        if (entry.Canonical.Length != 1)
            return false;
        // Lower-case so letters do not require Shift; only accept keys reachable without modifiers.
        var ch = char.ToLowerInvariant(entry.Canonical[0]);
        var res = NativeMethods.VkKeyScanEx(ch, CurrentLayout);
        if (res == -1 || ((res >> 8) & 0xFF) != 0)
            return false;
        vk = (uint)(res & 0xFF);
        return vk != 0;
    }

    // ------------------------------------------------------------------------------------------
    // Hotkeys
    // ------------------------------------------------------------------------------------------

    private static readonly FrozenDictionary<string, HotkeyModifiers> ModifierNames = new Dictionary<string, HotkeyModifiers>
    {
        ["ctrl"] = HotkeyModifiers.Control,
        ["control"] = HotkeyModifiers.Control,
        ["ctl"] = HotkeyModifiers.Control,
        ["strg"] = HotkeyModifiers.Control,
        ["alt"] = HotkeyModifiers.Alt,
        ["shift"] = HotkeyModifiers.Shift,
        ["umschalt"] = HotkeyModifiers.Shift,
        ["win"] = HotkeyModifiers.Win,
        ["windows"] = HotkeyModifiers.Win,
        ["meta"] = HotkeyModifiers.Win,
        ["super"] = HotkeyModifiers.Win,
    }.ToFrozenDictionary();

    /// <summary>Builds a hotkey with a display text such as "Ctrl+Shift+F8".</summary>
    public HotkeyBinding FromVirtualKey(uint vk, HotkeyModifiers modifiers) =>
        new(vk, modifiers, FormatHotkey(vk, modifiers));

    /// <summary>"Ctrl+Alt+Shift+Win+Key" (modifiers in this fixed order).</summary>
    public string FormatHotkey(uint vk, HotkeyModifiers modifiers)
    {
        var sb = new StringBuilder();
        if (modifiers.HasFlag(HotkeyModifiers.Control)) sb.Append("Ctrl+");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) sb.Append("Alt+");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) sb.Append("Shift+");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) sb.Append("Win+");
        sb.Append(GetVirtualKeyName(vk));
        return sb.ToString();
    }

    /// <summary>
    /// Parses "F8", "Ctrl+F8", "ctrl + shift + p", "Strg+Alt+Entf"... The last '+'-separated token is the key,
    /// all preceding tokens must be modifiers. The resulting <see cref="HotkeyBinding.DisplayName"/> is normalised.
    /// </summary>
    public bool TryParseHotkey(string? text, out HotkeyBinding binding)
    {
        binding = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        // "Ctrl++" / "Num +": a trailing empty part means the key itself is '+'.
        if (parts.Length >= 2 && parts[^1].Length == 0 && parts[^2].Length == 0)
            parts = [.. parts[..^2], "+"];

        var mods = HotkeyModifiers.None;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!ModifierNames.TryGetValue(Normalize(parts[i]), out var m))
                return false;
            mods |= m;
        }

        var keyToken = parts[^1];
        if (keyToken.Length == 0 || ModifierNames.ContainsKey(Normalize(keyToken)))
            return false;

        uint vk;
        if (keyToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(keyToken.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)
            && hex is > 0 and < 0xFF)
        {
            vk = hex;
        }
        else
        {
            if (!TryFindEntry(keyToken, out var entry))
                return false;
            vk = entry.LayoutDependent && !IsAsciiLetterOrDigit(entry) && TryGetLayoutVirtualKey(entry, out var layoutVk)
                ? layoutVk
                : entry.Vk;
        }

        binding = FromVirtualKey(vk, mods);
        return true;
    }

    private static bool IsAsciiLetterOrDigit(KeyEntry e) =>
        e.Canonical.Length == 1 && char.IsAsciiLetterOrDigit(e.Canonical[0]);

    // ------------------------------------------------------------------------------------------
    // Table
    // ------------------------------------------------------------------------------------------

    /// <param name="Canonical">Display name returned in KeyBinding.DisplayName.</param>
    /// <param name="Scan">Set-1 make code (US physical position).</param>
    /// <param name="Vk">US-layout virtual key.</param>
    /// <param name="LayoutDependent">Character key whose physical position depends on the keyboard layout.</param>
    internal sealed record KeyEntry(string Canonical, ushort Scan, bool Extended, uint Vk, bool LayoutDependent);

    internal static class Table
    {
        public static readonly IReadOnlyList<KeyEntry> Entries;
        public static readonly FrozenDictionary<string, KeyEntry> ByName;
        public static readonly FrozenDictionary<(ushort, bool), KeyEntry> ByScan;
        public static readonly FrozenDictionary<uint, KeyEntry> ByVirtualKey;

        static Table()
        {
            var entries = new List<KeyEntry>();
            var byName = new Dictionary<string, KeyEntry>(StringComparer.Ordinal);
            var byScan = new Dictionary<(ushort, bool), KeyEntry>();
            var byVk = new Dictionary<uint, KeyEntry>();

            void Add(string canonical, ushort scan, bool ext, uint vk, bool layoutDependent, params string[] aliases)
            {
                var e = new KeyEntry(canonical, scan, ext, vk, layoutDependent);
                entries.Add(e);
                byScan.TryAdd((scan, ext), e);
                byVk.TryAdd(vk, e);
                foreach (var name in aliases.Prepend(canonical))
                {
                    var key = Normalize(name);
                    if (byName.TryGetValue(key, out var existing) && !ReferenceEquals(existing, e))
                        throw new InvalidOperationException($"Duplicate key name '{name}' ({existing.Canonical} / {canonical}).");
                    byName[key] = e;
                }
            }

            // Letters (layout dependent).
            ReadOnlySpan<byte> letterScans =
            [
                0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32, // A-M
                0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C, // N-Z
            ];
            for (var i = 0; i < 26; i++)
            {
                var c = (char)('A' + i);
                Add(c.ToString(), letterScans[i], false, c, true);
            }

            // Top-row digits: 1..9 = 0x02..0x0A, 0 = 0x0B.
            for (var d = 0; d <= 9; d++)
            {
                var scan = (ushort)(d == 0 ? 0x0B : 0x01 + d);
                Add(d.ToString(CultureInfo.InvariantCulture), scan, false, (uint)('0' + d), true);
            }

            // Function keys.
            for (var n = 1; n <= 24; n++)
            {
                ushort scan = n switch
                {
                    <= 10 => (ushort)(0x3B + n - 1),
                    11 => 0x57,
                    12 => 0x58,
                    <= 23 => (ushort)(0x64 + n - 13),
                    _ => 0x76,
                };
                Add($"F{n}", scan, false, (uint)(0x70 + n - 1), false);
            }

            // Arrows (E0-extended).
            Add("Left Arrow", 0x4B, true, 0x25, false,
                "Left", "Arrow Left", "Left Key", "Cursor Left", "←", "◀", "◄", "⬅", "⇦",
                "Lewo", "W lewo", "Strzałka w lewo", "Strzałka lewo", "Strzałka w lewą",
                "Links", "Nach links", "Pfeil links", "Pfeil nach links", "Linkspfeil", "Pfeiltaste links");
            Add("Right Arrow", 0x4D, true, 0x27, false,
                "Right", "Arrow Right", "Right Key", "Cursor Right", "→", "▶", "►", "➡", "⇨",
                "Prawo", "W prawo", "Strzałka w prawo", "Strzałka prawo", "Strzałka w prawą",
                "Rechts", "Nach rechts", "Pfeil rechts", "Pfeil nach rechts", "Rechtspfeil", "Pfeiltaste rechts");
            Add("Up Arrow", 0x48, true, 0x26, false,
                "Up", "Arrow Up", "Up Key", "Cursor Up", "↑", "▲", "⬆", "⇧",
                "Góra", "W górę", "Do góry", "Strzałka w górę", "Strzałka góra", "Strzałka do góry",
                "Oben", "Nach oben", "Hoch", "Pfeil oben", "Pfeil hoch", "Pfeil nach oben", "Pfeiltaste oben", "Aufwärts");
            Add("Down Arrow", 0x50, true, 0x28, false,
                "Down", "Arrow Down", "Down Key", "Cursor Down", "↓", "▼", "⬇", "⇩",
                "Dół", "W dół", "Na dół", "Strzałka w dół", "Strzałka dół", "Strzałka na dół",
                "Unten", "Nach unten", "Runter", "Pfeil unten", "Pfeil runter", "Pfeil nach unten", "Pfeiltaste unten", "Abwärts");

            // Common control keys.
            Add("Space", 0x39, false, 0x20, false, "Spacebar", "Space Bar", "Spacja", "Leertaste", "Leerzeichen", "␣");
            Add("Enter", 0x1C, false, 0x0D, false, "Return", "Eingabe", "Eingabetaste", "↵", "⏎", "⮐");
            Add("Esc", 0x01, false, 0x1B, false, "Escape", "Escape Key");
            Add("Tab", 0x0F, false, 0x09, false, "Tabulator", "↹", "⇥");
            Add("Backspace", 0x0E, false, 0x08, false, "Back Space", "BkSp", "Rücktaste", "⌫", "⟵");
            Add("Left Shift", 0x2A, false, 0xA0, false, "Shift", "LShift", "Shift Left", "L Shift", "Umschalt", "Umschalttaste",
                "Umschalt links", "Lewy Shift");
            Add("Right Shift", 0x36, false, 0xA1, false, "RShift", "Shift Right", "R Shift", "Umschalt rechts", "Prawy Shift");
            Add("Left Ctrl", 0x1D, false, 0xA2, false, "Ctrl", "Control", "Ctl", "LCtrl", "Left Control", "LControl", "Ctrl Left",
                "L Ctrl", "Strg", "Strg links", "Lewy Ctrl", "⌃");
            Add("Right Ctrl", 0x1D, true, 0xA3, false, "RCtrl", "Right Control", "RControl", "Ctrl Right", "R Ctrl", "Strg rechts",
                "Prawy Ctrl");
            Add("Left Alt", 0x38, false, 0xA4, false, "Alt", "LAlt", "Alt Left", "L Alt", "Lewy Alt", "Alt links");
            Add("Right Alt", 0x38, true, 0xA5, false, "RAlt", "Alt Right", "R Alt", "AltGr", "Alt Gr", "Prawy Alt", "Alt rechts");
            Add("Caps Lock", 0x3A, false, 0x14, false, "CapsLock", "Caps", "Feststelltaste", "Feststell");
            Add("Insert", 0x52, true, 0x2D, false, "Ins", "Einfg", "Einfügen", "Wstaw");
            Add("Delete", 0x53, true, 0x2E, false, "Del", "Entf", "Entfernen", "Usuń");
            Add("Home", 0x47, true, 0x24, false, "Pos1", "Pos 1", "Początek");
            Add("End", 0x4F, true, 0x23, false, "Ende", "Koniec");
            Add("Page Up", 0x49, true, 0x21, false, "PgUp", "Pg Up", "PageUp", "PgeUp", "Bild↑", "Bild auf", "Bild hoch",
                "Bild nach oben", "Strona w górę");
            Add("Page Down", 0x51, true, 0x22, false, "PgDn", "Pg Dn", "PgDown", "Pg Down", "PageDown", "Bild↓", "Bild ab",
                "Bild runter", "Bild nach unten", "Strona w dół");
            Add("Print Screen", 0x37, true, 0x2C, false, "PrintScreen", "PrtSc", "PrtScn", "PrtScr", "Prt Sc", "Druck", "Drucken");
            Add("Scroll Lock", 0x46, false, 0x91, false, "ScrollLock", "ScrLk", "Rollen");
            Add("Num Lock", 0x45, true, 0x90, false, "NumLock", "NumLk");
            Add("Left Windows", 0x5B, true, 0x5B, false, "Win", "Windows", "LWin", "Left Win", "Win Left");
            Add("Right Windows", 0x5C, true, 0x5C, false, "RWin", "Right Win", "Win Right");
            Add("Application", 0x5D, true, 0x5D, false, "Apps", "Context Menu", "Kontextmenü");

            // Numpad.
            ReadOnlySpan<byte> numScans = [0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49];
            for (var d = 0; d <= 9; d++)
            {
                Add($"Num {d}", numScans[d], false, (uint)(0x60 + d), false,
                    $"Numpad {d}", $"Num Pad {d}", $"Keypad {d}", $"KP {d}", $"Ziffernblock {d}");
            }

            Add("Num *", 0x37, false, 0x6A, false, "Numpad *", "Num Pad *", "KP *", "Keypad *", "Numpad Multiply", "Num Multiply");
            Add("Num -", 0x4A, false, 0x6D, false, "Numpad -", "Num Pad -", "KP -", "Keypad -", "Numpad Subtract",
                "Num Minus", "Numpad Minus");
            Add("Num +", 0x4E, false, 0x6B, false, "Numpad +", "Num Pad +", "KP +", "Keypad +", "Numpad Add", "Num Plus",
                "Numpad Plus");
            Add("Num .", 0x53, false, 0x6E, false, "Numpad .", "Num Pad .", "KP .", "Keypad .", "Numpad Decimal",
                "Num Del", "Num Decimal", "Num ,", "Numpad ,", "Num Period");
            Add("Num /", 0x35, true, 0x6F, false, "Numpad /", "Num Pad /", "KP /", "Keypad /", "Numpad Divide", "Num Divide",
                "Num Slash");
            Add("Num Enter", 0x1C, true, 0x0D, false, "Numpad Enter", "Num Pad Enter", "KP Enter", "Keypad Enter", "Num Return");

            // Punctuation (layout dependent, US positions).
            Add("-", 0x0C, false, 0xBD, true, "Minus", "Hyphen", "Dash");
            Add("=", 0x0D, false, 0xBB, true, "Equals", "Equal", "Equals Sign");
            Add("[", 0x1A, false, 0xDB, true, "Left Bracket", "LBracket", "Open Bracket", "Bracket Left");
            Add("]", 0x1B, false, 0xDD, true, "Right Bracket", "RBracket", "Close Bracket", "Bracket Right");
            Add(";", 0x27, false, 0xBA, true, "Semicolon", "Semi Colon");
            Add("'", 0x28, false, 0xDE, true, "Apostrophe", "Quote", "Single Quote");
            Add("`", 0x29, false, 0xC0, true, "Tilde", "~", "Grave", "Grave Accent", "Backquote", "Backtick", "Back Tick");
            Add("\\", 0x2B, false, 0xDC, true, "Backslash", "Back Slash");
            Add(",", 0x33, false, 0xBC, true, "Comma");
            Add(".", 0x34, false, 0xBE, true, "Period", "Dot", "Full Stop");
            Add("/", 0x35, false, 0xBF, true, "Slash", "Forward Slash");

            Entries = entries;
            ByName = byName.ToFrozenDictionary(StringComparer.Ordinal);
            ByScan = byScan.ToFrozenDictionary();
            ByVirtualKey = byVk.ToFrozenDictionary();
        }
    }
}
