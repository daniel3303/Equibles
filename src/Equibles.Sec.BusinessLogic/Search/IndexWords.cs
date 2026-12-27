using System.Buffers;
using System.Globalization;
using System.Text;
using UAX29;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// The words of a text as the keyword index splits it: lower-cased, cut at the word boundaries of
/// the Unicode standard (Annex 29). A piece between two boundaries is a word when it holds a letter
/// or a number, or is a single emoji.
/// </summary>
internal ref struct IndexWords
{
    // The emoji below U+1F000, where most symbols are none.
    private static readonly SearchValues<char> LowEmoji = SearchValues.Create(
        "©®‼⁉™↔↕↖↗↘↙↩↪⌚⌛⌨⏏⏩⏪⏫⏬⏭⏮⏯⏰⏱⏲⏳⏸⏹⏺Ⓜ▪▫▶◀◻◼◽◾☀☁☂☃☄☎☑☔☕☘☝☠☢☣☦☪☮☯☸☹☺♀♂♈♉♊♋♌♍♎♏♐♑♒♓♟♠♣♥♦♨♻♾♿"
            + "⚒⚓⚔⚕⚖⚗⚙⚛⚜⚠⚡⚧⚪⚫⚰⚱⚽⚾⛄⛅⛈⛎⛏⛑⛓⛔⛩⛪⛰⛱⛲⛳⛴⛵⛷⛸⛹⛺⛽✂✅✈✉✊✋✌✍✏✒✔✖✝✡✨✳✴❄❇❌❎❓❔❕❗❣❤➕➖➗➡➰➿⤴⤵⬅⬆⬇⬛⬜⭐⭕〰〽㊗㊙"
    );

    private SplitEnumerator<char> _pieces;

    private IndexWords(string text) => _pieces = Split.Words(text);

    // The index writes the Turkish dotted capital I as two characters, .NET leaves it as it is.
    public static IndexWords Of(string text) =>
        new((text ?? "").Replace("\u0130", "i\u0307").ToLowerInvariant());

    public IndexWords GetEnumerator() => this;

    public ReadOnlySpan<char> Current => _pieces.Current;

    public bool MoveNext()
    {
        while (_pieces.MoveNext())
            if (IsWord(_pieces.Current))
                return true;
        return false;
    }

    public List<string> ToList()
    {
        var words = new List<string>();
        foreach (var word in this)
            words.Add(word.ToString());
        return words;
    }

    private static bool IsWord(ReadOnlySpan<char> piece)
    {
        foreach (var rune in piece.EnumerateRunes())
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
                return true;
        Rune.DecodeFromUtf16(piece, out var first, out var length);
        return length == piece.Length
            && (
                first.IsBmp
                    ? LowEmoji.Contains((char)first.Value)
                    : first.Value >= 0x1F000
                        && Rune.GetUnicodeCategory(first) == UnicodeCategory.OtherSymbol
            );
    }
}
