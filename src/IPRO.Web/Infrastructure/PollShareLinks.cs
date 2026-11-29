using System.Security.Cryptography;

namespace IPRO.Web.Infrastructure;

// 685 part B (the owner, 2026-11-28: "be able to have a link on social media to attract people/clients to poll").
// A poll could be answered by the clients it was emailed to, or by visitors of a website page that carries its
// block. A share link is a third door: one address for the poll, to post anywhere. Whoever opens it votes once,
// anonymously, under the same rules as a visitor of the website block (one vote a browser, an hourly cap).
//
// The code is random and long enough not to be guessed: 12 characters of 31 is about 8 x 10^17. No letters or
// digits that read alike (0/o, 1/l/i), because a link is sometimes read out or typed.
public static class PollShareLinks
{
    public const int CodeLength = 12;
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    public static string NewCode()
    {
        var code = new char[CodeLength];
        for (var i = 0; i < code.Length; i++) code[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(code);
    }

    // Asked before the database is: anything that is not a code's shape is answered without a query.
    public static bool LooksLikeCode(string? code) =>
        code is { Length: CodeLength } && code.All(c => Alphabet.Contains(c));

    public static string Url(string baseUrl, string code) => $"{baseUrl.TrimEnd('/')}/Poll/Open/{code}";
}
