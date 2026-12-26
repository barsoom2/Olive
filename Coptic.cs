using System.Text;
using System.Windows.Input;

namespace Olive;

/// <summary>The Coptic keyboard: each key types the letter that sounds nearest to it.</summary>
public static class Coptic
{
    /// <summary>The line over a letter, typed after it with the = key.</summary>
    const char Overline = '\u0305';

    // Capitals. In Unicode each small letter directly follows its capital.
    static readonly Dictionary<char, char> Letters = new()
    {
        ['a'] = '\u2C80', // Alfa
        ['b'] = '\u2C82', // Vida
        ['c'] = '\u03EC', // Shima
        ['d'] = '\u2C86', // Dalda
        ['e'] = '\u2C88', // Eie
        ['f'] = '\u03E4', // Fai
        ['g'] = '\u2C84', // Gamma
        ['h'] = '\u03E8', // Hori
        ['i'] = '\u2C92', // Iauda
        ['j'] = '\u03EA', // Gangia
        ['k'] = '\u2C94', // Kapa
        ['l'] = '\u2C96', // Laula
        ['m'] = '\u2C98', // Mi
        ['n'] = '\u2C9A', // Ni
        ['o'] = '\u2C9E', // O
        ['p'] = '\u2CA0', // Pi
        ['q'] = '\u2C90', // Thethe
        ['r'] = '\u2CA2', // Ro
        ['s'] = '\u2CA4', // Sima
        ['t'] = '\u2CA6', // Tau
        ['u'] = '\u2CA8', // Ua
        ['v'] = '\u2CAA', // Fi
        ['w'] = '\u03E2', // Shai
        ['x'] = '\u2C9C', // Ksi
        ['y'] = '\u2C8E', // Hate
        ['z'] = '\u2C8C', // Zata
    };

    // The letters left over, typed with Alt.
    static readonly Dictionary<Key, char> AltLetters = new()
    {
        [Key.O] = '\u2CB0', // Oou (long O)
        [Key.K] = '\u2CAC', // Khi
        [Key.P] = '\u2CAE', // Psi
        [Key.T] = '\u03EE', // Ti
        [Key.H] = '\u03E6', // Khei
    };

    /// <summary>Converts typed text; anything without a Coptic letter is unchanged.</summary>
    public static string FromTyped(string typed)
    {
        var result = new StringBuilder(typed.Length);
        foreach (char c in typed)
        {
            if (c == '=') result.Append(Overline);
            else if (Letters.TryGetValue(c, out char small)) result.Append((char)(small + 1));
            else if (Letters.TryGetValue(char.ToLowerInvariant(c), out char capital)) result.Append(capital);
            else result.Append(c);
        }
        return result.ToString();
    }

    /// <summary>The letter for Alt and a key, or null if there is none.</summary>
    public static string? FromAlt(Key key, bool capital) =>
        AltLetters.TryGetValue(key, out char letter) ? ((char)(letter + (capital ? 0 : 1))).ToString() : null;
}
