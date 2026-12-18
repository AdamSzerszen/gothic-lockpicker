using GothicLockpicker.Core.Abstractions;
using GothicLockpicker.Vision.Ocr;
using GothicLockpicker.Vision.Profile;

namespace GothicLockpicker.Vision.Tests;

public class KeyHintParserTests
{
    private static readonly KeyHintParser Parser = new(new VisionProfile(), new FakeKeyNameResolver());

    private static void AssertKeys(KeyHints hints, string? up, string? down, string? left, string? right, string? reset)
    {
        void Check(GameKey key, string? expected)
        {
            if (expected is null)
                Assert.False(hints.Keys.ContainsKey(key), $"{key} should be missing but is {(hints.Keys.TryGetValue(key, out var b) ? b : null)} ({hints.RawText})");
            else
                Assert.True(hints.Keys.TryGetValue(key, out var b) && b == FakeKeyNameResolver.Key(expected),
                    $"{key}: expected {expected}, got {(hints.Keys.TryGetValue(key, out var x) ? x : "nothing")} ({hints.RawText})");
        }

        Check(GameKey.SelectUp, up);
        Check(GameKey.SelectDown, down);
        Check(GameKey.MoveLeft, left);
        Check(GameKey.MoveRight, right);
        Check(GameKey.ResetLock, reset);
    }

    [Theory]
    // Gothic 1 Remake (PL), as OCR'd with keycap templates / plain OCR.
    [InlineData("[A] [D] Ruch w lewo/prawo\n[W] [S] Ruch w dół/górę\n[Esc] Anuluj\n[R] Reset")]
    [InlineData("[A][D] Ruch w lewo/prawo\n[W][S] RUCh w dół/górę\n[Esc] Anuluj [R]\nReset")]
    [InlineData("A D Ruch w lewo/prawo\nW S Ruch w dol/gore\nESC Anuluj R Reset")]
    [InlineData("[A] [D] Ruch w lewo/prawo [W] [S] Ruch w dół/górę [Esc] Anuluj [R] Reset")]
    // Generic EN / PL / DE variants.
    [InlineData("W/S Select   A/D Move   R Reset")]
    [InlineData("W/S Wybierz   A/D Przesuń   R Reset")]
    [InlineData("W / S Wählen  A / D Bewegen  R Zurücksetzen")]
    [InlineData("Select: W S   Move: A D   Reset: R")]
    [InlineData("Select W/S\nMove A/D\nReset R")]
    [InlineData("[W] [S] Select [A] [D] Move [R] Reset")]
    [InlineData("WS Select AD Move R Reset")]
    [InlineData("W/S Wybierz AID Przesuń R Reset")]
    [InlineData("W|S Wybierz A1D Przesuń R Reset")]
    [InlineData("W/S Wybjerz A/D Przesun R Resett")]
    [InlineData("Esc Exit W/S Select A/D Move R Reset")]
    [InlineData("Exit Esc Select W/S Move A/D Reset R")]
    [InlineData("Select a plate W/S, move it A/D (R: reset)")]
    [InlineData("W Up S Down A Left D Right R Reset")]
    [InlineData("A D Move left/right   W S Move up/down   R Reset")]
    [InlineData("A D w lewo/prawo\nW S w dół/górę\nR Reset")]
    public void Parses_Default_Wasd_Layouts(string text)
    {
        var hints = Parser.Parse(text);
        AssertKeys(hints, "W", "S", "A", "D", "R");
        Assert.True(hints.IsComplete);
        Assert.Equal(1.0, hints.Confidence, 3);
    }

    [Theory]
    [InlineData("← → Move   ↑ ↓ Select   R Reset")]
    [InlineData("←/→ Przesuń  ↓/↑ Wybierz  R Reset")]
    [InlineData("Left Arrow")]
    public void Arrow_Keys_Are_Mapped_By_Direction(string text)
    {
        var hints = Parser.Parse(text);
        if (text == "Left Arrow")
        {
            Assert.Empty(hints.Keys);
            return;
        }

        AssertKeys(hints, "↑", "↓", "←", "→", "R");
    }

    [Fact]
    public void Partial_Hints_Give_Partial_Result_And_Lower_Confidence()
    {
        var hints = Parser.Parse("[R] Reset");
        AssertKeys(hints, null, null, null, null, "R");
        Assert.False(hints.IsComplete);
        Assert.Equal(0.2, hints.Confidence, 3);

        var move = Parser.Parse("A/D Ruch w lewo/prawo");
        AssertKeys(move, null, null, "A", "D", null);
        Assert.Equal(0.4, move.Confidence, 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("lorem ipsum dolor 123 ### @@@")]
    [InlineData("OTWÓRZ SKRZYNIĘ Poziom trudności:")]
    [InlineData("Select Move Reset")]
    [InlineData("[Esc] Anuluj")]
    public void Garbage_Or_Labels_Without_Keys_Give_Nothing(string text)
    {
        var hints = Parser.Parse(text);
        Assert.Empty(hints.Keys);
        Assert.Equal(0, hints.Confidence);
    }

    [Fact]
    public void Ignore_Role_Consumes_Its_Key()
    {
        var hints = Parser.Parse("[Esc] Anuluj [R] Reset");
        AssertKeys(hints, null, null, null, null, "R");
        Assert.DoesNotContain(hints.Keys.Values, b => b.DisplayName == "Esc");
    }

    [Fact]
    public void Lowercase_Single_Letters_Are_Words_Not_Keys()
    {
        var hints = Parser.Parse("Przesuń w lewo a w prawo");
        Assert.Empty(hints.Keys);
    }

    [Fact]
    public void Rebound_Keys_Are_Read()
    {
        var hints = Parser.Parse("[J] [L] Ruch w lewo/prawo\n[I] [K] Ruch w dół/górę\n[Esc] Anuluj [T] Reset");
        AssertKeys(hints, "I", "K", "J", "L", "T");
    }

    [Fact]
    public void Same_Key_For_Two_Actions_Lowers_Confidence()
    {
        var hints = Parser.Parse("W/S Select W/D Move R Reset");
        Assert.True(hints.Confidence < 0.6);
    }

    [Fact]
    public void Conflicting_Lines_Keep_First_And_Lower_Confidence()
    {
        var hints = Parser.Parse("W/S Select\nA/D Move\nI/K Select\nR Reset");
        AssertKeys(hints, "W", "S", "A", "D", "R");
        Assert.True(hints.Confidence < 1.0);
    }

    [Fact]
    public void Raw_Text_Is_Kept()
    {
        var hints = Parser.Parse(["W/S Select", "A/D Move"]);
        Assert.Equal("W/S Select | A/D Move", hints.RawText);
    }

    [Theory]
    [InlineData("Przesuń", "przesun")]
    [InlineData("WÄHLEN", "wahlen")]
    [InlineData("dół/górę", "dol/gore")]
    [InlineData("Schließen", "schliessen")]
    [InlineData("  Łódź ", "lodz")]
    public void Normalize_Strips_Case_And_Diacritics(string input, string expected) =>
        Assert.Equal(expected, KeyHintParser.Normalize(input));

    [Fact]
    public void Custom_Keyword_Table_Is_Used()
    {
        var parser = new KeyHintParser([new HintKeyword(HintRole.Move, "schuif"), new HintKeyword(HintRole.Select, "kies")], new FakeKeyNameResolver());
        var hints = parser.Parse("Q/E Schuif  Z/X Kies");
        AssertKeys(hints, "Z", "X", "Q", "E", null);
    }
}
